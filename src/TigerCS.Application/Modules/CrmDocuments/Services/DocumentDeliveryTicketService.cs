using Microsoft.Extensions.Logging;
using TigerCS.Application.Abstractions;
using TigerCS.Application.Modules.CrmDocuments.Abstractions;
using TigerCS.Application.Modules.CustomerVerification.Abstractions;
using TigerCS.Application.Modules.GenesysIntegration.Abstractions;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.CrmDocuments.Services;

/// <summary>How one document request ended, as far as its ticket is concerned.</summary>
public enum DocumentDeliveryTicketEvent
{
    /// <summary>The channel accepted the document.</summary>
    Sent,

    /// <summary>The document was found but could not be delivered (or could not be found / fetched).</summary>
    Failed,

    /// <summary>Handed to the provider but the outcome was never recorded — it may be in the mailbox.</summary>
    Unconfirmed
}

/// <summary>Who asked: the integration account, the verified session, the conversation the chatbot named, the ticket that already consumed the session, and what the session proves about the customer (CRM id, phone).</summary>
public sealed class DocumentDeliveryTicketContext(
    Guid callerEmployeeId, Guid verificationSessionId, string? conversationId, long? consumedByTicketId, int crmCustomerId, string? contactPhone,
    string? serviceRequestId = null)
{
    public Guid CallerEmployeeId { get; } = callerEmployeeId;
    public Guid VerificationSessionId { get; } = verificationSessionId;
    public string? ConversationId { get; } = string.IsNullOrWhiteSpace(conversationId) ? null : conversationId.Trim();
    public long? ConsumedByTicketId { get; } = consumedByTicketId;
    public int CrmCustomerId { get; } = crmCustomerId;

    /// <summary>The service request of the conversation this document request fulfils, when the chatbot named one — selects the right ticket among several of one conversation.</summary>
    public string? ServiceRequestId { get; } = string.IsNullOrWhiteSpace(serviceRequestId) ? null : serviceRequestId.Trim();
    public string? ContactPhone { get; } = contactPhone;

    /// <summary>The delivery channel's own failure code, when it gave one — recorded as the actual reason.</summary>
    public string? ProviderFailureCode { get; set; }
}

/// <summary>One request's outcome: the event, document type, record, machine-readable code, the actual reason text, and the delivery request id (excluded when counting what is still in flight).</summary>
public sealed record DocumentDeliveryTicketUpdate(
    DocumentDeliveryTicketEvent Event, string? DocumentType, string? RecordId, string? Code, string? Reason, long? DeliveryRequestId);

/// <summary>Port so the document service stays testable and the ticket side is optional.</summary>
public interface IDocumentDeliveryTicketHandler
{
    Task HandleAsync(DocumentDeliveryTicketContext context, DocumentDeliveryTicketUpdate update, CancellationToken cancellationToken = default);

    /// <summary>A document request is a customer interaction: restarts the Website/Chatbot inactivity clock, so a ticket whose document is being prepared is never closed for silence.</summary>
    Task RecordCustomerActivityAsync(DocumentDeliveryTicketContext context, CancellationToken cancellationToken = default);
}

