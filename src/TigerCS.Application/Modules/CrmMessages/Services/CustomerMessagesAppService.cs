using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.CrmMessages.Abstractions;
using TigerCS.Application.Modules.CrmMessages.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;

namespace TigerCS.Application.Modules.CrmMessages.Services;

/// <summary>
/// The Customer Details <b>Messages History</b> tab: the messages Tiger CRM has sent a customer (its broadcast recipients),
/// and the content of one of them. Nothing is stored or synchronised in TigerCS — every call asks CRM through
/// <see cref="ICrmCustomerMessageGateway"/>, on the existing authenticated CRM integration.
///
/// <para>
/// <b>Access, on every call.</b> The customer must be visible to the signed-in agent — the same department-scoped check as the
/// Customer Profile, so a key the agent cannot open yields "not found", exactly like a key that does not exist. Messages exist
/// only for a CRM customer; the CRM customer id comes from that visible profile (never from the browser). A customer with
/// no tickets is covered the same way — the id is the one in their <c>crm:{id}</c> identity. The content route additionally
/// requires CRM to confirm the message belongs to that customer, and the gateway refuses an answer for any other message.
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

    private const int MaxFilterLength = 50;
    private const int PreviewLength = 160;

    public async Task<CustomerMessagesResult<CustomerMessagesDto>> ListAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, string customerKey, CustomerMessagesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!TryCleanFilter(request.Type, out var type) || !TryCleanFilter(request.Status, out var status))
        {
            return Invalid("The type and status filters must be plain text of at most 50 characters.");
        }

        if (request.DateFrom is { } from && request.DateTo is { } to && from > to)
        {
            return Invalid("The 'from' date must not be after the 'to' date.");
        }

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
                [], 0, 1, pageSize, 1, [], []));
        }

        try
        {
            var crm = await gateway.ListAsync(new CrmMessageQuery(customerId, type, status, request.DateFrom, request.DateTo, page, pageSize), cancellationToken);

            var items = crm.Messages
                .OrderByDescending(m => m.SentDate ?? DateTime.MinValue)
                .Select(m => new CustomerMessageDto(
                    m.MessageId, m.SentDate, m.Type, m.ToAddress, m.Subject, Preview(m.Message), m.Status, m.ErrorMessage, m.HasContent))
                .ToList();

            var total = Math.Max(crm.TotalCount, items.Count);
            var types = Offered(crm.AvailableTypes, items.Select(i => i.Type), type);
            var statuses = Offered(crm.AvailableStatuses, items.Select(i => i.Status), status);
            return CustomerMessagesResult<CustomerMessagesDto>.Ok(new CustomerMessagesDto(
                "Ready", null, items, total, page, pageSize, Math.Max(1, (int)Math.Ceiling(total / (double)pageSize)), types, statuses));
        }
        catch (CrmMessageSourceException ex)
        {
            logger.LogWarning(ex, "CRM message history failed ({Failure}) for the Messages History tab.", ex.Failure);
            return FromFailure<CustomerMessagesDto>(ex.Failure);
        }
    }

    public async Task<CustomerMessagesResult<CustomerMessageContentDto>> GetContentAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, string customerKey, string? messageId,
        CancellationToken cancellationToken = default)
    {
        if (!long.TryParse(messageId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return CustomerMessagesResult<CustomerMessageContentDto>.Fail(
                CustomerMessagesOutcome.InvalidRequest, CrmMessageCodes.InvalidRequest, "The message id is not valid.");
        }

        var resolved = await ResolveCrmCustomerAsync(callerEmployeeId, callerRoles, customerKey, cancellationToken);
        if (resolved.Failure is { } failure)
        {
            return CustomerMessagesResult<CustomerMessageContentDto>.Fail(failure.Outcome, failure.Code!, failure.Message!);
        }

        if (resolved.CustomerId is not { } customerId)
        {
            return CustomerMessagesResult<CustomerMessageContentDto>.Fail(
                CustomerMessagesOutcome.NotFound, CrmMessageCodes.MessageNotFound, "This customer has no CRM message history.");
        }

        try
        {
            var content = await gateway.GetContentAsync(customerId, id, cancellationToken);
            return content is null
                ? CustomerMessagesResult<CustomerMessageContentDto>.Fail(
                    CustomerMessagesOutcome.NotFound, CrmMessageCodes.MessageNotFound, "CRM has no content for that message.")
                : CustomerMessagesResult<CustomerMessageContentDto>.Ok(
                    new CustomerMessageContentDto(content.MessageId, content.Type, content.Subject, content.IsHtml, content.Content));
        }
        catch (CrmMessageSourceException ex)
        {
            logger.LogWarning(ex, "CRM message content failed ({Failure}) for the Messages History tab.", ex.Failure);
            return FromFailure<CustomerMessageContentDto>(ex.Failure);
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
            CrmMessageSourceFailure.InvalidResponse => CrmMessageCodes.CrmInvalidResponse,
            _ => CrmMessageCodes.SourceUnavailable
        },
        failure switch
        {
            CrmMessageSourceFailure.RequestRejected => "CRM rejected the message request as malformed (400).",
            CrmMessageSourceFailure.AuthenticationFailed => "CRM rejected TigerCS's credential (401). Check Crm:SecretKey.",
            CrmMessageSourceFailure.AccessDenied => "CRM denied access to this customer's messages (403).",
            CrmMessageSourceFailure.InvalidResponse => "CRM returned a response that does not match its contract.",
            _ => "CRM's message history is unavailable right now. Try again shortly."
        });

    private static CustomerMessagesResult<CustomerMessagesDto> Invalid(string message) =>
        CustomerMessagesResult<CustomerMessagesDto>.Fail(CustomerMessagesOutcome.InvalidRequest, CrmMessageCodes.InvalidRequest, message);

    private static bool TryCleanFilter(string? value, out string? cleaned)
    {
        cleaned = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > MaxFilterLength || trimmed.Any(char.IsControl))
        {
            return false;
        }

        cleaned = trimmed;
        return true;
    }

    /// <summary>The names the filter offers: what CRM lists, what this page shows, and the current choice — each once, in order.</summary>
    private static IReadOnlyList<string> Offered(IEnumerable<string> fromCrm, IEnumerable<string?> seen, string? selected) =>
        fromCrm.Concat(seen.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!))
            .Concat(selected is null ? [] : [selected])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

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
    public const string MessageNotFound = "MESSAGE_NOT_FOUND";
    public const string SourceUnavailable = "MESSAGE_SOURCE_UNAVAILABLE";
    public const string CrmRequestRejected = "CRM_REQUEST_REJECTED";
    public const string CrmAuthenticationFailed = "CRM_AUTHENTICATION_FAILED";
    public const string CrmAccessDenied = "CRM_ACCESS_DENIED";
    public const string CrmInvalidResponse = "CRM_INVALID_RESPONSE";
}
