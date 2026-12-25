using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Domain.Modules.CampaignTracking;
using TigerCS.Integrations.Modules.CollectionsIntegration;

namespace TigerCS.Integrations.Modules.CampaignTracking;

/// <summary>
/// The Campaign Tracking report's read-only Genesys Cloud client. It can only do three things: list outbound campaigns, list messaging campaigns and
/// query conversation aggregates and details and fetch dialer contacts (POSTs that read). Tokens come from the existing <see cref="GenesysTokenProvider"/> (server-side, cached, renewed
/// before expiry and after a 401). Nothing logged or returned contains a credential, a token or a response body.
/// </summary>
public sealed class GenesysCampaignReader(HttpClient http, IGenesysTokenProvider tokens, CampaignTrackingOptions options, TimeProvider time,
    ILogger<GenesysCampaignReader> logger) : IGenesysCampaignReader
{
    public const string VoiceCampaignsPath = "api/v2/outbound/campaigns";
    public const string MessagingCampaignsPath = "api/v2/outbound/messagingcampaigns";
    public const string AggregatesPath = "api/v2/analytics/conversations/aggregates/query";

    public const string DetailsPath = "api/v2/analytics/conversations/details/query";
    private const string DetailPermissions = "analytics:conversationDetail:view";
    private const string ContactPermissions = "outbound:contact:view";
    /// <summary>Detail queries are read in short windows, a few pages at a time.</summary>
    private const int DetailWindowDays = 7;
    private const int MaxDetailPages = 1000;
    private const int DetailConcurrency = 4;

    private const int PageSize = 100;
    private const int MaxPages = 100;
    /// <summary>Aggregate queries are read in windows of at most this many days; the counts are additive over time.</summary>
    private const int WindowDays = 31;

    private const string CampaignViewPermissions = "outbound:campaign:view";
    private const string MessagingViewPermissions = "outbound:messagingCampaign:view, outbound:emailCampaign:view or outbound:whatsAppCampaign:view";
    private const string AggregatePermissions = "analytics:conversationAggregate:view";

    /// <summary>Delays between retries; replaced in tests so they do not sleep.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public Task<GenesysReadResult<GenesysCampaignInfo>> ListVoiceCampaignsAsync(CancellationToken cancellationToken) =>
        ListAsync(VoiceCampaignsPath, CampaignViewPermissions, _ => CampaignChannel.Voice, cancellationToken);

    public Task<GenesysReadResult<GenesysCampaignInfo>> ListMessagingCampaignsAsync(CancellationToken cancellationToken) =>
        ListAsync(MessagingCampaignsPath, MessagingViewPermissions, MessagingChannel, cancellationToken);

    private static CampaignChannel MessagingChannel(JsonElement campaign)
    {
        bool Has(string name) => campaign.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object;
        return Has("whatsAppConfig") ? CampaignChannel.WhatsApp
            : Has("emailConfig") ? CampaignChannel.Email
            : Has("smsConfig") ? CampaignChannel.Sms
            : CampaignChannel.Unknown;
    }

    private async Task<GenesysReadResult<GenesysCampaignInfo>> ListAsync(string path, string permissions, Func<JsonElement, CampaignChannel> channelOf,
        CancellationToken cancellationToken)
    {
        if (Blocked<GenesysCampaignInfo>() is { } blocked) return blocked;
        using var deadline = Deadline(cancellationToken);
        var found = new Dictionary<string, GenesysCampaignInfo>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; page <= MaxPages; page++)
        {
            var answer = await SendAsync(HttpMethod.Get, $"{path}?pageSize={PageSize}&pageNumber={page}", null, permissions, deadline.Token, cancellationToken);
            if (answer.Status != GenesysReadStatus.Ok) return GenesysReadResult<GenesysCampaignInfo>.Failed(answer.Status, answer.Detail!);
            try
            {
                using var doc = JsonDocument.Parse(answer.Body!);
                var root = doc.RootElement;
                if (!root.TryGetProperty("entities", out var entities) || entities.ValueKind != JsonValueKind.Array) return Unreadable<GenesysCampaignInfo>();
                foreach (var e in entities.EnumerateArray())
                {
                    if (Str(e, "id") is not { Length: > 0 } id) continue;
                    var division = e.TryGetProperty("division", out var d) ? Str(d, "name") : null;
                    found[id] = new(id.ToLowerInvariant(), Str(e, "name") ?? "", channelOf(e), division, Str(e, "campaignStatus"));
                }

                var pageCount = root.TryGetProperty("pageCount", out var pc) && pc.TryGetInt32(out var n) ? n : (int?)null;
                var more = pageCount is { } count ? page < count : Str(root, "nextUri") is { Length: > 0 };
                if (!more) return GenesysReadResult<GenesysCampaignInfo>.Ok([.. found.Values]);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Unreadable<GenesysCampaignInfo>(); }
        }

        // A partial listing must never pass for the whole one: campaigns beyond the limit would look deleted.
        return GenesysReadResult<GenesysCampaignInfo>.Failed(GenesysReadStatus.Unavailable, "Genesys returned more campaign pages than can be read.");
    }

    public async Task<GenesysReadResult<GenesysMetricRow>> QueryAggregatesAsync(DateTime fromUtc, DateTime toUtc, IReadOnlyList<string> metrics,
        CancellationToken cancellationToken)
    {
        if (Blocked<GenesysMetricRow>() is { } blocked) return blocked;
        using var deadline = Deadline(cancellationToken);
        var totals = new Dictionary<(string Campaign, string Media, string Metric), long>();
        for (var start = fromUtc; start < toUtc; start = start.AddDays(WindowDays))
        {
            var end = start.AddDays(WindowDays) < toUtc ? start.AddDays(WindowDays) : toUtc;
            var body = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["interval"] = $"{Iso(start)}/{Iso(end)}",
                ["groupBy"] = new[] { "outboundCampaignId", "mediaType" },
                ["filter"] = new { type = "and", predicates = new object[] { new { type = "dimension", dimension = "outboundCampaignId", @operator = "exists" } } },
                ["metrics"] = metrics
            });
            var answer = await SendAsync(HttpMethod.Post, AggregatesPath, body, AggregatePermissions, deadline.Token, cancellationToken);
            if (answer.Status != GenesysReadStatus.Ok) return GenesysReadResult<GenesysMetricRow>.Failed(answer.Status, answer.Detail!);
            try
            {
                using var doc = JsonDocument.Parse(answer.Body!);
                // An answer with no "results" at all is how Genesys says "no activity".
                if (!doc.RootElement.TryGetProperty("results", out var results)) continue;
                // Within one answer a (group, interval, metric, qualifier) is one figure: a repeated entry is not counted twice.
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var result in results.EnumerateArray())
                {
                    var group = result.GetProperty("group");
                    if (Str(group, "outboundCampaignId") is not { Length: > 0 } campaign) continue;
                    var media = (Str(group, "mediaType") ?? "").ToLowerInvariant();
                    var messageType = Str(group, "messageType");
                    foreach (var data in result.GetProperty("data").EnumerateArray())
                    {
                        var interval = Str(data, "interval");
                        foreach (var m in data.GetProperty("metrics").EnumerateArray())
                        {
                            if (Str(m, "metric") is not { } metric) continue;
                            if (!seen.Add(string.Join('|', campaign, media, messageType, interval, metric, Str(m, "qualifier")))) continue;
                            if (!m.GetProperty("stats").TryGetProperty("count", out var c) || !c.TryGetInt64(out var value)) continue;
                            var key = (campaign.ToLowerInvariant(), media, metric);
                            totals[key] = totals.GetValueOrDefault(key) + value;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { return Unreadable<GenesysMetricRow>(); }
        }

        return GenesysReadResult<GenesysMetricRow>.Ok(
            totals.Select(t => new GenesysMetricRow(t.Key.Campaign, t.Key.Media, t.Key.Metric, t.Value)).ToList());
    }

    public async Task<GenesysReadResult<GenesysConversation>> ListCampaignConversationsAsync(DateTime fromUtc, DateTime toUtc,
        CancellationToken cancellationToken)
    {
        if (Blocked<GenesysConversation>() is { } blocked) return blocked;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.DetailTimeoutSeconds, 10, 150)));
        var found = new Dictionary<string, GenesysConversation>(StringComparer.OrdinalIgnoreCase);
        using var slots = new SemaphoreSlim(DetailConcurrency);
        var pagesRead = 0;

        for (var start = fromUtc; start < toUtc; start = start.AddDays(DetailWindowDays))
        {
            var end = start.AddDays(DetailWindowDays) < toUtc ? start.AddDays(DetailWindowDays) : toUtc;
            var first = await DetailPageAsync(start, end, 1, deadline.Token, cancellationToken);
            if (first.Failure is { } failure) return GenesysReadResult<GenesysConversation>.Failed(failure.Status, failure.Detail!);
            var pages = (first.TotalHits + PageSize - 1) / PageSize;
            if ((pagesRead += Math.Max(pages, 1)) > MaxDetailPages)
            {
                return GenesysReadResult<GenesysConversation>.Failed(GenesysReadStatus.Unavailable,
                    "There are too many conversations in this period to count. Choose a shorter date range.");
            }

            var rest = await Task.WhenAll(Enumerable.Range(2, Math.Max(pages - 1, 0)).Select(async page =>
            {
                await slots.WaitAsync(cancellationToken);
                try { return await DetailPageAsync(start, end, page, deadline.Token, cancellationToken); }
                finally { slots.Release(); }
            }));
            // Part of the conversations would read as the whole: one failed page fails the read.
            if (rest.FirstOrDefault(r => r.Failure is not null).Failure is { } failed)
                return GenesysReadResult<GenesysConversation>.Failed(failed.Status, failed.Detail!);

            // Fewer conversations than the first page announced means some were missed between pages: that is a partial count too.
            if (rest.Prepend(first).SelectMany(r => r.Ids).Distinct(StringComparer.Ordinal).Count() < first.TotalHits)
                return GenesysReadResult<GenesysConversation>.Failed(GenesysReadStatus.Unavailable,
                    "Genesys did not return every conversation of this period. Refresh to read it again.");

            // Genesys answers by day, so a window can return conversations of its neighbours: keep those that started in the range, once.
            foreach (var (startedAt, conversation) in rest.Prepend(first).SelectMany(r => r.Items))
            {
                if (startedAt >= fromUtc && startedAt < toUtc) found[conversation.Id] = conversation;
            }
        }

        return GenesysReadResult<GenesysConversation>.Ok([.. found.Values]);
    }

    private readonly record struct DetailPage(Answer? Failure, int TotalHits, List<(DateTime, GenesysConversation)> Items, List<string> Ids);

    private async Task<DetailPage> DetailPageAsync(DateTime start, DateTime end, int page, CancellationToken ct, CancellationToken caller)
    {
        var body = JsonSerializer.Serialize(new
        {
            interval = $"{Iso(start)}/{Iso(end)}",
            order = "asc",
            orderBy = "conversationStart",
            segmentFilters = new[] { new { type = "and", predicates = new object[] { new { type = "dimension", dimension = "outboundCampaignId", @operator = "exists" } } } },
            paging = new { pageSize = PageSize, pageNumber = page }
        });
        var answer = await SendAsync(HttpMethod.Post, DetailsPath, body, DetailPermissions, ct, caller);
        if (answer.Status != GenesysReadStatus.Ok) return new(answer, 0, [], []);
        try
        {
            using var doc = JsonDocument.Parse(answer.Body!);
            var items = new List<(DateTime, GenesysConversation)>();
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("conversations", out var conversations))
            {
                foreach (var c in conversations.EnumerateArray())
                {
                    if (Str(c, "conversationId") is { } id) ids.Add(id);
                    if (Conversation(c) is { } read) items.Add(read);
                }
            }

            var total = doc.RootElement.TryGetProperty("totalHits", out var hits) && hits.TryGetInt32(out var n) ? n : items.Count;
            return new(null, total, items, ids);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return new(new(GenesysReadStatus.Unavailable, null, "Genesys returned an unreadable answer."), 0, [], []);
        }
    }

    private static (DateTime, GenesysConversation)? Conversation(JsonElement c)
    {
        static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
        static DateTime? Time(string? value) =>
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.UtcDateTime : null;

        if (Str(c, "conversationId") is not { } id || Str(c, "conversationStart") is not { } started) return null;
        var parties = Array(c, "participants").SelectMany(p => Array(p, "sessions").Select(s => (Purpose: Str(p, "purpose"), Session: s))).ToList();
        var sessions = parties.Select(p => p.Session).ToList();
        var mine = sessions.Where(s => Str(s, "outboundCampaignId") is { Length: > 0 }).ToList();
        if (mine.Count == 0) return null;
        // The campaign's own sessions first: a value they carry wins over the same value on another leg.
        var ordered = mine.Concat(sessions.Where(s => Str(s, "outboundCampaignId") is not { Length: > 0 })).ToList();
        string? First(string name) => ordered.Select(s => Str(s, name)).FirstOrDefault(v => v is { Length: > 0 });

        var segments = sessions.SelectMany(s => Array(s, "segments")).OrderBy(s => Str(s, "segmentStart"), StringComparer.Ordinal).ToList();
        var codes = segments.Where(s => Str(s, "wrapUpCode") is { Length: > 0 }).Select(s => Str(s, "wrapUpCode")!).ToList();
        var media = (Str(mine[0], "mediaType") ?? "").ToLowerInvariant();

        // Talk time is the customer's connected ("interact") segments; a call that never connected has none.
        var talk = parties.Where(p => p.Purpose == "customer").SelectMany(p => Array(p.Session, "segments"))
            .Where(s => Str(s, "segmentType") == "interact")
            .Select(s => (From: Time(Str(s, "segmentStart")), To: Time(Str(s, "segmentEnd"))))
            .Where(s => s.From is not null && s.To >= s.From).ToList();
        var address = media == "voice" ? First("dnis") : First("addressTo");
        if (address is not null && address.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) address = address[4..];

        var sip = segments.SelectMany(s => Array(s, "sipResponseCodes")).Where(v => v.ValueKind == JsonValueKind.Number && v.GetInt32() >= 400)
            .Select(v => (int?)v.GetInt32()).LastOrDefault();
        var error = First("errorCodeDescription")
            ?? segments.Select(s => Str(s, "errorCode")).LastOrDefault(v => v is { Length: > 0 })
            ?? (sip is { } code ? $"SIP {code}" : null);

        // Genesys's own "connected" count, on the campaign's session.
        var connected = mine.SelectMany(s => Array(s, "metrics")).Any(m => Str(m, "name") == "nConnected"
            && m.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number && v.GetDouble() >= 1);

        var startUtc = DateTimeOffset.Parse(started, CultureInfo.InvariantCulture).UtcDateTime;
        return (startUtc, new GenesysConversation(id, Str(mine[0], "outboundCampaignId")!.ToLowerInvariant(), media,
            Str(c, "conversationEnd") is not null, codes, First("dispositionName"), First("deliveryStatus"), startUtc, First("dispositionAnalyzer"),
            First("outboundContactId"), First("outboundContactListId"), address,
            talk.Count > 0 ? (int)Math.Round(talk.Sum(s => (s.To!.Value - s.From!.Value).TotalSeconds)) : null, error, sip, Connected: connected));
    }

    public async Task<GenesysReadResult<GenesysContact>> GetContactsAsync(string contactListId, IReadOnlyList<string> contactIds,
        CancellationToken cancellationToken)
    {
        if (Blocked<GenesysContact>() is { } blocked) return blocked;
        using var deadline = Deadline(cancellationToken);
        var path = $"api/v2/outbound/contactlists/{Uri.EscapeDataString(contactListId)}/contacts/bulk";
        var answer = await SendAsync(HttpMethod.Post, path, JsonSerializer.Serialize(contactIds), ContactPermissions, deadline.Token, cancellationToken);
        if (answer.Status != GenesysReadStatus.Ok) return GenesysReadResult<GenesysContact>.Failed(answer.Status, answer.Detail!);
        try
        {
            using var doc = JsonDocument.Parse(answer.Body!);
            var contacts = new List<GenesysContact>();
            foreach (var contact in doc.RootElement.EnumerateArray())
            {
                if (Str(contact, "id") is not { } id || !contact.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
                // Column names are the list's own: match them without case or spaces, and only exact names (never "TowerName" as a name).
                var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var column in data.EnumerateObject())
                {
                    if (column.Value.ValueKind == JsonValueKind.String && column.Value.GetString() is { Length: > 0 } value)
                        columns[column.Name.Replace(" ", "").Replace("_", "")] = value;
                }

                string? Column(params string[] names) => names.Select(n => columns.GetValueOrDefault(n)).FirstOrDefault(v => v is not null);
                contacts.Add(new(id, Column("CustomerName", "Name", "FullName", "ContactName"), Column("Phone", "PhoneNumber", "Mobile", "MobileNumber"),
                    Column("Email", "EmailAddress"), Column("ProjectName", "Project"),
                    Column("UnitCode", "UnitNumber", "UnitNo", "Unit", "ApartmentNumber", "ApartmentNo", "Apartment")));
            }

            return GenesysReadResult<GenesysContact>.Ok(contacts);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Unreadable<GenesysContact>(); }
    }

    private GenesysReadResult<T>? Blocked<T>() =>
        !options.Enabled ? GenesysReadResult<T>.Failed(GenesysReadStatus.Disabled, "The Genesys campaign tracking integration is switched off.")
        : string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret)
            ? GenesysReadResult<T>.Failed(GenesysReadStatus.NotConfigured, "The Genesys client credentials are not configured.")
        : !IsWebAddress(options.LoginBaseUrl) || !IsWebAddress(options.ApiBaseUrl)
            ? GenesysReadResult<T>.Failed(GenesysReadStatus.NotConfigured,
                "CampaignTracking:LoginBaseUrl and CampaignTracking:ApiBaseUrl must be full addresses, for example https://api.mypurecloud.de.")
            : null;

    private static bool IsWebAddress(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static GenesysReadResult<T> Unreadable<T>() => GenesysReadResult<T>.Failed(GenesysReadStatus.Unavailable, "Genesys returned an unreadable answer.");

    private CancellationTokenSource Deadline(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.OverallTimeoutSeconds, 5, 90)));
        return source;
    }

    private sealed record Answer(GenesysReadStatus Status, string? Body, string? Detail);

    private async Task<Answer> SendAsync(HttpMethod method, string path, string? body, string permissions, CancellationToken ct, CancellationToken caller)
    {
        var renewed = false;
        var retries = 0;
        while (true)
        {
            try
            {
                string token;
                try { token = await tokens.GetTokenAsync(ct); }
                catch (GenesysAuthenticationException ex) { return new(GenesysReadStatus.AuthenticationFailed, null, ex.Message); }

                using var request = new HttpRequestMessage(method, new Uri(new Uri(options.ApiBaseUrl.TrimEnd('/') + "/"), path))
                { Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var response = await http.SendAsync(request, ct);
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode) return new(GenesysReadStatus.Ok, await response.Content.ReadAsStringAsync(ct), null);

                var endpoint = path.Split('?')[0];
                logger.LogWarning("Genesys answered HTTP {Status} to {Method} {Path}.", status, method.Method, endpoint);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (renewed) return new(GenesysReadStatus.AuthenticationFailed, null, "Genesys rejected the access token twice (HTTP 401).");
                    renewed = true;
                    tokens.Invalidate(token);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                    return new(GenesysReadStatus.PermissionDenied, null, $"The Genesys OAuth client is not permitted to call {endpoint} (HTTP 403). Required: {permissions}.");

                if (status == 429)
                {
                    var wait = RetryAfter(response) ?? Backoff(retries);
                    if (retries >= options.MaxRetries || wait > TimeSpan.FromSeconds(options.MaxRetryAfterSeconds))
                        return new(GenesysReadStatus.RateLimited, null, "Genesys rate limit reached (HTTP 429). Try again shortly.");
                    retries++;
                    await Delay(wait, ct);
                    continue;
                }

                if (status >= 500 && retries < options.MaxRetries)
                {
                    await Delay(Backoff(retries++), ct);
                    continue;
                }

                return new(GenesysReadStatus.Unavailable, null, $"Genesys answered HTTP {status} to {endpoint}.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TaskCanceledException or OperationCanceledException)
            {
                if (caller.IsCancellationRequested) throw;
                logger.LogWarning("Genesys {Method} {Path} got no response ({ExceptionType}).", method.Method, path.Split('?')[0], ex.GetType().Name);
                if (!ct.IsCancellationRequested && retries < options.MaxRetries)
                {
                    try { await Delay(Backoff(retries++), ct); }
                    catch (OperationCanceledException) when (!caller.IsCancellationRequested) { return TimedOut(); }
                    continue;
                }

                return TimedOut();
            }
        }

        static Answer TimedOut() => new(GenesysReadStatus.Unavailable, null, "Genesys did not answer in time or could not be reached.");
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - time.GetUtcNow(),
            _ => null
        };

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Pow(2, attempt));

    private static string Iso(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
