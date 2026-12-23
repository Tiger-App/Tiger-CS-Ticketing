using System.Net;
using System.Text;
using System.Text.Json;

namespace TigerCS.Tests.CampaignTracking;

/// <summary>
/// An in-process stand-in for Genesys Cloud (login, the two campaign listings, the aggregate query and the details query), serving the verified November 2026
/// figures as regression fixtures. Nothing here is production data or a real campaign id.
/// </summary>
internal sealed class FakeGenesys : HttpMessageHandler
{
    public const string Secret = "test-secret-never-logged";

    public static readonly (string Id, string Name, long Value)[] Voice =
    [
        ("10000000-0000-0000-0000-000000000001", "Voice - Current Month", 1991),
        ("10000000-0000-0000-0000-000000000002", "Voice - Follow Up", 1110),
        ("10000000-0000-0000-0000-000000000003", "Voice - Overdue", 205),
        ("10000000-0000-0000-0000-000000000004", "Voice - Legal Case", 0),
        ("10000000-0000-0000-0000-000000000005", "Voice - Legal Notice", 0),
        ("10000000-0000-0000-0000-000000000006", "Voice - Sixth (fixture)", 0)
    ];

    public static readonly (string Id, string Name, long Value)[] Email =
    [
        ("20000000-0000-0000-0000-000000000001", "Email - Current Month", 1993),
        ("20000000-0000-0000-0000-000000000002", "Email - Follow Up", 1114),
        ("20000000-0000-0000-0000-000000000003", "Email - Overdue", 668),
        ("20000000-0000-0000-0000-000000000004", "Email - Legal Case", 1),
        ("20000000-0000-0000-0000-000000000005", "Email - Legal Notice", 1)
    ];

    private int _tokens;

    public sealed record Conversation(string Id, string CampaignId, string Media, DateTime StartUtc, string? WrapUp, string? Disposition = null,
        string? Delivery = null, bool Ended = true);

    /// <summary>A few November conversations with every kind of ending; made up, to exercise the counting rules.</summary>
    public List<Conversation> Conversations { get; } =
    [
        .. Make("v", Voice[0].Id, "voice", ["ININ-OUTBOUND-LIVE-VOICE", "ININ-OUTBOUND-LIVE-VOICE", "ININ-OUTBOUND-MACHINE", "ININ-OUTBOUND-BUSY",
            "ININ-OUTBOUND-NO-ANSWER", "ININ-OUTBOUND-SIT-UNCALLABLE", null, "ININ-OUTBOUND-RULE-SKIPPED"]),
        new("v-flow", Voice[0].Id, "voice", At, "ININ-OUTBOUND-TRANSFERRED-TO-FLOW", "disposition.classification.callable.person"),
        // One conversation for every other campaign the aggregates report activity for.
        .. Voice.Skip(1).Where(c => c.Value > 0).SelectMany(c => Make(c.Id, c.Id, "voice", ["ININ-OUTBOUND-LIVE-VOICE"])),
        .. Email.Skip(1).SelectMany(c => Make(c.Id, c.Id, "email", ["OUTBOUND-MESSAGE-SENT"])),
        .. Make("e", Email[0].Id, "email", ["OUTBOUND-MESSAGE-SENT", "OUTBOUND-MESSAGE-SENT", "OUTBOUND-MESSAGE-SENT", "OUTBOUND-MESSAGE-FAILED"]),
    ];

    private static DateTime At => new(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);

    private static IEnumerable<Conversation> Make(string prefix, string campaign, string media, string?[] codes) =>
        codes.Select((code, i) => new Conversation($"{prefix}{i}", campaign, media, At, code, Delivery: media == "email" && i == 0 ? "DeliverySuccess" : null));

    public int DetailPageSize { get; set; } = 100;

    public List<(string Method, string PathAndQuery, string Body, string? Authorization)> Requests { get; } = [];

    /// <summary>Returns a response to use instead of the normal one, or null.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    public int VoicePageSize { get; set; } = 100;

    public int TokensIssued => _tokens;

