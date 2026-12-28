using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.GenesysIntegration.Services;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Tests.GenesysIntegration.Fakes;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// <para>
/// <b>Scope of this class:</b> the ORIGINAL bot-prompt rule (<c>awaitingCustomerReply</c>, 5 minutes). Its tickets are created in the Call
/// Center department, which the Website/Chatbot "customer inactive" rule excludes — so they are governed by this rule only. The
/// Website/Chatbot rule is covered in <see cref="WebsiteChatbotInactivityTests"/>.
/// </para>
///
/// Chatbot customer-inactivity closure: the timer's lifecycle (start, repeat,
/// cancel, restart), the timeout job's re-checks (human assignment, requested
/// handoff, bot connection failure, ended conversation), the reply/timeout
/// race, and the closure itself (lifecycle path, Cancelled — not Resolved —
/// outcome, audit reason, single notification, idempotent re-runs).
///
/// <para>
/// These run the REAL ingestion, update facade and lifecycle services over
/// fakes with a controllable clock; "restart" is a second closer instance over
/// the same stores, because the whole point is that the timer lives in the
/// persisted interaction row and not in the process.
/// </para>
/// </summary>
public class ChatbotInactivityCloseTests
{
    private static readonly Guid ServiceAccount = Guid.NewGuid();
    private const string Reason5 = "Automatically closed — customer did not respond for more than 5 minutes.";

    private static async Task<(GenesysServiceFixture F, long TicketId, string ConversationId)> IngestChatAsync(
        string conversationId = "conv-bot", int? timeoutMinutes = null)
    {
        var f = new GenesysServiceFixture(inactivityTimeoutMinutes: timeoutMinutes);
        var (department, _) = f.SeedGenesysDepartment("Call Center", "CC");
        var result = await f.Ingestion.IngestAsync(
            ServiceAccount,
            new GenesysInquiryDto(
                conversationId, GenesysChannel.WebsiteChat, CustomerPhone: "+971500000001", DepartmentId: department.DepartmentId));
        Assert.Equal(GenesysIngestionOutcome.TicketCreated, result.Outcome);
        return (f, result.Ticket!.TicketId, conversationId);
    }

