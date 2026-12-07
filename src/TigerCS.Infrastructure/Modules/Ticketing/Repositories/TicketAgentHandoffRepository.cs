using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.Ticketing.Repositories;

public sealed class TicketAgentHandoffRepository(TigerCsDbContext dbContext) : ITicketAgentHandoffRepository
{
    public Task<TicketAgentHandoff?> GetByIdAsync(long ticketAgentHandoffId, CancellationToken cancellationToken = default) =>
        dbContext.TicketAgentHandoffs.FirstOrDefaultAsync(
            h => h.TicketAgentHandoffId == ticketAgentHandoffId, cancellationToken);

    public Task<TicketAgentHandoff?> GetOpenByInteractionIdAsync(long ticketInteractionId, CancellationToken cancellationToken = default) =>
        dbContext.TicketAgentHandoffs.FirstOrDefaultAsync(
            h => h.TicketInteractionId == ticketInteractionId && h.ResolvedAtUtc == null, cancellationToken);

    public Task<TicketAgentHandoff?> GetByExternalWorkItemIdAsync(string externalWorkItemId, CancellationToken cancellationToken = default) =>
        dbContext.TicketAgentHandoffs.FirstOrDefaultAsync(
            h => h.ExternalWorkItemId == externalWorkItemId, cancellationToken);

    public async Task<IReadOnlyList<TicketAgentHandoff>> ListByTicketIdAsync(long ticketId, CancellationToken cancellationToken = default) =>
        await dbContext.TicketAgentHandoffs
            .Where(h => h.TicketId == ticketId)
            .OrderByDescending(h => h.RequestedAtUtc)
            .ThenByDescending(h => h.TicketAgentHandoffId)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The agent work list, joined to its ticket and its interaction in ONE
    /// query — the context an agent needs to triage (who is waiting, on which
    /// channel, since when, and whether the live session already ended)
    /// without a round trip per row.
    /// </summary>
    /// <summary>
    /// One pass over the unresolved, waiting rows — served by
    /// <c>IX_TicketAgentHandoffs_OpenByDepartment</c>, whose filter
    /// (<c>ResolvedAtUtc IS NULL</c>) and leading columns
    /// (<c>DepartmentId, RequestedAtUtc</c>) are exactly this predicate and
    /// this ordering.
    /// </summary>
    public async Task<AwaitingHumanAgentSnapshot> GetAwaitingHumanAgentSnapshotAsync(
        IReadOnlyCollection<int>? visibleDepartmentIds, CancellationToken cancellationToken = default,
        Guid? agentScopeEmployeeId = null)
    {
        var waiting = ScopedHandoffs(
            dbContext.TicketAgentHandoffs.Where(h => h.ResolvedAtUtc == null && h.Status == AgentHandoffStatus.WaitingForAgent),
            visibleDepartmentIds, agentScopeEmployeeId);

        var count = await waiting.CountAsync(cancellationToken);
        var oldest = count == 0
            ? (DateTime?)null
            : await waiting.MinAsync(h => h.RequestedAtUtc, cancellationToken);

        return new AwaitingHumanAgentSnapshot(count, oldest);
    }

