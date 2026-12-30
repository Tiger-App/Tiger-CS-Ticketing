using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Api.Controllers;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.IdentityAndAccess.Integration;

namespace TigerCS.Tests.GenesysIntegration.Integration;

/// <summary>
/// NON-PHONE channels: a valid, mapped and eligible top-level <c>agentId</c> on <c>PATCH /api/genesys/tickets/{id}</c> assigns the ticket by
/// itself (tickets 6358 and 6361), over real HTTP - on a real SQL Server when <c>TIGERCS_TEST_SQL_SERVER</c> is set, in memory otherwise.
/// First Response stays separate: an agentId alone never records it, and Phone keeps treating a top-level agentId as an offer.
/// </summary>
public sealed class MessagingAgentIdAssignmentEndpointTests : IAsyncLifetime
{
    private readonly string? _master = Environment.GetEnvironmentVariable("TIGERCS_TEST_SQL_SERVER");
    private readonly string _database = $"TigerCsAgentId_{Guid.NewGuid():N}";
    private readonly string _esraaGenesysId = Guid.NewGuid().ToString();
    private TigerCsApiFactory _factory = null!;
    private HttpClient _genesys = null!;
    private Guid _esraa;
    private int _callCenter;
    private int _department;

    public async Task InitializeAsync()
    {
        string? connectionString = null;
        if (!string.IsNullOrWhiteSpace(_master))
        {
            await ExecuteOnMasterAsync($"CREATE DATABASE [{_database}]");
            connectionString = new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;
            await using var db = new TigerCsDbContext(new DbContextOptionsBuilder<TigerCsDbContext>().UseSqlServer(connectionString).Options);
            await db.Database.MigrateAsync();
        }

        _factory = new TigerCsApiFactory { SqlServerConnectionString = connectionString };
        _ = _factory.CreateClient();
        await _factory.SeedPrioritiesAsync();
        _callCenter = await _factory.CreateDepartmentAsync("Call Center", "CC");
        _department = await _factory.CreateDepartmentAsync("Messaging " + Guid.NewGuid(), Guid.NewGuid().ToString("N")[..8]);
        _esraa = await AgentAsync(_esraaGenesysId);

        var (username, password, _) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        _genesys = _factory.CreateClient();
        var login = await (await _genesys.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(username, password)))
            .Content.ReadFromJsonAsync<LoginResponseDto>();
        _genesys.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
    }

    public async Task DisposeAsync()
    {
        _factory.Dispose();
        if (!string.IsNullOrWhiteSpace(_master))
        {
            SqlConnection.ClearAllPools();
            await ExecuteOnMasterAsync($"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]");
        }
    }

    private async Task ExecuteOnMasterAsync(string sql)
    {
        await using var connection = new SqlConnection(_master);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Guid> AgentAsync(string genesysUserId)
    {
        var (_, _, employeeId) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        await _factory.AssignPrimaryDepartmentAsync(employeeId, _callCenter);
        await _factory.MapGenesysAgentAsync(employeeId, genesysUserId);
        return employeeId;
    }

    private async Task<(long TicketId, string ConversationId)> CreateAsync(string channel = "LiveChat")
    {
        var conversationId = Guid.NewGuid().ToString();
        var response = await _genesys.PostAsJsonAsync("/api/genesys/tickets", new GenesysInquiryRequest(
            conversationId, channel, CustomerPhone: "+971500000011", CustomerName: "Customer", DepartmentId: _department));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return ((await response.Content.ReadFromJsonAsync<GenesysInquiryAcceptedResponse>())!.TicketId, conversationId);
    }

    private async Task PatchAsync(long ticketId, GenesysTicketUpdateRequest request) =>
        Assert.Equal(HttpStatusCode.OK, (await _genesys.PatchAsJsonAsync($"/api/genesys/tickets/{ticketId}", request)).StatusCode);

    private GenesysTicketUpdateRequest AgentOnly(string conversationId, string? genesysId = null) =>
        new(conversationId, AgentId: genesysId ?? _esraaGenesysId, AgentName: "Esraa");

    private GenesysTicketUpdateRequest Reply(string conversationId) =>
        new(conversationId, Transcript:
        [
            new GenesysTranscriptMessageRequest("HumanAgent", DateTime.UtcNow, "How can I help?", "Esraa", _esraaGenesysId, "m-" + Guid.NewGuid())
        ]);

    private async Task<(Ticket Ticket, List<WorkflowEventType> Events, List<string> Actions)> StateAsync(long ticketId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        var id = ticketId.ToString();
        return (
            await db.Tickets.AsNoTracking().SingleAsync(t => t.TicketId == ticketId),
            await db.TicketWorkflowEvents.AsNoTracking().Where(e => e.TicketId == ticketId).Select(e => e.EventType).ToListAsync(),
            await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id).Select(a => a.Action).ToListAsync());
    }

    private void AssertAssignedToEsraa((Ticket Ticket, List<WorkflowEventType> Events, List<string> Actions) state)
    {
        Assert.Equal(_esraa, state.Ticket.CurrentOwnerEmployeeId);
        Assert.Equal(_callCenter, state.Ticket.CurrentDepartmentId);
        Assert.Single(state.Events, e => e == WorkflowEventType.TicketTransferred);
        Assert.Single(state.Actions, a => a == "AssignOnAnswer");
    }

    [Theory]
    [InlineData("LiveChat")]
    [InlineData("WhatsApp")]
    [InlineData("Instagram")]
    public async Task Ticket6361_TopLevelAgentIdAlone_AssignsTheAgent_WithoutFirstResponse_AndARedeliveryChangesNothing(string channel)
    {
        var (ticketId, conversationId) = await CreateAsync(channel);

        await PatchAsync(ticketId, AgentOnly(conversationId));
        await PatchAsync(ticketId, AgentOnly(conversationId));

        var state = await StateAsync(ticketId);
        AssertAssignedToEsraa(state);
        Assert.Null(state.Ticket.FirstHumanResponseAtUtc);
        Assert.DoesNotContain("RecordFirstResponse", state.Actions);
        Assert.NotEqual(TicketStatus.Closed, state.Ticket.TicketStatus);
    }

    [Fact]
    public async Task Ticket6358_AgentIdThenHumanReply_AssignsOnce_AndOnlyTheReplyRecordsFirstResponse()
    {
        var (ticketId, conversationId) = await CreateAsync();

        await PatchAsync(ticketId, AgentOnly(conversationId));
        var afterAgentId = await StateAsync(ticketId);
        AssertAssignedToEsraa(afterAgentId);
        Assert.Null(afterAgentId.Ticket.FirstHumanResponseAtUtc);

        await PatchAsync(ticketId, Reply(conversationId));

        var state = await StateAsync(ticketId);
        AssertAssignedToEsraa(state);
        Assert.NotNull(state.Ticket.FirstHumanResponseAtUtc);
    }

    [Fact]
    public async Task AgentIdOnTheEndUpdate_StillAssigns_AndLeavesTheTicketOpen()
    {
        var (ticketId, conversationId) = await CreateAsync();

        await PatchAsync(ticketId, AgentOnly(conversationId) with { Ended = new GenesysConversationEndPart(DateTime.UtcNow, "Disconnect") });

        var state = await StateAsync(ticketId);
        AssertAssignedToEsraa(state);
        Assert.NotEqual(TicketStatus.Closed, state.Ticket.TicketStatus);
    }

    [Fact]
    public async Task ALaterTopLevelAgentId_NeverTakesTheTicketFromItsOwner_ButAConnectedRoutingAgentStillTransfersIt()
    {
        var otherId = Guid.NewGuid().ToString();
        var other = await AgentAsync(otherId);
        var (ticketId, conversationId) = await CreateAsync();
        await PatchAsync(ticketId, AgentOnly(conversationId));

        await PatchAsync(ticketId, AgentOnly(conversationId, otherId));
        Assert.Equal(_esraa, (await StateAsync(ticketId)).Ticket.CurrentOwnerEmployeeId);

        await PatchAsync(ticketId, new GenesysTicketUpdateRequest(conversationId, Routing: new GenesysRoutingPart(AgentId: otherId)));
        Assert.Equal(other, (await StateAsync(ticketId)).Ticket.CurrentOwnerEmployeeId);

        await PatchAsync(ticketId, AgentOnly(conversationId));   // a late mention of the earlier agent
        Assert.Equal(other, (await StateAsync(ticketId)).Ticket.CurrentOwnerEmployeeId);
    }

    [Fact]
    public async Task ADifferentConnectedRoutingAgent_WinsOverTheTopLevelAgentId()
    {
        var otherId = Guid.NewGuid().ToString();
        var other = await AgentAsync(otherId);
        var (ticketId, conversationId) = await CreateAsync();

        await PatchAsync(ticketId, AgentOnly(conversationId) with { Routing = new GenesysRoutingPart(AgentId: otherId) });

        Assert.Equal(other, (await StateAsync(ticketId)).Ticket.CurrentOwnerEmployeeId);
    }

    [Fact]
    public async Task AnUnmappedRoutingAgent_DoesNotHideAnEligibleTopLevelAgentId()
    {
        var (ticketId, conversationId) = await CreateAsync();

        await PatchAsync(ticketId, AgentOnly(conversationId) with { Routing = new GenesysRoutingPart(AgentId: Guid.NewGuid().ToString()) });

        var state = await StateAsync(ticketId);
        AssertAssignedToEsraa(state);
        Assert.DoesNotContain(WorkflowEventType.ManualAssignmentRequired, state.Events);
    }

    [Fact]
    public async Task AnUnmappedOrIneligibleTopLevelAgentId_ChangesNothing()
    {
        var ineligibleId = Guid.NewGuid().ToString();
        var (_, _, notInCallCenter) = await _factory.SeedEmployeeAsync(Roles.CsAgent);
        await _factory.MapGenesysAgentAsync(notInCallCenter, ineligibleId);

        foreach (var agentId in new[] { Guid.NewGuid().ToString(), ineligibleId })
        {
            var (ticketId, conversationId) = await CreateAsync();

            await PatchAsync(ticketId, AgentOnly(conversationId, agentId));

            var state = await StateAsync(ticketId);
            Assert.Null(state.Ticket.CurrentOwnerEmployeeId);
            Assert.Equal(_department, state.Ticket.CurrentDepartmentId);
            Assert.DoesNotContain(WorkflowEventType.TicketTransferred, state.Events);
        }
    }

    [Fact]
    public async Task Phone_ATopLevelAgentIdIsStillOnlyAnOffer()
    {
        var (ticketId, conversationId) = await CreateAsync("Phone");

        await PatchAsync(ticketId, AgentOnly(conversationId));

        var state = await StateAsync(ticketId);
        Assert.Null(state.Ticket.CurrentOwnerEmployeeId);
        Assert.DoesNotContain("AssignOnAnswer", state.Actions);
    }
}
