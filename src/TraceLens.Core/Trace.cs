namespace TraceLens.Core;

/// <summary>One node of a trace's call tree: a span plus its children, start-ordered.</summary>
public sealed record TraceNode(Span Span, IReadOnlyList<TraceNode> Children)
{
    /// <summary>Wall-clock span of this subtree: earliest start to latest end.</summary>
    public TimeSpan SubtreeDuration
    {
        get
        {
            var start = Span.StartTime;
            var end = Span.EndTime;
            foreach (var child in Children)
            {
                if (child.Span.StartTime < start) start = child.Span.StartTime;
                if (child.SubtreeEnd > end) end = child.SubtreeEnd;
            }
            return end - start;
        }
    }

    public DateTimeOffset SubtreeEnd
    {
        get
        {
            var end = Span.EndTime;
            foreach (var child in Children)
                if (child.SubtreeEnd > end) end = child.SubtreeEnd;
            return end;
        }
    }
}

/// <summary>Summary numbers computed over a whole trace.</summary>
public sealed record TraceSummary(
    string TraceId,
    int SpanCount,
    int ErrorCount,
    int RootServiceCount,
    TimeSpan Duration,
    DateTimeOffset StartTime,
    IReadOnlyList<string> Services,
    IReadOnlyList<string> CriticalPath);

/// <summary>
/// A complete trace: every span sharing one trace id, assembled into a call
/// tree. Real-world ingest is messy — spans arrive out of order, parents can
/// be missing (the parent was sampled out or never reported) — so orphans
/// become roots instead of being dropped, and children are ordered by start
/// time so the waterfall reads chronologically.
/// </summary>
public sealed class Trace
{
    public string TraceId { get; }
    public IReadOnlyList<Span> Spans { get; }
    public IReadOnlyList<TraceNode> Roots { get; }

    public Trace(string traceId, IEnumerable<Span> spans)
    {
        TraceId = traceId;
        Spans = spans.OrderBy(s => s.StartTime).ThenBy(s => s.SpanId).ToList();

        var byId = Spans.ToDictionary(s => s.SpanId);
        var children = new Dictionary<string, List<Span>>();
        var roots = new List<Span>();

        foreach (var span in Spans)
        {
            // A parent that is present and not a self-reference links the span;
            // anything else (no parent, missing parent, self-parent) is a root.
            if (span.ParentSpanId is not null
                && span.ParentSpanId != span.SpanId
                && byId.ContainsKey(span.ParentSpanId))
            {
                if (!children.TryGetValue(span.ParentSpanId, out var list))
                    children[span.ParentSpanId] = list = new List<Span>();
                list.Add(span);
            }
            else
            {
                roots.Add(span);
            }
        }

        Roots = roots
            .Select(r => BuildNode(r, children, new HashSet<string>()))
            .OrderBy(n => n.Span.StartTime)
            .ToList();
    }

    private static TraceNode BuildNode(
        Span span,
        Dictionary<string, List<Span>> children,
        HashSet<string> visiting)
    {
        // Defensive: a cycle in ParentSpanId links (bad client data) is cut
        // here instead of recursing forever.
        if (!visiting.Add(span.SpanId))
            return new TraceNode(span, Array.Empty<TraceNode>());

        var nodes = children.TryGetValue(span.SpanId, out var list)
            ? list.OrderBy(s => s.StartTime).Select(s => BuildNode(s, children, visiting)).ToList()
            : new List<TraceNode>();
        visiting.Remove(span.SpanId);
        return new TraceNode(span, nodes);
    }

    public DateTimeOffset StartTime => Spans.Count == 0
        ? DateTimeOffset.MinValue
        : Spans.Min(s => s.StartTime);

    public DateTimeOffset EndTime => Spans.Count == 0
        ? DateTimeOffset.MinValue
        : Spans.Max(s => s.EndTime);

    public TimeSpan Duration => EndTime - StartTime;

    public TraceSummary Summarize()
    {
        var services = Spans.Select(s => s.Service).Distinct().OrderBy(s => s).ToList();
        return new TraceSummary(
            TraceId,
            Spans.Count,
            Spans.Count(s => s.Status == SpanStatus.Error),
            Roots.Select(r => r.Span.Service).Distinct().Count(),
            Duration,
            StartTime,
            services,
            CriticalPath());
    }

    /// <summary>
    /// The critical path: the root-to-leaf chain with the largest summed span
    /// duration. It is where the trace's wall-clock time actually went.
    /// </summary>
    public IReadOnlyList<string> CriticalPath()
    {
        var best = new List<string>();
        double bestTotal = -1;
        foreach (var root in Roots)
        {
            var (path, total) = LongestPath(root);
            if (total > bestTotal)
            {
                bestTotal = total;
                best = path;
            }
        }
        return best;
    }

    private static (List<string> Path, double TotalMs) LongestPath(TraceNode node)
    {
        if (node.Children.Count == 0)
            return (new List<string> { Describe(node.Span) }, node.Span.Duration.TotalMilliseconds);

        var bestPath = new List<string>();
        var bestTotal = -1.0;
        foreach (var child in node.Children)
        {
            var (path, total) = LongestPath(child);
            if (total > bestTotal)
            {
                bestTotal = total;
                bestPath = path;
            }
        }

        bestPath.Insert(0, Describe(node.Span));
        return (bestPath, node.Span.Duration.TotalMilliseconds + bestTotal);
    }

    private static string Describe(Span span) => $"{span.Service}:{span.Operation}";
}
