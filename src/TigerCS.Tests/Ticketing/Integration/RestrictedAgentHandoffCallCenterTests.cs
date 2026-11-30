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
/// Own class (own database): it needs the real Call Center department (code CC), which would change ticket routing for the other handoff
/// tests. Proves a Genesys-confirmed, eligible Call Center agent already lists their work through the existing assignment flow.
/// </summary>
public sealed class RestrictedAgentHandoffCallCenterTests(TigerCsApiFactory factory) : IClassFixture<TigerCsApiFactory>
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _callCenter;
    private readonly TigerCsApiFactory _factory = factory;

    private async Task<int> CallCenterAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_callCenter == 0)
            {
                await _factory.SeedPrioritiesAsync();
                _callCenter = await _factory.CreateDepartmentAsync("Call Center " + Guid.NewGuid(), "CC");
            }

            return _callCenter;
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<(HttpClient Client, Guid EmployeeId)> ClientAsync(string role, string? genesysUserId = null)
    {
        var (username, password, employeeId) = await _factory.SeedEmployeeAsync(role);
        await _factory.AssignPrimaryDepartmentAsync(employeeId, await CallCenterAsync());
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

    private static async Task<long[]> ListedIdsAsync(HttpClient client) =>
        [.. (await (await client.GetAsync("/api/pending-customer-interactions?pageSize=200")).Content.ReadFromJsonAsync<AgentHandoffListResultDto>())!
            .Items.Select(i => i.TicketAgentHandoffId)];

    [Theory]
    [InlineData("Phone")]
    [InlineData("LiveChat")]
    public async Task AnEligibleCallCenterAgent_GenesysConfirmedOnTheConversation_ListsTheirWorkThroughTheAssignmentFlow(string channel)
    {
        // The existing answering-agent flow gives the ticket to the confirmed Call Center agent; the work then lists as theirs with no handoff-specific rule.
        var callCenter = await CallCenterAsync();
        var genesysAgentId = "ga-" + Guid.NewGuid().ToString("N");
        var (svc, _) = await ClientAsync(Roles.CsAgent);
        var (agent, agentId) = await ClientAsync(Roles.CsAgent, genesysAgentId);
        var (colleague, _) = await ClientAsync(Roles.CsAgent);

        var conversationId = "conv-" + Guid.NewGuid().ToString("N");
        var created = await svc.PostAsJsonAsync(
            "/api/genesys/tickets", new GenesysInquiryRequest(conversationId, channel, CustomerPhone: "+971500000001", DepartmentId: callCenter));
        var ticketId = (await created.Content.ReadFromJsonAsync<GenesysInquiryAcceptedResponse>())!.TicketId;
        var raised = await svc.PatchAsJsonAsync(
            $"/api/genesys/tickets/{ticketId}",
            new GenesysTicketUpdateRequest(conversationId, Handoff: new GenesysHandoffPart(Required: true, Trigger: "CustomerRequestedHuman")));
        var handoffId = (await raised.Content.ReadFromJsonAsync<GenesysTicketUpdateResponse>())!.TicketAgentHandoffId!.Value;

        await svc.PatchAsJsonAsync(
            $"/api/genesys/tickets/{ticketId}",
            new GenesysTicketUpdateRequest(conversationId, Routing: new GenesysRoutingPart("q-1", "Q", genesysAgentId, "Agent")));

        Assert.Equal(agentId, await _factory.GetTicketCurrentOwnerAsync(ticketId));
        Assert.Contains(handoffId, await ListedIdsAsync(agent));
        Assert.DoesNotContain(handoffId, await ListedIdsAsync(colleague));
        Assert.Equal(HttpStatusCode.Forbidden, (await colleague.PostAsJsonAsync($"/api/pending-customer-interactions/{handoffId}/start", new { })).StatusCode);
    }
}
