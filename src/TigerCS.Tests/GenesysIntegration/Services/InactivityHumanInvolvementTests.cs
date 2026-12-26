using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.GenesysIntegration.Services;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Tests.GenesysIntegration.Fakes;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// The chatbot inactivity job closes only confirmed AI-only conversations that are waiting on the customer. Evidence of a person anywhere on
/// the ticket, mapped to a TigerCS user or not, keeps it open; ringing, automatic assignment and bot identities are not read as participation;
/// real customer messages restart the clock; unknown states stay open; and late, repeated or concurrent events cannot turn that around.
/// </summary>
public class InactivityHumanInvolvementTests
{
    private static readonly Guid ServiceAccount = Guid.NewGuid();
    private const string Skipped = "ChatbotInactivityCloseSkippedHumanActive";

    private sealed record Chat(GenesysServiceFixture F, long TicketId, string Conv)
    {
        public TicketInteraction Interaction => F.InteractionFor(Conv)!;
        public Ticket Ticket => F.Tickets.All.Single(t => t.TicketId == TicketId);
    }

    private static async Task<Chat> IngestAsync(
        string conv = "conv-hi", GenesysChannel channel = GenesysChannel.WebsiteChat, string code = "CS", bool botSpoke = true, GenesysServiceFixture? fixture = null)
    {
        var f = fixture ?? new GenesysServiceFixture();
        var (department, _) = f.SeedGenesysDepartment(code == "CC" ? "Call Center" : "Customer Service", code);
        var result = await f.Ingestion.IngestAsync(
            ServiceAccount, new GenesysInquiryDto(conv, channel, CustomerPhone: "+971500000001", DepartmentId: department.DepartmentId));
        Assert.Equal(GenesysIngestionOutcome.TicketCreated, result.Outcome);
        var chat = new Chat(f, result.Ticket!.TicketId, conv);
        if (botSpoke)
        {
            await SayAsync(chat, "VirtualAgent", "bot-1");
        }

        return chat;
    }

    private static Task<GenesysTranscriptAppendResult> SayAsync(Chat c, string sender, string id, string? senderId = null, DateTime? sentAtUtc = null) =>
        c.F.ConversationEnd.AppendTranscriptAsync(
            ServiceAccount, c.Conv,
            [new GenesysTranscriptMessageDto(sender, sentAtUtc ?? c.F.Clock.GetUtcNow().UtcDateTime, "text " + id, ExternalMessageId: id, SenderId: senderId)],
            ticketId: c.TicketId);

    private static async Task UpdateAsync(Chat c, GenesysTicketUpdateDto dto)
    {
        var result = await c.F.TicketUpdate.UpdateAsync(ServiceAccount, c.TicketId, dto);
        Assert.Equal(GenesysTicketUpdateOutcome.Applied, result.Outcome);
    }

    private static async Task<List<ChatbotInactivityCloseOutcome>> RunJobAsync(GenesysServiceFixture f)
    {
        var outcomes = new List<ChatbotInactivityCloseOutcome>();
        foreach (var id in await f.InactivityClose.ListDueAsync())
        {
            outcomes.Add(await f.InactivityClose.TryCloseAsync(id));
        }

        return outcomes;
    }

    private static async Task<List<ChatbotInactivityCloseOutcome>> AfterSilenceAsync(Chat c)
    {
        c.F.Clock.Advance(TimeSpan.FromMinutes(30));
        return await RunJobAsync(c.F);
    }

    private static void AssertOpen(Chat c)
    {
        Assert.NotEqual(TicketStatus.Closed, c.Ticket.TicketStatus);
        Assert.Empty(c.F.Resolutions.Added);
    }

    private static void AssertClosed(Chat c) => Assert.Equal(TicketStatus.Closed, c.Ticket.TicketStatus);

    // ---- AI-only still closes ----

    [Fact]
    public async Task ConfirmedAiOnlyChat_StillClosesAfterTenMinutes()
    {
        var chat = await IngestAsync();

        Assert.Equal([ChatbotInactivityCloseOutcome.Closed], await AfterSilenceAsync(chat));
        AssertClosed(chat);
    }

    [Fact]
    public async Task ConfiguredBotIdentities_AreNotPeople_AsRoutingOrHandlingAgent()
    {
        var f = new GenesysServiceFixture();
        f.Options.BotAgentIds = ["bot-guid"];
        var chat = await IngestAsync(fixture: f);
        await UpdateAsync(chat, new GenesysTicketUpdateDto(chat.Conv, AgentId: "BOT-GUID", Routing: new GenesysRoutingUpdateDto(AgentId: "bot-guid")));

        Assert.Equal([ChatbotInactivityCloseOutcome.Closed], await AfterSilenceAsync(chat));
        AssertClosed(chat);
    }

