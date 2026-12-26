using TigerCS.Application.Abstractions;
using TigerCS.Application.Modules.GenesysIntegration.Abstractions;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.GenesysIntegration.Services;

/// <summary>What the stored facts of a ticket say about a person's involvement, strongest first.</summary>
public enum HumanInvolvementKind
{
    /// <summary>Nothing but the AI: the only answer under which inactivity may close the ticket.</summary>
    AiOnly,

    /// <summary>A person took part (wrote, connected, was assigned by a person, worked the ticket).</summary>
    Confirmed,

    /// <summary>A person was asked for. Permanent, like participation.</summary>
    Requested,

    /// <summary>An agent was only named, offered, ringing or automatically assigned: not proof of a person, and not proof of an AI-only conversation.</summary>
    Unknown
}

public sealed record HumanInvolvement(HumanInvolvementKind Kind, string Reason)
{
    public static readonly HumanInvolvement None = new(HumanInvolvementKind.AiOnly, "AiOnly");
}

/// <summary>
/// The ticket-level "is this conversation still AI-only?" question the chatbot inactivity job asks, over EVERY interaction of the ticket.
/// Read-only. It never depends on a successful user mapping: an unmapped agent id that is not a configured bot id is enough to keep a ticket open.
/// </summary>
public sealed class TicketHumanInvolvementEvaluator(
    GenesysOptions options,
    IGenesysConversationRepository conversationRepository,
    ITicketInteractionRepository interactionRepository,
    ITicketInteractionHandlerRepository handlerRepository,
    ITicketAgentHandoffRepository handoffRepository,
    ITicketAssignmentRepository assignmentRepository,
    ITicketNoteRepository noteRepository,
    IAuditEntryReader auditReader)
{
    /// <summary>Audit action recording that Genesys reported an agent CONNECTED, whether or not the id maps to a TigerCS user.</summary>
    public const string ParticipationConfirmedAction = "TicketHumanParticipationConfirmed";

    public async Task<HumanInvolvement> EvaluateAsync(Ticket ticket, CancellationToken cancellationToken = default)
    {
        var interactions = await interactionRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken);
        var messages = await conversationRepository.ListMessagesForInteractionsAsync(
            [.. interactions.Select(i => i.TicketInteractionId)], cancellationToken);
        var handlers = await handlerRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken);
        var handoffs = await handoffRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken);

        var confirmed =
            messages.Values.Any(list => list.Any(m => m.Sender == InteractionMessageSender.HumanAgent)) ? "HumanAgentActive"
            : handlers.Any(h => h.Source is not (InteractionHandlerSource.Update or InteractionHandlerSource.ConversationEnd)
                && !options.IsBotAgent(h.GenesysAgentUserId)) ? "AgentConnected"
            : handoffs.Any(h => h.Status is AgentHandoffStatus.InProgress or AgentHandoffStatus.Completed) ? "HandoffWorked"
            : ticket.FirstHumanResponseAtUtc is not null ? "FirstHumanResponse"
            : interactions.Any(i => i.Source != InteractionContextSource.Genesys) ? "NonGenesysInteraction"
            : (await assignmentRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken))
                .Any(a => a.AssigningActorEmployeeId is not null) ? "AssignedByPerson"
            : await noteRepository.CountByTicketIdAsync(ticket.TicketId, cancellationToken) > 0 ? "InternalNote"
            : (await auditReader.ListForTicketAsync(ticket.TicketId, [], [ParticipationConfirmedAction], cancellationToken)).Count > 0 ? "AgentConnected"
            : null;
        if (confirmed is not null)
        {
            return new HumanInvolvement(HumanInvolvementKind.Confirmed, confirmed);
        }

        if (interactions.Any(i => i.RequiresHumanFollowUp))
        {
            return new HumanInvolvement(HumanInvolvementKind.Requested, "HumanFollowUpRequired");
        }

        if (handoffs.Any(h => h.Status != AgentHandoffStatus.NotRequired))
        {
            return new HumanInvolvement(HumanInvolvementKind.Requested, "HandoffRequested");
        }

        if (ticket.CurrentOwnerEmployeeId is not null)
        {
            return new HumanInvolvement(HumanInvolvementKind.Unknown, "AutomaticAssignment");
        }

        if (handlers.Any(h => !options.IsBotAgent(h.GenesysAgentUserId))
            || interactions.Any(i => (i.HandledByUserId is not null && !options.IsBotAgent(i.GenesysAgentUserId))
                || (!string.IsNullOrWhiteSpace(i.GenesysAgentId) && !options.IsBotAgent(i.GenesysAgentId))))
        {
            return new HumanInvolvement(HumanInvolvementKind.Unknown, "AgentNamedNotConfirmed");
        }

        return HumanInvolvement.None;
    }
}
