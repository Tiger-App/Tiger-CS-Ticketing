using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TigerCS.Application.Modules.CrmMessages.Abstractions;
using TigerCS.Application.Modules.CustomerVerification.CrmIntegration;
using TigerCS.Application.Modules.CustomerVerification.Dto;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Integrations.Modules.CrmIntegration;
using TigerCS.Tests.CustomerVerification.Fakes;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.CrmMessages;

/// <summary>
/// The Customer Details Messages History tab through the real API host: the messages routes, the real CRM message gateway over
/// an in-process stub of Tiger CRM that records every request, so what the agent is told can be compared with what was
/// actually asked of CRM (customer id, filters, page, credential) and with what CRM answered.
///
/// <para>
/// CRM here answers the verified contract (<c>GET GetCustomerMessages?customerID&amp;page&amp;pageSize</c> → <c>StatusCode / TotalCount / Data</c>);
/// customer 296050 has 4025 messages, as observed on the real CRM.
/// </para>
/// </summary>
public sealed class CustomerMessagesEndpointTests : IDisposable
{
    private const string CrmBase = "https://crm.uat.example.test:8014/";
    private const string SecretKey = "uat-like-secret";
    private const string Phone = "+971501234567";
    private const string Key = "crm:296050";

    private sealed class StubCrm
    {
        public List<(HttpMethod Method, string Url, string? Secret, string? Body)> Requests { get; } = [];
        public HttpStatusCode ListStatus { get; set; } = HttpStatusCode.OK;

        /// <summary>When set, the body CRM answers a 200 with (to simulate a broken envelope).</summary>
        public string? RawBody { get; set; }

        public int TotalFor296050 { get; set; } = 4025;

        public IEnumerable<(HttpMethod Method, string Url, string? Secret, string? Body)> ListCalls =>
            Requests.Where(r => r.Url.Contains("GetCustomerMessages", StringComparison.Ordinal));

        private static readonly DateTime Start = new(2026, 10, 1, 10, 0, 0);

        /// <summary>CRM's order: newest first. Message ids count down from <paramref name="total"/>.</summary>
        private static object Row(int id, int total) => new
        {
            ID = 1304990000L + id,
            ToAddress = id % 2 == 0 ? Phone : "ahmed.ali@example.test",
            Type = id % 2 == 0 ? "SMS" : "Email",
            Subject = id % 2 == 0 ? "" : $"Subject {id}",
            Message = id % 2 == 0 ? $"<b>Hello</b> {id}" : "Open it to see the email content",
            Status = id % 5 == 0 ? "Failed" : "Sent",
            SentDate = Start.AddMinutes(total - id).ToString("yyyy-MM-dd HH:mm:ss"),
            ErrorMessage = id % 5 == 0 ? "Mailbox full" : ""
        };

        public HttpMessageHandler Handler => new StubHttpMessageHandler(async (request, _) =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.TryGetValues("X-SECRET-KEY", out var v) ? v.Single() : null, body));
            var path = request.RequestUri!.AbsolutePath;

            if (path.EndsWith("/TicketingSystem/GetBuyerByPhone", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, Buyer());
            }

            if (ListStatus != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(ListStatus);
            }

