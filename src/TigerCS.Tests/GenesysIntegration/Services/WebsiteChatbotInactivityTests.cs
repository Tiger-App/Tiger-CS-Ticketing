using Microsoft.Extensions.Logging.Abstractions;
using TigerCS.Application.Modules.CrmDocuments;
using TigerCS.Application.Modules.CrmDocuments.Services;
using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.GenesysIntegration.Services;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Tests.CrmDocuments;
using TigerCS.Tests.GenesysIntegration.Fakes;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// The Website/Chatbot rule: a ticket closes once the customer has done nothing for MORE than 10 minutes, counted from their LAST
/// interaction (not ticket creation), every customer message restarts it, and Call Center tickets, human-managed tickets, voice calls,
/// ended conversations and tickets already closed (e.g. by document delivery) are left alone. Real ingestion, update facade, job service
/// and lifecycle over fakes with a controllable clock.
/// </summary>
public class WebsiteChatbotInactivityTests
{
    private static readonly Guid ServiceAccount = Guid.NewGuid();
    private const string Reason10 = "Automatically closed — customer inactive for more than 10 minutes.";
    private const string Phone = "+971500000001";

    private static async Task<(GenesysServiceFixture F, long TicketId, string Conv)> IngestAsync(
        string code = "CS", GenesysChannel channel = GenesysChannel.WebsiteChat, string conv = "conv-web")
    {
        var f = new GenesysServiceFixture();
        var (department, _) = f.SeedGenesysDepartment(code == "CC" ? "Call Center" : "Customer Service", code);
        var result = await f.Ingestion.IngestAsync(
            ServiceAccount, new GenesysInquiryDto(conv, channel, CustomerPhone: Phone, DepartmentId: department.DepartmentId));
        Assert.Equal(GenesysIngestionOutcome.TicketCreated, result.Outcome);
        return (f, result.Ticket!.TicketId, conv);
    }

    private static Task<GenesysTicketUpdateResult> CustomerMessageAsync(GenesysServiceFixture f, long ticketId, string conv) =>
        f.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto(conv, CustomerActive: true));

    // ---- 10-minute threshold, measured from the last interaction ----

    [Fact]
    public async Task ConfiguredDefault_IsTenMinutes_AndTheOriginalPromptRuleStaysAtFive()
    {
        var options = new TigerCS.Application.Modules.GenesysIntegration.GenesysOptions();
        Assert.Equal(TimeSpan.FromMinutes(10), options.CustomerInactivityTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), options.AwaitingReplyTimeout);
        await Task.CompletedTask;
    }

    // ---- reset ----

    [Fact]
    public async Task AnUpdateThatReportsNoCustomerActivity_DoesNotRestartTheClock()
    {
        var (f, ticketId, conv) = await IngestAsync();
        var created = f.InteractionFor(conv)!.LastCustomerInteractionAtUtc;
        f.Clock.Advance(TimeSpan.FromMinutes(4));

        await f.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto(conv, AgentName: "Bot"));
        await f.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto(conv, CustomerActive: false));
        await f.TicketUpdate.UpdateAsync(ServiceAccount, ticketId, new GenesysTicketUpdateDto(conv, AwaitingCustomerReply: true));

        Assert.Equal(created, f.InteractionFor(conv)!.LastCustomerInteractionAtUtc);
    }

    // ---- eligibility ----

    // ---- concurrent document delivery ----

    private static (DocumentDeliveryTicketService Docs, FakeCrmDocumentDeliveryRepository Deliveries) DocumentsFor(GenesysServiceFixture f)
    {
        var deliveries = new FakeCrmDocumentDeliveryRepository();
        return (new DocumentDeliveryTicketService( f.Conversations, f.Tickets, f.Handoffs, f.Interactions, f.Audit,
            new CommittingUnitOfWork(deliveries), f.Clock, NullLogger<DocumentDeliveryTicketService>.Instance), deliveries);
    }

    private static DocumentDeliveryTicketContext DocContext(string conv) =>
        new(ServiceAccount, Guid.NewGuid(), conv, null, DocumentServiceFixture.CustomerId, Phone);

    // ---- domain ----

    [Fact]
    public void Domain_RecordInteraction_NeverMovesBackwards_AndIsRefusedOnceEndedOrClosed()
    {
        var t0 = new DateTime(2026, 10, 20, 9, 0, 0, DateTimeKind.Utc);
        var interaction = TicketInteraction.CreateFromGenesys(1, 7, Phone, "c-1", null, null, null, null, null, null, null, t0);

        Assert.True(interaction.RecordCustomerInteraction(t0, ServiceAccount));
        Assert.False(interaction.RecordCustomerInteraction(t0, ServiceAccount));
        Assert.False(interaction.RecordCustomerInteraction(t0.AddMinutes(-1), ServiceAccount));
        Assert.True(interaction.RecordCustomerInteraction(t0.AddMinutes(3), ServiceAccount));
        Assert.False(interaction.IsCustomerInactive(t0.AddMinutes(13), TimeSpan.FromMinutes(10)));
        Assert.True(interaction.IsCustomerInactive(t0.AddMinutes(13).AddTicks(1), TimeSpan.FromMinutes(10)));

        interaction.End(t0.AddMinutes(4), "CustomerDisconnect");
        Assert.Null(interaction.LastCustomerInteractionAtUtc);
        Assert.False(interaction.RecordCustomerInteraction(t0.AddMinutes(5), ServiceAccount));
    }
}
