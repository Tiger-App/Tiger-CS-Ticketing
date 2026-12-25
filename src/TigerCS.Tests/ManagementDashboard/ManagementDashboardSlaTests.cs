using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Reporting.Dto;
using TigerCS.Application.Modules.Reporting.Services;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.ManagementDashboard;
using TigerCS.Infrastructure.Modules.Reporting.Repositories;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.Ticketing.Dashboard;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>
/// SLA Compliance on the Management Dashboard IS the Team Performance report's calculation: the same finalized SLA outcomes (breach events and on-time
/// achievements, First Response and Resolution), in the same period and for the same eligible employees, only grouped by the ticket's company. These prove
/// the companies add up to the report's own totals row, event for event, including the cases the report excludes.
/// </summary>
public sealed class ManagementDashboardSlaTests : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;   // 2026-09-10 12:00 UTC
    private static readonly string[] Management = [Roles.CsManager];

    private readonly DashboardSqliteFixture _db = new();
    private readonly Guid _amina;
    private readonly Guid _bilal;

    public ManagementDashboardSlaTests()
    {
        using var context = _db.CreateContext();
        _amina = _db.AddEmployee(context, "Amina Agent");
        _bilal = _db.AddEmployee(context, "Bilal Caller");
    }

    public void Dispose() => _db.Dispose();

    private Ticket NewTicket(TicketCompany? company, Guid? holder, DateTime? createdAt = null)
    {
        using var context = _db.CreateContext();
        var created = createdAt ?? new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);
        // The dashboard groups by current department, so each company's ticket lives in its own department.
        var department = company switch
        {
            TicketCompany.Tasleeh => _db.EnsureFacilitiesDepartment(),
            TicketCompany.Sabeel or TicketCompany.Hermas => _db.EnsureLeasingDepartment(),
            null => _db.EnsureUnknownDepartment(),
            _ => _db.CustomerServiceId
        };
        var ticket = _db.AddTicket(context, department, createdAtUtc: created, owner: holder);
        if (company is { } c) ticket.SetCompanyIfUnset(c);
        if (holder is { } h)
        {
            context.TicketAssignments.Add(new TicketAssignment(ticket.TicketId, h, ticket.CurrentDepartmentId, created.AddMinutes(5), null));
        }

        context.SaveChanges();
        return ticket;
    }

    private void Period(Ticket ticket, DateTime frDue, DateTime resDue, bool frBreached = false, bool resBreached = false)
    {
        using var context = _db.CreateContext();
        var period = TicketSlaInstance.OpenInitialPeriod(
            ticket.TicketId, (byte)PriorityLevel.Medium, ticket.CreatedAtUtc, frDue, resDue,
            new AppliedSlaPolicy(SlaClockBasis.BusinessHours, AppliedFirstResponseTargetMinutes: 240, AppliedResolutionTargetMinutes: 1800));
        if (frBreached) period.MarkBreached(SlaDeadlineType.FirstResponse);
        if (resBreached) period.MarkBreached(SlaDeadlineType.Resolution);
        context.TicketSlaInstances.Add(period);
        context.SaveChanges();
    }

    private void Breach(Ticket ticket, SlaDeadlineType type, DateTime due)
    {
        using var context = _db.CreateContext();
        context.TicketStatusHistoryEntries.Add(new TicketStatusHistory(
            ticket.TicketId, TicketStatusDimension.SlaState, (byte)SlaState.Running, (byte)SlaState.Breached, null, true,
            TigerCS.Application.Modules.SlaAndEscalation.Services.SlaBreachNotes.For(type, due), Guid.NewGuid(), due));
        context.SaveChanges();
    }

    private void FirstResponse(Ticket ticket, DateTime at)
    {
        using var context = _db.CreateContext();
        context.Tickets.Single(t => t.TicketId == ticket.TicketId).RecordFirstHumanResponse(at);
        context.SaveChanges();
    }

    private (ManagementDashboardDto Dashboard, TeamPerformanceReportDto Report) Both()
    {
        using var context = _db.CreateContext();
        var time = new DashboardSqliteFixture.FixedTimeProvider(Now);
        var performance = new TeamPerformanceAppService(new TeamPerformanceQueryRepository(context), time);
        var service = new ManagementDashboardAppService(new ManagementDashboardQueryRepository(context), _db.CreateService(context), performance, time);
        var dashboard = service.GetAsync(Management, new ManagementDashboardRequestDto()).GetAwaiter().GetResult().Value!;
        var report = performance.GetReportAsync(new TeamPerformanceRequestDto()).GetAwaiter().GetResult();
        return (dashboard, report);
    }

    private void SeedMixedSla()
    {
        // Tiger Properties: a missed First Response (breach) held by Amina.
        var t1 = NewTicket(TicketCompany.TigerProperties, _amina);
        var due1 = new DateTime(2026, 9, 2, 8, 0, 0, DateTimeKind.Utc);
        Period(t1, due1, Now.AddDays(10), frBreached: true);
        Breach(t1, SlaDeadlineType.FirstResponse, due1);

        // Sabeel: First Response answered on time (met) held by Amina.
        var t2 = NewTicket(TicketCompany.Sabeel, _amina);
        Period(t2, new DateTime(2026, 9, 3, 8, 0, 0, DateTimeKind.Utc), Now.AddDays(10));
        FirstResponse(t2, new DateTime(2026, 9, 2, 9, 0, 0, DateTimeKind.Utc));

        // Hirmas: First Response met AND the Resolution breached - two clock cycles on one ticket, held by Bilal.
        var t3 = NewTicket(TicketCompany.Hermas, _bilal);
        var resDue3 = new DateTime(2026, 9, 6, 8, 0, 0, DateTimeKind.Utc);
        Period(t3, new DateTime(2026, 9, 3, 8, 0, 0, DateTimeKind.Utc), resDue3, resBreached: true);
        FirstResponse(t3, new DateTime(2026, 9, 2, 10, 0, 0, DateTimeKind.Utc));
        Breach(t3, SlaDeadlineType.Resolution, resDue3);

        // Tasleeh: a breach nobody held (no assignment): the report does not count a clock no employee held, and neither may the companies.
        var t4 = NewTicket(TicketCompany.Tasleeh, holder: null);
        var due4 = new DateTime(2026, 9, 2, 8, 0, 0, DateTimeKind.Utc);
        Period(t4, due4, Now.AddDays(10), frBreached: true);
        Breach(t4, SlaDeadlineType.FirstResponse, due4);

        // Unclassified: an on-time First Response, held by Bilal.
        var t5 = NewTicket(null, _bilal);
        Period(t5, new DateTime(2026, 9, 3, 8, 0, 0, DateTimeKind.Utc), Now.AddDays(10));
        FirstResponse(t5, new DateTime(2026, 9, 2, 11, 0, 0, DateTimeKind.Utc));

        // Pending: a running clock is not evaluated by the report, so it is not here either.
        var t6 = NewTicket(TicketCompany.Sabeel, _amina);
        Period(t6, Now.AddDays(1), Now.AddDays(10));
    }

    [Fact]
    public void TheCompaniesAddUpToTheTeamPerformanceReportsTotalsRow_EventForEvent()
    {
        SeedMixedSla();

        var (dashboard, report) = Both();
        var parts = dashboard.Companies.Append(dashboard.Unclassified).ToList();

        Assert.Equal(report.Totals.SlaMet, dashboard.Overall.SlaMet);
        Assert.Equal(report.Totals.SlaEvaluated, dashboard.Overall.SlaEvaluated);
        Assert.Equal((double?)report.Totals.SlaCompliancePercent, dashboard.Overall.SlaCompliancePercent);
        Assert.Equal(report.Totals.SlaMet, parts.Sum(p => p.SlaMet));
        Assert.Equal(report.Totals.SlaEvaluated, parts.Sum(p => p.SlaEvaluated));
        Assert.True(report.Totals.SlaEvaluated >= 5);   // the seeded data really produced finalized cycles
    }

    [Fact]
    public void EachCompanysCompliance_IsItsOwnMetOverEvaluated()
    {
        SeedMixedSla();

        var (dashboard, _) = Both();
        var byKey = dashboard.Companies.ToDictionary(c => c.CompanyKey);

        Assert.Equal((0, 1, 0.0), (byKey["TigerProperties"].SlaMet, byKey["TigerProperties"].SlaEvaluated, byKey["TigerProperties"].SlaCompliancePercent));
        // Every Leasing ticket, Sharjah or Dubai, is Sabeel's.
        Assert.Equal((2, 3, 66.7), (byKey["Sabeel"].SlaMet, byKey["Sabeel"].SlaEvaluated, byKey["Sabeel"].SlaCompliancePercent));
        Assert.Equal((0, 0, (double?)null), (byKey["Hirmas"].SlaMet, byKey["Hirmas"].SlaEvaluated, byKey["Hirmas"].SlaCompliancePercent));
        // Nothing the report would count for Tasleeh (its only breach had no holder), so there is no verdict - not a zero.
        Assert.Equal((0, 0, (double?)null), (byKey["Tasleeh"].SlaMet, byKey["Tasleeh"].SlaEvaluated, byKey["Tasleeh"].SlaCompliancePercent));
        Assert.Equal((1, 1, 100.0), (dashboard.Unclassified.SlaMet, dashboard.Unclassified.SlaEvaluated, dashboard.Unclassified.SlaCompliancePercent));
    }

    [Fact]
    public void TheOverallCompliance_IsTheCombinedMetOverCombinedEvaluated_NeverAnAverageOfPercentages()
    {
        SeedMixedSla();

        var (dashboard, _) = Both();

        // 3 met of 5 evaluated = 60.0; an average of the groups' percentages (0, 66.7, 100) would be 55.6.
        Assert.Equal(3, dashboard.Overall.SlaMet);
        Assert.Equal(5, dashboard.Overall.SlaEvaluated);
        Assert.Equal(60.0, dashboard.Overall.SlaCompliancePercent);
    }

    [Fact]
    public void ThePeriodIsTheReportsPeriod_AnEventOutsideItIsNotCounted()
    {
        var t = NewTicket(TicketCompany.Sabeel, _amina, createdAt: new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc));
        var due = new DateTime(2026, 6, 2, 8, 0, 0, DateTimeKind.Utc);
        Period(t, due, Now.AddDays(10), frBreached: true);
        Breach(t, SlaDeadlineType.FirstResponse, due);   // June: outside the default 30 days

        var (dashboard, report) = Both();

        Assert.Equal(0, report.Totals.SlaEvaluated);
        Assert.Equal(0, dashboard.Overall.SlaEvaluated);
        Assert.Null(dashboard.Overall.SlaCompliancePercent);
    }
}
