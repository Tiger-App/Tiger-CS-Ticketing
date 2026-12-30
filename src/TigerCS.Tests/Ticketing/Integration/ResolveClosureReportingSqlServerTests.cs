using System.Net;
using System.Net.Http.Json;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Reporting.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.Ticketing.Integration;

/// <summary>
/// The dashboards and the employee performance report over tickets closed by Resolve, on a real SQL Server: closure counts, who is
/// credited with each closure, and SLA statistics.
/// </summary>
public sealed partial class ResolveClosesTicketSqlServerTests
{
    private sealed record Closures(Scenario OnTime, Scenario Late, Scenario ByHead, Guid HeadId, HttpClient Manager);

    /// <summary>Three closures: one on time and one late by the assignee, and one by the Department Head on a colleague's ticket.</summary>
    private async Task<Closures> ThreeClosuresAsync()
    {
        await StartAsync();
        var onTime = await WorkingTicketAsync();
        var late = await WorkingTicketAsync();
        var byHead = await WorkingTicketAsync();

        // Both deadlines pass after the assignment, so the breaches belong to whoever held the ticket then.
        await Factory.ForceSlaDueDatesAsync(late.TicketId, DateTime.UtcNow.AddSeconds(1), DateTime.UtcNow.AddSeconds(1));
        await Task.Delay(TimeSpan.FromSeconds(2));

        foreach (var s in new[] { onTime, late })
        {
            Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(s.Worker, s.TicketId, s.RowVersion)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(byHead.Head, byHead.TicketId, byHead.RowVersion)).StatusCode);
        var headId = TigerCsApiFactory.UserIdOf(byHead.Head);
        var (manager, _) = await SignInAsync(Roles.CsManager);
        return new Closures(onTime, late, byHead, headId, manager);
    }

    [VisibilitySqlServerFact]
    public async Task Dashboards_CountEachClosureOnce_CreditTheResolver_AndReportSettledSla()
    {
        var c = await ThreeClosuresAsync();

        var overview = (await c.Manager.GetFromJsonAsync<DashboardOverviewDto>("/api/dashboard/overview"))!;
        Assert.Equal(3, overview.Kpis.ClosedByAgentTickets);
        Assert.Equal(0, overview.Kpis.ClosedByAiTickets);
        Assert.Equal(0, overview.Kpis.ClosedBySystemTickets);
        Assert.Equal(0, overview.Kpis.SlaBreached); // the late ticket is closed: it is no longer part of the breached backlog

        var management = (await c.Manager.GetFromJsonAsync<ManagementDashboardDto>("/api/management-dashboard"))!;
        Assert.Equal(3, management.Overall.ClosedTickets);
        Assert.Equal(3, management.Overall.ClosedByHumanAgent);
        Assert.Equal(0, management.Overall.ClosedByAiAgent);
        Assert.Equal(0, management.Overall.OpenTickets);
        Assert.Equal(0, management.Overall.AwaitingClosureTickets);
        Assert.Equal(0, management.Overall.SlaBreachedTickets);
        // Resolution met on two tickets; both clocks missed on the late one.
        Assert.Equal(2, management.Overall.SlaMet);
        Assert.Equal(4, management.Overall.SlaEvaluated);

        // Closed By is the person who resolved, not the person the ticket was assigned to.
        var closedBy = management.Employees!.ToDictionary(e => e.EmployeeId, e => e.Tickets);
        Assert.Equal(1, closedBy[c.OnTime.WorkerId]);
        Assert.Equal(1, closedBy[c.Late.WorkerId]);
        Assert.Equal(1, closedBy[c.HeadId]);
        Assert.False(closedBy.ContainsKey(c.ByHead.WorkerId));
    }

    [VisibilitySqlServerFact]
    public async Task EmployeePerformance_ReportsSettledSlaFigures_ThatDoNotRunOn()
    {
        var c = await ThreeClosuresAsync();

        var report = (await c.Manager.GetFromJsonAsync<TeamPerformanceReportDto>("/api/reports/team-performance"))!;
        var rows = report.Rows.ToDictionary(r => r.EmployeeId);

        var late = rows[c.Late.WorkerId];
        Assert.Equal(0, late.CurrentlyAssigned);
        Assert.Equal(1, late.TicketsWorked);
        Assert.Equal(2, late.SlaBreachEvents);
        Assert.Equal(1, late.TicketsWithSlaBreach);
        Assert.Equal(0, late.SlaMet);
        Assert.Equal(1, rows[c.OnTime.WorkerId].SlaMet);
        Assert.Equal(0, rows[c.OnTime.WorkerId].SlaBreachEvents);
        Assert.Equal(1, rows[c.HeadId].TicketsWorked);

        var url = $"/api/reports/team-performance/sla-details?employeeId={c.Late.WorkerId}";
        var details = (await c.Manager.GetFromJsonAsync<TeamPerformanceSlaDetailsDto>(url))!;
        Assert.Equal(2, details.Records.Count);
        // Including the First Response that never happened: it stopped when the ticket was resolved.
        Assert.All(details.Records, r => Assert.False(r.IsOngoing));
        Assert.All(details.Records, r => Assert.DoesNotContain("ongoing", r.BreachText!, StringComparison.Ordinal));
    }
}