/// <summary>
/// Applies the outcome of a Genesys document request to the ticket behind it. It <b>never closes</b> a ticket: sent or failed, the ticket
/// stays open until the AI (<c>closedByAi</c>) or an employee closes it.
///
/// <para>
/// <b>Which ticket.</b> Only one the existing associations name: the ticket of the Genesys conversation the chatbot sent
/// (<c>conversationId</c> → its interaction), else the ticket that consumed the verification session. It must still be open, belong to
/// the same CRM customer when it has one, and — for a conversation — have been started from the verified contact's phone number.
/// Human follow-up tickets are left alone.
/// </para>
///
/// <para>
/// A failure or an unconfirmed outcome is recorded on the ticket for a person. Failures here never reach the caller.
/// </para>
/// </summary>
public sealed class DocumentDeliveryTicketService(
    IGenesysConversationRepository conversationRepository,
    ITicketRepository ticketRepository,
    ITicketAgentHandoffRepository handoffRepository,
    ITicketInteractionRepository interactionRepository,
    IAuditEntryWriter auditWriter,
    ICustomerVerificationUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    ILogger<DocumentDeliveryTicketService> logger) : IDocumentDeliveryTicketHandler
{
    public const string SentReason = "Requested document successfully sent via email.";
    public const string FailureReasonPrefix = "Document delivery failed — ";
    public const string TicketAuditEntityType = "Ticket";

    public async Task HandleAsync(
        DocumentDeliveryTicketContext context, DocumentDeliveryTicketUpdate update, CancellationToken cancellationToken = default)
    {
        try
        {
            var ticket = await FindTicketAsync(context, cancellationToken);
            if (ticket is null)
            {
                return;
            }

            var now = timeProvider.GetUtcNow().UtcDateTime;
            await RecordCustomerActivityAsync(context, cancellationToken);
            var detail = $"DocumentType={update.DocumentType};RecordId={update.RecordId};ErrorCode={update.Code ?? "(none)"};DeliveryRequestId={update.DeliveryRequestId}";

            if (update.Event == DocumentDeliveryTicketEvent.Unconfirmed)
            {
                await RecordOnTicketAsync(context, ticket, "DocumentDeliveryUnconfirmed",
                    $"{detail};AtUtc={now:O};Outcome=Unconfirmed — the document may already be in the customer's mailbox; it was not resent and the ticket was not closed.");
                return;
            }

            // The outcome never closes the ticket: it stays open until the AI (closedByAi) or an employee closes it. A sent document needs
            // no extra record; a failure is put on the ticket's trail for whoever picks it up.
            if (update.Event == DocumentDeliveryTicketEvent.Sent)
            {
                return;
            }

            var actual = string.IsNullOrWhiteSpace(update.Reason) ? "reason not reported" : update.Reason.Trim();
            if (!string.IsNullOrWhiteSpace(context.ProviderFailureCode))
            {
                actual += $" (provider code {context.ProviderFailureCode})";
            }

            await RecordOnTicketAsync(context, ticket, "DocumentDeliveryFailed", $"{detail};FailedAtUtc={now:O};Reason={actual}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not apply the outcome of document request {DeliveryRequestId} to its ticket.", update.DeliveryRequestId);
        }
    }

    public async Task RecordCustomerActivityAsync(DocumentDeliveryTicketContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            if (context.ConversationId is not { } conversationId
                || await FindInteractionAsync(context, conversationId, cancellationToken) is not { } interaction
                || interaction.LastCustomerInteractionAtUtc is null // only a conversation the rule already tracks (never Call Center / human-managed)
                || await FindTicketAsync(context, cancellationToken) is null)
            {
                return;
            }

            if (interaction.RecordCustomerInteraction(timeProvider.GetUtcNow().UtcDateTime, context.CallerEmployeeId))
            {
                await unitOfWork.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not record the document request as customer activity.");
        }
    }

    private async Task<Ticket?> FindTicketAsync(DocumentDeliveryTicketContext context, CancellationToken cancellationToken)
    {
        long ticketId;
        if (context.ConversationId is { } conversationId)
        {
            var interaction = await FindInteractionAsync(context, conversationId, cancellationToken);
            if (interaction is null || !SamePerson(interaction.CustomerPhone, context.ContactPhone))
            {
                return null;
            }

            ticketId = interaction.TicketId;
        }
        else if (context.ConsumedByTicketId is { } consumed)
        {
            ticketId = consumed;
        }
        else
        {
            return null;
        }

        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null
            || ticket.TicketStatus is not (TicketStatus.Open or TicketStatus.InProgress or TicketStatus.PendingCustomer)
            || (ticket.CrmBuyerCustomerId is { } ticketCustomer && ticketCustomer != context.CrmCustomerId))
        {
            return null;
        }

        // Human follow-up keeps the ticket open: Genesys flagged it as human work (leasing, a complaint), or a handoff is requested,
        // waiting, assigned or in progress. The document was delivered, but a person still owes the customer something on this ticket,
        // and only that person's authorized workflow ends it. This is judged on THIS ticket alone — a sibling ticket of the same
        // conversation neither protects nor endangers it.
        if ((await interactionRepository.ListByTicketIdAsync(ticketId, cancellationToken)).Any(i => i.RequiresHumanFollowUp)
            || (await handoffRepository.ListByTicketIdAsync(ticketId, cancellationToken)).Any(h => h.IsOpen))
        {
            return null;
        }

        return ticket;
    }

    /// <summary>
    /// The conversation's interaction for this document request: the exact (conversation, service request) one when the chatbot named a
    /// service request, otherwise the conversation's default interaction (the single one every conversation had before service requests).
    /// </summary>
    private Task<TicketInteraction?> FindInteractionAsync(
        DocumentDeliveryTicketContext context, string conversationId, CancellationToken cancellationToken) =>
        context.ServiceRequestId is { } serviceRequestId
            ? conversationRepository.GetByConversationAndServiceRequestAsync(conversationId, serviceRequestId, cancellationToken)
            : conversationRepository.GetByConversationIdAsync(conversationId, cancellationToken);

    /// <summary>Equal when both are phone numbers that normalise the same; if either is not a number there is nothing to contradict.</summary>
    private static bool SamePerson(string? conversationPhone, string? verifiedPhone)
    {
        if (!CustomerPhoneNumber.LooksLikeNumber(conversationPhone) || !CustomerPhoneNumber.LooksLikeNumber(verifiedPhone))
        {
            return true;
        }

        return CustomerPhoneNumber.AreSameNumber(conversationPhone, verifiedPhone);
    }

    private async Task RecordOnTicketAsync(DocumentDeliveryTicketContext context, Ticket ticket, string action, string after)
    {
        await auditWriter.WriteAsync(
            context.CallerEmployeeId, action, TicketAuditEntityType, ticket.TicketId.ToString(),
            beforeValue: ticket.TicketStatus.ToString(), afterValue: after, Guid.NewGuid(), CancellationToken.None);
        await unitOfWork.SaveChangesAsync(CancellationToken.None);
    }
}
