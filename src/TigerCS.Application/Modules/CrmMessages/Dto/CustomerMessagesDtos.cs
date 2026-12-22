namespace TigerCS.Application.Modules.CrmMessages.Dto;

/// <summary>What the Customer Details <b>Messages History</b> tab shows for one customer.</summary>
/// <param name="Status"><c>Ready</c> (the page below — which may legitimately be empty) or <c>NotCrmCustomer</c> (messages live in Tiger CRM).</param>
/// <param name="Message">Why there is nothing to ask CRM about, when <paramref name="Status"/> is not <c>Ready</c>.</param>
/// <param name="Items">This page, newest first.</param>
/// <param name="TotalCount">Messages matching the filters across all pages.</param>
/// <param name="Page">1-based page shown.</param>
/// <param name="PageSize">Rows per page.</param>
/// <param name="TotalPages">Pages for <paramref name="TotalCount"/> (at least 1).</param>
/// <param name="Types">Types offered by the filter.</param>
/// <param name="Statuses">Statuses offered by the filter.</param>
public sealed record CustomerMessagesDto(
    string Status, string? Message, IReadOnlyList<CustomerMessageDto> Items, int TotalCount, int Page, int PageSize, int TotalPages,
    IReadOnlyList<string> Types, IReadOnlyList<string> Statuses);

/// <param name="MessageId">CRM's message id — what the content route takes.</param>
/// <param name="SentDate">When it was sent (CRM's clock, unconverted).</param>
/// <param name="Type">CRM's message type.</param>
/// <param name="ToAddress">Where it went.</param>
/// <param name="Subject">Subject, if any.</param>
/// <param name="Message">A plain-text preview of the message (markup removed, shortened).</param>
/// <param name="Status">CRM's delivery status.</param>
/// <param name="ErrorMessage">CRM's error text, if the message failed.</param>
/// <param name="HasContent">The full content can be opened.</param>
public sealed record CustomerMessageDto(
    string MessageId, DateTime? SentDate, string Type, string? ToAddress, string? Subject, string? Message,
    string? Status, string? ErrorMessage, bool HasContent);

/// <param name="MessageId">The message.</param>
/// <param name="Type">CRM's message type.</param>
/// <param name="Subject">Subject, if any.</param>
/// <param name="IsHtml">True when <paramref name="Content"/> is HTML — to be shown only in an isolated, script-free context.</param>
/// <param name="Content">The message body.</param>
public sealed record CustomerMessageContentDto(string MessageId, string Type, string? Subject, bool IsHtml, string Content);

/// <summary>The list filters and page, as the browser asked for them. Validated by the service; nothing here is trusted.</summary>
/// <param name="Type">Type filter.</param>
/// <param name="Status">Status filter.</param>
/// <param name="DateFrom">First day, inclusive.</param>
/// <param name="DateTo">Last day, inclusive.</param>
/// <param name="Page">1-based page.</param>
/// <param name="PageSize">Rows per page (clamped).</param>
public sealed record CustomerMessagesRequest(string? Type, string? Status, DateOnly? DateFrom, DateOnly? DateTo, int? Page, int? PageSize);

public enum CustomerMessagesOutcome
{
    Success,
    InvalidRequest,

    /// <summary>The customer is not visible to this agent, or the message is not this customer's.</summary>
    NotFound,

    /// <summary>CRM could not be reached or answered 5xx.</summary>
    SourceUnavailable,

    /// <summary>CRM refused (400/401/403) or answered outside its contract: retrying will not fix it.</summary>
    SourceRejected
}

public sealed record CustomerMessagesResult<T>(CustomerMessagesOutcome Outcome, T? Value = default, string? Code = null, string? Message = null)
{
    public bool IsSuccess => Outcome == CustomerMessagesOutcome.Success;

    public static CustomerMessagesResult<T> Ok(T value) => new(CustomerMessagesOutcome.Success, value);

    public static CustomerMessagesResult<T> Fail(CustomerMessagesOutcome outcome, string code, string message) => new(outcome, default, code, message);
}
