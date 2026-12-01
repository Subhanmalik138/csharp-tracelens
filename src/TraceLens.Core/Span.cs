namespace TraceLens.Core;

/// <summary>A span's outcome. Error spans are what an operator looks for first.</summary>
public enum SpanStatus
{
    Unset,
    Ok,
    Error
}

/// <summary>
/// One timed unit of work inside a distributed trace, modelled on the
/// OpenTelemetry span: a 128-bit trace id shared by the whole request, a
/// 64-bit span id unique to this unit, and an optional parent link that
/// lets the backend rebuild the call tree.
/// </summary>
public sealed record Span(
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string Service,
    string Operation,
    DateTimeOffset StartTime,
    TimeSpan Duration,
    SpanStatus Status = SpanStatus.Unset,
    IReadOnlyDictionary<string, string>? Tags = null)
{
    public IReadOnlyDictionary<string, string> Tags { get; init; } =
        Tags ?? new Dictionary<string, string>();

    public DateTimeOffset EndTime => StartTime + Duration;

    /// <summary>Validates the span. Returns every problem found; empty means valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (!IsHex(TraceId, 32))
            errors.Add($"TraceId '{TraceId}' must be 32 lowercase hex characters.");
        if (!IsHex(SpanId, 16))
            errors.Add($"SpanId '{SpanId}' must be 16 lowercase hex characters.");
        if (ParentSpanId is not null && !IsHex(ParentSpanId, 16))
            errors.Add($"ParentSpanId '{ParentSpanId}' must be 16 lowercase hex characters.");
        if (ParentSpanId == SpanId)
            errors.Add("A span cannot be its own parent.");
        if (string.IsNullOrWhiteSpace(Service))
            errors.Add("Service must not be empty.");
        if (string.IsNullOrWhiteSpace(Operation))
            errors.Add("Operation must not be empty.");
        if (Duration < TimeSpan.Zero)
            errors.Add("Duration must not be negative.");
        if (Duration > TimeSpan.FromHours(24))
            errors.Add("Duration over 24 hours is implausible; check the clock source.");
        foreach (var (key, value) in Tags)
        {
            if (string.IsNullOrWhiteSpace(key))
                errors.Add("Tag keys must not be empty.");
            if (value is null)
                errors.Add($"Tag '{key}' has a null value.");
        }

        return errors;
    }

    public bool IsValid => Validate().Count == 0;

    private static bool IsHex(string? value, int length)
    {
        if (value is null || value.Length != length)
            return false;
        foreach (var c in value)
        {
            var isHex = c is >= '0' and <= '9' or >= 'a' and <= 'f';
            if (!isHex)
                return false;
        }
        return true;
    }
}