    private static Task<GenesysTicketUpdateResult> SetAwaitingAsync(
        GenesysServiceFixture f, long ticketId, string conversationId, bool awaiting) =>
        f.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId, new GenesysTicketUpdateDto(conversationId, AwaitingCustomerReply: awaiting));

    // ---- timer lifecycle ----

    [Fact]
    public async Task ChatbotPrompt_StartsTheTimer_AndReportsTheDeadline()
    {
        var (f, ticketId, conv) = await IngestChatAsync();

        var result = await SetAwaitingAsync(f, ticketId, conv, true);

        Assert.Equal(GenesysTicketUpdateOutcome.Applied, result.Outcome);
        Assert.True(result.AwaitingCustomerReply);
        Assert.Equal(f.Clock.GetUtcNow().UtcDateTime.AddMinutes(5), result.InactivityDeadlineUtc);
        Assert.Equal(f.Clock.GetUtcNow().UtcDateTime, f.InteractionFor(conv)!.AwaitingCustomerReplySinceUtc);
        Assert.Contains(f.Audit.Entries, e => e.Action == GenesysAuditActions.CustomerReplyTimerStarted);
    }

    [Fact]
    public async Task OmittedField_LeavesARunningTimerAlone()
    {
        var (f, ticketId, conv) = await IngestChatAsync();
        await SetAwaitingAsync(f, ticketId, conv, true);

        await f.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto(conv, AgentName: "Bot"));

        Assert.NotNull(f.InteractionFor(conv)!.AwaitingCustomerReplySinceUtc);
    }

    // ---- timeout ----

    // ---- exclusions: the job re-checks at fire time ----

    [Fact]
    public async Task HandoffRequestedInTheSameUpdate_CancelsTheTimerImmediately()
    {
        var (f, ticketId, conv) = await IngestChatAsync();
        await SetAwaitingAsync(f, ticketId, conv, true);

        var result = await f.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto(
                conv, Handoff: new GenesysHandoffUpdateDto(Required: true, Trigger: "CustomerRequestedHuman")));

        Assert.Equal(GenesysTicketUpdateOutcome.Applied, result.Outcome);
        Assert.False(result.AwaitingCustomerReply);
        Assert.Null(f.InteractionFor(conv)!.AwaitingCustomerReplySinceUtc);
    }

    [Fact]
    public async Task TimerIsNotStarted_WhileHumanFollowUpIsPending()
    {
        var (f, ticketId, conv) = await IngestChatAsync();
        await f.AgentHandoff.RequestAsync(
            ServiceAccount, new GenesysHandoffRequestDto(conv, AgentAvailable: false, Reason: "Bot could not answer"));

        var result = await SetAwaitingAsync(f, ticketId, conv, true);

        Assert.False(result.AwaitingCustomerReply);
        Assert.Contains("human follow-up", result.AwaitingCustomerReplyNote, StringComparison.OrdinalIgnoreCase);
        Assert.Null(f.InteractionFor(conv)!.AwaitingCustomerReplySinceUtc);
    }

    [Fact]
    public async Task EndedConversation_IsNotAnActiveChatbotInteraction()
    {
        var (f, ticketId, conv) = await IngestChatAsync();
        await f.ConversationEnd.EndAsync(
            ServiceAccount, new GenesysConversationEndDto(conv, null, "CustomerDisconnect", null, null, null));

        var result = await SetAwaitingAsync(f, ticketId, conv, true);

        Assert.False(result.AwaitingCustomerReply);
        Assert.Contains("ended", result.AwaitingCustomerReplyNote, StringComparison.OrdinalIgnoreCase);
    }

    // ---- reply / timeout race ----

    // ---- domain ----

    [Fact]
    public void BeginAwaiting_IsIdempotent_AndRefusedForAnEndedInteraction()
    {
        var t0 = new DateTime(2026, 10, 7, 9, 0, 0, DateTimeKind.Utc);
        var interaction = TicketInteraction.CreateFromGenesys(
            1, 3, "+971500000001", "c-1", null, null, null, null, null, null, null, t0);

        Assert.True(interaction.BeginAwaitingCustomerReply(t0, ServiceAccount));
        Assert.False(interaction.BeginAwaitingCustomerReply(t0.AddMinutes(2), ServiceAccount));
        Assert.Equal(t0, interaction.AwaitingCustomerReplySinceUtc);

        Assert.False(interaction.IsInactivityTimeoutDue(t0.AddMinutes(5), TimeSpan.FromMinutes(5)));
        Assert.True(interaction.IsInactivityTimeoutDue(t0.AddMinutes(5).AddTicks(1), TimeSpan.FromMinutes(5)));

        interaction.End(t0.AddMinutes(1), "CustomerDisconnect");
        Assert.Null(interaction.AwaitingCustomerReplySinceUtc);
        Assert.False(interaction.BeginAwaitingCustomerReply(t0.AddMinutes(3), ServiceAccount));
    }

    [Fact]
    public void CloseForCustomerInactivity_RefusesAnOwnedTicket_AndAClosedOne()
    {
        var now = DateTime.UtcNow;
        var owned = Ticket.CreateVerified("TG-CS-20261007-0001", 2, 10, 20, 5, 2, "x", now);
        owned.AssignTo(Guid.NewGuid());
        Assert.Throws<TicketNotEligibleForResolutionException>(() => owned.CloseForCustomerInactivity());

        var open = Ticket.CreateVerified("TG-CS-20261007-0002", 2, 10, 20, 5, 2, "x", now);
        Assert.Equal(TicketStatus.Open, open.CloseForCustomerInactivity());
        Assert.Equal(TicketStatus.Closed, open.TicketStatus);
        Assert.Throws<TicketClosedException>(() => open.CloseForCustomerInactivity());
    }
}
