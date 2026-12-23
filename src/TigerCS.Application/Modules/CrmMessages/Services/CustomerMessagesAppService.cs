using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.CrmMessages.Abstractions;
using TigerCS.Application.Modules.CrmMessages.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;

namespace TigerCS.Application.Modules.CrmMessages.Services;

/// <summary>
/// The Customer Details <b>Messages History</b> tab: the messages Tiger CRM has sent a customer (its broadcast recipients), paged. Nothing is stored or synchronised in TigerCS — every call asks CRM through
/// <see cref="ICrmCustomerMessageGateway"/>, on the existing authenticated CRM integration.
///
/// <para>
/// <b>Access, on every call.</b> The customer must be visible to the signed-in agent — the same department-scoped check as the
/// Customer Profile, so a key the agent cannot open yields "not found", exactly like a key that does not exist. Messages exist
/// only for a CRM customer; the CRM customer id comes from that visible profile (never from the browser). A customer with
/// no tickets is covered the same way — the id is the one in their <c>crm:{id}</c> identity. CRM's response does not name the customer, so
/// the answer cannot be cross-checked; it is trusted only because the id sent came from a profile the agent may see.
/// </para>
/// </summary>
public sealed partial class CustomerMessagesAppService(
    CustomerDirectoryAppService directory,
    ICrmCustomerMessageGateway gateway,
    ILogger<CustomerMessagesAppService> logger)
{
    /// <summary>Rows per page unless the caller asks for another size.</summary>
    public const int DefaultPageSize = 25;

    /// <summary>Largest page a caller may ask for.</summary>
    public const int MaxPageSize = 100;

    private const int PreviewLength = 160;

    public async Task<CustomerMessagesResult<CustomerMessagesDto>> ListAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, string customerKey, CustomerMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        var page = request.Page is > 0 ? request.Page.Value : 1;
        var pageSize = request.PageSize is > 0 ? Math.Min(request.PageSize.Value, MaxPageSize) : DefaultPageSize;

        var resolved = await ResolveCrmCustomerAsync(callerEmployeeId, callerRoles, customerKey, cancellationToken);
        if (resolved.Failure is { } failure)
        {
            return CustomerMessagesResult<CustomerMessagesDto>.Fail(failure.Outcome, failure.Code!, failure.Message!);
        }

        if (resolved.CustomerId is not { } customerId)
        {
            return CustomerMessagesResult<CustomerMessagesDto>.Ok(new CustomerMessagesDto(
                "NotCrmCustomer", "Message history is held in Tiger CRM, so it is available only for customers identified in CRM.",
                [], 0, 1, pageSize, 1));
        }

        try
        {
            var crm = await gateway.ListAsync(new CrmMessageQuery(customerId, page, pageSize), cancellationToken);

            // CRM's order is kept as CRM gave it: CRM pages the whole history, so re-sorting one page here could only mislead.
            var items = crm.Messages
                .Select(m => new CustomerMessageDto(m.MessageId, m.SentDate, m.Type, m.ToAddress, m.Subject, Preview(m.Message), m.Status, m.ErrorMessage))
                .ToList();

            var total = Math.Max(crm.TotalCount, 0);
            return CustomerMessagesResult<CustomerMessagesDto>.Ok(new CustomerMessagesDto(
                "Ready", null, items, total, page, pageSize, Math.Max(1, (int)Math.Ceiling(total / (double)pageSize))));
        }
        catch (CrmMessageSourceException ex)
        {
            logger.LogWarning(ex, "CRM message history failed ({Failure}) for the Messages History tab.", ex.Failure);
            return FromFailure<CustomerMessagesDto>(ex.Failure);
        }
    }

    private sealed record Resolved(int? CustomerId, CustomerMessagesResult<object>? Failure);

    private async Task<Resolved> ResolveCrmCustomerAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, string customerKey, CancellationToken cancellationToken)
    {
        var profile = await directory.GetProfileAsync(callerEmployeeId, callerRoles, customerKey, cancellationToken);
        switch (profile.Outcome)
        {
            case CustomerDirectoryProfileOutcome.InvalidKey:
                return new Resolved(null, CustomerMessagesResult<object>.Fail(CustomerMessagesOutcome.InvalidRequest, CrmMessageCodes.InvalidRequest, "The customer key is not valid."));
            case CustomerDirectoryProfileOutcome.NotFound:
                // Not visible to this agent and not existing look the same.
                return new Resolved(null, CustomerMessagesResult<object>.Fail(CustomerMessagesOutcome.NotFound, "CUSTOMER_NOT_FOUND", "No customer with that key is visible to you."));
        }

        var p = profile.Response!;
        return new Resolved(p.IdentityKind == "Crm" ? p.CrmBuyerCustomerId : null, null);
    }

    private static CustomerMessagesResult<T> FromFailure<T>(CrmMessageSourceFailure failure) => CustomerMessagesResult<T>.Fail(
        failure == CrmMessageSourceFailure.Unavailable ? CustomerMessagesOutcome.SourceUnavailable : CustomerMessagesOutcome.SourceRejected,
        failure switch
        {
            CrmMessageSourceFailure.RequestRejected => CrmMessageCodes.CrmRequestRejected,
            CrmMessageSourceFailure.AuthenticationFailed => CrmMessageCodes.CrmAuthenticationFailed,
            CrmMessageSourceFailure.AccessDenied => CrmMessageCodes.CrmAccessDenied,
            CrmMessageSourceFailure.EndpointNotFound => CrmMessageCodes.CrmEndpointNotFound,
            CrmMessageSourceFailure.InvalidResponse => CrmMessageCodes.CrmInvalidResponse,
            _ => CrmMessageCodes.SourceUnavailable
        },
        failure switch
        {
            CrmMessageSourceFailure.RequestRejected => "CRM rejected the message request as malformed (400).",
            CrmMessageSourceFailure.AuthenticationFailed => "CRM rejected TigerCS's credential (401). Check Crm:SecretKey.",
            CrmMessageSourceFailure.AccessDenied => "CRM denied access to this customer's messages (403).",
            CrmMessageSourceFailure.EndpointNotFound => "CRM does not serve the message history route (404). This is an integration error, not an empty history.",
            CrmMessageSourceFailure.InvalidResponse => "CRM returned a response that does not match its contract.",
            _ => "CRM's message history is unavailable right now. Try again shortly."
        });

    /// <summary>A single plain-text line for the table: markup, scripts and styles removed, whitespace collapsed, shortened.</summary>
    public static string? Preview(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var text = BlockRegex().Replace(message, " ");
        text = TagRegex().Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        text = WhitespaceRegex().Replace(text, " ").Trim();
        if (text.Length == 0)
        {
            return null;
        }

        return text.Length <= PreviewLength ? text : text[..(PreviewLength - 1)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"<(script|style|head)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BlockRegex();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.Singleline)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}

/// <summary>Result codes of the Messages History routes (carried in the problem <c>code</c> extension).</summary>
public static class CrmMessageCodes
{
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string CrmEndpointNotFound = "CRM_ENDPOINT_NOT_FOUND";
    public const string SourceUnavailable = "MESSAGE_SOURCE_UNAVAILABLE";
    public const string CrmRequestRejected = "CRM_REQUEST_REJECTED";
    public const string CrmAuthenticationFailed = "CRM_AUTHENTICATION_FAILED";
    public const string CrmAccessDenied = "CRM_ACCESS_DENIED";
    public const string CrmInvalidResponse = "CRM_INVALID_RESPONSE";
}
