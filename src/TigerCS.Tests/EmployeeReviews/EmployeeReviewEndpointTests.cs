using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using TigerCS.Application.Modules.EmployeeReviews.Dto;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.EmployeeReviews;

/// <summary>The real Api host: anonymous tablet endpoints, administrator-only tablet management, and role-scoped reporting.</summary>
public sealed class EmployeeReviewEndpointTests : IClassFixture<TigerCsApiFactory>
{
    private const string Tablet = "/api/public/employee-reviews";
    private const string Devices = "/api/admin/employee-review-devices";
    private const string Header = "X-Device-Token";

    private readonly TigerCsApiFactory _factory;

    public EmployeeReviewEndpointTests(TigerCsApiFactory factory) => _factory = factory;

    private async Task<(HttpClient Client, Guid EmployeeId)> SignedInAsync(string role)
    {
        var (username, password, employeeId) = await _factory.SeedEmployeeAsync(role);
        var client = _factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password));
        login.EnsureSuccessStatusCode();
        var body = await login.Content.ReadFromJsonAsync<LoginResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body!.AccessToken);
        return (client, employeeId);
    }

    private async Task<(string Token, Guid DeviceId, Guid EmployeeId, HttpClient Admin)> RegisteredTabletAsync()
    {
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (_, _, agent) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        var response = await admin.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Desk " + Guid.NewGuid().ToString("N")[..6], agent));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var issued = (await response.Content.ReadFromJsonAsync<EmployeeReviewActivationCodeDto>())!;
        return (await ActivateAsync(issued.ActivationCode), issued.Device.Id, agent, admin);
    }

    /// <summary>What a tablet does: trades the administrator's code for its own device token, over the anonymous Api.</summary>
    private async Task<string> ActivateAsync(string code)
    {
        var response = await Activate(code);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ActivateTabletResultDto>())!.DeviceToken!;
    }

    /// <summary>Posts to the activation endpoint as a client of its own (so one test's attempts never count against another's).</summary>
    private async Task<HttpResponseMessage> Activate(string? code, string? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Tablet + "/activate") { Content = JsonContent.Create(new ActivateTabletRequestDto(code)) };
        request.Headers.TryAddWithoutValidation("X-Client-Address", client ?? Guid.NewGuid().ToString("N"));
        return await _factory.CreateClient().SendAsync(request);
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string url, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body ?? new { }) };
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation(Header, token);
        }

        return await client.SendAsync(request);
    }

    private static SubmitEmployeeReviewRequestDto Review(int rating = 5, string? comment = null, Guid? id = null) => new(id ?? Guid.NewGuid(), rating, comment);

    // ---------------------------------------------------------------- the tablet (anonymous)

    [Fact]
    public async Task RegisteredTablet_Session_ThenSubmit_Works_WithoutAnyLogin()
    {
        var (token, _, _, _) = await RegisteredTabletAsync();
        var anonymous = _factory.CreateClient();

        var session = await Post(anonymous, Tablet + "/session", token);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        var info = (await session.Content.ReadFromJsonAsync<TabletSessionDto>())!;
        Assert.Equal(TabletSessionStatus.Ready, info.Status);
        Assert.Equal("Test Employee", info.Tablet!.EmployeeName);

        var submit = await Post(anonymous, Tablet + "/submit", token, Review(4, "Helpful"));
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        Assert.Equal(SubmitEmployeeReviewOutcome.Submitted, (await submit.Content.ReadFromJsonAsync<SubmitEmployeeReviewResultDto>())!.Outcome);
    }

    [Fact]
    public async Task Submit_WithAnEmployeeIdInTheBody_StoresTheTabletsEmployee_NotTheOneTheBrowserSent()
    {
        var (token, _, tabletEmployee, admin) = await RegisteredTabletAsync();
        var (_, _, other) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        var anonymous = _factory.CreateClient();

        // An extra "employeeId" the browser might try to smuggle in is not part of the contract and is ignored.
        var response = await Post(anonymous, Tablet + "/submit", token, new { submissionId = Guid.NewGuid(), rating = 5, comment = "x", employeeId = other });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var manager = await SignedInAsync(Roles.CsManager);
        var overview = (await manager.Client.GetFromJsonAsync<EmployeeReviewsOverviewDto>("/api/employee-reviews"))!;
        Assert.Contains(overview.Employees, e => e.EmployeeId == tabletEmployee);
        Assert.DoesNotContain(overview.Employees, e => e.EmployeeId == other);
    }

    [Fact]
    public async Task Submit_WithoutOrWithAWrongToken_Is401_AndNothingIsStored()
    {
        var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(anonymous, Tablet + "/submit", null, Review())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(anonymous, Tablet + "/submit", "tgr-" + new string('A', 43), Review())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(anonymous, Tablet + "/submit", "garbage", Review())).StatusCode);

        var session = await Post(anonymous, Tablet + "/session", "garbage");
        Assert.Equal(TabletSessionStatus.Invalid, (await session.Content.ReadFromJsonAsync<TabletSessionDto>())!.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(-3)]
    public async Task Submit_WithARatingOutsideOneToFive_Is400(int rating)
    {
        var (token, _, _, _) = await RegisteredTabletAsync();

        var response = await Post(_factory.CreateClient(), Tablet + "/submit", token, Review(rating));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(SubmitEmployeeReviewOutcome.InvalidRating, (await response.Content.ReadFromJsonAsync<SubmitEmployeeReviewResultDto>())!.Outcome);
    }

    [Fact]
    public async Task Submit_WithAMissingRating_Is400()
    {
        var (token, _, _, _) = await RegisteredTabletAsync();

        var response = await Post(_factory.CreateClient(), Tablet + "/submit", token, new { submissionId = Guid.NewGuid(), comment = "no stars" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Submit_WithATooLongComment_Is400()
    {
        var (token, _, _, _) = await RegisteredTabletAsync();

        var response = await Post(_factory.CreateClient(), Tablet + "/submit", token, Review(3, new string('x', 1001)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Submit_TheSameSubmissionTwice_IsAcceptedTwice_ButStoredOnce()
    {
        var (token, _, employee, _) = await RegisteredTabletAsync();
        var anonymous = _factory.CreateClient();
        var id = Guid.NewGuid();

        var first = await Post(anonymous, Tablet + "/submit", token, Review(5, "once", id));
        var retry = await Post(anonymous, Tablet + "/submit", token, Review(1, "changed", id));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(SubmitEmployeeReviewOutcome.AlreadyRecorded, (await retry.Content.ReadFromJsonAsync<SubmitEmployeeReviewResultDto>())!.Outcome);

        var manager = await SignedInAsync(Roles.CsManager);
        var detail = (await manager.Client.GetFromJsonAsync<EmployeeReviewDetailDto>($"/api/employee-reviews/employees/{employee}"))!;
        var stored = Assert.Single(detail.Reviews);
        Assert.Equal(5, stored.Rating);
        Assert.Equal("once", stored.Comment);
    }

    [Fact]
    public async Task InactiveTablet_Is403_UntilAnAdministratorActivatesItAgain()
    {
        var (token, deviceId, _, admin) = await RegisteredTabletAsync();
        var anonymous = _factory.CreateClient();

        var off = await admin.PostAsJsonAsync($"{Devices}/{deviceId}/activation", new SetEmployeeReviewDeviceActiveRequestDto(false));
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(anonymous, Tablet + "/submit", token, Review())).StatusCode);

        await admin.PostAsJsonAsync($"{Devices}/{deviceId}/activation", new SetEmployeeReviewDeviceActiveRequestDto(true));
        Assert.Equal(HttpStatusCode.OK, (await Post(anonymous, Tablet + "/submit", token, Review())).StatusCode);
    }

    [Fact]
    public async Task RegeneratingReplacesTheOldTokenOnRedemption_AndRevokingStopsItImmediately()
    {
        var (token, deviceId, _, admin) = await RegisteredTabletAsync();
        var anonymous = _factory.CreateClient();

        var reissued = (await (await admin.PostAsJsonAsync($"{Devices}/{deviceId}/credential", new IssueEmployeeReviewActivationCodeRequestDto(true))).Content.ReadFromJsonAsync<EmployeeReviewActivationCodeDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await Post(anonymous, Tablet + "/submit", token, Review())).StatusCode);
        var newToken = await ActivateAsync(reissued.ActivationCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(anonymous, Tablet + "/submit", token, Review())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(anonymous, Tablet + "/submit", newToken, Review())).StatusCode);

        var revoke = await admin.DeleteAsync($"{Devices}/{deviceId}/credential");
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(anonymous, Tablet + "/submit", newToken, Review())).StatusCode);
    }

    [Fact]
    public async Task ATabletThatKeepsHammeringTheApi_IsRateLimited_WhileNormalUseIsNever()
    {
        var anonymous = _factory.CreateClient();
        var token = "tgr-" + Guid.NewGuid().ToString("N") + new string('B', 11); // its own rate-limit partition; never issued, so every call is a cheap 401
        var statuses = new List<HttpStatusCode>();

        for (var i = 0; i < 75; i++)
        {
            statuses.Add((await Post(anonymous, Tablet + "/session", token)).StatusCode);
        }

        Assert.All(statuses.Take(60), s => Assert.NotEqual(HttpStatusCode.TooManyRequests, s));
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses.Skip(60));
    }

    // ---------------------------------------------------------------- tablet administration

    [Theory]
    [InlineData(Roles.CsManager)]
    [InlineData(Roles.CsSupervisor)]
    [InlineData(Roles.CsAgent)]
    [InlineData(Roles.GeneralManager)]
    [InlineData(Roles.ReportingUser)]
    public async Task TabletAdministration_IsRefused_ForEveryRoleExceptTheSystemAdministrator(string role)
    {
        var (client, _) = await SignedInAsync(role);
        var id = Guid.NewGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Devices)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Devices + "/eligible-employees")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("x", Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{Devices}/{id}", new UpdateEmployeeReviewDeviceRequestDto("x", Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{Devices}/{id}/activation", new SetEmployeeReviewDeviceActiveRequestDto(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"{Devices}/{id}/credential", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"{Devices}/{id}/credential")).StatusCode);
    }

    [Fact]
    public async Task SystemAdministrator_IsAuthorizedOnEveryEmployeeReviewEndpoint()
    {
        var (token, deviceId, employeeId, admin) = await RegisteredTabletAsync();

        // Authorized means "never 401/403": the answer is whatever the request itself deserves.
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(Devices)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(Devices + "/eligible-employees")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"{Devices}/{deviceId}", new UpdateEmployeeReviewDeviceRequestDto("Renamed " + deviceId.ToString("N")[..6], employeeId))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"{Devices}/{deviceId}/activation", new SetEmployeeReviewDeviceActiveRequestDto(true))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/employee-reviews")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/employee-reviews/employees/{employeeId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"{Devices}/{deviceId}/credential", new IssueEmployeeReviewActivationCodeRequestDto(true))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"{Devices}/{deviceId}/credential")).StatusCode);
        Assert.NotNull(token);
    }

    [Fact]
    public async Task TabletAdministration_RequiresALogin()
    {
        var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Devices)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("x", Guid.NewGuid()))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/employee-reviews")).StatusCode);
    }

    [Fact]
    public async Task Administrator_ListsDevices_WithoutAnyCredentialInTheResponse()
    {
        var (token, _, _, admin) = await RegisteredTabletAsync();

        var raw = await (await admin.GetAsync(Devices)).Content.ReadAsStringAsync();

        Assert.DoesNotContain(token, raw);
        Assert.DoesNotContain("tokenHash", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Register_ForAnyDepartment_Works_AndAnUnknownEmployee_Is400()
    {
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (_, _, outsideCustomerService) = await _factory.SeedEmployeeAsync(Roles.DepartmentEmployee);

        var registered = await admin.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Desk " + Guid.NewGuid().ToString("N")[..6], outsideCustomerService));
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Nope", Guid.NewGuid()))).StatusCode);
    }

    // ---------------------------------------------------------------- self-service activation over HTTP

    private const string MyTablet = "/api/employee-reviews/my-tablet";

    /// <summary>A CS Agent who is a member of the Customer Service department (code CS).</summary>
    private async Task<(HttpClient Client, Guid EmployeeId)> CustomerServiceAsync(string role = Roles.CsAgent)
    {
        var (client, id) = await SignedInAsync(role);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        var department = db.Departments.FirstOrDefault(d => d.Code == "CS");
        if (department is null)
        {
            db.Departments.Add(department = new Department("Customer Service", "CS"));
            await db.SaveChangesAsync();
        }

        db.UserDepartmentAssignments.Add(new UserDepartmentAssignment(id, department.DepartmentId, true, DateTime.UtcNow, null));
        await db.SaveChangesAsync();
        return (client, id);
    }

    private static async Task<EmployeeReviewActivationCodeDto> AdminRegisterAsync(HttpClient admin, Guid employeeId)
    {
        var response = await admin.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Desk " + Guid.NewGuid().ToString("N")[..8], employeeId));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<EmployeeReviewActivationCodeDto>())!;
    }

    [Fact]
    public async Task SelfService_AnAssignedEmployeeGeneratesACode_ThatActivatesTheirTablet()
    {
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (agent, agentId) = await CustomerServiceAsync();
        var registered = await AdminRegisterAsync(admin, agentId);
        Assert.True((await agent.GetFromJsonAsync<CurrentUserResponseDto>("/api/users/me"))!.CanActivateOwnReviewTablet);
        Assert.Equal(registered.Device.Id, Assert.Single((await agent.GetFromJsonAsync<MyReviewTabletsDto>(MyTablet))!.Tablets).DeviceId);

        var response = await agent.PostAsJsonAsync(MyTablet + "/activation-code", new GenerateMyActivationCodeRequestDto());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var issued = (await response.Content.ReadFromJsonAsync<MyActivationCodeDto>())!;
        Assert.Equal(8, issued.ActivationCode.Length);
        Assert.Equal(registered.Device.Id, issued.DeviceId);
        Assert.DoesNotContain(issued.ActivationCode, await agent.GetStringAsync(MyTablet));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Activate(registered.ActivationCode)).StatusCode);   // replaced
        await ActivateAsync(issued.ActivationCode);
    }

    [Fact]
    public async Task SelfService_WithNoAssignedDevice_SaysSo_AndRegistersNothing()
    {
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (agent, agentId) = await CustomerServiceAsync();

        Assert.Empty((await agent.GetFromJsonAsync<MyReviewTabletsDto>(MyTablet))!.Tablets);
        var response = await agent.PostAsJsonAsync(MyTablet + "/activation-code", new GenerateMyActivationCodeRequestDto());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("No rating device assigned. Please contact your administrator.", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<EmployeeReviewDeviceDto>>(Devices))!, d => d.EmployeeId == agentId);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Mine", agentId))).StatusCode);
    }

    [Fact]
    public async Task SelfService_CannotTouchAnotherEmployeesTablet_AndIgnoresAnyEmployeeIdSent()
    {
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (_, victimId) = await CustomerServiceAsync();
        var (agent, agentId) = await CustomerServiceAsync();
        var victim = await AdminRegisterAsync(admin, victimId);
        var mine = await AdminRegisterAsync(admin, agentId);

        var stolen = await agent.PostAsJsonAsync(MyTablet + "/activation-code", new GenerateMyActivationCodeRequestDto(victim.Device.Id, true));
        Assert.Equal(HttpStatusCode.NotFound, stolen.StatusCode);

        // An employeeId in the body or query has nowhere to go: the tablet is still the caller's.
        var smuggled = await agent.PostAsJsonAsync($"{MyTablet}/activation-code?employeeId={victimId}", new { employeeId = victimId });
        Assert.Equal(mine.Device.Id, (await smuggled.Content.ReadFromJsonAsync<MyActivationCodeDto>())!.DeviceId);
        Assert.DoesNotContain(victim.Device.Id.ToString(), await agent.GetStringAsync(MyTablet + $"?employeeId={victimId}"));
        await ActivateAsync(victim.ActivationCode);   // the victim's pending code is untouched
    }

    [Theory]
    [InlineData(Roles.CsAgent)]          // the role alone is not department membership
    [InlineData(Roles.CsSupervisor)]
    [InlineData(Roles.DepartmentEmployee)]
    [InlineData(Roles.SystemAdministrator)]
    public async Task SelfService_IsRefused_OutsideTheCustomerServiceDepartment_EvenWithAnAssignedTablet(string role)
    {
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (client, id) = await SignedInAsync(role);
        await AdminRegisterAsync(admin, id);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(MyTablet)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(MyTablet + "/activation-code", new GenerateMyActivationCodeRequestDto())).StatusCode);
        Assert.False((await client.GetFromJsonAsync<CurrentUserResponseDto>("/api/users/me"))!.CanActivateOwnReviewTablet);
    }

    [Fact]
    public async Task SelfService_RequiresALogin()
    {
        var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(MyTablet)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(MyTablet + "/activation-code", new GenerateMyActivationCodeRequestDto())).StatusCode);
    }

    // ---------------------------------------------------------------- activation over HTTP

    private async Task<(string Code, Guid DeviceId)> PendingCodeAsync()
    {
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (_, _, agent) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        var response = await admin.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Desk " + Guid.NewGuid().ToString("N")[..6], agent));
        var issued = (await response.Content.ReadFromJsonAsync<EmployeeReviewActivationCodeDto>())!;
        return (issued.ActivationCode, issued.Device.Id);
    }

    [Fact]
    public async Task Register_ReturnsAnEightCharacterCode_NoTokenAndNoCredentialYet()
    {
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (_, _, agent) = await _factory.SeedEmployeeAsync(Roles.CsAgent);

        var response = await admin.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Desk " + Guid.NewGuid().ToString("N")[..6], agent));
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var issued = System.Text.Json.JsonSerializer.Deserialize<EmployeeReviewActivationCodeDto>(raw, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal(8, issued.ActivationCode.Length);
        Assert.DoesNotContain("tgr-", raw);                       // no device token is ever shown to the administrator
        Assert.False(issued.Device.HasCredential);
        Assert.True(issued.Device.ActivationPending);
        Assert.InRange(issued.ExpiresAtUtc - DateTime.UtcNow, TimeSpan.FromHours(23.9), TimeSpan.FromHours(24.1));

        // Listing it later never shows the code again.
        var list = await admin.GetStringAsync(Devices);
        Assert.DoesNotContain(issued.ActivationCode, list);
    }

    [Fact]
    public async Task Activate_ReturnsALongDeviceToken_Uncached_AndTheCodeNeverWorksTwice()
    {
        var (code, _) = await PendingCodeAsync();

        var first = await Activate(code);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Contains("no-store", first.Headers.CacheControl?.ToString());
        var token = (await first.Content.ReadFromJsonAsync<ActivateTabletResultDto>())!.DeviceToken!;
        Assert.Equal(47, token.Length);
        Assert.StartsWith("tgr-", token);
        Assert.NotEqual(code, token);

        var session = await Post(_factory.CreateClient(), Tablet + "/session", token);
        Assert.Equal(TabletSessionStatus.Ready, (await session.Content.ReadFromJsonAsync<TabletSessionDto>())!.Status);

        var again = await Activate(code);
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
        Assert.Null((await again.Content.ReadFromJsonAsync<ActivateTabletResultDto>())!.DeviceToken);
    }

    [Theory]
    [InlineData("AAAAAAAA")]                // well formed, never issued
    [InlineData("ACDE-FGH")]                // hyphen
    [InlineData("SHORT")]
    [InlineData("tgr-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("")]
    public async Task Activate_WithAnUnusableCode_Is401_WithTheSameAnswerWhateverTheReason(string code)
    {
        var response = await Activate(code);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<ActivateTabletResultDto>())!;
        Assert.Equal(ActivateTabletOutcome.InvalidCode, body.Outcome);
        Assert.Null(body.DeviceToken);
    }

    [Fact]
    public async Task Activate_WithNoBody_IsNotAServerError()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Tablet + "/activate") { Content = JsonContent.Create(new { }) };
        request.Headers.TryAddWithoutValidation("X-Client-Address", Guid.NewGuid().ToString("N"));

        var response = await _factory.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Activate_BruteForce_Gets429_AfterTheLimit_EvenWithTheCorrectCode_ButAnotherClientIsUnaffected()
    {
        var (code, deviceId) = await PendingCodeAsync();
        var attacker = "attacker-" + Guid.NewGuid().ToString("N")[..8];
        var wrong = code[0] == 'A' ? "CCCCCCCC" : "AAAAAAAA";

        for (var i = 0; i < TigerCS.Application.Modules.EmployeeReviews.Services.EmployeeReviewActivationService.MaxAttemptsPerClient; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Activate(wrong, attacker)).StatusCode);
        }

        var locked = await Activate(code, attacker);
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Null((await locked.Content.ReadFromJsonAsync<ActivateTabletResultDto>())!.DeviceToken);

        // The code was not used up by the refused attempt: the real kiosk (another client) can still use it.
        Assert.Equal(HttpStatusCode.OK, (await Activate(code)).StatusCode);
    }

    [Fact]
    public async Task Activate_IsRateLimitedInFrontOfTheService_ForAClientThatHammersIt()
    {
        var client = "hammer-" + Guid.NewGuid().ToString("N")[..8];
        var statuses = new List<HttpStatusCode>();

        for (var i = 0; i < 45; i++)
        {
            statuses.Add((await Activate("AAAAAAAA", client)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, statuses[0]);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.DoesNotContain(statuses, s => s == HttpStatusCode.OK);
    }

    [Fact]
    public async Task SeveralTablets_BehindOneOfficeAddress_AreAllActivated_WithoutTheRateLimiterOrAttemptLimitInterfering()
    {
        const string office = "office-198.51.100.7";
        var codes = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            codes.Add((await PendingCodeAsync()).Code);
        }

        // Six tablets, one typo each, all from the same address within the same minute: 12 requests.
        var tokens = new List<string>();
        foreach (var code in codes)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Activate(code[0] == 'A' ? "CCCCCCCC" : "AAAAAAAA", office)).StatusCode);
            var response = await Activate(code, office);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            tokens.Add((await response.Content.ReadFromJsonAsync<ActivateTabletResultDto>())!.DeviceToken!);
        }

        Assert.Equal(6, tokens.Distinct().Count());
        var anonymous = _factory.CreateClient();
        foreach (var token in tokens)
        {
            Assert.Equal(HttpStatusCode.OK, (await Post(anonymous, Tablet + "/submit", token, Review())).StatusCode);
        }
    }

    [Fact]
    public async Task ReActivatingAnActivatedTablet_NeedsConfirmation_OverHttp_AndTheOldTokenKeepsWorkingUntilThen()
    {
        var (token, deviceId, _, admin) = await RegisteredTabletAsync();
        var anonymous = _factory.CreateClient();

        var withoutBody = await admin.PostAsync($"{Devices}/{deviceId}/credential", null);
        var notConfirmed = await admin.PostAsJsonAsync($"{Devices}/{deviceId}/credential", new IssueEmployeeReviewActivationCodeRequestDto(false));

        Assert.Equal(HttpStatusCode.Conflict, withoutBody.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, notConfirmed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(anonymous, Tablet + "/submit", token, Review())).StatusCode);   // untouched

        var confirmed = await admin.PostAsJsonAsync($"{Devices}/{deviceId}/credential", new IssueEmployeeReviewActivationCodeRequestDto(true));
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(anonymous, Tablet + "/submit", token, Review())).StatusCode);   // until the new code is redeemed
    }

    [Fact]
    public async Task IssuingACode_ForAPendingTablet_NeedsNoBodyAndNoConfirmation()
    {
        var (_, deviceId) = await PendingCodeAsync();
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);

        var response = await admin.PostAsync($"{Devices}/{deviceId}/credential", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Activate_NeedsNoLogin_AndAnExpiredTabletsCodeIsStillRefusedWithoutDetails()
    {
        var (code, deviceId) = await PendingCodeAsync();
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        await admin.DeleteAsync($"{Devices}/{deviceId}/credential");   // revoking discards the pending code

        var response = await Activate(code);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---------------------------------------------------------------- the dashboard

    [Fact]
    public async Task Dashboard_ShowsAnEmployeeOnlyTheirOwnReviews_AndAManagerEveryones()
    {
        // The signed-in CS Agent is the employee a tablet is registered for.
        var (agentClient, agentId) = await SignedInAsync(Roles.CsAgent);
        var (admin, _) = await SignedInAsync(Roles.SystemAdministrator);
        var (_, _, colleague) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        var ownCode = (await (await admin.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Own " + Guid.NewGuid().ToString("N")[..5], agentId))).Content.ReadFromJsonAsync<EmployeeReviewActivationCodeDto>())!;
        var colleagueCode = (await (await admin.PostAsJsonAsync(Devices, new RegisterEmployeeReviewDeviceRequestDto("Other " + Guid.NewGuid().ToString("N")[..5], colleague))).Content.ReadFromJsonAsync<EmployeeReviewActivationCodeDto>())!;
        var anonymous = _factory.CreateClient();
        await Post(anonymous, Tablet + "/submit", await ActivateAsync(ownCode.ActivationCode), Review(5, "mine"));
        await Post(anonymous, Tablet + "/submit", await ActivateAsync(colleagueCode.ActivationCode), Review(1, "theirs"));

        var own = (await agentClient.GetFromJsonAsync<EmployeeReviewsOverviewDto>("/api/employee-reviews"))!;
        Assert.Equal(agentId, Assert.Single(own.Employees).EmployeeId);
        Assert.DoesNotContain(own.Comments, c => c.Comment == "theirs");

        Assert.Equal(HttpStatusCode.Forbidden, (await agentClient.GetAsync($"/api/employee-reviews/employees/{colleague}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agentClient.GetAsync($"/api/employee-reviews/employees/{agentId}")).StatusCode);

        var manager = await SignedInAsync(Roles.CsManager);
        var all = (await manager.Client.GetFromJsonAsync<EmployeeReviewsOverviewDto>("/api/employee-reviews"))!;
        Assert.Contains(all.Employees, e => e.EmployeeId == agentId);
        Assert.Contains(all.Employees, e => e.EmployeeId == colleague);
        Assert.Contains(all.Comments, c => c.Comment == "theirs");
    }

    [Fact]
    public async Task Dashboard_IsRefused_ForARoleWithoutThePermission_AndForADeniedEmployee()
    {
        var (reporting, _) = await SignedInAsync(Roles.ReportingUser);
        Assert.Equal(HttpStatusCode.Forbidden, (await reporting.GetAsync("/api/employee-reviews")).StatusCode);

        var (agent, agentId) = await SignedInAsync(Roles.CsAgent);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/employee-reviews")).StatusCode);
        await _factory.SetPermissionOverrideAsync(agentId, TigerCS.Domain.Modules.IdentityAndAccess.Permissions.Permissions.EmployeeReviewsView, PermissionEffect.Deny);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/api/employee-reviews")).StatusCode);
    }

    [Fact]
    public async Task Dashboard_AcceptsTheUaeDateFilters()
    {
        var (token, _, employee, _) = await RegisteredTabletAsync();
        await Post(_factory.CreateClient(), Tablet + "/submit", token, Review(5, "today"));
        var manager = await SignedInAsync(Roles.CsManager);

        var thisMonth = (await manager.Client.GetFromJsonAsync<EmployeeReviewsOverviewDto>("/api/employee-reviews?dateFrom=2020-01-01&dateTo=2020-01-31"))!;
        Assert.DoesNotContain(thisMonth.Employees, e => e.EmployeeId == employee);

        var today = TigerCS.Domain.Common.UaeCalendar.Today(TimeProvider.System).ToString("yyyy-MM-dd");
        var current = (await manager.Client.GetFromJsonAsync<EmployeeReviewsOverviewDto>($"/api/employee-reviews?dateFrom={today}&dateTo={today}&employeeId={employee}&rating=5"))!;
        Assert.Equal(1, current.Summary.TotalReviews);
    }
}
