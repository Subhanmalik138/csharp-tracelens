using System.Text.Json;
using TraceLens.Core;

namespace TraceLens.Server;

/// <summary>
/// All HTTP decisions, unit-testable without a socket: parsing, validation,
/// status codes and response shapes live here; <see cref="ServerHost"/> only
/// maps these results onto HTTP responses.
/// </summary>
public static class TraceApi
{
    public sealed record Result(int StatusCode, object? Body);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static Result Health(ITraceStore store) => new(200, new
    {
        status = "ok",
        traces = store.TraceCount,
        spans = store.SpanCount
    });

    /// <summary>
    /// Ingests a batch: {"spans": [...]}. The batch is atomic — one invalid
    /// span rejects the whole batch with per-span errors — so a buggy client
    /// cannot silently store half a trace.
    /// </summary>
    public static Result Ingest(ITraceStore store, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("spans", out var spansEl)
            || spansEl.ValueKind != JsonValueKind.Array)
        {
            return new Result(400, new { error = "Body must be an object with a 'spans' array." });
        }

        var spans = new List<Span>();
        var errors = new List<string>();
        var index = 0;
        foreach (var el in spansEl.EnumerateArray())
        {
            var (span, error) = ParseSpan(el);
            if (span is null)
                errors.Add($"spans[{index}]: {error}");
            else
                spans.Add(span);
            index++;
        }

        if (errors.Count > 0)
            return new Result(400, new { error = "Invalid spans in batch.", details = errors });

        var result = store.Ingest(spans);
        return new Result(202, new
        {
            accepted = result.Accepted,
            sampledOut = result.SampledOut,
            invalid = result.Invalid
        });
    }

    public static Result GetTrace(ITraceStore store, string traceId)
    {
        if (!IsHex(traceId, 32))
            return new Result(400, new { error = "traceId must be 32 lowercase hex characters." });
        var trace = store.GetTrace(traceId);
        if (trace is null)
            return new Result(404, new { error = $"No trace with id {traceId}." });

        var summary = trace.Summarize();
        return new Result(200, new
        {
            traceId = trace.TraceId,
            spanCount = summary.SpanCount,
            errorCount = summary.ErrorCount,
            durationMs = summary.Duration.TotalMilliseconds,
            startTime = summary.StartTime,
            services = summary.Services,
            criticalPath = summary.CriticalPath,
            roots = trace.Roots.Select(ToJson)
        });
    }

    public static Result Search(ITraceStore store, TraceQuery query)
    {
        var results = store.Search(query);
        return new Result(200, new
        {
            count = results.Count,
            traces = results.Select(s => new
            {
                traceId = s.TraceId,
                spanCount = s.SpanCount,
                errorCount = s.ErrorCount,
                durationMs = s.Duration.TotalMilliseconds,
                startTime = s.StartTime,
                services = s.Services,
                criticalPath = s.CriticalPath
            })
        });
    }

    public static Result Services(ITraceStore store)
    {
        var stats = store.GetServiceStats();
        return new Result(200, new
        {
            count = stats.Count,
            services = stats.Select(s => new
            {
                service = s.Service,
                traceCount = s.TraceCount,
                spanCount = s.SpanCount,
                errorCount = s.ErrorCount,
                errorRate = Math.Round(s.ErrorRate, 4),
                p50Ms = Math.Round(s.P50Ms, 2),
                p95Ms = Math.Round(s.P95Ms, 2),
                p99Ms = Math.Round(s.P99Ms, 2)
            })
        });
    }

    public static Result Prune(ITraceStore store, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("before", out var beforeEl)
            || beforeEl.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(beforeEl.GetString(), out var before))
        {
            return new Result(400, new { error = "Body must be an object with a 'before' ISO 8601 timestamp." });
        }
        var pruned = store.Prune(before);
        return new Result(200, new { pruned });
    }

    private static object ToJson(TraceNode node) => new
    {
        traceId = node.Span.TraceId,
        spanId = node.Span.SpanId,
        parentSpanId = node.Span.ParentSpanId,
        service = node.Span.Service,
        operation = node.Span.Operation,
        startTime = node.Span.StartTime,
        durationMs = node.Span.Duration.TotalMilliseconds,
        status = node.Span.Status.ToString().ToLowerInvariant(),
        tags = node.Span.Tags,
        children = node.Children.Select(ToJson)
    };

    /// <summary>Parses one span from its wire JSON. Returns (null, error) on failure.</summary>
    public static (Span? Span, string? Error) ParseSpan(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return (null, "Span must be a JSON object.");

        string? GetString(string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        var traceId = GetString("traceId");
        var spanId = GetString("spanId");
        var parentSpanId = GetString("parentSpanId");
        var service = GetString("service");
        var operation = GetString("operation");

        if (traceId is null) return (null, "Missing 'traceId'.");
        if (spanId is null) return (null, "Missing 'spanId'.");
        if (service is null) return (null, "Missing 'service'.");
        if (operation is null) return (null, "Missing 'operation'.");

        if (!el.TryGetProperty("startTime", out var startEl)
            || startEl.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(startEl.GetString(), out var startTime))
            return (null, "Missing or invalid 'startTime' (ISO 8601).");

        if (!el.TryGetProperty("durationMs", out var durEl)
            || durEl.ValueKind != JsonValueKind.Number
            || !durEl.TryGetDouble(out var durationMs))
            return (null, "Missing or invalid 'durationMs' (number of milliseconds).");

        var status = SpanStatus.Unset;
        var statusRaw = GetString("status");
        if (statusRaw is not null
            && !Enum.TryParse<SpanStatus>(statusRaw, ignoreCase: true, out status))
            return (null, $"Unknown 'status' '{statusRaw}' (ok, error, unset).");

        var tags = new Dictionary<string, string>();
        if (el.TryGetProperty("tags", out var tagsEl))
        {
            if (tagsEl.ValueKind != JsonValueKind.Object)
                return (null, "'tags' must be an object of string values.");
            foreach (var prop in tagsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                    return (null, $"Tag '{prop.Name}' must be a string value.");
                tags[prop.Name] = prop.Value.GetString()!;
            }
        }

        var span = new Span(
            traceId, spanId, parentSpanId, service, operation,
            startTime, TimeSpan.FromMilliseconds(durationMs), status, tags);
        var errors = span.Validate();
        return errors.Count > 0
            ? (null, string.Join("; ", errors))
            : (span, null);
    }

    private static bool IsHex(string value, int length)
    {
        if (value.Length != length) return false;
        return value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }
}
