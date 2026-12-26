using TigerCS.Application.Abstractions;
using TigerCS.Application.Modules.CustomerVerification.Abstractions;
using TigerCS.Application.Modules.IdentityAndAccess.Abstractions;
using TigerCS.Application.Modules.GenesysIntegration.Abstractions;
using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.GenesysIntegration.Services;

/// <summary>
/// The inbound half of pending human work: Genesys reporting that an
/// interaction needs a human agent, and later that one has taken it.
///
/// <para>
/// <b>This is not "a callback request".</b> Genesys carries phone, website
/// chat, chatbot, WhatsApp, social media and more. On every one of them the
/// same thing happens — routing or a virtual agent decides a human is needed
/// — and the business rule is identical: <i>do not lose the inquiry, and make
/// it visible to agents</i>. Only the continuation
/// <see cref="Domain.Modules.Ticketing.AgentHandoffMode"/> differs, and a
/// callback is one of those modes rather than the concept.
/// </para>
///
/// <para>
/// <b>Never a second ticket.</b> The conversation already has one, created
/// when the inquiry arrived. A handoff attaches pending work to that ticket
/// and its interaction — whether a human takes over live or the customer
/// waits. That holds for the AI-first journey too: customer → bot → human is
/// one ticket throughout.
/// </para>
///
/// <para>
/// <b>Idempotent on the conversation.</b> A conversation with outstanding
/// human work answers <see cref="GenesysHandoffOutcome.AlreadyRequested"/>
/// with that same work item; a filtered unique index over (interaction,
/// unresolved) makes it hold under concurrent redelivery rather than only
/// under sequential retries. When Genesys supplies its own work-item id, that
/// is checked first as the stronger key — but nothing is invented in its
/// absence.
/// </para>
///
/// <para>
/// <b>TigerCS executes nothing.</b> No dialling, no chat transport, no
/// WhatsApp or social sending, no queue scheduling. Genesys owns all of it;
/// this records the business state so agents can see the work and act on the
/// ticket behind it.
/// </para>
/// </summary>
public sealed class GenesysAgentHandoffAppService(
    GenesysOptions options,
    IGenesysConversationRepository conversationRepository,
    ITicketAgentHandoffRepository handoffRepository,
    ITicketWorkflowEventRepository workflowEventRepository,
    ITicketRepository ticketRepository,
    ITicketingUnitOfWork unitOfWork,
    IAuditEntryWriter auditWriter,
    TimeProvider timeProvider,
    IDepartmentRepository? departmentRepository = null,
    ITicketAssignmentRepository? ticketAssignmentRepository = null,
    Ticketing.Services.TicketAutoAssignmentService? autoAssignmentService = null,
    GenesysAnsweringAgentAssignmentService? answeringAgents = null,
    GenesysAgentOfferRecorder? offerRecorder = null,
    InteractionClockStopper? clockStopper = null)
{
    public Task<GenesysHandoffResult> RequestAsync(
        Guid callerEmployeeId, GenesysHandoffRequestDto request, CancellationToken cancellationToken = default) =>
        RequestAsync(callerEmployeeId, request, connectedAgentId: null, cancellationToken);

    /// <summary>
    /// <paramref name="connectedAgentId"/> is the Genesys User ID of an agent the SAME update reported as CONNECTED (answered) — not the
    /// request's own <c>AgentId</c>, which may only be an assigned/ringing agent. A connected, eligible Call Center agent is given the ticket
    /// directly; Round Robin runs only when nobody has accepted the interaction yet.
    /// </summary>
    public async Task<GenesysHandoffResult> RequestAsync(
        Guid callerEmployeeId, GenesysHandoffRequestDto request, string? connectedAgentId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var timestamps = new GenesysTimestampContext(timeProvider.GetUtcNow().UtcDateTime, options.FutureTimestampTolerance);
        request = GenesysTimestamps.Normalize(request, timestamps);

        if (!options.Enabled)
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.IntegrationDisabled);
        }

        if (string.IsNullOrWhiteSpace(request.ConversationId))
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.ConversationIdRequired);
        }

        await AuditTimestampAnomalyAsync(callerEmployeeId, request.ConversationId.Trim(), timestamps, cancellationToken);

        // Normalized into TigerCS' own vocabulary, or refused. Absent is
        // fine — an unstated mode is recorded as unstated, never guessed
        // from the channel.
        AgentHandoffMode? mode = null;
        if (!string.IsNullOrWhiteSpace(request.Mode))
        {
            if (!NamedEnum.TryParse<AgentHandoffMode>(request.Mode, out var parsed))
            {
                return GenesysHandoffResult.Failure(
                    GenesysHandoffOutcome.InvalidMode,
                    $"'{request.Mode}' is not a recognized follow-up mode. Use Callback, ContinueChat, ReplyInChannel or HumanTakeover, or omit it.");
            }

            mode = parsed;
        }

        // Same rule as Mode: normalized into TigerCS' own vocabulary or
        // refused, and absent stays absent. Never derived from the channel or
        // from the conversation's end reason.
        HandoffTrigger? trigger = null;
        if (!string.IsNullOrWhiteSpace(request.Trigger))
        {
            if (!NamedEnum.TryParse<HandoffTrigger>(request.Trigger, out var parsedTrigger))
            {
                return GenesysHandoffResult.Failure(
                    GenesysHandoffOutcome.InvalidTrigger,
                    $"'{request.Trigger}' is not a recognized handoff trigger. Use CustomerRequestedHuman, "
                    + "AiConnectionLost, AiEscalated, RoutingDecision or AgentTransfer, or omit it.");
            }

            trigger = parsedTrigger;
        }

        var conversationId = request.ConversationId.Trim();

        var interaction = await conversationRepository.ResolveAsync(conversationId, request.TicketId, cancellationToken);
        if (interaction is null)
        {
            return GenesysHandoffResult.Failure(
                GenesysHandoffOutcome.ConversationNotFound,
                "This conversation never produced a ticket, so there is nothing to attach human follow-up to.");
        }

        var ticket = await ticketRepository.GetByIdAsync(interaction.TicketId, cancellationToken);
        if (ticket is null)
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.ConversationNotFound);
        }

        // Closed is terminal on EVERY channel: pending human work is never raised on a closed ticket (a late or replayed request is history, not work).
        // Nothing is written - no work item, no routing, no assignment.
        if (ClosedTicketGuard.IsTerminal(ticket))
        {
            return GenesysHandoffResult.Failure(
                GenesysHandoffOutcome.TicketClosed, "The ticket is closed, so human follow-up cannot be queued on it. A new request needs a new ticket.");
        }

        // Idempotency, before anything is written. Genesys' own work-item id
        // is the stronger key when supplied; the conversation's outstanding
        // work is the key that always exists.
        var workItemId = NullIfBlank(request.WorkItemId);
        if (workItemId is not null
            && await handoffRepository.GetByExternalWorkItemIdAsync(workItemId, cancellationToken) is { } byWorkItem)
        {
            return Existing(byWorkItem, ticket);
        }

        if (await handoffRepository.GetOpenByInteractionIdAsync(interaction.TicketInteractionId, cancellationToken) is { } alreadyOpen)
        {
            return Existing(alreadyOpen, ticket);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var requestedAtUtc = request.RequestedAtUtc ?? now;

        // A live transfer names the agent, so the work is Assigned from the
        // start and never appears as "waiting". Nobody available means
        // WaitingForAgent — and the work list.
        var agentId = request.AgentAvailable ? NullIfBlank(request.AgentId) : null;

        // A human was requested: Call Center is the first human queue. A ticket nobody owns yet (and that is not already a
        // deliberate agent-to-agent transfer) moves there; its previous department stays in the audit trail. A ticket a person
        // already owns is left with them.
        // VOICE (Phone) only: the AI Agent stays the owner while a human is requested / pending, an explicit workflow department is kept, and Round Robin does not
        // run at handoff time (a human may still answer; the voice no-answer reconciler concludes otherwise after the call ended and the window passed).
        // Every other channel keeps the previous behaviour: Call Center first and one agent by Round Robin.
        var voice = interaction.ChannelId == WellKnownChannels.Phone;
        // GENESYS MESSAGING (WhatsApp, web chat, Instagram, Facebook, social DM): a handoff REQUEST is not an acceptance. The ticket is queued in the Call Center
        // with the AI Agent still its owner and waits for Genesys to confirm who actually handles the conversation - no Round Robin, no provisional owner
        // (GenesysMessagingAssignmentPolicy). Department routing (Call Center first, an explicit workflow department) is exactly what it was.
        var messaging = GenesysMessagingAssignmentPolicy.IsMessagingChannel(interaction.ChannelId);
        var awaitGenesys = voice || messaging;
        var callCenter = await ResolveCallCenterRoutingAsync(ticket, trigger, voice, cancellationToken);
        var routedFromDepartmentId = ticket.CurrentDepartmentId;
        var routedFromOwnerEmployeeId = ticket.CurrentOwnerEmployeeId;   // non-null only for an automatic pre-assignment (see ResolveCallCenterRoutingAsync)
        if (callCenter is not null)
        {
            // Queue routing of an AI-handled ticket: the AI Agent stays the recorded owner until a person actually accepts (see below).
            var aiOwnerBefore = awaitGenesys ? ticket.AiAgentOwnerEmployeeId : null;
            ticket.TransferToDepartment(callCenter.DepartmentId, keepAiAgentOwner: aiOwnerBefore is not null);
            if (aiOwnerBefore is { } aiOwner && autoAssignmentService is not null)
            {
                // Assignment History: the department changed, ownership did not (the AI Agent keeps the ticket until a person accepts).
                await autoAssignmentService.RecordQueueRoutingHistoryAsync(
                    ticket, routedFromDepartmentId, aiOwner, now,
                    "a human agent was requested", cancellationToken);
            }
        }

        // The ticket's CURRENT department, not its originating one: work
        // follows a transferred ticket.
        var handoff = new TicketAgentHandoff(
            ticket.TicketId,
            interaction.TicketInteractionId,
            ticket.CurrentDepartmentId,
            interaction.ChannelId,
            requestedAtUtc,
            now,
            mode,
            trigger,
            request.Reason,
            workItemId,
            assignedEmployeeId: null,
            genesysAgentId: agentId,
            assignedAtUtc: agentId is not null ? requestedAtUtc : null);

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        await handoffRepository.AddAsync(handoff, cancellationToken);
        interaction.RecordAgentIfAbsent(request.AgentId, request.AgentName);
        if (offerRecorder is not null)
        {
            await offerRecorder.RecordAsync(interaction, agentId, "HandoffRequest", requestedAtUtc, cancellationToken);   // an offer (VOICE), never an answer
        }

        var requestCorrelationId = Guid.NewGuid();
        if (callCenter is not null)
        {
            await auditWriter.WriteAsync(
                actorEmployeeId: null, "Transfer", "Ticket", ticket.TicketId.ToString(),
                beforeValue: $"DepartmentId={routedFromDepartmentId};AssignedEmployeeId={routedFromOwnerEmployeeId?.ToString() ?? "DepartmentQueue"}",
                afterValue: $"DepartmentId={callCenter.DepartmentId};Reason=Human agent requested — routed to Call Center"
                    + (routedFromOwnerEmployeeId is not null ? ";AutomaticPreAssignmentReleased=true" : string.Empty),
                requestCorrelationId, cancellationToken);

            if (ticketAssignmentRepository is not null
                && await ticketAssignmentRepository.GetCurrentAsync(ticket.TicketId, cancellationToken) is { } currentAssignment)
            {
                currentAssignment.MarkSuperseded();
            }

            await workflowEventRepository.AddAsync(
                TicketWorkflowEvent.ForTransfer(
                    ticket.TicketId, requestedAtUtc, actorEmployeeId: null, TicketTransferReason.SystemRouting,
                    routedFromDepartmentId, callCenter.DepartmentId, toEmployeeId: null,
                    "Human agent requested — Call Center first", requestCorrelationId),
                cancellationToken);

            // Call Center first. If a mapped agent has already ANSWERED this interaction (connected, not merely assigned or ringing) they own the
            // ticket directly - or, when they cannot take it, it waits in the queue flagged for manual assignment; never a different person.
            // Only when nobody has accepted the interaction yet does ONE eligible Call Center agent get it by Round Robin (the queue, visibly
            // unassigned, when nobody is eligible).
            if (autoAssignmentService is not null)
            {
                var answered = await ResolveAnsweringAgentAsync(connectedAgentId, interaction, cancellationToken);
                if (answered is not null)
                {
                    await autoAssignmentService.ApplyAnsweringAgentAsync(
                        ticket, answered, "HandoffRequest", now, requestCorrelationId, callerEmployeeId,
                        routeToCallCenterIfAgentUnavailable: true, cancellationToken, voiceOwnership: voice, awaitGenesysConfirmation: messaging);
                }
                else if (!awaitGenesys)
                {
                    await autoAssignmentService.AssignCallCenterIntakeAsync(ticket, now, requestCorrelationId, cancellationToken);
                }
                // VOICE, nobody has answered yet: NO Round Robin. The ticket waits in the Call Center queue ("Waiting for Human") with the AI Agent as owner
                // until a connect event names the person who answers - or, if the call ends unanswered, until the no-answer reconciliation window passes.
            }
        }
        else if (autoAssignmentService is not null
            && ticket.CurrentOwnerEmployeeId is null
            && ticket.TicketStatus is not (TicketStatus.Resolved or TicketStatus.Closed))
        {
            // No routing was needed - the ticket is ALREADY in the Call Center (or an agent-to-agent transfer is in progress) - but nobody owns
            // it. A human was requested, so it must not wait unassigned: a confirmed answering agent first (only for a ticket already in the
            // Call Center, so nothing is moved), otherwise the next CS Agent of the shared rotation. Failure is recorded, never silent.
            if (await autoAssignmentService.IsCallCenterDepartmentAsync(ticket.CurrentDepartmentId, cancellationToken)
                && await ResolveAnsweringAgentAsync(connectedAgentId, interaction, cancellationToken) is { } answeredInPlace)
            {
                await autoAssignmentService.ApplyAnsweringAgentAsync(
                    ticket, answeredInPlace, "HandoffRequest", now, requestCorrelationId, callerEmployeeId,
                    routeToCallCenterIfAgentUnavailable: true, cancellationToken, voiceOwnership: voice, awaitGenesysConfirmation: messaging);
            }

            if (!awaitGenesys)
            {
                await autoAssignmentService.EnsureCsAgentAsync(
                    ticket, preferredOwnerEmployeeId: null, AutoAssignmentTrigger.CallCenterIntake, now, requestCorrelationId, cancellationToken);
            }
        }

        await workflowEventRepository.AddAsync(
            new TicketWorkflowEvent(
                ticket.TicketId, WorkflowEventType.HandoffRequested, requestedAtUtc, actorEmployeeId: null,
                ticketApprovalId: null,
                note: $"{handoff.Trigger?.ToString() ?? "Handoff requested"}"
                    + (handoff.RequestReason is { } why ? $" — {why}" : string.Empty),
                requestCorrelationId),
            cancellationToken);

        await auditWriter.WriteAsync(
            callerEmployeeId, "RequestAgentHandoff", nameof(TicketAgentHandoff), conversationId,
            beforeValue: null,
            afterValue:
                $"TicketId={ticket.TicketId};ChannelId={interaction.ChannelId};Status={handoff.Status};"
                + $"Mode={handoff.Mode?.ToString() ?? "(unstated)"};"
                + $"Trigger={handoff.Trigger?.ToString() ?? "(unstated)"};"
                + $"WorkItemId={workItemId ?? "(none)"}",
            requestCorrelationId, cancellationToken);

        if (clockStopper is not null)
        {
            await clockStopper.StopAllAsync(ticket.TicketId, cancellationToken);
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DuplicateWriteException)
        {
            // A concurrent redelivery won the race. The winner's work item is
            // the answer — exactly as a duplicated inquiry returns the
            // winner's ticket.
            var winner = await handoffRepository.GetOpenByInteractionIdAsync(interaction.TicketInteractionId, cancellationToken);
            return winner is not null
                ? Existing(winner, ticket)
                : GenesysHandoffResult.Failure(GenesysHandoffOutcome.AlreadyRequested);
        }

        await transaction.CommitAsync(cancellationToken);

        return new GenesysHandoffResult(
            GenesysHandoffOutcome.HandoffRecorded, handoff.TicketAgentHandoffId,
            ticket.TicketId, ticket.TicketNumber, handoff.Status.ToString());
    }

    /// <summary>
    /// The agent who has ANSWERED this interaction, when one is known: the connected agent the same update named, else the first handler the
    /// integration recorded from a connected/handling event. Null means nobody has accepted it (Round Robin applies). An id that cannot be
    /// resolved is still an answering agent - an unusable one - so the ticket is flagged rather than handed to somebody else.
    /// </summary>
    private async Task<Ticketing.Services.AnsweringAgent?> ResolveAnsweringAgentAsync(
        string? connectedAgentId, TicketInteraction interaction, CancellationToken cancellationToken)
    {
        if (!options.AssignOnAnswer)
        {
            return null;     // rollback lever: Round Robin for every ticket that needs a person, as before
        }

        if (NullIfBlank(connectedAgentId) is { } hinted && answeringAgents is not null)
        {
            return await answeringAgents.ResolveForChannelAsync(hinted, interaction.ChannelId, cancellationToken);
        }

        // GENESYS MESSAGING: the handler recorded on the interaction may be only an OFFERED agent (the inquiry's top-level agentId is recorded as handler at
        // creation). A confirmed connection is applied by the update that reports it (routing.agentId), so only the hint above counts here.
        if (GenesysMessagingAssignmentPolicy.IsMessagingChannel(interaction.ChannelId))
        {
            return null;
        }

        return interaction.HandledByUserId is { } handledBy && NullIfBlank(interaction.GenesysAgentUserId) is { } handlerGenesysId
            ? new Ticketing.Services.AnsweringAgent(handlerGenesysId, handledBy)
            : null;
    }

    /// <summary>
    /// The Call Center department when this handoff must route the ticket there; null when it must not (already there, genuinely owned by
    /// a person, closed, an explicit agent transfer, or no Call Center configured). A ticket whose owner was only put there by automation
    /// (a Request Type rule or Round Robin — see <see cref="TicketOwnershipRules.IsAutomaticPreAssignmentAsync"/>) is NOT human-owned: it
    /// still goes to Call Center first, and that pre-assignment is released (superseded, audited). Human ownership is never overwritten.
    /// </summary>
    private async Task<Domain.Modules.IdentityAndAccess.Department?> ResolveCallCenterRoutingAsync(
        Ticket ticket, HandoffTrigger? trigger, bool voice, CancellationToken cancellationToken)
    {
        if (departmentRepository is null
            || ticket.TicketStatus == TicketStatus.Closed
            || trigger == HandoffTrigger.AgentTransfer)
        {
            return null;
        }

        if (ticket.CurrentOwnerEmployeeId is not null
            && !await TicketOwnershipRules.IsAutomaticPreAssignmentAsync(ticketAssignmentRepository, ticket, cancellationToken))
        {
            return null;
        }

        var callCenter = (await departmentRepository.ListAsync(activeOnly: true, cancellationToken)).FirstOrDefault(d =>
            string.Equals(d.Code, Reporting.Services.TeamPerformanceAppService.CallCenterDepartmentCode, StringComparison.OrdinalIgnoreCase));
        if (callCenter is null || callCenter.DepartmentId == ticket.CurrentDepartmentId)
        {
            return null;
        }

        // VOICE only: a department chosen by an explicit workflow (Legal, Collections, a person's transfer) is preserved: the request is flagged where it is.
        return voice && autoAssignmentService is not null && await autoAssignmentService.HasExplicitWorkflowRoutingPublicAsync(ticket, callCenter.DepartmentId, cancellationToken)
            ? null
            : callCenter;
    }

    /// <summary>
    /// Genesys reporting which agent has taken the pending work. Applies to
    /// the existing work item — never a second one — and is idempotent: the
    /// same agent reported twice changes nothing.
    /// </summary>
    public async Task<GenesysHandoffResult> UpdateAssignmentAsync(
        Guid callerEmployeeId, GenesysHandoffAssignmentDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var timestamps = new GenesysTimestampContext(timeProvider.GetUtcNow().UtcDateTime, options.FutureTimestampTolerance);
        request = GenesysTimestamps.Normalize(request, timestamps);

        if (!options.Enabled)
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.IntegrationDisabled);
        }

        if (string.IsNullOrWhiteSpace(request.ConversationId))
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.ConversationIdRequired);
        }

        await AuditTimestampAnomalyAsync(callerEmployeeId, request.ConversationId.Trim(), timestamps, cancellationToken);

        var agentId = NullIfBlank(request.AgentId);
        if (agentId is null)
        {
            return GenesysHandoffResult.Failure(
                GenesysHandoffOutcome.AgentRequired, "An assignment must name the agent who took the work.");
        }

        var interaction = await conversationRepository.ResolveAsync(request.ConversationId.Trim(), request.TicketId, cancellationToken);
        if (interaction is null)
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.ConversationNotFound);
        }

        var handoff = await handoffRepository.GetOpenByInteractionIdAsync(interaction.TicketInteractionId, cancellationToken);
        if (handoff is null)
        {
            return GenesysHandoffResult.Failure(
                GenesysHandoffOutcome.NoOpenHandoff,
                "This conversation has no outstanding human work to assign.");
        }

        var ticket = await ticketRepository.GetByIdAsync(handoff.TicketId, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var beforeStatus = handoff.Status;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        // Genesys names agents in its own identifier space. TigerCS does not
        // invent an employee mapping for them — the id is recorded as the
        // external string it is, and AssignedEmployeeId stays null until a
        // TigerCS agent takes the work here.
        handoff.AssignTo(employeeId: null, genesysAgentId: agentId, assignedAtUtc: now);
        interaction.RecordAgentIfAbsent(agentId, request.AgentName);
        if (offerRecorder is not null)
        {
            await offerRecorder.RecordAsync(interaction, agentId, "HandoffAssignment", request.AssignedAtUtc, cancellationToken);   // an offer (VOICE), never an answer
        }

        var assignCorrelationId = Guid.NewGuid();
        if (beforeStatus != handoff.Status)
        {
            await workflowEventRepository.AddAsync(
                new TicketWorkflowEvent(
                    handoff.TicketId, WorkflowEventType.HandoffAssigned, now, actorEmployeeId: null,
                    ticketApprovalId: null, note: $"Genesys agent {agentId} took the interaction.",
                    assignCorrelationId),
                cancellationToken);
        }

        await auditWriter.WriteAsync(
            callerEmployeeId, "UpdateAgentHandoffAssignment", nameof(TicketAgentHandoff),
            handoff.TicketAgentHandoffId.ToString(),
            beforeValue: $"Status={beforeStatus}",
            afterValue: $"Status={handoff.Status};GenesysAgentId={agentId}",
            assignCorrelationId, cancellationToken);

        if (clockStopper is not null)
        {
            await clockStopper.StopAllAsync(handoff.TicketId, cancellationToken);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new GenesysHandoffResult(
            GenesysHandoffOutcome.AssignmentRecorded, handoff.TicketAgentHandoffId,
            handoff.TicketId, ticket?.TicketNumber, handoff.Status.ToString());
    }

    /// <summary>
    /// Genesys standing the pending human work down — the AI reconnected and
    /// resumed, the customer left, or the business case went away. The inbound
    /// counterpart to the agent-facing Cancel action.
    ///
    /// <para>
    /// <b>The ticket is deliberately untouched.</b> Standing down the human
    /// work says nothing about the case: no status change, no owner change, no
    /// resolution, no closure. Exactly as completing the work says nothing —
    /// the two lifecycles are read side by side and never conflated.
    /// </para>
    ///
    /// <para>
    /// <b>A reason is required</b>, matching <see cref="TicketAgentHandoff.Cancel"/>'s
    /// own rule: pending customer work is never dropped without a recorded
    /// why. Genesys supplies it in the same <c>Reason</c> field it uses when
    /// asking for a human.
    /// </para>
    ///
    /// <para>
    /// <b>Idempotent per the existing terminal-state convention.</b> Nothing
    /// outstanding, or work already Completed/Cancelled, answers
    /// <see cref="GenesysHandoffOutcome.AlreadyResolved"/> and writes nothing —
    /// the same shape as a redelivered request answering
    /// <see cref="GenesysHandoffOutcome.AlreadyRequested"/>. A redelivered
    /// stand-down therefore never overwrites the first one's reason or moves
    /// its timestamp.
    /// </para>
    /// </summary>
    public async Task<GenesysHandoffResult> CancelAsync(
        Guid callerEmployeeId, GenesysHandoffCancellationDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!options.Enabled)
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.IntegrationDisabled);
        }

        if (string.IsNullOrWhiteSpace(request.ConversationId))
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.ConversationIdRequired);
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return GenesysHandoffResult.Failure(
                GenesysHandoffOutcome.ReasonRequired,
                "Standing down pending human work needs a reason — work is never dropped without a recorded why.");
        }

        var interaction = await conversationRepository.ResolveAsync(request.ConversationId.Trim(), request.TicketId, cancellationToken);
        if (interaction is null)
        {
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.ConversationNotFound);
        }

        var handoff = await handoffRepository.GetOpenByInteractionIdAsync(interaction.TicketInteractionId, cancellationToken);
        if (handoff is null)
        {
            // Nothing outstanding. Not an error: a redelivered stand-down, or
            // one arriving after an agent already finished the work.
            return GenesysHandoffResult.Failure(
                GenesysHandoffOutcome.AlreadyResolved,
                "This conversation has no outstanding human work to stand down.");
        }

        var ticket = await ticketRepository.GetByIdAsync(handoff.TicketId, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var beforeStatus = handoff.Status;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            handoff.Cancel(now, request.Reason);
        }
        catch (AgentHandoffAlreadyResolvedException)
        {
            // Lost a race with a concurrent completion/cancellation. The
            // winner's terminal state stands.
            return GenesysHandoffResult.Failure(GenesysHandoffOutcome.AlreadyResolved);
        }

        var cancelCorrelationId = Guid.NewGuid();
        await workflowEventRepository.AddAsync(
            new TicketWorkflowEvent(
                handoff.TicketId, WorkflowEventType.HandoffCancelled, now, actorEmployeeId: null,
                ticketApprovalId: null, handoff.ResolutionNote, cancelCorrelationId),
            cancellationToken);

        await auditWriter.WriteAsync(
            callerEmployeeId, "CancelAgentHandoffFromGenesys", nameof(TicketAgentHandoff),
            handoff.TicketAgentHandoffId.ToString(),
            beforeValue: $"Status={beforeStatus}",
            afterValue:
                $"Status={handoff.Status};Reason={handoff.ResolutionNote};"
                + $"TicketId={handoff.TicketId};TicketStatus={ticket?.TicketStatus.ToString() ?? "(unknown)"}",
            cancelCorrelationId, cancellationToken);

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new GenesysHandoffResult(
            GenesysHandoffOutcome.HandoffCancelled, handoff.TicketAgentHandoffId,
            handoff.TicketId, ticket?.TicketNumber, handoff.Status.ToString());
    }

    private static GenesysHandoffResult Existing(TicketAgentHandoff handoff, Ticket ticket) =>
        new(GenesysHandoffOutcome.AlreadyRequested, handoff.TicketAgentHandoffId,
            ticket.TicketId, ticket.TicketNumber, handoff.Status.ToString());

    private async Task AuditTimestampAnomalyAsync(
        Guid callerEmployeeId, string conversationId, GenesysTimestampContext timestamps, CancellationToken cancellationToken)
    {
        if (timestamps.Describe() is { } anomaly)
        {
            await auditWriter.WriteAsync(
                callerEmployeeId, GenesysAuditActions.TimestampAnomaly, GenesysAuditActions.ConversationEntityType, conversationId,
                beforeValue: null, afterValue: $"ConversationId={conversationId};{anomaly}", Guid.NewGuid(), cancellationToken);
        }
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
