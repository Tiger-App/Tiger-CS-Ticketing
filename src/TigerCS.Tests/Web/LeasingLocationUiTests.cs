// TigerCS.Web is referenced under an alias - see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;

namespace TigerCS.Tests.Web;

/// <summary>
/// The Leasing Location in the real Web host: the New Ticket wizard (field only for Leasing, mandatory, the read-only company, what is sent to the Api) and
/// Ticket Details (confirming a historical Leasing ticket's location, and the Classify / Reclassify form). The Api is a recording fake.
/// </summary>
public sealed class LeasingLocationUiTests : IDisposable
{
    private const int CsId = 1, LcsId = 2;
    private static readonly Guid ViewerId = Guid.NewGuid();
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    private static readonly List<(string Path, string Body)> Posts = [];
    private static object _ticket = new();

    private readonly WebApplicationFactory<TigerCsWeb::Program> _factory;

    public LeasingLocationUiTests()
    {
        Posts.Clear();
        _ticket = TicketJson();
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

    private static object TicketJson(string status = "Open", string? company = null, string? location = null, bool applicable = true, int? categoryId = 7, int department = LcsId) => new
    {
        ticketId = 1, ticketNumber = "TG-LCS-20260101-0001", originatingDepartmentId = department, currentDepartmentId = department,
        categoryId, priorityId = 3, ticketStatus = status, verificationStatus = "Unverified", escalationLevel = "None", slaState = "Running",
        requestSummary = "Viewing request", reopenCount = 0, createdAtUtc = "2026-01-01T08:00:00Z", rowVersion = "AQIDBAUGBwg=",
        company, leasingLocation = location, leasingLocationApplicable = applicable, isClassified = categoryId is not null
    };

    private async Task<HttpClient> ClientAsync(string role)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return await Task.FromResult(client);
    }

