// TigerCS.Web is referenced under an alias - see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using P = TigerCS.Domain.Modules.IdentityAndAccess.Permissions.Permissions;

namespace TigerCS.Tests.Web;

/// <summary>The Management Dashboard in the real Web host: navigation, page gates (including a permission grant never opening it), the rendered KPI row and company table and the Excel export.</summary>
public sealed class ManagementDashboardPageTests : IDisposable
{
    private static readonly Guid ViewerId = Guid.NewGuid();
    private static readonly Guid Closer = Guid.NewGuid();
    private static string[] _granted = [];
    private static readonly List<string> CampaignQueries = [];
    private static bool _campaignsForbidden;
    private static int _summaryReads;
    private static int _summaryReceived;
    private readonly WebApplicationFactory<TigerCsWeb::Program> _factory;

    public ManagementDashboardPageTests()
    {
        _granted = [];
        CampaignQueries.Clear();
        _campaignsForbidden = false;
        _summaryReads = 0;
        _summaryReceived = 30;
        _factory = new WebApplicationFactory<TigerCsWeb::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.ConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = new Api()));
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, AuthHandler>("Test", _ => { });
                services.PostConfigure<AuthenticationOptions>(o => { o.DefaultAuthenticateScheme = "Test"; o.DefaultChallengeScheme = "Test"; });
            });
        });
    }

    public void Dispose() => _factory.Dispose();

    private async Task<HttpResponseMessage> GetAsync(string path, string role)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return await client.GetAsync(path);
    }

    private static string Nav(string html)
    {
        var start = html.IndexOf("<nav class=\"app-nav\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "primary navigation not rendered");
        return html[start..html.IndexOf("</nav>", start, StringComparison.Ordinal)];
    }

    private const string Link = "href=\"/ManagementDashboard\"";

    [Theory]
    [InlineData(Roles.CsManager)]
    [InlineData(Roles.Management)]
    [InlineData(Roles.SystemAdministrator)]
    public async Task TheManagementRoles_SeeTheNavigationItem_AndTheOperationalDashboardStaysWhereItWas(string role)
    {
        var html = await (await GetAsync("/Tickets", role)).Content.ReadAsStringAsync();

        Assert.Contains(Link, Nav(html), StringComparison.Ordinal);
        Assert.Contains("href=\"/Dashboard\"", Nav(html), StringComparison.Ordinal);
        // First in the bar, on its own - never inside the Performance dropdown.
        Assert.True(Nav(html).IndexOf(Link, StringComparison.Ordinal) < Nav(html).IndexOf("href=\"/Dashboard\"", StringComparison.Ordinal));
        Assert.Contains($"<a class=\"app-nav__link \" {Link}", Nav(html), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Roles.CsAgent)]
    [InlineData(Roles.CsSupervisor)]
    [InlineData(Roles.DepartmentHead)]
    [InlineData(Roles.DepartmentEmployee)]
    [InlineData(Roles.ReportingUser)]
    [InlineData(Roles.GeneralManager)]
    [InlineData(Roles.ChairmanCeo)]
    public async Task EveryOtherRole_DoesNotSeeTheItem_AndIsRefusedOnEveryPage_EvenWithAReportsGrant(string role)
    {
        _granted = [P.ReportsView, P.DashboardView];   // a per-user grant must never open the Management Dashboard

        var html = await (await GetAsync("/Tickets", role)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(Link, Nav(html), StringComparison.Ordinal);

        foreach (var path in new[]
        {
            "/ManagementDashboard", "/ManagementDashboard/Tickets?company=Sabeel&metric=Open",
            "/ManagementDashboard/Company/Sabeel", "/ManagementDashboard?handler=Export"
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(path, role)).StatusCode);
        }
    }

    [Fact]
    public async Task TheDashboard_ShowsOneKpiRow_ACompanyComparison_AndTheDepartmentTable()
    {
        var response = await GetAsync("/ManagementDashboard?dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-mgmt=\"overall\"", html, StringComparison.Ordinal);
        foreach (var key in new[] { "TigerProperties", "Tasleeh", "Sabeel", "Hirmas" })
        {
            Assert.Contains($"data-company=\"{key}\"", html, StringComparison.Ordinal);
            Assert.Contains($"/ManagementDashboard/Company/{key}", html, StringComparison.Ordinal);
        }

        foreach (var label in new[]
        {
            ">Received<", ">Closed<", ">Open<", "SLA Breached", "SLA Compliance", "Average Review Score", "Awaiting Closure",
            ">Human<", ">AI<", ">Other<", "Export Excel", "Current backlog", "Selected period", "Last updated", "data-mgmt=\"refresh\"",
            "name=\"dateFrom\"", "name=\"dateTo\""
        })
        {
            Assert.Contains(label, html, StringComparison.Ordinal);
        }

        // One comparison row per company - Sabeel and Hirmas separately - and one detail table with the departments, hidden until asked for.
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(html, "<tr class=\"mgmt-row (?!mgmt-c--Unclassified)").Count);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "class=\"mgmt-table\""));
        Assert.DoesNotContain("mgmt-strip", html, StringComparison.Ordinal);   // no second copy of the overall figures
        Assert.Contains(">Closure Rate</dt>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(" style=\"", html, StringComparison.Ordinal);   // the Content Security Policy blocks style attributes
        Assert.Contains("id=\"mgmt-show-departments\" />", html, StringComparison.Ordinal);   // unchecked
        Assert.DoesNotContain("data-company=\"Leasing\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("· Dubai", html, StringComparison.Ordinal);
        Assert.DoesNotContain("· Sharjah", html, StringComparison.Ordinal);
        Assert.Contains("/ManagementDashboard/Tickets?company=Hirmas&amp;metric=Total&amp;dateFrom=2026-09-01&amp;dateTo=2026-09-10&amp;departmentId=3", html, StringComparison.Ordinal);
        Assert.DoesNotContain("mgmt-alert", html, StringComparison.Ordinal);
        // The numbers are drill-down links carrying the company, the figure and the UAE range.
        Assert.Contains("/ManagementDashboard/Tickets?company=Sabeel&amp;metric=Open&amp;dateFrom=2026-09-01&amp;dateTo=2026-09-10", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDashboard_ShowsNA_ForMissingSlaAndReviews_NeverZero_AndGreenForZeroBreaches_AndExplainsClosedAboveReceived()
    {
        var html = await (await GetAsync("/ManagementDashboard", Roles.CsManager)).Content.ReadAsStringAsync();

        // Companies without reviews / evaluated SLA read N/A; no misleading 0% or 0.0.
        Assert.Contains("N/A", html, StringComparison.Ordinal);
        Assert.DoesNotContain("0.0 / 5", html, StringComparison.Ordinal);
        // The overall score is out of 5.
        Assert.Contains("/ 5", html, StringComparison.Ordinal);
        // No banners: Unclassified stays a table row whose numbers open its tickets, its share in a tooltip.
        Assert.Contains("data-company=\"Unclassified\"", html, StringComparison.Ordinal);
        Assert.Contains("/ManagementDashboard/Tickets?company=Unclassified&amp;metric=Total", html, StringComparison.Ordinal);
        Assert.Contains("of received.\"", html, StringComparison.Ordinal);
        // The explanation of Closed above Received is a tooltip, not a footnote.
        Assert.Contains("title=\"Closed = Human + AI + Other. It can exceed Received", html, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"mgmt-note\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Total Tickets", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "success")]
    [InlineData(1, "critical")]
    [InlineData(25, "critical")]
    public void ASlaBreachedCount_IsOnlyRed_WhenThereAreBreaches(int breached, string tone) =>
        Assert.Equal(tone, TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.IndexModel.BreachTone(breached));

    [Fact]
    public void PercentScoreAndShare_AreNA_WhenThereIsNothingToMeasure()
    {
        var m = typeof(TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.IndexModel);
        Assert.Equal("N/A", TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.IndexModel.Percent(null));
        Assert.Equal("N/A", TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.IndexModel.Score(null));
        Assert.Equal("N/A", TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.IndexModel.ShareText(0, 0));
        Assert.Equal("1.3%", TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.IndexModel.ShareText(37, 2867));
        Assert.Equal("4.3", TigerCsWeb::TigerCS.Web.Pages.ManagementDashboard.IndexModel.Score(4.25 + 0.0001));
        Assert.NotNull(m);
    }

    [Fact]
    public async Task ExportExcel_ReturnsTheWorkbook_ForTheManagementRoles()
    {
        var response = await GetAsync("/ManagementDashboard?handler=Export&dateFrom=2026-09-01&dateTo=2026-09-10", Roles.Management);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("management-dashboard_2026-09-01_2026-09-10.xlsx", response.Content.Headers.ContentDisposition!.ToString(), StringComparison.Ordinal);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal((byte)'P', bytes[0]);   // an .xlsx is a zip
        Assert.Equal((byte)'K', bytes[1]);
    }

    [Fact]
    public async Task ExportExcel_FromThePage_WritesTheFiguresThatWereOnScreen_WithoutReadingThemAgain()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", Roles.Management);
        var html = System.Net.WebUtility.HtmlDecode(await client.GetStringAsync("/ManagementDashboard"));
        var link = System.Text.RegularExpressions.Regex.Match(html, "id=\"mgmt-export\" href=\"([^\"]+)\"").Groups[1].Value;
        Assert.Contains("&snapshot=", link, StringComparison.Ordinal);
        var reads = _summaryReads;
        _summaryReceived = 999;   // the tickets have moved on since the page was drawn

        var response = await client.GetAsync(link);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(reads, _summaryReads);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheet = reader.ReadToEnd();
        Assert.Contains("<c r=\"B5\"><v>30</v></c>", sheet, StringComparison.Ordinal);
        Assert.Contains("Figures as of 2026-09-10 12:00:00 UAE", sheet, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportExcel_RefusesRatherThanExportOtherFigures_WhenTheSnapshotIsNoLongerHeld()
    {
        var response = await GetAsync($"/ManagementDashboard?handler=Export&snapshot={Guid.NewGuid()}", Roles.CsManager);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("press Refresh", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refresh_KeepsTheRollingPeriod_UnlessTheViewerChoseDates()
    {
        var rolling = await HtmlAsync("/ManagementDashboard");
        Assert.Contains("data-mgmt=\"refresh\" href=\"/ManagementDashboard\"", rolling, StringComparison.Ordinal);
        Assert.Contains("data-pinned=\"false\"", rolling, StringComparison.Ordinal);

        var pinned = await HtmlAsync("/ManagementDashboard?dateFrom=2026-09-01&dateTo=2026-09-10");
        Assert.Contains("data-mgmt=\"refresh\" href=\"/ManagementDashboard?dateFrom=2026-09-01&dateTo=2026-09-10\"", pinned, StringComparison.Ordinal);
        Assert.Contains("data-pinned=\"true\"", pinned, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDrilldownPage_ListsTheTicketsTheApiReturned()
    {
        var response = await GetAsync("/ManagementDashboard/Tickets?company=Sabeel&metric=Open&dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("TG-LCS-20260910-0001", html, StringComparison.Ordinal);
        Assert.Contains("Sabeel", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCompanyDashboard_RendersTheExistingBreakdownComponents_WithoutOperationalDashboardLinks()
    {
        var response = await GetAsync("/ManagementDashboard/Company/Sabeel?dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Sabeel", html, StringComparison.Ordinal);
        Assert.Contains("Volume by Department", html, StringComparison.Ordinal);
        Assert.Contains("Open Backlog Ageing", html, StringComparison.Ordinal);
        Assert.Contains("/ManagementDashboard/Tickets?company=Sabeel&amp;metric=Open", html, StringComparison.Ordinal);
        // The breakdown rows are figures here: none links to the operational queue, whose lists are not narrowed to this company.
        Assert.DoesNotContain("href=\"/Tickets?", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownCompany_IsANotFoundState_NotAnError()
    {
        var response = await GetAsync("/ManagementDashboard/Company/Contoso", Roles.CsManager);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("That company does not exist.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }


    [Fact]
    public async Task TheCompanyDashboard_UsesTheDashboardWorkspaceStyles_AndEveryKpiCardIsItsOwnUnnestedElement()
    {
        var html = await (await GetAsync("/ManagementDashboard/Company/Sabeel?dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager)).Content.ReadAsStringAsync();

        // The breakdown cards, icons and KPI grid are styled under .dashboard-workspace; without it the SVG glyphs render at their natural (huge) size.
        Assert.Contains("class=\"page mgmt-page dashboard-workspace\"", html, StringComparison.Ordinal);
        // The four open-work cards are siblings: a dynamic tag name used to leave the plain (non-link) cards unclosed, nesting each inside the previous one.
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(html, "<(?:a|div) class=\"kpi-card ").Count);
        var grid = html[html.IndexOf("kpi-grid--four", StringComparison.Ordinal)..html.IndexOf("dash-closure\"", StringComparison.Ordinal)];
        Assert.Equal(
            System.Text.RegularExpressions.Regex.Matches(grid, "<div").Count - System.Text.RegularExpressions.Regex.Matches(grid, "<div class=\"dash-closure").Count,
            System.Text.RegularExpressions.Regex.Matches(grid, "</div>").Count);
        Assert.DoesNotContain("mgmt-overall", html, StringComparison.Ordinal);   // no panel nested inside a panel
    }

    [Fact]
    public async Task TheCompanyDashboard_TicketReviewKpis_AreAllDrillDowns_OverTheSelectedCompanyAndRange()
    {
        var html = await (await GetAsync("/ManagementDashboard/Company/Sabeel?dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager)).Content.ReadAsStringAsync();

        foreach (var metric in new[] { "Reviewed", "NotReviewed", "ReviewScore", "Closed", "ClosedByHuman" })
        {
            Assert.Contains($"href=\"/ManagementDashboard/Tickets?company=Sabeel&amp;metric={metric}&amp;dateFrom=2026-09-01&amp;dateTo=2026-09-10\"", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheDashboard_TicketReviewFigures_AreLinksOnTheKpiRow_AndEachCompanyScoreInTheTable()
    {
        var html = await (await GetAsync("/ManagementDashboard?dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager)).Content.ReadAsStringAsync();

        foreach (var (stat, metric) in new[] { ("reviewed", "Reviewed"), ("not-reviewed", "NotReviewed") })
        {
            Assert.Contains($"data-stat=\"{stat}\" href=\"/ManagementDashboard/Tickets?company=All&amp;metric={metric}&amp;dateFrom=2026-09-01&amp;dateTo=2026-09-10\"", html, StringComparison.Ordinal);
        }

        // The average is a link only where a score exists (Leasing and the overall); a group with no review shows N/A, with nothing to open.
        Assert.Contains("data-stat=\"review-score\" href=\"/ManagementDashboard/Tickets?company=Sabeel&amp;metric=ReviewScore", html, StringComparison.Ordinal);
        Assert.Contains("data-stat=\"review-score\" href=\"/ManagementDashboard/Tickets?company=All&amp;metric=ReviewScore", html, StringComparison.Ordinal);
        Assert.DoesNotContain("company=Tasleeh&amp;metric=ReviewScore", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Reviewed", "Reviewed Tickets")]
    [InlineData("ReviewScore", "Average Review Score")]
    public async Task TheReviewDrilldowns_ListEachTicketWithItsScoreReviewAndAnOpenLink(string metric, string title)
    {
        var html = await (await GetAsync($"/ManagementDashboard/Tickets?company=Sabeel&metric={metric}&dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager)).Content.ReadAsStringAsync();

        Assert.Contains("Sabeel", html, StringComparison.Ordinal);
        Assert.Contains($"{title}</h1>", html, StringComparison.Ordinal);
        Assert.Contains("2 tickets", html, StringComparison.Ordinal);                     // the total the dashboard counted
        Assert.Contains("Average Review Score <strong>4.5</strong>", html, StringComparison.Ordinal);
        Assert.Contains("Great service, thank you!", html, StringComparison.Ordinal);     // the review's comment
        Assert.Contains("Agent One", html, StringComparison.Ordinal);                     // the assigned agent
        Assert.Contains("data-rating=\"5\"", html, StringComparison.Ordinal);
        Assert.Contains("Requested 2026-09-09 14:00", html, StringComparison.Ordinal);    // UAE time (UTC+4)
        Assert.Contains("href=\"/Tickets/1\"", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Open ticket TG-LCS-20260910-0001\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheNotReviewedDrilldown_IsTheStandardTicketList_WithoutReviewColumns()
    {
        var html = await (await GetAsync("/ManagementDashboard/Tickets?company=Sabeel&metric=NotReviewed&dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager)).Content.ReadAsStringAsync();

        Assert.Contains("Not Reviewed Tickets", html, StringComparison.Ordinal);
        Assert.Contains("<th>Status</th>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<th>Score</th>", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Open ticket", html, StringComparison.Ordinal);
    }

    private async Task<string> HtmlAsync(string path) =>
        System.Net.WebUtility.HtmlDecode(await (await GetAsync(path, Roles.CsManager)).Content.ReadAsStringAsync());

    [Fact]
    public async Task TheBreakdowns_LinkEveryCount_AndCarryThePageFilters()
    {
        var html = await HtmlAsync("/ManagementDashboard?company=Tasleeh&departmentId=5&emirate=Dubai&dateFrom=2026-09-01&dateTo=2026-09-10");

        Assert.Contains("metric=Total&dateFrom=2026-09-01&dateTo=2026-09-10&departmentId=5&source=1", html, StringComparison.Ordinal);
        Assert.Contains("closedBy=Unknown", html, StringComparison.Ordinal);
        Assert.Contains($"employeeId={Closer}", html, StringComparison.Ordinal);
        Assert.Contains("Sara Closer", html, StringComparison.Ordinal);
        Assert.Contains("Not recorded", html, StringComparison.Ordinal);
        Assert.Contains("data-mgmt=\"emirate-note\"", html, StringComparison.Ordinal);
        Assert.Contains("handler=Campaigns", html, StringComparison.Ordinal);
        Assert.Contains("Closure Rate", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Campaigns_ListEveryCampaignOfThePeriod_WithLinksToTheRecords_AndTheFullReport()
    {
        var html = await HtmlAsync("/ManagementDashboard?handler=Campaigns&company=TigerProperties");

        Assert.Contains("08 Sep 2026", html, StringComparison.Ordinal);
        Assert.Contains("75.00%", html, StringComparison.Ordinal);
        Assert.Contains("/CampaignTracking/Details?campaignId=11&outcome=failed&from=2026-09-01&to=2026-09-10", html, StringComparison.Ordinal);
        Assert.Contains("/CampaignTracking?from=2026-09-01&to=2026-09-10&companyId=1", html, StringComparison.Ordinal);
        Assert.Contains("Reminder 11", html, StringComparison.Ordinal);
        Assert.Contains("Reminder 13", html, StringComparison.Ordinal);   // every campaign of the period, not only the latest per company and channel
        Assert.DoesNotContain("Reminder 12", html, StringComparison.Ordinal);   // another company
        Assert.Contains(">View Report</a>", html, StringComparison.Ordinal);
        foreach (var column in new[] { ">Attempts</th>", ">Success</th>", ">Failed</th>", ">Unknown</th>", "Tiger Properties · " })
        {
            Assert.Contains(column, html, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(" style=\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("WhatsApp:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Open the full Campaign Tracking report", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Roles.CsManager)]
    [InlineData(Roles.Management)]
    [InlineData(Roles.SystemAdministrator)]
    public async Task TheThreeDashboardRoles_OpenThePage_Filters_Drilldowns_AndExport(string role)
    {
        foreach (var path in new[]
        {
            "/ManagementDashboard", "/ManagementDashboard?company=Tasleeh&departmentId=5&emirate=Dubai",
            "/ManagementDashboard/Tickets?company=Sabeel&metric=Open", "/ManagementDashboard/Company/Sabeel",
            "/ManagementDashboard?handler=Campaigns", "/ManagementDashboard?handler=Export"
        })
        {
            var response = await GetAsync(path, role);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{role} {path} -> {(int)response.StatusCode}");
        }
    }

    [Theory]
    [InlineData(Roles.GeneralManager, HttpStatusCode.OK)]
    [InlineData(Roles.ChairmanCeo, HttpStatusCode.OK)]
    [InlineData(Roles.CsAgent, HttpStatusCode.Forbidden)]
    public async Task AnExplicitGrant_OpensThePage_ForGeneralManagerAndChairmanOnly_WithoutANavigationItem(string role, HttpStatusCode expected)
    {
        _granted = ["ManagementDashboard.View"];

        Assert.Equal(expected, (await GetAsync("/ManagementDashboard", role)).StatusCode);
        Assert.DoesNotContain(Link, Nav(await (await GetAsync("/Tickets", role)).Content.ReadAsStringAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutChosenDates_CampaignsAskForTheCampaignTrackingDefault_AndTheLinksCarryNoDates()
    {
        var html = await HtmlAsync("/ManagementDashboard");

        Assert.Contains("data-campaigns-src=\"/ManagementDashboard?handler=Campaigns&snapshot=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"2026-09-01\"", html, StringComparison.Ordinal);
        await HtmlAsync("/ManagementDashboard?handler=Campaigns");
        await GetAsync("/ManagementDashboard?handler=Export", Roles.CsManager);
        Assert.Equal(2, CampaignQueries.Count);
        Assert.All(CampaignQueries, q => Assert.DoesNotContain("from=", q, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ChosenDates_AndTheChosenCompany_ReachCampaignTracking_AndItsTotalsAreShown()
    {
        await HtmlAsync("/ManagementDashboard?handler=Campaigns&dateFrom=2026-09-01&dateTo=2026-09-10&company=TigerProperties");

        var query = Assert.Single(CampaignQueries);
        Assert.Contains("from=2026-09-01", query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("to=2026-09-10", query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("companyId=1", query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheReadOnlyManagementRole_CannotOpenTheNewTicketPage()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/NewTicket", Roles.Management)).StatusCode);
    }

    [Fact]
    public async Task Campaigns_RespectTheCampaignTrackingPermission_AndTheDashboardRoles()
    {
        _campaignsForbidden = true;

        Assert.Contains("do not have permission to view Campaign Tracking", await HtmlAsync("/ManagementDashboard?handler=Campaigns"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/ManagementDashboard?handler=Campaigns", Roles.CsAgent)).StatusCode);
    }

    private sealed class AuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers.TryGetValue("X-Test-Role", out var header) ? header.ToString() : Roles.CsAgent;
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, ViewerId.ToString()),
                new Claim(ClaimTypes.Name, "Test Viewer"),
                new Claim(ClaimTypes.Role, role),
            ], "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class Api : HttpMessageHandler
    {
        private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

        private static readonly ManagementStructure Structure = new(
        [
            new(1, "TigerProperties", "Tiger Properties", TicketCompany.TigerProperties, [new(5, "Collections", false)]),
            new(2, "Tasleeh", "Tasleeh", TicketCompany.Tasleeh, [new(2, "Facilities Management", false)]),
            new(3, "Sabeel", "Sabeel", TicketCompany.Sabeel, [new(3, "Leasing Customer Services", true)]),
            new(4, "Hirmas", "Hirmas", TicketCompany.Hermas, [new(3, "Leasing Customer Services", true)])
        ]);

        private static readonly ManagementCompanyOptionDto[] Options =
        [
            new(1, "TigerProperties", "Tiger Properties"), new(2, "Tasleeh", "Tasleeh"), new(3, "Sabeel", "Sabeel", "Sharjah"), new(4, "Hirmas", "Hirmas", "Dubai")
        ];

        private static ManagementDashboardDto Summary()
        {
            ManagementCompanyRow Row(int? c, int total, double ratingSum, int ratingCount, int department) =>
                new(c, total, total - 1, 1, 1, 3, 1, 1, 0, ratingSum, ratingCount, DepartmentId: department);
            return ManagementDashboardAppService.Assemble(
                Structure,
                [Row(1, _summaryReceived, 0, 0, 5), Row(2, 20, 0, 0, 2), Row(3, 15, 9, 2, 3), Row(4, 6, 0, 0, 3), Row(null, 4, 0, 0, 0)],
                new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), new DateTime(2026, 9, 10, 8, 0, 0, DateTimeKind.Utc), reviewsAreTest: false)
                with
                {
                    Sources = [new(1, "Phone", 7), new(6, "WhatsApp", 0), new(null, "Not recorded", 2)],
                    ClosedBy = [new("Human", 3), new("Ai", 1), new("Customer", 0), new("System", 0), new("Unknown", 2)],
                    Employees = [new(Closer, "Sara Closer", 3)],
                    Departments = [new(5, "Collections", ["TigerProperties"]), new(3, "Leasing Customer Services", ["Sabeel", "Hirmas", "Unclassified"])],
                    CompanyOptions = Options,
                    UnclassifiedNeedingCompany = 2
                };
        }

        private static CampaignTrackingReportDto Campaigns()
        {
            var at = new DateTime(2026, 9, 8, 8, 0, 0, DateTimeKind.Utc);
            var zero = new OutcomeSummaryDto(MetricCellDto.Of(0), MetricCellDto.Of(0), MetricCellDto.Of(0), null, 0);
            var sent = new OutcomeSummaryDto(MetricCellDto.Of(40), MetricCellDto.Of(30), MetricCellDto.Of(10), 75.00m, 0);
            CampaignRowDto Row(int id, int company, string name, string channel, int day = 8) => new(id, $"g{id}", company, name, null, null, $"Reminder {id}", channel,
                "on", false, sent, CampaignOutcomeCounts.None, MetricCellDto.Of(0), MetricCellDto.Of(0), null,
                [new CampaignExecutionDto(new DateOnly(2026, 9, day), at.AddDays(day - 8), at.AddDays(day - 8), 40, 30, 10, 0)]);
            return new(new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), at, at, Guid.NewGuid(), at, true, [],
                new(zero, zero, zero, 2), [Row(11, 1, "Tiger Properties", "Voice"), Row(12, 2, "Tasleeh", "Email"), Row(13, 1, "Tiger Properties", "Voice", day: 2)], [],
                new([], true, [], [], []), false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: Json) };

            if (path == "api/users/me")
            {
                return Task.FromResult(Ok(new CurrentUserResponseDto(ViewerId, "Test Viewer", [Roles.CsAgent], [], true, null, _granted, [])));
            }

            if (path == "api/campaign-tracking")
            {
                CampaignQueries.Add(request.RequestUri!.Query);
                return Task.FromResult(_campaignsForbidden ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Ok(Campaigns()));
            }

            if (path == "api/management-dashboard/structure")
            {
                return Task.FromResult(Ok(new ManagementStructureDto(Options, [])));
            }

            if (path == "api/management-dashboard")
            {
                _summaryReads++;
                return Task.FromResult(Ok(Summary()));
            }

            if (path == "api/management-dashboard/companies/Sabeel")
            {
                return Task.FromResult(Ok(new DashboardOverviewDto(
                    new DashboardAppliedFiltersDto(new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), null, null, null, null, null, null),
                    new DashboardKpisDto(9, 0, 2, 1, 0, 0, ReviewedTickets: 2, ClosedByAgentTickets: 1, AverageReviewRating: 4.5),
                    10,
                    [new DashboardBreakdownItemDto("1", "Phone", 6, 60, "PHONE")],
                    [new DashboardBreakdownItemDto("2", "Viewing", 10, 100)],
                    [new DashboardBreakdownItemDto("3", "Leasing Customer Services", 10, 100)],
                    [new DashboardBreakdownItemDto("Open", "Open", 9, 90), new DashboardBreakdownItemDto("Closed", "Closed", 1, 10)],
                    [new DashboardBreakdownItemDto("3", "Medium", 10, 100)],
                    [new DashboardBreakdownItemDto("LessThanOneDay", "LessThanOneDay", 9, 100)],
                    [],
                    new DashboardFilterOptionsDto([], [], [], [], [], []))));
            }

            if (path == "api/management-dashboard/tickets" && (request.RequestUri!.Query.Contains("metric=Reviewed") || request.RequestUri!.Query.Contains("metric=ReviewScore")))
            {
                return Task.FromResult(Ok(new ManagementTicketsDto(
                    "Sabeel", System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["metric"]!, new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), 1, 50, 2,
                    [new ManagementTicketRowDto(1, "TG-LCS-20260910-0001", "Sabeel", "Leasing Customer Services", "Closed", "Met", 3, "Viewing request", new DateTime(2026, 9, 9, 8, 0, 0, DateTimeKind.Utc),
                        new ManagementTicketReviewDto(5, "Great service, thank you!", new DateTime(2026, 9, 9, 12, 0, 0, DateTimeKind.Utc), new DateTime(2026, 9, 9, 10, 0, 0, DateTimeKind.Utc), 0, "A. Customer"), "Agent One"),
                     new ManagementTicketRowDto(2, "TG-LCS-20260910-0002", "Sabeel", "Leasing Customer Services", "Closed", "Met", 3, "Contract question", new DateTime(2026, 9, 8, 8, 0, 0, DateTimeKind.Utc),
                        new ManagementTicketReviewDto(4, null, new DateTime(2026, 9, 9, 13, 0, 0, DateTimeKind.Utc), null, 1, null), "Agent Two")], 4.5)));
            }

            if (path == "api/management-dashboard/tickets")
            {
                return Task.FromResult(Ok(new ManagementTicketsDto(
                    "Sabeel", System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["metric"] ?? "Open", new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), 1, 50, 1,
                    [new ManagementTicketRowDto(1, "TG-LCS-20260910-0001", "Sabeel", "Leasing Customer Services", "Open", "Running", 3, "Viewing request", new DateTime(2026, 9, 9, 8, 0, 0, DateTimeKind.Utc))])));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
