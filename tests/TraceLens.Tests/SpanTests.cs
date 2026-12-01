using TraceLens.Core;
using Xunit;

namespace TraceLens.Tests;

public class SpanTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 19, 0, 0, TimeSpan.Zero);

    private static Span Valid() => new(
        "aa11bb22cc33dd44ee55ff6677889900",
        "1000000000000001",
        null,
        "api",
        "POST /orders",
        Now,
        TimeSpan.FromMilliseconds(120),
        SpanStatus.Ok);

    [Fact]
    public void Valid_span_has_no_errors()
    {
        Assert.Empty(Valid().Validate());
        Assert.True(Valid().IsValid);
    }

    [Fact]
    public void TraceId_must_be_32_lowercase_hex()
    {
        Assert.Contains((Valid() with { TraceId = "short" }).Validate(), e => e.Contains("TraceId"));
        Assert.Contains((Valid() with { TraceId = "AA11BB22CC33DD44EE55FF6677889900" }).Validate(), e => e.Contains("TraceId"));
        Assert.Contains((Valid() with { TraceId = "zz11bb22cc33dd44ee55ff6677889900" }).Validate(), e => e.Contains("TraceId"));
    }

    [Fact]
    public void SpanId_must_be_16_lowercase_hex()
    {
        Assert.Contains((Valid() with { SpanId = "abc" }).Validate(), e => e.Contains("SpanId"));
    }

    [Fact]
    public void Parent_must_be_valid_hex_and_not_self()
    {
        Assert.Contains((Valid() with { ParentSpanId = "xyz" }).Validate(), e => e.Contains("ParentSpanId"));
        Assert.Contains((Valid() with { ParentSpanId = "1000000000000001" }).Validate(), e => e.Contains("own parent"));
    }

    [Fact]
    public void Empty_service_or_operation_is_invalid()
    {
        Assert.Contains((Valid() with { Service = "  " }).Validate(), e => e.Contains("Service"));
        Assert.Contains((Valid() with { Operation = "" }).Validate(), e => e.Contains("Operation"));
    }

    [Fact]
    public void Negative_duration_is_invalid()
    {
        Assert.Contains((Valid() with { Duration = TimeSpan.FromMilliseconds(-1) }).Validate(), e => e.Contains("Duration"));
    }

    [Fact]
    public void EndTime_is_start_plus_duration()
    {
        Assert.Equal(Now.AddMilliseconds(120), Valid().EndTime);
    }
}
