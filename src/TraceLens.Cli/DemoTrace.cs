using TraceLens.Core;

namespace TraceLens.Cli;

/// <summary>
/// Builds one deterministic demo trace — a checkout request flowing through
/// four services, with a failed payment span — so a new user can see a
/// waterfall within seconds of starting the server.
/// </summary>
public static class DemoTrace
{
    public const string TraceId = "aa11bb22cc33dd44ee55ff6677889900";

    public static IReadOnlyList<Span> Build(DateTimeOffset now)
    {
        var root = "1000000000000001";
        var api = "1000000000000002";
        var auth = "1000000000000003";
        var db = "1000000000000004";
        var inventory = "1000000000000005";
        var payment = "1000000000000006";
        var notify = "1000000000000007";

        return new[]
        {
            new Span(TraceId, root, null, "frontend", "GET /checkout", now,
                TimeSpan.FromMilliseconds(342), SpanStatus.Error,
                new Dictionary<string, string> { ["http.status_code"] = "502" }),
            new Span(TraceId, api, root, "api", "POST /orders", now.AddMilliseconds(4),
                TimeSpan.FromMilliseconds(318), SpanStatus.Error),
            new Span(TraceId, auth, api, "auth", "Validate token", now.AddMilliseconds(8),
                TimeSpan.FromMilliseconds(22), SpanStatus.Ok),
            new Span(TraceId, db, api, "db", "INSERT orders", now.AddMilliseconds(36),
                TimeSpan.FromMilliseconds(96), SpanStatus.Ok,
                new Dictionary<string, string> { ["db.statement"] = "INSERT INTO orders ..." }),
            new Span(TraceId, inventory, api, "inventory", "Reserve stock", now.AddMilliseconds(140),
                TimeSpan.FromMilliseconds(64), SpanStatus.Ok),
            new Span(TraceId, payment, api, "payments", "Charge card", now.AddMilliseconds(210),
                TimeSpan.FromMilliseconds(98), SpanStatus.Error,
                new Dictionary<string, string>
                {
                    ["error"] = "card_declined",
                    ["error.message"] = "Your card was declined."
                }),
            new Span(TraceId, notify, api, "notify", "Send failure email", now.AddMilliseconds(312),
                TimeSpan.FromMilliseconds(24), SpanStatus.Ok),
        };
    }
}
