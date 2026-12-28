using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.QueueingIntegration.Dto;
using TigerCS.Application.Modules.Reporting.Abstractions;
using TigerCS.Application.Modules.Reporting.Dto;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.ActivityTimeline;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using static TigerCS.Tests.QueueingIntegration.QueueingFixture;

namespace TigerCS.Tests.QueueingIntegration;

/// <summary>
/// A queue ticket's closure is counted under the employee who was serving it (the holder at the closure), in every "closed by" view, whoever or
/// nobody the closing event names. The closure itself still comes only from the Queueing System.
/// </summary>
public sealed class QueueingServedByAttributionTests(QueueingFixture f) : IClassFixture<QueueingFixture>
{
    private static readonly DateTime Base = DateTime.UtcNow.AddMinutes(-60);

    private async Task<long> ServeAsync(string? closer, bool returnedFirst = false, string closeType = "TicketClosed")
    {
        var id = NewTicketId();
        await f.PostAsync(Created(id, at: Base));
        await f.PostAsync(f.Assigned(id, 2, f.QueueUserB, Base.AddMinutes(10)));
        var sequence = 3;
        if (returnedFirst)
        {
            await f.PostAsync(Simple("TicketReturned", id, sequence++, Base.AddMinutes(20)));
        }

        await f.PostAsync(Simple(closeType, id, sequence, Base.AddMinutes(30)) with { PerformedByUserId = closer });
        var ticket = (await f.FindTicketAsync(id))!;
        Assert.Equal(TicketStatus.Closed, ticket.TicketStatus);
        return ticket.TicketId;
    }

    /// <summary>Every "closed by" view of one ticket, as (dashboard category is Human Agent, Management Dashboard closer, its closed-by label, timeline type).</summary>
    /// <param name="performer">The employee the closing event identified, or null when it identified nobody: the audit history must keep exactly that.</param>
    private async Task AssertCountedUnderAsync(long ticketId, Guid employee, Guid? performer)
    {
        var history = await f.ReadAsync(db => db.TicketStatusHistoryEntries.AsNoTracking()
            .Where(h => h.TicketId == ticketId && h.NewValue == (byte)TicketStatus.Closed).ToListAsync());
        Assert.All(history, h => Assert.Equal(performer, h.ActorEmployeeId));
        var key = ticketId.ToString();
        var audit = (await f.ReadAsync(db => db.AuditEntries.AsNoTracking()
            .Where(a => a.EntityId == key && a.Action == "AutoCloseQueueingSystem").ToListAsync())).MaxBy(a => a.AuditEntryId)!;
        Assert.Contains($"ClosedByEmployeeId={performer?.ToString() ?? "(none)"}", audit.AfterValue);
        Assert.Equal(performer ?? f.ServiceAccountId, audit.ActorEmployeeId);
        Assert.Contains($"ServedByEmployeeId={employee}", audit.AfterValue);

        var manager = (await f.Factory.SeedEmployeeAsync(Roles.CsManager)).EmployeeId;
        using var scope = f.Factory.Services.CreateScope();
        var services = scope.ServiceProvider;

        // Operational Dashboard: Closed By classification and its drill-down.
        var tickets = services.GetRequiredService<ITicketRepository>();
        async Task<bool> InAsync(TicketClosureCategory category) => (await tickets.SearchAsync(new TicketQuery(
            null, null, null, null, null, null, null, null, TicketSortBy.CreatedAtUtc, true, 1, 200, ClosureCategory: category)))
            .Items.Any(t => t.TicketId == ticketId);
        Assert.True(await InAsync(TicketClosureCategory.ClosedByAgent));
        Assert.False(await InAsync(TicketClosureCategory.ClosedBySystem));
        Assert.False(await InAsync(TicketClosureCategory.ClosedByAi));

        // Management Dashboard and its closure report rows.
        var management = services.GetRequiredService<IManagementDashboardQueryRepository>();
        var (from, to) = (Base.AddHours(-1), DateTime.UtcNow.AddHours(1));
        async Task<IReadOnlyList<ManagementTicketRow>> RowsAsync(ManagementMetric metric, Guid? by = null) => (await management.GetTicketsAsync(
            new ManagementTicketsQuery(false, null, metric, from, to, false, 1, 200, ClosedByEmployeeId: by))).Rows;
        var row = Assert.Single(await RowsAsync(ManagementMetric.ClosedByHuman, employee), r => r.TicketId == ticketId);
        Assert.DoesNotContain(await RowsAsync(ManagementMetric.ClosedByOther), r => r.TicketId == ticketId);
        var names = await services.GetRequiredService<ITeamPerformanceQueryRepository>().GetActiveEmployeesAsync();
        var name = names.Single(e => e.EmployeeId == employee).DisplayName;
        Assert.Equal(name, row.ClosedBy);
        var figures = await management.GetFiguresAsync(new ManagementDashboardQuery(from, to, false));
        Assert.Contains(figures.Insights.Employees, e => e.EmployeeId == employee);

        // Ticket history.
        var timeline = (await services.GetRequiredService<TicketActivityTimelineAppService>().GetAsync(manager, [Roles.CsManager], ticketId)).Response!;
        var closure = timeline.Closures.Last();
        Assert.Equal(ClosedByTypes.HumanAgent, closure.ClosedByType);
        Assert.Equal(name, closure.ClosedByName);
        var performerName = performer is null ? "Queueing System" : names.Single(e => e.EmployeeId == performer).DisplayName;
        Assert.Equal(performerName, timeline.Events.Last(e => e.EventType == "TicketClosed").ActorName);

        // Employee performance: the resolution is credited to the same person.
        var events = await services.GetRequiredService<ITeamPerformanceQueryRepository>().GetSlaEventsAsync([f.EmployeeA, f.EmployeeB], from, to);
        var met = Assert.Single(events.Met, e => e.TicketId == ticketId && e.SlaType == SlaDeadlineType.Resolution);
        Assert.Equal(employee, met.EmployeeId);
    }

