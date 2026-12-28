using TigerCS.Application.Abstractions;
using TigerCS.Application.Modules.GenesysIntegration.Abstractions;
using TigerCS.Application.Modules.IdentityAndAccess.Abstractions;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.GenesysIntegration.Services;

/// <summary>
/// When a chat has been silent past its timeout and a person has spoken in it, the ticket is human work: the interaction is flagged for human
/// follow-up (sticky, stops both timers) and the reason is audited. It <b>never closes, resolves or cancels</b> anything - it has no access to the
/// lifecycle. A silent chat with no human line is not touched: its timers stay recorded and the ticket stays open.
/// </summary>
public sealed class ChatbotHumanFollowUpAppService(
    GenesysOptions options,
    IGenesysConversationRepository conversationRepository,
    ITicketRepository ticketRepository,
    ITicketAgentHandoffRepository handoffRepository,
    IDepartmentRepository departmentRepository,
    ITicketingUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    IAuditEntryWriter auditWriter)
{
    /// <summary>Upper bound on candidates examined per job run; the next run takes the rest.</summary>
    public const int BatchSize = 100;

    /// <summary>Kept from earlier releases: the Activity timeline reads it.</summary>
    public const string AuditAction = "ChatbotInactivityCloseSkippedHumanActive";

    /// <summary>Ids of silent interactions that hold a human agent's line - candidates only; each is re-checked.</summary>
    public async Task<IReadOnlyList<long>> ListDueAsync(CancellationToken cancellationToken = default)
    {
        if (!options.Enabled)
        {
            return [];
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        return await conversationRepository.ListSilentWithHumanAgentMessageAsync(
            now - options.CustomerInactivityTimeout, now - options.AwaitingReplyTimeout, BatchSize, cancellationToken);
    }

    /// <summary>True when the interaction was flagged for human follow-up by this call.</summary>
    public async Task<bool> TryFlagAsync(long ticketInteractionId, CancellationToken cancellationToken = default)
    {
        var interaction = options.Enabled ? await conversationRepository.GetByIdAsync(ticketInteractionId, cancellationToken) : null;
        if (interaction is null || interaction.IsEnded || interaction.InactivityClosedAtUtc is not null)
        {
            return false;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var customerClock = interaction.LastCustomerInteractionAtUtc is not null;
        var due = customerClock
            ? options.CustomerInactivityTimeout is { } inactivity && interaction.IsCustomerInactive(now, inactivity)
            : options.AwaitingReplyTimeout is { } awaiting && interaction.IsInactivityTimeoutDue(now, awaiting);
        if (!due
            || !(await conversationRepository.ListMessagesAsync(ticketInteractionId, cancellationToken))
                .Any(m => m.Sender == InteractionMessageSender.HumanAgent))
        {
            return false;
        }

        var reporter = customerClock
            ? interaction.LastCustomerInteractionReportedByEmployeeId
            : interaction.AwaitingCustomerReplyReportedByEmployeeId;
        var ticket = await ticketRepository.GetByIdAsync(interaction.TicketId, cancellationToken);

        // Already closed, owned or handed off (and, on the customer clock, not a chat this rule governs): a person or a workflow has it already.
        var excluded = reporter is null
            || ticket is null
            || ticket.TicketStatus is not (TicketStatus.Open or TicketStatus.InProgress or TicketStatus.PendingCustomer)
            || ticket.CurrentOwnerEmployeeId is not null
            || await handoffRepository.GetOpenByInteractionIdAsync(ticketInteractionId, cancellationToken) is not null
            || (customerClock
                && (!interaction.IsWebsiteOrChatbotConversation
                    || interaction.HandledByUserId is not null
                    || await CustomerInactivityScope.IsCallCenterTicketAsync(ticket, departmentRepository, cancellationToken)));

        if (excluded)
        {
            // Stop re-examining it every run.
            if (customerClock)
            {
                interaction.StopTrackingCustomerInteraction();
            }
            else
            {
                interaction.CancelAwaitingCustomerReply();
            }
        }
        else
        {
            interaction.MarkRequiresHumanFollowUp();
            await auditWriter.WriteAsync(
                reporter, AuditAction, "Ticket", ticket!.TicketId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                beforeValue: null,
                afterValue: $"TicketId={ticket.TicketId};InteractionId={ticketInteractionId};Reason=HumanAgentActive;TicketStatus={ticket.TicketStatus}",
                correlationId: Guid.NewGuid(),
                cancellationToken);
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (TicketConcurrentlyModifiedException)
        {
            return false;
        }

        return !excluded;
    }
}
