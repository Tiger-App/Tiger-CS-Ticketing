using TigerCS.Application.Abstractions;
using TigerCS.Application.Modules.GenesysIntegration.Abstractions;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.GenesysIntegration.Services;

/// <summary>
/// "Has a person handled this ticket, or been asked to?" - answered over EVERY interaction of the ticket, for the explicit AI closure
/// (<c>closedByAi</c>). Read-only. An automatic assignment, or an agent only named or ringing, is not human handling.
/// </summary>
public sealed class TicketHumanInvolvementEvaluator(
    IGenesysConversationRepository conversationRepository,
    ITicketInteractionRepository interactionRepository,
    ITicketInteractionHandlerRepository handlerRepository,
    ITicketAgentHandoffRepository handoffRepository,
    ITicketAssignmentRepository assignmentRepository,
    ITicketNoteRepository noteRepository,
    IAuditEntryReader auditReader)
{
    /// <summary>Audit action recording that Genesys reported an agent CONNECTED whose id maps to no TigerCS user.</summary>
    public const string ParticipationConfirmedAction = "TicketHumanParticipationConfirmed";

    /// <summary>The first evidence found of a person, or null when there is none.</summary>
    public async Task<string?> FindEvidenceAsync(Ticket ticket, CancellationToken cancellationToken = default)
    {
        var interactions = await interactionRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken);
        if (interactions.Any(i => i.RequiresHumanFollowUp))
        {
            return "HumanFollowUpRequired";
        }

        if ((await handoffRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken)).Any(h => h.Status != AgentHandoffStatus.NotRequired))
        {
            return "Handoff";
        }

        var messages = await conversationRepository.ListMessagesForInteractionsAsync(
            [.. interactions.Select(i => i.TicketInteractionId)], cancellationToken);
        if (messages.Values.Any(list => list.Any(m => m.Sender == InteractionMessageSender.HumanAgent)))
        {
            return "HumanAgentMessage";
        }

        // A handler taken only from the top-level agentId (Update / ConversationEnd) may be an agent who was merely offered the conversation.
        if ((await handlerRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken))
            .Any(h => h.Source is not (InteractionHandlerSource.Update or InteractionHandlerSource.ConversationEnd)))
        {
            return "AgentConnected";
        }

        if (ticket.FirstHumanResponseAtUtc is not null)
        {
            return "FirstHumanResponse";
        }

        // An automatic assignment has no assigning actor.
        if ((await assignmentRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken)).Any(a => a.AssigningActorEmployeeId is not null))
        {
            return "AssignedByPerson";
        }

        if (await noteRepository.CountByTicketIdAsync(ticket.TicketId, cancellationToken) > 0)
        {
            return "InternalNote";
        }

        return (await auditReader.ListForTicketAsync(ticket.TicketId, [], [ParticipationConfirmedAction], cancellationToken)).Count > 0
            ? "UnmappedAgentConnected"
            : null;
    }
}