    public IEnumerable<string> Bodies => Requests.Where(r => r.PathAndQuery.EndsWith("/aggregates/query", StringComparison.Ordinal)).Select(r => r.Body);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests) Requests.Add((request.Method.Method, request.RequestUri!.PathAndQuery, body, request.Headers.Authorization?.ToString()));
        if (Override?.Invoke(request) is { } instead) return instead;

        var path = request.RequestUri.AbsolutePath;
        if (path == "/oauth/token") return Json(new { access_token = $"token-{Interlocked.Increment(ref _tokens)}", token_type = "bearer", expires_in = 3600 });
        if (path == "/api/v2/outbound/campaigns") return Page(Voice, VoicePageSize, request.RequestUri, (c, _) => new
            { id = c.Id, name = c.Name, campaignStatus = "on", division = new { name = "Home" } });
        if (path == "/api/v2/outbound/messagingcampaigns") return Page(Email, 100, request.RequestUri, (c, _) => new
            { id = c.Id, name = c.Name, campaignStatus = "on", division = new { name = "Tiger_Properties" }, emailConfig = new { } });
        if (path == "/api/v2/analytics/conversations/aggregates/query") return Aggregates(body);
        if (path == "/api/v2/analytics/conversations/details/query") return Details(body);
        if (path == "/api/v2/outbound/contactlists/list-1/contacts/bulk")
            return Json(JsonSerializer.Deserialize<string[]>(body)!.Select(id => new
                { id, data = new Dictionary<string, string> { ["CustomerName"] = $"Customer {id}", ["Phone"] = $"+97150{id}", ["Email Address"] = $"{id}@example.test", ["TowerName"] = "Tower" } }));
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    // Like Genesys, answers by day: the interval is widened to whole days, so a window also returns its neighbours' conversations.
    private HttpResponseMessage Details(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var interval = doc.RootElement.GetProperty("interval").GetString()!.Split('/');
        var from = DateTimeOffset.Parse(interval[0], System.Globalization.CultureInfo.InvariantCulture).UtcDateTime.Date;
        var to = DateTimeOffset.Parse(interval[1], System.Globalization.CultureInfo.InvariantCulture).UtcDateTime.Date.AddDays(1);
        var page = doc.RootElement.GetProperty("paging").GetProperty("pageNumber").GetInt32();
        var hits = Conversations.Where(c => c.StartUtc >= from && c.StartUtc < to).ToList();
        return Json(new
        {
            totalHits = hits.Count,
            conversations = hits.Skip((page - 1) * DetailPageSize).Take(DetailPageSize).Select(c => new
            {
                conversationId = c.Id,
                conversationStart = c.StartUtc.ToString("O"),
                conversationEnd = c.Ended ? c.StartUtc.AddMinutes(1).ToString("O") : null,
                participants = new[]
                {
                    new
                    {
                        purpose = "customer",
                        sessions = new[]
                        {
                            new
                            {
                                outboundCampaignId = c.CampaignId, mediaType = c.Media, dispositionName = c.Disposition, deliveryStatus = c.Delivery,
                                outboundContactId = c.Id, outboundContactListId = "list-1", dnis = c.Media == "voice" ? "tel:+971500000000" : null,
                                segments = new[] { new { segmentStart = c.StartUtc.ToString("O"), segmentEnd = c.StartUtc.AddSeconds(65).ToString("O"), segmentType = "interact", wrapUpCode = c.WrapUp } }
                            }
                        }
                    }
                }
            })
        });
    }

    // Figures exist only for intervals that overlap UAE November 2026.
    private static HttpResponseMessage Aggregates(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var interval = doc.RootElement.GetProperty("interval").GetString()!.Split('/');
        var from = DateTimeOffset.Parse(interval[0], System.Globalization.CultureInfo.InvariantCulture);
        var to = DateTimeOffset.Parse(interval[1], System.Globalization.CultureInfo.InvariantCulture);
        if (to <= new DateTimeOffset(2026, 10, 31, 20, 0, 0, TimeSpan.Zero) || from >= new DateTimeOffset(2026, 11, 30, 20, 0, 0, TimeSpan.Zero))
            return Json(new { });

        object Result(string id, string media, params (string Metric, long Count)[] metrics) => new
        {
            group = new { outboundCampaignId = id, mediaType = media },
            data = new[] { new { interval = string.Join('/', interval), metrics = metrics.Select(m => new { metric = m.Metric, stats = new { count = m.Count } }) } }
        };

        var results = Voice.Where(c => c.Value > 0).Select(c => Result(c.Id, "voice", ("nOutboundAttempted", c.Value), ("nOutboundConnected", c.Value / 2)))
            .Concat(Email.Select(c => Result(c.Id, "email", ("nOutboundConnected", c.Value))))
            .ToList();
        return Json(new { results });
    }

    private static HttpResponseMessage Page((string Id, string Name, long Value)[] all, int size, Uri uri, Func<(string Id, string Name, long Value), int, object> map)
    {
        var number = int.Parse(System.Web.HttpUtility.ParseQueryString(uri.Query)["pageNumber"] ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        return Json(new { entities = all.Skip((number - 1) * size).Take(size).Select(map), pageNumber = number, pageCount = (all.Length + size - 1) / size });
    }

    public static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
