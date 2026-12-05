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
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using P = TigerCS.Domain.Modules.IdentityAndAccess.Permissions.Permissions;

namespace TigerCS.Tests.Web;

/// <summary>The Management Dashboard in the real Web host: navigation, page gates (including a permission grant never opening it), the rendered three-card layout and the Excel export.</summary>
public sealed class ManagementDashboardPageTests : IDisposable
{
    private static readonly Guid ViewerId = Guid.NewGuid();
    private static string[] _granted = [];
    private readonly WebApplicationFactory<TigerCsWeb::Program> _factory;

    public ManagementDashboardPageTests()
    {
        _granted = [];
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
    [InlineData(Roles.GeneralManager)]
    [InlineData(Roles.ChairmanCeo)]
    [InlineData(Roles.SystemAdministrator)]
    public async Task TheManagementRoles_SeeTheNavigationItem_AndTheOperationalDashboardStaysWhereItWas(string role)
    {
        var html = await (await GetAsync("/Tickets", role)).Content.ReadAsStringAsync();

        Assert.Contains(Link, Nav(html), StringComparison.Ordinal);
        Assert.Contains("href=\"/Dashboard\"", Nav(html), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Roles.CsAgent)]
    [InlineData(Roles.CsSupervisor)]
    [InlineData(Roles.DepartmentHead)]
    [InlineData(Roles.DepartmentEmployee)]
    [InlineData(Roles.ReportingUser)]
    public async Task EveryOtherRole_DoesNotSeeTheItem_AndIsRefusedOnEveryPage_EvenWithAReportsGrant(string role)
    {
        _granted = [P.ReportsView, P.DashboardView];   // a per-user grant must never open the Management Dashboard

        var html = await (await GetAsync("/Tickets", role)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(Link, Nav(html), StringComparison.Ordinal);

        foreach (var path in new[]
        {
            "/ManagementDashboard", "/ManagementDashboard/Tickets?company=Leasing&metric=Open",
            "/ManagementDashboard/Company/Leasing", "/ManagementDashboard?handler=Export"
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(path, role)).StatusCode);
        }
    }

    [Fact]
    public async Task TheDashboard_ShowsTheOverallSummary_AndThreeGroupCards_WithTheRequiredFigures()
    {
        var response = await GetAsync("/ManagementDashboard", Roles.CsManager);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-mgmt=\"overall\"", html, StringComparison.Ordinal);
        foreach (var key in new[] { "TigerProperties", "Tasleeh", "Leasing" })
        {
            Assert.Contains($"data-company=\"{key}\"", html, StringComparison.Ordinal);
            Assert.Contains($"/ManagementDashboard/Company/{key}", html, StringComparison.Ordinal);
        }

        foreach (var label in new[]
        {
            "Tickets Received", "Open Tickets", "Tickets Closed", "SLA Breached", "SLA Compliance", "Average Review Score",
            "Human Agent", "AI Agent", "View Details", "Export Excel", "Current backlog", "Selected period", "name=\"dateFrom\"", "name=\"dateTo\""
        })
        {
            Assert.Contains(label, html, StringComparison.Ordinal);
        }

        // Three group cards, each with its own figures; the stars render for a group that has reviews. No Sabeel, Hirmas or Pending Location card.
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(html, "class=\"mgmt-co ").Count);
        Assert.Contains("Leasing (Sabeel &amp; Hirmas)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-company=\"Sabeel\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-company=\"Hirmas\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Pending Location", html, StringComparison.Ordinal);
        Assert.Contains("dash-stars", html, StringComparison.Ordinal);
        Assert.Contains("data-mgmt=\"unclassified\"", html, StringComparison.Ordinal);
        // The numbers are drill-down links carrying the company, the figure and the UAE range.
        Assert.Contains("/ManagementDashboard/Tickets?company=Leasing&amp;metric=Open&amp;dateFrom=2026-09-01&amp;dateTo=2026-09-10", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDashboard_ShowsNA_ForMissingSlaAndReviews_NeverZero_AndGreenForZeroBreaches_AndExplainsClosedAboveReceived()
    {
        var html = await (await GetAsync("/ManagementDashboard", Roles.CsManager)).Content.ReadAsStringAsync();

        // Companies without reviews / evaluated SLA read N/A; no misleading 0% or 0.0.
        Assert.Contains("N/A", html, StringComparison.Ordinal);
        Assert.DoesNotContain("0.0 / 5", html, StringComparison.Ordinal);
        // Stars are one horizontal row with the score out of 5.
        Assert.Contains("class=\"mgmt-rating\"", html, StringComparison.Ordinal);
        Assert.Contains("/ 5", html, StringComparison.Ordinal);
        // Unclassified is an actionable warning with count and share.
        Assert.Contains("mgmt-unclassified--warn", html, StringComparison.Ordinal);
        Assert.Contains("Review tickets", html, StringComparison.Ordinal);
        Assert.Contains("of received", html, StringComparison.Ordinal);
        // Selected-period figures are told apart from the backlog, and Closed above Received is explained.
        Assert.Contains("Closed can exceed Received", html, StringComparison.Ordinal);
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
        var response = await GetAsync("/ManagementDashboard?handler=Export&dateFrom=2026-09-01&dateTo=2026-09-10", Roles.GeneralManager);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("management-dashboard_2026-09-01_2026-09-10.xlsx", response.Content.Headers.ContentDisposition!.ToString(), StringComparison.Ordinal);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal((byte)'P', bytes[0]);   // an .xlsx is a zip
        Assert.Equal((byte)'K', bytes[1]);
    }

    [Fact]
    public async Task TheDrilldownPage_ListsTheTicketsTheApiReturned()
    {
        var response = await GetAsync("/ManagementDashboard/Tickets?company=Leasing&metric=Open&dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("TG-LCS-20260910-0001", html, StringComparison.Ordinal);
        Assert.Contains("Leasing (Sabeel &amp; Hirmas)", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCompanyDashboard_RendersTheExistingBreakdownComponents_WithoutOperationalDashboardLinks()
    {
        var response = await GetAsync("/ManagementDashboard/Company/Leasing?dateFrom=2026-09-01&dateTo=2026-09-10", Roles.CsManager);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Leasing (Sabeel &amp; Hirmas)", html, StringComparison.Ordinal);
        Assert.Contains("Volume by Department", html, StringComparison.Ordinal);
        Assert.Contains("Open Backlog Ageing", html, StringComparison.Ordinal);
        Assert.Contains("/ManagementDashboard/Tickets?company=Leasing&amp;metric=Open", html, StringComparison.Ordinal);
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

        private static ManagementDashboardDto Summary()
        {
            ManagementCompanyRow Row(ManagementGroup? c, int total, double ratingSum, int ratingCount) =>
                new(c, total, total - 1, 1, 1, 3, 1, 1, 0, ratingSum, ratingCount);
            return ManagementDashboardAppService.Assemble(
                [Row(ManagementGroup.TigerProperties, 30, 0, 0), Row(ManagementGroup.Tasleeh, 20, 0, 0), Row(ManagementGroup.Leasing, 15, 9, 2), Row(null, 4, 0, 0)],
                new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), new DateTime(2026, 9, 10, 8, 0, 0, DateTimeKind.Utc), reviewsAreTest: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: Json) };

            if (path == "api/users/me")
            {
                return Task.FromResult(Ok(new CurrentUserResponseDto(ViewerId, "Test Viewer", [Roles.CsAgent], [], true, null, _granted, [])));
            }

            if (path == "api/management-dashboard")
            {
                return Task.FromResult(Ok(Summary()));
            }

            if (path == "api/management-dashboard/companies/Leasing")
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

            if (path == "api/management-dashboard/tickets")
            {
                return Task.FromResult(Ok(new ManagementTicketsDto(
                    "Leasing", "Open", new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), 1, 50, 1,
                    [new ManagementTicketRowDto(1, "TG-LCS-20260910-0001", "Leasing", "Leasing Customer Services", "Open", "Running", 3, "Viewing request", new DateTime(2026, 9, 9, 8, 0, 0, DateTimeKind.Utc))])));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
