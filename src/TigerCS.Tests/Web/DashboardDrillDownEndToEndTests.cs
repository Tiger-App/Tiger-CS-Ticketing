// TigerCS.Web is referenced under an alias — see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;

namespace TigerCS.Tests.Web;

/// <summary>
/// End to end through the real Razor pipeline: every counter on the rendered Dashboard (six KPI cards, Reviewed, Not Reviewed, the average score,
/// Human Agent, AI Agent, System / Other) is followed into the real Tickets page, and the request that page sends to the Api is captured. Each link must
/// open the matching filter - category, Closed status, the dashboard's closure date range and its department filter - so the list can only show what the card counted
/// (the counts themselves are proven equal to those lists by the SQL-backed closure tests).
/// </summary>
public sealed class DashboardDrillDownEndToEndTests : IDisposable
{
    private static readonly Guid ViewerId = Guid.NewGuid();
    private static readonly List<Uri> ApiRequests = [];
    private readonly WebApplicationFactory<TigerCsWeb::Program> _factory;

    public DashboardDrillDownEndToEndTests()
    {
        _factory = new WebApplicationFactory<TigerCsWeb::Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.ConfigureTestServices(s =>
            {
                s.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(h => h.PrimaryHandler = new Api()));
                s.AddAuthentication().AddScheme<AuthenticationSchemeOptions, Auth>("Test", _ => { });
                s.PostConfigure<AuthenticationOptions>(o => { o.DefaultAuthenticateScheme = "Test"; o.DefaultChallengeScheme = "Test"; });
            });
        });
    }

    public void Dispose() => _factory.Dispose();

    private HttpClient Client() => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static string Decode(string s) => HttpUtility.HtmlDecode(s);

    /// <summary>The Api query the Tickets page sent after following <paramref name="href"/>.</summary>
    private async Task<(string Html, System.Collections.Specialized.NameValueCollection Query)> FollowAsync(HttpClient client, string href)
    {
        lock (ApiRequests) ApiRequests.Clear();
        var response = await client.GetAsync(href);
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{href}: {(int)response.StatusCode}");
        Uri? call;
        lock (ApiRequests) call = ApiRequests.LastOrDefault(u => u.AbsolutePath == "/api/tickets");
        Assert.True(call is not null, $"{href} sent no /api/tickets request");
        return (html, HttpUtility.ParseQueryString(call!.Query));
    }

    [Fact]
    public async Task EveryDashboardCounter_OpensTheMatchingFilteredTicketList()
    {
        var client = Client();
        var dashboard = await client.GetStringAsync("/Dashboard");

        // ---- Six KPI cards ----
        var kpiLinks = Regex.Matches(dashboard, "<a class=\"kpi-card[^\"]*\" href=\"([^\"]+)\" data-kpi=\"(\\w+)\"")
            .ToDictionary(m => m.Groups[2].Value, m => Decode(m.Groups[1].Value));
        Assert.Equal(["open", "mine", "queue", "sla", "due", "approval"], kpiLinks.Keys.OrderBy(k => new[] { "open", "mine", "queue", "sla", "due", "approval" }.ToList().IndexOf(k)).ToArray());

        foreach (var (key, param) in new[] { ("open", "activeOnly"), ("queue", "inDepartmentQueue"), ("sla", "slaBreached"), ("due", "dueToday"), ("approval", "pendingApproval") })
        {
            var (_, q) = await FollowAsync(client, kpiLinks[key]);
            Assert.Equal("true", q[param]);
            Assert.Equal("2", q["departmentId"]);        // the dashboard's own filter travels with the link
            Assert.Null(q["closureCategory"]);            // current-state cards are never closure-dated
            Assert.Null(q["closedFrom"]);
        }

        var (_, mine) = await FollowAsync(client, kpiLinks["mine"]);
        Assert.Equal(ViewerId.ToString(), mine["ownerEmployeeId"]);   // My Tickets = the signed-in viewer, never someone else

        // ---- Closure counters: Reviewed, Not Reviewed, score, Human, AI, System / Other ----
        var section = dashboard[dashboard.IndexOf("class=\"dash-closure\"", StringComparison.Ordinal)..dashboard.IndexOf("id=\"reviewedModal\"", StringComparison.Ordinal)];
        var closureRows = new (string Key, string Category, string Label)[]
        {
            ("reviewed", "Reviewed", "Closed: reviewed by customer"),
            ("notreviewed", "NotReviewed", "Closed: not reviewed"),
            ("agent", "ClosedByAgent", "Closed by agent"),
            ("ai", "ClosedByAi", "Closed by AI"),
            ("system", "ClosedBySystem", "Closed by system / other"),
        };
        foreach (var (key, category, label) in closureRows)
        {
            var row = section[section.IndexOf($"data-closure=\"{key}\"", StringComparison.Ordinal)..];
            row = row[..row.IndexOf("</li>", StringComparison.Ordinal)];
            var href = Decode(Regex.Match(row, "<a class=\"dash-closure__link\" href=\"([^\"]+)\"").Groups[1].Value);
            Assert.False(string.IsNullOrEmpty(href), $"{key} is not a link");

            var (html, q) = await FollowAsync(client, href);
            Assert.Equal(category, q["closureCategory"]);
            Assert.Equal("Closed", q["ticketStatus"]);
            Assert.Equal("2026-08-13", q["closedFrom"]);    // the dashboard's period, as the closure date
            Assert.Equal("2026-09-12", q["closedTo"]);
            Assert.Equal("2", q["departmentId"]);
            Assert.Null(q["createdFrom"]);                  // never the creation date
            Assert.Contains(label, html, StringComparison.Ordinal);   // the page names what it is filtered by, never a raw enum name
            Assert.DoesNotContain(category == "ClosedBySystem" ? ">ClosedBySystem<" : "\u0000", html, StringComparison.Ordinal);
        }

        // The average score opens the same Reviewed tickets it is the mean of (the modal, with the Reviewed queue as the fallback link).
        var score = Regex.Match(section, "<a class=\"dash-closure__link dash-closure__link--score\" href=\"([^\"]+)\" data-reviewed-modal=\"([^\"]+)\"");
        Assert.True(score.Success);
        var (_, scoreQuery) = await FollowAsync(client, Decode(score.Groups[1].Value));
        Assert.Equal("Reviewed", scoreQuery["closureCategory"]);
        var reviewedHref = Decode(Regex.Match(section[section.IndexOf("data-closure=\"reviewed\"", StringComparison.Ordinal)..], "data-reviewed-modal=\"([^\"]+)\"").Groups[1].Value);
        Assert.Equal(Decode(score.Groups[2].Value), reviewedHref);       // score and Reviewed open the very same modal
        lock (ApiRequests) ApiRequests.Clear();
        var modal = await client.GetAsync(reviewedHref);
        Assert.Equal(HttpStatusCode.OK, modal.StatusCode);
        Uri modalCall;
        lock (ApiRequests) modalCall = ApiRequests.Last(u => u.AbsolutePath == "/api/dashboard/reviewed-tickets");
        var modalQuery = HttpUtility.ParseQueryString(modalCall.Query);
        Assert.Equal("2026-08-13", modalQuery["dateFrom"]);              // the modal lists the very period and department the count used
        Assert.Equal("2026-09-12", modalQuery["dateTo"]);
        Assert.Equal("2", modalQuery["departmentId"]);
    }

    private sealed class Auth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var id = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, ViewerId.ToString()), new Claim(ClaimTypes.Name, "Test Agent"), new Claim(ClaimTypes.Role, Roles.CsSupervisor)], "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "Test")));
        }
    }

    private sealed class Api : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            lock (ApiRequests) ApiRequests.Add(r.RequestUri!);
            var p = r.RequestUri!.AbsolutePath;
            object? body = p switch
            {
                "/api/channels" => new[] { new ChannelDto(3, "WhatsApp", "WHATSAPP", true, true, true, 2) },
                "/api/dashboard/overview" => Overview(),
                "/api/tickets" => new TicketListResultDto([], 0, 1, 25),
                "/api/dashboard/reviewed-tickets" => new DashboardReviewedTicketsDto(Overview().Filters, 28, 4.3, 0, 1, 25, false, []),
                _ => null,
            };
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType()) });
        }

        private static DashboardOverviewDto Overview()
        {
            var f = new DashboardAppliedFiltersDto(new DateOnly(2026, 8, 13), new DateOnly(2026, 9, 12), 2, null, null, null, null, null);
            DashboardBreakdownItemDto I(string k, string l, int c, double p) => new(k, l, c, p);
            return new DashboardOverviewDto(f,
                new DashboardKpisDto(1248, 37, 412, 96, 58, 14, ReviewedTickets: 28, NotReviewedTickets: 3189, ClosedByAiTickets: 1319, ClosedByAgentTickets: 1740, AverageReviewRating: 4.3, ClosedBySystemTickets: 158),
                4620, [I("3", "WhatsApp", 4620, 100)], [I("9", "Payment Reminder", 4620, 100)], [I("2", "Customer Service", 4620, 100)],
                [I("Closed", "Closed", 3113, 67.4)], [I("1", "Critical", 4620, 100)], [I("UnderOneDay", "< 1 day", 10, 100)], [],
                new DashboardFilterOptionsDto([new DashboardFilterOptionDto("2", "Customer Service")], [], [new DashboardFilterOptionDto("3", "WhatsApp")], [], [new DashboardFilterOptionDto("Open", "Open")], [new DashboardFilterOptionDto("1", "Critical")]));
        }
    }
}
