using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using TraceLens.Core;
using TraceLens.Server;

namespace TraceLens.Cli;

/// <summary>
/// The `tracelens` command line. Every read command works two ways: against
/// a running server (--endpoint, the default) or directly against the data
/// directory (--local --data), which is handy for offline inspection.
/// </summary>
public static class Cli
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        return args[0] switch
        {
            "serve" => await ServerHost.RunAsync(args[1..]),
            "ingest" => await IngestAsync(args[1..]),
            "trace" => await TraceAsync(args[1..]),
            "search" => await SearchAsync(args[1..]),
            "services" => await ServicesAsync(args[1..]),
            "prune" => await PruneAsync(args[1..]),
            "demo" => await DemoAsync(args[1..]),
            _ => UnknownCommand(args[0])
        };
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            tracelens — a tiny distributed tracing backend

            Usage:
              tracelens serve [--port 5317] [--data tracelens-data] [--bind 127.0.0.1] [--sample-rate 1]
                  Start the HTTP ingest + query server.
              tracelens ingest <file.jsonl|json> [--endpoint URL] [--local --data DIR]
                  Send spans to the server (or store them locally).
                  File: one span JSON per line, or a JSON array / {"spans": [...]}.
              tracelens trace <trace-id> [--endpoint URL] [--local --data DIR]
                  Print one trace as an ASCII waterfall.
              tracelens search [--service S] [--operation O] [--min-duration-ms N]
                               [--status error] [--limit N] [--endpoint URL] [--local --data DIR]
                  List matching traces, newest first.
              tracelens services [--endpoint URL] [--local --data DIR]
                  Per-service latency (p50/p95/p99) and error rates.
              tracelens prune --before <ISO 8601> [--endpoint URL] [--local --data DIR]
                  Drop traces that ended before the given time.
              tracelens demo [--endpoint URL] [--local --data DIR]
                  Ingest a sample checkout trace (one failed payment) to try out.
            """);
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'. Run `tracelens help` for usage.");
        return 2;
    }

    private static string Endpoint(string[] args) =>
        GetOption(args, "--endpoint", Environment.GetEnvironmentVariable("TRACELENS_ENDPOINT") ?? "http://127.0.0.1:5317");

    private static string DataDir(string[] args) =>
        GetOption(args, "--data", Environment.GetEnvironmentVariable("TRACELENS_DATA") ?? "tracelens-data");

    private static bool Local(string[] args) => HasFlag(args, "--local");

    // --- ingest ----------------------------------------------------------

    private static async Task<int> IngestAsync(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: tracelens ingest <file.jsonl|json>");
            return 2;
        }

        var path = args[0];
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"File not found: {path}");
            return 2;
        }

        var (spans, errors) = ReadSpansFile(path);
        if (errors.Count > 0)
        {
            foreach (var error in errors)
                Console.Error.WriteLine(error);
            return 2;
        }
        if (spans.Count == 0)
        {
            Console.Error.WriteLine("No spans found in file.");
            return 2;
        }

        if (Local(args))
        {
            var store = JsonlTraceStore.Open(DataDir(args));
            var result = store.Ingest(spans);
            Console.WriteLine($"Stored locally: {result.Accepted} accepted, " +
                $"{result.SampledOut} sampled out, {result.Invalid} invalid.");
            return 0;
        }

        var payload = new { spans = spans.Select(ToWireJson) };
        try
        {
            var response = await Http.PostAsJsonAsync(
                $"{Endpoint(args).TrimEnd('/')}/api/v1/spans", payload);
            var body = await response.Content.ReadAsStringAsync();
            Console.WriteLine(response.IsSuccessStatusCode
                ? $"Server: {body}"
                : $"Server rejected the batch ({(int)response.StatusCode}): {body}");
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Could not reach {Endpoint(args)}: {ex.Message}");
            Console.Error.WriteLine("Is the server running? Try `tracelens serve`, or use --local.");
            return 1;
        }
    }

    /// <summary>Reads spans from JSONL, a JSON array, or {"spans": [...]}.</summary>
    public static (List<Span> Spans, List<string> Errors) ReadSpansFile(string path)
    {
        var text = File.ReadAllText(path).Trim();
        var elements = new List<JsonElement>();
        var errors = new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                elements.AddRange(doc.RootElement.EnumerateArray().Select(e => e.Clone()));
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("spans", out var arr)
                && arr.ValueKind == JsonValueKind.Array)
                elements.AddRange(arr.EnumerateArray().Select(e => e.Clone()));
            else
                errors.Add("File must be JSONL (one span per line), a JSON array, or {\"spans\": [...]}.");
        }
        catch (JsonException)
        {
            // Not a single JSON document — try JSONL.
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    elements.Add(doc.RootElement.Clone());
                }
                catch (JsonException ex)
                {
                    errors.Add($"Line {i + 1}: {ex.Message}");
                }
            }
        }

        var spans = new List<Span>();
        for (var i = 0; i < elements.Count; i++)
        {
            var (span, error) = TraceApi.ParseSpan(elements[i]);
            if (span is null)
                errors.Add($"Span {i + 1}: {error}");
            else
                spans.Add(span);
        }
        return (spans, errors);
    }

    private static JsonObject ToWireJson(Span span)
    {
        var tags = new JsonObject();
        foreach (var (key, value) in span.Tags)
            tags[key] = value;
        return new JsonObject
        {
            ["traceId"] = span.TraceId,
            ["spanId"] = span.SpanId,
            ["parentSpanId"] = span.ParentSpanId is null ? null : JsonValue.Create(span.ParentSpanId),
            ["service"] = span.Service,
            ["operation"] = span.Operation,
            ["startTime"] = span.StartTime.ToString("O"),
            ["durationMs"] = (long)span.Duration.TotalMilliseconds,
            ["status"] = span.Status.ToString().ToLowerInvariant(),
            ["tags"] = tags
        };
    }

    // --- trace -----------------------------------------------------------

    private static async Task<int> TraceAsync(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: tracelens trace <trace-id>");
            return 2;
        }

        var traceId = args[0];
        Trace? trace;
        if (Local(args))
        {
            trace = JsonlTraceStore.Open(DataDir(args)).GetTrace(traceId);
        }
        else
        {
            trace = await FetchTraceAsync(Endpoint(args), traceId);
        }

        if (trace is null)
        {
            Console.Error.WriteLine($"No trace with id {traceId}.");
            return 1;
        }

        Console.WriteLine(Waterfall.Render(trace));
        return 0;
    }

    private static async Task<Trace?> FetchTraceAsync(string endpoint, string traceId)
    {
        try
        {
            using var response = await Http.GetAsync($"{endpoint.TrimEnd('/')}/api/v1/traces/{traceId}");
            if (!response.IsSuccessStatusCode)
                return null;
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            var spans = new List<Span>();
            CollectSpans(doc.RootElement.GetProperty("roots"), spans);
            return new Trace(traceId, spans);
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Could not reach {endpoint}: {ex.Message}");
            return null;
        }
    }

    private static void CollectSpans(JsonElement nodes, List<Span> spans)
    {
        foreach (var node in nodes.EnumerateArray())
        {
            var (span, _) = TraceApi.ParseSpan(node);
            if (span is not null)
                spans.Add(span);
            if (node.TryGetProperty("children", out var children))
                CollectSpans(children, spans);
        }
    }

    // --- search ----------------------------------------------------------

    private static async Task<int> SearchAsync(string[] args)
    {
        IReadOnlyList<TraceSummary>? results;
        if (Local(args))
        {
            var store = JsonlTraceStore.Open(DataDir(args));
            results = store.Search(BuildQuery(args));
        }
        else
        {
            results = await FetchSearchAsync(Endpoint(args), args);
            if (results is null)
                return 1;
        }

        Console.WriteLine($"{"TRACE ID",-34} {"SPANS",5} {"ERRORS",6} {"DURATION",10}  SERVICES");
        foreach (var s in results)
        {
            Console.WriteLine($"{s.TraceId,-34} {s.SpanCount,5} {s.ErrorCount,6} " +
                $"{s.Duration.TotalMilliseconds,9:F0}ms  {string.Join(", ", s.Services)}");
        }
        Console.WriteLine($"{results.Count} trace(s).");
        return 0;
    }

    private static TraceQuery BuildQuery(string[] args)
    {
        SpanStatus? status = null;
        var statusRaw = GetOption(args, "--status", "");
        if (statusRaw.Length > 0 && Enum.TryParse<SpanStatus>(statusRaw, true, out var parsed))
            status = parsed;
        double? minDuration = double.TryParse(GetOption(args, "--min-duration-ms", ""), out var md) ? md : null;
        DateTimeOffset? since = DateTimeOffset.TryParse(GetOption(args, "--since", ""), out var sv) ? sv : null;
        DateTimeOffset? until = DateTimeOffset.TryParse(GetOption(args, "--until", ""), out var uv) ? uv : null;
        var limit = int.TryParse(GetOption(args, "--limit", "50"), out var lv) ? lv : 50;
        return new TraceQuery(
            GetOptionOrNull(args, "--service"),
            GetOptionOrNull(args, "--operation"),
            minDuration, status, since, until, limit);
    }

    private static async Task<IReadOnlyList<TraceSummary>?> FetchSearchAsync(string endpoint, string[] args)
    {
        var query = BuildQuery(args);
        var parts = new List<string>();
        if (query.Service is not null) parts.Add($"service={Uri.EscapeDataString(query.Service)}");
        if (query.Operation is not null) parts.Add($"operation={Uri.EscapeDataString(query.Operation)}");
        if (query.MinDurationMs is not null) parts.Add($"minDurationMs={query.MinDurationMs}");
        if (query.Status is not null) parts.Add($"status={query.Status.ToString()!.ToLowerInvariant()}");
        if (query.Since is not null) parts.Add($"since={Uri.EscapeDataString(query.Since.Value.ToString("O"))}");
        if (query.Until is not null) parts.Add($"until={Uri.EscapeDataString(query.Until.Value.ToString("O"))}");
        parts.Add($"limit={query.Limit}");
        var url = $"{endpoint.TrimEnd('/')}/api/v1/traces?{string.Join("&", parts)}";

        try
        {
            using var response = await Http.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                Console.Error.WriteLine($"Server returned {(int)response.StatusCode}.");
                return null;
            }
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            var results = new List<TraceSummary>();
            foreach (var el in doc.RootElement.GetProperty("traces").EnumerateArray())
            {
                var services = el.GetProperty("services").EnumerateArray()
                    .Select(s => s.GetString()!).ToList();
                results.Add(new TraceSummary(
                    el.GetProperty("traceId").GetString()!,
                    el.GetProperty("spanCount").GetInt32(),
                    el.GetProperty("errorCount").GetInt32(),
                    0,
                    TimeSpan.FromMilliseconds(el.GetProperty("durationMs").GetDouble()),
                    el.GetProperty("startTime").GetDateTimeOffset(),
                    services,
                    el.GetProperty("criticalPath").EnumerateArray()
                        .Select(s => s.GetString()!).ToList()));
            }
            return results;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Could not reach {endpoint}: {ex.Message}");
            return null;
        }
    }

    // --- services --------------------------------------------------------

    private static async Task<int> ServicesAsync(string[] args)
    {
        IReadOnlyList<ServiceStats> stats;
        if (Local(args))
        {
            stats = JsonlTraceStore.Open(DataDir(args)).GetServiceStats();
        }
        else
        {
            try
            {
                using var response = await Http.GetAsync($"{Endpoint(args).TrimEnd('/')}/api/v1/services");
                if (!response.IsSuccessStatusCode)
                {
                    Console.Error.WriteLine($"Server returned {(int)response.StatusCode}.");
                    return 1;
                }
                using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
                stats = doc.RootElement.GetProperty("services").EnumerateArray()
                    .Select(el => new ServiceStats(
                        el.GetProperty("service").GetString()!,
                        el.GetProperty("traceCount").GetInt32(),
                        el.GetProperty("spanCount").GetInt32(),
                        el.GetProperty("errorCount").GetInt32(),
                        el.GetProperty("errorRate").GetDouble(),
                        el.GetProperty("p50Ms").GetDouble(),
                        el.GetProperty("p95Ms").GetDouble(),
                        el.GetProperty("p99Ms").GetDouble()))
                    .ToList();
            }
            catch (HttpRequestException ex)
            {
                Console.Error.WriteLine($"Could not reach {Endpoint(args)}: {ex.Message}");
                return 1;
            }
        }

        Console.WriteLine($"{"SERVICE",-16} {"TRACES",6} {"SPANS",6} {"ERRORS",6} {"ERR%",6} {"P50",7} {"P95",7} {"P99",7}");
        foreach (var s in stats)
        {
            Console.WriteLine($"{s.Service,-16} {s.TraceCount,6} {s.SpanCount,6} {s.ErrorCount,6} " +
                $"{s.ErrorRate * 100,5:F1}% {s.P50Ms,6:F0}ms {s.P95Ms,6:F0}ms {s.P99Ms,6:F0}ms");
        }
        return 0;
    }

    // --- prune -----------------------------------------------------------

    private static async Task<int> PruneAsync(string[] args)
    {
        var beforeRaw = GetOption(args, "--before", "");
        if (!DateTimeOffset.TryParse(beforeRaw, out var before))
        {
            Console.Error.WriteLine("Usage: tracelens prune --before <ISO 8601 timestamp>");
            return 2;
        }

        if (Local(args))
        {
            var pruned = JsonlTraceStore.Open(DataDir(args)).Prune(before);
            Console.WriteLine($"Pruned {pruned} trace(s) ending before {before:O}.");
            return 0;
        }

        try
        {
            var response = await Http.PostAsJsonAsync(
                $"{Endpoint(args).TrimEnd('/')}/api/v1/admin/prune",
                new { before = before.ToString("O") });
            var body = await response.Content.ReadAsStringAsync();
            Console.WriteLine(response.IsSuccessStatusCode
                ? $"Server: {body}"
                : $"Server returned {(int)response.StatusCode}: {body}");
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Could not reach {Endpoint(args)}: {ex.Message}");
            return 1;
        }
    }

    // --- demo ------------------------------------------------------------

    private static async Task<int> DemoAsync(string[] args)
    {
        var spans = DemoTrace.Build(DateTimeOffset.UtcNow);
        if (Local(args))
        {
            var store = JsonlTraceStore.Open(DataDir(args));
            var result = store.Ingest(spans);
            Console.WriteLine($"Demo trace stored locally: {result.Accepted} spans. " +
                $"Try: tracelens trace {DemoTrace.TraceId} --local --data {DataDir(args)}");
            return 0;
        }

        var payload = new { spans = spans.Select(ToWireJson) };
        try
        {
            var response = await Http.PostAsJsonAsync(
                $"{Endpoint(args).TrimEnd('/')}/api/v1/spans", payload);
            Console.WriteLine(response.IsSuccessStatusCode
                ? $"Demo trace ingested. Try: tracelens trace {DemoTrace.TraceId}"
                : $"Server returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Could not reach {Endpoint(args)}: {ex.Message}");
            return 1;
        }
    }

    // --- option helpers --------------------------------------------------

    private static string GetOption(string[] args, string name, string fallback)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name)
                return args[i + 1];
        return fallback;
    }

    private static string? GetOptionOrNull(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name)
                return args[i + 1];
        return null;
    }

    private static bool HasFlag(string[] args, string name) =>
        args.Any(a => a == name);
}
