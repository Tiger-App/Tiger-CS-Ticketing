using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.Ticketing.Repositories;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>
/// The Management Dashboard read model: every figure is a SQL-side count grouped by <see cref="ManagementGrouping"/> (by current department only: CS+COL, FM, LCS), built from the same
/// <see cref="TicketQueryFilters"/> predicates the operational Dashboard uses (<c>Active</c>, <c>LatestClosureBetween</c>, <c>InClosureCategory</c>) and the same
/// review-of-the-current-cycle rule, so the two dashboards cannot define a figure differently. It reads every ticket: the callers it serves hold cross-department
/// view, and the application service refuses everyone else before this runs.
/// </summary>
public sealed class ManagementDashboardQueryRepository(TigerCsDbContext dbContext) : IManagementDashboardQueryRepository
{
    private static int Key(ManagementGroup? group) => ManagementGrouping.KeyOf(group);

        public async Task<IReadOnlyList<ManagementCompanyRow>> GetCompanyRowsAsync(
        ManagementDashboardQuery query, CancellationToken cancellationToken = default)
    {
        var tickets = dbContext.Tickets.AsNoTracking();
        var created = tickets.Where(t => t.CreatedAtUtc >= query.RangeStartUtc && t.CreatedAtUtc < query.RangeEndUtc);
        var backlog = tickets.Active();
        var closedInRange = tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc);
        var test = query.ReviewsAreTest;
        var leasing = await ManagementGrouping.DepartmentGroupsAsync(dbContext, cancellationToken);

        Task<Dictionary<int, int>> Count(IQueryable<Ticket> source) => ManagementGrouping.CountByGroupAsync(source, leasing, cancellationToken);
        var total = await Count(created);
        var open = await Count(backlog);
        var closed = await Count(closedInRange);
        var slaBreached = await Count(backlog.Where(t => t.SlaState == SlaState.Breached));
        var byHuman = await Count(closedInRange.InClosureCategory(dbContext, TicketClosureCategory.ClosedByAgent, test));
        var byAi = await Count(closedInRange.InClosureCategory(dbContext, TicketClosureCategory.ClosedByAi, test));
        // Ticket Reviews: Reviewed + Not Reviewed = every closed ticket of the range, by the operational Dashboard's own predicates.
        var reviewed = await Count(closedInRange.InClosureCategory(dbContext, TicketClosureCategory.Reviewed, test));
        var notReviewed = await Count(closedInRange.InClosureCategory(dbContext, TicketClosureCategory.NotReviewed, test));

