using TigerCS.Application.Modules.EmployeeReviews.Abstractions;
using TigerCS.Application.Modules.Notifications.Abstractions;
using TigerCS.Application.Modules.Notifications.Dto;
using TigerCS.Application.Modules.Notifications.Services;
using TigerCS.Domain.Infrastructure;
using TigerCS.Domain.Modules.Notifications;
using TigerCS.Domain.Modules.Ticketing;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.Administration.Dto;
using TigerCS.Application.Modules.Administration.Services;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.IdentityAndAccess.Integration;
using P = TigerCS.Domain.Modules.IdentityAndAccess.Permissions.Permissions;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>
/// The <c>amer</c> executive account on the real Api host: provisioned through the same path as the <c>provision-staff --roster management</c>
/// command, signed in with its user name, allowed to read, and refused every write the Api exposes.
/// </summary>
public sealed class ManagementRoleEndToEndTests : IDisposable
{
    private const string Password = "Test-Password-1!";
    private readonly TigerCsApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<(HttpClient Client, LoginResponseDto Login, Guid Administrator)> SignInAsAmerAsync()
    {
        var (_, _, administrator) = await _factory.SeedEmployeeAsync(Roles.SystemAdministrator);
        using (var scope = _factory.Services.CreateScope())
        {
            await CompanyDepartmentSeedAsync(scope.ServiceProvider);
            var provisioning = scope.ServiceProvider.GetRequiredService<StaffProvisioningService>();
            var line = Assert.Single(await provisioning.ApplyAsync(StaffRoster.Management, administrator, _ => Password));
            Assert.Equal(StaffProvisioningStatus.Created, line.Status);
            Assert.Equal([Roles.Management], line.Roles);
            Assert.Null(line.DepartmentName);

            var again = Assert.Single(await provisioning.ApplyAsync(StaffRoster.Management, administrator, _ => throw new InvalidOperationException()));
            Assert.Equal(StaffProvisioningStatus.AlreadyExists, again.Status);
        }

        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("amer", Password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var login = (await response.Content.ReadFromJsonAsync<LoginResponseDto>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        return (client, login, administrator);
    }

    private static async Task CompanyDepartmentSeedAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<TigerCsDbContext>();
        await db.Database.EnsureCreatedAsync();
        foreach (var (name, code) in new[] { ("Facilities Management", "FM"), ("Leasing Customer Services", "LCS") })
        {
            db.Departments.Add(new Department(name, code));
        }

        await db.SaveChangesAsync();
        await Infrastructure.Modules.ManagementDashboard.CompanyDepartmentDefaults.ApplyAsync(db, onlyUnconfiguredCompanies: false);
    }

    private async Task<long> CreateTicketAsync()
    {
        var (username, password, _) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        var agent = _factory.CreateClient();
        var login = await (await agent.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password))).Content.ReadFromJsonAsync<LoginResponseDto>();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);

        await _factory.SeedPrioritiesAsync();
        var departmentId = await _factory.CreateDepartmentAsync("Maintenance", "MNT");
        var categoryId = await _factory.CreateCategoryAsync("Corrective Maintenance", departmentId);
        var intake = await (await agent.PostAsJsonAsync("/api/intake-records", new CreateIntakeRecordRequestDto("Phone", "+971509990001", null, true, "5001", null)))
            .Content.ReadFromJsonAsync<IntakeRecordResponseDto>();
        var lookup = await agent.GetFromJsonAsync<CustomerLookupResultDto>($"/api/intake-records/{intake!.IntakeRecordId}/customer-lookup");
        var unit = lookup!.Sources.Single(s => s.Source == "Crm").Customers.Single().Units.Single();
        var created = await agent.PostAsJsonAsync("/api/tickets", new CreateTicketRequestDto(
            intake.IntakeRecordId, unit.UnitReferenceId, unit.ContactReferenceId, categoryId, (byte)PriorityLevel.High, "AC unit not cooling"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<TicketResponseDto>())!.TicketId;
    }

    [Fact]
    public async Task Amer_SignsInByUserName_WithNoDepartment_AndReadsDashboardsReportsAndTicketDetails()
    {
        var (client, login, _) = await SignInAsAmerAsync();
        var ticketId = await CreateTicketAsync();

        Assert.Equal([Roles.Management], login.Roles);
        Assert.Null(login.PrimaryDepartmentId);

        foreach (var url in new[]
        {
            "/api/users/me",
            "/api/management-dashboard", "/api/management-dashboard/structure",
            "/api/management-dashboard/tickets?company=Unclassified&metric=Total", "/api/management-dashboard/companies/Sabeel",
            "/api/dashboard", "/api/dashboard/overview", "/api/reports/team-performance",
            "/api/tickets", $"/api/tickets/{ticketId}", $"/api/tickets/{ticketId}/sla", $"/api/tickets/{ticketId}/interactions",
            $"/api/tickets/{ticketId}/activity-timeline"
        })
        {
            var response = await client.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url} -> {(int)response.StatusCode}");
        }

        // Administration and assignment directories stay closed.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/users")).StatusCode);
    }

    [Fact]
    public async Task EveryWriteRouteOfTheApi_IsForbidden_EvenWithPermissionGrants_ExceptTheOwnAccount()
    {
        var (client, login, _) = await SignInAsAmerAsync();
        // Grants inserted directly (the API refuses to save mutating grants for a read-only account) still lift nothing.
        foreach (var permission in new[] { P.TicketsCreate, P.TicketsEdit, P.TicketsAssign, P.TicketsClose, P.TicketsTransfer, P.CustomersEdit, P.CampaignTrackingManage })
        {
            await _factory.SetPermissionOverrideAsync(login.EmployeeId, permission, PermissionEffect.Grant);
        }

        var writes = _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is null
                && !e.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.AuthenticationSchemes == "QueueingApiKey"))
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Where(m => m is not ("GET" or "HEAD" or "OPTIONS"))
                .Select(m => (Method: m, Route: e.RoutePattern.RawText!.TrimStart('/'))))
            .Where(x => x.Route is not ("api/auth/logout" or "api/auth/change-password"))
            .ToList();
        Assert.True(writes.Count > 80, $"only {writes.Count} write routes found");

        var allowed = new List<string>();
        foreach (var (method, route) in writes)
        {
            var url = "/" + System.Text.RegularExpressions.Regex.Replace(route, @"\{[^{}]*(\{[^{}]*\})?[^{}]*\}",
                m => m.Value.Contains(":guid", StringComparison.Ordinal) ? Guid.NewGuid().ToString() : "1");
            using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = JsonContent.Create(new { }) };
            var response = await client.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.Forbidden)
            {
                allowed.Add($"{method} {url} -> {(int)response.StatusCode}");
            }
        }

        Assert.True(allowed.Count == 0, string.Join(Environment.NewLine, allowed));
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
    }

    [Fact]
    public async Task Amer_CannotJoinADepartment_HoldASecondRole_OrBeAssignedATicket()
    {
        var (_, login, administrator) = await SignInAsAmerAsync();
        var ticketId = await CreateTicketAsync();
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<AdminUserAppService>();
        var departmentId = await _factory.CreateDepartmentAsync("Customer Care", "CCX");

        var joined = await users.AddDepartmentAsync(administrator, login.EmployeeId, new AddDepartmentMembershipRequestDto(departmentId, IsPrimary: true));
        Assert.Equal(AdminOutcome.Conflict, joined.Outcome);
        var second = await users.SetRolesAsync(administrator, login.EmployeeId, new SetUserRolesRequestDto([Roles.Management, Roles.CsAgent]));
        Assert.Equal(AdminOutcome.ValidationFailed, second.Outcome);
        Assert.True(Roles.IsReadOnlyCaller([Roles.Management, Roles.CsManager]));   // even a hand-edited second role writes nothing

        var automation = scope.ServiceProvider.GetRequiredService<TicketAutoAssignmentService>();
        Assert.NotEqual(AnsweringAgentIssue.None, await automation.CheckAnsweringAgentAsync(login.EmployeeId, departmentId));
        var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        Assert.DoesNotContain(db.UserDepartmentAssignments, x => x.EmployeeId == login.EmployeeId);
        Assert.DoesNotContain(db.TicketAssignments, x => x.AssignedEmployeeId == login.EmployeeId);
        Assert.NotEqual(login.EmployeeId, await _factory.GetTicketCurrentOwnerAsync(ticketId));
    }

    [Fact]
    public async Task Amer_IsSentNoOperationalMessage_EvenWithAnEmailAddressAndAPhoneNumber()
    {
        var (_, login, _) = await SignInAsAmerAsync();
        var ticketId = await CreateTicketAsync();
        var (_, _, other) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        var account = db.Users.Single(u => u.Id == login.EmployeeId);
        account.Email = "amer@example.test";
        account.NormalizedEmail = "AMER@EXAMPLE.TEST";
        account.PhoneNumber = "+971501112233";
        await db.SaveChangesAsync();

        var directory = scope.ServiceProvider.GetRequiredService<IReadOnlyRecipientDirectory>();
        Assert.True(await directory.IsReadOnlyEmployeeAsync(login.EmployeeId));
        Assert.False(await directory.IsReadOnlyEmployeeAsync(other));
        Assert.False(await directory.IsReadOnlyEmailAsync("someone@example.test"));
        Assert.False(await directory.IsReadOnlyPhoneAsync("+971509998877"));

        var email = await scope.ServiceProvider.GetRequiredService<IEmailSender>().SendAsync(
            new EmailMessage("Amer@Example.Test", "s", "b", Guid.NewGuid(), Audience: EmailAudience.Internal));
        Assert.Equal(EmailSendOutcome.Suppressed, email.Outcome);
        Assert.Equal(CustomerEmailSkipReasons.ReadOnlyRecipient, email.Error);
        var sms = await scope.ServiceProvider.GetRequiredService<ISmsSender>().SendAsync(new SmsMessage("0501112233", "text", "en"));
        Assert.Equal(SmsSendOutcome.Suppressed, sms.Outcome);

        // A staff notification addressed to the account (no flow can assign it a ticket; this is the handler's own refusal).
        var payload = new TicketAssignedEventPayload(ticketId, 1, 0, login.EmployeeId, null, null, (byte)TicketStatus.Open, 1).ToJson();
        var message = new OutboxMessage(
            Guid.NewGuid(), OutboxEventTypes.TicketAssignedToAgent, payload, Guid.NewGuid(),
            new IdempotencyRecord(Guid.NewGuid().ToString("N"), "test", DateTime.UtcNow), DateTime.UtcNow);
        db.Add(message);
        await db.SaveChangesAsync();
        var handler = scope.ServiceProvider.GetServices<IOutboxEventHandler>().OfType<AgentAssignedNotificationHandler>().Single();
        // The ticket is made to look assigned to the account, so nothing but the role rule can stop the message.
        await _factory.AssignOwnerAsync(ticketId, login.EmployeeId);

        Assert.Equal(OutboxHandlingOutcome.Succeeded, (await handler.HandleAsync(message)).Outcome);
        await db.SaveChangesAsync();

        var notification = db.Set<Notification>().Single(n => n.RecipientEmployeeId == login.EmployeeId);
        Assert.Equal(NotificationDeliveryStatus.Skipped, notification.DeliveryStatus);
        Assert.Contains(db.AuditEntries, a => a.AfterValue != null && a.AfterValue.Contains("Reason=ReadOnlyRecipient"));
    }

    [Fact]
    public async Task Amer_IsNotAnEmployeeAnyoneCanReview()
    {
        var (_, login, _) = await SignInAsAmerAsync();
        var (_, _, agent) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        using var scope = _factory.Services.CreateScope();

        var eligible = await scope.ServiceProvider.GetRequiredService<IEmployeeReviewRepository>().ListEligibleEmployeesAsync();

        Assert.Contains(eligible, e => e.EmployeeId == agent);
        Assert.DoesNotContain(eligible, e => e.EmployeeId == login.EmployeeId);
    }
}
