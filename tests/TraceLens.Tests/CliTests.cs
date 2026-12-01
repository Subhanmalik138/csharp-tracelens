using TraceLens.Cli;
using TraceLens.Core;
using Xunit;

namespace TraceLens.Tests;

public class CliTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tracelens-cli-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Demo_trace_has_a_failed_payment_with_errors_propagated_up()
    {
        var spans = DemoTrace.Build(new DateTimeOffset(2026, 12, 1, 19, 0, 0, TimeSpan.Zero));
        var trace = new Trace(DemoTrace.TraceId, spans);
        Assert.Equal(7, trace.Spans.Count);
        Assert.Single(trace.Roots);
        Assert.Equal("frontend", trace.Roots[0].Span.Service);
        // payment failed; the error propagates to the api span and the root.
        Assert.Equal(3, trace.Spans.Count(s => s.Status == SpanStatus.Error));
        Assert.Contains(trace.CriticalPath(), p => p.StartsWith("frontend:"));
    }

    [Fact]
    public void Waterfall_shows_services_operations_and_error_markers()
    {
        var spans = DemoTrace.Build(new DateTimeOffset(2026, 12, 1, 19, 0, 0, TimeSpan.Zero));
        var rendered = Waterfall.Render(new Trace(DemoTrace.TraceId, spans));
        Assert.Contains("frontend:GET /checkout", rendered);
        Assert.Contains("payments:Charge card", rendered);
        Assert.Contains("[ERR]", rendered);
        Assert.Contains("critical path:", rendered);
    }

    [Fact]
    public void ReadSpansFile_accepts_jsonl_and_json_arrays()
    {
        var jsonl = Path.Combine(_dir, "spans.jsonl");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(jsonl, """
            {"traceId": "aa11bb22cc33dd44ee55ff6677889900", "spanId": "1000000000000001", "service": "api", "operation": "GET /x", "startTime": "2026-12-01T19:00:00Z", "durationMs": 10}
            {"traceId": "aa11bb22cc33dd44ee55ff6677889900", "spanId": "1000000000000002", "service": "db", "operation": "SELECT", "startTime": "2026-12-01T19:00:00Z", "durationMs": 5}
            """);
        var (spans, errors) = TraceLens.Cli.Cli.ReadSpansFile(jsonl);
        Assert.Empty(errors);
        Assert.Equal(2, spans.Count);

        var array = Path.Combine(_dir, "spans.json");
        File.WriteAllText(array, """
            [{"traceId": "aa11bb22cc33dd44ee55ff6677889900", "spanId": "1000000000000001", "service": "api", "operation": "GET /x", "startTime": "2026-12-01T19:00:00Z", "durationMs": 10}]
            """);
        var (spans2, errors2) = TraceLens.Cli.Cli.ReadSpansFile(array);
        Assert.Empty(errors2);
        Assert.Single(spans2);
    }

    [Fact]
    public void ReadSpansFile_reports_bad_lines_instead_of_crashing()
    {
        Directory.CreateDirectory(_dir);
        var bad = Path.Combine(_dir, "bad.jsonl");
        File.WriteAllText(bad, """
            {"traceId": "aa11bb22cc33dd44ee55ff6677889900", "spanId": "1000000000000001", "service": "api", "operation": "GET /x", "startTime": "2026-12-01T19:00:00Z", "durationMs": 10}
            this is not json
            """);
        var (spans, errors) = TraceLens.Cli.Cli.ReadSpansFile(bad);
        Assert.Single(spans);
        Assert.NotEmpty(errors);
    }
}
