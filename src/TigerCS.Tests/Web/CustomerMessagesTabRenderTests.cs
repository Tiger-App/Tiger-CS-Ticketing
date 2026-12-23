// TigerCS.Web is referenced under an alias — see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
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
using TigerCS.Application.Modules.CrmMessages.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;

namespace TigerCS.Tests.Web;

/// <summary>
/// The Customer Profile's Messages History tab through the real Razor pipeline against a fake TigerCS.Api: nothing asked of
/// CRM while the page loads, the compact table with every column, filters and pager, the empty state versus "CRM is down",
/// and the sandboxed content page for an email body.
/// </summary>
public sealed class CustomerMessagesTabRenderTests : IDisposable
{
    private static readonly Guid ViewerId = Guid.NewGuid();
    private static readonly DateTime Now = DateTime.UtcNow;
    private readonly FakeApi _api = new();
    private readonly WebApplicationFactory<TigerCsWeb::Program> _factory;

    public CustomerMessagesTabRenderTests()
    {
        _factory = new WebApplicationFactory<TigerCsWeb::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _api));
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

    private static async Task<string> Ok(HttpResponseMessage response)
    {
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}\n{html[..Math.Min(html.Length, 2000)]}");
        return html;
    }

    [Fact]
    public async Task TheProfile_HasAMessagesHistoryTab_ThatAsksCrmNothingUntilItIsOpened()
    {
        var html = await Ok(await Client().GetAsync("/Customers/crm:9001"));

        Assert.Contains("for=\"tab-messages\">Messages History</label>", html, StringComparison.Ordinal);
        Assert.Contains("data-messages-src=\"/Customers/crm%3A9001?handler=MessagesPanel\"", html, StringComparison.Ordinal);
        Assert.Contains("data-messages-state=\"Deferred\"", html, StringComparison.Ordinal);
        Assert.Contains("Loading messages…", html, StringComparison.Ordinal);
        Assert.DoesNotContain(_api.Requests, r => r.Contains("/messages", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheFragment_ShowsEveryColumn_InOneCompactTable_WithNoFiltersAndNoViewAction()
    {
        var html = await Ok(await Client().GetAsync("/Customers/crm%3A9001?handler=MessagesPanel"));

        Assert.Contains("data-messages-state=\"Loaded\"", html, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(html, "<table"));
        Assert.Contains("data-table--compact", html, StringComparison.Ordinal);
        foreach (var heading in new[] { "Sent Date", "Type", "To Address", "Subject", "Message", "Status", "Error Message" })
        {
            Assert.Contains($"<th scope=\"col\">{heading}</th>", html, StringComparison.Ordinal);
        }

        Assert.Contains("02 Nov 2026 08:00", html, StringComparison.Ordinal);
        Assert.Contains("ahmed.ali@example.test", html, StringComparison.Ordinal);
        Assert.Contains("Your Tiger contract", html, StringComparison.Ordinal);
        Assert.Contains("Mailbox full", html, StringComparison.Ordinal);
        Assert.Contains("messages-status--failed", html, StringComparison.Ordinal);
        Assert.Contains("WhatsApp", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf("data-message-row=\"3\"", StringComparison.Ordinal) < html.IndexOf("data-message-row=\"1\"", StringComparison.Ordinal));
        // CRM supports paging only: no filter controls (they would be misleading), and no unverified content action.
        Assert.DoesNotContain("messages-filters", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"mtype\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"mstatus\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-message-open", html, StringComparison.Ordinal);
        Assert.DoesNotContain("MessageContent", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheFragment_AsksTheApiForTheChosenPage_AndNothingElse()
    {
        _api.Total = 60;
        var html = await Ok(await Client().GetAsync("/Customers/crm%3A9001?handler=MessagesPanel&mpage=2&mtype=SMS&mstatus=Failed"));

        var request = Assert.Single(_api.Requests, r => r.Contains("/messages", StringComparison.Ordinal));
        var query = HttpUtility.ParseQueryString(new Uri("http://x" + request).Query);
        Assert.Equal("2", query["page"]);
        Assert.Null(query["type"]);
        Assert.Null(query["status"]);
        Assert.Contains("60 messages · Page 2 of 3", html, StringComparison.Ordinal);
        Assert.Contains("?tab=messages#messages\"", html, StringComparison.Ordinal);            // Newer = page 1
        Assert.Contains("?tab=messages&amp;mpage=3#messages\"", html, StringComparison.Ordinal); // Older = page 3
    }

    [Fact]
    public async Task TheNoJavaScriptPath_RendersTheRequestedPageServerSide()
    {
        _api.Total = 60;
        var html = await Ok(await Client().GetAsync("/Customers/crm:9001?tab=messages&mpage=2"));

        Assert.Contains("id=\"tab-messages\" class=\"tab-input\" checked", html, StringComparison.Ordinal);
        Assert.Contains("data-messages-state=\"Loaded\"", html, StringComparison.Ordinal);
        Assert.Contains("Page 2 of 3", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AValidSuccessfulAnswerWithZeroMessages_SaysTheHistoryIsEmpty()
    {
        _api.Total = 0;

        var html = await Ok(await Client().GetAsync("/Customers/crm%3A9001?handler=MessagesPanel"));

        Assert.Contains("CRM has not sent this customer any messages.", html, StringComparison.Ordinal);
        Assert.Contains("data-messages-empty", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<table", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Unavailable")]
    [InlineData(HttpStatusCode.BadGateway, "Rejected")]
    public async Task WhenCrmCannotAnswer_IncludingAMissingRoute_TheTabSaysSo_WithRetry_AndNeverShowsAnEmptyHistory(HttpStatusCode failure, string state)
    {
        _api.ListFailure = (failure, "CRM does not serve the message history route (404). This is an integration error, not an empty history.");

        var html = await Ok(await Client().GetAsync("/Customers/crm%3A9001?handler=MessagesPanel"));

        Assert.Contains($"data-messages-state=\"{state}\"", html, StringComparison.Ordinal);
        Assert.Contains("data-messages-error", html, StringComparison.Ordinal);
        Assert.Contains("could not be retrieved from CRM", html, StringComparison.Ordinal);
        Assert.Contains("data-messages-retry", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-messages-empty", html, StringComparison.Ordinal);
        Assert.DoesNotContain("CRM has not sent this customer any messages", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<table", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACustomerNotInCrm_ExplainsWhy()
    {
        _api.Status = "NotCrmCustomer";

        var html = await Ok(await Client().GetAsync("/Customers/crm%3A9001?handler=MessagesPanel"));

        Assert.Contains("data-messages-not-crm", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMessageContentHandlerNoLongerExists()
    {
        var response = await Client().GetAsync("/Customers/crm%3A9001?handler=MessageContent&message=1");

        // An unknown handler falls through to the customer page itself: it is not a content page and never reaches the Api.
        Assert.DoesNotContain(_api.Requests, r => r.Contains("/content", StringComparison.Ordinal));
        Assert.DoesNotContain("sandbox;", string.Join(';', response.Headers.TryGetValues("Content-Security-Policy", out var v) ? v : []), StringComparison.Ordinal);
    }

    private sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, ViewerId.ToString()),
                new Claim(ClaimTypes.Name, "Test Supervisor"),
                new Claim(ClaimTypes.Role, Roles.CsSupervisor),
            ], "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string Status { get; set; } = "Ready";
        public int Total { get; set; } = 3;
        public (HttpStatusCode Status, string Detail)? ListFailure { get; set; }

        private static readonly CustomerDirectoryProfileDto Profile = new(
            "crm:9001", "Crm", "Test Buyer", ["+971500000900"], [], "Crm", 9001, null, null, 0, 1, Now.AddDays(-30), Now.AddDays(-1), 6, [], [], []);

        private CustomerMessagesDto Listing(int page)
        {
            if (Status != "Ready")
            {
                return new CustomerMessagesDto(Status, "Message history is held in Tiger CRM, so it is available only for customers identified in CRM.", [], 0, 1, 25, 1);
            }

            var items = Total == 0
                ? []
                : new List<CustomerMessageDto>
                {
                    new("3", new DateTime(2026, 11, 20, 9, 30, 0), "WhatsApp", "+971501234567", null, "Your payment reminder", "Failed", "Mailbox full"),
                    new("2", new DateTime(2026, 11, 12, 14, 5, 0), "SMS", "+971501234567", null, "Your receipt is ready.", "Delivered", null),
                    new("1", new DateTime(2026, 11, 2, 8, 0, 0), "Email", "ahmed.ali@example.test", "Your Tiger contract", "Dear customer", "Sent", null)
                };
            return new CustomerMessagesDto(
                "Ready", null, items, Total, page, 25, Math.Max(1, (int)Math.Ceiling(Total / 25.0)));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

            if (path == "/api/customers/profile/crm:9001")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, Profile));
            }

            if (path.EndsWith("/messages", StringComparison.Ordinal))
            {
                if (ListFailure is { } listFailure)
                {
                    return Task.FromResult(Problem(listFailure.Status, "X", listFailure.Detail));
                }

                return Task.FromResult(Json(HttpStatusCode.OK, Listing(int.TryParse(query["page"], out var page) ? page : 1)));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = JsonContent.Create(body, body.GetType(), options: new JsonSerializerOptions(JsonSerializerDefaults.Web)) };

        private static HttpResponseMessage Problem(HttpStatusCode status, string code, string detail) =>
            new(status) { Content = JsonContent.Create(new { type = $"https://tigercs.internal/problems/{code.ToLowerInvariant()}", title = code, detail, code }) };
    }
}