    // ---- people ----

    [Fact]
    public async Task AnUnmappedConnectedAgent_KeepsTheTicketOpen_WithoutAssigningOrFlagging()
    {
        var chat = await IngestAsync();
        var assignments = chat.F.TicketAssignments.Added.Count;
        var department = chat.Ticket.CurrentDepartmentId;

        await UpdateAsync(chat, new GenesysTicketUpdateDto(chat.Conv, Routing: new GenesysRoutingUpdateDto(AgentId: "nobody-knows-me")));

        Assert.Empty(await AfterSilenceAsync(chat));
        AssertOpen(chat);
        Assert.Equal(HumanInvolvementKind.Confirmed, (await chat.F.Involvement.EvaluateAsync(chat.Ticket)).Kind);
        Assert.Null(chat.Ticket.CurrentOwnerEmployeeId);
        Assert.Equal(assignments, chat.F.TicketAssignments.Added.Count);
        Assert.Equal(department, chat.Ticket.CurrentDepartmentId);
        Assert.False(chat.Interaction.RequiresHumanFollowUp);
    }

    [Fact]
    public async Task ARingingOrNamedAgent_IsNotConfirmedParticipation_ButTheStateIsUnknownSoTheTicketStaysOpen()
    {
        var chat = await IngestAsync();
        await UpdateAsync(chat, new GenesysTicketUpdateDto(chat.Conv, AgentId: "ringing-agent"));

        var involvement = await chat.F.Involvement.EvaluateAsync(chat.Ticket);

        Assert.Equal(HumanInvolvementKind.Unknown, involvement.Kind);
        Assert.Empty(await AfterSilenceAsync(chat));
        AssertOpen(chat);
        Assert.False(chat.Interaction.RequiresHumanFollowUp);
        Assert.DoesNotContain(chat.F.Audit.Entries, e => e.Action == TicketHumanInvolvementEvaluator.ParticipationConfirmedAction);
    }

    [Fact]
    public async Task AHumanLineOnAnotherInteractionOfTheSameTicket_ProtectsTheWholeTicket()
    {
        var chat = await IngestAsync();
        var sibling = TicketInteraction.CreateFromGenesys(
            chat.TicketId, chat.Interaction.ChannelId, "+971500000001", "conv-earlier", null, null, null, null, null, null, null, chat.F.Clock.GetUtcNow().UtcDateTime);
        await chat.F.Interactions.AddAsync(sibling);
        await chat.F.Conversations.AddMessageAsync(new TicketInteractionMessage(
            sibling.TicketInteractionId, 1, InteractionMessageSender.HumanAgent, "A person", null, chat.F.Clock.GetUtcNow().UtcDateTime, "Hello", "h1"));

        Assert.Equal([ChatbotInactivityCloseOutcome.Excluded], await AfterSilenceAsync(chat));

        AssertOpen(chat);
        Assert.Null(chat.Interaction.LastCustomerInteractionAtUtc);
        Assert.Contains("Reason=HumanAgentActive", Assert.Single(chat.F.Audit.Entries, e => e.Action == Skipped).AfterValue);
    }

    [Fact]
    public async Task AHumanLine_StopsTheClocksOfEveryInteractionOfTheTicket()
    {
        var chat = await IngestAsync();
        var sibling = TicketInteraction.CreateFromGenesys(
            chat.TicketId, chat.Interaction.ChannelId, "+971500000001", "conv-second", null, null, null, null, null, null, null, chat.F.Clock.GetUtcNow().UtcDateTime);
        sibling.StartTrackingCustomerInteraction(chat.F.Clock.GetUtcNow().UtcDateTime, ServiceAccount);
        await chat.F.Interactions.AddAsync(sibling);

        await SayAsync(chat, "HumanAgent", "h1");

        Assert.Null(sibling.LastCustomerInteractionAtUtc);
        Assert.Null(chat.Interaction.LastCustomerInteractionAtUtc);
    }

