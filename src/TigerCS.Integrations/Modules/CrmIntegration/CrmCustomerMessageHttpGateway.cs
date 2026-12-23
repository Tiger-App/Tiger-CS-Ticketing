using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.CrmMessages.Abstractions;

namespace TigerCS.Integrations.Modules.CrmIntegration;

/// <summary>
/// Tiger CRM's customer message history (<c>tblBroadcastRecipients</c> joined to <c>tblBroadcast</c>), over the existing <c>Crm</c>
/// configuration and the same server-side authentication convention as <see cref="CrmDocumentHttpGateway"/>: <c>X-SECRET-KEY</c> from
/// <c>Crm:SecretKey</c>, never from a caller. Redirects are not followed (the credential must not leave the CRM host).
///
/// <para>
/// <b>Verified contract</b> (tested by hand against the real CRM — HTTP 200, <c>TotalCount</c> 4025 for customer 296050):
/// <c>GET {Crm:BaseUrl}/TicketingSystem/GetCustomerMessages?customerID={id}&amp;page={n}&amp;pageSize={n}</c>, no body, answering
/// <c>{ StatusCode, StatusMessage, TotalCount, Page, PageSize, Data: [{ ID, ToAddress, Type, Subject, Message, Status, SentDate, ErrorMessage }] }</c>
/// with <c>SentDate</c> as <c>yyyy-MM-dd HH:mm:ss</c>.
/// </para>
///
/// <para>
/// <b>Limits of that contract, on purpose not papered over:</b> the response has no <c>CustomerId</c> (so the answer cannot be checked to be
/// for the customer asked about) and no <c>HasContent</c>; CRM offers no type/status/date filter and no content endpoint, so none is called here.
/// </para>
///
/// <para>
/// Every outcome is explicit: a <b>200</b> whose body matches the contract (and whose <c>StatusCode</c> is 200) is the only way to get a page — a
/// page with zero messages is an empty history only then. <b>404 is an integration error</b> (<see cref="CrmMessageSourceFailure.EndpointNotFound"/>),
/// as are 400, 401, 403 and a malformed or non-success body; 5xx, timeouts and connection failures are <see cref="CrmMessageSourceFailure.Unavailable"/>.
/// Logs carry the path, the status, the content type and field names — never the query's customer id, message text or the credential.
/// </para>
/// </summary>
public sealed class CrmCustomerMessageHttpGateway(
    HttpClient httpClient, IOptions<CrmGatewayOptions> options, ILogger<CrmCustomerMessageHttpGateway> logger)
    : ICrmCustomerMessageGateway
{
    private const string SecretHeaderName = "X-SECRET-KEY";
    private const string ListPath = "TicketingSystem/GetCustomerMessages";
    private const string SentDateFormat = "yyyy-MM-dd HH:mm:ss";

    public async Task<CrmMessagePage> ListAsync(CrmMessageQuery query, CancellationToken cancellationToken = default)
    {
        var secretKey = options.Value.SecretKey;
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            logger.LogError("Crm:SecretKey is not configured — cannot call CRM for customer messages. See docs/DEV-SETUP.md §3a.");
            throw new CrmMessageSourceException(CrmMessageSourceFailure.AuthenticationFailed, "Crm:SecretKey is not configured.");
        }

        var uri = string.Create(CultureInfo.InvariantCulture, $"{ListPath}?customerID={query.CustomerId}&page={query.Page}&pageSize={query.PageSize}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation(SecretHeaderName, secretKey);

        using var response = await SendAsync(request, cancellationToken);
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "none";
        logger.LogInformation("CRM GET {Path} answered {StatusCode} ({ContentType}).", ListPath, (int)response.StatusCode, contentType);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw FailureFor(response.StatusCode);
        }

        using var document = await ReadJsonAsync(response, cancellationToken);
        return Parse(document.RootElement, query);
    }

    // ---- parsing ----

    private CrmMessagePage Parse(JsonElement root, CrmMessageQuery query)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("The response is not a JSON object.");
        }

        // The envelope's own verdict: anything other than StatusCode 200 is not a successful answer, whatever the HTTP status said.
        if (!TryGetLong(root, "StatusCode", out var envelopeStatus) || envelopeStatus != 200)
        {
            logger.LogWarning("CRM GetCustomerMessages returned an envelope without StatusCode 200.");
            throw Invalid("The response does not report StatusCode 200.");
        }

        if (!TryGetLong(root, "TotalCount", out var total) || total < 0 || total > int.MaxValue)
        {
            throw Invalid("The response has no valid TotalCount.");
        }

        if (!TryGet(root, "Data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("The response has no Data array.");
        }

        var messages = new List<CrmMessage>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("A message is not a JSON object.");
            }

            var id = GetIdText(item, "ID") ?? throw Invalid("A message has no ID.");
            messages.Add(new CrmMessage(
                id, GetSentDate(item), GetString(item, "Type") ?? "Unknown", GetString(item, "ToAddress"), GetString(item, "Subject"),
                GetString(item, "Message"), GetString(item, "Status"), GetString(item, "ErrorMessage")));
        }

        var page = TryGetLong(root, "Page", out var p) && p > 0 ? (int)Math.Min(p, int.MaxValue) : query.Page;
        var pageSize = TryGetLong(root, "PageSize", out var s) && s > 0 ? (int)Math.Min(s, int.MaxValue) : query.PageSize;
        return new CrmMessagePage((int)total, page, pageSize, messages);
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>CRM sends empty text as <c>""</c>; that is "none", not a value.</summary>
    private static string? GetString(JsonElement element, string name) =>
        TryGet(element, name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    private static string? GetIdText(JsonElement element, string name)
    {
        if (!TryGet(element, name, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var n) => n.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String when long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) => n.ToString(CultureInfo.InvariantCulture),
            _ => null
        };
    }

    private static bool TryGetLong(JsonElement element, string name, out long value)
    {
        value = 0;
        if (!TryGet(element, name, out var v))
        {
            return false;
        }

        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt64(out value),
            JsonValueKind.String => long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value),
            _ => false
        };
    }

    /// <summary>Exactly <c>yyyy-MM-dd HH:mm:ss</c>, as CRM sends it. An absent or empty date is none; a present one in another shape is a broken contract.</summary>
    private static DateTime? GetSentDate(JsonElement item)
    {
        if (!TryGet(item, "SentDate", out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var text = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTime.TryParseExact(text, SentDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw Invalid("A message's SentDate is not in the form yyyy-MM-dd HH:mm:ss.");
    }

    // ---- plumbing ----

    private async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            logger.LogWarning("CRM GetCustomerMessages returned a body that is not JSON.");
            throw new CrmMessageSourceException(CrmMessageSourceFailure.InvalidResponse, "CRM returned a malformed response body.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.SendAsync(request, cancellationToken);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("CRM GetCustomerMessages timed out.");
            throw new CrmMessageSourceException(CrmMessageSourceFailure.Unavailable, "CRM request timed out.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            // InvalidOperationException: unconfigured Crm:BaseUrl (relative URI, no base address).
            logger.LogWarning("CRM GetCustomerMessages could not be reached ({Reason}).", ex.GetType().Name);
            throw new CrmMessageSourceException(CrmMessageSourceFailure.Unavailable, "CRM could not be reached.", ex);
        }
    }

    private CrmMessageSourceException FailureFor(HttpStatusCode status)
    {
        switch (status)
        {
            case HttpStatusCode.BadRequest:
                logger.LogError("CRM GetCustomerMessages returned 400 Bad Request — the request does not match CRM's contract.");
                return new CrmMessageSourceException(CrmMessageSourceFailure.RequestRejected, "CRM rejected the request (400).");
            case HttpStatusCode.Unauthorized:
                logger.LogError("CRM GetCustomerMessages returned 401 Unauthorized — check Crm:SecretKey.");
                return new CrmMessageSourceException(CrmMessageSourceFailure.AuthenticationFailed, "CRM rejected the configured secret key (401).");
            case HttpStatusCode.Forbidden:
                logger.LogError("CRM GetCustomerMessages returned 403 Forbidden.");
                return new CrmMessageSourceException(CrmMessageSourceFailure.AccessDenied, "CRM denied access (403).");
            case HttpStatusCode.NotFound:
                logger.LogError("CRM GetCustomerMessages returned 404 — the route is missing or not deployed. This is not an empty history.");
                return new CrmMessageSourceException(CrmMessageSourceFailure.EndpointNotFound, "CRM does not serve this route (404).");
            case HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect:
                logger.LogWarning("CRM GetCustomerMessages answered with a redirect; redirects are not followed with the CRM credential.");
                return new CrmMessageSourceException(CrmMessageSourceFailure.InvalidResponse, "CRM redirected the request; redirects are not followed.");
            default:
                logger.LogWarning("CRM GetCustomerMessages returned unexpected status {StatusCode}.", (int)status);
                return new CrmMessageSourceException(CrmMessageSourceFailure.Unavailable, $"CRM returned status {(int)status}.");
        }
    }

    private static CrmMessageSourceException Invalid(string message) => new(CrmMessageSourceFailure.InvalidResponse, message);
}
