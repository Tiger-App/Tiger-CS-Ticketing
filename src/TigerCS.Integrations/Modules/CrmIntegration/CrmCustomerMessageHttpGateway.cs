using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.CrmMessages.Abstractions;

namespace TigerCS.Integrations.Modules.CrmIntegration;

/// <summary>
/// Tiger CRM's customer message history (<c>tblBroadcastRecipients</c> joined to <c>tblBroadcast</c>), over the existing
/// <c>Crm</c> configuration and the same server-side authentication convention as <see cref="CrmDocumentHttpGateway"/>:
/// <c>X-SECRET-KEY</c> from <c>Crm:SecretKey</c>, never from a caller. Redirects are not followed (the credential must not leave
/// the CRM host).
///
/// <list type="bullet">
/// <item><c>POST {Crm:BaseUrl}/TicketingSystem/GetCustomerMessages</c> with
/// <c>{ CustomerID, MessageType?, Status?, DateFrom?, DateTo?, Page, PageSize, SortOrder: "Desc" }</c> (dates as <c>yyyy-MM-dd</c>, both inclusive)
/// → <c>{ customerId, totalCount, page, pageSize, messageTypes?, statuses?, messages: [{ messageId, sentDate, type, toAddress, subject, message, status, errorMessage, hasContent }] }</c>.</item>
/// <item><c>POST {Crm:BaseUrl}/TicketingSystem/GetCustomerMessageContent</c> with <c>{ CustomerID, MessageID }</c>
/// → <c>{ customerId, messageId, type, subject, contentType: "html"|"text", content }</c>.</item>
/// </list>
///
/// <para>
/// Every status CRM can answer is handled explicitly: 200 (parsed and <b>checked to be for the customer — and message — asked
/// about</b>), 404 (nothing on record: an empty page / no content), 400, 401, 403 and 5xx, timeouts and connection failures
/// (<see cref="CrmMessageSourceFailure"/>). Property names are matched case-insensitively. CRM message types and statuses are
/// opaque text, so every type CRM returns (email, SMS, WhatsApp, …) is carried through unchanged.
/// </para>
/// </summary>
public sealed class CrmCustomerMessageHttpGateway(
    HttpClient httpClient, IOptions<CrmGatewayOptions> options, ILogger<CrmCustomerMessageHttpGateway> logger)
    : ICrmCustomerMessageGateway
{
    private const string SecretHeaderName = "X-SECRET-KEY";
    private const string ListPath = "TicketingSystem/GetCustomerMessages";
    private const string ContentPath = "TicketingSystem/GetCustomerMessageContent";
    private const int MaxContentChars = 2_000_000;

    private sealed record ListRequest(
        [property: JsonPropertyName("CustomerID")] int CustomerId,
        [property: JsonPropertyName("MessageType")] string? MessageType,
        [property: JsonPropertyName("Status")] string? Status,
        [property: JsonPropertyName("DateFrom")] string? DateFrom,
        [property: JsonPropertyName("DateTo")] string? DateTo,
        [property: JsonPropertyName("Page")] int Page,
        [property: JsonPropertyName("PageSize")] int PageSize,
        [property: JsonPropertyName("SortOrder")] string SortOrder);

    private sealed record ContentRequest(
        [property: JsonPropertyName("CustomerID")] int CustomerId,
        [property: JsonPropertyName("MessageID")] long MessageId);

    public async Task<CrmMessagePage> ListAsync(CrmMessageQuery query, CancellationToken cancellationToken = default)
    {
        var body = new ListRequest(
            query.CustomerId, query.Type, query.Status,
            query.DateFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            query.DateTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            query.Page, query.PageSize, "Desc");

        using var request = Build(ListPath, body);
        using var response = await SendAsync(request, "GetCustomerMessages", cancellationToken);

        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                using (var document = await ReadJsonAsync(response, cancellationToken))
                {
                    return ParseList(document.RootElement, query);
                }

            case HttpStatusCode.NotFound:
                // Unknown customer, or nothing on record: a normal empty history.
                return new CrmMessagePage(query.CustomerId, 0, query.Page, query.PageSize, [], [], []);

            default:
                throw FailureFor(response.StatusCode, "GetCustomerMessages");
        }
    }

    public async Task<CrmMessageContent?> GetContentAsync(int customerId, long messageId, CancellationToken cancellationToken = default)
    {
        using var request = Build(ContentPath, new ContentRequest(customerId, messageId));
        using var response = await SendAsync(request, "GetCustomerMessageContent", cancellationToken);

        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                using (var document = await ReadJsonAsync(response, cancellationToken))
                {
                    return ParseContent(document.RootElement, customerId, messageId);
                }

            case HttpStatusCode.NotFound:
                // "No such message" and "not this customer's message" are indistinguishable by design.
                return null;

            default:
                throw FailureFor(response.StatusCode, "GetCustomerMessageContent");
        }
    }

    // ---- parsing ----

    private CrmMessagePage ParseList(JsonElement root, CrmMessageQuery query)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("The response is not a JSON object.");
        }

        if (TryGet(root, "success", out var success) && success.ValueKind == JsonValueKind.False)
        {
            throw Invalid("CRM reported success=false.");
        }

        // The answer must be for the customer asked about — the ownership guarantee at the wire.
        if (!TryGetLong(root, "customerId", out var echoed) || echoed != query.CustomerId)
        {
            throw Invalid("The response does not name the customer that was requested.");
        }

        var messages = new List<CrmMessage>();
        if (TryGet(root, "messages", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid("A message is not a JSON object.");
                }

                var id = GetIdText(item, "messageId") ?? throw Invalid("A message has no messageId.");
                messages.Add(new CrmMessage(
                    id, GetDate(item, "sentDate"), GetString(item, "type") ?? "Unknown", GetString(item, "toAddress"),
                    GetString(item, "subject"), GetString(item, "message"), GetString(item, "status"), GetString(item, "errorMessage"),
                    TryGet(item, "hasContent", out var has) && has.ValueKind == JsonValueKind.True));
            }
        }

        var total = TryGetLong(root, "totalCount", out var t) && t >= 0 ? (int)Math.Min(t, int.MaxValue) : messages.Count;
        var page = TryGetLong(root, "page", out var p) && p > 0 ? (int)Math.Min(p, int.MaxValue) : query.Page;
        var pageSize = TryGetLong(root, "pageSize", out var s) && s > 0 ? (int)Math.Min(s, int.MaxValue) : query.PageSize;
        return new CrmMessagePage(query.CustomerId, total, page, pageSize, messages, GetStrings(root, "messageTypes"), GetStrings(root, "statuses"));
    }

    private CrmMessageContent ParseContent(JsonElement root, int customerId, long messageId)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("The response is not a JSON object.");
        }

        if (!TryGetLong(root, "customerId", out var echoedCustomer) || echoedCustomer != customerId
            || GetIdText(root, "messageId") is not { } echoedMessage
            || !string.Equals(echoedMessage, messageId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            throw Invalid("The response does not name the customer and message that were requested.");
        }

        var content = GetString(root, "content") ?? string.Empty;
        if (content.Length > MaxContentChars)
        {
            throw Invalid("The message content is larger than TigerCS will show.");
        }

        var isHtml = string.Equals(GetString(root, "contentType"), "html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(GetString(root, "contentType"), "text/html", StringComparison.OrdinalIgnoreCase);
        return new CrmMessageContent(echoedMessage, GetString(root, "type") ?? "Unknown", GetString(root, "subject"), isHtml, content);
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string name) =>
        TryGet(element, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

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

    private static DateTime? GetDate(JsonElement element, string name) =>
        GetString(element, name) is { } text
        && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;

    private static IReadOnlyList<string> GetStrings(JsonElement element, string name) =>
        TryGet(element, name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
            : [];

    // ---- plumbing ----

    private HttpRequestMessage Build<T>(string path, T body)
    {
        var secretKey = options.Value.SecretKey;
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            logger.LogError("Crm:SecretKey is not configured — cannot call CRM for customer messages. See docs/DEV-SETUP.md §3a.");
            throw new CrmMessageSourceException(CrmMessageSourceFailure.AuthenticationFailed, "Crm:SecretKey is not configured.");
        }

        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation(SecretHeaderName, secretKey);
        return request;
    }

    private async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            logger.LogWarning(ex, "CRM customer messages returned a malformed body.");
            throw new CrmMessageSourceException(CrmMessageSourceFailure.InvalidResponse, "CRM returned a malformed response body.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string operation, CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.SendAsync(request, cancellationToken);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "CRM {Operation} timed out.", operation);
            throw new CrmMessageSourceException(CrmMessageSourceFailure.Unavailable, "CRM request timed out.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            // InvalidOperationException: unconfigured Crm:BaseUrl (relative URI, no base address).
            logger.LogWarning(ex, "CRM {Operation} could not be reached.", operation);
            throw new CrmMessageSourceException(CrmMessageSourceFailure.Unavailable, "CRM could not be reached.", ex);
        }
    }

    private CrmMessageSourceException FailureFor(HttpStatusCode status, string operation)
    {
        switch (status)
        {
            case HttpStatusCode.BadRequest:
                logger.LogError("CRM {Operation} returned 400 Bad Request — the request does not match CRM's contract.", operation);
                return new CrmMessageSourceException(CrmMessageSourceFailure.RequestRejected, "CRM rejected the request (400).");
            case HttpStatusCode.Unauthorized:
                logger.LogError("CRM {Operation} returned 401 Unauthorized — check Crm:SecretKey.", operation);
                return new CrmMessageSourceException(CrmMessageSourceFailure.AuthenticationFailed, "CRM rejected the configured secret key (401).");
            case HttpStatusCode.Forbidden:
                logger.LogError("CRM {Operation} returned 403 Forbidden.", operation);
                return new CrmMessageSourceException(CrmMessageSourceFailure.AccessDenied, "CRM denied access (403).");
            case HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect:
                logger.LogWarning("CRM {Operation} answered with a redirect; redirects are not followed with the CRM credential.", operation);
                return new CrmMessageSourceException(CrmMessageSourceFailure.InvalidResponse, "CRM redirected the request; redirects are not followed.");
            default:
                logger.LogWarning("CRM {Operation} returned unexpected status {StatusCode}.", operation, (int)status);
                return new CrmMessageSourceException(CrmMessageSourceFailure.Unavailable, $"CRM returned status {(int)status}.");
        }
    }

    private static CrmMessageSourceException Invalid(string message) => new(CrmMessageSourceFailure.InvalidResponse, message);
}
