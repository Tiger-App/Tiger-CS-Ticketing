using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.Ticketing.Repositories;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>
/// The Management Dashboard read model: every figure is a SQL-side count grouped by current department and recorded company, placed by the configured <see cref="ManagementStructure"/>, built from the same
/// <see cref="TicketQueryFilters"/> predicates the operational Dashboard uses (<c>Active</c>, <c>LatestClosureBetween</c>, <c>InClosureCategory</c>) and the same
/// review-of-the-current-cycle rule, so the two dashboards cannot define a figure differently. It reads every ticket: the callers it serves hold cross-department
/// view, and the application service refuses everyone else before this runs.
/// </summary>
public sealed class ManagementDashboardQueryRepository(TigerCsDbContext dbContext, IServiceIdentityRegistry? serviceIdentities = null)
    : IManagementDashboardQueryRepository
{
    public Task<ManagementStructure> GetStructureAsync(CancellationToken cancellationToken = default) =>
        dbContext.LoadStructureAsync(cancellationToken);

    public async Task<IReadOnlyList<ManagementDepartmentOptionDto>> GetDepartmentOptionsAsync(CancellationToken cancellationToken = default)
    {
        var structure = await dbContext.LoadStructureAsync(cancellationToken);
        var departments = await dbContext.Departments.AsNoTracking().Where(d => d.IsActive).OrderBy(d => d.Name)
            .Select(d => new { d.DepartmentId, d.Name }).ToListAsync(cancellationToken);
        // A company with its own recorded or Leasing tickets is also offered every department those tickets currently sit in (the Call Center, say).
        var leasingDepartments = structure.Leasing.DepartmentIds.ToList();
        var leasingTypes = structure.Leasing.RequestTypeIds.ToList();
        var held = await dbContext.Tickets.AsNoTracking()
            .Where(t => t.Company != null || leasingDepartments.Contains(t.OriginatingDepartmentId)
                || (t.RequestTypeId != null && leasingTypes.Contains(t.RequestTypeId.Value)))
            .Select(t => new { t.CurrentDepartmentId, t.OriginatingDepartmentId, t.RequestTypeId, t.Company }).Distinct().ToListAsync(cancellationToken);
        var leasingCompany = structure.LeasingReportingCompany;
        return departments.Select(d =>
        {
            var keys = structure.Companies.Where(c => c.Units.Any(u => u.DepartmentId == d.DepartmentId)).Select(c => c.Key).ToList();
            var leasingDepartment = leasingCompany is not null && leasingDepartments.Contains(d.DepartmentId);
            if (!leasingDepartment && !structure.Companies.Any(c => c.Units.Any(u => u.DepartmentId == d.DepartmentId && !u.RequiresTicketCompany)))
            {
                keys.Add(ManagementCompanyKeys.Unclassified);
            }

            if (leasingCompany is not null && !keys.Contains(leasingCompany.Key)
                && (leasingDepartment || structure.Companies.Any(c => keys.Contains(c.Key) && TicketCompanyRules.IsLeasingCompany(c.TicketCompany))))
            {
                keys.Add(leasingCompany.Key);
            }

            keys.AddRange(held.Where(h => h.CurrentDepartmentId == d.DepartmentId)
                .Select(h => structure.Find(structure.CompanyIdOf(h.CurrentDepartmentId, h.Company,
                    structure.IsLeasing(h.CurrentDepartmentId, h.OriginatingDepartmentId, h.RequestTypeId)))?.Key)
                .OfType<string>().Where(k => !keys.Contains(k)).ToList());

            return new ManagementDepartmentOptionDto(d.DepartmentId, d.Name, keys);
        }).ToList();
    }

    /// <summary>
    /// Every ticket figure and breakdown, counted in memory over ONE read of the tickets: the set, each ticket's status, department, company and latest
    /// closing time are fixed by that single query, so a ticket that changes while the page loads cannot be Closed in one panel and Open (or absent) in another.
    /// </summary>
    public async Task<ManagementFigures> GetFiguresAsync(ManagementDashboardQuery query, CancellationToken cancellationToken = default)
    {
        var structure = await dbContext.LoadStructureAsync(cancellationToken);
        var (start, end, test) = (query.RangeStartUtc, query.RangeEndUtc, query.ReviewsAreTest);

        var snapshot = await Scoped(structure, query.Scope)
            .Where(t => (t.CreatedAtUtc >= start && t.CreatedAtUtc < end) || t.TicketStatus != TicketStatus.Closed
                || dbContext.TicketStatusHistoryEntries.Any(h => h.TicketId == t.TicketId && h.Dimension == TicketStatusDimension.TicketStatus
                    && h.NewValue == (byte)TicketStatus.Closed && h.OccurredAtUtc >= start))
            .Select(t => new
            {
                t.TicketId, t.CurrentDepartmentId, t.OriginatingDepartmentId, t.RequestTypeId, t.Company, t.TicketStatus, t.SlaState, t.CreatedAtUtc, t.ReopenCount,
                ClosedAtUtc = dbContext.TicketStatusHistoryEntries
                    .Where(h => h.TicketId == t.TicketId && h.Dimension == TicketStatusDimension.TicketStatus && h.NewValue == (byte)TicketStatus.Closed)
                    .Max(h => (DateTime?)h.OccurredAtUtc)
            })
            .ToListAsync(cancellationToken);

        var placed = snapshot.Select(t => (Ticket: t, Unit: new Unit(structure.CompanyIdOf(t.CurrentDepartmentId, t.Company,
            structure.IsLeasing(t.CurrentDepartmentId, t.OriginatingDepartmentId, t.RequestTypeId)), t.CurrentDepartmentId))).ToList();
        var created = placed.Where(x => x.Ticket.CreatedAtUtc >= start && x.Ticket.CreatedAtUtc < end).ToList();
        // The same statuses as TicketQueryFilters.Active.
        static bool Active(TicketStatus s) => s is TicketStatus.Open or TicketStatus.InProgress or TicketStatus.PendingCustomer or TicketStatus.PendingThirdParty;
        var backlog = placed.Where(x => Active(x.Ticket.TicketStatus)).ToList();
        var awaiting = placed.Where(x => x.Ticket.TicketStatus == TicketStatus.Resolved).ToList();
        var closed = placed.Where(x => x.Ticket.TicketStatus == TicketStatus.Closed && x.Ticket.ClosedAtUtc >= start && x.Ticket.ClosedAtUtc < end).ToList();

        var closures = await ClosuresAsync(
            closed.Select(x => new ClosedTicket(x.Ticket.TicketId)).ToList(), cancellationToken);

        // The review of each closed ticket's CURRENT cycle (one per ticket), exactly as the operational Dashboard's average: a ticket is never weighted twice.
        var ratings = new Dictionary<long, double>();
        var cycles = closed.ToDictionary(x => x.Ticket.TicketId, x => x.Ticket.ReopenCount);
        foreach (var chunk in cycles.Keys.Chunk(1000))
        {
            var ids = chunk;
            var reviews = await dbContext.TicketReviews.AsNoTracking().Where(r => ids.Contains(r.TicketId) && r.IsTest == test)
                .Select(r => new { r.TicketId, r.ReopenCycle, r.Rating }).ToListAsync(cancellationToken);
            foreach (var review in reviews.Where(r => cycles[r.TicketId] == r.ReopenCycle))
            {
                ratings[review.TicketId] = review.Rating;
            }
        }

        static Dictionary<Unit, int> CountBy<T>(IEnumerable<T> source, Func<T, Unit> unit) =>
            source.GroupBy(unit).ToDictionary(g => g.Key, g => g.Count());
        var total = CountBy(created, x => x.Unit);
        var createdClosed = CountBy(created.Where(x => x.Ticket.TicketStatus == TicketStatus.Closed), x => x.Unit);
        var createdOpen = CountBy(created.Where(x => Active(x.Ticket.TicketStatus)), x => x.Unit);
        var createdAwaiting = CountBy(created.Where(x => x.Ticket.TicketStatus == TicketStatus.Resolved), x => x.Unit);
        var open = CountBy(backlog, x => x.Unit);
        var breached = CountBy(backlog.Where(x => x.Ticket.SlaState == SlaState.Breached), x => x.Unit);
        var waiting = CountBy(awaiting, x => x.Unit);
        var closedByUnit = CountBy(closed, x => x.Unit);
        var unitByTicket = closed.ToDictionary(x => x.Ticket.TicketId, x => x.Unit);
        var byHuman = CountBy(closures.Where(c => c.Actor == ClosureActor.Human), c => unitByTicket[c.TicketId]);
        var byAi = CountBy(closures.Where(c => c.Actor == ClosureActor.Ai), c => unitByTicket[c.TicketId]);
        var reviewed = CountBy(closed.Where(x => ratings.ContainsKey(x.Ticket.TicketId)), x => x.Unit);
        var notReviewed = CountBy(closed.Where(x => !ratings.ContainsKey(x.Ticket.TicketId)), x => x.Unit);
        var ratingByUnit = closed.Where(x => ratings.ContainsKey(x.Ticket.TicketId)).GroupBy(x => x.Unit)
            .ToDictionary(g => g.Key, g => (Sum: g.Sum(x => ratings[x.Ticket.TicketId]), Count: g.Count()));

        static int Get(Dictionary<Unit, int> map, Unit key) => map.GetValueOrDefault(key);

        var rows = total.Keys.Concat(open.Keys).Concat(waiting.Keys).Concat(closedByUnit.Keys).Distinct().Select(unit =>
        {
            var rating = ratingByUnit.GetValueOrDefault(unit);
            return new ManagementCompanyRow(
                unit.CompanyId, Get(total, unit), Get(open, unit), Get(closedByUnit, unit), Get(breached, unit), 0,
                0, Get(byHuman, unit), Get(byAi, unit), rating.Sum, rating.Count, Get(reviewed, unit), Get(notReviewed, unit),
                Get(createdClosed, unit), unit.DepartmentId, Get(waiting, unit), Get(createdOpen, unit), Get(createdAwaiting, unit));
        }).ToList();

        return new ManagementFigures(rows, await InsightsAsync(
            created.Select(x => x.Ticket.TicketId).ToList(), closures, cancellationToken));
    }

    public async Task<IReadOnlyDictionary<long, ManagementPlacement>> GetPlacementsAsync(
        IReadOnlyCollection<long> ticketIds, CancellationToken cancellationToken = default, int? departmentId = null)
    {
        var result = new Dictionary<long, ManagementPlacement>();
        var structure = await dbContext.LoadStructureAsync(cancellationToken);
        foreach (var chunk in ticketIds.Distinct().Chunk(1000))
        {
            var ids = chunk;
            var rows = await dbContext.Tickets.AsNoTracking()
                .Where(t => ids.Contains(t.TicketId) && (departmentId == null || t.CurrentDepartmentId == departmentId))
                .Select(t => new { t.TicketId, t.CurrentDepartmentId, t.OriginatingDepartmentId, t.RequestTypeId, t.Company }).ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                result[row.TicketId] = new ManagementPlacement(structure.CompanyIdOf(row.CurrentDepartmentId, row.Company,
                    structure.IsLeasing(row.CurrentDepartmentId, row.OriginatingDepartmentId, row.RequestTypeId)), row.CurrentDepartmentId);
            }
        }

        return result;
    }

    public async Task<ManagementTicketsPage> GetTicketsAsync(
        ManagementTicketsQuery query, CancellationToken cancellationToken = default)
    {
        var structure = await dbContext.LoadStructureAsync(cancellationToken);
        var tickets = Scoped(structure, new ManagementTicketScope(query.Filtered, query.CompanyId, query.DepartmentId));
        if (query.FilterSource)
        {
            var channel = query.SourceChannelId;
            tickets = channel is { } id
                ? tickets.WithOriginatingChannel(dbContext, id)
                : tickets.Where(t => !dbContext.TicketInteractions.Any(i => i.TicketId == t.TicketId && i.IsOriginatingInteraction));
        }

        var test = query.ReviewsAreTest;
        var filtered = query.Metric switch
        {
            ManagementMetric.Open => tickets.Active(),
            ManagementMetric.SlaBreached => tickets.Active().Where(t => t.SlaState == SlaState.Breached),
            ManagementMetric.Closed => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc),
            // Narrowed to the verified closing actor below.
            ManagementMetric.ClosedByHuman or ManagementMetric.ClosedByAi or ManagementMetric.ClosedByOther
                => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc),
            ManagementMetric.AwaitingClosure => tickets.Where(t => t.TicketStatus == TicketStatus.Resolved),
            ManagementMetric.CreatedThenClosed => tickets.Where(t => t.CreatedAtUtc >= query.RangeStartUtc && t.CreatedAtUtc < query.RangeEndUtc
                && t.TicketStatus == TicketStatus.Closed),
            // The Ticket Reviews KPIs: the very predicates the counts above use (and the operational Dashboard's), so a list is exactly the number it was opened from.
            ManagementMetric.Reviewed or ManagementMetric.ReviewScore => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc)
                .InClosureCategory(dbContext, TicketClosureCategory.Reviewed, test),
            ManagementMetric.NotReviewed => tickets.LatestClosureBetween(dbContext, query.RangeStartUtc, query.RangeEndUtc)
                .InClosureCategory(dbContext, TicketClosureCategory.NotReviewed, test),
            _ => tickets.Where(t => t.CreatedAtUtc >= query.RangeStartUtc && t.CreatedAtUtc < query.RangeEndUtc)
        };

        var actor = query.Metric switch
        {
            ManagementMetric.ClosedByHuman => ClosureActor.Human,
            ManagementMetric.ClosedByAi => ClosureActor.Ai,
            _ => query.ClosedBy
        };
        var other = query.Metric == ManagementMetric.ClosedByOther;
        if (other || actor is not null || query.ClosedByEmployeeId is not null)
        {
            var closures = await ClosuresAsync(filtered.Where(t => t.TicketStatus == TicketStatus.Closed), cancellationToken);
            var ids = closures
                .Where(c => (!other || c.Actor is not (ClosureActor.Human or ClosureActor.Ai))
                    && (actor is null || c.Actor == actor) && (query.ClosedByEmployeeId is null || c.EmployeeId == query.ClosedByEmployeeId))
                .Select(c => c.TicketId).ToList();
            filtered = filtered.Where(t => ids.Contains(t.TicketId));
        }

        var withReview = query.Metric is ManagementMetric.Reviewed or ManagementMetric.ReviewScore;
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
                t.CurrentDepartmentId, t.OriginatingDepartmentId, t.RequestTypeId, t.Company, t.ReopenCount, t.CrmBuyerCustomerName,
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

        // Source, closing date and closing actor for the page only.
        var pageIds = rows.Select(r => r.TicketId).ToList();
        var sources = (await dbContext.TicketInteractions.AsNoTracking()
                .Where(i => pageIds.Contains(i.TicketId) && i.IsOriginatingInteraction)
                .Join(dbContext.Channels, i => i.ChannelId, c => c.ChannelId, (i, c) => new { i.TicketId, c.Name })
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.TicketId).ToDictionary(g => g.Key, g => g.First().Name);
        var pageClosures = (await ClosuresAsync(
                dbContext.Tickets.AsNoTracking().Where(t => pageIds.Contains(t.TicketId) && t.TicketStatus == TicketStatus.Closed), cancellationToken))
            .ToDictionary(c => c.TicketId);
        var closers = await EmployeeNamesAsync(pageClosures.Values.Select(c => c.EmployeeId), cancellationToken);

        return new ManagementTicketsPage(
            rows.Select(r =>
            {
                var closure = pageClosures.GetValueOrDefault(r.TicketId);
                return new ManagementTicketRow(
                    r.TicketId, r.TicketNumber, structure.CompanyIdOf(r.CurrentDepartmentId, r.Company,
                        structure.IsLeasing(r.CurrentDepartmentId, r.OriginatingDepartmentId, r.RequestTypeId)), r.DepartmentName, r.TicketStatus, r.SlaState,
                    r.PriorityId, r.RequestSummary, r.CreatedAtUtc, reviews.GetValueOrDefault(r.TicketId),
                    withReview && r.AgentId is { } agent ? agentNames.GetValueOrDefault(agent) : null,
                    sources.GetValueOrDefault(r.TicketId, NotRecorded),
                    closure?.ClosedAtUtc,
                    closure is null ? null
                        : closure.EmployeeId is { } closer ? closers.GetValueOrDefault(closer, UnknownEmployee) : closure.Actor.ToString(),
                    closure?.Detail);
            }).ToList(),
            totalCount, average);
    }

    private async Task<ManagementInsights> InsightsAsync(
        IReadOnlyList<long> createdIds, IReadOnlyList<Closure> closures, CancellationToken cancellationToken)
    {
        // One entry per created ticket: the channel of its originating interaction, or none (0).
        var originating = new Dictionary<long, byte>();
        foreach (var chunk in createdIds.Chunk(1000))
        {
            var ids = chunk;
            foreach (var i in await dbContext.TicketInteractions.AsNoTracking().Where(i => ids.Contains(i.TicketId) && i.IsOriginatingInteraction)
                         .Select(i => new { i.TicketId, i.ChannelId }).ToListAsync(cancellationToken))
            {
                originating[i.TicketId] = i.ChannelId;
            }
        }

        var counts = createdIds.GroupBy(id => originating.GetValueOrDefault(id)).ToDictionary(g => g.Key, g => g.Count());
        var channels = await dbContext.Channels.AsNoTracking().OrderBy(c => c.DisplayOrder).ThenBy(c => c.Name)
            .Select(c => new { c.ChannelId, c.Name, c.IsActive }).ToListAsync(cancellationToken);
        // The configured catalogue: an active channel shows even at zero, a retired one only when it has tickets.
        var sources = channels.Where(c => c.IsActive || counts.ContainsKey(c.ChannelId))
            .Select(c => new ManagementSourceCountDto(c.ChannelId, c.Name, counts.GetValueOrDefault(c.ChannelId))).ToList();
        if (counts.TryGetValue(0, out var unrecorded))
        {
            sources.Add(new ManagementSourceCountDto(null, NotRecorded, unrecorded));
        }

        var closedBy = Enum.GetValues<ClosureActor>()
            .Select(actor => new ManagementClosedByDto(actor.ToString(), closures.Count(c => c.Actor == actor))).ToList();
        var names = await EmployeeNamesAsync(closures.Select(c => c.EmployeeId), cancellationToken);
        var employees = closures.Where(c => c.EmployeeId is not null).GroupBy(c => c.EmployeeId!.Value)
            .Select(g => new ManagementEmployeeClosureDto(g.Key, names.GetValueOrDefault(g.Key, UnknownEmployee), g.Count()))
            .OrderByDescending(e => e.Tickets).ThenBy(e => e.EmployeeName, StringComparer.OrdinalIgnoreCase).ToList();

        return new ManagementInsights(sources, closedBy, employees, await GetDepartmentOptionsAsync(cancellationToken));
    }

    public const string NotRecorded = "Not recorded";
    public const string UnknownEmployee = "Unknown employee";

    private sealed record Unit(int? CompanyId, int DepartmentId);

    private sealed record ClosedTicket(long TicketId);

    private sealed record Closure(long TicketId, DateTime? ClosedAtUtc, ClosureActor Actor, Guid? EmployeeId, string Detail);

    private IQueryable<Ticket> Scoped(ManagementStructure structure, ManagementTicketScope? scope)
    {
        var tickets = dbContext.Tickets.AsNoTracking();
        if (scope is null) return tickets;
        if (scope.Filtered) tickets = tickets.InCompany(structure, scope.CompanyId);
        if (scope.DepartmentId is { } department) tickets = tickets.Where(t => t.CurrentDepartmentId == department);
        return tickets;
    }

    private async Task<Dictionary<Guid, string>> EmployeeNamesAsync(IEnumerable<Guid?> employeeIds, CancellationToken cancellationToken)
    {
        var ids = employeeIds.OfType<Guid>().Distinct().ToList();
        return ids.Count == 0
            ? []
            : await dbContext.Employees.AsNoTracking().Where(e => ids.Contains(e.EmployeeId))
                .ToDictionaryAsync(e => e.EmployeeId, e => e.DisplayName, cancellationToken);
    }

    /// <summary>One entry per Closed ticket of <paramref name="closed"/>: its latest closing audit entry, judged by <see cref="ClosureAttribution"/>.</summary>
    private async Task<List<Closure>> ClosuresAsync(IQueryable<Ticket> closed, CancellationToken cancellationToken) =>
        await ClosuresAsync(await closed.Select(t => new ClosedTicket(t.TicketId)).ToListAsync(cancellationToken), cancellationToken);

    private async Task<List<Closure>> ClosuresAsync(IReadOnlyList<ClosedTicket> tickets, CancellationToken cancellationToken)
    {
        var actions = TicketClosureAuditActions.AllClosures.ToList();
        var result = new List<Closure>(tickets.Count);
        bool NonHuman(Guid id) => serviceIdentities?.IsAssignmentExcluded(id) == true;

        foreach (var chunk in tickets.Chunk(1000))
        {
            var ids = chunk.Select(t => t.TicketId).ToList();
            var keys = ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();
            var audits = (await dbContext.AuditEntries.AsNoTracking()
                    .Where(a => a.EntityType == TicketClosureAuditActions.EntityType && a.EntityId != null && keys.Contains(a.EntityId)
                        && actions.Contains(a.Action))
                    .Select(a => new { a.AuditEntryId, a.EntityId, a.Action, a.ActorEmployeeId, a.AfterValue, a.OccurredAtUtc })
                    .ToListAsync(cancellationToken))
                .GroupBy(a => a.EntityId!).ToDictionary(g => g.Key, g => g.MaxBy(a => a.AuditEntryId)!);
            var history = (await dbContext.TicketStatusHistoryEntries.AsNoTracking()
                    .Where(h => ids.Contains(h.TicketId) && h.Dimension == TicketStatusDimension.TicketStatus
                        && (h.NewValue == (byte)TicketStatus.Closed || h.OldValue == (byte)TicketStatus.Closed))
                    .Select(h => new { h.TicketId, h.NewValue, h.OccurredAtUtc })
                    .ToListAsync(cancellationToken))
                .ToLookup(h => h.TicketId);

            foreach (var ticket in chunk)
            {
                var audit = audits.GetValueOrDefault(ticket.TicketId.ToString(CultureInfo.InvariantCulture));
                var own = history[ticket.TicketId].ToList();
                var closedAt = own.Where(h => h.NewValue == (byte)TicketStatus.Closed).Max(h => (DateTime?)h.OccurredAtUtc);
                var reopenedAt = own.Where(h => h.NewValue != (byte)TicketStatus.Closed).Max(h => (DateTime?)h.OccurredAtUtc);
                var verdict = ClosureAttribution.Attribute(
                    audit?.Action, audit?.ActorEmployeeId, audit?.AfterValue, audit?.OccurredAtUtc, reopenedAt, NonHuman);
                result.Add(new Closure(ticket.TicketId, closedAt, verdict.Actor, verdict.EmployeeId, verdict.Detail));
            }
        }

        return result;
    }
}
