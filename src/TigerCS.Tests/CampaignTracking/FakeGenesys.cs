using System.Net;
using System.Text;
using System.Text.Json;

namespace TigerCS.Tests.CampaignTracking;

/// <summary>
/// An in-process stand-in for Genesys Cloud (login, the two campaign listings and the aggregate query), serving the verified November 2026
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
        return new HttpResponseMessage(HttpStatusCode.NotFound);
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
