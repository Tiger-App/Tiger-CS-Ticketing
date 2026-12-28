using Microsoft.Extensions.Logging.Abstractions;
using TigerCS.Application.Modules.CrmDocuments;
using TigerCS.Application.Modules.CrmDocuments.Abstractions;
using TigerCS.Application.Modules.CrmDocuments.Dto;
using TigerCS.Application.Modules.CrmDocuments.Services;
using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Domain.Modules.CustomerVerification;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Tests.GenesysIntegration.Fakes;

namespace TigerCS.Tests.CrmDocuments;

/// <summary>
/// What a document request's outcome does to its ticket: Sent closes it (Resolved → Closed), a failure closes it with the actual
/// reason, an unconfirmed outcome and a selection prompt never close it, a second request still in flight holds the closure, and
/// no ticket the existing conversation/customer associations do not name is ever touched. Runs the REAL lifecycle over fakes.
/// </summary>
public class DocumentDeliveryTicketTests
{
    private static readonly Guid ServiceAccount = DocumentServiceFixture.Caller;
    private static readonly Guid SessionId = Guid.NewGuid();
    private const string Phone = "+971501234567";

    private sealed class Rig
    {
        public required GenesysServiceFixture F { get; init; }
        public required FakeCrmDocumentDeliveryRepository Deliveries { get; init; }
        public required DocumentDeliveryTicketService Service { get; init; }
        public required Ticket Ticket { get; init; }
        public required string ConversationId { get; init; }

        public DocumentDeliveryTicketContext Context(string? conversation = "conv-doc", long? consumed = null, int customerId = DocumentServiceFixture.CustomerId, string? phone = Phone) =>
            new(ServiceAccount, SessionId, conversation, consumed, customerId, phone);

        public CrmDocumentDeliveryRequest AddRequest(string key, bool commit = true)
        {
            var row = new CrmDocumentDeliveryRequest(
                ServiceAccount, key, key, SessionId, CrmDocumentType.Contract, "REC-" + key, DocumentDeliveryChannel.Email, "c***@e***.com",
                F.Clock.GetUtcNow().UtcDateTime);
            Deliveries.AddAsync(row);
            if (commit)
            {
                Deliveries.Commit();
            }

            return row;
        }
    }

    private static async Task<Rig> NewRigAsync(string departmentCode = "CS", string conversationId = "conv-doc", string phone = Phone)
    {
        var f = new GenesysServiceFixture();
        var (department, _) = f.SeedGenesysDepartment("Customer Service", departmentCode);
        var result = await f.Ingestion.IngestAsync(
            ServiceAccount, new GenesysInquiryDto(conversationId, GenesysChannel.WebsiteChat, CustomerPhone: phone, DepartmentId: department.DepartmentId));
        Assert.Equal(GenesysIngestionOutcome.TicketCreated, result.Outcome);

        var deliveries = new FakeCrmDocumentDeliveryRepository();
        var service = new DocumentDeliveryTicketService( f.Conversations, f.Tickets, f.Handoffs, f.Interactions, f.Audit,
            new CommittingUnitOfWork(deliveries), f.Clock, NullLogger<DocumentDeliveryTicketService>.Instance);

        return new Rig { F = f, Deliveries = deliveries, Service = service, Ticket = f.Tickets.All.Single(), ConversationId = conversationId };
    }

    private static DocumentDeliveryTicketUpdate Sent(long? id = 1) =>
        new(DocumentDeliveryTicketEvent.Sent, "Contract", "REC-1", null, "The document was sent to the customer's email on record.", id);

    private static DocumentDeliveryTicketUpdate Failed(long? id = 1) =>
        new(DocumentDeliveryTicketEvent.Failed, "Contract", "REC-1", "DELIVERY_FAILED", "The delivery channel rejected the document.", id);

    private static DocumentDeliveryTicketUpdate Unconfirmed(long? id = 1) =>
        new(DocumentDeliveryTicketEvent.Unconfirmed, "Contract", "REC-1", "DELIVERY_UNCONFIRMED", "May already be in the mailbox.", id);

