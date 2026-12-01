using System.Text.Json;
using TraceLens.Core;
using TraceLens.Server;
using Xunit;

namespace TraceLens.Tests;

public class ApiTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tracelens-api-test-" + Guid.NewGuid().ToString("N"));

    private ITraceStore Store() => JsonlTraceStore.Open(_dir);

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private const string Batch = """
        {"spans": [
          {"traceId": "aa11bb22cc33dd44ee55ff6677889900", "spanId": "1000000000000001",
           "service": "api", "operation": "GET /x", "startTime": "2026-12-01T19:00:00Z",
           "durationMs": 120, "status": "ok"},
          {"traceId": "aa11bb22cc33dd44ee55ff6677889900", "spanId": "1000000000000002",
           "parentSpanId": "1000000000000001", "service": "db", "operation": "SELECT",
           "startTime": "2026-12-01T19:00:00.010Z", "durationMs": 40, "status": "error",
           "tags": {"db.statement": "SELECT 1"}}
        ]}
        """;

    [Fact]
    public void Ingest_valid_batch_returns_202_with_counts()
    {
        var result = TraceApi.Ingest(Store(), Json(Batch));
        Assert.Equal(202, result.StatusCode);
        var json = JsonSerializer.Serialize(result.Body);
        Assert.Contains("\"accepted\":2", json);
    }

    [Fact]
    public void Ingest_rejects_a_batch_with_one_bad_span()
    {
        const string bad = """
            {"spans": [
              {"traceId": "aa11bb22cc33dd44ee55ff6677889900", "spanId": "1000000000000001",
               "service": "api", "operation": "GET /x", "startTime": "2026-12-01T19:00:00Z", "durationMs": 120},
              {"traceId": "bad", "spanId": "1000000000000002",
               "service": "db", "operation": "SELECT", "startTime": "2026-12-01T19:00:00Z", "durationMs": 40}
            ]}
            """;
        var store = Store();
        var result = TraceApi.Ingest(store, Json(bad));
        Assert.Equal(400, result.StatusCode);
        Assert.Equal(0, store.TraceCount);
    }

    [Fact]
    public void Ingest_requires_a_spans_array()
    {
        var result = TraceApi.Ingest(Store(), Json("{}"));
        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public void GetTrace_returns_nested_tree_and_404_when_missing()
    {
        var store = Store();
        TraceApi.Ingest(store, Json(Batch));

        var found = TraceApi.GetTrace(store, "aa11bb22cc33dd44ee55ff6677889900");
        Assert.Equal(200, found.StatusCode);
        var json = JsonSerializer.Serialize(found.Body);
        Assert.Contains("SELECT", json);
        Assert.Contains("criticalPath", json);

        Assert.Equal(404, TraceApi.GetTrace(store, "bb11bb22cc33dd44ee55ff6677889900").StatusCode);
        Assert.Equal(400, TraceApi.GetTrace(store, "not-hex").StatusCode);
    }

    [Fact]
    public void Search_and_services_reflect_ingested_data()
    {
        var store = Store();
        TraceApi.Ingest(store, Json(Batch));

        var search = TraceApi.Search(store, new TraceQuery(Service: "db"));
        Assert.Equal(200, search.StatusCode);
        Assert.Contains("\"count\":1", JsonSerializer.Serialize(search.Body));

        var services = TraceApi.Services(store);
        Assert.Equal(200, services.StatusCode);
        var json = JsonSerializer.Serialize(services.Body);
        Assert.Contains("\"service\":\"api\"", json);
        Assert.Contains("\"service\":\"db\"", json);
    }

    [Fact]
    public void Prune_requires_a_before_timestamp()
    {
        var store = Store();
        Assert.Equal(400, TraceApi.Prune(store, Json("{}")).StatusCode);
        var ok = TraceApi.Prune(store, Json("{\"before\": \"2026-12-02T00:00:00Z\"}"));
        Assert.Equal(200, ok.StatusCode);
    }

    [Fact]
    public void Health_reports_counts()
    {
        var store = Store();
        TraceApi.Ingest(store, Json(Batch));
        var health = TraceApi.Health(store);
        Assert.Equal(200, health.StatusCode);
        Assert.Contains("\"traces\":1", JsonSerializer.Serialize(health.Body));
        Assert.Contains("\"spans\":2", JsonSerializer.Serialize(health.Body));
    }
}
