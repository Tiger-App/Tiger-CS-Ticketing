using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.Ticketing.Repositories;
using TigerCS.Tests.Ticketing.Dashboard;

namespace TigerCS.Tests.Ticketing.Integration;

/// <summary>
/// An AI voice ticket that ended unresolved and sits unowned in the Call Center queue (no eligible agent yet) must be visible and CLAIMABLE as real SQL, while the AI Agent
/// stays recorded on it as history - and a live AI conversation must still NOT be claimable.
/// </summary>
public sealed class VoiceFollowUpClaimableSqliteTests : IDisposable
{
    private readonly DashboardSqliteFixture _db = new(enforceForeignKeys: false);
    private static DateTime Now => DashboardSqliteFixture.Now;

    public void Dispose() => _db.Dispose();

    private long AiTicket(bool ended, bool flagged)
    {
        using var context = _db.CreateContext();
        var ticket = _db.AddTicket(context, _db.CustomerServiceId);
        ticket.AssignToAiAgent(Guid.NewGuid());
        var call = TicketInteraction.CreateFromGenesys(
            ticket.TicketId, WellKnownChannels.Phone, "+971500000000", "conv-" + Guid.NewGuid().ToString("N")[..12], calledNumber: null, genesysQueueId: null,
            genesysQueueName: null, genesysAgentId: null, genesysAgentName: null, interactionStartedAtUtc: Now.AddMinutes(-30), direction: "Inbound",
            createdAtUtc: Now.AddMinutes(-30), isOriginatingInteraction: true, genesysServiceRequestId: Guid.NewGuid().ToString("N")[..8], requiresHumanFollowUp: flagged);
        if (ended)
        {
            call.End(Now.AddMinutes(-20), "CustomerDisconnect", receivedAtUtc: Now.AddMinutes(-10));
        }

        context.TicketInteractions.Add(call);
        context.SaveChanges();
        return ticket.TicketId;
    }

    [Fact]
    public async Task AnEndedFlaggedAiTicket_WithNoOwner_IsClaimable_AndKeepsTheAiAgentAsHistory()
    {
        var id = AiTicket(ended: true, flagged: true);
        using var context = _db.CreateContext();

        Assert.Equal(TicketClaimStatus.Available, await new TicketClaimPool(context).GetStatusAsync(id));
        var stored = context.Tickets.Single(t => t.TicketId == id);
        Assert.Null(stored.CurrentOwnerEmployeeId);
        Assert.NotNull(stored.AiAgentOwnerEmployeeId);                                         // AI history preserved
    }

    [Fact]
    public async Task ALiveUnflaggedAiConversation_IsStillNotClaimable()
    {
        var id = AiTicket(ended: false, flagged: false);
        using var context = _db.CreateContext();

        Assert.Equal(TicketClaimStatus.ActiveAiConversation, await new TicketClaimPool(context).GetStatusAsync(id));
    }
}
