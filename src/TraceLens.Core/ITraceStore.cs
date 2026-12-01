namespace TraceLens.Core;

/// <summary>Search filters for the trace list. All filters are optional.</summary>
public sealed record TraceQuery(
    string? Service = null,
    string? Operation = null,
    double? MinDurationMs = null,
    SpanStatus? Status = null,
    DateTimeOffset? Since = null,
    DateTimeOffset? Until = null,
    int Limit = 50);

/// <summary>Per-service latency and reliability numbers over stored traces.</summary>
public sealed record ServiceStats(
    string Service,
    int TraceCount,
    int SpanCount,
    int ErrorCount,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double P99Ms);

/// <summary>What one ingest batch did.</summary>
public sealed record IngestResult(int Accepted, int SampledOut, int Invalid);

/// <summary>The storage contract. Implementations keep traces in memory for
/// fast queries and journal them to disk so a restart loses nothing.</summary>
public interface ITraceStore
{
    IngestResult Ingest(IReadOnlyList<Span> spans);
    Trace? GetTrace(string traceId);
    IReadOnlyList<TraceSummary> Search(TraceQuery query);
    IReadOnlyList<ServiceStats> GetServiceStats();
    int Prune(DateTimeOffset before);
    void Checkpoint();
    int TraceCount { get; }
    int SpanCount { get; }
}
