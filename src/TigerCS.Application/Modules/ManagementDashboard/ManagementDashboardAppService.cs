using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Common;
using TigerCS.Domain.Modules.Ticketing;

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
/// The Management Dashboard (CS Manager / General Manager / Chairman-CEO / System Administrator): one company-level summary over the persisted
/// <c>Tickets.Company</c>, its ticket drill-downs and its company detail - which is the existing operational dashboard read narrowed to one company.
/// Every entry point re-checks the caller's role here, so the API policy, this service and the Web gate can never disagree.
/// </summary>
/// <remarks>
/// The cards are the three <see cref="ManagementGroup"/>s - Tiger Properties (CS, COL, REG, HO, CC, ACC), Tasleeh (FM) and Leasing (every LCS ticket, Sabeel and Hirmas together) - because the two
/// Leasing companies cannot yet be separated reliably. The grouping is derived at read time from data already stored, so it needs no migration.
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
    CustomerNotificationModePolicy? notificationMode = null)
{
    public const int MaxPageSize = 200;

    private static Task<bool> AuthorizeAsync(IReadOnlyCollection<string> callerRoles) =>
        AuthorizationGate.EvaluateAsync(callerRoles, () => Task.FromResult(ManagementDashboardAccess.IsAllowed(callerRoles)));

    public async Task<ManagementDashboardResult<ManagementDashboardDto>> GetAsync(
        IReadOnlyCollection<string> callerRoles, ManagementDashboardRequestDto request, CancellationToken cancellationToken = default)
    {
        if (!await AuthorizeAsync(callerRoles))
        {
            return ManagementDashboardResult<ManagementDashboardDto>.Fail(ManagementDashboardOutcome.Forbidden);
        }

        if (!TryParseCompanyFilter(request.Company, out var filtered, out var filterCompany))
        {
            return ManagementDashboardResult<ManagementDashboardDto>.Fail(ManagementDashboardOutcome.InvalidRequest);
        }

        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
        var (from, to) = DashboardAppService.ResolvePeriod(request.DateFrom, request.DateTo, UaeCalendar.Today(nowUtc));
        var (startUtc, endUtc) = UaeCalendar.DayRangeUtc(from, to);
        var reviewsAreTest = notificationMode?.IsTest == true;
        var query = new ManagementDashboardQuery(startUtc, endUtc, reviewsAreTest,
            new ManagementTicketScope(filtered, filterCompany, request.DepartmentId));

        var rows = (await repository.GetCompanyRowsAsync(query, cancellationToken)).ToList();

        // SLA Compliance is the Team Performance report's own calculation: its finalized SLA outcomes (one per breach event or on-time achievement, over the
        // employees the report lists), grouped here by the ticket's company.
        var facts = await teamPerformance.GetReportedSlaFactsAsync(from, to, cancellationToken);
        var groupOf = await repository.GetTicketGroupsAsync(
            facts.Select(f => f.TicketId).Distinct().ToList(), cancellationToken, request.DepartmentId);
        for (var i = 0; i < rows.Count; i++)
        {
            var company = rows[i].Company;
            var own = filtered && company != filterCompany
                ? []
                : facts.Where(f => groupOf.TryGetValue(f.TicketId, out var g) && g == company).ToList();
            rows[i] = rows[i] with { SlaMet = own.Count(f => !f.Breached), SlaBreachEvents = own.Count(f => f.Breached) };
        }

        var insights = await repository.GetInsightsAsync(query, cancellationToken);
        var data = Assemble(rows, from, to, nowUtc, reviewsAreTest);
        return ManagementDashboardResult<ManagementDashboardDto>.Ok(data with
        {
            Companies = filtered ? data.Companies.Where(c => c.CompanyKey == ManagementCompanyKeys.Of(filterCompany)).ToList() : data.Companies,
            Sources = insights.Sources,
            ClosedBy = insights.ClosedBy,
            Employees = insights.Employees,
            Departments = insights.Departments
        });
    }

    /// <summary>The ticket list behind one number: the same predicate the number counted, for one company (or all), paged.</summary>
    public async Task<ManagementDashboardResult<ManagementTicketsDto>> GetTicketsAsync(
        IReadOnlyCollection<string> callerRoles, ManagementTicketsRequestDto request, CancellationToken cancellationToken = default)
    {
        if (!await AuthorizeAsync(callerRoles))
        {
            return ManagementDashboardResult<ManagementTicketsDto>.Fail(ManagementDashboardOutcome.Forbidden);
        }

        if (!TryParseMetric(request.Metric, out var metric)
            || !TryParseCompanyFilter(request.Company, out var filtered, out var company))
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

        return ManagementDashboardResult<ManagementTicketsDto>.Ok(new ManagementTicketsDto(
            filtered ? ManagementCompanyKeys.Of(company) : ManagementCompanyKeys.All,
            metric.ToString(), from, to, page, pageSize, result.TotalCount,
            result.Rows.Select(r => new ManagementTicketRowDto(
                r.TicketId, r.TicketNumber, ManagementCompanyKeys.Of(r.Company), r.DepartmentName, r.TicketStatus.ToString(), r.SlaState.ToString(),
                r.PriorityId, r.RequestSummary, r.CreatedAtUtc,
                r.Review is { } v ? new ManagementTicketReviewDto(v.Rating, v.Comment, v.SubmittedAtUtc, v.RequestedAtUtc, v.ReopenCycle, v.CustomerName) : null,
                r.AssignedAgentName, r.Source, r.ClosedAtUtc, r.ClosedBy, r.ClosedByDetail)).ToList(),
            result.AverageReviewScore is { } avg ? Math.Round(avg, 1, MidpointRounding.AwayFromZero) : null));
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

        if (!TryParseCompanyFilter(companyKey, out var filtered, out var company) || !filtered)
        {
            return ManagementDashboardResult<DashboardOverviewDto>.Fail(ManagementDashboardOutcome.InvalidRequest);
        }

        var overview = await dashboardAppService.GetOverviewAsync(
            callerEmployeeId, callerRoles, new DashboardOverviewRequestDto(request.DateFrom, request.DateTo, DepartmentId: request.DepartmentId), cancellationToken,
            companyFilter: new ManagementCompanyFilter(company));

        // "Closed By" is this dashboard's own attribution (the verified closing actor), so the detail, the cards and the drill-downs agree.
        var (startUtc, endUtc) = UaeCalendar.DayRangeUtc(overview.Filters.DateFrom, overview.Filters.DateTo);
        var row = (await repository.GetCompanyRowsAsync(new ManagementDashboardQuery(startUtc, endUtc, notificationMode?.IsTest == true,
            new ManagementTicketScope(true, company, request.DepartmentId)), cancellationToken)).Single(r => r.Company == company);
        return ManagementDashboardResult<DashboardOverviewDto>.Ok(overview with
        {
            Kpis = overview.Kpis with
            {
                ClosedByAgentTickets = row.ClosedByHuman,
                ClosedByAiTickets = row.ClosedByAi,
                ClosedBySystemTickets = row.Closed - row.ClosedByHuman - row.ClosedByAi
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

    /// <summary>Null / "All" = no filter; "Unclassified" = the tickets with no company; otherwise a real company. Anything else is invalid.</summary>
    public static bool TryParseCompanyFilter(string? key, out bool filtered, out ManagementGroup? company)
    {
        company = null;
        filtered = false;
        if (string.IsNullOrWhiteSpace(key) || string.Equals(key.Trim(), ManagementCompanyKeys.All, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        filtered = ManagementCompanyKeys.TryParse(key, out company);
        return filtered;
    }

    /// <summary>
    /// Builds the page's figures from the grouped rows. Pure and deterministic: the overall row is the sum of every group (so it reconciles with the
    /// companies by construction), and every company appears even when it has no tickets.
    /// </summary>
    public static ManagementDashboardDto Assemble(
        IReadOnlyList<ManagementCompanyRow> rows, DateOnly from, DateOnly to, DateTime generatedAtUtc, bool reviewsAreTest)
    {
        ManagementCompanyRow Merge(ManagementGroup? company) =>
            rows.Where(r => r.Company == company).Aggregate(
                new ManagementCompanyRow(company, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                (a, r) => new ManagementCompanyRow(
                    company, a.Total + r.Total, a.Open + r.Open, a.Closed + r.Closed, a.SlaBreached + r.SlaBreached, a.SlaMet + r.SlaMet,
                    a.SlaBreachEvents + r.SlaBreachEvents, a.ClosedByHuman + r.ClosedByHuman, a.ClosedByAi + r.ClosedByAi,
                    a.RatingSum + r.RatingSum, a.RatingCount + r.RatingCount, a.Reviewed + r.Reviewed, a.NotReviewed + r.NotReviewed,
                    a.CreatedThenClosed + r.CreatedThenClosed));

        var companyRows = ManagementGroupRules.All.Select(c => Merge(c)).ToList();
        var unclassifiedRow = Merge(null);
        var all = companyRows.Append(unclassifiedRow).ToList();
        var overall = new ManagementCompanyRow(
            null,
            all.Sum(r => r.Total), all.Sum(r => r.Open), all.Sum(r => r.Closed), all.Sum(r => r.SlaBreached), all.Sum(r => r.SlaMet),
            all.Sum(r => r.SlaBreachEvents), all.Sum(r => r.ClosedByHuman), all.Sum(r => r.ClosedByAi),
            all.Sum(r => r.RatingSum), all.Sum(r => r.RatingCount), all.Sum(r => r.Reviewed), all.Sum(r => r.NotReviewed), all.Sum(r => r.CreatedThenClosed));

        return new ManagementDashboardDto(
            from, to, generatedAtUtc, reviewsAreTest,
            ToDto(ManagementCompanyKeys.All, "All Companies", overall),
            companyRows.Select(r => ToDto(ManagementCompanyKeys.Of(r.Company), ManagementGroupRules.DisplayName(r.Company!.Value), r)).ToList(),
            ToDto(ManagementCompanyKeys.Unclassified, TicketCompanyRules.UnclassifiedLabel, unclassifiedRow));
    }

    private static ManagementCompanyStatsDto ToDto(string key, string name, ManagementCompanyRow r) => new(
        key, name, r.Total, r.Open, r.Closed, r.SlaBreached,
        SlaCompliance(r.SlaMet, r.SlaBreachEvents),
        r.RatingCount > 0 ? Math.Round(r.RatingSum / r.RatingCount, 1, MidpointRounding.AwayFromZero) : null,
        r.ClosedByHuman, r.ClosedByAi, r.SlaMet, r.SlaMet + r.SlaBreachEvents, r.Reviewed, r.NotReviewed, r.CreatedThenClosed);

    /// <summary>The Team Performance report's own formula (<see cref="TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService.CompliancePercent"/>): Met / (Met + breach events) x 100, one decimal; null when nothing was evaluated.</summary>
    public static double? SlaCompliance(int met, int breachEvents) =>
        (double?)TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService.CompliancePercent(met, breachEvents);
}
