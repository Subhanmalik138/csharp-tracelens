using TraceLens.Core;

namespace TraceLens.Server;

/// <summary>
/// The HTTP transport for the trace store, built on Kestrel minimal APIs.
/// All decisions live in <see cref="TraceApi"/> (unit-testable without a
/// socket); this class only maps results onto HTTP responses and owns the
/// process lifecycle: store recovery, periodic checkpoints, graceful stop.
///
/// Endpoints:
///   GET  /health                  — liveness + trace/span counts
///   POST /api/v1/spans            — ingest a batch {"spans": [...]}
///   GET  /api/v1/traces           — search (?service=&amp;operation=&amp;minDurationMs=&amp;status=&amp;since=&amp;until=&amp;limit=)
///   GET  /api/v1/traces/{id}      — one trace as a nested call tree
///   GET  /api/v1/services         — per-service latency + error stats
///   POST /api/v1/admin/prune      — {"before": "..."} drops old traces
/// </summary>
public static class ServerHost
{
    public static WebApplication CreateApp(ITraceStore store, string bindAddress, int port)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{bindAddress}:{port}");
        var app = builder.Build();

        app.MapGet("/health", () => ToIResult(TraceApi.Health(store)));

        app.MapPost("/api/v1/spans",
            async (HttpRequest request) =>
            {
                using var doc = await System.Text.Json.JsonDocument.ParseAsync(request.Body);
                return ToIResult(TraceApi.Ingest(store, doc.RootElement.Clone()));
            });

        app.MapGet("/api/v1/traces/{traceId}",
            (string traceId) => ToIResult(TraceApi.GetTrace(store, traceId)));

        app.MapGet("/api/v1/traces",
            (HttpRequest request) =>
            {
                var q = request.Query;
                SpanStatus? status = null;
                if (q.TryGetValue("status", out var statusRaw)
                    && Enum.TryParse<SpanStatus>(statusRaw, ignoreCase: true, out var parsed))
                    status = parsed;
                double? minDuration = q.TryGetValue("minDurationMs", out var md)
                    && double.TryParse(md, out var mdv) ? mdv : null;
                DateTimeOffset? since = q.TryGetValue("since", out var s)
                    && DateTimeOffset.TryParse(s, out var sv) ? sv : null;
                DateTimeOffset? until = q.TryGetValue("until", out var u)
                    && DateTimeOffset.TryParse(u, out var uv) ? uv : null;
                var limit = q.TryGetValue("limit", out var l)
                    && int.TryParse(l, out var lv) ? lv : 50;
                return ToIResult(TraceApi.Search(store, new TraceQuery(
                    q.TryGetValue("service", out var svc) ? svc.ToString() : null,
                    q.TryGetValue("operation", out var op) ? op.ToString() : null,
                    minDuration, status, since, until, limit)));
            });

        app.MapGet("/api/v1/services", () => ToIResult(TraceApi.Services(store)));

        app.MapPost("/api/v1/admin/prune",
            async (HttpRequest request) =>
            {
                using var doc = await System.Text.Json.JsonDocument.ParseAsync(request.Body);
                return ToIResult(TraceApi.Prune(store, doc.RootElement.Clone()));
            });

        return app;
    }

    private static IResult ToIResult(TraceApi.Result result) =>
        result.Body is null
            ? Results.StatusCode(result.StatusCode)
            : Results.Json(result.Body, statusCode: result.StatusCode);

    /// <summary>
    /// Parses CLI args (--port, --data, --bind, --sample-rate), recovers the
    /// store, and serves until cancelled. Checkpoints every 60 seconds and
    /// once more on graceful shutdown.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var port = GetOption(args, "--port", Environment.GetEnvironmentVariable("TRACELENS_PORT") ?? "5317");
        var dataDir = GetOption(args, "--data", Environment.GetEnvironmentVariable("TRACELENS_DATA") ?? "tracelens-data");
        var bind = GetOption(args, "--bind", "127.0.0.1");
        var sampleRate = GetOption(args, "--sample-rate", Environment.GetEnvironmentVariable("TRACELENS_SAMPLE_RATE") ?? "1");

        if (!int.TryParse(port, out var portNumber) || portNumber is < 1 or > 65535)
        {
            Console.Error.WriteLine($"Invalid --port '{port}'.");
            return 2;
        }
        if (!double.TryParse(sampleRate, out var rate) || rate is < 0 or > 1)
        {
            Console.Error.WriteLine($"Invalid --sample-rate '{sampleRate}' (0 to 1).");
            return 2;
        }

        var store = JsonlTraceStore.Open(dataDir, new Sampler(rate));
        Console.WriteLine($"TraceLens recovered {store.TraceCount} traces ({store.SpanCount} spans) from {dataDir}.");
        Console.WriteLine($"Listening on http://{bind}:{portNumber} (sample rate {rate}).");

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        _ = Task.Run(async () =>
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                store.Checkpoint();
        }, cancellationToken);

        try
        {
            var app = CreateApp(store, bind, portNumber);
            await app.RunAsync(cancellationToken);
        }
        finally
        {
            store.Checkpoint();
            Console.WriteLine("Checkpointed. Goodbye.");
        }

        return 0;
    }

    private static string GetOption(string[] args, string name, string fallback)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name)
                return args[i + 1];
        return fallback;
    }
}
