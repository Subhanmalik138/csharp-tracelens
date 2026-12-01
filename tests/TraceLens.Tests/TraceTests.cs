using TraceLens.Core;
using Xunit;

namespace TraceLens.Tests;

public class TraceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 19, 0, 0, TimeSpan.Zero);
    private const string TraceId = "aa11bb22cc33dd44ee55ff6677889900";

    private static Span S(string spanId, string? parent, string service, string op, int startMs, int durMs,
        SpanStatus status = SpanStatus.Ok) =>
        new(TraceId, spanId, parent, service, op, T0.AddMilliseconds(startMs), TimeSpan.FromMilliseconds(durMs), status);

    [Fact]
    public void Children_link_to_parents_and_order_by_start_time()
    {
        var trace = new Trace(TraceId, new[]
        {
            S("0000000000000003", "0000000000000001", "db", "SELECT", 50, 10),
            S("0000000000000001", null, "api", "GET /x", 0, 100),
            S("0000000000000002", "0000000000000001", "auth", "Check", 10, 20),
        });

        Assert.Single(trace.Roots);
        Assert.Equal("GET /x", trace.Roots[0].Span.Operation);
        Assert.Equal(new[] { "Check", "SELECT" },
            trace.Roots[0].Children.Select(c => c.Span.Operation));
    }

    [Fact]
    public void Orphan_spans_become_roots_instead_of_dropped()
    {
        var trace = new Trace(TraceId, new[]
        {
            S("0000000000000001", null, "api", "GET /x", 0, 100),
            S("0000000000000002", "9999999999999999", "db", "SELECT", 10, 20),
        });

        Assert.Equal(2, trace.Roots.Count);
        Assert.Equal(2, trace.Spans.Count);
    }

    [Fact]
    public void Self_parent_is_treated_as_root()
    {
        var trace = new Trace(TraceId, new[]
        {
            S("0000000000000001", "0000000000000001", "api", "GET /x", 0, 100),
        });
        Assert.Single(trace.Roots);
    }

    [Fact]
    public void Duration_spans_earliest_start_to_latest_end()
    {
        var trace = new Trace(TraceId, new[]
        {
            S("0000000000000001", null, "api", "GET /x", 10, 100),
            S("0000000000000002", "0000000000000001", "db", "SELECT", 120, 30),
        });
        Assert.Equal(140, trace.Duration.TotalMilliseconds);
    }

    [Fact]
    public void Critical_path_is_the_longest_root_to_leaf_chain()
    {
        var trace = new Trace(TraceId, new[]
        {
            S("0000000000000001", null, "api", "GET /x", 0, 100),
            S("0000000000000002", "0000000000000001", "auth", "Check", 5, 10),
            S("0000000000000003", "0000000000000001", "db", "SELECT", 20, 80),
            S("0000000000000004", "0000000000000003", "cache", "GET key", 25, 5),
        });

        Assert.Equal(new[] { "api:GET /x", "db:SELECT", "cache:GET key" }, trace.CriticalPath());
    }

    [Fact]
    public void Summary_counts_errors_and_services()
    {
        var trace = new Trace(TraceId, new[]
        {
            S("0000000000000001", null, "api", "GET /x", 0, 100, SpanStatus.Error),
            S("0000000000000002", "0000000000000001", "db", "SELECT", 10, 20),
        });
        var summary = trace.Summarize();
        Assert.Equal(2, summary.SpanCount);
        Assert.Equal(1, summary.ErrorCount);
        Assert.Equal(new[] { "api", "db" }, summary.Services);
    }
}

public class SamplerTests
{
    [Fact]
    public void Rate_one_keeps_everything_and_zero_drops_everything()
    {
        Assert.True(new Sampler(1.0).ShouldSample("aa11bb22cc33dd44ee55ff6677889900"));
        Assert.False(new Sampler(0.0).ShouldSample("aa11bb22cc33dd44ee55ff6677889900"));
    }

    [Fact]
    public void Same_trace_id_always_gets_the_same_decision()
    {
        var sampler = new Sampler(0.5);
        const string id = "aa11bb22cc33dd44ee55ff6677889900";
        var first = sampler.ShouldSample(id);
        for (var i = 0; i < 20; i++)
            Assert.Equal(first, sampler.ShouldSample(id));
    }

    [Fact]
    public void Half_rate_samples_roughly_half_of_many_traces()
    {
        var sampler = new Sampler(0.5);
        var kept = 0;
        const int total = 2000;
        for (var i = 0; i < total; i++)
            if (sampler.ShouldSample($"trace-{i:D6}".PadLeft(32, '0')))
                kept++;
        Assert.InRange(kept, 850, 1150);
    }

    [Fact]
    public void Out_of_range_rate_throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Sampler(-0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Sampler(1.1));
    }
}

public class PercentileTests
{
    [Fact]
    public void Nearest_rank_percentiles()
    {
        var values = Enumerable.Range(1, 100).Select(i => (double)i).ToList();
        Assert.Equal(50, Percentiles.P50(values));
        Assert.Equal(95, Percentiles.P95(values));
        Assert.Equal(99, Percentiles.P99(values));
    }

    [Fact]
    public void Empty_input_returns_zero()
    {
        Assert.Equal(0, Percentiles.P95(Array.Empty<double>()));
    }
}
