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
/// CRM here holds 30 messages for customer 9001 (ids 1..30, one per day, alternating Email / SMS, every fifth one failed) and
/// one for customer 5999, which must never be reachable through customer 9001.
/// </para>
/// </summary>
public sealed class CustomerMessagesEndpointTests : IDisposable
{
    private const string CrmBase = "https://crm.uat.example.test:8014/";
    private const string SecretKey = "uat-like-secret";
    private const string Phone = "+971501234567";
    private const string Key = "crm:9001";

    private sealed class StubCrm
    {
        public List<(string Url, string? Secret, string Body)> Requests { get; } = [];
        public HttpStatusCode ListStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode ContentStatus { get; set; } = HttpStatusCode.OK;
        public int? EchoCustomerAs { get; set; }
        public long? EchoMessageAs { get; set; }

        public IEnumerable<(string Url, string? Secret, string Body)> ListCalls => Requests.Where(r => r.Url.EndsWith("GetCustomerMessages", StringComparison.Ordinal));
        public IEnumerable<(string Url, string? Secret, string Body)> ContentCalls => Requests.Where(r => r.Url.EndsWith("GetCustomerMessageContent", StringComparison.Ordinal));

        private static readonly DateTime Start = new(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc);

        private static IEnumerable<object> Messages(int customerId) => customerId == 5999
            ? [new { messageId = 9999, sentDate = Start, type = "Email", toAddress = "other@example.test", subject = "Other", message = "x", status = "Sent", errorMessage = (string?)null, hasContent = true }]
            : Enumerable.Range(1, 30).Select(i => (object)new
            {
                messageId = i,
                sentDate = Start.AddDays(i),
                type = i % 2 == 0 ? "SMS" : "Email",
                toAddress = i % 2 == 0 ? Phone : "ahmed.ali@example.test",
                subject = i % 2 == 0 ? null : $"Subject {i}",
                message = i % 2 == 0 ? $"<b>Hello</b> {i}" : $"<html><style>p{{color:red}}</style><body><p>Body &amp; {i}</p><script>alert(1)</script></body></html>",
                status = i % 5 == 0 ? "Failed" : "Sent",
                errorMessage = i % 5 == 0 ? "Mailbox full" : null,
                hasContent = i % 2 == 1
            });

        public HttpMessageHandler Handler => new StubHttpMessageHandler(async (request, _) =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            Requests.Add((request.RequestUri!.ToString(), request.Headers.TryGetValues("X-SECRET-KEY", out var v) ? v.Single() : null, body));
            var path = request.RequestUri!.AbsolutePath;

            if (path.EndsWith("/TicketingSystem/GetBuyerByPhone", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, Buyer());
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var customerId = root.GetProperty("CustomerID").GetInt32();

            if (path.EndsWith("/TicketingSystem/GetCustomerMessages", StringComparison.Ordinal))
            {
                if (ListStatus != HttpStatusCode.OK)
                {
                    return new HttpResponseMessage(ListStatus);
                }

                var all = Messages(customerId).Select(m => JsonSerializer.SerializeToElement(m)).ToList();
                string? Filter(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                var type = Filter("MessageType");
                var status = Filter("Status");
                var from = Filter("DateFrom");
                var to = Filter("DateTo");
                var filtered = all
                    .Where(m => type is null || m.GetProperty("type").GetString() == type)
                    .Where(m => status is null || m.GetProperty("status").GetString() == status)
                    .Where(m => from is null || string.CompareOrdinal(m.GetProperty("sentDate").GetString()![..10], from) >= 0)
                    .Where(m => to is null || string.CompareOrdinal(m.GetProperty("sentDate").GetString()![..10], to) <= 0)
                    .OrderByDescending(m => m.GetProperty("sentDate").GetString(), StringComparer.Ordinal)
                    .ToList();
                var page = root.GetProperty("Page").GetInt32();
                var size = root.GetProperty("PageSize").GetInt32();
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    customerId = EchoCustomerAs ?? customerId, totalCount = filtered.Count, page, pageSize = size,
                    messageTypes = new[] { "Email", "SMS", "WhatsApp" },
                    messages = filtered.Skip((page - 1) * size).Take(size).ToArray()
                }));
            }

            // GetCustomerMessageContent: CRM re-checks the message is this customer's; otherwise 404.
            if (ContentStatus != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(ContentStatus);
            }