        // The review of the ticket's CURRENT cycle (one per ticket), exactly as the operational Dashboard's average: a ticket is never weighted twice.
        var ratings = await closedInRange.InClosureCategory(dbContext, TicketClosureCategory.Reviewed, test)
            .Select(t => new
            {
                t.CurrentDepartmentId,
                Rating = dbContext.TicketReviews
                    .Where(r => r.TicketId == t.TicketId && r.ReopenCycle == t.ReopenCount && r.IsTest == test)
                    .Select(r => (double?)r.Rating).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        var ratingByCompany = ratings
            .Where(r => r.Rating is not null)
            .GroupBy(r => Key(ManagementGrouping.GroupOf(r.CurrentDepartmentId, leasing)))
            .ToDictionary(g => g.Key, g => (Sum: g.Sum(x => x.Rating!.Value), Count: g.Count()));

        static int Get(Dictionary<int, int> map, int key) => map.GetValueOrDefault(key);

        var keys = new List<ManagementGroup?> { null };
        keys.AddRange(ManagementGroupRules.All.Select(c => (ManagementGroup?)c));
        return keys.Select(company =>
        {
            var key = Key(company);
            var rating = ratingByCompany.GetValueOrDefault(key);
            return new ManagementCompanyRow(
                company, Get(total, key), Get(open, key), Get(closed, key), Get(slaBreached, key), 0,
                0, Get(byHuman, key), Get(byAi, key), rating.Sum, rating.Count, Get(reviewed, key), Get(notReviewed, key));
        }).ToList();
    }

    public async Task<IReadOnlyDictionary<long, ManagementGroup?>> GetTicketGroupsAsync(
        IReadOnlyCollection<long> ticketIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<long, ManagementGroup?>();
        var leasing = await ManagementGrouping.DepartmentGroupsAsync(dbContext, cancellationToken);
        foreach (var chunk in ticketIds.Distinct().Chunk(1000))
        {
            var ids = chunk;
            var rows = await dbContext.Tickets.AsNoTracking().Where(t => ids.Contains(t.TicketId))
                .Select(t => new { t.TicketId, t.CurrentDepartmentId }).ToListAsync(cancellationToken);
            foreach (var row in rows) result[row.TicketId] = ManagementGrouping.GroupOf(row.CurrentDepartmentId, leasing);
        }

        return result;
    }

    public async Task<ManagementTicketsPage> GetTicketsAsync(
        ManagementTicketsQuery query, CancellationToken cancellationToken = default)
    {
        var tickets = dbContext.Tickets.AsNoTracking();
        if (query.Filtered)
        {
            tickets = tickets.InGroup(dbContext, query.Company);
        }

        var test = query.ReviewsAreTest;
        var filtered = query.Metric switch
        {
            ManagementMetric.Open => tickets.Active(),
            ManagementMetric.SlaBreached => tickets.Active().Where(t => t.SlaState == SlaState.Breached),
            ManagementMetric.Closed => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc),
            ManagementMetric.ClosedByHuman => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc)
                .InClosureCategory(dbContext, TicketClosureCategory.ClosedByAgent, test),
            ManagementMetric.ClosedByAi => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc)
                .InClosureCategory(dbContext, TicketClosureCategory.ClosedByAi, test),
            // The Ticket Reviews KPIs: the very predicates the counts above use (and the operational Dashboard's), so a list is exactly the number it was opened from.
            ManagementMetric.Reviewed or ManagementMetric.ReviewScore => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc)
                .InClosureCategory(dbContext, TicketClosureCategory.Reviewed, test),
            ManagementMetric.NotReviewed => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc)
                .InClosureCategory(dbContext, TicketClosureCategory.NotReviewed, test),
            _ => tickets.Where(t => t.CreatedAtUtc >= query.RangeStartUtc && t.CreatedAtUtc < query.RangeEndUtc)
        };

        var withReview = query.Metric is ManagementMetric.Reviewed or ManagementMetric.ReviewScore;
        var leasing = await ManagementGrouping.DepartmentGroupsAsync(dbContext, cancellationToken);
        var totalCount = await filtered.CountAsync(cancellationToken);

        // The mean score of the whole Reviewed set (not just the page): each ticket contributes its one current-cycle review, exactly as the dashboard's average.
        double? average = null;
        if (withReview && totalCount > 0)
        {
            average = await filtered
                .Select(t => dbContext.TicketReviews
                    .Where(r => r.TicketId == t.TicketId && r.ReopenCycle == t.ReopenCount && r.IsTest == test)
                    .Select(r => (double?)r.Rating).FirstOrDefault())
                .AverageAsync(cancellationToken);
        }

        var rows = await filtered
            .OrderByDescending(t => t.CreatedAtUtc).ThenByDescending(t => t.TicketId)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(t => new
            {
                t.TicketId, t.TicketNumber, t.TicketStatus, t.SlaState, t.PriorityId, t.RequestSummary, t.CreatedAtUtc,
                t.CurrentDepartmentId, t.ReopenCount, t.CrmBuyerCustomerName,
                DepartmentName = dbContext.Departments.Where(d => d.DepartmentId == t.CurrentDepartmentId).Select(d => d.Name).FirstOrDefault(),
                // Closure clears the owner, so a closed ticket is attributed to its last assignee (as the operational Dashboard's Reviewed list does).
                AgentId = t.CurrentOwnerEmployeeId
                    ?? dbContext.TicketAssignments.Where(a => a.TicketId == t.TicketId).OrderByDescending(a => a.TicketAssignmentId)
                        .Select(a => (Guid?)a.AssignedEmployeeId).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        // Review details and agent names for the page only: one set-based lookup each, never one per row.
        var reviews = new Dictionary<long, ManagementTicketReview>();
        var agentNames = new Dictionary<Guid, string>();
        if (withReview && rows.Count > 0)
        {
            var ids = rows.Select(r => r.TicketId).ToList();
            var cycleByTicket = rows.ToDictionary(r => r.TicketId, r => r.ReopenCount);
            var found = await dbContext.TicketReviews.AsNoTracking()
                .Where(r => ids.Contains(r.TicketId) && r.IsTest == test)
                .Select(r => new { r.TicketId, r.ReopenCycle, r.Rating, r.Comment, r.SubmittedAtUtc, r.TicketReviewInvitationId })
                .ToListAsync(cancellationToken);
            var current = found.Where(r => cycleByTicket[r.TicketId] == r.ReopenCycle).ToList();
            var invitationIds = current.Select(r => r.TicketReviewInvitationId).ToList();
            var requestedAt = await dbContext.TicketReviewInvitations.AsNoTracking()
                .Where(i => invitationIds.Contains(i.TicketReviewInvitationId))
                .ToDictionaryAsync(i => i.TicketReviewInvitationId, i => i.CreatedAtUtc, cancellationToken);
            var customerByTicket = rows.ToDictionary(r => r.TicketId, r => r.CrmBuyerCustomerName);
            foreach (var r in current)
            {
                reviews[r.TicketId] = new ManagementTicketReview(
                    r.Rating, r.Comment, r.SubmittedAtUtc, requestedAt.TryGetValue(r.TicketReviewInvitationId, out var asked) ? asked : null,
                    r.ReopenCycle, customerByTicket[r.TicketId]);
            }

            var agentIds = rows.Where(r => r.AgentId is not null).Select(r => r.AgentId!.Value).Distinct().ToList();
            agentNames = await dbContext.Employees.AsNoTracking()
                .Where(e => agentIds.Contains(e.EmployeeId))
                .ToDictionaryAsync(e => e.EmployeeId, e => e.DisplayName, cancellationToken);
        }

        return new ManagementTicketsPage(
            rows.Select(r => new ManagementTicketRow(
                r.TicketId, r.TicketNumber, ManagementGrouping.GroupOf(r.CurrentDepartmentId, leasing), r.DepartmentName, r.TicketStatus, r.SlaState, r.PriorityId, r.RequestSummary, r.CreatedAtUtc,
                reviews.GetValueOrDefault(r.TicketId),
                withReview && r.AgentId is { } agent ? agentNames.GetValueOrDefault(agent) : null)).ToList(),
            totalCount, average);
    }
}
