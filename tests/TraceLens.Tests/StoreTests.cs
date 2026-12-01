using TraceLens.Core;
using Xunit;

namespace TraceLens.Tests;

public class StoreTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 19, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tracelens-test-" + Guid.NewGuid().ToString("N"));

    private static Span S(string traceId, string spanId, string? parent, string service, int startMs, int durMs,
        SpanStatus status = SpanStatus.Ok) =>
        new(traceId, spanId, parent, service, "op-" + service, T0.AddMilliseconds(startMs),
            TimeSpan.FromMilliseconds(durMs), status);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Ingest_and_get_round_trip()
    {
        var store = JsonlTraceStore.Open(_dir);
        var result = store.Ingest(new[]
        {
            S("aa11bb22cc33dd44ee55ff6677889900", "1000000000000001", null, "api", 0, 100),
            S("aa11bb22cc33dd44ee55ff6677889900", "1000000000000002", "1000000000000001", "db", 10, 20),
        });

        Assert.Equal(2, result.Accepted);
        Assert.Equal(1, store.TraceCount);
        Assert.Equal(2, store.SpanCount);
        var trace = store.GetTrace("aa11bb22cc33dd44ee55ff6677889900");
        Assert.NotNull(trace);
        Assert.Equal(2, trace!.Spans.Count);
    }

    [Fact]
    public void Invalid_spans_are_rejected_and_counted()
    {
        var store = JsonlTraceStore.Open(_dir);
        var bad = (S("aa11bb22cc33dd44ee55ff6677889900", "1000000000000001", null, "api", 0, 100)
            with { Duration = TimeSpan.FromMilliseconds(-5) });
        var result = store.Ingest(new[] { bad });
        Assert.Equal(0, result.Accepted);
        Assert.Equal(1, result.Invalid);
        Assert.Equal(0, store.TraceCount);
    }

    [Fact]
    public void Zero_sample_rate_drops_everything_and_remembers_the_trace()
    {
        var store = JsonlTraceStore.Open(_dir, new Sampler(0.0));
        var traceId = "aa11bb22cc33dd44ee55ff6677889900";
        var first = store.Ingest(new[] { S(traceId, "1000000000000001", null, "api", 0, 100) });
        var second = store.Ingest(new[] { S(traceId, "1000000000000002", "1000000000000001", "db", 10, 20) });
        Assert.Equal(1, first.SampledOut);
        Assert.Equal(1, second.SampledOut);
        Assert.Equal(0, store.TraceCount);
    }

    [Fact]
    public void Reopen_recovers_spans_from_the_journal()
    {
        var store = JsonlTraceStore.Open(_dir);
        store.Ingest(new[] { S("aa11bb22cc33dd44ee55ff6677889900", "1000000000000001", null, "api", 0, 100) });

        var reopened = JsonlTraceStore.Open(_dir);
        Assert.Equal(1, reopened.TraceCount);
        Assert.Equal(1, reopened.SpanCount);
        Assert.NotNull(reopened.GetTrace("aa11bb22cc33dd44ee55ff6677889900"));
    }

    [Fact]
    public void Checkpoint_snapshot_recovers_without_the_journal()
    {
        var store = JsonlTraceStore.Open(_dir);
        store.Ingest(new[] { S("aa11bb22cc33dd44ee55ff6677889900", "1000000000000001", null, "api", 0, 100) });
        store.Checkpoint();
        File.Delete(Path.Combine(_dir, "spans.jsonl"));

        var reopened = JsonlTraceStore.Open(_dir);
        Assert.Equal(1, reopened.TraceCount);
    }

    [Fact]
    public void Torn_final_journal_line_is_truncated_on_recovery()
    {
        var store = JsonlTraceStore.Open(_dir);
        store.Ingest(new[] { S("aa11bb22cc33dd44ee55ff6677889900", "1000000000000001", null, "api", 0, 100) });
        File.AppendAllText(Path.Combine(_dir, "spans.jsonl"), "{\"seq\":999,\"traceId\":\"abc");

        var reopened = JsonlTraceStore.Open(_dir);
        Assert.Equal(1, reopened.TraceCount);
        Assert.Equal(1, reopened.SpanCount);
        // The torn bytes are gone, so a second reopen is stable too.
        var reopenedAgain = JsonlTraceStore.Open(_dir);
        Assert.Equal(1, reopenedAgain.TraceCount);
    }

    [Fact]
    public void Search_filters_by_service_status_and_duration()
    {
        var store = JsonlTraceStore.Open(_dir);
        store.Ingest(new[]
        {
            S("aa11bb22cc33dd44ee55ff6677889900", "1000000000000001", null, "api", 0, 100),
            S("bb11bb22cc33dd44ee55ff6677889900", "2000000000000001", null, "web", 0, 500, SpanStatus.Error),
        });

        Assert.Single(store.Search(new TraceQuery(Service: "api")));
        Assert.Single(store.Search(new TraceQuery(Status: SpanStatus.Error)));
        Assert.Single(store.Search(new TraceQuery(MinDurationMs: 200)));
        Assert.Equal(2, store.Search(new TraceQuery()).Count);
        Assert.Empty(store.Search(new TraceQuery(Service: "nope")));
    }

    [Fact]
    public void Service_stats_include_percentiles_and_error_rate()
    {
        var store = JsonlTraceStore.Open(_dir);
        var spans = Enumerable.Range(0, 10)
            .Select(i => S("aa11bb22cc33dd44ee55ff6677889900", $"10000000000000{i:X2}", null, "api", i * 10, (i + 1) * 10,
                i == 9 ? SpanStatus.Error : SpanStatus.Ok))
            .ToArray();
        store.Ingest(spans);

        var stats = store.GetServiceStats();
        Assert.Single(stats);
        Assert.Equal("api", stats[0].Service);
        Assert.Equal(10, stats[0].SpanCount);
        Assert.Equal(1, stats[0].ErrorCount);
        Assert.Equal(0.1, stats[0].ErrorRate, precision: 3);
        Assert.Equal(50, stats[0].P50Ms);
        Assert.Equal(100, stats[0].P99Ms);
    }

    [Fact]
    public void Prune_removes_only_traces_ending_before_the_cutoff()
    {
        var store = JsonlTraceStore.Open(_dir);
        store.Ingest(new[]
        {
            S("aa11bb22cc33dd44ee55ff6677889900", "1000000000000001", null, "api", 0, 100),
            S("bb11bb22cc33dd44ee55ff6677889900", "2000000000000001", null, "web", 3_600_000, 100),
        });

        var pruned = store.Prune(T0.AddHours(1));
        Assert.Equal(1, pruned);
        Assert.Null(store.GetTrace("aa11bb22cc33dd44ee55ff6677889900"));
        Assert.NotNull(store.GetTrace("bb11bb22cc33dd44ee55ff6677889900"));
    }
}
