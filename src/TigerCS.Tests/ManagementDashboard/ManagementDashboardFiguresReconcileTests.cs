extern alias TigerCsWeb;

using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.ManagementDashboard;
using TigerCS.Tests.Ticketing.Dashboard;
using Xunit.Abstractions;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>
/// The figures must reconcile for the same scope and period: companies + Unclassified = All, departments = their company, Human + AI + Other = Closed, and the
/// tickets received in the period = now Closed + still Open + Resolved awaiting closure.
/// </summary>
public sealed class ManagementDashboardFiguresReconcileTests(ITestOutputHelper log) : IDisposable
{
    private static readonly DateTime Now = DashboardSqliteFixture.Now;
    private readonly DashboardSqliteFixture _db = new();
    public void Dispose() => _db.Dispose();

    private Ticket Seed(TicketCompany? company, TicketStatus status = TicketStatus.Open, DateTime? created = null,
        string? closure = null, int? dept = null)
    {
        using var c = _db.CreateContext();
        var t = _db.AddTicket(c, dept ?? _db.CustomerServiceId, createdAtUtc: created, status: status,
            closedAtUtc: status == TicketStatus.Closed ? Now.AddMinutes(-30) : null);
        if (company is { } x) { t.SetCompanyIfUnset(x); c.SaveChanges(); }
        if (closure is not null) _db.AddClosureAudit(c, t, closure, Guid.NewGuid());
        return t;
    }

    private async Task<ManagementDashboardDto> Get(int? dept = null, params IInterceptor[] i)
    {
        using var c = _db.CreateContext(i);
        var time = new DashboardSqliteFixture.FixedTimeProvider(Now);
        var s = new ManagementDashboardAppService(new ManagementDashboardQueryRepository(c), _db.CreateService(c),
            new TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService(
                new TigerCS.Infrastructure.Modules.Reporting.Repositories.TeamPerformanceQueryRepository(c), time), time);
        return (await s.GetAsync([Roles.CsManager], new ManagementDashboardRequestDto(null, null, DepartmentId: dept))).Value!;
    }

    private static int[] Counts(ManagementCompanyStatsDto r) =>
    [
        r.TotalTickets, r.OpenTickets, r.ClosedTickets, r.SlaBreachedTickets, r.ClosedByHumanAgent, r.ClosedByAiAgent, r.ClosedByOther,
        r.ReviewedTickets, r.NotReviewedTickets, r.CreatedThenClosedTickets, r.CreatedStillOpenTickets, r.CreatedAwaitingClosureTickets, r.AwaitingClosureTickets
    ];

    private static int[] Sum(IEnumerable<ManagementCompanyStatsDto> rows) =>
        rows.Aggregate(new int[13], (total, row) => total.Zip(Counts(row), (a, b) => a + b).ToArray());

    private void AssertReconciles(ManagementDashboardDto d)
    {
        foreach (var r in d.Companies.Append(d.Unclassified).Append(d.Overall))
            log.WriteLine($"{r.CompanyName,-18} received={r.TotalTickets} = closed {r.CreatedThenClosedTickets} + open {r.CreatedStillOpenTickets} + awaiting {r.CreatedAwaitingClosureTickets} | " +
                $"closed={r.ClosedTickets} = human {r.ClosedByHumanAgent} + ai {r.ClosedByAiAgent} + other {r.ClosedByOther} | backlog open={r.OpenTickets} awaiting={r.AwaitingClosureTickets}");
        Assert.Equal(Counts(d.Overall), Sum(d.Companies.Append(d.Unclassified)));
        foreach (var company in d.Companies.Append(d.Unclassified))
        {
            Assert.Equal(Counts(company), Sum(company.Departments ?? []));
        }

        foreach (var row in d.Companies.Append(d.Unclassified).Append(d.Overall))
        {
            Assert.Equal(row.ClosedTickets, row.ClosedByHumanAgent + row.ClosedByAiAgent + row.ClosedByOther);
            Assert.True(row.ClosedByOther >= 0);
            Assert.Equal(row.TotalTickets, row.CreatedThenClosedTickets + row.CreatedStillOpenTickets + row.CreatedAwaitingClosureTickets);
        }

        Assert.Equal(d.Overall.ClosedTickets, d.ClosedBy!.Sum(x => x.Tickets));
        Assert.Equal(d.Overall.TotalTickets, d.Sources!.Sum(x => x.Tickets));
    }

