using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.ManagementDashboard;
using TigerCS.Tests.Ticketing.Dashboard;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>Source, verified closing actor, employee closures, closure rate and the page filters, over the real SQL.</summary>
public sealed class ManagementDashboardInsightsTests : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;
    private static readonly string[] Management = [Roles.CsManager];
    private static readonly Guid ServiceAccount = Guid.NewGuid();

    private readonly DashboardSqliteFixture _db = new();

    public void Dispose() => _db.Dispose();

    private sealed class ServiceAccounts : IServiceIdentityRegistry
    {
        public bool IsServiceIdentity(Guid employeeId) => employeeId == ServiceAccount;
        public IReadOnlyCollection<Guid> ServiceIdentityIds => [ServiceAccount];
    }

    private ManagementDashboardAppService Service(TigerCS.Infrastructure.Persistence.TigerCsDbContext context)
    {
        var time = new DashboardSqliteFixture.FixedTimeProvider(Now);
        return new ManagementDashboardAppService(
            new ManagementDashboardQueryRepository(context, new ServiceAccounts()), _db.CreateService(context),
            new TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService(
                new TigerCS.Infrastructure.Modules.Reporting.Repositories.TeamPerformanceQueryRepository(context), time),
            time);
    }

    private Ticket Closed(string? action, Guid? actor = null, Guid? assignee = null, byte? channel = null, string afterValue = "Closed",
        DateTime? createdAtUtc = null, DateTime? closedAtUtc = null, int? departmentId = null)
    {
        using var context = _db.CreateContext();
        var ticket = _db.AddTicket(context, departmentId ?? _db.CustomerServiceId, createdAtUtc: createdAtUtc, status: TicketStatus.Closed,
            owner: assignee, channelId: channel, closedAtUtc: closedAtUtc);
        if (action is not null) _db.AddClosureAudit(context, ticket, action, actor, afterValue);
        return ticket;
    }

    private Guid Employee(string name)
    {
        using var context = _db.CreateContext();
        return _db.AddNamedEmployee(context, name);
    }

    private async Task<ManagementDashboardDto> Get(ManagementDashboardRequestDto? request = null)
    {
        using var context = _db.CreateContext();
        var result = await Service(context).GetAsync(Management, request ?? new());
        Assert.Equal(ManagementDashboardOutcome.Success, result.Outcome);
        return result.Value!;
    }

    private async Task<ManagementTicketsDto> Tickets(ManagementTicketsRequestDto request)
    {
        using var context = _db.CreateContext();
        var result = await Service(context).GetTicketsAsync(Management, request);
        Assert.Equal(ManagementDashboardOutcome.Success, result.Outcome);
        return result.Value!;
    }

    private static int Count(ManagementDashboardDto data, ClosureActor actor) => data.ClosedBy!.Single(c => c.ClosedBy == actor.ToString()).Tickets;

    [Fact]
    public async Task ClosedBy_IsTheVerifiedActor_NeverTheAssignee()
    {
        var closer = Employee("Sara Closer");
        var assignee = Employee("Omar Assigned");
        var queueCloser = Employee("Queue Person");
        Closed(TicketClosureAuditActions.ClosedByAgent, closer, assignee);
        Closed(TicketClosureAuditActions.ClosedByAi, Guid.NewGuid(), assignee);
        Closed(TicketClosureAuditActions.ClosedForCustomerInactivity, Guid.NewGuid(), assignee);
        Closed(TicketClosureAuditActions.ClosedByAgent, ServiceAccount, assignee);
        Closed(TicketClosureAuditActions.ClosedByQueueingSystem, queueCloser, assignee, afterValue: $"Closed;ClosedByEmployeeId={queueCloser}");
        Closed(TicketClosureAuditActions.ClosedByQueueingSystem, ServiceAccount, assignee, afterValue: "Closed;ClosedByEmployeeId=(none)");
        Closed(null, assignee: assignee);                                   // no audit entry
        Closed(TicketClosureAuditActions.ClosedByAgent, actor: null, assignee: assignee);

        var data = await Get();

        Assert.Equal(2, Count(data, ClosureActor.Human));
        Assert.Equal(1, Count(data, ClosureActor.Ai));
        Assert.Equal(0, Count(data, ClosureActor.Customer));
        Assert.Equal(2, Count(data, ClosureActor.System));
        Assert.Equal(3, Count(data, ClosureActor.Unknown));
        Assert.Equal(data.Overall.ClosedTickets, data.ClosedBy!.Sum(c => c.Tickets));
        Assert.Equal(2, data.Overall.ClosedByHumanAgent);
        Assert.Equal(1, data.Overall.ClosedByAiAgent);
        Assert.Equal(["Queue Person", "Sara Closer"], data.Employees!.Select(e => e.EmployeeName));
        Assert.DoesNotContain(data.Employees!, e => e.EmployeeId == assignee || e.EmployeeId == ServiceAccount);

        foreach (var actor in Enum.GetValues<ClosureActor>())
        {
            var list = await Tickets(new(Metric: "Closed", ClosedBy: actor.ToString()));
            Assert.Equal(Count(data, actor), list.TotalCount);
        }

        var mine = await Tickets(new(Metric: "Closed", EmployeeId: closer));
        var row = Assert.Single(mine.Tickets);
        Assert.Equal("Sara Closer", row.ClosedBy);
        Assert.NotNull(row.ClosedAtUtc);
        Assert.NotNull(row.Source);
        Assert.Equal(2, (await Tickets(new(Metric: "ClosedByHuman"))).TotalCount);
    }

    [Fact]
    public async Task AReopenedTicket_IsCountedOnce_ByItsLatestClosure_AndNeverByAStaleOne()
    {
        var first = Employee("First Closer");
        var second = Employee("Second Closer");
        var reclosed = Closed(TicketClosureAuditActions.ClosedByAgent, first, closedAtUtc: Now.AddDays(-3));
        var stale = Closed(TicketClosureAuditActions.ClosedByAgent, first, closedAtUtc: Now.AddDays(-3));
        var openAgain = Closed(TicketClosureAuditActions.ClosedByAgent, first);
        using (var context = _db.CreateContext())
        {
            // Reopened after the first audit entry (written at Now-30m), then closed again.
            foreach (var ticket in new[] { reclosed, stale })
            {
                context.TicketStatusHistoryEntries.Add(new TicketStatusHistory(ticket.TicketId, TicketStatusDimension.TicketStatus,
                    (byte)TicketStatus.Closed, (byte)TicketStatus.Open, null, true, null, Guid.NewGuid(), Now.AddMinutes(-20)));
                _db.AddClosedHistory(context, ticket, Now.AddMinutes(-10));
            }

            context.AuditEntries.Add(new TigerCS.Domain.Audit.AuditEntry(second, TicketClosureAuditActions.ClosedByAgent, "Ticket",
                reclosed.TicketId.ToString(), "Resolved", "Closed", Guid.NewGuid(), Now.AddMinutes(-10)));
            context.SaveChanges();
            // Reopened and still open: not a closed ticket at all.
            Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRaw(context.Database,
                "UPDATE Tickets SET TicketStatus = {0} WHERE TicketId = {1}", (byte)TicketStatus.Open, openAgain.TicketId);
        }

        var data = await Get();

        Assert.Equal(2, data.Overall.ClosedTickets);
        Assert.Equal(1, Count(data, ClosureActor.Human));
        Assert.Equal(1, Count(data, ClosureActor.Unknown));
        var employee = Assert.Single(data.Employees!);
        Assert.Equal(("Second Closer", 1), (employee.EmployeeName, employee.Tickets));
    }

    [Fact]
    public async Task Sources_AreTheOriginatingChannel_FromTheConfiguredCatalogue()
    {
        using (var context = _db.CreateContext())
        {
            _db.AddTicket(context, _db.CustomerServiceId, channelId: WellKnownChannels.WhatsApp);
            _db.AddTicket(context, _db.CustomerServiceId, channelId: WellKnownChannels.WhatsApp);
            var twice = _db.AddTicket(context, _db.CustomerServiceId, channelId: WellKnownChannels.MobileApp);
            context.TicketInteractions.Add(TicketInteraction.CreateLocal(twice.TicketId, WellKnownChannels.Phone, "+971500000000", Now, false));
            context.SaveChanges();
            _db.AddTicket(context, _db.CustomerServiceId);                                      // no interaction
            _db.AddTicket(context, _db.CustomerServiceId, createdAtUtc: Now.AddDays(-90), channelId: WellKnownChannels.Phone);
        }

        var data = await Get();
        var sources = data.Sources!.ToDictionary(s => s.Name, s => s.Tickets);

        Assert.Equal(2, sources["WhatsApp"]);
        Assert.Equal(1, sources["Mobile App (Customer Portal)"]);
        Assert.Equal(0, sources["Phone"]);
        Assert.Equal(1, sources["Not recorded"]);
        Assert.Equal(data.Overall.TotalTickets, sources.Values.Sum());
        Assert.DoesNotContain("Email", sources.Keys);                      // not a configured channel: never invented
        Assert.DoesNotContain("App / Website (Legacy)", sources.Keys);     // retired and unused

        foreach (var source in data.Sources!)
        {
            var list = await Tickets(new(Metric: "Total", Source: source.ChannelId?.ToString() ?? "none"));
            Assert.Equal(source.Tickets, list.TotalCount);
        }
    }

    [Fact]
    public async Task ClosureRate_IsOfTicketsReceivedInThePeriod_NotOfTicketsClosedInIt()
    {
        _db.EnsureFacilitiesDepartment();
        Closed(TicketClosureAuditActions.ClosedByAi);                                                   // received and closed
        Closed(TicketClosureAuditActions.ClosedByAi, createdAtUtc: Now.AddDays(-90), closedAtUtc: Now.AddHours(-1));   // closed only
        using (var context = _db.CreateContext()) _db.AddTicket(context, _db.CustomerServiceId);       // received only

        var data = await Get();

        Assert.Equal(2, data.Overall.TotalTickets);
        Assert.Equal(2, data.Overall.ClosedTickets);
        Assert.Equal(1, data.Overall.CreatedThenClosedTickets);
        Assert.Equal(50.0, data.Overall.ClosureRatePercent);
        Assert.Equal(1, (await Tickets(new(Metric: "CreatedThenClosed"))).TotalCount);
        Assert.Null(data.Companies.Single(c => c.CompanyKey == "Tasleeh").ClosureRatePercent);
    }

    [Fact]
    public async Task CompanyAndDepartmentFilters_NarrowEveryTicketFigure()
    {
        var fm = _db.EnsureFacilitiesDepartment();
        var closer = Employee("Sara Closer");
        Closed(TicketClosureAuditActions.ClosedByAgent, closer);
        Closed(TicketClosureAuditActions.ClosedByAgent, closer, departmentId: fm, channel: WellKnownChannels.Phone);
        using (var context = _db.CreateContext()) _db.AddTicket(context, _db.CollectionsId);

        var tasleeh = await Get(new(Company: "Tasleeh"));
        Assert.Equal("Tasleeh", Assert.Single(tasleeh.Companies).CompanyKey);
        Assert.Equal(1, tasleeh.Overall.TotalTickets);
        Assert.Equal(1, tasleeh.Sources!.Sum(s => s.Tickets));
        Assert.Equal(1, Assert.Single(tasleeh.Employees!).Tickets);

        var collections = await Get(new(DepartmentId: _db.CollectionsId));
        Assert.Equal(1, collections.Overall.TotalTickets);
        Assert.Equal(1, collections.Overall.OpenTickets);
        Assert.Equal(0, collections.Overall.ClosedTickets);
        Assert.Empty(collections.Employees!);
        Assert.Equal(1, (await Tickets(new(Metric: "Total", DepartmentId: _db.CollectionsId))).TotalCount);
        Assert.Equal(1, (await Tickets(new(Company: "Tasleeh", Metric: "Closed", EmployeeId: closer))).TotalCount);
    }

    [Theory]
    [InlineData("source", "abc")]
    [InlineData("closedBy", "3")]
    [InlineData("closedBy", "Robot")]
    public async Task InvalidNarrowing_IsRefused(string name, string value)
    {
        using var context = _db.CreateContext();
        var request = name == "source" ? new ManagementTicketsRequestDto(Source: value) : new ManagementTicketsRequestDto(ClosedBy: value);

        Assert.Equal(ManagementDashboardOutcome.InvalidRequest, (await Service(context).GetTicketsAsync(Management, request)).Outcome);
    }

    [Fact]
    public async Task OtherRoles_AreStillRefused_WithFilters()
    {
        using var context = _db.CreateContext();

        var result = await Service(context).GetAsync([Roles.DepartmentHead], new(DepartmentId: _db.CustomerServiceId));

        Assert.Equal(ManagementDashboardOutcome.Forbidden, result.Outcome);
    }

    // ---- latest campaign execution ----

    private static CampaignRowDto Campaign(int id, int companyId, string company, string channel, params CampaignExecutionDto[] executions) =>
        new(id, $"g{id}", companyId, company, null, null, $"Campaign {id}", channel, "on", false,
            new(MetricCellDto.Of(0), MetricCellDto.Of(0), MetricCellDto.Of(0), null, 0), CampaignOutcomeCounts.None,
            MetricCellDto.Of(0), MetricCellDto.Of(0), null, executions);

    private static CampaignExecutionDto Day(int day, int attempts, int success, int failed, int open = 0)
    {
        var at = new DateTime(2026, 11, day, 8, 0, 0, DateTimeKind.Utc);
        return new(new DateOnly(2026, 11, day), at, at, attempts, success, failed, open);
    }

    [Fact]
    public void LatestExecution_IsOnePerCompanyAndChannel_ByTheLatestRecordedConversation()
    {
        var report = new CampaignTrackingReportDto(default, default, default, default, Guid.NewGuid(), default, true, [],
            new(null!, null!, null!, 0),
            [
                Campaign(1, 1, "Tiger Properties", "Voice", Day(9, 10, 5, 5), Day(3, 4, 4, 0)),
                Campaign(2, 1, "Tiger Properties", "Voice", Day(12, 8, 6, 2)),
                Campaign(3, 1, "Tiger Properties", "WhatsApp", Day(5, 3, 0, 1, open: 2)),
                Campaign(4, 2, "Tasleeh", "Email"),                               // never sent: not listed
            ], [], new([], true, [], [], []), false);

        var latest = LatestCampaignExecutions.From(report);

        Assert.Equal([("Voice", 2, new DateOnly(2026, 11, 12)), ("WhatsApp", 3, new DateOnly(2026, 11, 5))],
            latest.Select(x => (x.Channel, x.CampaignId, x.SendingDate)));
        Assert.Equal(75.0m, latest[0].Outcome.SuccessRate);
        Assert.Equal(MetricStates.NotDetermined, latest[1].Outcome.Success.State);   // unknown is never shown as zero
    }
}
