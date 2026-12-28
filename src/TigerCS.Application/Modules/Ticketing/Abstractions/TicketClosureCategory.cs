namespace TigerCS.Application.Modules.Ticketing.Abstractions;

/// <summary>
/// The four Dashboard closure KPIs, which are also the ticket queue's
/// <c>closureCategory</c> filter — so a card and its drill-down list are
/// computed by one predicate. Every category covers currently
/// <b>Closed</b> tickets only, counted once per ticket.
///
/// <para>
/// <b>Reviewed / NotReviewed</b> split the closed tickets by whether the
/// customer submitted a satisfaction review (<c>TicketReviews</c>) for the
/// ticket's <i>current</i> cycle (<c>ReopenCycle = Ticket.ReopenCount</c>).
/// Reviews flagged <c>IsTest</c> (Test-mode links) are not customer feedback
/// and are ignored, exactly as production satisfaction reporting ignores
/// them. An invitation without a submission is not a review.
/// </para>
///
/// <para>
/// <b>ClosedByAi / ClosedByAgent</b> are decided by the ticket's most recent
/// closing audit entry (see <see cref="TicketClosureAuditActions"/>):
/// <c>AutoCloseByAi</c> is the Genesys AI closure, <c>Close</c> is a person
/// closing the ticket. A reopened ticket is judged by how it was closed the
/// last time.
/// </para>
///
/// <para>
/// <b>ClosedBySystem</b> ("System / Other") is every closed ticket that is
/// neither ClosedByAi nor ClosedByAgent — chatbot inactivity, document
/// delivery, AI-only timeout, an unattributed Queueing System closure, or a
/// closed ticket with no closing audit entry. It is defined as the exact
/// complement, so ClosedByAgent + ClosedByAi + ClosedBySystem always equals
/// Reviewed + NotReviewed (every closed ticket in scope).
/// </para>
/// </summary>
public enum TicketClosureCategory
{
    Reviewed = 1,
    NotReviewed = 2,
    ClosedByAi = 3,
    ClosedByAgent = 4,
    ClosedBySystem = 5
}

/// <summary>
/// The <c>AuditEntries.Action</c> values the ticket lifecycle writes when a
/// ticket reaches Closed (<c>EntityType</c> = <see cref="EntityType"/>,
/// <c>EntityId</c> = the ticket id). These are the values
/// <c>TicketLifecycleAppService</c> already writes; nothing new is recorded.
/// </summary>
public static class TicketClosureAuditActions
{
    public const string EntityType = "Ticket";

    /// <summary>A person closed the ticket (CS-layer role, <c>CloseAsync</c>).</summary>
    public const string ClosedByAgent = "Close";

    /// <summary>The Genesys AI finished the conversation (<c>closedByAi</c>).</summary>
    public const string ClosedByAi = "AutoCloseByAi";

    /// <summary>Chatbot customer-inactivity closure — a system closure, never attributed to the AI.</summary>
    public const string ClosedForCustomerInactivity = "AutoCloseCustomerInactivity";

    /// <summary>Document-delivery workflow closure — a system closure, never attributed to the AI.</summary>
    public const string ClosedForDocumentDelivery = "AutoCloseDocumentDelivery";

    /// <summary>AI-only time-limit closure (no human ever involved, open longer than the configured hours) — a system closure, never attributed to the AI's own completion.</summary>
    public const string ClosedForAiOnlyTimeout = "AutoCloseAiOnlyTimeout";

    /// <summary>The Queueing System closed or cancelled the ticket it owns. Attributed to the employee it names (<c>ClosedByEmployeeId=</c> in the audit value) when it identified one.</summary>
    public const string ClosedByQueueingSystem = "AutoCloseQueueingSystem";

    /// <summary>
    /// In a Queueing System closure's audit value: the employee who held the ticket when it closed, i.e. who received and served the customer. The closure is
    /// counted under them, whoever or nobody the event named; the audit actor and <c>ClosedByEmployeeId=</c> still record who performed it.
    /// </summary>
    public const string ServedByKey = "ServedByEmployeeId=";

    /// <summary>The serving employee named in a closure's audit value, or null.</summary>
    public static Guid? ServedBy(string? afterValue)
    {
        // Last occurrence: the free-text reason precedes the recorded facts.
        var at = afterValue?.LastIndexOf(ServedByKey, StringComparison.Ordinal) ?? -1;
        return at >= 0 && at + ServedByKey.Length + 36 <= afterValue!.Length && Guid.TryParse(afterValue.AsSpan(at + ServedByKey.Length, 36), out var id)
            ? id
            : null;
    }

    /// <summary>Every action that closes a ticket, so "the latest closure" considers all of them.</summary>
    public static readonly IReadOnlyList<string> AllClosures =
        [ClosedByAgent, ClosedByAi, ClosedForCustomerInactivity, ClosedForDocumentDelivery, ClosedForAiOnlyTimeout, ClosedByQueueingSystem];
}
