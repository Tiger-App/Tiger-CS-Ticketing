// TigerCS.Web is referenced under an alias — see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.Collections.Concurrent;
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
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;

namespace TigerCS.Tests.Web;

/// <summary>
/// Customer Units through the real Razor pipeline against a fake TigerCS.Api: the compact table (exactly the six columns, no Tickets column, no counters or cards), the customer name linking
/// to the existing Customer Details route (<c>/Customers/crm%3A{id}</c>), the filters and paging carried to the Api, every honest state, the navigation item, and the no-ticket
/// customer opening the existing profile page WITHOUT any ticket-anchored CRM call.
/// </summary>
public sealed class CustomerUnitsPageRenderTests : IDisposable
{
    private static readonly Guid ViewerId = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    private readonly ConcurrentQueue<string> _requests = new();
    private readonly WebApplicationFactory<TigerCsWeb::Program> _factory;
    private CustomerUnitsListResultDto _list = Ready([Row(435021, "Sara Ahmed", "Al Ghaf", "101", "TP140-101", "Sold"), Row(435021, "Sara Ahmed", "Blue Wave", "202", "TP124-202", "Contract")], 2);
    private bool _apiFails;

    private static CustomerUnitsDataStateDto Ok => new("Ready", Now, null);
    private static CustomerUnitsListResultDto Ready(IReadOnlyList<CustomerUnitRowDto> rows, int total, int page = 1) => new(rows, total, page, 50, Ok);
    private static CustomerUnitRowDto Row(int id, string name, string project, string unit, string code, string status) =>
        new(id, $"crm:{id}", name, "+971501234567", 140, project, id + unit.Length, unit, code, status, id == 2 ? null : $"customer{id}@example.test");

