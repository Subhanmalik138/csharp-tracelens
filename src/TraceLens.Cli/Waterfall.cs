using TraceLens.Core;

namespace TraceLens.Cli;

/// <summary>Renders a trace as an ASCII waterfall in the terminal.</summary>
public static class Waterfall
{
    private const int BarWidth = 36;

    public static string Render(Trace trace)
    {
        var summary = trace.Summarize();
        var lines = new List<string>
        {
            $"trace {trace.TraceId} — {summary.SpanCount} spans, " +
            $"{summary.Duration.TotalMilliseconds:F0}ms, {summary.ErrorCount} error(s)",
            $"services: {string.Join(", ", summary.Services)}",
            $"critical path: {string.Join(" → ", summary.CriticalPath)}",
            string.Empty
        };

        foreach (var root in trace.Roots)
            RenderNode(root, trace.StartTime, trace.Duration, prefix: "", isLast: true, lines);

        return string.Join(Environment.NewLine, lines);
    }

    private static void RenderNode(
        TraceNode node,
        DateTimeOffset traceStart,
        TimeSpan traceDuration,
        string prefix,
        bool isLast,
        List<string> lines)
    {
        var span = node.Span;
        var offsetMs = (span.StartTime - traceStart).TotalMilliseconds;
        var totalMs = Math.Max(traceDuration.TotalMilliseconds, 1);
        var barStart = (int)Math.Round(offsetMs / totalMs * BarWidth);
        var barLength = Math.Max(1, (int)Math.Round(span.Duration.TotalMilliseconds / totalMs * BarWidth));
        var bar = new string(' ', Math.Min(barStart, BarWidth))
            + new string(span.Status == SpanStatus.Error ? '!' : '█',
                Math.Min(barLength, BarWidth - Math.Min(barStart, BarWidth)));

        var marker = span.Status == SpanStatus.Error ? "[ERR] " : string.Empty;
        var label = $"{marker}{span.Service}:{span.Operation}";
        lines.Add($"{prefix}{(isLast ? "└─ " : "├─ ")}{label,-42} {span.Duration.TotalMilliseconds,7:F0}ms {bar}");

        var childPrefix = prefix + (isLast ? "   " : "│  ");
        for (var i = 0; i < node.Children.Count; i++)
            RenderNode(node.Children[i], traceStart, traceDuration,
                childPrefix, i == node.Children.Count - 1, lines);
    }
}
