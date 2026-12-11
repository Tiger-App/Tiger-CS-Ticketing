using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Tests.Ticketing.Dashboard;

/// <summary>
/// "System / Other": every closed ticket that is neither Human Agent nor AI Agent. It is the exact complement, so
/// Human + AI + System / Other = Reviewed + Not Reviewed (Total Closed) under every scope and filter, and its drill-down lists exactly the tickets counted.
/// </summary>
public sealed class DashboardClosedBySystemTests : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;
    private static readonly string[] CrossDepartment = [Roles.CsSupervisor];
    private static readonly string[] EmployeeRoles = [Roles.DepartmentEmployee];
    private static readonly string[] ManagerRoles = [Roles.CsManager];
    private static readonly CustomerNotificationModePolicy ProductionMode = CustomerNotificationModePolicy.ProductionDefault();

    private readonly DashboardSqliteFixture _db = new();

    public void Dispose() => _db.Dispose();

    private Task<DashboardOverviewDto> OverviewAsync(Guid caller, string[] roles, DashboardOverviewRequestDto? request = null)
    {
        using var context = _db.CreateContext();
        return _db.CreateService(context, mode: ProductionMode).GetOverviewAsync(caller, roles, request ?? new DashboardOverviewRequestDto());
    }

    private async Task<long[]> QueueIdsAsync(Guid caller, string[] roles, TicketClosureCategory category, DashboardOverviewDto overview, int? departmentId = null)
    {
        using var context = _db.CreateContext();
        var result = await _db.CreateQueryService(context, mode: ProductionMode).GetQueueAsync(
            caller, roles,
            new TicketListRequestDto(departmentId, null, null, nameof(TicketStatus.Closed), null, null, null, null, null, 1, 100,
                ClosureCategory: category.ToString(), ClosedFrom: overview.Filters.DateFrom, ClosedTo: overview.Filters.DateTo));
        return result.Items.Select(t => t.TicketId).OrderBy(x => x).ToArray();
    }

    private Ticket Closed(int departmentId, string? action, string afterValue = "Closed", DateTime? closedAtUtc = null, Guid? owner = null)
    {
        using var context = _db.CreateContext();
        var ticket = _db.AddTicket(context, departmentId, owner: owner, status: TicketStatus.Closed, closedAtUtc: closedAtUtc);
        if (owner is { } assignee)
        {
            _db.AddAssignmentHistory(context, ticket, assignee);
        }

        if (action is not null)
        {
            _db.AddClosureAudit(context, ticket, action, actor: Guid.NewGuid(), afterValue: afterValue);
        }

        return ticket;
    }

    private static int Attributed(DashboardKpisDto k) => k.ClosedByAgentTickets + k.ClosedByAiTickets + k.ClosedBySystemTickets;

    private static int Total(DashboardKpisDto k) => k.ReviewedTickets + k.NotReviewedTickets;

    [Fact]
    public async Task EveryClosureReason_FallsInExactlyOneBucket_AndTheThreeBucketsEqualTotalClosed()
    {
        var cs = _db.CustomerServiceId;
        var human = Closed(cs, TicketClosureAuditActions.ClosedByAgent);
        var queueingNamed = Closed(cs, TicketClosureAuditActions.ClosedByQueueingSystem, "Closed; ClosedByEmployeeId=" + Guid.NewGuid());
        var ai = Closed(cs, TicketClosureAuditActions.ClosedByAi);
        var inactivity = Closed(cs, TicketClosureAuditActions.ClosedForCustomerInactivity);
        var documents = Closed(cs, TicketClosureAuditActions.ClosedForDocumentDelivery);
        var aiTimeout = Closed(cs, TicketClosureAuditActions.ClosedForAiOnlyTimeout);
        var queueingNone = Closed(cs, TicketClosureAuditActions.ClosedByQueueingSystem, "Closed; ClosedByEmployeeId=(none)");
        var noAudit = Closed(cs, null);

        var overview = await OverviewAsync(Guid.NewGuid(), CrossDepartment);
        var k = overview.Kpis;

        Assert.Equal(2, k.ClosedByAgentTickets);
        Assert.Equal(1, k.ClosedByAiTickets);
        Assert.Equal(5, k.ClosedBySystemTickets);
        Assert.Equal(8, Total(k));
        Assert.Equal(Total(k), Attributed(k));

        // The three drill-downs are disjoint and together list every closed ticket.
        var agentIds = await QueueIdsAsync(Guid.NewGuid(), CrossDepartment, TicketClosureCategory.ClosedByAgent, overview);
        var aiIds = await QueueIdsAsync(Guid.NewGuid(), CrossDepartment, TicketClosureCategory.ClosedByAi, overview);
        var systemIds = await QueueIdsAsync(Guid.NewGuid(), CrossDepartment, TicketClosureCategory.ClosedBySystem, overview);
        Assert.Equal(new[] { human.TicketId, queueingNamed.TicketId }.OrderBy(x => x), agentIds);
        Assert.Equal([ai.TicketId], aiIds);
        Assert.Equal(new[] { inactivity.TicketId, documents.TicketId, aiTimeout.TicketId, queueingNone.TicketId, noAudit.TicketId }.OrderBy(x => x), systemIds);
        Assert.Empty(agentIds.Intersect(systemIds));
        Assert.Empty(aiIds.Intersect(systemIds));
    }

    [Fact]
    public async Task AReopenedTicket_IsJudgedByItsLatestClosure_SoItMovesBetweenBuckets()
    {
        var ticket = Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedByAi);
        using (var write = _db.CreateContext())
        {
            // Later closed again by the inactivity job: the latest closure decides, so it is no longer AI and is System / Other.
            _db.AddClosureAudit(write, ticket, TicketClosureAuditActions.ClosedForCustomerInactivity);
        }

        var k = (await OverviewAsync(Guid.NewGuid(), CrossDepartment)).Kpis;

        Assert.Equal((0, 0, 1), (k.ClosedByAgentTickets, k.ClosedByAiTickets, k.ClosedBySystemTickets));
        Assert.Equal(Total(k), Attributed(k));
    }

    [Fact]
    public async Task SystemOther_FollowsTheClosureDateRange_AndIgnoresTheStatusFilter()
    {
        Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedForCustomerInactivity);
        Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedForCustomerInactivity, closedAtUtc: Now.AddDays(-70));   // outside the default period
        Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedByAgent);

        var inPeriod = await OverviewAsync(Guid.NewGuid(), CrossDepartment);
        var withStatusFilter = await OverviewAsync(Guid.NewGuid(), CrossDepartment, new DashboardOverviewRequestDto(TicketStatus: nameof(TicketStatus.Open)));

        Assert.Equal(1, inPeriod.Kpis.ClosedBySystemTickets);
        Assert.Equal(inPeriod.Kpis.ClosedBySystemTickets, withStatusFilter.Kpis.ClosedBySystemTickets);
        Assert.Equal(Total(withStatusFilter.Kpis), Attributed(withStatusFilter.Kpis));
    }

    [Fact]
    public async Task DepartmentHeadScope_AndDepartmentFilter_NeverWidenSystemOther_AndStillReconcile()
    {
        Closed(_db.CollectionsId, TicketClosureAuditActions.ClosedForDocumentDelivery);
        Closed(_db.CollectionsId, TicketClosureAuditActions.ClosedByAgent);
        Closed(_db.RegistrationId, TicketClosureAuditActions.ClosedForCustomerInactivity);
        Closed(_db.RegistrationId, null);

        var head = await OverviewAsync(_db.CollectionsHeadId, [Roles.DepartmentHead]);
        var headAskingForRegistration = await OverviewAsync(_db.CollectionsHeadId, [Roles.DepartmentHead], new DashboardOverviewRequestDto(DepartmentId: _db.RegistrationId));
        var supervisor = await OverviewAsync(Guid.NewGuid(), CrossDepartment);
        var supervisorRegistration = await OverviewAsync(Guid.NewGuid(), CrossDepartment, new DashboardOverviewRequestDto(DepartmentId: _db.RegistrationId));

        Assert.Equal(1, head.Kpis.ClosedBySystemTickets);
        Assert.Equal(0, headAskingForRegistration.Kpis.ClosedBySystemTickets);
        Assert.Equal(3, supervisor.Kpis.ClosedBySystemTickets);
        Assert.Equal(2, supervisorRegistration.Kpis.ClosedBySystemTickets);
        foreach (var o in new[] { head, headAskingForRegistration, supervisor, supervisorRegistration })
        {
            Assert.Equal(Total(o.Kpis), Attributed(o.Kpis));
        }

        // The head's drill-down lists only what the head's card counted.
        var headIds = await QueueIdsAsync(_db.CollectionsHeadId, [Roles.DepartmentHead], TicketClosureCategory.ClosedBySystem, head);
        Assert.Equal(head.Kpis.ClosedBySystemTickets, headIds.Length);
    }

    [Fact]
    public async Task EmployeesSeeOnlyTheirOwnSystemClosures_ManagersSeeAll_AndTheDrillDownMatches()
    {
        Guid alice, bob;
        using (var context = _db.CreateContext())
        {
            alice = _db.AddEmployee(context, "Alice Employee");
            bob = _db.AddEmployee(context, "Bob Employee");
        }

        Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedForCustomerInactivity, owner: alice);
        Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedByAgent, owner: alice);
        Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedForCustomerInactivity, owner: bob);
        Closed(_db.CustomerServiceId, null, owner: bob);

        var forAlice = await OverviewAsync(alice, EmployeeRoles);
        var forBob = await OverviewAsync(bob, EmployeeRoles);
        var manager = Guid.NewGuid();
        var forManager = await OverviewAsync(manager, ManagerRoles);
        var aliceAskingForBob = await OverviewAsync(alice, EmployeeRoles, new DashboardOverviewRequestDto(OwnerEmployeeId: bob));

        Assert.Equal(1, forAlice.Kpis.ClosedBySystemTickets);
        Assert.Equal(2, forBob.Kpis.ClosedBySystemTickets);
        Assert.Equal(3, forManager.Kpis.ClosedBySystemTickets);
        Assert.Equal(0, aliceAskingForBob.Kpis.ClosedBySystemTickets);
        foreach (var (caller, roles, o) in new[] { (alice, EmployeeRoles, forAlice), (bob, EmployeeRoles, forBob), (manager, ManagerRoles, forManager) })
        {
            Assert.Equal(Total(o.Kpis), Attributed(o.Kpis));
            Assert.Equal(o.Kpis.ClosedBySystemTickets, (await QueueIdsAsync(caller, roles, TicketClosureCategory.ClosedBySystem, o)).Length);
        }
    }

    [Fact]
    public async Task SystemOtherDrillDown_IsClosedOnly_AndRespectsTheClosureDateRange()
    {
        var inRange = Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedForAiOnlyTimeout);
        Closed(_db.CustomerServiceId, TicketClosureAuditActions.ClosedForAiOnlyTimeout, closedAtUtc: Now.AddDays(-70));
        using (var context = _db.CreateContext()) { _db.AddTicket(context, _db.CustomerServiceId, status: TicketStatus.InProgress); }
        var overview = await OverviewAsync(Guid.NewGuid(), CrossDepartment);

        Assert.Equal([inRange.TicketId], await QueueIdsAsync(Guid.NewGuid(), CrossDepartment, TicketClosureCategory.ClosedBySystem, overview));

        using var read = _db.CreateContext();
        var notClosed = await _db.CreateQueryService(read, mode: ProductionMode).GetQueueAsync(
            Guid.NewGuid(), CrossDepartment,
            new TicketListRequestDto(null, null, null, nameof(TicketStatus.InProgress), null, null, null, null, null, 1, 50,
                ClosureCategory: nameof(TicketClosureCategory.ClosedBySystem), ClosedFrom: overview.Filters.DateFrom, ClosedTo: overview.Filters.DateTo));
        Assert.Equal(0, notClosed.TotalCount);
    }
}