    [Fact]
    public async Task AVoiceCallAnsweredByAnUnmappedAgent_IsNotClosedByTheFiveMinuteRule()
    {
        var chat = await IngestAsync(channel: GenesysChannel.Phone, code: "CC", botSpoke: false);
        await UpdateAsync(chat, new GenesysTicketUpdateDto(chat.Conv, AwaitingCustomerReply: true));
        await UpdateAsync(chat, new GenesysTicketUpdateDto(chat.Conv, Routing: new GenesysRoutingUpdateDto(AgentId: "unmapped-voice-agent")));

        Assert.Empty(await AfterSilenceAsync(chat));
        AssertOpen(chat);
    }

    [Fact]
    public async Task ACompletedOrCancelledHandoff_StillProtects()
    {
        var chat = await IngestAsync();
        await chat.F.AgentHandoff.RequestAsync(ServiceAccount, new GenesysHandoffRequestDto(chat.Conv, AgentAvailable: false, Reason: "person please"));
        await chat.F.AgentHandoff.CancelAsync(ServiceAccount, new GenesysHandoffCancellationDto(chat.Conv, "resolved itself"));

        Assert.Empty(await AfterSilenceAsync(chat));
        AssertOpen(chat);
        Assert.NotEqual(HumanInvolvementKind.AiOnly, (await chat.F.Involvement.EvaluateAsync(chat.Ticket)).Kind);
    }

    // ---- customer messages ----

    [Fact]
    public async Task ACustomerLine_RestartsTheClock_AndARedeliveryDoesNot()
    {
        var chat = await IngestAsync();
        chat.F.Clock.Advance(TimeSpan.FromMinutes(8));
        await SayAsync(chat, "Customer", "c1");
        var restarted = chat.Interaction.LastCustomerInteractionAtUtc;
        Assert.Equal(chat.F.Clock.GetUtcNow().UtcDateTime, restarted);

        chat.F.Clock.Advance(TimeSpan.FromMinutes(5));
        await SayAsync(chat, "Customer", "c1");
        Assert.Equal(restarted, chat.Interaction.LastCustomerInteractionAtUtc);

        await SayAsync(chat, "VirtualAgent", "bot-2");
        Assert.Empty(await RunJobAsync(chat.F));
        chat.F.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal([ChatbotInactivityCloseOutcome.Closed], await RunJobAsync(chat.F));
    }

    [Fact]
    public async Task ACustomerLine_CancelsTheRunningBotQuestionTimer()
    {
        var chat = await IngestAsync(code: "CC", botSpoke: false);
        await UpdateAsync(chat, new GenesysTicketUpdateDto(chat.Conv, AwaitingCustomerReply: true));
        chat.F.Clock.Advance(TimeSpan.FromMinutes(1));

        await SayAsync(chat, "Customer", "c1");

        Assert.Null(chat.Interaction.AwaitingCustomerReplySinceUtc);
        Assert.Empty(await AfterSilenceAsync(chat));
        AssertOpen(chat);
    }

    [Fact]
    public async Task ADelayedAwaitingReplyFlag_AfterTheCustomerAlreadyAnswered_DoesNotCloseTheTicket()
    {
        var chat = await IngestAsync(code: "CC");
        await SayAsync(chat, "Customer", "c1");
        await UpdateAsync(chat, new GenesysTicketUpdateDto(chat.Conv, AwaitingCustomerReply: true));

        Assert.Equal([ChatbotInactivityCloseOutcome.LeftOpenUnknown], await AfterSilenceAsync(chat));
        AssertOpen(chat);
    }

    // ---- unknown states ----

    [Theory]
    [InlineData(null)]
    [InlineData("Customer")]
    public async Task SilenceWithNoEvidenceTheBotIsWaiting_LeavesTheTicketOpen(string? lastSender)
    {
        var chat = await IngestAsync(botSpoke: false);
        if (lastSender is not null)
        {
            await SayAsync(chat, lastSender, "x1");
        }

        Assert.Equal([ChatbotInactivityCloseOutcome.LeftOpenUnknown], await AfterSilenceAsync(chat));
        AssertOpen(chat);
    }

    [Fact]
    public async Task ABotLineDeliveredLate_MakesAnUnknownConversationEligible()
    {
        var chat = await IngestAsync(botSpoke: false);
        Assert.Equal([ChatbotInactivityCloseOutcome.LeftOpenUnknown], await AfterSilenceAsync(chat));

        await SayAsync(chat, "VirtualAgent", "late");

        Assert.Equal([ChatbotInactivityCloseOutcome.Closed], await RunJobAsync(chat.F));
    }

