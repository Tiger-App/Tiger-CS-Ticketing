using System.Text.RegularExpressions;
using Hangfire;
using Hangfire.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TigerCS.Application.Modules.CrmDocuments.Services;
using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.BackgroundJobs;
using TigerCS.Tests.CrmDocuments;
using TigerCS.Tests.GenesysIntegration.Fakes;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// TigerCS never closes a ticket on its own, and an explicit <c>closedByAi</c> closes only a ticket no person has handled or been asked to handle.
/// </summary>
public class AutomaticClosureDisabledTests
{
    private static readonly Guid ServiceAccount = Guid.NewGuid();
    private const string Conv = "conv-auto";
    private const string Phone = "+971500000001";

    private static async Task<(GenesysServiceFixture F, Ticket Ticket)> IngestAsync()
    {
        var f = new GenesysServiceFixture();
        var (department, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var result = await f.Ingestion.IngestAsync(
            ServiceAccount, new GenesysInquiryDto(Conv, GenesysChannel.WebsiteChat, CustomerPhone: Phone, DepartmentId: department.DepartmentId));
        return (f, f.Tickets.All.Single(t => t.TicketId == result.Ticket!.TicketId));
    }

    private static Task<GenesysTicketUpdateResult> UpdateAsync(GenesysServiceFixture f, Ticket ticket, GenesysTicketUpdateDto dto) =>
        f.TicketUpdate.UpdateAsync(ServiceAccount, ticket.TicketId, dto);

    private static Task<GenesysTicketUpdateResult> CloseByAiAsync(GenesysServiceFixture f, Ticket ticket) =>
        UpdateAsync(f, ticket, new GenesysTicketUpdateDto(Conv, ClosedByAi: true));

    [Fact]
    public async Task Silence_IsStillTracked_ButTheTicketStaysOpen()
    {
        var (f, ticket) = await IngestAsync();

        var reported = await UpdateAsync(f, ticket, new GenesysTicketUpdateDto(Conv, CustomerActive: true, AwaitingCustomerReply: true));
        f.Clock.Advance(TimeSpan.FromDays(3));

        Assert.NotNull(reported.InactivityDeadlineUtc);
        Assert.NotNull(f.InteractionFor(Conv)!.LastCustomerInteractionAtUtc);
        Assert.NotEqual(TicketStatus.Closed, ticket.TicketStatus);
        Assert.Empty(f.Resolutions.Added);
    }

    [Theory]
    [InlineData(DocumentDeliveryTicketEvent.Sent)]
    [InlineData(DocumentDeliveryTicketEvent.Failed)]
    [InlineData(DocumentDeliveryTicketEvent.Unconfirmed)]
    public async Task ADocumentOutcome_NeverClosesTheTicket(DocumentDeliveryTicketEvent outcome)
    {
        var (f, ticket) = await IngestAsync();
        var deliveries = new FakeCrmDocumentDeliveryRepository();
        var documents = new DocumentDeliveryTicketService(
            f.Conversations, f.Tickets, f.Handoffs, f.Interactions, f.Audit, new CommittingUnitOfWork(deliveries), f.Clock,
            NullLogger<DocumentDeliveryTicketService>.Instance);

        await documents.HandleAsync(
            new DocumentDeliveryTicketContext(ServiceAccount, Guid.NewGuid(), Conv, null, DocumentServiceFixture.CustomerId, Phone),
            new DocumentDeliveryTicketUpdate(outcome, "Contract", "REC-1", null, "reported", 1));

        Assert.NotEqual(TicketStatus.Closed, ticket.TicketStatus);
        Assert.Empty(f.Resolutions.Added);
        Assert.DoesNotContain(f.Outbox.Committed, m => m.EventType == "TicketClosed");
    }

    [Theory]
    [InlineData("HumanLine")]
    [InlineData("UnmappedConnectedAgent")]
    [InlineData("HumanFollowUp")]
    [InlineData("Handoff")]
    [InlineData("AssignedByAPerson")]
    public async Task ClosedByAi_IsRefused_OnceAPersonIsInvolved_EvenInAnEarlierUpdate(string evidence)
    {
        var (f, ticket) = await IngestAsync();
        switch (evidence)
        {
            case "HumanLine":
                await UpdateAsync(f, ticket, new GenesysTicketUpdateDto(
                    Conv, Transcript: [new GenesysTranscriptMessageDto("HumanAgent", DateTime.UtcNow, "Hello", ExternalMessageId: "h1")]));
                break;
            case "UnmappedConnectedAgent":
                await UpdateAsync(f, ticket, new GenesysTicketUpdateDto(
                    Conv, Routing: new GenesysRoutingUpdateDto(AgentId: "nobody-maps-this", ConnectedAtUtc: DateTime.UtcNow)));
                break;
            case "HumanFollowUp":
                await UpdateAsync(f, ticket, new GenesysTicketUpdateDto(Conv, HumanFollowUpRequired: true));
                break;
            case "Handoff":
                await UpdateAsync(f, ticket, new GenesysTicketUpdateDto(Conv, Handoff: new GenesysHandoffUpdateDto(Required: true, Reason: "wants a person")));
                break;
            default:
                ticket.AssignTo(Guid.NewGuid());
                await f.TicketAssignments.AddAsync(new TicketAssignment(
                    ticket.TicketId, ticket.CurrentOwnerEmployeeId!.Value, ticket.CurrentDepartmentId, DateTime.UtcNow, assigningActorEmployeeId: Guid.NewGuid()));
                break;
        }

        var result = await CloseByAiAsync(f, ticket);

        Assert.False(result.ClosedByAi);
        Assert.NotEqual(TicketStatus.Closed, ticket.TicketStatus);
        Assert.Empty(f.Resolutions.Added);
    }

    [Fact]
    public async Task ClosedByAi_LosesToAHumanSignalThatArrivesJustBeforeTheCommit()
    {
        var (f, ticket) = await IngestAsync();
        f.UnitOfWork.BeforeNextTransaction = async () => await f.TicketNotes.AddAsync(
            new TicketNote(ticket.TicketId, "I have this one.", Guid.NewGuid(), DateTime.UtcNow));

        var result = await CloseByAiAsync(f, ticket);

        Assert.False(result.ClosedByAi);
        Assert.DoesNotContain(f.Outbox.Committed, m => m.EventType == "TicketClosed"); // the closure rolled back
    }

    private sealed class RecordingManager : IRecurringJobManager
    {
        public List<string> Removed { get; } = [];
        public void AddOrUpdate(string recurringJobId, Job job, string cronExpression, RecurringJobOptions options) =>
            throw new InvalidOperationException("No closure job may be registered.");
        public void Trigger(string recurringJobId) => throw new InvalidOperationException();
        public void RemoveIfExists(string recurringJobId) => Removed.Add(recurringJobId);
    }

    [Fact]
    public void Startup_RemovesTheRecurringJobsAnEarlierReleaseStored()
    {
        var manager = new RecordingManager();
        var services = new ServiceCollection().AddSingleton<IRecurringJobManager>(manager).BuildServiceProvider();

        services.RemoveTigerCsAutomaticClosureJobs(new BackgroundJobOptions { Enabled = true });

        Assert.Equal(["chatbot-inactivity-close", "ai-only-auto-close"], manager.Removed);
    }

    /// <summary>The three system closure methods stay for the history they wrote; no production code may call them again.</summary>
    [Fact]
    public void NoProductionCode_CallsATimeOrDocumentDrivenClosure()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TigerCS.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var call = new Regex(@"\.CloseFor(CustomerInactivity|AiOnlyTimeout|DocumentDelivery)Async\(");
        var offenders = Directory.EnumerateFiles(directory.FullName, "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(directory.FullName, path).StartsWith("TigerCS.Tests", StringComparison.Ordinal))
            .Where(path => call.IsMatch(File.ReadAllText(path)))
            .ToList();

        Assert.Empty(offenders);
    }
}
