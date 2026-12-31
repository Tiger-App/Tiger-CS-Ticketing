using TigerCS.Application.Modules.CustomerVerification.Abstractions;
using TigerCS.Application.Abstractions;
using TigerCS.Application.Modules.GenesysIntegration.Abstractions;
using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.IdentityAndAccess.Abstractions;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.GenesysIntegration.Services;

/// <summary>
/// The one update contract Genesys consumes — a <b>facade</b> over the
/// conversation-end and human-handoff services, not a reimplementation of
/// either.
///
/// <para>
/// <b>Why a facade.</b> Genesys asked for three externally consumable
/// contracts: create, look up, update. The behaviour behind "update" already
/// existed as separate services with their own rules, idempotency and tests;
/// splitting one integration concept across three routes made the external
/// surface wider than the integration actually is. This composes them, so
/// there is exactly one place Genesys sends changes and exactly one place
/// each rule lives.
/// </para>
///
/// <para>
/// <b>Genesys owns the conversation; TigerCS owns the ticket.</b> The only
/// things this accepts are conversation facts — who is handling it, when it
/// ended, what was said, whether it needs a human. Category, request type,
/// priority, status, owner, department, resolution and closure are absent
/// from the contract by design: they move through their own TigerCS
/// operations, with their own authorization and SLA consequences. Genesys
/// cannot reach them from here at all.
/// </para>
///
/// <para>
/// <b>Nothing in this call closes a ticket.</b> Ending a conversation finalizes the
/// interaction and stores the transcript; the ticket carries on under the
/// existing lifecycle. The response echoes the ticket's unchanged status to
/// make that visible on every call. The one automatic closure — a chatbot
/// that waited more than the configured time for a customer reply — happens
/// later, in <c>ChatbotInactivityCloseAppService</c> driven by a background
/// job; this call only starts or cancels the persisted timer it reads.
/// </para>
///
/// <para>
/// <b>Validated before anything is written.</b> The conversation must resolve
/// to an interaction on the ticket in the route — that cross-check is what
/// stops a transcript being applied to the wrong ticket — and a malformed
/// transcript is refused by the end service before it writes, so a bad
/// update never leaves a half-applied conversation.
/// </para>
/// </summary>
public sealed class GenesysTicketUpdateAppService(
    GenesysOptions options,
    IGenesysConversationRepository conversationRepository,
    ITicketRepository ticketRepository,
    IDepartmentRepository departmentRepository,
    ITicketAgentHandoffRepository handoffRepository,
    ITicketingUnitOfWork unitOfWork,
    GenesysConversationEndAppService conversationEndAppService,
    GenesysAgentHandoffAppService agentHandoffAppService,
    GenesysAgentResolutionAppService agentResolution,
    IAuditEntryWriter auditWriter,
    ITicketWorkflowEventRepository workflowEventRepository,
    TimeProvider timeProvider,
    GenesysRequestTypeClassificationAppService classificationAppService,
    TicketLifecycleAppService lifecycleAppService,
    GenesysAgentHandlingHistory handlingHistory,
    GenesysInteractionHandlerRecorder? handlerRecorder = null,
    TicketAutoAssignmentService? autoAssignmentService = null,
    GenesysAnsweringAgentAssignmentService? answeringAgentAssignment = null,
    ITicketAssignmentRepository? ticketAssignmentRepository = null,
    ITicketNoteRepository? ticketNoteRepository = null,
    DefaultClassificationService? defaultClassification = null,
    GenesysAgentOfferRecorder? offerRecorder = null,
    IAuditEntryReader? auditReader = null,
    TicketHumanInvolvementEvaluator? involvementEvaluator = null)
{
    /// <summary>The exact closure reason recorded when the AI finishes the conversation.</summary>
    public const string ClosedByAiReason = "Closed by AI";

    public async Task<GenesysTicketUpdateResult> UpdateAsync(
        Guid callerEmployeeId, long ticketId, GenesysTicketUpdateDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Every instant Genesys sent is UTC from here on (see GenesysTimestamps): an offset-bearing or zoneless value is never stored as local wall-clock time.
        // An event cannot be later than the moment it was received: an impossible start time is dropped, a connect / end time is limited to receipt.
        var timestamps = new GenesysTimestampContext(timeProvider.GetUtcNow().UtcDateTime, options.FutureTimestampTolerance);
        request = GenesysTimestamps.Normalize(request, timestamps);

        if (!options.Enabled)
        {
            return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.IntegrationDisabled);
        }

        if (string.IsNullOrWhiteSpace(request.ConversationId))
        {
            return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.ConversationIdRequired);
        }

        var conversationId = request.ConversationId.Trim();

        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.TicketNotFound);
        }

        // The interaction is addressed by BOTH identifiers: a conversation may carry several tickets (one per distinct service request),
        // and an update to one of them must land on that ticket's own interaction, never on a sibling's.
        var interaction = await conversationRepository.GetByConversationAndTicketAsync(conversationId, ticketId, cancellationToken);
        if (interaction is null)
        {
            // The cross-check. Both identifiers are the caller's; agreeing with one of them and guessing about the other would
            // silently attach a transcript, or pending human work, to somebody else's ticket.
            if (await conversationRepository.GetByConversationIdAsync(conversationId, cancellationToken) is { } other)
            {
                return GenesysTicketUpdateResult.Failure(
                    GenesysTicketUpdateOutcome.ConversationTicketMismatch,
                    $"Conversation '{conversationId}' belongs to ticket {other.TicketId}, not {ticketId}.");
            }

            return GenesysTicketUpdateResult.Failure(
                GenesysTicketUpdateOutcome.ConversationNotFound,
                "This conversation never produced a ticket, so there is nothing to update.");
        }

        if (timestamps.Describe() is { } timestampAnomaly)
        {
            // Evidence for the audit trail (saved with the next write of this update): what was sent, in which wire form, and what was done with it.
            await auditWriter.WriteAsync(
                callerEmployeeId, GenesysAuditActions.TimestampAnomaly, "Ticket", ticket.TicketId.ToString(),
                beforeValue: null, afterValue: $"TicketId={ticket.TicketId};ConversationId={conversationId};{timestampAnomaly}",
                Guid.NewGuid(), cancellationToken);
        }

        // Checked before anything is written, like the transcript: a
        // confirmation that does not actually confirm must not leave the rest
        // of the update half-applied.
        if (request.CustomerConfirmation is { ConfirmedResolved: not true })
        {
            return GenesysTicketUpdateResult.Failure(
                GenesysTicketUpdateOutcome.InvalidCustomerConfirmation,
                "customerConfirmation records only an explicit confirmation — send confirmedResolved: true, or omit the part.");
        }

        // The handoff vocabulary is checked up front too: a request that will be refused for an unrecognized mode or trigger must not
        // leave its classification applied behind it (no partial writes on a refused update).
        if (request.Handoff is { Required: true } handoffToCheck)
        {
            if (!string.IsNullOrWhiteSpace(handoffToCheck.Mode) && !NamedEnum.TryParse<AgentHandoffMode>(handoffToCheck.Mode, out _))
            {
                return GenesysTicketUpdateResult.Failure(
                    GenesysTicketUpdateOutcome.InvalidHandoffMode,
                    $"'{handoffToCheck.Mode}' is not a recognized follow-up mode. Use Callback, ContinueChat, ReplyInChannel or HumanTakeover, or omit it.");
            }

            if (!string.IsNullOrWhiteSpace(handoffToCheck.Trigger) && !NamedEnum.TryParse<HandoffTrigger>(handoffToCheck.Trigger, out _))
            {
                return GenesysTicketUpdateResult.Failure(
                    GenesysTicketUpdateOutcome.InvalidHandoffTrigger,
                    $"'{handoffToCheck.Trigger}' is not a recognized handoff trigger. Use CustomerRequestedHuman, "
                    + "AiConnectionLost, AiEscalated, RoutingDecision or AgentTransfer, or omit it.");
            }
        }

        // Human work can only be queued on a ticket that can still be worked. On a Closed ticket the work item would sit WaitingForAgent where
        // nobody can claim it (claiming is refused on a closed ticket) and the customer's request for a person would be silently lost; it is refused
        // up front instead - nothing written - so Genesys learns the ticket is closed and can open a new one (a new serviceRequestId) for the new request.
        if (request.Handoff is { Required: true } && ticket.TicketStatus == TicketStatus.Closed)
        {
            // Refused for the caller, and recorded as evidence: the same conversation arriving after closure is audit-only, never a change.
            await auditWriter.WriteAsync(
                callerEmployeeId, GenesysAuditActions.EventIgnoredOnClosedTicket, "Ticket", ticket.TicketId.ToString(),
                beforeValue: null,
                afterValue: $"TicketId={ticket.TicketId};ConversationId={conversationId};TicketStatus={ticket.TicketStatus};HumanSignal=None;"
                    + $"RoutingAgentId=(none);HandoffRequired=True;EventAtUtc=(none);RecordedAtUtc={timeProvider.GetUtcNow().UtcDateTime:O};TicketChanged=false",
                Guid.NewGuid(), cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);

            return GenesysTicketUpdateResult.Failure(
                GenesysTicketUpdateOutcome.TicketClosed,
                "The ticket is closed, so human follow-up cannot be queued on it. Create a new ticket for the new request "
                + "(POST /api/genesys/tickets with a new serviceRequestId).");
        }

        // Transcript messages are validated up front for the same reason: a malformed live message must not leave a classification or a
        // handoff applied behind a refused update.
        if (request.Transcript is { Count: > 0 } liveMessages && !GenesysConversationEndAppService.IsValidTranscript(liveMessages, out var liveError))
        {
            return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.InvalidTranscript, liveError);
        }

        if (request.Ended?.Transcript is { Count: > 0 } finalMessages && !GenesysConversationEndAppService.IsValidTranscript(finalMessages, out var finalError))
        {
            return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.InvalidTranscript, finalError);
        }

        // The request type the bot identified, validated and applied before
        // anything else: an invalid or conflicting one refuses the update
        // outright, and the department / owner it sets is what the handoff,
        // routing and timer logic below must see. Repeating the same request
        // type is a no-op, so a redelivered update stays idempotent.
        GenesysClassificationResult? classification = null;
        if (request.RequestType is { IsSupplied: true } requestType)
        {
            classification = await classificationAppService.ClassifyAsync(
                callerEmployeeId, ticketId, conversationId, requestType, "GenesysUpdate", cancellationToken,
                voiceOwnership: interaction.ChannelId == WellKnownChannels.Phone,
                awaitGenesysConfirmation: GenesysMessagingAssignmentPolicy.IsMessagingChannel(interaction.ChannelId));

            var classificationFailure = classification.Outcome switch
            {
                GenesysClassificationOutcome.RequestTypeInvalid => (GenesysTicketUpdateOutcome?)GenesysTicketUpdateOutcome.InvalidRequestType,
                GenesysClassificationOutcome.RequestTypeConflict => GenesysTicketUpdateOutcome.RequestTypeConflict,
                GenesysClassificationOutcome.TicketClosed => GenesysTicketUpdateOutcome.TicketClosed,
                GenesysClassificationOutcome.ConcurrencyConflict => GenesysTicketUpdateOutcome.ConcurrencyConflict,
                GenesysClassificationOutcome.TicketNotFound => GenesysTicketUpdateOutcome.TicketNotFound,
                _ => null
            };

            if (classificationFailure is { } failure)
            {
                return GenesysTicketUpdateResult.Failure(failure, classification.Detail);
            }
        }

        // A ticket a person is now asked to handle (human follow-up, a handoff, or a connected agent) must carry a valid classification: a request
        // type applied above wins; otherwise one that is still missing, partial or invalid takes the default. Classification only - the owner, the
        // department, the priority, the SLA and the status are untouched, and a valid classification is never replaced.
        // Closed is terminal: a late event never classifies, routes, assigns or reopens a Closed ticket (see ClosedTicketGuard).
        var ticketIsClosed = ClosedTicketGuard.IsTerminal(ticket);

        // A connected agent whose id maps to nobody leaves no handler, owner or follow-up flag: record the fact, so a later closedByAi sees it.
        if (!ticketIsClosed)
        {
            await RecordUnmappedConnectedAgentAsync(callerEmployeeId, ticket, interaction.ChannelId, conversationId, request, cancellationToken);
        }

        // The new AI-ownership / answering-agent rules apply to PHONE interactions only; every digital channel keeps its previous assignment behaviour
        // (until its own requirements are finalised). Closed-ticket protection is NOT channel-specific and applies everywhere.
        var isVoice = interaction.ChannelId == WellKnownChannels.Phone;

        if (defaultClassification is not null
            && !ticketIsClosed
            && (request.HumanFollowUpRequired == true || request.Handoff is { Required: true } || NullIfBlank(request.Routing?.AgentId) is not null)
            && await defaultClassification.EnsureClassifiedAsync(
                ticket, "A person was asked to handle a ticket without a valid classification", callerEmployeeId, save: true, cancellationToken)
                == DefaultClassificationApplyOutcome.ConfigurationMissing)
        {
            // Controlled configuration failure: the ticket is not handed to a person half classified, nothing is moved, and the error is audited.
            var error = await defaultClassification.DescribeConfigurationGapAsync(ticket.OriginatingDepartmentId, cancellationToken)
                ?? "the default classification is not configured";
            await auditWriter.WriteAsync(
                callerEmployeeId, DefaultClassificationAuditActions.ConfigurationError, "Ticket", ticket.TicketId.ToString(),
                beforeValue: null,
                afterValue: $"Handling=Human;DepartmentId={ticket.OriginatingDepartmentId};Error={error};Action=Run EnsureDefaultGeneralClassification.sql",
                Guid.NewGuid(), cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.DefaultClassificationNotConfigured, error);
        }

        // Live transcript first among the conversation facts: whoever picks the interaction up next (the handoff below may be what asks for
        // them) finds everything said so far already stored, and a human line in it is what satisfies First Response.
        var transcriptCount = (int?)null;
        var firstResponseWasOpenBeforeThisUpdate = ticket.FirstHumanResponseAtUtc is null;   // see FirstResponseBelongsToAsync
        if (request.Transcript is { Count: > 0 })
        {
            var appended = await conversationEndAppService.AppendTranscriptAsync(
                callerEmployeeId, conversationId, request.Transcript, cancellationToken, ticketId);

            if (appended.Outcome == GenesysTranscriptAppendOutcome.Conflict)
            {
                return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.ConcurrencyConflict, appended.Detail);
            }

            if (appended.Outcome is GenesysTranscriptAppendOutcome.InvalidTranscript or GenesysTranscriptAppendOutcome.ConversationNotFound
                or GenesysTranscriptAppendOutcome.IntegrationDisabled)
            {
                return GenesysTicketUpdateResult.Failure(
                    appended.Outcome == GenesysTranscriptAppendOutcome.InvalidTranscript
                        ? GenesysTicketUpdateOutcome.InvalidTranscript
                        : GenesysTicketUpdateOutcome.ConversationNotFound,
                    appended.Detail);
            }

            transcriptCount = appended.Total;
        }

        // Human handoff first: a conversation that ends in the same update
        // must still leave its pending work outstanding and actionable, and
        // requesting the handoff before the end event is the order that reads
        // the way the real sequence happened.
        var handoffStatus = (string?)null;
        var handoffId = (long?)null;

        if (request.Handoff is { } handoff)
        {
            if (handoff.Required == true)
            {
                // routing.agentId is the agent Genesys reports as CONNECTED (answered). Passing it lets the handoff give the ticket straight to
                // that agent instead of Round Robin; request.AgentId / handoff.AgentAvailable only say who is assigned, which is not an answer.
                var requested = await agentHandoffAppService.RequestAsync(
                    callerEmployeeId,
                    new GenesysHandoffRequestDto(
                        conversationId, handoff.AgentAvailable, handoff.Mode, handoff.Reason, handoff.Trigger,
                        request.AgentId, request.AgentName, handoff.WorkItemId, TicketId: ticketId),
                    options.AssignOnAnswer ? NullIfBlank(request.Routing?.AgentId) : null,
                    cancellationToken);

                if (requested.Outcome is not (GenesysHandoffOutcome.HandoffRecorded or GenesysHandoffOutcome.AlreadyRequested))
                {
                    return Translate(requested);
                }

                handoffStatus = requested.Status;
                handoffId = requested.TicketAgentHandoffId;
            }
            else if (handoff.Required == false)
            {
                // An EXPLICIT false stands outstanding work down: the AI
                // resumed, or the human is no longer needed. Omitted (null)
                // never reaches here — an update that carries only
                // AssignedAgentId must not cancel the very work it is
                // reporting an assignment for. Nothing outstanding answers
                // AlreadyResolved, which is the idempotent case and not a
                // failure — so the update as a whole still succeeds and
                // simply reports the work's state.
                var cancelled = await agentHandoffAppService.CancelAsync(
                    callerEmployeeId,
                    new GenesysHandoffCancellationDto(conversationId, handoff.Reason, ticketId),
                    cancellationToken);

                if (cancelled.Outcome is not (GenesysHandoffOutcome.HandoffCancelled or GenesysHandoffOutcome.AlreadyResolved))
                {
                    return Translate(cancelled);
                }

                if (cancelled.Outcome == GenesysHandoffOutcome.HandoffCancelled)
                {
                    handoffStatus = cancelled.Status;
                    handoffId = cancelled.TicketAgentHandoffId;
                }
            }

            if (!string.IsNullOrWhiteSpace(handoff.AssignedAgentId))
            {
                var assigned = await agentHandoffAppService.UpdateAssignmentAsync(
                    callerEmployeeId,
                    new GenesysHandoffAssignmentDto(conversationId, handoff.AssignedAgentId, request.AgentName, TicketId: ticketId),
                    cancellationToken);

                if (assigned.Outcome != GenesysHandoffOutcome.AssignmentRecorded)
                {
                    return Translate(assigned);
                }

                handoffStatus = assigned.Status;
                handoffId = assigned.TicketAgentHandoffId;
            }
        }

        // Routing: the queue the conversation is in now and the agent it is
        // connected to — a queue change, an agent connecting, a transfer.
        // Same interaction, same ticket; the ticket itself is not touched.
        if (request.Routing is not null || request.StartedAtUtc is not null)
        {
            await RecordRoutingAsync(callerEmployeeId, interaction, request, cancellationToken);
        }

        // The agent Genesys reports as CONNECTED (answered / accepted - never ringing or merely assigned) owns the ticket: given to them
        // directly, in the Call Center, not to the next agent in the rotation. An agent who cannot take it (unmapped, deactivated, locked
        // out ...) leaves the ticket in the Call Center queue flagged for manual assignment. A human owner, or a person's transfer, stands:
        // later events never overwrite either. Idempotent per agent.
        //
        // PRECEDENCE (digital channels): routing.agentId is the actual connected-agent evidence and goes first. When it cannot be resolved AT ALL
        // (an id that maps to nobody - a bot, an unknown id, an e-mail no account carries) valid human transcript evidence is evaluated instead of
        // flagging the ticket for manual assignment. A routing agent that IS a known person (even one who cannot take the ticket, or an ambiguous
        // e-mail) is never overridden by the transcript. Voice keeps its own rules, unchanged.
        var routingAgentValue = NullIfBlank(request.Routing?.AgentId);
        string? transcriptEvidenceAgentId = null;
        var routingDeferredToTranscript = false;
        if (!ticketIsClosed && options.AssignOnAnswer && options.AssignOnTranscriptEvidence && answeringAgentAssignment is not null)
        {
            transcriptEvidenceAgentId = await FirstResolvableHumanSenderAsync(request, cancellationToken);
            if (!isVoice && routingAgentValue is not null && transcriptEvidenceAgentId is not null)
            {
                routingDeferredToTranscript = (await agentResolution.ResolveForChannelAsync(routingAgentValue, interaction.ChannelId, cancellationToken)).Outcome
                    is GenesysAgentResolutionOutcome.NotMapped or GenesysAgentResolutionOutcome.Invalid;
            }
        }

        // NON-PHONE channels (approved business rule): a top-level agentId that resolves to an eligible human agent is itself an assignment signal -
        // no routing.agentId, second update or transcript line is needed. The connected agent (routing.agentId) and the person who actually wrote
        // (transcript) keep precedence; an unmapped or ineligible top-level id changes nothing, as before. Phone is unchanged.
        string? reportedAssigneeId = null;
        if (!ticketIsClosed && !isVoice && options.AssignOnAnswer && answeringAgentAssignment is not null
            && transcriptEvidenceAgentId is null
            && NullIfBlank(request.AgentId) is { } topLevelAgentId
            && (routingAgentValue is null
                || (await agentResolution.ResolveForChannelAsync(routingAgentValue, interaction.ChannelId, cancellationToken)).Outcome
                    is GenesysAgentResolutionOutcome.NotMapped or GenesysAgentResolutionOutcome.Invalid)
            && await answeringAgentAssignment.IsEligibleAsync(topLevelAgentId, interaction.ChannelId, cancellationToken))
        {
            reportedAssigneeId = topLevelAgentId;
        }

        if (!ticketIsClosed && options.AssignOnAnswer && answeringAgentAssignment is not null && routingAgentValue is { } answeringAgentId && !routingDeferredToTranscript
            && reportedAssigneeId is null)
        {
            var answered = await answeringAgentAssignment.ApplyConnectedAgentAsync(
                callerEmployeeId, ticket, interaction, answeringAgentId, source: "Routing", cancellationToken,
                firstResponseIsFromTheAnsweringAgent: firstResponseWasOpenBeforeThisUpdate && await FirstResponseBelongsToAsync(request, answeringAgentId, interaction.ChannelId, cancellationToken),
                connectedAtUtc: request.Routing?.ConnectedAtUtc, allowOwnerTransfer: options.ReassignOnTransfer && !interaction.IsEnded);   // only a CONFIRMED connected agent (routing.agentId) can take the ticket - never ringing / an offer / a transfer attempt. VOICE too (approved): when a transferred call is actually answered by another human, the existing ticket is reassigned to them (history preserved); a transfer nobody answers leaves the owner
            if (answered.Outcome == AnswerAssignmentOutcome.ConcurrencyConflict)
            {
                return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.ConcurrencyConflict, answered.Detail);
            }
        }

        // A person who WROTE to the customer (a HumanAgent transcript line carrying their Genesys id) received the interaction even when no
        // routing.agentId arrived: that mapped person owns the ticket - never the next name in the rotation. An agent who cannot take it
        // (not a CS Agent / Call Center member, deactivated, ...) leaves the ticket flagged in the Call Center queue. An id that maps to
        // nobody is not guessed at: the line still counts as human work and the ticket takes the Round Robin route below.
        if (!ticketIsClosed && options.AssignOnAnswer && options.AssignOnTranscriptEvidence && answeringAgentAssignment is not null
            && (routingAgentValue is null || routingDeferredToTranscript)
            && transcriptEvidenceAgentId is { } humanSenderId)
        {
            var answered = await answeringAgentAssignment.ApplyConnectedAgentAsync(
                callerEmployeeId, ticket, interaction, humanSenderId, source: "Transcript", cancellationToken,
                firstResponseIsFromTheAnsweringAgent: firstResponseWasOpenBeforeThisUpdate && await FirstResponseBelongsToAsync(request, humanSenderId, interaction.ChannelId, cancellationToken),
                identityIsTranscriptSenderId: true,
                // NOT back-dated: this is late evidence, not an acceptance event, so the assignment happens (and is recorded) when TigerCS
                // received it. The reply's own time is kept beside it for the audit trail only.
                evidenceAtUtc: GenesysHumanHandlingEvidence.HumanSenderIds(request)
                    .Where(h => string.Equals(h.SenderId, humanSenderId, StringComparison.OrdinalIgnoreCase))
                    .Select(h => (DateTime?)h.FirstSentAtUtc).FirstOrDefault());
            if (answered.Outcome == AnswerAssignmentOutcome.ConcurrencyConflict)
            {
                return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.ConcurrencyConflict, answered.Detail);
            }
        }

        if (reportedAssigneeId is not null)
        {
            // Never a transfer (allowOwnerTransfer: false): a top-level agentId can be a late or repeated mention of an earlier agent, so it gives an
            // unowned (or only automatically pre-assigned) ticket to that person and never takes it from a human owner. Moving an owned ticket still
            // takes routing.agentId or transcript evidence. First Response is not recorded by this: nobody has replied yet.
            var answered = await answeringAgentAssignment!.ApplyConnectedAgentAsync(
                callerEmployeeId, ticket, interaction, reportedAssigneeId, source: "AgentId", cancellationToken,
                firstResponseIsFromTheAnsweringAgent: firstResponseWasOpenBeforeThisUpdate && await FirstResponseBelongsToAsync(request, reportedAssigneeId, interaction.ChannelId, cancellationToken));
            if (answered.Outcome == AnswerAssignmentOutcome.ConcurrencyConflict)
            {
                return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.ConcurrencyConflict, answered.Detail);
            }
        }

        // An agent connecting to a conversation whose human work is still
        // waiting IS the human taking it: recorded on that same work item,
        // through the same assignment path as handoff.assignedAgentId. Only
        // while it is WaitingForAgent — work a TigerCS agent is already
        // handling is never reassigned by a Genesys routing event — and never
        // when this same update states the handoff explicitly.
        if (!ticketIsClosed
            && (reportedAssigneeId ?? NullIfBlank(request.Routing?.AgentId)) is { } connectedAgentId
            && request.Handoff is not { Required: true } && NullIfBlank(request.Handoff?.AssignedAgentId) is null
            && await handoffRepository.GetOpenByInteractionIdAsync(interaction.TicketInteractionId, cancellationToken)
                is { Status: AgentHandoffStatus.WaitingForAgent })
        {
            var taken = await agentHandoffAppService.UpdateAssignmentAsync(
                callerEmployeeId,
                new GenesysHandoffAssignmentDto(conversationId, connectedAgentId, reportedAssigneeId is not null ? request.AgentName : request.Routing!.AgentName, TicketId: ticketId),
                cancellationToken);

            if (taken.Outcome == GenesysHandoffOutcome.AssignmentRecorded)
            {
                handoffStatus = taken.Status;
                handoffId = taken.TicketAgentHandoffId;
            }
        }

        // The conversation's own ending — transcript included. Write-once in
        // the domain, so a redelivered end answers AlreadyEnded without
        // moving the recorded time or re-storing the transcript.
        transcriptCount = await conversationRepository.CountMessagesAsync(interaction.TicketInteractionId, cancellationToken);

        if (request.Ended is { } ended)
        {
            var endResult = await conversationEndAppService.EndAsync(
                callerEmployeeId,
                new GenesysConversationEndDto(
                    conversationId, ended.EndedAtUtc, ended.EndReason,
                    request.AgentId, request.AgentName, ended.Transcript, ticketId),
                cancellationToken);

            if (endResult.Outcome is not (GenesysConversationEndOutcome.Ended or GenesysConversationEndOutcome.AlreadyEnded))
            {
                return Translate(endResult);
            }

            transcriptCount = endResult.TranscriptMessageCount;
        }
        else if (!string.IsNullOrWhiteSpace(request.AgentId) || !string.IsNullOrWhiteSpace(request.AgentName))
        {
            // Agent context without an ending: apply-if-absent on the
            // interaction, so a later, different agent never overwrites the
            // one who actually took the conversation.
            await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);
            interaction.RecordAgentIfAbsent(request.AgentId, request.AgentName);
            if (offerRecorder is not null)
            {
                await offerRecorder.RecordAsync(interaction, request.AgentId, "Update", offeredAtUtc: null, cancellationToken);   // assigned / ringing: an offer (VOICE), never an answer
            }

            await unitOfWork.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        // Interaction ownership from the agent this update names — resolved
        // server-side from the Genesys User ID (agentId), apply-if-absent
        // like the verbatim agent context above. An update may name no agent
        // at all, and an unmapped one changes nothing here: the verbatim
        // agentId is still kept, and ownership stays null. The strict path
        // for an agent acting is the agent-context endpoint. The agent a
        // routing change connected counts too: on a voice call that is how
        // Genesys first names the agent at all.
        if (!ticketIsClosed
            && (NullIfBlank(request.AgentId) ?? NullIfBlank(request.Routing?.AgentId)) is { } reportedAgentId
            && interaction.HandledByUserId is null
            && await agentResolution.ResolveForChannelAsync(reportedAgentId, interaction.ChannelId, cancellationToken) is { IsResolved: true } agent
            && interaction.RecordHandlingAgentIfAbsent(agent.Agent!.GenesysUserId, agent.Agent.UserId))
        {
            await using var ownershipTransaction = await unitOfWork.BeginTransactionAsync(cancellationToken);
            await handlingHistory.RecordFirstHandlerAsync(ticketId, conversationId, agent.Agent!, cancellationToken);
            try
            {
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is TicketConcurrentlyModifiedException or DuplicateWriteException)
            {
                // A concurrent delivery recorded the same first handler: the fact is stored, the winner stands, and this update is safe to redeliver.
                return GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.ConcurrencyConflict, "The interaction changed at the same moment; resend the update.");
            }

            await ownershipTransaction.CommitAsync(cancellationToken);
        }

        // Every agent Genesys reports as connected is a handler of the interaction — not only the first. A transfer arrives as a routing
        // update naming the receiving agent; recording each one is what lets that agent (and the one who transferred away) keep seeing the
        // ticket. An agent that is merely ringing/assigned is never sent here, a bot or unmapped id resolves to nothing and is skipped.
        // CLOSED TICKET (PR #288, refined): verified late human-handler evidence IS recorded, as a handler row only - the fact of who handled the
        // conversation, for reporting, the Activity Timeline and the handler's own visibility. It is evidence, never work: nothing on the ticket
        // moves (no owner, status, department, SLA, first response, reopen), no first-handler workflow event is written and the interaction's own
        // HandledByUserId is left alone. An unresolvable / ambiguous / ineligible id still records nothing, and a redelivery adds no second row
        // (unique per interaction and user). The audit entry of such a row says it was late evidence on a closed ticket.
        if (handlerRecorder is not null)
        {
            await handlerRecorder.RecordAsync(
                callerEmployeeId, interaction, NullIfBlank(request.Routing?.AgentId),
                InteractionHandlerSource.Routing, request.Routing?.ConnectedAtUtc, cancellationToken, lateEvidenceOnClosedTicket: ticketIsClosed);

            await handlerRecorder.RecordAsync(
                callerEmployeeId, interaction, NullIfBlank(request.AgentId),
                request.Ended is not null ? InteractionHandlerSource.ConversationEnd : InteractionHandlerSource.Update,
                connectedAtUtc: null, cancellationToken, lateEvidenceOnClosedTicket: ticketIsClosed);

            // Handler evidence from the transcript: every person who WROTE to the customer (a HumanAgent line whose senderId is their Genesys
            // User ID, or - strict fallback - the e-mail of exactly one active CS Agent) handled the interaction, whether or not routing.agentId
            // ever arrived. This records the handler only; it never changes the owner (an explicit Take Ownership / supervisor assignment stands).
            foreach (var (senderId, firstSentAtUtc) in GenesysHumanHandlingEvidence.HumanSenderIds(request))
            {
                await handlerRecorder.RecordAsync(
                    callerEmployeeId, interaction, senderId,
                    InteractionHandlerSource.Transcript, firstSentAtUtc, cancellationToken, identityIsTranscriptSenderId: true,
                    lateEvidenceOnClosedTicket: ticketIsClosed);
            }
        }

        if (request.CustomerConfirmation is { } confirmation)
        {
            await RecordCustomerConfirmationAsync(callerEmployeeId, ticket, conversationId, confirmation, cancellationToken);
        }

        // A person has taken the conversation — judged from the actual event this update carries (explicit flag, a mapped agent CONNECTED,
        // an agent taking pending work, a HumanAgent line), so a late human follow-up on a ticket the AI created also lands in the Call
        // Center and gets one agent. No evidence = nothing here runs: an AI conversation (queue change, VirtualAgent lines, an unmapped or
        // merely-ringing agent) is never moved.
        var routingAgentId = NullIfBlank(request.Routing?.AgentId);
        var routingAgentIsHuman = routingAgentId is not null
            && (await agentResolution.ResolveForChannelAsync(routingAgentId, interaction.ChannelId, cancellationToken)).IsResolved;
        var humanSignal = GenesysHumanHandlingEvidence.ForUpdate(request, routingAgentIsHuman || reportedAssigneeId is not null);

        // <b>An AI conversation ending is NOT evidence of a human handoff.</b> It used to be: an end event with no human signal, no owner and no
        // handler was promoted to "AiEndedUnresolved", which marked the ticket as human work, moved it to the Call Center and dealt it to an agent
        // by Round Robin one second after the conversation ended (ticket TG-REG-20261119-0027) - without any transcript evidence, so it also bypassed
        // Genesys:AssignOnTranscriptEvidence. The ticket now stays exactly where it is (the AI's, with its own auto-close / inactivity rules). A person
        // gets it only on real evidence: an explicit humanFollowUpRequired / handoff, a mapped agent CONNECTED, an agent taking pending work, or a
        // HumanAgent transcript line while the transcript-evidence fallback is enabled.
        // The AI conversation ENDED without resolving or closing the ticket: it is marked as unresolved, requiring follow-up, so it is visible in the
        // follow-up queue and no inactivity / AI close can make it disappear. This is NOT a handoff and NOT an assignment: no person is chosen, no
        // Round Robin runs, the AI Agent stays the owner (AiEndedUnresolved is a follow-up flag, never an assignment trigger).
        // VOICE: ended alone is never "AI failed" - the answering agent can still arrive after it. The voice no-answer reconciler concludes it once, after the
        // configured window (VoiceNoAnswerReconciler); no sticky follow-up flag, handoff or assignment is created from the end event.
        // Other channels keep the previous behaviour: an ended, unfinished AI conversation is promoted to human work (Call Center first, shared Round Robin).
        if (!isVoice
            && humanSignal == GenesysHumanSignal.None
            && request.Ended is not null
            && request.ClosedByAi != true
            && request.CustomerConfirmation is null
            && request.AwaitingCustomerReply != true
            && interaction.AwaitingCustomerReplySinceUtc is null
            && interaction.HandledByUserId is null
            && ticket.CurrentOwnerEmployeeId is null
            && ticket.TicketStatus is TicketStatus.Open or TicketStatus.InProgress or TicketStatus.PendingCustomer)
        {
            humanSignal = GenesysHumanSignal.AiEndedUnresolved;
        }

        if (isVoice && humanSignal == GenesysHumanSignal.HumanTranscriptLine && !options.AssignOnTranscriptEvidence)
        {
            // The fallback is switched off: a transcript line alone neither moves nor assigns the ticket (the Genesys connect event does).
            humanSignal = GenesysHumanSignal.None;
        }

        if (ticketIsClosed)
        {
            // Evidence only: what arrived is recorded, and nothing about the ticket moves. No owner, department, status, SLA, closure fact,
            // human-follow-up flag or notification — a delayed or replayed event is history, not work.
            if (humanSignal != GenesysHumanSignal.None || routingAgentId is not null || request.Handoff is { Required: true })
            {
                await auditWriter.WriteAsync(
                    callerEmployeeId, GenesysAuditActions.EventIgnoredOnClosedTicket, "Ticket", ticket.TicketId.ToString(),
                    beforeValue: null,
                    afterValue: $"TicketId={ticket.TicketId};ConversationId={conversationId};TicketStatus={ticket.TicketStatus};HumanSignal={humanSignal};"
                        + $"RoutingAgentId={routingAgentId ?? "(none)"};HandoffRequired={request.Handoff is { Required: true }};"
                        + $"EventAtUtc={(request.Routing?.ConnectedAtUtc ?? request.Ended?.EndedAtUtc)?.ToString("O") ?? "(none)"};RecordedAtUtc={timeProvider.GetUtcNow().UtcDateTime:O};TicketChanged=false",
                    Guid.NewGuid(), cancellationToken);
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
        }
        else if (humanSignal != GenesysHumanSignal.None)
        {
            await MarkHumanFollowUpAsync(callerEmployeeId, ticket, interaction, humanSignal, cancellationToken);
        }

        await ApplyCustomerActivityAsync(callerEmployeeId, ticket, interaction, request, cancellationToken);

        var timerNote = await ApplyAwaitingCustomerReplyAsync(callerEmployeeId, ticket, interaction, request, cancellationToken);

        // The handoff state is reported on EVERY update, not only on one that
        // touched it. Genesys ending a conversation needs to see that the
        // pending human work is still outstanding — that is exactly the
        // customer-disconnected case, where the live session is over and the
        // work is not.
        if (handoffStatus is null
            && await handoffRepository.GetOpenByInteractionIdAsync(interaction.TicketInteractionId, cancellationToken) is { } openHandoff)
        {
            handoffStatus = openHandoff.Status.ToString();
            handoffId = openHandoff.TicketAgentHandoffId;
        }

        // The AI finished the conversation. Last, so everything else this update carries (transcript, end, handoff state) is stored first.
        var (closedByAi, closedByAiNote) = await ApplyClosedByAiAsync(callerEmployeeId, ticket, interaction, request, cancellationToken);

        return new GenesysTicketUpdateResult(
            GenesysTicketUpdateOutcome.Applied,
            ticket.TicketId,
            ticket.TicketNumber,
            // Echoed on every response: the proof that nothing in this
            // contract closed, resolved or otherwise moved the ticket.
            ticket.TicketStatus.ToString(),
            interaction.IsEnded,
            transcriptCount ?? 0,
            handoffStatus,
            handoffId,
            AwaitingCustomerReply: interaction.AwaitingCustomerReplySinceUtc is not null,
            InactivityDeadlineUtc: InactivityDeadline(interaction),
            AwaitingCustomerReplyNote: timerNote,
            Classification: classification,
            ClosedByAi: closedByAi,
            ClosedByAiNote: closedByAiNote);
    }

    /// <summary>
    /// True when every <c>HumanAgent</c> line of this update was written by <paramref name="genesysAgentId"/> (or carries no id) - i.e. the first
    /// human response this very update recorded is the answering agent's own reply, not the provisional owner's work. "Written by" is the SAME
    /// PERSON: the ids match exactly, or both resolve (GUID, or the strict e-mail fallback on digital channels) to the same Ticketing user - so an
    /// agent connected by GUID who writes under their e-mail is still the answering agent.
    /// </summary>
    private async Task<bool> FirstResponseBelongsToAsync(
        GenesysTicketUpdateDto request, string genesysAgentId, byte? channelId, CancellationToken cancellationToken)
    {
        Guid? answeringUser = null;
        var answeringResolved = false;
        foreach (var senderId in (request.Transcript ?? []).Concat(request.Ended?.Transcript ?? [])
                     .Where(m => string.Equals(m.Sender?.Trim(), "HumanAgent", StringComparison.OrdinalIgnoreCase))
                     .Select(m => m.SenderId?.Trim())
                     .Where(id => !string.IsNullOrWhiteSpace(id))
                     .Distinct(StringComparer.Ordinal))
        {
            if (string.Equals(senderId, genesysAgentId.Trim(), StringComparison.Ordinal))
            {
                continue;
            }

            if (!answeringResolved)
            {
                var answering = await agentResolution.ResolveForChannelAsync(genesysAgentId, channelId, cancellationToken);
                answeringUser = answering.IsResolved ? answering.Agent!.UserId : null;
                answeringResolved = true;
            }

            var sender = await agentResolution.ResolveSenderIdAsync(senderId, cancellationToken);
            if (answeringUser is not { } answeringId || !sender.IsResolved || sender.Agent!.UserId != answeringId)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The first person (by the time they wrote) whose <c>HumanAgent</c> <c>senderId</c> resolves to a KNOWN Ticketing user - GUID, or the strict
    /// e-mail fallback - even one who then cannot take the ticket (deactivated, locked out, not a CS Agent), so that case is flagged rather than
    /// guessed around - and an ambiguous mapping, which is flagged for a person and never resolved to either account. An id that maps to nobody
    /// (a bot, an unknown id, an e-mail no account carries) is skipped: it is not valid evidence of WHO.
    /// </summary>
    private async Task<string?> FirstResolvableHumanSenderAsync(GenesysTicketUpdateDto request, CancellationToken cancellationToken)
    {
        foreach (var (senderId, _) in GenesysHumanHandlingEvidence.HumanSenderIds(request))
        {
            var resolved = await agentResolution.ResolveSenderIdAsync(senderId, cancellationToken);
            if (resolved.Outcome is not (GenesysAgentResolutionOutcome.NotMapped or GenesysAgentResolutionOutcome.Invalid))
            {
                return senderId;
            }
        }

        return null;
    }

    /// <summary>Recorded once per ticket. <c>routing.agentId</c> is a CONNECTED agent by contract, never one who is only ringing.</summary>
    private async Task RecordUnmappedConnectedAgentAsync(
        Guid callerEmployeeId, Ticket ticket, byte? channelId, string conversationId, GenesysTicketUpdateDto request, CancellationToken cancellationToken)
    {
        if (auditReader is null
            || NullIfBlank(request.Routing?.AgentId) is not { } agentId
            || (await agentResolution.ResolveForChannelAsync(agentId, channelId, cancellationToken)).IsResolved
            || (await auditReader.ListForTicketAsync(
                ticket.TicketId, [], [TicketHumanInvolvementEvaluator.ParticipationConfirmedAction], cancellationToken)).Count > 0)
        {
            return;
        }

        await auditWriter.WriteAsync(
            callerEmployeeId, TicketHumanInvolvementEvaluator.ParticipationConfirmedAction, "Ticket", ticket.TicketId.ToString(),
            beforeValue: null, afterValue: $"TicketId={ticket.TicketId};ConversationId={conversationId};RoutingAgentId={agentId}",
            Guid.NewGuid(), cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// <c>closedByAi: true</c> — the Genesys AI finished the conversation. Closes through the lifecycle (Resolved → Closed, audit
    /// <c>AutoCloseByAi</c>, history, notification) with the exact reason <see cref="ClosedByAiReason"/>, but ONLY while the AI still owns the
    /// conversation: no requested/pending/connected human, no person owning the ticket, not a Call Center ticket, still open. Anything else is
    /// answered with a note and changes nothing — never an error, so a retried webhook stays safe. An already-closed ticket (by a person, document
    /// delivery, inactivity or an earlier AI call) is left exactly as it is: no second write and no overwritten reason.
    /// </summary>
    private async Task<(bool Closed, string? Note)> ApplyClosedByAiAsync(
        Guid callerEmployeeId, Ticket ticket, TicketInteraction interaction, GenesysTicketUpdateDto request, CancellationToken cancellationToken)
    {
        if (request.ClosedByAi != true)
        {
            return (false, null);
        }

        if (ticket.TicketStatus == TicketStatus.Closed)
        {
            return (false, "Not closed: the ticket is already closed; it was left as it is.");
        }

        if (request.Handoff is { Required: true }
            || await handoffRepository.GetOpenByInteractionIdAsync(interaction.TicketInteractionId, cancellationToken) is not null)
        {
            return (false, "Not closed: human follow-up is requested or pending for this conversation.");
        }

        if (interaction.RequiresHumanFollowUp)
        {
            return (false, "Not closed: this ticket needs human follow-up; only the authorized TigerCS workflow may close it.");
        }

        // An owner the SYSTEM put there (a request-type rule or Round Robin at classification) and that no person has touched since is not "a
        // person owns the ticket": the AI that finished the conversation may still close it, releasing that automatic pre-assignment in the
        // same write. Anything a person did (a manual assignment, a self-assignment, a reply, a note, work started) is genuine ownership
        // and keeps the ticket open for them.
        var preAssignedOwner = ticket.CurrentOwnerEmployeeId;
        if (preAssignedOwner is not null
            && !await TicketOwnershipRules.IsAutomaticPreAssignmentAsync(ticketAssignmentRepository, ticket, cancellationToken, ticketNoteRepository))
        {
            return (false, "Not closed: a person owns the ticket.");
        }

        if (interaction.HandledByUserId is not null || NullIfBlank(request.Routing?.AgentId) is not null)
        {
            return (false, "Not closed: a human agent is handling this conversation.");
        }

        // A person anywhere on the ticket (another conversation, an earlier update) is enough: only the employee may close it.
        if (involvementEvaluator is null || await involvementEvaluator.FindEvidenceAsync(ticket, cancellationToken) is not null)
        {
            return (false, "Not closed: a human agent has been involved in this ticket; only an employee may close it.");
        }

        // VOICE: a valid AI closure is never refused merely because the ticket sits in (or originated in) the Call Center - voice tickets are created and queued
        // there by design. The checks above (no pending human work, no person owning it, no human handling) are what decide. Other channels keep the rule.
        if (interaction.ChannelId != WellKnownChannels.Phone
            && await CustomerInactivityScope.IsCallCenterTicketAsync(ticket, departmentRepository, cancellationToken))
        {
            return (false, "Not closed: Call Center tickets are managed by people and are never closed by the AI.");
        }

        if (ticket.TicketStatus is not (TicketStatus.Open or TicketStatus.InProgress or TicketStatus.PendingCustomer))
        {
            return (false, $"Not closed: the ticket is {ticket.TicketStatus}.");
        }

        // An AI-closed ticket must also carry a valid classification. One that arrives here without (created before the default existed, or while it
        // was not configured) gets the default now - classification only, so no CS Agent is assigned and nothing else about the ticket changes.
        if (defaultClassification is not null
            && await defaultClassification.EnsureClassifiedAsync(
                ticket, "Closed by AI without a valid classification", callerEmployeeId, save: true, cancellationToken)
                == DefaultClassificationApplyOutcome.ConfigurationMissing)
        {
            // Never closed without a valid classification: the department's General is not configured. Audited, nothing else changes.
            var error = await defaultClassification.DescribeConfigurationGapAsync(ticket.OriginatingDepartmentId, cancellationToken)
                ?? "the default classification is not configured";
            await auditWriter.WriteAsync(
                callerEmployeeId, DefaultClassificationAuditActions.ConfigurationError, "Ticket", ticket.TicketId.ToString(),
                beforeValue: null,
                afterValue: $"Handling=AI;DepartmentId={ticket.OriginatingDepartmentId};Error={error};Action=Run EnsureDefaultGeneralClassification.sql;Closed=false",
                Guid.NewGuid(), cancellationToken);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return (false, $"Not closed: the ticket has no valid classification and its department's General is not configured ({error})");
        }

        var automaticAssignment = preAssignedOwner is not null && ticketAssignmentRepository is not null
            ? await ticketAssignmentRepository.GetCurrentAsync(ticket.TicketId, cancellationToken)
            : null;

        // The closure is attributed to the AI Agent that owned the ticket (the resolution row, the status history and the audit actor), never to a person. The AI
        // Agent stays the recorded owner of the closed ticket (ClearOwnerOnClosure only clears a PERSON owner), so the closed ticket still reads "owned by the AI Agent".
        var result = await lifecycleAppService.CloseForAiCompletionAsync(
            ticket.AiAgentOwnerEmployeeId ?? callerEmployeeId, ticket.TicketId, ClosedByAiReason,
            $"ConversationId={interaction.GenesysConversationId}"
                + (preAssignedOwner is null ? string.Empty : $";AutomaticPreAssignmentReleased=true;ReleasedOwnerEmployeeId={preAssignedOwner}"),
            beforeCommit: _ =>
            {
                // The conversation is over: neither inactivity clock may fire for it.
                interaction.StopTrackingCustomerInteraction();
                interaction.CancelAwaitingCustomerReply();
                automaticAssignment?.MarkSuperseded();
            },
            cancellationToken,
            releaseAutomaticOwner: preAssignedOwner is not null,
            confirmStillEligible: async ct => await involvementEvaluator.FindEvidenceAsync(ticket, ct) is null);

        return result.Outcome switch
        {
            TicketMutationOutcome.Success => (true, null),
            TicketMutationOutcome.TicketClosed => (false, "Not closed: the ticket is already closed; it was left as it is."),
            TicketMutationOutcome.ConcurrencyConflict => (false, "Not closed: the ticket changed at the same moment. Send closedByAi again."),
            _ => (false, "Not closed: the ticket is not in a state the AI may close.")
        };
    }

    private DateTime? InactivityDeadline(TicketInteraction interaction)
    {
        var deadlines = new List<DateTime>(2);
        if (interaction.LastCustomerInteractionAtUtc is { } last && options.CustomerInactivityTimeout is { } timeout)
        {
            deadlines.Add(last + timeout);
        }
        else if (interaction.AwaitingCustomerReplySinceUtc is { } since && options.AwaitingReplyTimeout is { } awaitingTimeout)
        {
            deadlines.Add(since + awaitingTimeout);
        }

        return deadlines.Count == 0 ? null : deadlines.Min();
    }

    /// <summary>
    /// The customer did something (<c>customerActive: true</c>, or <c>awaitingCustomerReply: false</c> — "the customer replied"): restart
    /// the Website/Chatbot inactivity clock from now. Recorded only for a live Website/Chatbot conversation whose ticket is still open
    /// and not human-managed; otherwise it is a no-op. A repeat inside the same instant changes nothing.
    /// </summary>
    private async Task ApplyCustomerActivityAsync(
        Guid callerEmployeeId, Ticket ticket, TicketInteraction interaction, GenesysTicketUpdateDto request, CancellationToken cancellationToken)
    {
        if (request.CustomerActive != true && request.AwaitingCustomerReply != false)
        {
            return;
        }

        if (!interaction.IsWebsiteOrChatbotConversation
            || ticket.TicketStatus is TicketStatus.Closed or TicketStatus.Resolved
            || ticket.CurrentOwnerEmployeeId is not null
            || await CustomerInactivityScope.IsCallCenterTicketAsync(ticket, departmentRepository, cancellationToken))
        {
            return;
        }

        if (interaction.RecordCustomerInteraction(timeProvider.GetUtcNow().UtcDateTime, callerEmployeeId))
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// The chatbot inactivity timer's only writer on the request path.
    ///
    /// <para>
    /// <b>Only an active chatbot exchange can be waiting.</b> A timer is
    /// never started — and a running one is cancelled — when human follow-up
    /// is outstanding or being requested in this same update (requested
    /// handoff, bot connection failure, takeover), when a person already owns
    /// the ticket, or when the ticket or conversation is over. Those are
    /// exactly the cases the closing job re-checks again at fire time; doing
    /// it here as well keeps the persisted state honest rather than relying
    /// on the job alone.
    /// </para>
    ///
    /// <para>
    /// <b>Idempotent.</b> <c>awaitingCustomerReply: true</c> while a timer is
    /// running changes nothing (<see cref="TicketInteraction.BeginAwaitingCustomerReply"/>),
    /// so a redelivered webhook cannot restart it. Returns a note only when a
    /// requested timer was deliberately not started.
    /// </para>
    /// </summary>
    private async Task<string?> ApplyAwaitingCustomerReplyAsync(
        Guid callerEmployeeId, Ticket ticket, TicketInteraction interaction, GenesysTicketUpdateDto request,
        CancellationToken cancellationToken)
    {
        var humanFollowUp = request.Handoff is { Required: true }
            || interaction.RequiresHumanFollowUp
            || await handoffRepository.GetOpenByInteractionIdAsync(interaction.TicketInteractionId, cancellationToken) is not null;

        string? note = null;
        var start = false;

        if (humanFollowUp && interaction.StopTrackingCustomerInteraction())
        {
            // A human is requested or pending: the conversation is no longer the bot's to close for silence.
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        if (humanFollowUp)
        {
            // Never waiting on the customer while a human is requested.
            if (request.AwaitingCustomerReply == true)
            {
                note = "Not started: human follow-up is requested or pending for this conversation.";
            }
        }
        else if (request.AwaitingCustomerReply == true)
        {
            if (interaction.IsEnded)
            {
                note = "Not started: the conversation has ended.";
            }
            else if (ticket.TicketStatus == TicketStatus.Closed || interaction.InactivityClosedAtUtc is not null)
            {
                note = "Not started: the ticket is already closed.";
            }
            else if (ticket.CurrentOwnerEmployeeId is not null)
            {
                note = "Not started: a person owns the ticket.";
            }
            else
            {
                start = true;
            }
        }
        else if (request.AwaitingCustomerReply is null)
        {
            return null;
        }

        var before = DescribeTimer(interaction);
        var changed = start
            ? interaction.BeginAwaitingCustomerReply(timeProvider.GetUtcNow().UtcDateTime, callerEmployeeId)
            : interaction.CancelAwaitingCustomerReply();

        if (!changed)
        {
            return note;
        }

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);
        await auditWriter.WriteAsync(
            callerEmployeeId,
            start ? GenesysAuditActions.CustomerReplyTimerStarted : GenesysAuditActions.CustomerReplyTimerCancelled,
            GenesysAuditActions.ConversationEntityType,
            interaction.GenesysConversationId!,
            beforeValue: before,
            afterValue: DescribeTimer(interaction),
            correlationId: Guid.NewGuid(),
            cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return note;
    }

    private static string DescribeTimer(TicketInteraction interaction) =>
        $"TicketId={interaction.TicketId};AwaitingCustomerReplySinceUtc={interaction.AwaitingCustomerReplySinceUtc?.ToString("O") ?? "(none)"}";

    /// <summary>
    /// Applies a routing change (and a late start time) to the interaction,
    /// and audits it with the before and after values — the audit trail is
    /// where the history of every queue and agent the conversation passed
    /// through is kept, since the interaction itself names only the current
    /// one. A redelivered, unchanged routing event writes nothing at all.
    /// </summary>
    private async Task RecordRoutingAsync(
        Guid callerEmployeeId, TicketInteraction interaction, GenesysTicketUpdateDto request, CancellationToken cancellationToken)
    {
        var before = DescribeRouting(interaction);
        var previousAgentId = interaction.GenesysAgentId;
        var previousAgentName = interaction.GenesysAgentName;

        var routingChanged = request.Routing is { } routing
            && interaction.RecordRouting(routing.QueueId, routing.QueueName, routing.AgentId, routing.AgentName);
        var startRecorded = interaction.RecordStartedAtIfAbsent(request.StartedAtUtc);

        if (!routingChanged && !startRecorded)
        {
            return;
        }

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);
        await auditWriter.WriteAsync(
            callerEmployeeId,
            GenesysAuditActions.RoutingChanged,
            GenesysAuditActions.ConversationEntityType,
            interaction.GenesysConversationId!,
            beforeValue: before,
            afterValue: DescribeRouting(interaction),
            correlationId: Guid.NewGuid(),
            cancellationToken);

        // A real call transfer between agents: the conversation was with one agent and Genesys has now connected another.
        // The first agent naming (previous agent absent) is not a transfer. Recorded as handling history only — it says
        // nothing about whether the first agent could resolve the issue, so it is never an escalation.
        if (routingChanged
            && !string.IsNullOrWhiteSpace(previousAgentId)
            && !string.IsNullOrWhiteSpace(interaction.GenesysAgentId)
            && !string.Equals(previousAgentId, interaction.GenesysAgentId, StringComparison.Ordinal))
        {
            await handlingHistory.RecordCallTransferAsync(
                interaction.TicketId, interaction.GenesysConversationId,
                previousAgentId, previousAgentName,
                interaction.GenesysAgentId, interaction.GenesysAgentName,
                interaction.GenesysQueueName, cancellationToken, interaction.ChannelId);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// <c>humanFollowUpRequired: true</c> — this ticket is human work (a leasing request, a complaint). Sticky and idempotent: both chatbot
    /// inactivity clocks stop for good, and neither the AI nor document delivery may close it afterwards; a person resolves and closes it
    /// through the authorized workflow. Touches only this ticket's own interaction, never a sibling ticket of the same conversation.
    /// </summary>
    private async Task MarkHumanFollowUpAsync(
        Guid callerEmployeeId, Ticket ticket, TicketInteraction interaction, GenesysHumanSignal signal, CancellationToken cancellationToken)
    {
        var changed = interaction.MarkRequiresHumanFollowUp();

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);
        var correlationId = Guid.NewGuid();

        if (changed)
        {
            await auditWriter.WriteAsync(
                callerEmployeeId,
                GenesysAuditActions.HumanFollowUpRequired,
                GenesysAuditActions.ConversationEntityType,
                interaction.GenesysConversationId!,
                beforeValue: null,
                afterValue: $"TicketId={ticket.TicketId};ServiceRequestId={interaction.GenesysServiceRequestId ?? "(none)"};TicketStatus={ticket.TicketStatus};HumanSignal={signal}",
                correlationId: correlationId,
                cancellationToken);
        }

        // Call Center first. The ticket was created before Genesys knew a person was needed (the usual case: the AI opens the ticket,
        // then reports humanFollowUpRequired), so it is still sitting unassigned in its category/queue department. It enters the Call
        // Center now and gets ONE agent by Round Robin — unless a person already owns it, or it is closed/resolved. Evaluated even when the
        // flag was already set, so a redelivered update heals a ticket whose routing never ran; routing itself is idempotent.
        // VOICE: NO Round Robin and no assignment - the follow-up is flagged and the ticket waits in the queue (or stays in its workflow department) with the AI
        // Agent as owner until a person actually answers it, an authorised person assigns it, or the call ends unanswered and the no-answer window passes.
        // Other channels keep the previous behaviour: Call Center first, then ONE agent by the shared rotation.
        // GENESYS MESSAGING (WhatsApp, web chat, Instagram, Facebook, social DM) waits like a call: a human-follow-up flag says a person is NEEDED, not who
        // answered. The ticket is routed to the Call Center queue (AI Agent still the owner) and nobody is dealt; Genesys confirms the person later
        // (routing.agentId connected, or a mapped person who wrote to the customer). See GenesysMessagingAssignmentPolicy.
        var voice = interaction.ChannelId == WellKnownChannels.Phone;
        var messaging = GenesysMessagingAssignmentPolicy.IsMessagingChannel(interaction.ChannelId);
        var awaitGenesys = voice || messaging;
        var routed = autoAssignmentService is not null
            && await autoAssignmentService.RouteExistingTicketToCallCenterAsync(
                ticket, timeProvider.GetUtcNow().UtcDateTime, correlationId,
                "Human follow-up required — routed to Call Center first", cancellationToken, requiredRole: null, dealToAgent: !awaitGenesys, voiceOwnership: voice,
                awaitGenesysConfirmation: messaging,
                // AI-to-human VOICE follow-up enters the Call Center first even from Collections (tower routing follows a Call Center transfer).
                collectionsVoiceFollowUp: voice);

        // Routing declined (already in / passed through the Call Center, or an automatic owner that is kept) but the person who is needed still
        // has no CS Agent: the shared rotation gives one. No-op for an owned / closed ticket; a failure is recorded once, never silent. NEVER for voice.
        var ensured = !awaitGenesys
            && autoAssignmentService is not null
            && !routed
            && ticket.CurrentOwnerEmployeeId is null
            && (await autoAssignmentService.EnsureCsAgentAsync(
                    ticket, preferredOwnerEmployeeId: null, AutoAssignmentTrigger.CallCenterIntake,
                    timeProvider.GetUtcNow().UtcDateTime, correlationId, cancellationToken))
                .Outcome is not (AutoAssignmentOutcome.AlreadyAssigned or AutoAssignmentOutcome.NotApplicable);

        if (!changed && !routed && !ensured)
        {
            return;
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Records the customer's confirmation that the issue is resolved — a
    /// typed workflow event on the ticket (so Ticket Details shows it) and an
    /// audit entry — and <b>nothing else</b>. The ticket is only read: Resolve
    /// and Close stay with their own actors and authorization. A resend with
    /// the same <c>confirmedAtUtc</c> finds its event and writes nothing.
    /// </summary>
    private async Task RecordCustomerConfirmationAsync(
        Guid callerEmployeeId, Ticket ticket, string conversationId,
        GenesysCustomerConfirmationUpdateDto confirmation, CancellationToken cancellationToken)
    {
        var confirmedAtUtc = confirmation.ConfirmedAtUtc ?? timeProvider.GetUtcNow().UtcDateTime;

        var existing = await workflowEventRepository.ListByTicketIdAsync(ticket.TicketId, cancellationToken);
        if (existing.Any(e => e.EventType == WorkflowEventType.CustomerConfirmedResolved && e.OccurredAtUtc == confirmedAtUtc))
        {
            return;
        }

        var note = NullIfBlank(confirmation.Note);
        var eventNote = $"Genesys conversation {conversationId}" + (note is null ? string.Empty : $": {note}");
        var correlationId = Guid.NewGuid();

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);
        await workflowEventRepository.AddAsync(
            new TicketWorkflowEvent(
                ticket.TicketId, WorkflowEventType.CustomerConfirmedResolved, confirmedAtUtc, actorEmployeeId: null,
                ticketApprovalId: null, eventNote.Length <= MaxWorkflowNoteLength ? eventNote : eventNote[..MaxWorkflowNoteLength],
                correlationId),
            cancellationToken);
        await auditWriter.WriteAsync(
            callerEmployeeId,
            GenesysAuditActions.CustomerConfirmedResolved,
            GenesysAuditActions.ConversationEntityType,
            conversationId,
            beforeValue: $"TicketId={ticket.TicketId};TicketStatus={ticket.TicketStatus}",
            afterValue: $"TicketId={ticket.TicketId};TicketStatus={ticket.TicketStatus};ConfirmedAtUtc={confirmedAtUtc:O};Note={note ?? "(none)"}",
            correlationId,
            cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>TicketWorkflowEvents.Note is nvarchar(500).</summary>
    private const int MaxWorkflowNoteLength = 500;

    private static string DescribeRouting(TicketInteraction interaction) =>
        $"TicketId={interaction.TicketId};QueueId={interaction.GenesysQueueId ?? "(none)"};QueueName={interaction.GenesysQueueName ?? "(none)"};"
        + $"AgentId={interaction.GenesysAgentId ?? "(none)"};AgentName={interaction.GenesysAgentName ?? "(none)"};"
        + $"StartedAtUtc={interaction.InteractionStartedAtUtc?.ToString("O") ?? "(none)"}";

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static GenesysTicketUpdateResult Translate(GenesysHandoffResult result) => result.Outcome switch
    {
        GenesysHandoffOutcome.IntegrationDisabled => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.IntegrationDisabled),
        GenesysHandoffOutcome.InvalidMode => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.InvalidHandoffMode, result.Detail),
        GenesysHandoffOutcome.InvalidTrigger => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.InvalidHandoffTrigger, result.Detail),
        GenesysHandoffOutcome.ReasonRequired => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.HandoffReasonRequired, result.Detail),
        GenesysHandoffOutcome.TicketClosed => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.TicketClosed, result.Detail),
        GenesysHandoffOutcome.NoOpenHandoff => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.NoOpenHandoff, result.Detail),
        GenesysHandoffOutcome.ConversationNotFound => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.ConversationNotFound, result.Detail),
        _ => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.NoOpenHandoff, result.Detail)
    };

    private static GenesysTicketUpdateResult Translate(GenesysConversationEndResult result) => result.Outcome switch
    {
        GenesysConversationEndOutcome.IntegrationDisabled => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.IntegrationDisabled),
        GenesysConversationEndOutcome.InvalidTranscript => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.InvalidTranscript, result.Detail),
        _ => GenesysTicketUpdateResult.Failure(GenesysTicketUpdateOutcome.ConversationNotFound, result.Detail)
    };
}
