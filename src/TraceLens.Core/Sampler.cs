using System.Security.Cryptography;

namespace TraceLens.Core;

/// <summary>
/// Deterministic head sampling: the same trace id always gets the same
/// decision, so a sampled-in trace is complete instead of half missing.
/// The decision hashes the trace id (SHA-256, first 8 bytes) and compares
/// against the configured rate — no per-process RNG state, no surprises
/// across restarts.
/// </summary>
public sealed class Sampler
{
    private readonly double _rate;

    /// <param name="rate">Fraction of traces to keep, 0.0 (drop all) to 1.0 (keep all).</param>
    public Sampler(double rate)
    {
        if (rate is < 0.0 or > 1.0)
            throw new ArgumentOutOfRangeException(nameof(rate), "Sampling rate must be between 0 and 1.");
        _rate = rate;
    }

    public double Rate => _rate;

    public bool ShouldSample(string traceId)
    {
        if (_rate >= 1.0) return true;
        if (_rate <= 0.0) return false;

        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(traceId));
        var value = BitConverter.ToUInt64(hash, 0);
        var fraction = (double)value / ulong.MaxValue;
        return fraction < _rate;
    }
}

/// <summary>Nearest-rank percentiles over millisecond durations.</summary>
public static class Percentiles
{
    public static double P50(IReadOnlyList<double> values) => At(values, 50);
    public static double P95(IReadOnlyList<double> values) => At(values, 95);
    public static double P99(IReadOnlyList<double> values) => At(values, 99);

    public static double At(IReadOnlyList<double> values, double percentile)
    {
        if (values.Count == 0)
            return 0;
        if (percentile is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percentile));

        var sorted = values.OrderBy(v => v).ToList();
        var rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Count);
        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }
}