    [Theory]
    [InlineData(null, "TicketClosed")]                      // nobody named
    [InlineData("queue-user-nobody-knows", "TicketClosed")] // an unmapped user named
    [InlineData("queue-user-a", "TicketClosed")]            // somebody else (e.g. a supervisor) closed it
    [InlineData(null, "TicketCancelled")]
    public async Task TheClosure_IsCountedUnderTheEmployeeWhoServed(string? closer, string closeType)
    {
        var ticketId = await ServeAsync(closer == "queue-user-a" ? f.QueueUserA : closer, closeType: closeType);

        await AssertCountedUnderAsync(ticketId, f.EmployeeB, performer: closer == "queue-user-a" ? f.EmployeeA : null);
    }

    [Fact]
    public async Task ACancelledThenClosedTicket_KeepsTheServingEmployee()
    {
        var id = NewTicketId();
        await f.PostAsync(Created(id, at: Base));
        await f.PostAsync(f.Assigned(id, 2, f.QueueUserB, Base.AddMinutes(10)));
        await f.PostAsync(Simple("TicketCancelled", id, 3, Base.AddMinutes(20)) with { PerformedByUserId = null });
        await f.PostAsync(Simple("TicketClosed", id, 4, Base.AddMinutes(30)) with { PerformedByUserId = null });
        var ticket = (await f.FindTicketAsync(id))!;
        Assert.Equal((byte)ResolutionOutcome.Resolved, ticket.ResolutionOutcome);

        await AssertCountedUnderAsync(ticket.TicketId, f.EmployeeB, performer: null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("queue-user-a")]
    public async Task TicketsWorked_InARangeHoldingOnlyTheClosure_IncludesTheServingEmployee(string? closer)
    {
        var ticketId = await ServeAsync(closer is null ? null : f.QueueUserA);

        using var scope = f.Factory.Services.CreateScope();
        var performance = scope.ServiceProvider.GetRequiredService<ITeamPerformanceQueryRepository>();
        var (from, to) = (Base.AddMinutes(20), DateTime.UtcNow.AddHours(1)); // assigned at +10, closed at +30

        var records = await performance.GetRecordsAsync(f.EmployeeB, TeamPerformanceMetric.TicketsWorked, from, to);
        Assert.Contains(records, r => r.TicketId == ticketId);
        var metrics = await performance.GetMetricsAsync([f.EmployeeB], from, to);
        Assert.Equal(records.Count, metrics.TicketsWorked[f.EmployeeB]);
    }

    [Fact]
    public async Task WithNobodyServingAndNobodyNamed_NoEmployeeIsGuessed()
    {
        var ticketId = await ServeAsync(closer: null, returnedFirst: true);

        using var scope = f.Factory.Services.CreateScope();
        var management = scope.ServiceProvider.GetRequiredService<IManagementDashboardQueryRepository>();
        var other = await management.GetTicketsAsync(new ManagementTicketsQuery(
            false, null, ManagementMetric.ClosedByOther, Base.AddHours(-1), DateTime.UtcNow.AddHours(1), false, 1, 200));

        Assert.Contains(other.Rows, r => r.TicketId == ticketId);
    }
}
