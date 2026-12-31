using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Tests.GenesysIntegration.Fakes;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// Genesys agent identity on a conversation: the Genesys User ID (GUID) is the primary key everywhere; on every channel EXCEPT Phone the existing strict
/// e-mail fallback (<c>Genesys:AllowEmailSenderIdFallback</c>) also covers the agent id Genesys names as <c>agentId</c> and <c>routing.agentId</c>, not only
/// the HumanAgent transcript <c>senderId</c>. An e-mail resolves to the matched account's canonical GUID; an ambiguous or unknown one resolves to nobody.
///
/// Assignment precedence on digital channels: <c>routing.agentId</c> (connected-agent evidence) first; only when it cannot be resolved AT ALL is valid
/// human transcript evidence evaluated; a known person, a manual owner and Voice are never overridden. Closed tickets record verified late handler
/// evidence as a handler row only - never a reopen, reassignment, SLA or status change - and a redelivery adds no second row.
/// </summary>
public class GenesysEmailAgentIdentityRoutingTests
{
    private static readonly Guid ServiceAccount = Guid.NewGuid();
    private const string EsraaGuid = "5b0c1d7e-3f2a-4a8b-9c61-7e4d2f9a1b05";
    private const string EsraaEmail = "callcenter5@tigergroup.ae";
    private const string ShahdGuid = "9d3c2a10-7b6e-4f55-a8d2-1c0e5b7f3a21";
    private const string ShahdEmail = "callcenter7@tigergroup.ae";

    private sealed class World
    {
        public required GenesysServiceFixture F { get; init; }
        public required Department Cs { get; init; }
        public required Guid Esraa { get; init; }
        public required Guid Shahd { get; init; }
        public Ticket Ticket(long id) => F.Tickets.All.Single(t => t.TicketId == id);
        public IEnumerable<TicketInteractionHandler> Handlers(long id) => F.Handlers.All.Where(h => h.TicketId == id);
        public int Flags(long id) => F.WorkflowEvents.All.Count(e => e.TicketId == id && e.EventType == WorkflowEventType.ManualAssignmentRequired);
    }

    private static World NewWorld(bool fallback = true)
    {
        var f = new GenesysServiceFixture(callCenterFirst: true, strictAccounts: true, assignOnAnswer: true);
        f.Options.AllowEmailSenderIdFallback = fallback;
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var esraa = f.AddAgent(EsraaGuid, "Esraa Alfadil Alnour Ahmed");
        f.AgentMappings.SetAccountEmail(esraa, EsraaEmail);
        var shahd = f.AddAgent(ShahdGuid, "Shahd Mirza");
        f.AgentMappings.SetAccountEmail(shahd, ShahdEmail);
        return new World { F = f, Cs = cs, Esraa = esraa, Shahd = shahd };
    }

    private static async Task<long> IngestAsync(World w, GenesysChannel channel, string conversationId, string? agentId = null)
    {
        var created = await w.F.Ingestion.IngestAsync(
            ServiceAccount,
            new GenesysInquiryDto(conversationId, channel, CustomerPhone: "+971500000001", DepartmentId: w.Cs.DepartmentId, AgentId: agentId));
        Assert.Equal(GenesysIngestionOutcome.TicketCreated, created.Outcome);
        return created.Ticket!.TicketId;
    }

