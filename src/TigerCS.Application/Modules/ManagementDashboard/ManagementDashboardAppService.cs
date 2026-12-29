using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Common;
using TigerCS.Domain.Modules.Ticketing;

using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;

namespace TigerCS.Application.Modules.ManagementDashboard;

public enum ManagementDashboardOutcome
{
    Success,

    /// <summary>The caller does not hold CS Manager, General Manager, Chairman/CEO or System Administrator.</summary>
    Forbidden,

    /// <summary>The company or metric is not one this dashboard knows.</summary>
    InvalidRequest
}

public sealed record ManagementDashboardResult<T>(ManagementDashboardOutcome Outcome, T? Value = default) where T : class
{
    public static ManagementDashboardResult<T> Ok(T value) => new(ManagementDashboardOutcome.Success, value);

    public static ManagementDashboardResult<T> Fail(ManagementDashboardOutcome outcome) => new(outcome);
}

/// <summary>
/// The Management Dashboard (access: <see cref="ManagementDashboardAccess"/>): one company-level summary over the persisted
/// <c>Tickets.Company</c>, its ticket drill-downs and its company detail - which is the existing operational dashboard read narrowed to one company.
/// Every entry point re-checks the caller's role here, so the API policy, this service and the Web gate can never disagree.
/// </summary>
/// <remarks>
/// The cards are the configured companies (<see cref="ManagementStructure"/>), each split by its departments. Which tickets belong to a company is decided at
/// read time from the ticket's current department and, for a shared department, the company recorded on it.
/// <para/>
/// <b>Metric definitions are the operational Dashboard's, not new ones.</b> Open and SLA Breached are the current backlog (<c>Active</c>, any age); Closed,
/// Closed by Human / AI and the average review score are the closure KPIs over the latest closure date in the range; Total is the volume created in the range.
/// SLA Compliance % is the Team Performance report's: Met ÷ (Met + Breach events) over the finalized SLA clock cycles (First Response and Resolution) that fall in the range,
/// through the report's own event source and employee eligibility; pending clocks are not evaluated. Grouped by the ticket's company, so the companies add up to the report's totals row.
/// </remarks>
public sealed class ManagementDashboardAppService(
    IManagementDashboardQueryRepository repository,
    DashboardAppService dashboardAppService,
    TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService teamPerformance,
    TimeProvider timeProvider,
    CustomerNotificationModePolicy? notificationMode = null,
    ManagementDashboardGrant? grant = null)
{
    public const int MaxPageSize = 200;

    private Task<bool> AuthorizeAsync(IReadOnlyCollection<string> callerRoles) =>
        Task.FromResult(ManagementDashboardAccess.IsAllowed(callerRoles, grant?.Granted == true ? PermissionEffect.Grant : null));

    public async Task<ManagementDashboardResult<ManagementDashboardDto>> GetAsync(
        IReadOnlyCollection<string> callerRoles, ManagementDashboardRequestDto request, CancellationToken cancellationToken = default)
    {
        if (!await AuthorizeAsync(callerRoles))
        {
            return ManagementDashboardResult<ManagementDashboardDto>.Fail(ManagementDashboardOutcome.Forbidden);
        }

        var structure = await repository.GetStructureAsync(cancellationToken);
        if (!TryParseCompanyFilter(structure, request.Company, out var filtered, out var filterCompany))
        {
            return ManagementDashboardResult<ManagementDashboardDto>.Fail(ManagementDashboardOutcome.InvalidRequest);
        }

        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
        var (from, to) = DashboardAppService.ResolvePeriod(request.DateFrom, request.DateTo, UaeCalendar.Today(nowUtc));
        var (startUtc, endUtc) = UaeCalendar.DayRangeUtc(from, to);
        var reviewsAreTest = notificationMode?.IsTest == true;
        var query = new ManagementDashboardQuery(startUtc, endUtc, reviewsAreTest,
            new ManagementTicketScope(filtered, filterCompany, request.DepartmentId));

        var figures = await repository.GetFiguresAsync(query, cancellationToken);
        var rows = figures.Rows.ToList();

        // SLA Compliance is the Team Performance report's own calculation: its finalized SLA outcomes (one per breach event or on-time achievement, over the
        // employees the report lists), grouped here by the ticket's company.
        var facts = await teamPerformance.GetReportedSlaFactsAsync(from, to, cancellationToken);
        var placed = await repository.GetPlacementsAsync(
            facts.Select(f => f.TicketId).Distinct().ToList(), cancellationToken, request.DepartmentId);
        var slaByUnit = facts
            .Where(f => placed.TryGetValue(f.TicketId, out var at) && (!filtered || at.CompanyId == filterCompany))
            .GroupBy(f => placed[f.TicketId])
            .ToDictionary(g => g.Key, g => (Met: g.Count(f => !f.Breached), Breaches: g.Count(f => f.Breached)));
        rows.AddRange(slaByUnit.Select(u => new ManagementCompanyRow(
            u.Key.CompanyId, 0, 0, 0, 0, u.Value.Met, u.Value.Breaches, 0, 0, 0, 0, DepartmentId: u.Key.DepartmentId)));

        var insights = figures.Insights;
        var data = Assemble(structure, rows, from, to, nowUtc, reviewsAreTest);
        return ManagementDashboardResult<ManagementDashboardDto>.Ok(data with
        {
            // Only the companies the filters can match.
            Companies = data.Companies.Where(c => structure.FindByKey(c.CompanyKey) is { } company
                    && (!filtered || company.CompanyId == filterCompany)
                    // A company can hold tickets in a department that is not one of its own (rows are already narrowed to the department).
                    && (request.DepartmentId is null || company.Units.Any(u => u.DepartmentId == request.DepartmentId)
                        || rows.Any(r => r.CompanyId == company.CompanyId)))
                .Select(c => request.DepartmentId is { } d
                    ? c with { Departments = c.Departments?.Where(x => x.CompanyKey == d.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList() }
                    : c)
                .ToList(),
            Sources = insights.Sources,
            ClosedBy = insights.ClosedBy,
            Employees = insights.Employees,
            Departments = insights.Departments,
            CompanyOptions = structure.Companies.Select(Option).ToList(),
            UnclassifiedNeedingCompany = rows.Where(r => r.CompanyId is null && r.DepartmentId is { } d && structure.NeedsTicketCompany(d)).Sum(r => r.Total)
        });
    }

    /// <summary>The company and department filter options.</summary>
    public async Task<ManagementDashboardResult<ManagementStructureDto>> GetStructureAsync(
        IReadOnlyCollection<string> callerRoles, CancellationToken cancellationToken = default)
    {
        if (!await AuthorizeAsync(callerRoles))
        {
            return ManagementDashboardResult<ManagementStructureDto>.Fail(ManagementDashboardOutcome.Forbidden);
        }

        var structure = await repository.GetStructureAsync(cancellationToken);
        return ManagementDashboardResult<ManagementStructureDto>.Ok(new ManagementStructureDto(
            structure.Companies.Select(Option).ToList(), await repository.GetDepartmentOptionsAsync(cancellationToken)));
    }

    private static string? LocationOf(ManagementCompany company) => TicketCompanyRules.ToLeasingLocation(company.TicketCompany)?.ToString();

    private static ManagementCompanyOptionDto Option(ManagementCompany c) => new(c.CompanyId, c.Key, c.Name, LocationOf(c));

    /// <summary>The ticket list behind one number: the same predicate the number counted, for one company (or all), paged.</summary>
    public async Task<ManagementDashboardResult<ManagementTicketsDto>> GetTicketsAsync(
        IReadOnlyCollection<string> callerRoles, ManagementTicketsRequestDto request, CancellationToken cancellationToken = default)
    {
        if (!await AuthorizeAsync(callerRoles))
        {
            return ManagementDashboardResult<ManagementTicketsDto>.Fail(ManagementDashboardOutcome.Forbidden);
        }

        var structure = await repository.GetStructureAsync(cancellationToken);
        if (!TryParseMetric(request.Metric, out var metric)
            || !TryParseCompanyFilter(structure, request.Company, out var filtered, out var company))
        {
            return ManagementDashboardResult<ManagementTicketsDto>.Fail(ManagementDashboardOutcome.InvalidRequest);
        }

        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
        var (from, to) = DashboardAppService.ResolvePeriod(request.DateFrom, request.DateTo, UaeCalendar.Today(nowUtc));
        var (startUtc, endUtc) = UaeCalendar.DayRangeUtc(from, to);
        var page = request.Page < 1 ? 1 : request.Page;
        var pageSize = request.PageSize is < 1 or > MaxPageSize ? 50 : request.PageSize;

        byte? channelId = null;
        var filterSource = !string.IsNullOrWhiteSpace(request.Source);
        if (filterSource && !string.Equals(request.Source, "none", StringComparison.OrdinalIgnoreCase))
        {
            if (!byte.TryParse(request.Source, out var parsedChannel))
            {
                return ManagementDashboardResult<ManagementTicketsDto>.Fail(ManagementDashboardOutcome.InvalidRequest);
            }

            channelId = parsedChannel;
        }

        ClosureActor? closedBy = null;
        if (!string.IsNullOrWhiteSpace(request.ClosedBy))
        {
            if (char.IsDigit(request.ClosedBy.Trim()[0]) || !Enum.TryParse<ClosureActor>(request.ClosedBy, ignoreCase: true, out var actor) || !Enum.IsDefined(actor))
            {
                return ManagementDashboardResult<ManagementTicketsDto>.Fail(ManagementDashboardOutcome.InvalidRequest);
            }

            closedBy = actor;
        }

        var result = await repository.GetTicketsAsync(
            new ManagementTicketsQuery(filtered, company, metric, startUtc, endUtc, notificationMode?.IsTest == true, page, pageSize,
                request.DepartmentId, filterSource, channelId, closedBy, request.EmployeeId), cancellationToken);

        string KeyOfId(int? id) => structure.Find(id)?.Key ?? ManagementCompanyKeys.Unclassified;
        string NameOfId(int? id) => structure.Find(id)?.Name ?? TicketCompanyRules.UnclassifiedLabel;
        return ManagementDashboardResult<ManagementTicketsDto>.Ok(new ManagementTicketsDto(
            filtered ? KeyOfId(company) : ManagementCompanyKeys.All,
            metric.ToString(), from, to, page, pageSize, result.TotalCount,
            result.Rows.Select(r => new ManagementTicketRowDto(
                r.TicketId, r.TicketNumber, KeyOfId(r.CompanyId), r.DepartmentName, r.TicketStatus.ToString(), r.SlaState.ToString(),
                r.PriorityId, r.RequestSummary, r.CreatedAtUtc,
                r.Review is { } v ? new ManagementTicketReviewDto(v.Rating, v.Comment, v.SubmittedAtUtc, v.RequestedAtUtc, v.ReopenCycle, v.CustomerName) : null,
                r.AssignedAgentName, r.Source, r.ClosedAtUtc, r.ClosedBy, r.ClosedByDetail, NameOfId(r.CompanyId))).ToList(),
            result.AverageReviewScore is { } avg ? Math.Round(avg, 1, MidpointRounding.AwayFromZero) : null,
            filtered ? NameOfId(company) : "All Companies"));
    }

    /// <summary>"View Company Dashboard": the existing operational overview (its KPIs, closure figures and breakdowns) narrowed to one company or to Unclassified.</summary>
    public async Task<ManagementDashboardResult<DashboardOverviewDto>> GetCompanyOverviewAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, string? companyKey, ManagementDashboardRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!await AuthorizeAsync(callerRoles))
        {
            return ManagementDashboardResult<DashboardOverviewDto>.Fail(ManagementDashboardOutcome.Forbidden);
        }

        var structure = await repository.GetStructureAsync(cancellationToken);
        if (!TryParseCompanyFilter(structure, companyKey, out var filtered, out var company) || !filtered)
        {
            return ManagementDashboardResult<DashboardOverviewDto>.Fail(ManagementDashboardOutcome.InvalidRequest);
        }

        var overview = await dashboardAppService.GetOverviewAsync(
            callerEmployeeId, callerRoles, new DashboardOverviewRequestDto(request.DateFrom, request.DateTo, DepartmentId: request.DepartmentId), cancellationToken,
            companyFilter: new ManagementCompanyFilter(structure, company));

        // "Closed By" is this dashboard's own attribution (the verified closing actor), so the detail, the cards and the drill-downs agree.
        var (startUtc, endUtc) = UaeCalendar.DayRangeUtc(overview.Filters.DateFrom, overview.Filters.DateTo);
        var row = (await repository.GetFiguresAsync(new ManagementDashboardQuery(startUtc, endUtc, notificationMode?.IsTest == true,
            new ManagementTicketScope(true, company, request.DepartmentId)), cancellationToken)).Rows.Where(r => r.CompanyId == company).ToList();
        return ManagementDashboardResult<DashboardOverviewDto>.Ok(overview with
        {
            Kpis = overview.Kpis with
            {
                ClosedByAgentTickets = row.Sum(r => r.ClosedByHuman),
                ClosedByAiTickets = row.Sum(r => r.ClosedByAi),
                ClosedBySystemTickets = row.Sum(r => r.Closed - r.ClosedByHuman - r.ClosedByAi)
            }
        });
    }

    public static bool TryParseMetric(string? value, out ManagementMetric metric)
    {
        metric = ManagementMetric.Total;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var text = value.Trim();
        return !char.IsDigit(text[0]) && Enum.TryParse(text, ignoreCase: true, out metric) && Enum.IsDefined(metric);
    }

    /// <summary>Null / "All" = no filter; "Unclassified" = the tickets of no company; otherwise a configured company. Anything else is invalid.</summary>
    public static bool TryParseCompanyFilter(ManagementStructure structure, string? key, out bool filtered, out int? companyId)
    {
        companyId = null;
        filtered = false;
        if (string.IsNullOrWhiteSpace(key) || string.Equals(key.Trim(), ManagementCompanyKeys.All, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        companyId = structure.FindByKey(key)?.CompanyId;
        filtered = companyId is not null || string.Equals(key.Trim(), ManagementCompanyKeys.Unclassified, StringComparison.OrdinalIgnoreCase);
        return filtered;
    }

    /// <summary>
    /// Builds the page's figures from the per-department rows. Pure and deterministic: a company is the sum of its departments and the overall row the sum of
    /// every row, and every configured company and department appears even when it has no tickets.
    /// </summary>
    public static ManagementDashboardDto Assemble(
        ManagementStructure structure, IReadOnlyList<ManagementCompanyRow> rows, DateOnly from, DateOnly to, DateTime generatedAtUtc, bool reviewsAreTest)
    {
        static ManagementCompanyRow Merge(int? company, IEnumerable<ManagementCompanyRow> parts) =>
            parts.Aggregate(
                new ManagementCompanyRow(company, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                (a, r) => new ManagementCompanyRow(
                    company, a.Total + r.Total, a.Open + r.Open, a.Closed + r.Closed, a.SlaBreached + r.SlaBreached, a.SlaMet + r.SlaMet,
                    a.SlaBreachEvents + r.SlaBreachEvents, a.ClosedByHuman + r.ClosedByHuman, a.ClosedByAi + r.ClosedByAi,
                    a.RatingSum + r.RatingSum, a.RatingCount + r.RatingCount, a.Reviewed + r.Reviewed, a.NotReviewed + r.NotReviewed,
                    a.CreatedThenClosed + r.CreatedThenClosed, null, a.AwaitingClosure + r.AwaitingClosure,
                    a.CreatedStillOpen + r.CreatedStillOpen, a.CreatedAwaitingClosure + r.CreatedAwaitingClosure));

        var companies = structure.Companies.Select(c =>
        {
            var own = rows.Where(r => r.CompanyId == c.CompanyId).ToList();
            // The company's configured departments, then any other department currently holding its tickets (the Call Center, say), so the rows add up to the card.
            var elsewhere = own.Where(r => r.DepartmentId is not null).Select(r => r.DepartmentId!.Value).Distinct()
                .Except(c.Units.Select(u => u.DepartmentId))
                .Select(id => (Id: id, Name: structure.DepartmentName(id)))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);
            var departments = c.Units.Select(u => (Id: u.DepartmentId, Name: u.DepartmentName)).Concat(elsewhere).Select(d => ToDto(
                d.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), d.Name,
                Merge(c.CompanyId, own.Where(r => r.DepartmentId == d.Id)))).ToList();
            return ToDto(c.Key, c.Name, Merge(c.CompanyId, own)) with { Location = LocationOf(c), Departments = departments };
        }).ToList();

        var unplaced = rows.Where(r => structure.Find(r.CompanyId) is null).ToList();
        var unplacedDepartments = unplaced.Where(r => r.DepartmentId is not null).Select(r => r.DepartmentId!.Value).Distinct()
            .Select(id => (Id: id, Name: structure.DepartmentName(id)))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => ToDto(d.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), d.Name, Merge(null, unplaced.Where(r => r.DepartmentId == d.Id))))
            .ToList();

        return new ManagementDashboardDto(
            from, to, generatedAtUtc, reviewsAreTest,
            ToDto(ManagementCompanyKeys.All, "All Companies", Merge(null, rows)),
            companies,
            ToDto(ManagementCompanyKeys.Unclassified, TicketCompanyRules.UnclassifiedLabel, Merge(null, unplaced)) with { Departments = unplacedDepartments });
    }

    private static ManagementCompanyStatsDto ToDto(string key, string name, ManagementCompanyRow r) => new(
        key, name, r.Total, r.Open, r.Closed, r.SlaBreached,
        SlaCompliance(r.SlaMet, r.SlaBreachEvents),
        r.RatingCount > 0 ? Math.Round(r.RatingSum / r.RatingCount, 1, MidpointRounding.AwayFromZero) : null,
        r.ClosedByHuman, r.ClosedByAi, r.SlaMet, r.SlaMet + r.SlaBreachEvents, r.Reviewed, r.NotReviewed, r.CreatedThenClosed,
        AwaitingClosureTickets: r.AwaitingClosure, CreatedStillOpenTickets: r.CreatedStillOpen, CreatedAwaitingClosureTickets: r.CreatedAwaitingClosure);

    /// <summary>The Team Performance report's own formula (<see cref="TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService.CompliancePercent"/>): Met / (Met + breach events) x 100, one decimal; null when nothing was evaluated.</summary>
    public static double? SlaCompliance(int met, int breachEvents) =>
        (double?)TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService.CompliancePercent(met, breachEvents);
}