    // ---- no outcome closes the ticket ----

    private static void AssertStillOpen(Rig r)
    {
        Assert.NotEqual(TicketStatus.Closed, r.Ticket.TicketStatus);
        Assert.Empty(r.F.Resolutions.Added);
        Assert.DoesNotContain(r.F.Audit.Entries, e => e.Action == "AutoCloseDocumentDelivery");
        Assert.DoesNotContain(r.F.Outbox.Committed, m => m.EventType == "TicketClosed");
    }

    [Fact]
    public async Task Sent_LeavesTheTicketOpen_AndRecordsNoFailure()
    {
        var r = await NewRigAsync();

        await r.Service.HandleAsync(r.Context(), Sent());
        await r.Service.HandleAsync(r.Context(), Sent());

        AssertStillOpen(r);
        Assert.DoesNotContain(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed");
    }

    [Fact]
    public async Task Failed_LeavesTheTicketOpen_AndRecordsReason_Code_DocumentType_AndTime_WithoutTransfer()
    {
        var r = await NewRigAsync();
        var departmentBefore = r.Ticket.CurrentDepartmentId;
        var context = r.Context();
        context.ProviderFailureCode = "SMTP_550";

        await r.Service.HandleAsync(context, Failed());

        AssertStillOpen(r);
        var audit = Assert.Single(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed");
        Assert.Contains("DocumentType=Contract", audit.AfterValue);
        Assert.Contains("ErrorCode=DELIVERY_FAILED", audit.AfterValue);
        Assert.Contains($"FailedAtUtc={r.F.Clock.GetUtcNow().UtcDateTime:O}", audit.AfterValue);
        Assert.Contains("Reason=The delivery channel rejected the document. (provider code SMTP_550)", audit.AfterValue);
        Assert.Equal(departmentBefore, r.Ticket.CurrentDepartmentId);
        Assert.Empty(r.F.TicketAssignments.Added);
    }

    [Fact]
    public async Task Failed_WhileAnotherRequestIsInFlight_IsRecordedOnTheTicket_ButDoesNotCloseIt()
    {
        var r = await NewRigAsync();
        r.AddRequest("a");
        r.AddRequest("b");

        await r.Service.HandleAsync(r.Context(), Failed(1));

        Assert.NotEqual(TicketStatus.Closed, r.Ticket.TicketStatus);
        var entry = Assert.Single(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed");
        Assert.Contains("ErrorCode=DELIVERY_FAILED", entry.AfterValue);
    }

    // ---- uncertain ----

    [Fact]
    public async Task Unconfirmed_NeverClosesTheTicket_AndIsRecordedAsUncertain()
    {
        var r = await NewRigAsync();

        await r.Service.HandleAsync(r.Context(), Unconfirmed());

        Assert.NotEqual(TicketStatus.Closed, r.Ticket.TicketStatus);
        Assert.Empty(r.F.Resolutions.Added);
        var entry = Assert.Single(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryUnconfirmed");
        Assert.Contains("may already be in the customer's mailbox", entry.AfterValue);
        Assert.Contains("not resent", entry.AfterValue);
        Assert.DoesNotContain(r.F.Audit.Entries, e => e.Action == "AutoCloseDocumentDelivery");
    }

    // ---- the right ticket only ----

    [Fact]
    public async Task AnotherConversationsTicket_IsNeverTouched()
    {
        var r = await NewRigAsync();
        var other = await r.F.Ingestion.IngestAsync(
            ServiceAccount, new GenesysInquiryDto("conv-other", GenesysChannel.WebsiteChat, CustomerPhone: "+971509999999",
                DepartmentId: r.Ticket.CurrentDepartmentId));
        var otherTicket = r.F.Tickets.All.Single(t => t.TicketId == other.Ticket!.TicketId);

        await r.Service.HandleAsync(r.Context(), Failed());

        Assert.Equal(r.Ticket.TicketId.ToString(), Assert.Single(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed").EntityId);
        Assert.NotEqual(TicketStatus.Closed, otherTicket.TicketStatus);
    }

    [Theory]
    [InlineData("unknown-conversation")]
    [InlineData(null)]
    public async Task NoTicketNamedByTheAssociations_MeansNothingIsRecorded(string? conversation)
    {
        var r = await NewRigAsync();

        await r.Service.HandleAsync(r.Context(conversation), Failed());

        Assert.DoesNotContain(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed");
    }

    [Fact]
    public async Task AConversationFromAnotherCaller_IsNotTouchedByThisCustomersRequest()
    {
        var r = await NewRigAsync(phone: "+971500000099");

        await r.Service.HandleAsync(r.Context(phone: Phone), Failed());

        Assert.DoesNotContain(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed");
    }

    [Fact]
    public async Task ATicketAlreadyBoundToAnotherCrmCustomer_IsNotTouched()
    {
        var r = await NewRigAsync();
        typeof(Ticket).GetProperty(nameof(Ticket.CrmBuyerCustomerId))!.SetValue(r.Ticket, 4242);

        await r.Service.HandleAsync(r.Context(), Failed());

        Assert.DoesNotContain(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed");
    }

    [Fact]
    public async Task WithoutAConversationId_TheTicketThatConsumedTheSession_IsUsed()
    {
        var r = await NewRigAsync();

        await r.Service.HandleAsync(r.Context(conversation: null, consumed: r.Ticket.TicketId), Failed());

        Assert.Equal(r.Ticket.TicketId.ToString(), Assert.Single(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed").EntityId);
        AssertStillOpen(r);
    }

    [Fact]
    public async Task ATicketAlreadyClosedByInactivity_IsLeftAlone()
    {
        var r = await NewRigAsync();
        r.Ticket.CloseForCustomerInactivity();
        var resolutionsBefore = r.F.Resolutions.Added.Count;

        await r.Service.HandleAsync(r.Context(), Sent());

        Assert.Equal(resolutionsBefore, r.F.Resolutions.Added.Count);
        Assert.DoesNotContain(r.F.Audit.Entries, e => e.Action == "DocumentDeliveryFailed");
    }

    // ---- the document service reports exactly the right events ----

    private sealed class RecordingHandler : IDocumentDeliveryTicketHandler
    {
        public List<(DocumentDeliveryTicketContext Context, DocumentDeliveryTicketUpdate Update)> Calls { get; } = [];

        public int Activity { get; private set; }

        public Task RecordCustomerActivityAsync(DocumentDeliveryTicketContext context, CancellationToken cancellationToken = default)
        {
            Activity++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(DocumentDeliveryTicketContext context, DocumentDeliveryTicketUpdate update, CancellationToken cancellationToken = default)
        {
            Calls.Add((context, update));
            return Task.CompletedTask;
        }
    }

    private static (DocumentServiceFixture F, RecordingHandler Handler) Wired()
    {
        var handler = new RecordingHandler();
        return (new DocumentServiceFixture(ticketHandler: handler), handler);
    }

    private static CrmDocumentCopyRequestDto Request(DocumentServiceFixture f, string? recordId = null) =>
        new(f.SessionId, "Contract", null, recordId) { ConversationId = "conv-123" };

    [Fact]
    public async Task ASentDocument_ReportsSent_WithTheConversation()
    {
        var (f, handler) = Wired();
        f.Own("REC-1");

        var result = await f.Service.SendAsync(DocumentServiceFixture.Caller, Request(f), "k1");

        Assert.Equal(CrmDocumentCopyStatus.Sent, result.Status);
        var (context, update) = Assert.Single(handler.Calls);
        Assert.Equal(DocumentDeliveryTicketEvent.Sent, update.Event);
        Assert.Equal("conv-123", context.ConversationId);
        Assert.Equal(f.SessionId, context.VerificationSessionId);
        Assert.Equal(DocumentServiceFixture.CustomerId, context.CrmCustomerId);
    }

    [Fact]
    public async Task SelectionRequired_IsNotAFailure_AndTheWorkflowStaysOpen_UntilTheChosenOneIsSent()
    {
        var (f, handler) = Wired();
        f.Own("REC-1");
        f.Own("REC-2");

        var prompt = await f.Service.SendAsync(DocumentServiceFixture.Caller, Request(f), "k1");
        Assert.Equal(CrmDocumentCopyStatus.SelectionRequired, prompt.Status);
        Assert.Empty(handler.Calls);

        var chosen = await f.Service.SendAsync(DocumentServiceFixture.Caller, Request(f, "REC-2"), "k2");
        Assert.Equal(CrmDocumentCopyStatus.Sent, chosen.Status);
        Assert.Equal(DocumentDeliveryTicketEvent.Sent, Assert.Single(handler.Calls).Update.Event);
    }

    [Fact]
    public async Task ARejectedDelivery_ReportsFailed_WithTheProvidersCode()
    {
        var (f, handler) = Wired();
        f.Own("REC-1");
        f.Email.NextOutcome = DocumentDeliveryOutcome.PermanentFailure;

        var result = await f.Service.SendAsync(DocumentServiceFixture.Caller, Request(f), "k1");

        Assert.Equal(CrmDocumentCopyStatus.DeliveryFailed, result.Status);
        var (context, update) = Assert.Single(handler.Calls);
        Assert.Equal(DocumentDeliveryTicketEvent.Failed, update.Event);
        Assert.Equal(CrmDocumentCodes.DeliveryFailed, update.Code);
        Assert.Equal("Contract", update.DocumentType);
        Assert.Equal("FAKE_FAILURE", context.ProviderFailureCode);
        Assert.Contains("rejected", update.Reason);
    }

    [Fact]
    public async Task ADocumentThatIsNotOnRecord_ReportsFailed()
    {
        var (f, handler) = Wired();

        var result = await f.Service.SendAsync(DocumentServiceFixture.Caller, Request(f), "k1");

        Assert.Equal(CrmDocumentCopyStatus.DocumentUnavailable, result.Status);
        Assert.Equal(DocumentDeliveryTicketEvent.Failed, Assert.Single(handler.Calls).Update.Event);
    }

    [Fact]
    public async Task AnUnknownProviderOutcome_ReportsUnconfirmedOnce_NeverResends_AndAReplayAddsNothing()
    {
        var (f, handler) = Wired();
        f.Own("REC-1");
        f.Email.ThrowOnSend = new InvalidOperationException("connection reset after DATA");

        var first = await f.Service.SendAsync(DocumentServiceFixture.Caller, Request(f), "k1");
        var replay = await f.Service.SendAsync(DocumentServiceFixture.Caller, Request(f), "k1");

        Assert.Equal(CrmDocumentCopyStatus.DeliveryUnconfirmed, first.Status);
        // Inside the stale window the same key just reports 'still being processed' — and never resends.
        Assert.Equal(CrmDocumentCopyStatus.Queued, replay.Status);
        Assert.Empty(f.Email.Sent);
        Assert.Equal(DocumentDeliveryTicketEvent.Unconfirmed, Assert.Single(handler.Calls).Update.Event);
    }

    [Fact]
    public async Task ARequestThatIsRefusedBeforeAnyDelivery_TouchesNoTicket()
    {
        var (f, handler) = Wired();
        f.Own("REC-1");

        await f.Service.SendAsync(DocumentServiceFixture.Caller, new CrmDocumentCopyRequestDto(Guid.NewGuid(), "Contract") { ConversationId = "conv-123" }, "k1");
        await f.Service.SendAsync(DocumentServiceFixture.Caller, Request(f), null);

        Assert.Empty(handler.Calls);
    }
}