    private static async Task<string> TokenAsync(HttpClient client)
    {
        var html = await (await client.GetAsync("/NewTicket")).Content.ReadAsStringAsync();
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, "no antiforgery token on /NewTicket");
        return match.Groups[1].Value;
    }

    private static async Task<(HttpStatusCode Status, string Html)> PostAsync(HttpClient client, string url, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = await TokenAsync(client);
        var response = await client.PostAsync(url, new FormUrlEncodedContent(form));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static Dictionary<string, string> WizardForm(int departmentId, string? location = null) => new()
    {
        ["step"] = "issue", ["intakeRecordId"] = "5", ["phoneNumber"] = "+971500000001", ["manualProjectName"] = "Tiger Tower", ["manualUnitNumber"] = "1204",
        ["CreateStep.DepartmentId"] = departmentId.ToString(), ["CreateStep.UseRequestCategoryPicker"] = "true",
        ["CreateStep.RequestTypeChoice"] = departmentId == LcsId ? "category:7" : "category:8", ["CreateStep.PriorityId"] = "3", ["CreateStep.RequestSummary"] = "Viewing request",
        ["CreateStep.LeasingLocation"] = location ?? ""
    };

    // ---- New Ticket wizard ----

    [Fact]
    public async Task Wizard_ShowsTheMandatoryLeasingLocation_OnlyForLeasing_WithAReadOnlyCompany()
    {
        var client = await ClientAsync(Roles.CsAgent);

        var (_, leasing) = await PostAsync(client, "/NewTicket?handler=IssueRefresh", WizardForm(LcsId));
        Assert.Contains("Leasing Location *", leasing, StringComparison.Ordinal);
        Assert.Matches("<select[^>]*required[^>]*name=\"CreateStep.LeasingLocation\"", leasing);
        Assert.Contains("<option value=\"Sharjah\">Sharjah</option>", leasing, StringComparison.Ordinal);
        Assert.Contains("<option value=\"Dubai\">Dubai</option>", leasing, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"ticket-company\"", leasing, StringComparison.Ordinal);   // no company until a location is chosen

        var (_, chosen) = await PostAsync(client, "/NewTicket?handler=IssueRefresh", WizardForm(LcsId, "Dubai"));
        Assert.Matches("<input id=\"ticket-company\"[^>]*value=\"Hirmas\"[^>]*readonly", chosen);   // read-only for the agent

        var (_, customerService) = await PostAsync(client, "/NewTicket?handler=IssueRefresh", WizardForm(CsId, "Dubai"));
        Assert.DoesNotContain("CreateStep.LeasingLocation", customerService, StringComparison.Ordinal);      // hidden for an unrelated department
        Assert.Matches("<input id=\"ticket-company\"[^>]*value=\"Tiger Properties\"[^>]*readonly", customerService);
    }

    [Fact]
    public async Task Wizard_RefusesToContinue_WithoutALeasingLocation_ButNotForOtherDepartments()
    {
        var client = await ClientAsync(Roles.CsAgent);

        var (_, missing) = await PostAsync(client, "/NewTicket?handler=Review", WizardForm(LcsId));
        Assert.Contains("Select a Leasing Location (Sharjah or Dubai) before continuing.", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("Create Ticket", missing, StringComparison.Ordinal);

        var (_, ok) = await PostAsync(client, "/NewTicket?handler=Review", WizardForm(LcsId, "Sharjah"));
        Assert.DoesNotContain("Select a Leasing Location", ok, StringComparison.Ordinal);
        Assert.Contains("Create Ticket", ok, StringComparison.Ordinal);
        Assert.Contains("Company: <strong>Sabeel</strong> (Sharjah)", ok, StringComparison.Ordinal);

        var (_, other) = await PostAsync(client, "/NewTicket?handler=Review", WizardForm(CsId));
        Assert.DoesNotContain("Select a Leasing Location", other, StringComparison.Ordinal);
        Assert.Contains("Create Ticket", other, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wizard_SendsTheLocationToTheApi_ForLeasingOnly()
    {
        var client = await ClientAsync(Roles.CsAgent);

        await PostAsync(client, "/NewTicket?handler=Create", WizardForm(LcsId, "Dubai"));
        var leasing = Assert.Single(Posts, p => p.Path == "api/tickets");
        Assert.Contains("\"leasingLocation\":\"Dubai\"", leasing.Body, StringComparison.Ordinal);

        Posts.Clear();
        await PostAsync(client, "/NewTicket?handler=Create", WizardForm(CsId, "Dubai"));   // a stale value from a department change is never sent
        var other = Assert.Single(Posts, p => p.Path == "api/tickets");
        Assert.DoesNotContain("\"leasingLocation\":\"Dubai\"", other.Body, StringComparison.Ordinal);

        Posts.Clear();
        await PostAsync(client, "/NewTicket?handler=Create", WizardForm(LcsId));
        Assert.DoesNotContain(Posts, p => p.Path == "api/tickets");   // refused before any Api call
    }

    // ---- Ticket Details ----

    [Theory]
    [InlineData(Roles.CsManager, true)]
    [InlineData(Roles.CsSupervisor, true)]
    [InlineData(Roles.GeneralManager, true)]
    [InlineData(Roles.SystemAdministrator, true)]
    [InlineData(Roles.CsAgent, false)]
    [InlineData(Roles.ReportingUser, false)]
    public async Task TicketDetails_OffersTheHistoricalLeasingTicketsLocation_ToTheAuthorizedRolesOnly(string role, bool offered)
    {
        _ticket = TicketJson(company: null);
        var client = await ClientAsync(role);

        var html = await (await client.GetAsync("/Tickets/1")).Content.ReadAsStringAsync();

        Assert.Contains("Company: Unclassified", html, StringComparison.Ordinal);
        Assert.Equal(offered, html.Contains("Set Leasing Location", StringComparison.Ordinal));
        if (offered)
        {
            Assert.Contains("name=\"LeasingLocationForm.LeasingLocation\"", html, StringComparison.Ordinal);
            Assert.Contains("<option value=\"Sharjah\"", html, StringComparison.Ordinal);
            Assert.Contains("<option value=\"Dubai\"", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TicketDetails_DoesNotOfferALocation_WhereItDoesNotApply()
    {
        var client = await ClientAsync(Roles.CsManager);

        _ticket = TicketJson(company: "Tiger Properties", applicable: false, department: CsId);   // not a Leasing ticket
        Assert.DoesNotContain("Set Leasing Location", await (await client.GetAsync("/Tickets/1")).Content.ReadAsStringAsync(), StringComparison.Ordinal);

        _ticket = TicketJson(status: "Closed", company: null);                                      // a closed ticket
        Assert.DoesNotContain("Set Leasing Location", await (await client.GetAsync("/Tickets/1")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TicketDetails_ConfirmingTheLocation_CallsTheApiWithTheTicketsVersion_AndTheCompanyIsReadOnly()
    {
        _ticket = TicketJson(company: null);
        var client = await ClientAsync(Roles.CsManager);

        var page = await (await client.GetAsync("/Tickets/1")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("name=\"Company\"", page, StringComparison.Ordinal);   // nothing to type a company into

        var (status, _) = await PostAsync(client, "/Tickets/1?handler=SetLeasingLocation", new()
        {
            ["LeasingLocationForm.LeasingLocation"] = "Sharjah", ["LeasingLocationForm.RowVersionBase64"] = "AQIDBAUGBwg="
        });

        Assert.Equal(HttpStatusCode.Redirect, status);
        var call = Assert.Single(Posts, p => p.Path == "api/tickets/1/leasing-location");
        Assert.Contains("\"leasingLocation\":\"Sharjah\"", call.Body, StringComparison.Ordinal);
        Assert.Contains("\"rowVersion\":\"AQIDBAUGBwg=\"", call.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TicketDetails_ConfirmingWithoutALocation_IsRefusedBeforeTheApi()
    {
        _ticket = TicketJson(company: null);
        var client = await ClientAsync(Roles.CsManager);

        var (_, html) = await PostAsync(client, "/Tickets/1?handler=SetLeasingLocation", new()
        {
            ["LeasingLocationForm.LeasingLocation"] = "", ["LeasingLocationForm.RowVersionBase64"] = "AQIDBAUGBwg="
        });

        Assert.Contains("Choose a Leasing Location (Sharjah or Dubai).", html, StringComparison.Ordinal);
        Assert.DoesNotContain(Posts, p => p.Path == "api/tickets/1/leasing-location");
    }

    [Fact]
    public async Task Reclassify_OffersTheLeasingLocation_WhenTheTicketHasNoCompany_AndSendsIt()
    {
        _ticket = TicketJson(company: null, categoryId: null);   // unclassified: the Classify form is offered
        var client = await ClientAsync(Roles.CsAgent);

        var page = await (await client.GetAsync("/Tickets/1")).Content.ReadAsStringAsync();
        Assert.Contains("name=\"Classify.LeasingLocation\"", page, StringComparison.Ordinal);

        await PostAsync(client, "/Tickets/1?handler=Classify", new()
        {
            ["Classify.CategoryId"] = "7", ["Classify.PriorityId"] = "3", ["Classify.RequestTypeId"] = "0", ["Classify.RequestTypeAlreadySet"] = "false",
            ["Classify.RowVersionBase64"] = "AQIDBAUGBwg=", ["Classify.LeasingLocation"] = "Dubai"
        });
        var call = Assert.Single(Posts, p => p.Path == "api/tickets/1/classification");
        Assert.Contains("\"leasingLocation\":\"Dubai\"", call.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reclassify_DoesNotOfferTheLocation_OnceTheTicketHasACompany()
    {
        _ticket = TicketJson(company: "Sabeel", location: "Sharjah", categoryId: null);
        var client = await ClientAsync(Roles.CsAgent);

        var page = await (await client.GetAsync("/Tickets/1")).Content.ReadAsStringAsync();

        Assert.DoesNotContain("name=\"Classify.LeasingLocation\"", page, StringComparison.Ordinal);
        Assert.Contains("Company: Sabeel (Sharjah)", page, StringComparison.Ordinal);
    }

    private sealed class AuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers.TryGetValue("X-Test-Role", out var header) ? header.ToString() : Roles.CsAgent;
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, ViewerId.ToString()), new Claim(ClaimTypes.Name, "Test Viewer"), new Claim(ClaimTypes.Role, role)
            ], "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class Api : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            HttpResponseMessage Ok(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(body, options: Json) };

            if (request.Method == HttpMethod.Post)
            {
                Posts.Add((path, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
                return path == "api/tickets"
                    ? Ok(new { ticketId = 9, ticketNumber = "TG-LCS-20260101-0009" }, HttpStatusCode.Created)
                    : Ok(_ticket);
            }

            return path switch
            {
                "api/users/me" => Ok(new CurrentUserResponseDto(ViewerId, "Test Viewer", [Roles.CsAgent], [], true, null, [], [])),
                "api/departments" => Ok(new[] { new DepartmentDto(CsId, "Customer Service", "CS"), new DepartmentDto(LcsId, "Leasing Customer Services", "LCS") }),
                "api/categories" => Ok(new[]
                {
                    new { categoryId = 7, name = "Viewing", departmentId = LcsId, departmentName = "Leasing Customer Services" },
                    new { categoryId = 8, name = "Complaint", departmentId = CsId, departmentName = "Customer Service" }
                }),
                "api/request-types" => Ok(Array.Empty<object>()),
                "api/tickets/1" => Ok(_ticket),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }
    }
}
