using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.QueueingIntegration;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.IdentityAndAccess.Integration;
using TigerCS.Tests.Notifications.Integration;

namespace TigerCS.Tests.Ticketing.Services;

/// <summary>
/// The service-account assignment rule through the REAL HTTP pipeline (controller -> permission checks -> application service -> database), proving the
/// protection is enforced by the backend whoever calls and whatever the UI shows: a service / integration account (the Queueing System's own account, a
/// configured Genesys integration account) is refused as the target of Assign, Reassign and Transfer-with-assignee with a 422, nothing is written, and an
/// ordinary colleague in the very same department is still assignable. The rule's building blocks are pinned in <see cref="ServiceAccountAssignmentExclusionTests"/>.
/// </summary>
public class ServiceAccountAssignmentHttpTests : LifecycleIntegrationTestBase, IClassFixture<TigerCsApiFactory>
{
    public ServiceAccountAssignmentHttpTests(TigerCsApiFactory factory) : base(factory) { }

    public static TheoryData<string> Kinds => new() { "queueing", "genesys" };

    /// <summary>
    /// A real employee who is an active member of <paramref name="departmentId"/> (the worst case: membership is what would normally make them assignable),
    /// then declared a service account the way each integration does: the Queueing account through QueueingIntegration:ServiceAccountEmployeeId (NOT listed as
    /// a service identity, as in production), the Genesys account through Authorization:ServiceIdentity:EmployeeIds.
    /// </summary>
    private async Task<Guid> ServiceAccountInAsync(string kind, int departmentId)
    {
        var (_, _, employeeId) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        await _factory.AssignPrimaryDepartmentAsync(employeeId, departmentId);
        if (kind == "queueing")
        {
            _factory.Services.GetRequiredService<QueueingIntegrationOptions>().ServiceAccountEmployeeId = employeeId;
        }
        else
        {
            _factory.Services.GetRequiredService<IOptions<ServiceIdentityOptions>>().Value.EmployeeIds.Add(employeeId);
        }

        return employeeId;
    }

    private sealed record Scenario(TicketResponseDto Ticket, int DepartmentId, HttpClient Manager, Guid ServiceAccount, Guid Colleague);

    private async Task<Scenario> ScenarioAsync(string kind)
    {
        var (agent, _) = await CreateClientAsync(Roles.CsAgent);
        var (manager, _) = await CreateClientAsync(Roles.CsManager);
        var (ticket, departmentId) = await CreateTicketAsync(agent);
        var serviceAccount = await ServiceAccountInAsync(kind, departmentId);
        var (_, _, colleague) = await _factory.SeedEmployeeAsync(Roles.DepartmentEmployee);
        await _factory.AssignPrimaryDepartmentAsync(colleague, departmentId);
        return new Scenario(ticket, departmentId, manager, serviceAccount, colleague);
    }

    private static async Task AssertEmployeeNotAssignableAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("employee-not-assignable", await response.Content.ReadAsStringAsync());
    }

    private async Task AssertUntouchedAsync(Scenario s)
    {
        var stored = (await _factory.GetTicketAsync(s.Ticket.TicketId))!;
        Assert.Null(stored.CurrentOwnerEmployeeId);
        Assert.Equal(s.DepartmentId, stored.CurrentDepartmentId);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Assign_ToAServiceAccount_Is422_AndTheTicketIsUntouched(string kind)
    {
        var s = await ScenarioAsync(kind);

        var response = await s.Manager.PostAsJsonAsync($"/api/tickets/{s.Ticket.TicketId}/assignment",
            new AssignTicketRequestDto(s.ServiceAccount, Convert.FromBase64String(s.Ticket.RowVersion)));

        await AssertEmployeeNotAssignableAsync(response);
        await AssertUntouchedAsync(s);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Reassign_ToAServiceAccount_Is422_AndTheTicketIsUntouched(string kind)
    {
        var s = await ScenarioAsync(kind);

        var response = await s.Manager.PostAsJsonAsync($"/api/tickets/{s.Ticket.TicketId}/reassign",
            new ReassignTicketRequestDto(s.DepartmentId, Convert.FromBase64String(s.Ticket.RowVersion), AssignedEmployeeId: s.ServiceAccount));

        await AssertEmployeeNotAssignableAsync(response);
        await AssertUntouchedAsync(s);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Transfer_NamingAServiceAccountAsTheReceiver_Is422_AndTheTicketDoesNotMove(string kind)
    {
        var s = await ScenarioAsync(kind);
        var target = await _factory.CreateDepartmentAsync("Receiving " + Guid.NewGuid(), Guid.NewGuid().ToString("N")[..8]);
        var account = await ServiceAccountInAsync(kind, target);

        var response = await s.Manager.PostAsJsonAsync($"/api/tickets/{s.Ticket.TicketId}/transfer",
            new TransferTicketRequestDto(target, "Needs the receiving team", Convert.FromBase64String(s.Ticket.RowVersion), AssignToEmployeeId: account));

        await AssertEmployeeNotAssignableAsync(response);
        await AssertUntouchedAsync(s);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Assign_ToARealColleagueInTheSameDepartment_StillWorks(string kind)
    {
        var s = await ScenarioAsync(kind);

        var response = await s.Manager.PostAsJsonAsync($"/api/tickets/{s.Ticket.TicketId}/assignment",
            new AssignTicketRequestDto(s.Colleague, Convert.FromBase64String(s.Ticket.RowVersion)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(s.Colleague, (await _factory.GetTicketAsync(s.Ticket.TicketId))!.CurrentOwnerEmployeeId);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task AssignmentDropdown_OmitsTheServiceAccount_ButTheDefaultRosterStillResolvesItsName(string kind)
    {
        var s = await ScenarioAsync(kind);

        var dropdown = (await (await s.Manager.GetAsync($"/api/departments/{s.DepartmentId}/users?assignableOnly=true&pageSize=100"))
            .Content.ReadFromJsonAsync<PagedResultDto<DepartmentUserDto>>())!;
        Assert.DoesNotContain(dropdown.Items, u => u.EmployeeId == s.ServiceAccount);
        Assert.Contains(dropdown.Items, u => u.EmployeeId == s.Colleague);

        // The unfiltered roster is unchanged on purpose: past owners / actors (and the audit trail's names) must still resolve.
        var roster = (await (await s.Manager.GetAsync($"/api/departments/{s.DepartmentId}/users?pageSize=100"))
            .Content.ReadFromJsonAsync<PagedResultDto<DepartmentUserDto>>())!;
        Assert.Contains(roster.Items, u => u.EmployeeId == s.ServiceAccount);
    }
}