    [Fact]
    public async Task UnknownConversations_DoNotFillTheBatchAndStarveEligibleOnes()
    {
        var f = new GenesysServiceFixture();
        for (var n = 0; n < ChatbotInactivityCloseAppService.BatchSize + 1; n++)
        {
            var silent = TicketInteraction.CreateFromGenesys(
                10_000 + n, 1, null, $"silent-{n}", null, null, null, null, null, null, null, f.Clock.GetUtcNow().UtcDateTime);
            silent.StartTrackingCustomerInteraction(f.Clock.GetUtcNow().UtcDateTime, ServiceAccount);
            await f.Interactions.AddAsync(silent);
        }

        f.Clock.Advance(TimeSpan.FromMinutes(1));
        var chat = await IngestAsync(fixture: f);
        f.Clock.Advance(TimeSpan.FromMinutes(11));

        Assert.Contains(chat.Interaction.TicketInteractionId, await f.InactivityClose.ListDueAsync());
    }

    // ---- delayed, duplicate, out of order, concurrent ----

    [Fact]
    public async Task EvidenceArrivingBetweenTheDecisionAndTheCommit_AbortsTheClosure()
    {
        var chat = await IngestAsync();
        chat.F.Clock.Advance(TimeSpan.FromMinutes(11));
        var candidate = Assert.Single(await chat.F.InactivityClose.ListDueAsync());

        // Written straight to the stores, as another request's committed rows would appear to the closing transaction.
        chat.F.UnitOfWork.BeforeNextTransaction = () => chat.F.Conversations.AddMessageAsync(new TicketInteractionMessage(
            candidate, 2, InteractionMessageSender.HumanAgent, "A person", null, chat.F.Clock.GetUtcNow().UtcDateTime, "Wait", "race"));

        Assert.Equal(ChatbotInactivityCloseOutcome.LostRace, await chat.F.InactivityClose.TryCloseAsync(candidate));
        Assert.DoesNotContain(chat.F.Outbox.Committed, m => m.EventType == "TicketClosed");
        Assert.Null(chat.Interaction.InactivityClosedAtUtc);
    }

    [Fact]
    public async Task ACustomerLineStoredBetweenTheDecisionAndTheCommit_AbortsTheClosure()
    {
        var chat = await IngestAsync();
        chat.F.Clock.Advance(TimeSpan.FromMinutes(11));
        var candidate = Assert.Single(await chat.F.InactivityClose.ListDueAsync());
        chat.F.UnitOfWork.BeforeNextTransaction = () => chat.F.Conversations.AddMessageAsync(new TicketInteractionMessage(
            candidate, 2, InteractionMessageSender.Customer, "Customer", null, chat.F.Clock.GetUtcNow().UtcDateTime, "Still here", "race"));

        Assert.Equal(ChatbotInactivityCloseOutcome.LostRace, await chat.F.InactivityClose.TryCloseAsync(candidate));
        Assert.DoesNotContain(chat.F.Outbox.Committed, m => m.EventType == "TicketClosed");
    }

    [Fact]
    public async Task EventsReachingAnAutoClosedTicket_ChangeNothing_HoweverLateOrRepeated()
    {
        var chat = await IngestAsync();
        Assert.Equal([ChatbotInactivityCloseOutcome.Closed], await AfterSilenceAsync(chat));
        var history = chat.F.StatusHistory.Added.Count;

        for (var i = 0; i < 2; i++)
        {
            await SayAsync(chat, "Customer", "late-c");
            await SayAsync(chat, "HumanAgent", "late-h");
            await chat.F.TicketUpdate.UpdateAsync(ServiceAccount, chat.TicketId,
                new GenesysTicketUpdateDto(chat.Conv, AwaitingCustomerReply: true, Routing: new GenesysRoutingUpdateDto(AgentId: "late-agent")));
        }

        Assert.Empty(await RunJobAsync(chat.F));
        AssertClosed(chat);
        Assert.Equal(history, chat.F.StatusHistory.Added.Count);
        Assert.Single(chat.F.Resolutions.Added);
    }

    [Fact]
    public async Task RepeatedConnectedEventsForAnUnmappedAgent_AuditOnce()
    {
        var chat = await IngestAsync();
        for (var i = 0; i < 3; i++)
        {
            await UpdateAsync(chat, new GenesysTicketUpdateDto(chat.Conv, Routing: new GenesysRoutingUpdateDto(AgentId: "nobody")));
        }

        Assert.Single(chat.F.Audit.Entries, e => e.Action == TicketHumanInvolvementEvaluator.ParticipationConfirmedAction);
    }
}