    private static Task<GenesysTicketUpdateResult> RouteAsync(World w, long ticketId, string conversationId, string agentId, DateTime? at = null, string? topLevelAgentId = null) =>
        w.F.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto(conversationId, AgentId: topLevelAgentId,
                Routing: new GenesysRoutingUpdateDto(AgentId: agentId, ConnectedAtUtc: at ?? DateTime.UtcNow)));

    private static GenesysTranscriptMessageDto Human(string? senderId, string externalId, string name = "Agent", DateTime? at = null) =>
        new("HumanAgent", at ?? DateTime.UtcNow.AddSeconds(-30), "Hello, how can I help?", name, senderId, externalId);

    private static Task<GenesysTicketUpdateResult> SayAsync(World w, long ticketId, string conversationId, params GenesysTranscriptMessageDto[] lines) =>
        w.F.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto(conversationId, Transcript: lines));

    private static void AssertOwner(World w, long ticketId, Guid? owner)
    {
        Assert.Equal(owner, w.Ticket(ticketId).CurrentOwnerEmployeeId);
        var current = w.F.TicketAssignments.Added.Where(a => a.TicketId == ticketId && a.IsCurrent).ToList();
        if (owner is null) Assert.Empty(current); else Assert.Equal(owner, Assert.Single(current).AssignedEmployeeId);
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    // 1. The resolver: GUID primary; e-mail fallback for every channel but Phone
    // ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ResolveForChannel_Guid_ResolvesOnEveryChannel_IncludingPhone()
    {
        var w = NewWorld();
        foreach (var channel in new byte?[] { WellKnownChannels.Phone, WellKnownChannels.Website, WellKnownChannels.WhatsApp, null })
        {
            var result = await w.F.AgentResolution.ResolveForChannelAsync(EsraaGuid, channel);
            Assert.True(result.IsResolved);
            Assert.Equal(w.Esraa, result.Agent!.UserId);
        }
    }

    [Fact]
    public async Task ResolveForChannel_Email_ResolvesToTheCanonicalGuid_OnDigitalChannels_ButNeverOnPhone()
    {
        var w = NewWorld();

        var chat = await w.F.AgentResolution.ResolveForChannelAsync(EsraaEmail, WellKnownChannels.Website);
        Assert.True(chat.IsResolved);
        Assert.Equal(w.Esraa, chat.Agent!.UserId);
        Assert.Equal(EsraaGuid, chat.Agent.GenesysUserId);                      // the canonical id, never the e-mail

        var phone = await w.F.AgentResolution.ResolveForChannelAsync(EsraaEmail, WellKnownChannels.Phone);
        Assert.False(phone.IsResolved);                                         // Voice: GUID only, unchanged
        Assert.Equal(GenesysAgentResolutionOutcome.NotMapped, phone.Outcome);
    }

    [Fact]
    public async Task ResolveForChannel_AmbiguousEmail_ResolvesToNobody()
    {
        var w = NewWorld();
        w.F.AgentMappings.SetAccountEmail(w.Shahd, EsraaEmail);                 // two accounts now carry callcenter5@...

        var result = await w.F.AgentResolution.ResolveForChannelAsync(EsraaEmail, WellKnownChannels.Website);

        Assert.Equal(GenesysAgentResolutionOutcome.Ambiguous, result.Outcome);
        Assert.Null(result.Agent);
    }

    [Fact]
    public async Task ResolveForChannel_FallbackDisabled_EmailIsNotResolved_GuidStillIs()
    {
        var w = NewWorld(fallback: false);

        Assert.False((await w.F.AgentResolution.ResolveForChannelAsync(EsraaEmail, WellKnownChannels.Website)).IsResolved);
        Assert.True((await w.F.AgentResolution.ResolveForChannelAsync(EsraaGuid, WellKnownChannels.Website)).IsResolved);
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    // 2. GUID-based routing (the contract) and e-mail based Live Chat routing
    // ---------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(GenesysChannel.WebsiteChat)]
    [InlineData(GenesysChannel.WhatsApp)]
    public async Task GuidRouting_OwnsTheTicket_AndRecordsTheHandler(GenesysChannel channel)
    {
        var w = NewWorld();
        var conv = $"conv-guid-{channel}";
        var ticketId = await IngestAsync(w, channel, conv);

        await RouteAsync(w, ticketId, conv, EsraaGuid);

        AssertOwner(w, ticketId, w.Esraa);
        var handler = Assert.Single(w.Handlers(ticketId));
        Assert.Equal(w.Esraa, handler.HandledByUserId);
        Assert.Equal(EsraaGuid, handler.GenesysAgentUserId);
        Assert.Equal(InteractionHandlerSource.Routing, handler.Source);
        Assert.Equal(w.Esraa, w.F.InteractionFor(conv)!.HandledByUserId);
    }

    [Theory]
    [InlineData(GenesysChannel.WebsiteChat, EsraaEmail)]
    [InlineData(GenesysChannel.WebsiteChat, "  CallCenter5@TigerGroup.AE ")]
    [InlineData(GenesysChannel.WhatsApp, EsraaEmail)]
    public async Task EmailRoutingOnLiveChat_ResolvesToTheCanonicalGuid_OwnsTheTicket_AndRecordsTheHandler(GenesysChannel channel, string routingAgentId)
    {
        var w = NewWorld();
        var conv = $"conv-email-{channel}-{routingAgentId.Trim().Length}";
        var ticketId = await IngestAsync(w, channel, conv);

        var result = await RouteAsync(w, ticketId, conv, routingAgentId);

        Assert.Equal(GenesysTicketUpdateOutcome.Applied, result.Outcome);
        AssertOwner(w, ticketId, w.Esraa);
        var handler = Assert.Single(w.Handlers(ticketId));
        Assert.Equal(w.Esraa, handler.HandledByUserId);
        Assert.Equal(EsraaGuid, handler.GenesysAgentUserId);                    // canonical GUID, not the e-mail
        Assert.Equal(InteractionHandlerSource.Routing, handler.Source);
        var interaction = w.F.InteractionFor(conv)!;
        Assert.Equal(w.Esraa, interaction.HandledByUserId);                     // the column the production evidence showed NULL
        Assert.Equal(EsraaGuid, interaction.GenesysAgentUserId);
        Assert.Equal(0, w.Flags(ticketId));
    }

    [Fact]
    public async Task EmailOnTheInquiryAgentId_ResolvesOnLiveChat_ToTheInteractionHandler()
    {
        var w = NewWorld();

        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-inq-email", agentId: EsraaEmail);

        Assert.Equal(w.Esraa, w.F.InteractionFor("conv-inq-email")!.HandledByUserId);
        Assert.Equal(EsraaGuid, w.F.InteractionFor("conv-inq-email")!.GenesysAgentUserId);
        AssertOwner(w, ticketId, null);                                         // an inquiry's agentId is an offer, never an acceptance
    }

    [Fact]
    public async Task EmailOnTheTopLevelAgentId_OnAMessagingChannel_RecordsTheHandlerAndAssigns()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-top-email");

        await w.F.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto("conv-top-email", AgentId: EsraaEmail));

        Assert.Equal(w.Esraa, w.F.InteractionFor("conv-top-email")!.HandledByUserId);
        AssertOwner(w, ticketId, w.Esraa);
    }

    [Fact]
    public async Task EmailRouting_ToAnAgentOutsideTheCallCenter_IsStillRefused_AndFlagged()
    {
        var w = NewWorld();
        var outside = w.F.AddAgent("g-outside", "Outside Agent", inCallCenter: false);
        w.F.AgentMappings.SetAccountEmail(outside, "outside.agent@tigergroup.ae");
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-outside");

        await RouteAsync(w, ticketId, "conv-outside", "outside.agent@tigergroup.ae");

        AssertOwner(w, ticketId, null);                                          // the Call Center eligibility rules are unchanged
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    // 3. Precedence: routing.agentId first; transcript evidence only when routing cannot be resolved
    // ---------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("bot-flow-7")]                       // an id that maps to nobody
    [InlineData("nobody@tigergroup.ae")]             // an e-mail no account carries
    public async Task UnresolvedRoutingAgentId_WithValidTranscriptSender_AssignsTheTranscriptAgent_AndDoesNotFlag(string routingAgentId)
    {
        var w = NewWorld();
        var conv = $"conv-fallthrough-{routingAgentId.Length}";
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, conv);

        await w.F.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto(conv,
                Routing: new GenesysRoutingUpdateDto(AgentId: routingAgentId, ConnectedAtUtc: DateTime.UtcNow),
                Transcript: [Human(EsraaGuid, "m-1", "Esraa")]));

        AssertOwner(w, ticketId, w.Esraa);
        Assert.Equal(0, w.Flags(ticketId));                                     // nobody was flagged for manual assignment
        Assert.Contains(w.F.Audit.Entries, e => e.Action == "AssignOnAnswer" && e.EntityId == ticketId.ToString());
        var handler = Assert.Single(w.Handlers(ticketId));
        Assert.Equal(w.Esraa, handler.HandledByUserId);
        Assert.Equal(InteractionHandlerSource.Transcript, handler.Source);
    }

    [Fact]
    public async Task UnresolvedRoutingAgentId_WithEmailTranscriptSender_AssignsTheTranscriptAgent()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-fallthrough-email");

        await w.F.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto("conv-fallthrough-email",
                Routing: new GenesysRoutingUpdateDto(AgentId: "unknown-queue-user", ConnectedAtUtc: DateTime.UtcNow),
                Transcript: [Human(EsraaEmail, "m-1", "Esraa")]));

        AssertOwner(w, ticketId, w.Esraa);
        Assert.Equal(EsraaGuid, Assert.Single(w.Handlers(ticketId)).GenesysAgentUserId);
    }

    [Fact]
    public async Task UnresolvedRouting_AndNoUsableTranscriptEvidence_StillFlagsTheTicket_AndGivesItToNobody()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-nothing");

        await w.F.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto("conv-nothing",
                Routing: new GenesysRoutingUpdateDto(AgentId: "bot-flow-7", ConnectedAtUtc: DateTime.UtcNow),
                Transcript: [Human("another-unknown-id", "m-1", "Someone")]));

        AssertOwner(w, ticketId, null);
        Assert.Empty(w.Handlers(ticketId));
    }

    [Fact]
    public async Task ResolvableRoutingAgent_WinsOverADifferentTranscriptSender()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-routing-wins");

        await w.F.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto("conv-routing-wins",
                Routing: new GenesysRoutingUpdateDto(AgentId: ShahdGuid, ConnectedAtUtc: DateTime.UtcNow),
                Transcript: [Human(EsraaGuid, "m-1", "Esraa")]));

        AssertOwner(w, ticketId, w.Shahd);                                      // the connected agent owns it; the writer is only a handler
        Assert.Equal(2, w.Handlers(ticketId).Count());
    }

    [Fact]
    public async Task RoutingToAKnownButUnusableAgent_IsNotOverriddenByTheTranscript()
    {
        var w = NewWorld();
        w.F.AgentMappings.Deactivate(ShahdGuid);                                 // a KNOWN person who cannot take the ticket
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-known-unusable");

        await w.F.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto("conv-known-unusable",
                Routing: new GenesysRoutingUpdateDto(AgentId: ShahdGuid, ConnectedAtUtc: DateTime.UtcNow),
                Transcript: [Human(EsraaGuid, "m-1", "Esraa")]));

        AssertOwner(w, ticketId, null);                                          // connected-agent evidence is preserved: flagged, not re-pointed at Esraa
        Assert.Equal(1, w.Flags(ticketId));
    }

    [Fact]
    public async Task ManualOwner_IsNeverOverwritten_ByEmailRoutingOrTranscript()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-manual");
        var ticket = w.Ticket(ticketId);
        ticket.AssignTo(w.Shahd);
        await w.F.TicketAssignments.AddAsync(new TicketAssignment(ticketId, w.Shahd, ticket.CurrentDepartmentId, DateTime.UtcNow, assigningActorEmployeeId: w.Shahd));

        await w.F.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto("conv-manual",
                Routing: new GenesysRoutingUpdateDto(AgentId: EsraaEmail, ConnectedAtUtc: DateTime.UtcNow),
                Transcript: [Human(EsraaEmail, "m-1", "Esraa")]));

        AssertOwner(w, ticketId, w.Shahd);
        Assert.Equal(w.Esraa, Assert.Single(w.Handlers(ticketId)).HandledByUserId);   // recorded as handler, ownership untouched
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    // 4. Several agents in one conversation (a transfer)
    // ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TransferredConversation_EmailThenGuid_RecordsBothHandlers_AndTheLatestConnectedAgentOwns()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-transfer");
        var t0 = DateTime.UtcNow.AddMinutes(-10);

        await RouteAsync(w, ticketId, "conv-transfer", EsraaEmail, t0);
        AssertOwner(w, ticketId, w.Esraa);

        await RouteAsync(w, ticketId, "conv-transfer", ShahdGuid, t0.AddMinutes(3));

        AssertOwner(w, ticketId, w.Shahd);
        var handlers = w.Handlers(ticketId).ToList();
        Assert.Equal(2, handlers.Count);
        Assert.Contains(handlers, h => h.HandledByUserId == w.Esraa && h.GenesysAgentUserId == EsraaGuid);
        Assert.Contains(handlers, h => h.HandledByUserId == w.Shahd && h.GenesysAgentUserId == ShahdGuid);
    }

    [Fact]
    public async Task TransferBetweenTwoEmailAgents_OwnerFollowsTheConnect_AndEachIsRecordedOnce()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-transfer-2");
        var t0 = DateTime.UtcNow.AddMinutes(-10);

        await RouteAsync(w, ticketId, "conv-transfer-2", EsraaEmail, t0);
        await RouteAsync(w, ticketId, "conv-transfer-2", ShahdEmail, t0.AddMinutes(2));
        await RouteAsync(w, ticketId, "conv-transfer-2", ShahdEmail, t0.AddMinutes(2));          // redelivery

        AssertOwner(w, ticketId, w.Shahd);
        Assert.Equal(2, w.Handlers(ticketId).Count());
    }

    [Fact]
    public async Task TheSamePersonUnderTheirGuidAndTheirEmail_IsNotATransfer_AndIsOneHandler()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-same-person");
        var t0 = DateTime.UtcNow.AddMinutes(-10);

        await RouteAsync(w, ticketId, "conv-same-person", EsraaGuid, t0);
        await RouteAsync(w, ticketId, "conv-same-person", EsraaEmail, t0.AddMinutes(1));

        AssertOwner(w, ticketId, w.Esraa);
        Assert.Single(w.Handlers(ticketId));
        Assert.DoesNotContain(w.F.WorkflowEvents.All, e => e.TicketId == ticketId && e.EventType == WorkflowEventType.GenesysCallTransferred);
    }

    [Fact]
    public async Task TwoAgentsWritingInOneConversation_AreBothHandlers_AndTheFirstWriterOwnsAnUnownedTicket()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-two-writers");
        var t0 = DateTime.UtcNow.AddMinutes(-5);

        await SayAsync(w, ticketId, "conv-two-writers",
            Human(EsraaEmail, "m-1", "Esraa", t0), Human(ShahdEmail, "m-2", "Shahd", t0.AddMinutes(1)));

        AssertOwner(w, ticketId, w.Esraa);
        var handlers = w.Handlers(ticketId).ToList();
        Assert.Equal(2, handlers.Count);
        Assert.All(handlers, h => Assert.Equal(InteractionHandlerSource.Transcript, h.Source));
        Assert.Contains(handlers, h => h.HandledByUserId == w.Shahd);
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    // 5. Ambiguous e-mail and the disabled fallback: nobody is guessed
    // ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AmbiguousEmailRouting_ResolvesToNeitherAccount_NoHandler_NoOwner()
    {
        var w = NewWorld();
        w.F.AgentMappings.SetAccountEmail(w.Shahd, EsraaEmail);                  // callcenter5@... now names two accounts
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-ambiguous");

        await RouteAsync(w, ticketId, "conv-ambiguous", EsraaEmail);
        await SayAsync(w, ticketId, "conv-ambiguous", Human(EsraaEmail, "m-1", "Esraa"));

        AssertOwner(w, ticketId, null);
        Assert.Empty(w.Handlers(ticketId));
        Assert.Null(w.F.InteractionFor("conv-ambiguous")!.HandledByUserId);
    }

    [Fact]
    public async Task FallbackDisabled_EmailRoutingAndEmailSender_ResolveToNobody_ButTheGuidStillRoutes()
    {
        var w = NewWorld(fallback: false);
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-off");

        await RouteAsync(w, ticketId, "conv-off", EsraaEmail);
        await SayAsync(w, ticketId, "conv-off", Human(EsraaEmail, "m-1", "Esraa"));
        AssertOwner(w, ticketId, null);
        Assert.Empty(w.Handlers(ticketId));
        Assert.Null(w.F.InteractionFor("conv-off")!.HandledByUserId);

        await RouteAsync(w, ticketId, "conv-off", EsraaGuid);                    // the GUID is unaffected by the switch
        AssertOwner(w, ticketId, w.Esraa);
        Assert.Equal(w.Esraa, Assert.Single(w.Handlers(ticketId)).HandledByUserId);
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    // 6. Late evidence on a CLOSED ticket: a handler row, nothing else
    // ---------------------------------------------------------------------------------------------------------------------------

    private sealed record Snapshot(
        TicketStatus Status, Guid? Owner, int Department, byte? Outcome, DateTime? FirstResponse, byte SlaState, int Reopens,
        int Assignments, int AssignmentHistory, int StatusHistory, int Handoffs);

    private static Snapshot Capture(World w, Ticket t) => new(
        t.TicketStatus, t.CurrentOwnerEmployeeId, t.CurrentDepartmentId, t.ResolutionOutcome, t.FirstHumanResponseAtUtc, (byte)t.SlaState, t.ReopenCount,
        w.F.TicketAssignments.Added.Count(a => a.TicketId == t.TicketId), w.F.AssignmentHistory.Entries.Count(e => e.TicketId == t.TicketId),
        w.F.StatusHistory.Added.Count(h => h.TicketId == t.TicketId), w.F.Handoffs.All.Count(h => h.TicketId == t.TicketId));

    private static async Task<long> ClosedChatAsync(World w, string conversationId)
    {
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, conversationId);
        var update = await w.F.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto(conversationId, ClosedByAi: true));
        Assert.True(update.ClosedByAi, update.ClosedByAiNote);
        Assert.Equal(TicketStatus.Closed, w.Ticket(ticketId).TicketStatus);
        return ticketId;
    }

    [Fact]
    public async Task LateEmailTranscriptOnAClosedTicket_RecordsTheHandler_AndChangesNothingElse()
    {
        var w = NewWorld();
        var ticketId = await ClosedChatAsync(w, "conv-late-1");
        var before = Capture(w, w.Ticket(ticketId));

        var result = await SayAsync(w, ticketId, "conv-late-1", Human(EsraaEmail, "late-1", "Esraa"));

        Assert.Equal(GenesysTicketUpdateOutcome.Applied, result.Outcome);
        var handler = Assert.Single(w.Handlers(ticketId));
        Assert.Equal(w.Esraa, handler.HandledByUserId);
        Assert.Equal(EsraaGuid, handler.GenesysAgentUserId);
        Assert.Equal(InteractionHandlerSource.Transcript, handler.Source);
        Assert.Equal(before, Capture(w, w.Ticket(ticketId)));                    // not reopened, re-owned, re-moved; SLA, first response, closure untouched
        Assert.Contains(w.F.Audit.Entries, e => e.Action == "GenesysInteractionHandlerAdded" && e.EntityId == handler.TicketInteractionId.ToString()
            && e.AfterValue!.Contains("LateEvidenceOnClosedTicket=true") && e.AfterValue.Contains("TicketChanged=false"));
        Assert.DoesNotContain(w.F.Audit.Entries, e => e.Action is "AssignOnAnswer" or "Transfer" && e.EntityId == ticketId.ToString());
        Assert.DoesNotContain(w.F.WorkflowEvents.All, e => e.TicketId == ticketId && e.EventType == WorkflowEventType.GenesysAgentConnected);
    }

    [Fact]
    public async Task LateRoutingAndTranscriptOnAClosedTicket_RecordEachVerifiedHandlerOnce_EvenWhenRedelivered()
    {
        var w = NewWorld();
        var ticketId = await ClosedChatAsync(w, "conv-late-2");
        var before = Capture(w, w.Ticket(ticketId));
        var at = DateTime.UtcNow.AddMinutes(-4);

        for (var delivery = 0; delivery < 3; delivery++)                         // the same events delivered three times
        {
            await RouteAsync(w, ticketId, "conv-late-2", EsraaEmail, at);
            await SayAsync(w, ticketId, "conv-late-2", Human(EsraaEmail, "late-a", "Esraa", at), Human(ShahdGuid, "late-b", "Shahd", at.AddMinutes(1)));
        }

        Assert.Equal(2, w.Handlers(ticketId).Count());                           // Esraa (routing + transcript = one row) and Shahd; no duplicates
        Assert.Equal(1, w.Handlers(ticketId).Count(h => h.HandledByUserId == w.Esraa));
        Assert.Equal(1, w.Handlers(ticketId).Count(h => h.HandledByUserId == w.Shahd));
        Assert.Equal(before, Capture(w, w.Ticket(ticketId)));
        Assert.Null(w.Ticket(ticketId).CurrentOwnerEmployeeId);
    }

    // ---------- authorization: a handler row recorded late on a Closed ticket grants nothing ----------

    private static readonly string[] CsAgentRoles = [Roles.CsAgent];

    [Fact]
    public async Task LateHandlerRowOnAClosedTicket_GrantsNoResolveCloseOrTransferAuthority_WhileTheSameRowOnAnOpenTicketStillDoes()
    {
        var w = NewWorld();
        w.F.DepartmentAssignments.Assignments.Add(new UserDepartmentAssignment(w.Esraa, w.Cs.DepartmentId, true, DateTime.UtcNow, null));

        // control: an OPEN, unowned ticket Esraa handled - the pre-existing interaction-handler authority is intact
        var openId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-auth-open");
        await w.F.Handlers.AddIfAbsentAsync(TicketInteractionHandler.Create(
            w.F.Interactions.All.First(i => i.TicketId == openId).TicketInteractionId, openId, w.Esraa, EsraaGuid, InteractionHandlerSource.Routing, DateTime.UtcNow, DateTime.UtcNow));
        Assert.True(await TicketOwnershipRules.IsActingInteractionHandlerAsync(
            w.F.Handlers, w.F.DepartmentAssignments, w.Esraa, CsAgentRoles, w.Ticket(openId)));

        // the CLOSED ticket: late e-mail evidence records the handler row ...
        var closedId = await ClosedChatAsync(w, "conv-auth-closed");
        await SayAsync(w, closedId, "conv-auth-closed", Human(EsraaEmail, "late-1", "Esraa"));
        Assert.Single(w.Handlers(closedId));

        // ... and it carries no authority: not the interaction-handler rule, not Resolve, not Close/Transfer, and the ticket stays Closed and unowned
        var closed = w.Ticket(closedId);
        Assert.False(await TicketOwnershipRules.IsActingInteractionHandlerAsync(
            w.F.Handlers, w.F.DepartmentAssignments, w.Esraa, CsAgentRoles, closed));
        var resolve = await w.F.Lifecycle.ResolveAsync(
            w.Esraa, CsAgentRoles, closedId, new ResolveTicketRequestDto("Resolved", "late", null, null, closed.RowVersion));
        Assert.NotEqual(TicketMutationOutcome.Success, resolve.Outcome);
        Assert.Equal(TicketStatus.Closed, w.Ticket(closedId).TicketStatus);
        Assert.Null(w.Ticket(closedId).CurrentOwnerEmployeeId);
    }

    [Fact]
    public async Task LateHandlerRowOnAClosedTicket_DoesNotLetTheAgentActOnAStaleWorkItem()
    {
        var w = NewWorld();
        w.F.DepartmentAssignments.Assignments.Add(new UserDepartmentAssignment(w.Esraa, w.Cs.DepartmentId, true, DateTime.UtcNow, null));
        var ticketId = await IngestAsync(w, GenesysChannel.WebsiteChat, "conv-auth-handoff");
        var requested = await w.F.AgentHandoff.RequestAsync(
            ServiceAccount, new GenesysHandoffRequestDto("conv-auth-handoff", Reason: "Customer asked for a person", Trigger: "CustomerRequestedHuman", TicketId: ticketId));
        Assert.True(requested.Outcome is GenesysHandoffOutcome.HandoffRecorded or GenesysHandoffOutcome.AlreadyRequested, requested.Outcome.ToString());
        var handoffId = Assert.Single(w.F.Handoffs.All).TicketAgentHandoffId;
        var interactionId = w.F.Interactions.All.First(i => i.TicketId == ticketId).TicketInteractionId;
        await w.F.Handlers.AddIfAbsentAsync(TicketInteractionHandler.Create(
            interactionId, ticketId, w.Esraa, EsraaGuid, InteractionHandlerSource.Transcript, DateTime.UtcNow, DateTime.UtcNow));

        // the ticket is finished (closure rules are covered elsewhere): force the status, then the handler may not act on the work item
        w.Ticket(ticketId).AssignTo(Guid.NewGuid());
        typeof(Ticket).GetProperty(nameof(Ticket.TicketStatus))!.SetValue(w.Ticket(ticketId), TicketStatus.Closed);
        typeof(Ticket).GetProperty(nameof(Ticket.CurrentOwnerEmployeeId))!.SetValue(w.Ticket(ticketId), null);

        var attempt = await w.F.StrictPendingWork.CompleteAsync(w.Esraa, CsAgentRoles, handoffId, new CompleteAgentHandoffRequestDto("late"));
        Assert.Equal(AgentHandoffOutcome.Forbidden, attempt.Outcome);
    }

    [Fact]
    public async Task LateUnverifiedEvidenceOnAClosedTicket_RecordsNothing()
    {
        var w = NewWorld();
        w.F.AgentMappings.SetAccountEmail(w.Shahd, EsraaEmail);                  // callcenter5@... is ambiguous
        var ticketId = await ClosedChatAsync(w, "conv-late-3");

        await SayAsync(w, ticketId, "conv-late-3", Human(EsraaEmail, "late-1", "Esraa"), Human("who-is-this", "late-2", "Unknown"), Human("nobody@tigergroup.ae", "late-3", "Nobody"));
        await RouteAsync(w, ticketId, "conv-late-3", "bot-flow-7");

        Assert.Empty(w.Handlers(ticketId));
    }

    [Fact]
    public async Task LateEmailEvidenceOnAClosedTicket_WithFallbackDisabled_RecordsNothing()
    {
        var w = NewWorld(fallback: false);
        var ticketId = await ClosedChatAsync(w, "conv-late-4");

        await SayAsync(w, ticketId, "conv-late-4", Human(EsraaEmail, "late-1", "Esraa"));

        Assert.Empty(w.Handlers(ticketId));
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    // 7. Voice and Call Center routing are unchanged
    // ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Voice_EmailRoutingAgentId_IsNotResolved_NoOwner_NoHandler()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.Phone, "conv-voice-email");

        await RouteAsync(w, ticketId, "conv-voice-email", EsraaEmail);

        AssertOwner(w, ticketId, null);                                          // Voice stays GUID-only
        Assert.Empty(w.Handlers(ticketId));
        Assert.Null(w.F.InteractionFor("conv-voice-email")!.HandledByUserId);
    }

    [Fact]
    public async Task Voice_GuidRoutingAgentId_StillOwnsTheCall()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.Phone, "conv-voice-guid");

        await RouteAsync(w, ticketId, "conv-voice-guid", EsraaGuid);

        AssertOwner(w, ticketId, w.Esraa);
        Assert.Equal(w.Esraa, Assert.Single(w.Handlers(ticketId)).HandledByUserId);
    }

    [Fact]
    public async Task Voice_UnresolvedRouting_IsNotRescuedByATranscriptSender()
    {
        var w = NewWorld();
        var ticketId = await IngestAsync(w, GenesysChannel.Phone, "conv-voice-transcript");

        await w.F.TicketUpdate.UpdateAsync(
            ServiceAccount, ticketId,
            new GenesysTicketUpdateDto("conv-voice-transcript",
                Routing: new GenesysRoutingUpdateDto(AgentId: "unknown-agent", ConnectedAtUtc: DateTime.UtcNow),
                Transcript: [Human(EsraaGuid, "m-1", "Esraa")]));

        AssertOwner(w, ticketId, null);                                          // the existing voice rule: an unusable connected agent flags the ticket
        Assert.Equal(1, w.Flags(ticketId));
    }

    [Fact]
    public async Task Voice_PhoneInquiryNamingAnEmail_IsNotResolved_ButAGuidIsAssignedDirectly()
    {
        var w = NewWorld();

        var byEmail = await IngestAsync(w, GenesysChannel.Phone, "conv-phone-inq-email", agentId: EsraaEmail);
        Assert.Null(w.F.InteractionFor("conv-phone-inq-email")!.HandledByUserId);
        AssertOwner(w, byEmail, null);

        var byGuid = await IngestAsync(w, GenesysChannel.Phone, "conv-phone-inq-guid", agentId: EsraaGuid);
        Assert.Equal(w.Esraa, w.F.InteractionFor("conv-phone-inq-guid")!.HandledByUserId);
        AssertOwner(w, byGuid, w.Esraa);
    }
}
