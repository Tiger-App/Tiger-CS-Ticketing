using TigerCS.Application.Modules.Ticketing.Abstractions;

namespace TigerCS.Application.Modules.ManagementDashboard;

/// <summary>Who actually closed a ticket. Decided from the closing audit entry - never from the assignee.</summary>
public enum ClosureActor
{
    /// <summary>A person: <c>Close</c>, or a Queueing System closure that named the employee.</summary>
    Human,

    /// <summary>The Genesys AI completed the conversation.</summary>
    Ai,

    /// <summary>The customer. No TigerCS workflow records a customer as the closing actor today, so this is never assigned.</summary>
    Customer,

    /// <summary>An automation or an integration account: inactivity, document delivery, AI-only time limit.</summary>
    System,

    /// <summary>Not verifiable: no closing audit entry for the current closure, no actor on it, or an external closure that named nobody.</summary>
    Unknown
}

/// <param name="Actor">The verified closing actor.</param>
/// <param name="EmployeeId">The employee, for <see cref="ClosureActor.Human"/> only.</param>
/// <param name="Detail">What the evidence was, in words.</param>
public sealed record ClosureAttributionResult(ClosureActor Actor, Guid? EmployeeId, string Detail);

/// <summary>The one rule behind every "closed by" figure of the Management Dashboard. Pure.</summary>
public static class ClosureAttribution
{
    /// <param name="action">The action of the ticket's latest closing audit entry, or null when it has none.</param>
    /// <param name="actorEmployeeId">That entry's actor.</param>
    /// <param name="afterValue">That entry's after-value (a Queueing closure names its employee in it).</param>
    /// <param name="auditAtUtc">When that entry was written.</param>
    /// <param name="lastLeftClosedAtUtc">The last time the ticket left Closed (reopened), or null.</param>
    /// <param name="isNonHuman">True for service / integration accounts.</param>
    public static ClosureAttributionResult Attribute(
        string? action, Guid? actorEmployeeId, string? afterValue, DateTime? auditAtUtc, DateTime? lastLeftClosedAtUtc, Func<Guid, bool> isNonHuman)
    {
        if (action is null)
        {
            return new(ClosureActor.Unknown, null, "No closing audit entry");
        }

        // The entry describes an earlier cycle: the ticket was reopened after it and closed again without one.
        if (lastLeftClosedAtUtc is { } reopened && auditAtUtc < reopened)
        {
            return new(ClosureActor.Unknown, null, "No closing audit entry since the ticket was reopened");
        }

        // A queue closure belongs to the employee who was serving the ticket, whoever or nobody the event named.
        if (action == TicketClosureAuditActions.ClosedByQueueingSystem
            && TicketClosureAuditActions.ServedBy(afterValue) is { } servedBy && !isNonHuman(servedBy))
        {
            return new(ClosureActor.Human, servedBy, "Served in the Queueing System");
        }

        switch (action)
        {
            case TicketClosureAuditActions.ClosedByAi:
                return new(ClosureActor.Ai, null, "AI completed the conversation");
            case TicketClosureAuditActions.ClosedForCustomerInactivity:
                return new(ClosureActor.System, null, "Customer inactivity");
            case TicketClosureAuditActions.ClosedForDocumentDelivery:
                return new(ClosureActor.System, null, "Document delivery");
            case TicketClosureAuditActions.ClosedForAiOnlyTimeout:
                return new(ClosureActor.System, null, "AI-only time limit");
            case TicketClosureAuditActions.ClosedByQueueingSystem
                when afterValue is null || !afterValue.Contains("ClosedByEmployeeId=", StringComparison.Ordinal)
                    || afterValue.Contains("ClosedByEmployeeId=(none)", StringComparison.Ordinal):
                return new(ClosureActor.Unknown, null, "Queueing System closure that named no employee");
            case TicketClosureAuditActions.ClosedByAgent:
            case TicketClosureAuditActions.ClosedByQueueingSystem:
                if (actorEmployeeId is not { } employee)
                {
                    return new(ClosureActor.Unknown, null, "The closing audit entry has no actor");
                }

                return isNonHuman(employee)
                    ? new(ClosureActor.System, null, "Service / integration account")
                    : new(ClosureActor.Human, employee, action == TicketClosureAuditActions.ClosedByAgent ? "Closed by employee" : "Closed in the Queueing System");
            default:
                return new(ClosureActor.Unknown, null, "Unrecognised closing action");
        }
    }
}
