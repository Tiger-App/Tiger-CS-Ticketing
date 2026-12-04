using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.Ticketing.Repositories;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>
/// The Management Dashboard read model: every figure is a SQL-side count grouped by the persisted <c>Tickets.Company</c>, built from the same
/// <see cref="TicketQueryFilters"/> predicates the operational Dashboard uses (<c>Active</c>, <c>LatestClosureBetween</c>, <c>InClosureCategory</c>) and the same
/// review-of-the-current-cycle rule, so the two dashboards cannot define a figure differently. It reads every ticket: the callers it serves hold cross-department
/// view, and the application service refuses everyone else before this runs.
/// </summary>
public sealed class ManagementDashboardQueryRepository(TigerCsDbContext dbContext) : IManagementDashboardQueryRepository
{
    private const int NoCompanyKey = 0;

    private static int Key(TicketCompany? company) => company is { } c ? (int)c : NoCompanyKey;

    public async Task<IReadOnlyList<ManagementCompanyRow>> GetCompanyRowsAsync(
        ManagementDashboardQuery query, CancellationToken cancellationToken = default)
    {
        var tickets = dbContext.Tickets.AsNoTracking();
        var created = tickets.Where(t => t.CreatedAtUtc >= query.RangeStartUtc && t.CreatedAtUtc < query.RangeEndUtc);
        var backlog = tickets.Active();
        var closedInRange = tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc);
        var test = query.ReviewsAreTest;

        var total = await CountByCompanyAsync(created, cancellationToken);
        var open = await CountByCompanyAsync(backlog, cancellationToken);
        var closed = await CountByCompanyAsync(closedInRange, cancellationToken);
        var slaBreached = await CountByCompanyAsync(backlog.Where(t => t.SlaState == SlaState.Breached), cancellationToken);
        var byHuman = await CountByCompanyAsync(closedInRange.InClosureCategory(dbContext, TicketClosureCategory.ClosedByAgent, test), cancellationToken);
        var byAi = await CountByCompanyAsync(closedInRange.InClosureCategory(dbContext, TicketClosureCategory.ClosedByAi, test), cancellationToken);

        // The review of the ticket's CURRENT cycle (one per ticket), exactly as the operational Dashboard's average: a ticket is never weighted twice.
        var ratings = await closedInRange.InClosureCategory(dbContext, TicketClosureCategory.Reviewed, test)
            .Select(t => new
            {
                t.Company,
                Rating = dbContext.TicketReviews
                    .Where(r => r.TicketId == t.TicketId && r.ReopenCycle == t.ReopenCount && r.IsTest == test)
                    .Select(r => (double?)r.Rating).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        var ratingByCompany = ratings
            .Where(r => r.Rating is not null)
            .GroupBy(r => Key(r.Company))
            .ToDictionary(g => g.Key, g => (Sum: g.Sum(x => x.Rating!.Value), Count: g.Count()));

        static int Get(Dictionary<int, int> map, int key) => map.GetValueOrDefault(key);

        var keys = new List<TicketCompany?> { null };
        keys.AddRange(TicketCompanyRules.All.Select(c => (TicketCompany?)c));
        return keys.Select(company =>
        {
            var key = Key(company);
            var rating = ratingByCompany.GetValueOrDefault(key);
            return new ManagementCompanyRow(
                company, Get(total, key), Get(open, key), Get(closed, key), Get(slaBreached, key), 0,
                0, Get(byHuman, key), Get(byAi, key), rating.Sum, rating.Count);
        }).ToList();
    }

    public async Task<IReadOnlyDictionary<long, TicketCompany?>> GetTicketCompaniesAsync(
        IReadOnlyCollection<long> ticketIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<long, TicketCompany?>();
        foreach (var chunk in ticketIds.Distinct().Chunk(1000))
        {
            var ids = chunk;
            var rows = await dbContext.Tickets.AsNoTracking().Where(t => ids.Contains(t.TicketId))
                .Select(t => new { t.TicketId, t.Company }).ToListAsync(cancellationToken);
            foreach (var row in rows) result[row.TicketId] = row.Company;
        }

        return result;
    }

    public async Task<(IReadOnlyList<ManagementTicketRow> Rows, int TotalCount)> GetTicketsAsync(
        ManagementTicketsQuery query, CancellationToken cancellationToken = default)
    {
        var tickets = dbContext.Tickets.AsNoTracking();
        if (query.Filtered)
        {
            var company = query.Company;
            tickets = tickets.Where(t => t.Company == company);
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

        var totalCount = await filtered.CountAsync(cancellationToken);
        var rows = await filtered
            .OrderByDescending(t => t.CreatedAtUtc).ThenByDescending(t => t.TicketId)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(t => new
            {
                t.TicketId, t.TicketNumber, t.Company, t.TicketStatus, t.SlaState, t.PriorityId, t.RequestSummary, t.CreatedAtUtc,
                DepartmentName = dbContext.Departments.Where(d => d.DepartmentId == t.CurrentDepartmentId).Select(d => d.Name).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        return (rows.Select(r => new ManagementTicketRow(
            r.TicketId, r.TicketNumber, r.Company, r.DepartmentName, r.TicketStatus, r.SlaState, r.PriorityId, r.RequestSummary, r.CreatedAtUtc)).ToList(), totalCount);
    }

    private static async Task<Dictionary<int, int>> CountByCompanyAsync(IQueryable<Ticket> tickets, CancellationToken cancellationToken)
    {
        var groups = await tickets
            .GroupBy(t => t.Company)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return groups.ToDictionary(g => Key(g.Key), g => g.Count);
    }
}
