using TigerCS.Application.Modules.IdentityAndAccess.Abstractions;
using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Common;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.Ticketing.Services;

/// <summary>
/// The operational Dashboard read (Customer Workspace phase): KPI counts
/// and the Tickets Requiring Attention list, in one scoped repository
/// aggregate. Department visibility is resolved through the exact same
/// primitive as the ticket queue
/// (<see cref="TicketQueryAppService.ResolveVisibleDepartmentIdsAsync"/>) —
/// a department user's dashboard covers their own departments only, never
/// widened, and the caller never supplies the scope.
/// </summary>
/// <remarks>
/// Dashboard Phase 1 adds <see cref="GetOverviewAsync"/> — the Operational
/// Dashboard (filters, six KPIs, six breakdowns, Recent/Critical list) over
/// <see cref="IDashboardQueryRepository"/>. It applies the same scope
/// primitive, then intersects any requested department filter with it, so
/// a filter parameter can narrow the caller's view but never widen it.
/// </remarks>
public sealed class DashboardAppService(
    ITicketRepository ticketRepository,
    TicketQueryAppService ticketQueryAppService,
    TimeProvider timeProvider,
    IDashboardQueryRepository dashboardQueryRepository,
    IUserDepartmentAssignmentRepository userDepartmentAssignmentRepository,
    ITicketAgentHandoffRepository? agentHandoffRepository = null,
    DashboardOptions? dashboardOptions = null,
    CustomerNotificationModePolicy? notificationMode = null,
    CustomerDirectoryAppService? customerDirectoryAppService = null)
{
    /// <summary>The default volume period when no date range is requested: the last 30 UAE calendar days, today included.</summary>
    public const int DefaultPeriodDays = 30;

    /// <summary>The Recent/Critical list stays a short, scannable queue — it links to the full ticket queue for everything else.</summary>
    public const int RecentLimit = 5;

    /// <summary>
    /// The default age at which a customer waiting for a human is rendered as
    /// at risk: 15 minutes. A default, not a rule — <see cref="DashboardOptions"/>
    /// overrides it per environment. It is deliberately NOT an SLA target:
    /// Human Wait produces no breach row, no escalation and no
    /// <c>SlaDeadlineType</c>, because SLA-Architecture.md defines exactly two
    /// contractual deadlines and this is not one of them.
    /// </summary>
    public const int DefaultHumanWaitRiskThresholdSeconds = 900;

    /// <summary>How far ahead of a pending SLA deadline counts as "at risk" — a presentation threshold, not an SLA rule; the SLA clocks themselves are untouched by it.</summary>
    public static readonly TimeSpan AtRiskWindow = TimeSpan.FromHours(4);

    /// <summary>The attention list stays a short, scannable queue — it links to the full ticket queue for everything else.</summary>
    public const int AttentionLimit = 10;

    public async Task<DashboardSummaryDto> GetSummaryAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        CancellationToken cancellationToken = default)
    {
        var visibleDepartmentIds = await ticketQueryAppService.ResolveTicketViewDepartmentIdsAsync(
            callerEmployeeId, callerRoles, cancellationToken);
        var agentScope = ticketQueryAppService.ResolveTicketViewAgentScope(callerEmployeeId, callerRoles);

        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
        var snapshot = await ticketRepository.GetDashboardSnapshotAsync(
            new DashboardSnapshotQuery(
                visibleDepartmentIds,
                callerEmployeeId,
                nowUtc,
                // "Today" is the UAE calendar day (Asia/Dubai): this is the UTC instant at which it began (20:00Z the evening before).
                UaeCalendar.TodayRangeUtc(nowUtc).StartUtc,
                AtRiskWindow,
                AttentionLimit,
                agentScope,
                ticketQueryAppService.IsGenesysIntegration(callerEmployeeId, callerRoles),
                await ticketQueryAppService.SeesGenesysIntakeAsync(callerEmployeeId, callerRoles, cancellationToken)),
            cancellationToken);

        return new DashboardSummaryDto(
            snapshot.OpenTickets,
            snapshot.Unassigned,
            snapshot.SlaAtRisk,
            snapshot.SlaBreached,
            snapshot.CriticalOrHigh,
            snapshot.PendingCustomer,
            snapshot.ResolvedToday,
            snapshot.Reopened,
            snapshot.MyTickets,
            snapshot.AttentionTickets.Select(ToAttentionDto).ToList());
    }

    public async Task<DashboardOverviewDto> GetOverviewAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        DashboardOverviewRequestDto request,
        CancellationToken cancellationToken = default,
        ManagementCompanyFilter? companyFilter = null)
    {
        var resolved = await ResolveOverviewQueryAsync(callerEmployeeId, callerRoles, request, cancellationToken, companyFilter);
        var (query, dateFrom, dateTo, ticketStatus, visibleDepartmentIds, agentScope, scope, nowUtc) = (
            resolved.Query, resolved.DateFrom, resolved.DateTo, resolved.TicketStatus, resolved.VisibleDepartmentIds, resolved.AgentScope, resolved.Scope, resolved.NowUtc);

        var snapshot = await dashboardQueryRepository.GetOverviewAsync(query, cancellationToken);

        // Pending human work, scoped by exactly the same visible departments
        // the rest of this response is scoped by. Measured against the same
        // nowUtc as every other figure here, so the tile cannot disagree with
        // the queue beside it.
        var awaitingHumanAgent = agentHandoffRepository is null
            ? new AwaitingHumanAgentSnapshot(0, null)
            : await agentHandoffRepository.GetAwaitingHumanAgentSnapshotAsync(
                // A restricted agent's tile counts only their own work (the list shows the same); there is no claimable pool.
                visibleDepartmentIds, cancellationToken, agentScope);

        var oldestHumanWaitSeconds = awaitingHumanAgent.OldestRequestedAtUtc is { } oldestWaitStart
            ? (int)Math.Max(0, (nowUtc - oldestWaitStart).TotalSeconds)
            : 0;

        // Agent and request-type pickers follow the department picker: with
        // a department selected they offer only that department's people
        // and request types; otherwise the whole visible scope's.
        // The pickers list master data (departments, request types) and people. A restricted CS Agent's ticket scope is not a department
        // set, so for them the master-data pickers are unrestricted — choosing one only narrows tickets they can already see — and the
        // agent picker is empty: they have no use for other agents' ids.
        var options = await dashboardQueryRepository.GetFilterOptionsAsync(
            agentScope is null ? visibleDepartmentIds : null,
            agentDepartmentIds: agentScope is null ? scope : [],
            requestTypeDepartmentIds: agentScope is null ? scope : null,
            cancellationToken);

        return new DashboardOverviewDto(
            new DashboardAppliedFiltersDto(
                dateFrom, dateTo, request.DepartmentId, request.OwnerEmployeeId, request.ChannelId,
                request.RequestTypeId, ticketStatus?.ToString(), request.PriorityId),
            new DashboardKpisDto(
                snapshot.OpenTickets,
                snapshot.MyTickets,
                snapshot.InDepartmentQueue,
                snapshot.SlaBreached,
                snapshot.DueToday,
                snapshot.PendingApproval,
                awaitingHumanAgent.Count,
                oldestHumanWaitSeconds,
                ResolveHumanWaitRiskThreshold(dashboardOptions),
                snapshot.Closure?.Reviewed ?? 0,
                snapshot.Closure?.NotReviewed ?? 0,
                snapshot.Closure?.ClosedByAi ?? 0,
                snapshot.Closure?.ClosedByAgent ?? 0,
                notificationMode?.IsTest == true,
                snapshot.Closure?.AverageReviewRating is { } average ? Math.Round(average, 1, MidpointRounding.AwayFromZero) : null,
                snapshot.Closure?.ClosedBySystem ?? 0),
            snapshot.VolumeTotal,
            ToBreakdown(snapshot.VolumeByChannel, snapshot.VolumeTotal, k => k.ToString()),
            ToBreakdown(snapshot.VolumeByRequestType, snapshot.VolumeTotal, k => k.ToString()),
            ToBreakdown(snapshot.VolumeByDepartment, snapshot.VolumeTotal, k => k.ToString()),
            ToBreakdown(snapshot.StatusBreakdown, snapshot.VolumeTotal, k => k.ToString()),
            ToBreakdown(snapshot.PriorityBreakdown, snapshot.VolumeTotal, k => k.ToString()),
            ToBreakdown(snapshot.BacklogAgeing, snapshot.OpenTickets, k => k.ToString()),
            snapshot.RecentTickets.Select(ToRecentDto).ToList(),
            new DashboardFilterOptionsDto(
                options.Departments.Select(o => new DashboardFilterOptionDto(o.Id.ToString(), o.Label, o.GroupId, o.IsActive)).ToList(),
                options.Agents.Select(o => new DashboardFilterOptionDto(o.Id.ToString(), o.Label, o.GroupId, o.IsActive)).ToList(),
                options.Channels.Select(o => new DashboardFilterOptionDto(o.Id.ToString(), o.Label, o.GroupId, o.IsActive)).ToList(),
                options.RequestTypes.Select(o => new DashboardFilterOptionDto(o.Id.ToString(), o.Label, o.GroupId, o.IsActive)).ToList(),
                // The lifecycle's own ACTIVE statuses, exactly as the domain
                // defines them — nothing invented, and nothing omitted but the
                // legacy-readable ones, which are no longer an operational
                // choice. A historical PendingThirdParty ticket still reports
                // its real status in the breakdowns and in its own row; it is
                // only the filter that stops offering it.
                TicketStatusTransitions.ActiveStatuses.Select(s => new DashboardFilterOptionDto(s.ToString(), s.ToString())).ToList(),
                options.Priorities.Select(o => new DashboardFilterOptionDto(o.Id.ToString(), o.Label, o.GroupId, o.IsActive)).ToList()));
    }

    /// <summary>Everything <see cref="ResolveOverviewQueryAsync"/> works out from the caller and the requested filters.</summary>
    private sealed record ResolvedOverviewQuery(
        DashboardOverviewQuery Query, DateOnly DateFrom, DateOnly DateTo, TicketStatus? TicketStatus,
        IReadOnlyCollection<int>? VisibleDepartmentIds, Guid? AgentScope, IReadOnlyCollection<int>? Scope, DateTime NowUtc);

    /// <summary>
    /// The one place the caller's authority and the requested filters become a <see cref="DashboardOverviewQuery"/> - used by the overview and by the
    /// Reviewed Tickets list alike, so both are scoped (role, department, employee / manager data scope, UAE date range, review kind) identically.
    /// </summary>
    private async Task<ResolvedOverviewQuery> ResolveOverviewQueryAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, DashboardOverviewRequestDto request, CancellationToken cancellationToken,
        ManagementCompanyFilter? companyFilter = null)
    {
        var visibleDepartmentIds = await ticketQueryAppService.ResolveTicketViewDepartmentIdsAsync(
            callerEmployeeId, callerRoles, cancellationToken);
        var agentScope = ticketQueryAppService.ResolveTicketViewAgentScope(callerEmployeeId, callerRoles);

        // The approver scope needs the caller's actual memberships even for a
        // cross-department view role: a department-targeted approval is
        // decided by membership, not by view rights.
        var memberships = await userDepartmentAssignmentRepository.GetByEmployeeIdAsync(callerEmployeeId, cancellationToken);
        var approverScope = ApprovalApproverScope.Resolve(
            callerEmployeeId, callerRoles, memberships.Select(m => m.DepartmentId),
            TicketApprovalAppService.DepartmentTargetDefaultApproverRoles);

        // A requested department can only narrow the visible scope. Outside
        // it, the scope collapses to nothing — the filter never widens what
        // the caller may see, and it never errors in a way that would reveal
        // whether the department exists.
        // A restricted CS Agent's scope is "assigned to / handled by me", which a department can only narrow, never define: the department
        // filter is then applied as a filter (DashboardOverviewQuery.DepartmentId) instead of by collapsing the scope.
        var scope = agentScope is null ? ResolveScope(visibleDepartmentIds, request.DepartmentId) : visibleDepartmentIds;

        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
        var today = UaeCalendar.Today(nowUtc);
        var (dateFrom, dateTo) = ResolvePeriod(request.DateFrom, request.DateTo, today);
        // The requested dates are UAE calendar days; the SQL predicates compare the UTC column against these UTC instants.
        var (rangeStartUtc, rangeEndUtc) = UaeCalendar.DayRangeUtc(dateFrom, dateTo);
        var ticketStatus = ParseStatus(request.TicketStatus);

        var query = new DashboardOverviewQuery(
            scope,
            callerEmployeeId,
            approverScope,
            request.OwnerEmployeeId,
            request.ChannelId,
            request.RequestTypeId,
            ticketStatus,
            request.PriorityId,
            rangeStartUtc,
            rangeEndUtc,
            nowUtc,
            // "Today" is the UAE calendar day: the UTC instant at which it began.
            UaeCalendar.TodayRangeUtc(nowUtc).StartUtc,
            AtRiskWindow,
            RecentLimit,
            ReviewsAreTest: notificationMode?.IsTest == true,
            AgentScopeEmployeeId: agentScope,
            DepartmentId: request.DepartmentId,
            CreatedOnlyScope: ticketQueryAppService.IsGenesysIntegration(callerEmployeeId, callerRoles),
            OwnerVisibilityEmployeeId: callerEmployeeId,
            IncludeGenesysIntake: await ticketQueryAppService.SeesGenesysIntakeAsync(callerEmployeeId, callerRoles, cancellationToken),
            ClosedAssigneeEmployeeId: ticketQueryAppService.ResolveClosureAssigneeScope(callerEmployeeId, callerRoles),
            CompanyFilter: companyFilter);

        return new ResolvedOverviewQuery(query, dateFrom, dateTo, ticketStatus, visibleDepartmentIds, agentScope, scope, nowUtc);
    }

    /// <summary>
    /// The tickets behind the dashboard's Reviewed count (<c>GET /api/dashboard/reviewed-tickets</c>), with their reviews. Scoped by
    /// <see cref="ResolveOverviewQueryAsync"/> exactly like the overview, so <see cref="DashboardReviewedTicketsDto.TotalReviewed"/> is the count the
    /// dashboard shows; search and rating only narrow the page list. Page size is clamped to 1-100.
    /// </summary>
    public async Task<DashboardReviewedTicketsDto> GetReviewedTicketsAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        DashboardReviewedTicketsRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var resolved = await ResolveOverviewQueryAsync(callerEmployeeId, callerRoles, request.ToOverviewRequest(), cancellationToken);

        var pageSize = Math.Clamp(request.PageSize, 1, DashboardReviewedTicketsRequestDto.MaxPageSize);
        var search = request.Search?.Trim();
        if (search is { Length: > DashboardReviewedTicketsRequestDto.MaxSearchLength })
        {
            search = search[..DashboardReviewedTicketsRequestDto.MaxSearchLength];
        }

        var rating = request.Rating is >= TigerCS.Domain.Modules.CustomerReviews.TicketReview.MinRating and <= TigerCS.Domain.Modules.CustomerReviews.TicketReview.MaxRating
            ? request.Rating
            : null;
        var page = Math.Max(1, request.Page);

        var filter = new DashboardReviewedTicketsFilter(search, rating, (page - 1) * pageSize, pageSize);
        var snapshot = await dashboardQueryRepository.GetReviewedTicketsAsync(resolved.Query, filter, cancellationToken);

        // A page past the end (a filter narrowed the list since the pager was drawn) falls back to the last page rather than showing nothing.
        var lastPage = Math.Max(1, (int)Math.Ceiling(snapshot.MatchingCount / (double)pageSize));
        if (page > lastPage)
        {
            page = lastPage;
            snapshot = await dashboardQueryRepository.GetReviewedTicketsAsync(
                resolved.Query, filter with { Skip = (page - 1) * pageSize }, cancellationToken);
        }

        return new DashboardReviewedTicketsDto(
            new DashboardAppliedFiltersDto(
                resolved.DateFrom, resolved.DateTo, request.DepartmentId, request.OwnerEmployeeId, request.ChannelId,
                request.RequestTypeId, resolved.TicketStatus?.ToString(), request.PriorityId),
            snapshot.TotalReviewed,
            snapshot.AverageRating is { } average ? Math.Round(average, 1, MidpointRounding.AwayFromZero) : null,
            snapshot.MatchingCount,
            page,
            pageSize,
            notificationMode?.IsTest == true,
            snapshot.Items.Select(r => new DashboardReviewedTicketDto(
                r.TicketId, r.TicketNumber, r.Subject, r.AssignedAgentName, r.Rating, r.Comment, r.SubmittedAtUtc, r.RequestedAtUtc,
                r.CustomerName, r.ReopenCycle, r.IsTest)).ToList());
    }

    /// <summary>
    /// Customers by Location (<c>GET /api/dashboard/customers-by-location</c>), computed by the Customers directory's own query
    /// (<see cref="CustomerDirectoryAppService.CountByLocationAsync"/>) with the dashboard's range and filters, so the card and the Customers list its
    /// counts open are one query over one visibility scope. Reads only TigerCS's persisted tickets/intakes — no CRM call. A read of its own, not part of
    /// the overview: the customer aggregate is the heaviest number on the page, so it neither slows nor can fail the rest of the dashboard.
    /// Returns null when the Customers directory is not wired.
    /// </summary>
    public async Task<DashboardCustomerLocationDto?> GetCustomerLocationAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, DashboardOverviewRequestDto request, CancellationToken cancellationToken = default)
    {
        if (customerDirectoryAppService is null)
        {
            return null;
        }

        var (dateFrom, dateTo) = ResolvePeriod(request.DateFrom, request.DateTo, UaeCalendar.Today(timeProvider));
        var ticketStatus = ParseStatus(request.TicketStatus);

        var counts = await customerDirectoryAppService.CountByLocationAsync(
            callerEmployeeId, callerRoles,
            new CustomerDirectoryListRequestDto(
                DepartmentId: request.DepartmentId, DateFrom: dateFrom, DateTo: dateTo, OwnerEmployeeId: request.OwnerEmployeeId,
                ChannelId: request.ChannelId, RequestTypeId: request.RequestTypeId, TicketStatus: ticketStatus?.ToString(), PriorityId: request.PriorityId),
            cancellationToken);

        return new DashboardCustomerLocationDto(
            counts.WithinUae, Percentage(counts.WithinUae, counts.Total),
            counts.OutsideUae, Percentage(counts.OutsideUae, counts.Total),
            counts.Unknown, Percentage(counts.Unknown, counts.Total),
            counts.Total);
    }

    /// <summary>Null visible scope (cross-department) narrows to the requested department alone; a restricted scope narrows to the requested department only if it is already visible, otherwise to nothing.</summary>
    public static IReadOnlyCollection<int>? ResolveScope(IReadOnlyCollection<int>? visibleDepartmentIds, int? requestedDepartmentId)
    {
        if (requestedDepartmentId is not { } departmentId)
        {
            return visibleDepartmentIds;
        }

        if (visibleDepartmentIds is null || visibleDepartmentIds.Contains(departmentId))
        {
            return [departmentId];
        }

        return [];
    }

    /// <summary>Defaults an open-ended range to the last <see cref="DefaultPeriodDays"/> days ending today, and keeps a reversed range usable by swapping it.</summary>
    public static (DateOnly From, DateOnly To) ResolvePeriod(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var resolvedTo = to ?? today;
        var resolvedFrom = from ?? resolvedTo.AddDays(-(DefaultPeriodDays - 1));
        return resolvedFrom <= resolvedTo ? (resolvedFrom, resolvedTo) : (resolvedTo, resolvedFrom);
    }

    private static TicketStatus? ParseStatus(string? value) =>
        value is not null && Enum.TryParse<TicketStatus>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;

    /// <summary>Stable percentage: count / total × 100, one decimal, never NaN — a zero total yields 0 for every row.</summary>
    public static double Percentage(int count, int total) =>
        total <= 0 ? 0 : Math.Round(count * 100.0 / total, 1, MidpointRounding.AwayFromZero);

    private static IReadOnlyList<DashboardBreakdownItemDto> ToBreakdown<TKey>(
        IReadOnlyList<DashboardCountRow<TKey>> rows, int total, Func<TKey, string> keyText) where TKey : struct =>
        rows.Select(r => new DashboardBreakdownItemDto(
            r.Key is { } key ? keyText(key) : null, r.Label, r.Count, Percentage(r.Count, total), r.Code)).ToList();

    private static DashboardRecentTicketDto ToRecentDto(DashboardRecentTicketRow row) => new(
        row.TicketId,
        row.TicketNumber,
        row.CustomerName,
        row.UnitNumber,
        row.ProjectName,
        row.CurrentDepartmentId,
        row.DepartmentName,
        row.RequestTypeId,
        row.RequestTypeName,
        row.PriorityId,
        row.TicketStatus.ToString(),
        row.SlaState.ToString(),
        row.SlaDueAtUtc,
        row.CurrentOwnerEmployeeId,
        row.OwnerName,
        row.CreatedAtUtc,
        row.DepartmentCode,
        row.ChannelId,
        row.ChannelName,
        row.ChannelCode,
        row.LastActionByName);

    private static DashboardAttentionTicketDto ToAttentionDto(DashboardAttentionTicket row) => new(
        row.Ticket.TicketId,
        row.Ticket.TicketNumber,
        row.Ticket.CrmBuyerCustomerName,
        row.Ticket.CrmBuyerUnitNumber ?? row.Ticket.ManualUnitNumber,
        row.Ticket.PriorityId,
        row.Ticket.TicketStatus.ToString(),
        row.Ticket.SlaState.ToString(),
        row.SlaDueAtUtc,
        row.Ticket.CurrentOwnerEmployeeId,
        row.Ticket.CurrentDepartmentId,
        row.Ticket.RequestSummary,
        row.Ticket.CreatedAtUtc);

    /// <summary>A misconfigured (non-positive) threshold falls back to the default rather than painting every waiting row at risk.</summary>
    private static int ResolveHumanWaitRiskThreshold(DashboardOptions? options) =>
        options is { HumanWaitRiskThresholdSeconds: > 0 } configured
            ? configured.HumanWaitRiskThresholdSeconds
            : DefaultHumanWaitRiskThresholdSeconds;
}