    /// <summary>
    /// Department scoping for pending human work. A restricted CS Agent (<paramref name="agentScopeEmployeeId"/>) sees a work item only when it
    /// is <b>theirs</b>, exactly as the ticket queue only shows them tickets assigned to them:
    /// <list type="bullet">
    /// <item>the work item is assigned to them (a Genesys-confirmed or accepted assignment); or</item>
    /// <item>nobody holds the work item and the ticket behind it is currently assigned to them; or</item>
    /// <item>nobody holds the work item and Genesys CONFIRMED them as a handler of the ticket (<c>TicketInteractionHandlers</c>: connected via
    /// <c>routing.agentId</c> or wrote to the customer - never merely offered or ringing, which record nothing), unless a person transferred
    /// the ticket after that. This is the same evidence that lets them accept the work by id; it covers a confirmed person the ticket could not
    /// be assigned to (not an eligible Call Center agent), who would otherwise have to open the work by id; or</item>
    /// <item>a resolved, never-held work item of a ticket they may follow (the documented follow-up / historical-ticket exceptions of
    /// <c>VisibleTo</c>) - history only, never outstanding work; or</item>
    /// <item>they also hold the Department Head role and the ticket sits in one of their departments (<paramref name="visibleDepartmentIds"/>,
    /// non-empty only for that role).</item>
    /// </list>
    /// An unassigned work item of a department the agent merely belongs to, and a work item assigned to another employee, are never listed
    /// (a ticket-level exception does not expose another employee's work item). There is no "claimable" pool: self-claim is retired.
    /// Everyone else is scoped by the work item's own department, unchanged.
    /// </summary>
    private IQueryable<TicketAgentHandoff> ScopedHandoffs(
        IQueryable<TicketAgentHandoff> handoffs, IReadOnlyCollection<int>? visibleDepartmentIds, Guid? agentScopeEmployeeId)
    {
        if (agentScopeEmployeeId is not { } agentId)
        {
            return visibleDepartmentIds is null ? handoffs : handoffs.Where(h => visibleDepartmentIds.Contains(h.DepartmentId));
        }

        var followableTickets = dbContext.Tickets.VisibleTo(dbContext, visibleDepartmentIds, agentId).Select(t => t.TicketId);
        var departments = visibleDepartmentIds?.ToList() ?? [];
        return handoffs.Where(h =>
            h.AssignedEmployeeId == agentId
            || (h.AssignedEmployeeId == null
                && dbContext.Tickets.Any(t => t.TicketId == h.TicketId && t.CurrentOwnerEmployeeId == agentId))
            || (h.AssignedEmployeeId == null
                && !dbContext.Tickets.Any(t => t.TicketId == h.TicketId && t.TicketStatus == TicketStatus.Closed)   // late handler evidence on a Closed ticket grants nothing
                && dbContext.TicketInteractionHandlers.Any(x => x.TicketId == h.TicketId && x.HandledByUserId == agentId
                    && !dbContext.TicketWorkflowEvents.Any(e => e.TicketId == h.TicketId && e.EventType == WorkflowEventType.TicketTransferred
                        && e.TransferReasonCode != (byte)TicketTransferReason.SystemRouting && e.OccurredAtUtc >= x.RecordedAtUtc)))
            || (h.ResolvedAtUtc != null && h.AssignedEmployeeId == null && followableTickets.Contains(h.TicketId))
            || (departments.Count > 0
                && dbContext.Tickets.Any(t => t.TicketId == h.TicketId && departments.Contains(t.CurrentDepartmentId))));
    }

    public async Task<AgentHandoffQueryResult> SearchAsync(AgentHandoffQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var filtered = dbContext.TicketAgentHandoffs.AsQueryable();

        if (!query.IncludeResolved)
        {
            filtered = filtered.Where(h => h.ResolvedAtUtc == null);
        }

        filtered = ScopedHandoffs(filtered, query.VisibleDepartmentIds, query.AgentScopeEmployeeId);

        if (query.DepartmentId is { } departmentId)
        {
            filtered = filtered.Where(h => h.DepartmentId == departmentId);
        }

        if (query.ChannelId is { } channelId)
        {
            filtered = filtered.Where(h => h.ChannelId == channelId);
        }

        if (query.AssignedEmployeeId is { } assignedEmployeeId)
        {
            filtered = filtered.Where(h => h.AssignedEmployeeId == assignedEmployeeId);
        }

        if (query.UnassignedOnly)
        {
            filtered = filtered.Where(h => h.AssignedEmployeeId == null);
        }

        var totalCount = await filtered.CountAsync(cancellationToken);

        var items = await filtered
            // Longest wait first: the customer who has been waiting for a
            // human the longest is the one the list must surface.
            .OrderBy(h => h.RequestedAtUtc)
            .ThenBy(h => h.TicketAgentHandoffId)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Join(dbContext.Tickets, h => h.TicketId, t => t.TicketId, (h, t) => new { h, t })
            .Join(dbContext.TicketInteractions, x => x.h.TicketInteractionId, i => i.TicketInteractionId,
                (x, i) => new AgentHandoffListRow(
                    x.h,
                    x.t.TicketNumber,
                    x.t.RequestSummary,
                    x.t.TicketStatus.ToString(),
                    x.t.CategoryId != null,
                    i.CustomerName,
                    i.CustomerPhone,
                    i.GenesysConversationId,
                    i.EndedAtUtc != null))
            .ToListAsync(cancellationToken);

        return new AgentHandoffQueryResult(items, totalCount);
    }

    public async Task AddAsync(TicketAgentHandoff handoff, CancellationToken cancellationToken = default) =>
        await dbContext.TicketAgentHandoffs.AddAsync(handoff, cancellationToken);
}