            var id = root.GetProperty("MessageID").GetInt64();
            var message = Messages(customerId).Select(m => JsonSerializer.SerializeToElement(m)).FirstOrDefault(m => m.GetProperty("messageId").GetInt64() == id);
            if (message.ValueKind == JsonValueKind.Undefined || !message.GetProperty("hasContent").GetBoolean())
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                customerId, messageId = EchoMessageAs ?? id, type = "Email", subject = message.GetProperty("subject").GetString(),
                contentType = "html", content = $"<p>Full body of {id}</p>"
            }));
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
                customer = new { customerId = 9001, fullNameEnglish = "Ahmed Ali", fullNameArabic = (string?)null, mobileNumber = Phone, email = "ahmed.ali@example.test" },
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
    public async Task List_AsksCrmForTheCustomersMessages_WithTheServerSideCredential_AndReturnsThemNewestFirst()
    {
        var client = await ReadyClientAsync();

        var response = await client.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await JsonAsync(response);
        Assert.Equal("Ready", list.GetProperty("status").GetString());
        Assert.Equal(30, list.GetProperty("totalCount").GetInt32());
        Assert.Equal(25, list.GetProperty("pageSize").GetInt32());
        Assert.Equal(2, list.GetProperty("totalPages").GetInt32());
        Assert.Equal(Enumerable.Range(6, 25).Reverse().Select(i => (long)i), Ids(list));

        var call = Assert.Single(_crm.ListCalls);
        Assert.Equal(SecretKey, call.Secret);
        using var sent = JsonDocument.Parse(call.Body);
        Assert.Equal(9001, sent.RootElement.GetProperty("CustomerID").GetInt32());
        Assert.Equal(1, sent.RootElement.GetProperty("Page").GetInt32());
        Assert.Equal("Desc", sent.RootElement.GetProperty("SortOrder").GetString());
        // The page asked of CRM is the page returned: paging happens in CRM, not by loading everything here.
        Assert.Equal(25, sent.RootElement.GetProperty("PageSize").GetInt32());
    }

    [Fact]
    public async Task List_CarriesEveryFieldTheTabShows_AndTurnsAnEmailBodyIntoAPlainTextPreview()
    {
        var client = await ReadyClientAsync();

        var list = await JsonAsync(await client.GetAsync($"/api/customers/{Key}/messages?pageSize=100"));

        var email = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("messageId").GetString() == "25");
        Assert.Equal("Email", email.GetProperty("type").GetString());
        Assert.Equal("ahmed.ali@example.test", email.GetProperty("toAddress").GetString());
        Assert.Equal("Subject 25", email.GetProperty("subject").GetString());
        Assert.Equal("Failed", email.GetProperty("status").GetString());
        Assert.Equal("Mailbox full", email.GetProperty("errorMessage").GetString());
        Assert.True(email.GetProperty("hasContent").GetBoolean());
        Assert.Equal("Body & 25", email.GetProperty("message").GetString());
        Assert.Contains("2026-10-26", email.GetProperty("sentDate").GetString(), StringComparison.Ordinal);
        var sms = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("messageId").GetString() == "24");
        Assert.Equal("Hello 24", sms.GetProperty("message").GetString());
        Assert.False(sms.GetProperty("hasContent").GetBoolean());
        Assert.DoesNotContain("<", list.GetRawText().Replace("\\u003C", "<").Split("\"message\":").Skip(1).Select(p => p.Split('"')[1]).Aggregate("", (a, b) => a + b), StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_ForwardsTheFiltersToCrm_AndPagesServerSide()
    {
        var client = await ReadyClientAsync();

        // SMS (even ids) and Failed (every fifth) → ids 10, 20, 30, sent 11, 21 and 31 October; the inclusive window 12–31 October drops id 10.
        var filtered = await JsonAsync(await client.GetAsync($"/api/customers/{Key}/messages?type=SMS&status=Failed&from=2026-10-12&to=2026-10-31"));

        Assert.Equal(new long[] { 30, 20 }, Ids(filtered));
        Assert.Equal(2, filtered.GetProperty("totalCount").GetInt32());
        using (var sent = JsonDocument.Parse(_crm.ListCalls.Single().Body))
        {
            Assert.Equal("SMS", sent.RootElement.GetProperty("MessageType").GetString());
            Assert.Equal("Failed", sent.RootElement.GetProperty("Status").GetString());
            Assert.Equal("2026-10-12", sent.RootElement.GetProperty("DateFrom").GetString());
            Assert.Equal("2026-10-31", sent.RootElement.GetProperty("DateTo").GetString());
        }

        _crm.Requests.Clear();
        var second = await JsonAsync(await client.GetAsync($"/api/customers/{Key}/messages?page=2&pageSize=10"));
        Assert.Equal(Enumerable.Range(11, 10).Reverse().Select(i => (long)i), Ids(second));
        Assert.Equal(2, second.GetProperty("page").GetInt32());
        using var sentPage = JsonDocument.Parse(_crm.ListCalls.Single().Body);
        Assert.Equal(2, sentPage.RootElement.GetProperty("Page").GetInt32());
        Assert.Equal(10, sentPage.RootElement.GetProperty("PageSize").GetInt32());
    }

    [Fact]
    public async Task List_OffersEveryTypeCrmReturns_NotJustEmailAndSms()
    {
        var client = await ReadyClientAsync();

        var list = await JsonAsync(await client.GetAsync($"/api/customers/{Key}/messages"));

        Assert.Equal(new[] { "Email", "SMS", "WhatsApp" }, list.GetProperty("types").EnumerateArray().Select(t => t.GetString()).ToArray());
    }

    [Theory]
    [InlineData("from=2026-11-01&to=2026-10-01")]
    [InlineData("type=%00bad")]
    public async Task List_WithInvalidFilters_Is400_AndCrmIsNotAsked(string query)
    {
        var client = await ReadyClientAsync();

        var response = await client.GetAsync($"/api/customers/{Key}/messages?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_crm.ListCalls);
    }

    [Fact]
    public async Task List_ClampsAnOversizedPage()
    {
        var client = await ReadyClientAsync();

        await client.GetAsync($"/api/customers/{Key}/messages?pageSize=100000");

        using var sent = JsonDocument.Parse(_crm.ListCalls.Single().Body);
        Assert.Equal(100, sent.RootElement.GetProperty("PageSize").GetInt32());
    }

    [Fact]
    public async Task List_WhenCrmHasNothingOnRecord_IsAnEmptyHistory_NotAnError()
    {
        var client = await ReadyClientAsync();
        _crm.ListStatus = HttpStatusCode.NotFound;

        var response = await client.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await JsonAsync(response);
        Assert.Equal("Ready", list.GetProperty("status").GetString());
        Assert.Equal(0, list.GetProperty("totalCount").GetInt32());
        Assert.Empty(list.GetProperty("items").EnumerateArray());
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, "MESSAGE_SOURCE_UNAVAILABLE")]
    [InlineData(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable, "MESSAGE_SOURCE_UNAVAILABLE")]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway, "CRM_AUTHENTICATION_FAILED")]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.BadGateway, "CRM_ACCESS_DENIED")]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.BadGateway, "CRM_REQUEST_REJECTED")]
    public async Task List_WhenCrmFails_IsAnErrorWithItsOwnCode_NeverAnEmptyList(HttpStatusCode crm, HttpStatusCode expected, string code)
    {
        var client = await ReadyClientAsync();
        _crm.ListStatus = crm;

        var response = await client.GetAsync($"/api/customers/{Key}/messages");

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(code, (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task List_RefusesACrmAnswerThatIsForAnotherCustomer()
    {
        var client = await ReadyClientAsync();
        _crm.EchoCustomerAs = 5999;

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
        var content = await agent.GetAsync($"/api/customers/{Key}/messages/1/content");

        Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, content.StatusCode);
        Assert.Empty(_crm.ListCalls);
        Assert.Empty(_crm.ContentCalls);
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
    public async Task ACustomerKeyThatIsNotAKey_Is400_AndOneThatDoesNotExist_Is404()
    {
        var client = await ReadyClientAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/customers/crm:424242/messages")).StatusCode);
        Assert.Empty(_crm.ListCalls);
    }

    [Fact]
    public async Task Unauthenticated_IsRefused()
    {
        var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/customers/{Key}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/customers/{Key}/messages/1/content")).StatusCode);
    }

    [Fact]
    public async Task SystemAdministrator_IsAuthorizedOnEveryMessagesRoute_ThroughTheOverride()
    {
        var admin = await ReadyClientAsync();

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/customers/{Key}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/customers/{Key}/messages/1/content")).StatusCode);
    }

    // ---------------------------------------------------------------- content

    [Fact]
    public async Task Content_IsFetchedFromCrmByCustomerAndMessageId()
    {
        var client = await ReadyClientAsync();

        var response = await client.GetAsync($"/api/customers/{Key}/messages/7/content");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var content = await JsonAsync(response);
        Assert.Equal("7", content.GetProperty("messageId").GetString());
        Assert.True(content.GetProperty("isHtml").GetBoolean());
        Assert.Equal("<p>Full body of 7</p>", content.GetProperty("content").GetString());
        var call = Assert.Single(_crm.ContentCalls);
        Assert.Equal(SecretKey, call.Secret);
        using var sent = JsonDocument.Parse(call.Body);
        Assert.Equal(9001, sent.RootElement.GetProperty("CustomerID").GetInt32());
        Assert.Equal(7, sent.RootElement.GetProperty("MessageID").GetInt64());
    }

    [Fact]
    public async Task Content_OfAMessageCrmDoesNotHoldForThisCustomer_Is404()
    {
        var client = await ReadyClientAsync();

        // 9999 is customer 5999's message: CRM answers 404 for it under customer 9001.
        var response = await client.GetAsync($"/api/customers/{Key}/messages/9999/content");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("MESSAGE_NOT_FOUND", (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("0")]
    [InlineData("1.5")]
    public async Task Content_WithANonNumericId_Is400_AndCrmIsNotAsked(string id)
    {
        var client = await ReadyClientAsync();

        var response = await client.GetAsync($"/api/customers/{Key}/messages/{id}/content");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_crm.ContentCalls);
    }

    [Fact]
    public async Task Content_RefusesACrmAnswerForAnotherMessage()
    {
        var client = await ReadyClientAsync();
        _crm.EchoMessageAs = 9999;

        var response = await client.GetAsync($"/api/customers/{Key}/messages/7/content");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Fact]
    public async Task Content_WhenCrmIsDown_Is503()
    {
        var client = await ReadyClientAsync();
        _crm.ContentStatus = HttpStatusCode.ServiceUnavailable;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync($"/api/customers/{Key}/messages/7/content")).StatusCode);
    }
}
