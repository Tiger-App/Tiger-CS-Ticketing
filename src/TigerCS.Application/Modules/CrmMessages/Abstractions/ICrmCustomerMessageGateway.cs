namespace TigerCS.Application.Modules.CrmMessages.Abstractions;

/// <summary>
/// Tiger CRM's customer message history — what CRM keeps in <c>tblBroadcastRecipients</c> / <c>tblBroadcast</c> — read through the
/// verified <c>GET {Crm}/TicketingSystem/GetCustomerMessages?customerID=&amp;page=&amp;pageSize=</c>, over the existing authenticated CRM
/// integration (<c>Crm:BaseUrl</c> + <c>X-SECRET-KEY</c>, no request body).
///
/// <para>
/// Messages are addressed by CRM's own <b>customerID</b>, taken from the customer TigerCS resolved for a visible profile — never from the
/// caller. <b>Known limitation:</b> CRM's response does not echo the customer id, so the gateway cannot cross-check that the answer is for the
/// customer asked about; ownership rests on TigerCS's visibility check and on CRM filtering by the id it was sent.
/// </para>
///
/// <para>
/// CRM supports <b>paging only</b>. There is no type, status or date filter and no message-content endpoint in the verified contract, so
/// none is offered here.
/// </para>
/// </summary>
public interface ICrmCustomerMessageGateway
{
    /// <summary>One page of the customer's messages, in CRM's order. A page with zero messages is returned only after a valid successful CRM answer.</summary>
    /// <param name="query">Customer and page.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="CrmMessageSourceException">CRM refused, failed, was missing the endpoint, or returned something unusable.</exception>
    Task<CrmMessagePage> ListAsync(CrmMessageQuery query, CancellationToken cancellationToken = default);
}

/// <param name="CustomerId">CRM customer id.</param>
/// <param name="Page">1-based page.</param>
/// <param name="PageSize">Rows per page.</param>
public sealed record CrmMessageQuery(int CustomerId, int Page, int PageSize);

/// <param name="MessageId">CRM's message id (<c>ID</c>).</param>
/// <param name="SentDate">When CRM sent it, as CRM reports it (<c>yyyy-MM-dd HH:mm:ss</c>, no time zone).</param>
/// <param name="Type">CRM's message type (Email, SMS, …) — kept as CRM names it.</param>
/// <param name="ToAddress">The address or number it went to.</param>
/// <param name="Subject">Subject, when the type has one.</param>
/// <param name="Message">CRM's message text (for an email it can be a placeholder such as "Open it to see the email content").</param>
/// <param name="Status">CRM's delivery status.</param>
/// <param name="ErrorMessage">CRM's error text for a failed message (empty text is null).</param>
public sealed record CrmMessage(
    string MessageId, DateTime? SentDate, string Type, string? ToAddress, string? Subject, string? Message, string? Status, string? ErrorMessage);

/// <param name="TotalCount">Messages across all pages (<c>TotalCount</c>).</param>
/// <param name="Page">The page CRM answered with.</param>
/// <param name="PageSize">The page size CRM applied.</param>
/// <param name="Messages">This page, in CRM's order (<c>Data</c>).</param>
public sealed record CrmMessagePage(int TotalCount, int Page, int PageSize, IReadOnlyList<CrmMessage> Messages);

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

    /// <summary>CRM answered 404: the route does not exist (or is not deployed). It is an integration error, never an empty history.</summary>
    EndpointNotFound,

    /// <summary>CRM answered 200 with a body that is not the contract, or reported a non-success <c>StatusCode</c>.</summary>
    InvalidResponse
}

/// <summary>Thrown by <see cref="ICrmCustomerMessageGateway"/> with the reason in <see cref="Failure"/>.</summary>
/// <param name="failure">Why CRM could not answer.</param>
/// <param name="message">Diagnostic message (never shown to the browser, never contains message text).</param>
/// <param name="innerException">The underlying exception, if any.</param>
public sealed class CrmMessageSourceException(CrmMessageSourceFailure failure, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public CrmMessageSourceFailure Failure { get; } = failure;
}
