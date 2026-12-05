using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.Ticketing.Repositories;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>
/// The Management Dashboard read model: every figure is a SQL-side count grouped by <see cref="ManagementGrouping"/> (the persisted <c>Tickets.Company</c> plus the LCS department; Leasing is one group), built from the same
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
        var leasing = await ManagementGrouping.LeasingDepartmentIdsAsync(dbContext, cancellationToken);

        Task<Dictionary<int, int>> Count(IQueryable<Ticket> source) => ManagementGrouping.CountByGroupAsync(source, leasing, cancellationToken);
        var total = await Count(created);
        var open = await Count(backlog);
        var closed = await Count(closedInRange);
        var slaBreached = await Count(backlog.Where(t => t.SlaState == SlaState.Breached));
        var byHuman = await Count(closedInRange.InClosureCategory(dbContext, TicketClosureCategory.ClosedByAgent, test));
        var byAi = await Count(closedInRange.InClosureCategory(dbContext, TicketClosureCategory.ClosedByAi, test));

        // The review of the ticket's CURRENT cycle (one per ticket), exactly as the operational Dashboard's average: a ticket is never weighted twice.
        var ratings = await closedInRange.InClosureCategory(dbContext, TicketClosureCategory.Reviewed, test)
            .Select(t => new
            {
                t.Company, t.OriginatingDepartmentId, t.CurrentDepartmentId,
                Rating = dbContext.TicketReviews
                    .Where(r => r.TicketId == t.TicketId && r.ReopenCycle == t.ReopenCount && r.IsTest == test)
                    .Select(r => (double?)r.Rating).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        var ratingByCompany = ratings
            .Where(r => r.Rating is not null)
            .GroupBy(r => Key(ManagementGrouping.GroupOf(r.Company, r.OriginatingDepartmentId, r.CurrentDepartmentId, leasing)))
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
                0, Get(byHuman, key), Get(byAi, key), rating.Sum, rating.Count);
        }).ToList();
    }

    public async Task<IReadOnlyDictionary<long, ManagementGroup?>> GetTicketGroupsAsync(
        IReadOnlyCollection<long> ticketIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<long, ManagementGroup?>();
        var leasing = await ManagementGrouping.LeasingDepartmentIdsAsync(dbContext, cancellationToken);
        foreach (var chunk in ticketIds.Distinct().Chunk(1000))
        {
            var ids = chunk;
            var rows = await dbContext.Tickets.AsNoTracking().Where(t => ids.Contains(t.TicketId))
                .Select(t => new { t.TicketId, t.Company, t.OriginatingDepartmentId, t.CurrentDepartmentId }).ToListAsync(cancellationToken);
            foreach (var row in rows) result[row.TicketId] = ManagementGrouping.GroupOf(row.Company, row.OriginatingDepartmentId, row.CurrentDepartmentId, leasing);
        }

        return result;
    }

    public async Task<(IReadOnlyList<ManagementTicketRow> Rows, int TotalCount)> GetTicketsAsync(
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
            _ => tickets.Where(t => t.CreatedAtUtc >= query.RangeStartUtc && t.CreatedAtUtc < query.RangeEndUtc)
        };

        var leasing = await ManagementGrouping.LeasingDepartmentIdsAsync(dbContext, cancellationToken);
        var totalCount = await filtered.CountAsync(cancellationToken);
        var rows = await filtered
            .OrderByDescending(t => t.CreatedAtUtc).ThenByDescending(t => t.TicketId)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(t => new
            {
                t.TicketId, t.TicketNumber, t.TicketStatus, t.SlaState, t.PriorityId, t.RequestSummary, t.CreatedAtUtc,
                t.Company, t.OriginatingDepartmentId, t.CurrentDepartmentId,
                DepartmentName = dbContext.Departments.Where(d => d.DepartmentId == t.CurrentDepartmentId).Select(d => d.Name).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        return (rows.Select(r => new ManagementTicketRow(
            r.TicketId, r.TicketNumber, ManagementGrouping.GroupOf(r.Company, r.OriginatingDepartmentId, r.CurrentDepartmentId, leasing), r.DepartmentName, r.TicketStatus, r.SlaState, r.PriorityId, r.RequestSummary, r.CreatedAtUtc)).ToList(), totalCount);
    }
}
