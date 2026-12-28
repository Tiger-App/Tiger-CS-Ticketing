using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.GenesysIntegration.Services;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Tests.GenesysIntegration.Fakes;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// Ticket 187: a chat ticket was closed for customer inactivity at 08:26 while a human agent replied in the same conversation at 09:05.
/// The inactivity closer checked owner, handler, open handoff and the human-follow-up flag — but not whether a person had actually spoken.
/// These tests pin the guard: a HumanAgent line stops both clocks at once, the job re-checks for one at fire time (so a later customer
/// message cannot restart a clock that would then close a conversation a person is working), and a reply that reaches an already-Closed
/// ticket leaves forward-compatible audit evidence without reopening or rewriting anything.
/// </summary>
public class HumanActiveInactivityGuardTests
{
    private static readonly Guid ServiceAccount = Guid.NewGuid();
    private const string Phone = "+971500000001";

    private static async Task<(GenesysServiceFixture F, long TicketId, string Conv)> IngestAsync(string conv = "conv-ig")
    {
        var f = new GenesysServiceFixture();
        var (department, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var result = await f.Ingestion.IngestAsync(
            ServiceAccount, new GenesysInquiryDto(conv, GenesysChannel.WebsiteChat, CustomerPhone: Phone, DepartmentId: department.DepartmentId));
        Assert.Equal(GenesysIngestionOutcome.TicketCreated, result.Outcome);
        return (f, result.Ticket!.TicketId, conv);
    }

    private static Task<GenesysTranscriptAppendResult> SayAsync(GenesysServiceFixture f, long ticketId, string conv, string sender, string body, string id) =>
        f.ConversationEnd.AppendTranscriptAsync(
            ServiceAccount, conv, [new GenesysTranscriptMessageDto(sender, DateTime.UtcNow, body, SenderName: sender, ExternalMessageId: id)], ticketId: ticketId);

    /// <summary>A closure an earlier release made automatically; nothing calls it any more.</summary>
    private static Task CloseHistoricallyAsync(GenesysServiceFixture f, long ticketId) =>
        f.Lifecycle.CloseForCustomerInactivityAsync(ServiceAccount, ticketId, "Automatically closed — customer inactive.");

    [Fact]
    public async Task AVirtualAgentLine_DoesNotStopTheClock()
    {
        var (f, ticketId, conv) = await IngestAsync();
        await SayAsync(f, ticketId, conv, "VirtualAgent", "How can I help?", "m1");

        Assert.NotNull(f.InteractionFor(conv)!.LastCustomerInteractionAtUtc);
    }

    [Fact]
    public async Task AHumanAgentLine_StopsTheRunningClock_SoNothingIsDue()
    {
        var (f, ticketId, conv) = await IngestAsync();
        Assert.NotNull(f.InteractionFor(conv)!.LastCustomerInteractionAtUtc);

        var stored = await SayAsync(f, ticketId, conv, "HumanAgent", "Hi, this is Kawther.", "m1");
        Assert.Equal(GenesysTranscriptAppendOutcome.Appended, stored.Outcome);

        Assert.Null(f.InteractionFor(conv)!.LastCustomerInteractionAtUtc);
        Assert.NotEqual(TicketStatus.Closed, f.Tickets.All.Single().TicketStatus);
    }

    [Fact]
    public async Task ASilentChatAPersonAnswered_IsFlaggedForFollowUp_AndStaysOpen()
    {
        var (f, ticketId, conv) = await IngestAsync();
        await SayAsync(f, ticketId, conv, "HumanAgent", "Hi, this is Kawther.", "m1");
        await f.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto(conv, CustomerActive: true));
        Assert.Empty(await f.HumanFollowUp.ListDueAsync()); // not silent long enough yet

        f.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.True(await f.HumanFollowUp.TryFlagAsync(Assert.Single(await f.HumanFollowUp.ListDueAsync())));

        Assert.NotEqual(TicketStatus.Closed, f.Tickets.All.Single().TicketStatus);
        Assert.Empty(f.Resolutions.Added);
        var audit = Assert.Single(f.Audit.Entries, e => e.Action == "ChatbotInactivityCloseSkippedHumanActive");
        Assert.Contains("Reason=HumanAgentActive", audit.AfterValue);
        Assert.True(f.InteractionFor(conv)!.RequiresHumanFollowUp);
        Assert.Null(f.InteractionFor(conv)!.LastCustomerInteractionAtUtc);
        Assert.Empty(await f.HumanFollowUp.ListDueAsync());
    }

    [Fact]
    public async Task ASilentChatNobodyAnswered_IsNotFlagged_AndKeepsItsTimer()
    {
        var (f, _, conv) = await IngestAsync();
        f.Clock.Advance(TimeSpan.FromDays(1));

        Assert.Empty(await f.HumanFollowUp.ListDueAsync());
        Assert.False(f.InteractionFor(conv)!.RequiresHumanFollowUp);
        Assert.NotNull(f.InteractionFor(conv)!.LastCustomerInteractionAtUtc);
    }

    [Fact]
    public async Task AHumanReplyReachingAClosedTicket_IsAuditedAsHumanActivityAfterClosure_WithoutReopeningOrRewriting()
    {
        var (f, ticketId, conv) = await IngestAsync();
        await CloseHistoricallyAsync(f, ticketId);
        var closedBefore = f.StatusHistory.Added.Count;
        var resolutionsBefore = f.Resolutions.Added.Count;

        var stored = await SayAsync(f, ticketId, conv, "HumanAgent", "Sorry for the wait.", "m9");

        Assert.Equal(GenesysTranscriptAppendOutcome.Appended, stored.Outcome); // the reply is still kept in the transcript
        var ticket = f.Tickets.All.Single();
        Assert.Equal(TicketStatus.Closed, ticket.TicketStatus);                // nothing reopened
        Assert.Equal(closedBefore, f.StatusHistory.Added.Count);               // no history written or rewritten
        Assert.Equal(resolutionsBefore, f.Resolutions.Added.Count);

        var evidence = Assert.Single(f.Audit.Entries, e => e.Action == "TicketHumanActivityAfterClosure");
        Assert.Equal("Ticket", evidence.EntityType);
        Assert.Equal(ticketId.ToString(), evidence.EntityId);
        Assert.Contains($"TicketId={ticketId}", evidence.AfterValue);
        Assert.Contains("HumanMessages=1", evidence.AfterValue);
        Assert.Contains("TicketStatus=Closed", evidence.AfterValue);
    }

    [Fact]
    public async Task ACustomerLineOnAClosedTicket_LeavesNoHumanActivityEvidence()
    {
        var (f, ticketId, conv) = await IngestAsync();
        await CloseHistoricallyAsync(f, ticketId);

        await SayAsync(f, ticketId, conv, "Customer", "Hello?", "m2");

        Assert.DoesNotContain(f.Audit.Entries, e => e.Action == "TicketHumanActivityAfterClosure");
    }
}
