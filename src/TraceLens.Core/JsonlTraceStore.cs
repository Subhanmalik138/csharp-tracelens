using System.Text.Json;

namespace TraceLens.Core;

/// <summary>
/// Durable trace store: spans live in memory for fast queries and are
/// appended to a JSONL journal for crash safety; a snapshot holds the full
/// state so recovery is snapshot + journal replay, not a full rescan.
///
/// File layout inside the data directory:
///   spans.jsonl   — one JSON object per span, each with a sequence number
///   snapshot.json — all spans + dropped-trace ids + last applied sequence
///
/// Crash rules: a torn (partially written) final journal line is truncated
/// on open — it can only ever be the last line, because appends are
/// sequential. Snapshot writes go through a temp file + atomic rename, and
/// replay skips any sequence already in the snapshot, so a crash between
/// snapshot and journal truncation replays idempotently.
/// </summary>
public sealed class JsonlTraceStore : ITraceStore
{
    private sealed record SpanRecord(
        long Seq,
        string TraceId,
        string SpanId,
        string? ParentSpanId,
        string Service,
        string Operation,
        long StartUnixMs,
        long DurationMs,
        string Status,
        Dictionary<string, string> Tags);

    private sealed record Snapshot(
        long LastSeq,
        List<SpanRecord> Spans,
        List<string> SampledOutTraceIds);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string _journalPath;
    private readonly string _snapshotPath;
    private readonly Sampler _sampler;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<Span>> _traces = new();
    private readonly HashSet<string> _sampledOut = new();
    private long _lastSeq;

    private JsonlTraceStore(string dataDir, Sampler sampler)
    {
        Directory.CreateDirectory(dataDir);
        _journalPath = Path.Combine(dataDir, "spans.jsonl");
        _snapshotPath = Path.Combine(dataDir, "snapshot.json");
        _sampler = sampler;
    }

    /// <summary>Opens (or creates) a store, recovering snapshot + journal.</summary>
    public static JsonlTraceStore Open(string dataDir, Sampler? sampler = null)
    {
        var store = new JsonlTraceStore(dataDir, sampler ?? new Sampler(1.0));
        store.Recover();
        return store;
    }

    public int TraceCount { get { lock (_gate) return _traces.Count; } }

    public int SpanCount { get { lock (_gate) return _traces.Values.Sum(l => l.Count); } }

    public IngestResult Ingest(IReadOnlyList<Span> spans)
    {
        var accepted = 0;
        var sampledOut = 0;
        var invalid = 0;

        lock (_gate)
        {
            var records = new List<SpanRecord>();
            foreach (var span in spans)
            {
                if (!span.IsValid)
                {
                    invalid++;
                    continue;
                }
                if (_sampledOut.Contains(span.TraceId))
                {
                    sampledOut++;
                    continue;
                }
                if (!_traces.ContainsKey(span.TraceId) && !_sampler.ShouldSample(span.TraceId))
                {
                    _sampledOut.Add(span.TraceId);
                    sampledOut++;
                    continue;
                }

                if (!_traces.TryGetValue(span.TraceId, out var list))
                    _traces[span.TraceId] = list = new List<Span>();
                list.Add(span);
                records.Add(ToRecord(++_lastSeq, span));
                accepted++;
            }

            if (records.Count > 0)
                AppendRecords(records);
        }

        return new IngestResult(accepted, sampledOut, invalid);
    }

    public Trace? GetTrace(string traceId)
    {
        lock (_gate)
            return _traces.TryGetValue(traceId, out var spans)
                ? new Trace(traceId, spans)
                : null;
    }