            if (RawBody is not null)
            {
                return Json(HttpStatusCode.OK, RawBody);
            }

            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var customerId = int.Parse(query["customerID"]!);
            var page = int.Parse(query["page"]!);
            var size = int.Parse(query["pageSize"]!);
            var total = customerId == 296050 ? TotalFor296050 : 1;
            var data = Enumerable.Range((page - 1) * size, Math.Max(0, Math.Min(size, total - (page - 1) * size)))
                .Select(i => Row(total - i, total)).ToArray();
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { StatusCode = 200, StatusMessage = "Success", TotalCount = total, Page = page, PageSize = size, Data = data }));
        });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string Buyer() => JsonSerializer.Serialize(new
    {
        success = true, found = true, message = "Buyer found successfully.",
        buyers = new[]
        {
            new
            {
                customer = new { customerId = 296050, fullNameEnglish = "Ahmed Ali", fullNameArabic = (string?)null, mobileNumber = Phone, email = "ahmed.ali@example.test" },
                units = new[]
                {
                    new { leadId = 12345, leadStatus = 8, leadStatusName = "Sold", unitId = 1101, unitNumber = "1205", unitStatus = 3, unitType = 2, floorNumber = 12, projectId = 79, projectName = "Tiger Sky Tower", projectArabicName = (string?)null, customerType = 1, customerTypeName = "Buyer" }
                }
            }
        }
    });

    private readonly StubCrm _crm = new();
    private readonly TigerCsApiFactory _factory;

    public CustomerMessagesEndpointTests()
    {
        _factory = new TigerCsApiFactory
        {
            ExtraConfiguration = { ["Crm:BaseUrl"] = CrmBase, ["Crm:SecretKey"] = SecretKey },
            ExtraServices = services =>
            {
                services.RemoveAll<ICrmBuyerLookupGateway>();
                services.AddHttpClient<ICrmBuyerLookupGateway, CrmBuyerHttpGateway>(c => c.BaseAddress = new Uri(CrmBase))
                    .ConfigurePrimaryHttpMessageHandler(() => _crm.Handler);
                services.AddHttpClient<CrmCustomerMessageHttpGateway>(c => c.BaseAddress = new Uri(CrmBase))
                    .ConfigurePrimaryHttpMessageHandler(() => _crm.Handler);
                services.RemoveAll<ICrmCustomerMessageGateway>();
                services.AddScoped<ICrmCustomerMessageGateway>(sp => sp.GetRequiredService<CrmCustomerMessageHttpGateway>());
            }
        };
    }

    public void Dispose() => _factory.Dispose();

    private async Task<HttpClient> ClientAsync(string role = Roles.SystemAdministrator)
    {
        var (username, password, _) = await _factory.SeedEmployeeAsync(role);
        var client = _factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password));
        login.EnsureSuccessStatusCode();
        var body = await login.Content.ReadFromJsonAsync<LoginResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body!.AccessToken);
        return client;
    }

    /// <summary>A ticket for the CRM customer 9001 — the Customers directory then has <c>crm:9001</c>.</summary>
    private async Task CreateCrmCustomerTicketAsync(HttpClient client, HttpClient? assignedTo = null)
    {
        await _factory.SeedPrioritiesAsync();
        var departmentId = await _factory.CreateDepartmentAsync("Msgs " + Guid.NewGuid(), Guid.NewGuid().ToString("N")[..8]);
        var categoryId = await _factory.CreateCategoryAsync("Messages", departmentId);
        var intake = await (await client.PostAsJsonAsync(
            "/api/intake-records", new CreateIntakeRecordRequestDto("Phone", Phone, departmentId, false, null, null)))
            .Content.ReadFromJsonAsync<IntakeRecordResponseDto>();
        var buyers = await (await client.GetAsync($"/api/crm/buyers?phoneNumber={Uri.EscapeDataString(Phone)}"))
            .Content.ReadFromJsonAsync<List<CrmBuyerMatchDto>>();
        var buyer = Assert.Single(buyers!);
        var unit = buyer.Units[0];
        var created = await client.PostAsJsonAsync(
            "/api/tickets",
            new CreateTicketRequestDto(
                intake!.IntakeRecordId, null, null, categoryId, (byte)PriorityLevel.High, "Did I get the message?",
                CrmBuyerCustomerId: buyer.Customer.CustomerId, CrmBuyerLeadId: unit.LeadId, CrmBuyerUnitId: unit.UnitId,
                CrmBuyerProjectId: unit.ProjectId, CrmBuyerCustomerName: buyer.Customer.FullNameEnglish,
                CrmBuyerProjectName: unit.ProjectName, CrmBuyerUnitNumber: unit.UnitNumber));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        if (assignedTo is not null)
        {
            var ticket = await created.Content.ReadFromJsonAsync<TicketResponseDto>();
            await _factory.AssignOwnerAsync(ticket!.TicketId, TigerCsApiFactory.UserIdOf(assignedTo));
        }
    }

    private async Task<HttpClient> ReadyClientAsync()
    {
        var client = await ClientAsync();
        await CreateCrmCustomerTicketAsync(client);
        _crm.Requests.Clear();
        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static long[] Ids(JsonElement list) => list.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("messageId").GetString()!)).ToArray();

    // ---------------------------------------------------------------- the list

    [Fact]
    public async Task List_IsAGetWithQueryParametersAndTheServerSideCredential_NoBody()
    {
        var client = await ReadyClientAsync();

        var response = await client.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(_crm.ListCalls);
        Assert.Equal(HttpMethod.Get, call.Method);
        Assert.Equal("/TicketingSystem/GetCustomerMessages", new Uri(call.Url).AbsolutePath);
        Assert.Equal("?customerID=296050&page=1&pageSize=25", new Uri(call.Url).Query);
        Assert.Equal(SecretKey, call.Secret);
        Assert.True(string.IsNullOrEmpty(call.Body));
    }

    [Fact]
    public async Task Customer296050_ReportsTheTotalCountTheRealCrmReturned()
    {
        var client = await ReadyClientAsync();

        var list = await JsonAsync(await client.GetAsync($"/api/customers/{Key}/messages?pageSize=5"));

        Assert.Equal("Ready", list.GetProperty("status").GetString());
        Assert.Equal(4025, list.GetProperty("totalCount").GetInt32());
        Assert.Equal(805, list.GetProperty("totalPages").GetInt32());
        Assert.Equal(5, list.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task List_MapsEveryCrmFieldToWhatTheTabShows_AndKeepsCrmsOrder()
    {
        var client = await ReadyClientAsync();

        var list = await JsonAsync(await client.GetAsync($"/api/customers/{Key}/messages?pageSize=6"));

        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(new long[] { 1304994025, 1304994024, 1304994023, 1304994022, 1304994021, 1304994020 },
            items.Select(i => long.Parse(i.GetProperty("messageId").GetString()!)));
        var email = items[0]; // id 4025 → odd → Email; a multiple of 5 → Failed
        Assert.Equal("Email", email.GetProperty("type").GetString());
        Assert.Equal("ahmed.ali@example.test", email.GetProperty("toAddress").GetString());
        Assert.Equal("Subject 4025", email.GetProperty("subject").GetString());
        Assert.Equal("Open it to see the email content", email.GetProperty("message").GetString());
        Assert.Equal("Failed", email.GetProperty("status").GetString());
        Assert.Equal("Mailbox full", email.GetProperty("errorMessage").GetString());
        var sms = items[1]; // id 4024 → SMS, sent, no subject, no error
        Assert.Equal("Sent", sms.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, sms.GetProperty("errorMessage").ValueKind); // CRM's "" is no error
        Assert.Equal(JsonValueKind.Null, sms.GetProperty("subject").ValueKind);
        Assert.StartsWith("2026-10-01T10:00:00", email.GetProperty("sentDate").GetString(), StringComparison.Ordinal);
        var failed = items[5]; // id 4020 → even, multiple of 5 → failed SMS
        Assert.Equal("SMS", failed.GetProperty("type").GetString());
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("Mailbox full", failed.GetProperty("errorMessage").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("subject").ValueKind);
        Assert.Equal("Hello 4020", failed.GetProperty("message").GetString()); // markup removed from the preview
        Assert.False(failed.TryGetProperty("hasContent", out _)); // no content action exists
    }

    [Fact]
    public async Task List_PagesServerSide_AskingCrmForExactlyThatPage()
    {
        var client = await ReadyClientAsync();

        var second = await JsonAsync(await client.GetAsync($"/api/customers/{Key}/messages?page=3&pageSize=10"));

        Assert.Equal(3, second.GetProperty("page").GetInt32());
        Assert.Equal(10, second.GetProperty("items").GetArrayLength());
        Assert.Equal(1304994005L, long.Parse(second.GetProperty("items")[0].GetProperty("messageId").GetString()!));
        Assert.Equal("?customerID=296050&page=3&pageSize=10", new Uri(Assert.Single(_crm.ListCalls).Url).Query);
    }

    [Fact]
    public async Task List_ClampsAnOversizedPage()
    {
        var client = await ReadyClientAsync();

        await client.GetAsync($"/api/customers/{Key}/messages?pageSize=100000");

        Assert.EndsWith("&pageSize=100", new Uri(Assert.Single(_crm.ListCalls).Url).Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_DoesNotForwardFiltersCrmDoesNotSupport()
    {
        var client = await ReadyClientAsync();

        await client.GetAsync($"/api/customers/{Key}/messages?type=SMS&status=Failed&from=2026-10-01&to=2026-10-31");

        var query = new Uri(Assert.Single(_crm.ListCalls).Url).Query;
        Assert.DoesNotContain("type", query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("status", query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("from", query, StringComparison.OrdinalIgnoreCase);
    }

    // ---- empty versus error: an empty history needs a valid successful answer with zero records

    [Fact]
    public async Task List_AValidSuccessfulAnswerWithZeroMessages_IsAnEmptyHistory()
    {
        var client = await ReadyClientAsync();
        _crm.TotalFor296050 = 0;

        var response = await client.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await JsonAsync(response);
        Assert.Equal("Ready", list.GetProperty("status").GetString());
        Assert.Equal(0, list.GetProperty("totalCount").GetInt32());
        Assert.Empty(list.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task List_AMissingCrmRoute_404_IsAnIntegrationError_NeverAnEmptyHistory()
    {
        var client = await ReadyClientAsync();
        _crm.ListStatus = HttpStatusCode.NotFound;

        var response = await client.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("CRM_ENDPOINT_NOT_FOUND", (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, "MESSAGE_SOURCE_UNAVAILABLE")]
    [InlineData(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable, "MESSAGE_SOURCE_UNAVAILABLE")]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway, "CRM_AUTHENTICATION_FAILED")]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.BadGateway, "CRM_ACCESS_DENIED")]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.BadGateway, "CRM_REQUEST_REJECTED")]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.BadGateway, "CRM_ENDPOINT_NOT_FOUND")]
    public async Task List_WhenCrmFails_IsAnErrorWithItsOwnCode_NeverAnEmptyList(HttpStatusCode crm, HttpStatusCode expected, string code)
    {
        var client = await ReadyClientAsync();
        _crm.ListStatus = crm;

        var response = await client.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(code, (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("""{"StatusCode":404,"StatusMessage":"Not found","TotalCount":0,"Page":1,"PageSize":25,"Data":[]}""")]
    [InlineData("""{"StatusCode":200,"StatusMessage":"Success","Page":1,"PageSize":25,"Data":[]}""")]
    [InlineData("""{"StatusCode":200,"StatusMessage":"Success","TotalCount":0,"Page":1,"PageSize":25}""")]
    [InlineData("""{"TotalCount":0,"Page":1,"PageSize":25,"Data":[]}""")]
    [InlineData("""[]""")]
    [InlineData("""{"StatusCode":200,"TotalCount":1,"Page":1,"PageSize":25,"Data":[{"ID":1,"Type":"Email","SentDate":"10/10/2026"}]}""")]
    [InlineData("""{"StatusCode":200,"TotalCount":1,"Page":1,"PageSize":25,"Data":[{"Type":"Email"}]}""")]
    public async Task List_ABodyThatIsNotTheContract_IsAnInvalidResponse_NeverAnEmptyHistory(string body)
    {
        var client = await ReadyClientAsync();
        _crm.RawBody = body;

        var response = await client.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("CRM_INVALID_RESPONSE", (await JsonAsync(response)).GetProperty("code").GetString());
    }

    // ---------------------------------------------------------------- access

    [Fact]
    public async Task ACustomerTheAgentCannotSee_IsNotFound_AndCrmIsNeverAsked()
    {
        var admin = await ClientAsync();
        await CreateCrmCustomerTicketAsync(admin);
        // A CS Agent sees a customer only through a ticket currently assigned to them.
        var agent = await ClientAsync(Roles.CsAgent);
        _crm.Requests.Clear();

        var list = await agent.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        Assert.Empty(_crm.ListCalls);
    }

    [Fact]
    public async Task AnAgentWhoseTicketItIs_CanReadTheHistory()
    {
        var admin = await ClientAsync();
        var agent = await ClientAsync(Roles.CsAgent);
        await CreateCrmCustomerTicketAsync(admin, assignedTo: agent);

        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"/api/customers/{Key}/messages")).StatusCode);
    }

    [Fact]
    public async Task ACustomerThatDoesNotExist_Is404_AndCrmIsNotAsked()
    {
        var client = await ReadyClientAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/customers/crm:424242/messages")).StatusCode);
        Assert.Empty(_crm.ListCalls);
    }

    [Fact]
    public async Task Unauthenticated_IsRefused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync($"/api/customers/{Key}/messages")).StatusCode);
    }

    [Fact]
    public async Task SystemAdministrator_IsAuthorizedOnTheMessagesRoute_ThroughTheOverride()
    {
        var admin = await ReadyClientAsync();

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/customers/{Key}/messages")).StatusCode);
    }

    [Fact]
    public async Task ThereIsNoMessageContentRoute_UntilCrmsContentEndpointIsVerified()
    {
        var client = await ReadyClientAsync();

        var response = await client.GetAsync($"/api/customers/{Key}/messages/1304994025/content");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(_crm.Requests, r => r.Url.Contains("Content", StringComparison.Ordinal));
    }
}
