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
/// query conversation aggregates (a POST that reads). Tokens come from the existing <see cref="GenesysTokenProvider"/> (server-side, cached, renewed
/// before expiry and after a 401). Nothing logged or returned contains a credential, a token or a response body.
/// </summary>
public sealed class GenesysCampaignReader(HttpClient http, IGenesysTokenProvider tokens, CampaignTrackingOptions options, TimeProvider time,
    ILogger<GenesysCampaignReader> logger) : IGenesysCampaignReader
{
    public const string VoiceCampaignsPath = "api/v2/outbound/campaigns";
    public const string MessagingCampaignsPath = "api/v2/outbound/messagingcampaigns";
    public const string AggregatesPath = "api/v2/analytics/conversations/aggregates/query";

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
        bool byDeliveryStatus, CancellationToken cancellationToken)
    {
        if (Blocked<GenesysMetricRow>() is { } blocked) return blocked;
        using var deadline = Deadline(cancellationToken);
        var totals = new Dictionary<(string Campaign, string Media, string? Status, string Metric), long>();
        for (var start = fromUtc; start < toUtc; start = start.AddDays(WindowDays))
        {
            var end = start.AddDays(WindowDays) < toUtc ? start.AddDays(WindowDays) : toUtc;
            var body = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["interval"] = $"{Iso(start)}/{Iso(end)}",
                ["groupBy"] = byDeliveryStatus ? new[] { "outboundCampaignId", "mediaType", "deliveryStatus" } : ["outboundCampaignId", "mediaType"],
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
                    var status = byDeliveryStatus ? Str(group, "deliveryStatus") : null;
                    var messageType = Str(group, "messageType");
                    foreach (var data in result.GetProperty("data").EnumerateArray())
                    {
                        var interval = Str(data, "interval");
                        foreach (var m in data.GetProperty("metrics").EnumerateArray())
                        {
                            if (Str(m, "metric") is not { } metric) continue;
                            if (!seen.Add(string.Join('|', campaign, media, status, messageType, interval, metric, Str(m, "qualifier")))) continue;
                            if (!m.GetProperty("stats").TryGetProperty("count", out var c) || !c.TryGetInt64(out var value)) continue;
                            var key = (campaign.ToLowerInvariant(), media, status, metric);
                            totals[key] = totals.GetValueOrDefault(key) + value;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { return Unreadable<GenesysMetricRow>(); }
        }

        return GenesysReadResult<GenesysMetricRow>.Ok(
            totals.Select(t => new GenesysMetricRow(t.Key.Campaign, t.Key.Media, t.Key.Status, t.Key.Metric, t.Value)).ToList());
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