    public IReadOnlyList<TraceSummary> Search(TraceQuery query)
    {
        var limit = Math.Clamp(query.Limit, 1, 500);
        lock (_gate)
        {
            var summaries = new List<TraceSummary>();
            foreach (var (traceId, spans) in _traces)
            {
                var trace = new Trace(traceId, spans);
                if (query.Service is not null
                    && !spans.Any(s => s.Service.Equals(query.Service, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (query.Operation is not null
                    && !spans.Any(s => s.Operation.Equals(query.Operation, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (query.MinDurationMs is not null && trace.Duration.TotalMilliseconds < query.MinDurationMs.Value)
                    continue;
                if (query.Status is not null && !spans.Any(s => s.Status == query.Status.Value))
                    continue;
                if (query.Since is not null && trace.EndTime < query.Since.Value)
                    continue;
                if (query.Until is not null && trace.StartTime > query.Until.Value)
                    continue;
                summaries.Add(trace.Summarize());
            }
            return summaries
                .OrderByDescending(s => s.StartTime)
                .Take(limit)
                .ToList();
        }
    }

    public IReadOnlyList<ServiceStats> GetServiceStats()
    {
        lock (_gate)
        {
            var byService = new Dictionary<string, List<Span>>(StringComparer.OrdinalIgnoreCase);
            var tracesPerService = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (traceId, spans) in _traces)
            {
                foreach (var span in spans)
                {
                    if (!byService.TryGetValue(span.Service, out var list))
                        byService[span.Service] = list = new List<Span>();
                    list.Add(span);
                    if (!tracesPerService.TryGetValue(span.Service, out var set))
                        tracesPerService[span.Service] = set = new HashSet<string>();
                    set.Add(traceId);
                }
            }

            return byService
                .Select(kv =>
                {
                    var durations = kv.Value.Select(s => s.Duration.TotalMilliseconds).ToList();
                    var errors = kv.Value.Count(s => s.Status == SpanStatus.Error);
                    return new ServiceStats(
                        kv.Key,
                        tracesPerService[kv.Key].Count,
                        kv.Value.Count,
                        errors,
                        kv.Value.Count == 0 ? 0 : (double)errors / kv.Value.Count,
                        Percentiles.P50(durations),
                        Percentiles.P95(durations),
                        Percentiles.P99(durations));
                })
                .OrderBy(s => s.Service)
                .ToList();
        }
    }

    public int Prune(DateTimeOffset before)
    {
        lock (_gate)
        {
            var removed = _traces
                .Where(kv => kv.Value.Max(s => s.EndTime) < before)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var id in removed)
                _traces.Remove(id);
            if (removed.Count > 0)
                CheckpointLocked();
            return removed.Count;
        }
    }

    public void Checkpoint()
    {
        lock (_gate)
            CheckpointLocked();
    }

    private void CheckpointLocked()
    {
        var snapshot = new Snapshot(
            _lastSeq,
            _traces.Values.SelectMany(spans => spans).Select(s => ToRecord(0, s)).ToList(),
            _sampledOut.ToList());
        var temp = _snapshotPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, JsonOptions));
        File.Move(temp, _snapshotPath, overwrite: true);
        // Journal is now redundant; truncate so it cannot grow forever.
        // A crash between the rename and this truncate is harmless: replay
        // skips every sequence already covered by the snapshot.
        File.WriteAllText(_journalPath, string.Empty);
    }

    private void AppendRecords(List<SpanRecord> records)
    {
        using var stream = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream);
        foreach (var record in records)
            writer.WriteLine(JsonSerializer.Serialize(record, JsonOptions));
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    private void Recover()
    {
        long snapshotSeq = 0;
        if (File.Exists(_snapshotPath))
        {
            var snapshot = JsonSerializer.Deserialize<Snapshot>(
                File.ReadAllText(_snapshotPath), JsonOptions);
            if (snapshot is not null)
            {
                snapshotSeq = snapshot.LastSeq;
                foreach (var record in snapshot.Spans)
                {
                    var span = FromRecord(record);
                    if (!_traces.TryGetValue(span.TraceId, out var list))
                        _traces[span.TraceId] = list = new List<Span>();
                    list.Add(span);
                }
                foreach (var id in snapshot.SampledOutTraceIds)
                    _sampledOut.Add(id);
            }
        }

        if (!File.Exists(_journalPath))
        {
            _lastSeq = snapshotSeq;
            return;
        }

        // Replay the journal, truncating a torn final line if present.
        var bytes = File.ReadAllBytes(_journalPath);
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        var lines = text.Split('\n');
        var validUpTo = bytes.Length;
        var maxSeq = snapshotSeq;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;
            SpanRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<SpanRecord>(line, JsonOptions);
            }
            catch (JsonException)
            {
                // Only the final line may be torn (a crash mid-append).
                if (i == lines.Length - 1 || (i == lines.Length - 2 && string.IsNullOrWhiteSpace(lines[i + 1])))
                {
                    validUpTo = System.Text.Encoding.UTF8.GetByteCount(
                        string.Join('\n', lines.Take(i))) + (i > 0 ? 1 : 0);
                    break;
                }
                throw new InvalidDataException($"Corrupt journal line {i + 1} in {_journalPath}.");
            }
            if (record is null || record.Seq <= snapshotSeq)
                continue;
            maxSeq = Math.Max(maxSeq, record.Seq);
            var span = FromRecord(record);
            if (!_traces.TryGetValue(span.TraceId, out var list))
                _traces[span.TraceId] = list = new List<Span>();
            list.Add(span);
        }
        if (validUpTo < bytes.Length)
        {
            using var stream = new FileStream(_journalPath, FileMode.Open, FileAccess.Write);
            stream.SetLength(validUpTo);
        }
        _lastSeq = maxSeq;
    }

    private static SpanRecord ToRecord(long seq, Span span) => new(
        seq,
        span.TraceId,
        span.SpanId,
        span.ParentSpanId,
        span.Service,
        span.Operation,
        span.StartTime.ToUnixTimeMilliseconds(),
        (long)span.Duration.TotalMilliseconds,
        span.Status.ToString(),
        new Dictionary<string, string>(span.Tags));

    private static Span FromRecord(SpanRecord r) => new(
        r.TraceId,
        r.SpanId,
        r.ParentSpanId,
        r.Service,
        r.Operation,
        DateTimeOffset.FromUnixTimeMilliseconds(r.StartUnixMs),
        TimeSpan.FromMilliseconds(r.DurationMs),
        Enum.TryParse<SpanStatus>(r.Status, out var status) ? status : SpanStatus.Unset,
        r.Tags);
}