    public CustomerUnitsPageRenderTests()
    {
        _factory = new WebApplicationFactory<TigerCsWeb::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = new FakeApi(this)));
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
                services.PostConfigure<AuthenticationOptions>(options =>
                {
                    options.DefaultAuthenticateScheme = "Test";
                    options.DefaultChallengeScheme = "Test";
                });
            });
        });
    }

    public void Dispose() => _factory.Dispose();

    private HttpClient Client() => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    private async Task<string> GetAsync(string path)
    {
        var response = await Client().GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task A_customer_whose_CRM_record_has_no_email_shows_a_dash_and_never_another_customers_address()
    {
        _list = Ready([Row(2, "No Mail", "Al Ghaf", "101", "TP140-101", "Sold"), Row(3, "Has Mail", "Al Ghaf", "102", "TP140-102", "Sold")], 2);
        var html = await GetAsync("/Customers/Units");

        Assert.Contains("data-email>&#x2014;</td>", html, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "data-email>customer3@example.test</td>"));
        Assert.DoesNotContain("customer2@", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_table_has_exactly_the_seven_columns_with_Email_right_after_Phone_and_no_tickets_column_cards_or_counters()
    {
        var html = await GetAsync("/Customers/Units");

        foreach (var column in new[] { "Customer Name", "Phone Number", "Email", "Project Name", "Unit Number", "Unit Code", "Status" })
            Assert.Contains($"<th>{column}</th>", html, StringComparison.Ordinal);
        Assert.Equal(7, System.Text.RegularExpressions.Regex.Matches(html, "<th>").Count);
        Assert.True(html.IndexOf("<th>Phone Number</th>", StringComparison.Ordinal) < html.IndexOf("<th>Email</th>", StringComparison.Ordinal));
        Assert.True(html.IndexOf("<th>Email</th>", StringComparison.Ordinal) < html.IndexOf("<th>Project Name</th>", StringComparison.Ordinal));
        Assert.Contains("data-email>customer435021@example.test</td>", html, StringComparison.Ordinal);   // the full address, not shortened
        Assert.DoesNotContain("Tickets</th>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("stat-card", html, StringComparison.Ordinal);
        Assert.DoesNotContain("kpi", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TP140-101", html, StringComparison.Ordinal);
        Assert.Contains(">Contract</span>", html, StringComparison.Ordinal);
        Assert.Contains(">Sold</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_customer_name_links_to_the_existing_Customer_Details_route_by_CRM_id_and_a_customer_with_two_units_has_two_rows()
    {
        var html = await GetAsync("/Customers/Units");

        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "href=\"/Customers/crm%3A435021\"").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "data-customer-key=\"crm:435021\"").Count);
    }

    [Fact]
    public async Task The_navigation_offers_Customer_Units_and_marks_it_active()
    {
        var html = await GetAsync("/Customers/Units");

        Assert.Contains("href=\"/Customers/Units\" aria-current=\"page\">Customer Units</a>", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/Customers\">Customers</a>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_filters_and_page_are_sent_to_the_Api_and_shown_back_in_the_form_and_paging_links()
    {
        _list = Ready([Row(1, "A", "Al Ghaf", "101", "TP140-101", "Sold")], 120, page: 2);
        var html = await GetAsync("/Customers/Units?projectId=140&unit=101&phone=050%20123%204567&status=Sold&page=2");

        var call = Assert.Single(_requests, r => r.StartsWith("/api/customer-units?", StringComparison.Ordinal));
        Assert.Contains("projectId=140", call);
        Assert.Contains("unit=101", call);
        Assert.Contains("phone=050+123+4567", call);
        Assert.Contains("status=Sold", call);
        Assert.Contains("page=2", call);
        Assert.Contains("value=\"050 123 4567\"", html, StringComparison.Ordinal);
        Assert.Contains("<option value=\"Sold\" selected", html, StringComparison.Ordinal);
        Assert.Contains("Showing 51&#x2013;100 of 120", html, StringComparison.Ordinal);
        Assert.Contains("Page 2 of 3", html, StringComparison.Ordinal);
        Assert.Contains("page=3", html, StringComparison.Ordinal);        // Next keeps the filters and moves the page
        Assert.Contains("status=Sold", html[html.IndexOf("pagination", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.Contains(">Search</button>", html, StringComparison.Ordinal);
        Assert.Contains(">Reset</a>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_matches_says_so_and_offers_Reset()
    {
        _list = Ready([], 0);
        var html = await GetAsync("/Customers/Units?status=Contract");

        Assert.Contains("No units match these filters.", html, StringComparison.Ordinal);
        Assert.Contains("data-state=\"empty\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NotConfigured", "The CRM owner synchronisation is switched off")]
    [InlineData("NotLoaded", "has not loaded yet")]
    [InlineData("Unavailable", "could not be read")]
    public async Task A_missing_snapshot_shows_its_message_never_an_empty_table(string status, string message)
    {
        _list = new([], 0, 1, 50, new(status, null, status switch { "NotConfigured" => "The CRM owner synchronisation is switched off.", "NotLoaded" => "The CRM customer-unit data has not loaded yet.", _ => "The CRM customer-unit data could not be read." }));
        var html = await GetAsync("/Customers/Units");

        Assert.Contains(message, html, StringComparison.Ordinal);
        Assert.DoesNotContain("No units match", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<table", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Stale", "out of date")]
    [InlineData("SyncFailed", "synchronisation failed")]
    public async Task A_stale_or_failed_sync_keeps_the_rows_and_warns_above_them(string status, string message)
    {
        _list = new([Row(1, "A", "Al Ghaf", "101", "TP140-101", "Sold")], 1, 1, 50, new(status, Now.AddHours(-9), status == "Stale" ? "The CRM data is out of date." : "The last CRM synchronisation failed; the previous complete data is shown."));
        var html = await GetAsync("/Customers/Units");

        Assert.Contains(message, html, StringComparison.Ordinal);
        Assert.Contains($"data-data-state=\"{status}\"", html, StringComparison.Ordinal);
        Assert.Contains("TP140-101", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_the_Api_fails_the_page_says_so_and_does_not_claim_there_are_no_units()
    {
        _apiFails = true;
        var html = await GetAsync("/Customers/Units");

        Assert.Contains("could not load the customer units", html, StringComparison.Ordinal);
        Assert.DoesNotContain("No units match", html, StringComparison.Ordinal);
        Assert.DoesNotContain("No Sold or Contract units", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_listing_loads_no_tickets_interactions_payments_or_documents()
    {
        await GetAsync("/Customers/Units");

        Assert.All(_requests, r =>
        {
            Assert.DoesNotContain("/api/tickets", r);
            Assert.DoesNotContain("interactions", r);
            Assert.DoesNotContain("payment", r, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("document", r, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/api/customers/profile", r);
            Assert.DoesNotContain("crm", r.Replace("customer-units", ""), StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Clicking_a_customer_with_no_ticket_opens_the_existing_profile_with_its_units_and_never_calls_the_ticket_anchored_CRM_read()
    {
        var html = await GetAsync("/Customers/crm%3A435021");

        Assert.Contains("Sara Ahmed", html, StringComparison.Ordinal);
        Assert.Contains("Al Ghaf", html, StringComparison.Ordinal);
        Assert.Contains(_requests, r => r == "/api/customers/profile/crm:435021");
        Assert.DoesNotContain(_requests, r => r.Contains("/api/tickets/0", StringComparison.Ordinal));
    }

    private sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, ViewerId.ToString()),
                new Claim(ClaimTypes.Name, "Test Agent"),
                new Claim(ClaimTypes.Role, Roles.CsAgent),
            ], "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class FakeApi(CustomerUnitsPageRenderTests test) : HttpMessageHandler
    {
        private static readonly CustomerDirectoryProfileDto NoTicketProfile = new(
            "crm:435021", "Crm", "Sara Ahmed", ["+971501234567"], [], "Crm", 435021, null, null, 0, 0, Now, Now, 0,
            [new CustomerDirectoryUnitDto("Al Ghaf", "101", "Crm", 0, Now, 1, null), new CustomerDirectoryUnitDto("Blue Wave", "202", "Crm", 0, Now, 2, null)], [], []);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            test._requests.Enqueue(path);
            var onlyPath = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);

            if (test._apiFails && onlyPath.StartsWith("/api/customer-units", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = JsonContent.Create(new { status = 500 }) });

            object? body = onlyPath switch
            {
                "/api/users/me" => new CurrentUserResponseDto(ViewerId, "Test Agent", [Roles.CsAgent], [new DepartmentMembershipDto(2, "Customer Service", true)], true),
                "/api/departments" => new[] { new DepartmentDto(2, "Customer Service") },
                "/api/customer-units" => test._list,
                "/api/customer-units/projects" => new CustomerUnitProjectsResultDto([new(140, "Al Ghaf"), new(124, "Blue Wave")], Ok),
                "/api/customers/profile/crm:435021" => NoTicketProfile,
                _ => null,
            };
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType()) });
        }
    }
}