    [Fact]
    public async Task ResolvedTicketsAreReportedAsAwaitingClosure()
    {
        Seed(TicketCompany.TigerProperties);
        Seed(TicketCompany.TigerProperties, TicketStatus.Resolved);
        Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closure: TicketClosureAuditActions.ClosedByAgent);
        var d = await Get();
        AssertReconciles(d);
        Assert.Equal((3, 1, 1, 1), (d.Overall.TotalTickets, d.Overall.OpenTickets, d.Overall.ClosedTickets, d.Overall.AwaitingClosureTickets));
    }

    [Fact]
    public async Task HumanPlusAiPlusOtherEqualsClosed()
    {
        foreach (var a in new[] { TicketClosureAuditActions.ClosedByAgent, TicketClosureAuditActions.ClosedByAi,
                     TicketClosureAuditActions.ClosedForCustomerInactivity, TicketClosureAuditActions.ClosedForAiOnlyTimeout,
                     TicketClosureAuditActions.ClosedForDocumentDelivery, null })
            Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closure: a);
        var d = await Get();
        AssertReconciles(d);
        Assert.Equal((6, 1, 1, 4), (d.Overall.ClosedTickets, d.Overall.ClosedByHumanAgent, d.Overall.ClosedByAiAgent, d.Overall.ClosedByOther));
    }

    [Fact]
    public async Task CompaniesDepartmentsAndUnclassifiedAddUpToTheOverallForEveryFigure()
    {
        var zz = _db.EnsureUnknownDepartment();
        var lcs = _db.EnsureLeasingDepartment();
        var fm = _db.EnsureFacilitiesDepartment();
        Seed(TicketCompany.TigerProperties);
        Seed(TicketCompany.TigerProperties, TicketStatus.Resolved, created: Now.AddDays(-90));
        Seed(TicketCompany.Tasleeh, TicketStatus.Closed, closure: TicketClosureAuditActions.ClosedByAi, dept: fm);
        Seed(TicketCompany.Sabeel, TicketStatus.InProgress, dept: lcs);
        Seed(TicketCompany.Sabeel);
        Seed(TicketCompany.Hermas, TicketStatus.Closed, closure: TicketClosureAuditActions.ClosedForCustomerInactivity, dept: lcs);
        Seed(null, created: Now.AddDays(-90), dept: zz);
        Seed(null, TicketStatus.Closed, created: Now.AddDays(-90), closure: TicketClosureAuditActions.ClosedByAgent, dept: zz);
        var d = await Get();
        AssertReconciles(d);
        Assert.Equal((0, 1, 1), (d.Unclassified.TotalTickets, d.Unclassified.OpenTickets, d.Unclassified.ClosedTickets));
    }

    [Fact]
    public async Task DepartmentFilterKeepsACompanyWhoseTicketSitsOutsideItsOwnDepartments()
    {
        _db.EnsureLeasingDepartment();
        Seed(TicketCompany.TigerProperties);
        Seed(TicketCompany.Sabeel);
        var d = await Get(_db.CustomerServiceId);
        AssertReconciles(d);
        Assert.Equal(2, d.Overall.TotalTickets);
    }

    private sealed class OnChannelsQuery(Action act) : DbCommandInterceptor
    {
        private bool _done;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData e,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (!_done && command.CommandText.Contains("FROM \"Channels\"")) { _done = true; act(); }
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task ATicketClosedWhileThePageLoadsCannotMakeThePanelsDisagree()
    {
        Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closure: TicketClosureAuditActions.ClosedByAgent);
        var d = await Get(null, new OnChannelsQuery(() =>
            Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closure: TicketClosureAuditActions.ClosedByAgent)));
        AssertReconciles(d);
    }

    [Fact]
    public async Task EachNewFigureListsExactlyWhatItCounted()
    {
        Seed(TicketCompany.TigerProperties, TicketStatus.Resolved);
        Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closure: TicketClosureAuditActions.ClosedByAgent);
        Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closure: TicketClosureAuditActions.ClosedForDocumentDelivery);
        Seed(TicketCompany.TigerProperties, TicketStatus.Closed);
        var d = await Get();
        using var c = _db.CreateContext();
        var repository = new ManagementDashboardQueryRepository(c);
        async Task<int> Listed(ManagementMetric metric) => (await repository.GetTicketsAsync(
            new ManagementTicketsQuery(false, null, metric, Now.AddDays(-30), Now.AddDays(1), false, 1, 50))).TotalCount;
        Assert.Equal(d.Overall.ClosedByOther, await Listed(ManagementMetric.ClosedByOther));
        Assert.Equal(d.Overall.AwaitingClosureTickets, await Listed(ManagementMetric.AwaitingClosure));
    }

    [Fact]
    public async Task ExcelSummaryRowsCarryTheSameFiguresAsTheDashboard()
    {
        Seed(TicketCompany.TigerProperties, TicketStatus.Resolved);
        Seed(TicketCompany.TigerProperties, TicketStatus.Closed, closure: TicketClosureAuditActions.ClosedForDocumentDelivery);
        Seed(TicketCompany.TigerProperties);
        var d = await Get();

        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.ManagementDashboardWorkbook.Write(d)));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheet = System.Xml.Linq.XDocument.Parse(await reader.ReadToEndAsync());
        System.Xml.Linq.XNamespace x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var overall = sheet.Descendants(x + "row").Last().Elements(x + "c").ToDictionary(c => ((string)c.Attribute("r")!)[..1], c => c.Value);

        int[] exported = [.. "BCDHILMNO".Select(column => int.Parse(overall[column.ToString()], System.Globalization.CultureInfo.InvariantCulture))];
        var o = d.Overall;
        Assert.Equal(
            [o.TotalTickets, o.OpenTickets, o.ClosedTickets, o.ClosedByHumanAgent, o.ClosedByAiAgent, o.ClosedByOther,
                o.CreatedStillOpenTickets, o.CreatedAwaitingClosureTickets, o.AwaitingClosureTickets],
            exported);
    }
}
