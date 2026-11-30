using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using TigerCS.Api.Controllers;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.Ticketing.Integration;

/// <summary>
/// Regression suite for the Agent Handoff / Pending Customer Interactions module (<c>api/pending-customer-interactions</c>) after PR #306 retired
/// self-claim: a restricted CS Agent works only their OWN handoff work, exactly as the ticket queue only shows them their own tickets. Real HTTP
/// pipeline, so it also proves the rule holds when the API is called directly, not only through the UI.
/// </summary>
public sealed class RestrictedAgentHandoffEndpointsTests(TigerCsApiFactory factory) : IClassFixture<TigerCsApiFactory>
{
    private const string Start = "/api/pending-customer-interactions/{0}/start";
    private readonly TigerCsApiFactory _factory = factory;
    private int _departmentId;

    private async Task<int> DepartmentAsync()
    {
        if (_departmentId == 0)
        {
            await _factory.SeedPrioritiesAsync();
            _departmentId = await _factory.CreateDepartmentAsync("Handoff Scope " + Guid.NewGuid(), Guid.NewGuid().ToString("N")[..8]);
        }

        return _departmentId;
    }

    private async Task<(HttpClient Client, Guid EmployeeId)> ClientAsync(string role, bool inDepartment = true, string? genesysUserId = null)
    {
        var (username, password, employeeId) = await _factory.SeedEmployeeAsync(role);
        if (inDepartment)
        {
            await _factory.AssignPrimaryDepartmentAsync(employeeId, await DepartmentAsync());
        }

        if (genesysUserId is not null)
        {
            await _factory.MapGenesysAgentAsync(employeeId, genesysUserId);
        }

        var client = _factory.CreateClient();
        var login = await (await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password)))
            .Content.ReadFromJsonAsync<LoginResponseDto>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        return (client, employeeId);
    }

    /// <summary>A ticket created through the Genesys inquiry endpoint, with a human handoff raised on it (WaitingForAgent, nobody holds it).</summary>
    private async Task<(long TicketId, long HandoffId, string ConversationId)> WaitingWorkAsync(HttpClient genesys, string channel = "Phone")
    {
        var conversationId = "conv-" + Guid.NewGuid().ToString("N");
        var created = await genesys.PostAsJsonAsync(
            "/api/genesys/tickets",
            new GenesysInquiryRequest(conversationId, channel, CustomerPhone: "+971500000001", DepartmentId: await DepartmentAsync()));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ticketId = (await created.Content.ReadFromJsonAsync<GenesysInquiryAcceptedResponse>())!.TicketId;

        var raised = await genesys.PatchAsJsonAsync(
            $"/api/genesys/tickets/{ticketId}",
            new GenesysTicketUpdateRequest(conversationId, Handoff: new GenesysHandoffPart(Required: true, Trigger: "CustomerRequestedHuman")));
        Assert.Equal(HttpStatusCode.OK, raised.StatusCode);
        return (ticketId, (await raised.Content.ReadFromJsonAsync<GenesysTicketUpdateResponse>())!.TicketAgentHandoffId!.Value, conversationId);
    }

    private static async Task<AgentHandoffDto[]> ListedAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/pending-customer-interactions?pageSize=200");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await response.Content.ReadFromJsonAsync<AgentHandoffListResultDto>())!.Items];
    }

    private static async Task<long[]> ListedIdsAsync(HttpClient client) => [.. (await ListedAsync(client)).Select(i => i.TicketAgentHandoffId)];

    private static Task<HttpResponseMessage> StartAsync(HttpClient client, long handoffId) =>
        client.PostAsJsonAsync(string.Format(Start, handoffId), new { });

    private static Task<HttpResponseMessage> CompleteAsync(HttpClient client, long handoffId) =>
        client.PostAsJsonAsync($"/api/pending-customer-interactions/{handoffId}/complete", new CompleteAgentHandoffRequestDto("done"));

    private static Task<HttpResponseMessage> CancelAsync(HttpClient client, long handoffId) =>
        client.PostAsJsonAsync($"/api/pending-customer-interactions/{handoffId}/cancel", new CancelAgentHandoffRequestDto("not needed"));

    private async Task AssignAsync(HttpClient manager, long ticketId, Guid assignee)
    {
        var current = await (await manager.GetAsync($"/api/tickets/{ticketId}")).Content.ReadFromJsonAsync<TicketDetailDto>();
        var response = await manager.PostAsJsonAsync(
            $"/api/tickets/{ticketId}/assignment",
            new AssignTicketRequestDto(
                assignee, Convert.FromBase64String(current!.RowVersion),
                current.CurrentOwnerEmployeeId is null ? null : TigerCS.Domain.Modules.Ticketing.TicketTransferReason.Other));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // 1 ----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAgent_CannotListUnassignedHandoffs_EvenInTheirOwnDepartment_OrCountThemOnTheDashboard()
    {
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var (agent, _) = await ClientAsync(Roles.CsAgent);
        var (_, handoffId, _) = await WaitingWorkAsync(genesys);

        Assert.DoesNotContain(handoffId, await ListedIdsAsync(agent));
        Assert.Empty(await ListedIdsAsync(agent));

        var overview = await (await agent.GetAsync("/api/dashboard/overview")).Content.ReadFromJsonAsync<DashboardOverviewDto>();
        Assert.Equal(0, overview!.Kpis.AwaitingHumanAgent);   // the Awaiting Human Agent tile no longer counts a pool the agent cannot take
    }

    // 2 ----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAgent_CannotSeeOrActOnAnotherEmployeesHandoff()
    {
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var (manager, _) = await ClientAsync(Roles.CsManager);
        var (colleague, colleagueId) = await ClientAsync(Roles.CsAgent);
        var (agent, _) = await ClientAsync(Roles.CsAgent);
        var (ticketId, handoffId, _) = await WaitingWorkAsync(genesys);
        await AssignAsync(manager, ticketId, colleagueId);
        Assert.Equal(HttpStatusCode.OK, (await StartAsync(colleague, handoffId)).StatusCode);

        Assert.DoesNotContain(handoffId, await ListedIdsAsync(agent));
        Assert.Equal(HttpStatusCode.Forbidden, (await StartAsync(agent, handoffId)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CompleteAsync(agent, handoffId)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CancelAsync(agent, handoffId)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"/api/tickets/{ticketId}")).StatusCode);
        Assert.Contains(handoffId, await ListedIdsAsync(colleague));   // the holder is unaffected
    }

    // 3 + 4 ------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAgent_CannotStartClaimCompleteOrCancelAnUnassignedHandoff_ByCallingTheApiDirectly_AndNothingChanges()
    {
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var (agent, _) = await ClientAsync(Roles.CsAgent);
        var (supervisor, _) = await ClientAsync(Roles.CsSupervisor);
        var (ticketId, handoffId, _) = await WaitingWorkAsync(genesys);

        Assert.Equal(HttpStatusCode.Forbidden, (await StartAsync(agent, handoffId)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CompleteAsync(agent, handoffId)).StatusCode);   // completing would also have made them the assignee
        Assert.Equal(HttpStatusCode.Forbidden, (await CancelAsync(agent, handoffId)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync($"/api/tickets/{ticketId}/ownership", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"/api/tickets/{ticketId}")).StatusCode);

        // Nothing moved: the ticket has no owner and the work is still waiting, assigned to nobody.
        Assert.Null(await _factory.GetTicketCurrentOwnerAsync(ticketId));
        var work = Assert.Single(await ListedAsync(supervisor), i => i.TicketAgentHandoffId == handoffId);
        Assert.Equal("WaitingForAgent", work.Status);
        Assert.Null(work.AssignedEmployeeId);
    }

    // 5 ----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAgent_ReachesTheirOwnAssignedHandoff_ListsStartsAndCompletesIt()
    {
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var (manager, _) = await ClientAsync(Roles.CsManager);
        var (agent, agentId) = await ClientAsync(Roles.CsAgent);
        var (ticketId, handoffId, _) = await WaitingWorkAsync(genesys);
        Assert.DoesNotContain(handoffId, await ListedIdsAsync(agent));

        await AssignAsync(manager, ticketId, agentId);                        // the ticket (and so its work) is now theirs

        Assert.Contains(handoffId, await ListedIdsAsync(agent));
        var started = await StartAsync(agent, handoffId);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.Equal(agentId, (await started.Content.ReadFromJsonAsync<AgentHandoffDto>())!.AssignedEmployeeId);
        Assert.Equal(HttpStatusCode.OK, (await StartAsync(agent, handoffId)).StatusCode);   // idempotent
        Assert.Equal(HttpStatusCode.OK, (await CompleteAsync(agent, handoffId)).StatusCode);
        Assert.Equal(agentId, await _factory.GetTicketCurrentOwnerAsync(ticketId));
    }

    // 6 ----------------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(Roles.CsSupervisor)]
    [InlineData(Roles.CsManager)]
    [InlineData(Roles.SystemAdministrator)]
    public async Task SupervisorsManagersAndAdministrators_KeepTheirVisibility_OfUnassignedAndAssignedWork(string role)
    {
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var (viewer, _) = await ClientAsync(role);
        var (manager, _) = await ClientAsync(Roles.CsManager);
        var (colleague, colleagueId) = await ClientAsync(Roles.CsAgent);
        var (_, unassigned, _) = await WaitingWorkAsync(genesys);
        var (heldTicket, held, _) = await WaitingWorkAsync(genesys);
        await AssignAsync(manager, heldTicket, colleagueId);
        Assert.Equal(HttpStatusCode.OK, (await StartAsync(colleague, held)).StatusCode);

        var seen = await ListedIdsAsync(viewer);

        Assert.Contains(unassigned, seen);
        Assert.Contains(held, seen);
    }

    [Theory]
    [InlineData(Roles.CsSupervisor)]
    [InlineData(Roles.CsManager)]
    public async Task SupervisorsAndManagers_WhoBelongToTheDepartment_StillAcceptUnassignedWork(string role)
    {
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var (acceptor, acceptorId) = await ClientAsync(role);
        var (ticketId, handoffId, _) = await WaitingWorkAsync(genesys);

        var accepted = await StartAsync(acceptor, handoffId);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(acceptorId, await _factory.GetTicketCurrentOwnerAsync(ticketId));
    }

    // 7 ----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheAgentGenesysConfirmedOnTheConversation_StillAcceptsTheirWork_AndOnlyThey()
    {
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var genesysAgentId = "ga-" + Guid.NewGuid().ToString("N");
        var (confirmed, confirmedId) = await ClientAsync(Roles.CsAgent, genesysUserId: genesysAgentId);
        var (bystander, _) = await ClientAsync(Roles.CsAgent);
        var (ticketId, handoffId, conversationId) = await WaitingWorkAsync(genesys, channel: "LiveChat");

        // Genesys connects the agent (routing.agentId): the work is theirs, the department's other agents are unaffected.
        var routed = await genesys.PatchAsJsonAsync(
            $"/api/genesys/tickets/{ticketId}",
            new GenesysTicketUpdateRequest(conversationId, Routing: new GenesysRoutingPart("q-1", "Web Chat", genesysAgentId, "Agent")));
        Assert.Equal(HttpStatusCode.OK, routed.StatusCode);

        // The confirmed person sees their work in the list (no direct access by id needed); the department's other agents do not.
        Assert.Contains(handoffId, await ListedIdsAsync(confirmed));
        Assert.DoesNotContain(handoffId, await ListedIdsAsync(bystander));
        Assert.Equal(HttpStatusCode.Forbidden, (await StartAsync(bystander, handoffId)).StatusCode);
        var accepted = await StartAsync(confirmed, handoffId);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(confirmedId, (await accepted.Content.ReadFromJsonAsync<AgentHandoffDto>())!.AssignedEmployeeId);
        Assert.Equal(confirmedId, await _factory.GetTicketCurrentOwnerAsync(ticketId));
    }

    // 8 ----------------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Phone")]
    [InlineData("LiveChat")]
    public async Task RaisingAHandoff_AssignsNobody_OnPhoneOrMessaging_AsBefore(string channel)
    {
        // Phone: the AI Agent stays the recorded owner until a person answers or the no-answer reconciler deals it; messaging: Genesys names the
        // handler (PR #310). Neither is changed by the handoff module's visibility rule - and the agents of the department cannot pick the ticket up.
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var (agent, _) = await ClientAsync(Roles.CsAgent);
        var (ticketId, handoffId, _) = await WaitingWorkAsync(genesys, channel);

        Assert.Null(await _factory.GetTicketCurrentOwnerAsync(ticketId));
        Assert.Equal(HttpStatusCode.Forbidden, (await StartAsync(agent, handoffId)).StatusCode);
        Assert.Null(await _factory.GetTicketCurrentOwnerAsync(ticketId));
    }

    [Fact]
    public async Task AnAgentWhoWasOnlyOffered_OrRang_TheWork_DoesNotSeeItOrClaimIt()
    {
        var (genesys, _) = await ClientAsync(Roles.CsAgent, inDepartment: false);
        var genesysAgentId = "ga-" + Guid.NewGuid().ToString("N");
        var (offered, _) = await ClientAsync(Roles.CsAgent, genesysUserId: genesysAgentId);
        var (ticketId, handoffId, conversationId) = await WaitingWorkAsync(genesys, channel: "LiveChat");

        // Genesys names the agent on the handoff (assigned / offered): that is not a confirmed connection and records no handler.
        var named = await genesys.PatchAsJsonAsync(
            $"/api/genesys/tickets/{ticketId}",
            new GenesysTicketUpdateRequest(conversationId, Handoff: new GenesysHandoffPart(AssignedAgentId: genesysAgentId)));
        Assert.Equal(HttpStatusCode.OK, named.StatusCode);

        Assert.DoesNotContain(handoffId, await ListedIdsAsync(offered));
        Assert.Equal(HttpStatusCode.Forbidden, (await StartAsync(offered, handoffId)).StatusCode);
        Assert.Null(await _factory.GetTicketCurrentOwnerAsync(ticketId));
    }
}
