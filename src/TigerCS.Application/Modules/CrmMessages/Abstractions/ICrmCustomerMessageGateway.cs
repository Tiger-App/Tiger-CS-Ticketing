namespace TigerCS.Application.Modules.CrmMessages.Abstractions;

/// <summary>
/// Tiger CRM's customer message history — what CRM keeps in <c>tblBroadcastRecipients</c> / <c>tblBroadcast</c> — read through
/// <c>POST {Crm}/TicketingSystem/GetCustomerMessages</c> (the list) and <c>POST {Crm}/TicketingSystem/GetCustomerMessageContent</c>
/// (one message's content), over the existing authenticated CRM integration (<c>Crm:BaseUrl</c> + <c>X-SECRET-KEY</c>).
///
/// <para>
/// Messages are addressed by CRM's own <b>CustomerID</b>, taken from the customer TigerCS resolved for a visible profile — never
/// from the caller. The gateway promises that what it returns is what CRM said <i>for that customer</i>: a response that names a
/// different customer (or, for the content, a different message) is refused as an invalid response.
/// </para>
/// </summary>
public interface ICrmCustomerMessageGateway
{
    /// <summary>One page of the customer's messages, newest first, filtered by CRM. An empty page is a normal answer (CRM 404 included).</summary>
    /// <param name="query">Customer, filters and page.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="CrmMessageSourceException">CRM refused, failed, or returned something unusable.</exception>
    Task<CrmMessagePage> ListAsync(CrmMessageQuery query, CancellationToken cancellationToken = default);

    /// <summary>The content of one message, or null when CRM has none for this customer and id (unknown, or not this customer's — indistinguishable by design).</summary>
    /// <param name="customerId">CRM customer id.</param>
    /// <param name="messageId">CRM's message (recipient row) id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="CrmMessageSourceException">CRM refused, failed, or returned something unusable.</exception>
    Task<CrmMessageContent?> GetContentAsync(int customerId, long messageId, CancellationToken cancellationToken = default);
}

/// <param name="CustomerId">CRM customer id.</param>
/// <param name="Type">Message type filter (CRM's own type name), or null for all.</param>
/// <param name="Status">Status filter (CRM's own status name), or null for all.</param>
/// <param name="DateFrom">First day (inclusive), or null.</param>
/// <param name="DateTo">Last day (inclusive), or null.</param>
/// <param name="Page">1-based page.</param>
/// <param name="PageSize">Rows per page.</param>
public sealed record CrmMessageQuery(int CustomerId, string? Type, string? Status, DateOnly? DateFrom, DateOnly? DateTo, int Page, int PageSize);

/// <param name="MessageId">CRM's message id.</param>
/// <param name="SentDate">When CRM sent it, as CRM reports it (no time zone conversion).</param>
/// <param name="Type">CRM's message type (Email, SMS, WhatsApp, …) — kept as CRM names it.</param>
/// <param name="ToAddress">The address or number it went to.</param>
/// <param name="Subject">Subject, when the type has one.</param>
/// <param name="Message">The message text (may be markup for an email).</param>
/// <param name="Status">CRM's delivery status.</param>
/// <param name="ErrorMessage">CRM's error text for a failed message.</param>
/// <param name="HasContent">CRM says the full content can be opened through the content endpoint.</param>
public sealed record CrmMessage(
    string MessageId, DateTime? SentDate, string Type, string? ToAddress, string? Subject, string? Message,
    string? Status, string? ErrorMessage, bool HasContent);

/// <param name="CustomerId">The customer CRM answered for (echoed and checked by the gateway).</param>
/// <param name="TotalCount">Messages matching the filters across all pages.</param>
/// <param name="Page">The page CRM answered with.</param>
/// <param name="PageSize">The page size CRM applied.</param>
/// <param name="Messages">This page, in CRM's order.</param>
/// <param name="AvailableTypes">Type names CRM offers for the filter (may be empty — then only types seen are offered).</param>
/// <param name="AvailableStatuses">Status names CRM offers for the filter (may be empty).</param>
public sealed record CrmMessagePage(
    int CustomerId, int TotalCount, int Page, int PageSize, IReadOnlyList<CrmMessage> Messages,
    IReadOnlyList<string> AvailableTypes, IReadOnlyList<string> AvailableStatuses);

/// <param name="MessageId">The message the content belongs to (echoed and checked).</param>
/// <param name="Type">CRM's message type.</param>
/// <param name="Subject">Subject, when any.</param>
/// <param name="IsHtml">True when <paramref name="Content"/> is HTML; false when it is plain text.</param>
/// <param name="Content">The message body as CRM holds it.</param>
public sealed record CrmMessageContent(string MessageId, string Type, string? Subject, bool IsHtml, string Content);

/// <summary>Why a CRM message call could not give an answer. Each one has its own result code; none is retried blindly.</summary>
public enum CrmMessageSourceFailure
{
    /// <summary>CRM could not be reached, timed out, or answered 5xx: worth retrying later.</summary>
    Unavailable,

    /// <summary>CRM answered 400: it rejected the request as malformed.</summary>
    RequestRejected,

    /// <summary>CRM answered 401: <c>Crm:SecretKey</c> is wrong or missing.</summary>
    AuthenticationFailed,

    /// <summary>CRM answered 403: the credential is not allowed this operation/customer.</summary>
    AccessDenied,

    /// <summary>CRM answered 200 with a body that is not the contract, or names another customer/message.</summary>
    InvalidResponse
}

/// <summary>Thrown by <see cref="ICrmCustomerMessageGateway"/> with the reason in <see cref="Failure"/>.</summary>
/// <param name="failure">Why CRM could not answer.</param>
/// <param name="message">Diagnostic message (never shown to the browser).</param>
/// <param name="innerException">The underlying exception, if any.</param>
public sealed class CrmMessageSourceException(CrmMessageSourceFailure failure, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public CrmMessageSourceFailure Failure { get; } = failure;
}
