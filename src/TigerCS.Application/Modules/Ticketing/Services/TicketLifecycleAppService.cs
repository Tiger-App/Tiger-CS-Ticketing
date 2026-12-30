using TigerCS.Application.Abstractions;
using TigerCS.Application.Authorization;
using TigerCS.Application.Modules.CustomerVerification.Abstractions;
using TigerCS.Application.Modules.IdentityAndAccess.Abstractions;
using TigerCS.Application.Modules.IdentityAndAccess.Services;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Notifications.Dto;
using TigerCS.Application.Modules.Notifications.Services;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.SlaAndEscalation.Services;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.WorkflowConfiguration.Abstractions;
using TigerCS.Domain.Infrastructure;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Domain.Modules.WorkflowConfiguration;

namespace TigerCS.Application.Modules.Ticketing.Services;

/// <summary>
/// Core ticket lifecycle: status change (§3.7), resolve (§3.9), close
/// (§3.10). An explicit Resolve now also closes the ticket in the same
/// transaction; the standalone Close keeps ISSUE-022's CS-layer
/// authorization and serves tickets already sitting in Resolved — and, as
/// of the Customer Workspace phase, reopen (§3.11, FR-RES-04): the Agent's
/// exit from Closed back to InProgress, within ISSUE-011's configurable
/// window (<see cref="ReopenPolicy"/>), re-routing the ticket to a chosen
/// department and opening a new Resolution SLA cycle, while archiving — never
/// deleting — the prior resolution.
/// </summary>
public sealed class TicketLifecycleAppService(
    ITicketRepository ticketRepository,
    ITicketResolutionRepository ticketResolutionRepository,
    ITicketStatusHistoryRepository statusHistoryRepository,
    IUserDepartmentAssignmentRepository userDepartmentAssignmentRepository,
    ITicketingUnitOfWork unitOfWork,
    IAuditEntryWriter auditWriter,
    SlaBreachProcessor breachProcessor,
    TimeProvider timeProvider,
    ITicketPendingRecordRepository pendingRecordRepository,
    IRequestTypeRepository requestTypeRepository,
    IWorkflowTemplateRepository workflowTemplateRepository,
    IOutboxWriter outboxWriter,
    IDepartmentRepository departmentRepository,
    IDepartmentWorkflowSettingsRepository departmentWorkflowSettingsRepository,
    ITicketWorkflowEventRepository workflowEventRepository,
    TicketAutoAssignmentService autoAssignmentService,
    SlaDueDateService slaDueDateService,
    ReopenEligibilityService reopenEligibilityService,
    SlaPauseService? slaPauseService = null,
    ITicketInteractionHandlerRepository? handlerRepository = null,
    IServiceIdentityRegistry? serviceIdentities = null,
    IUserPermissionOverrideRepository? permissionOverrides = null,
    ITicketAssignmentRepository? ticketAssignmentRepository = null,
    CollectionsTransferGuard? collectionsGuard = null,
    TigerCS.Application.Modules.Collections.TowerAssignments.CollectionsTicketRoutingService? collectionsRouting = null,
    TigerCS.Application.Modules.QueueingIntegration.QueueingIntegrationOptions? queueingOptions = null,
    IAuditEntryReader? auditReader = null)
{
    /// <summary>Matches the <c>TicketStatusHistory.Note</c> column, so a long reason is never lost to a database truncation error mid-transaction.</summary>
    public const int ReopenReasonMaxLength = 1000;

    /// <summary>Records the customer-facing (and internal) notification events of every operation here, in the operation's own transaction.</summary>
    private readonly TicketNotificationEvents _notificationEvents = new(outboxWriter, auditWriter);

    public async Task<TicketMutationResult> ChangeStatusAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        long ticketId,
        ChangeStatusRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        // The Queueing System is the source of truth for a queue ticket's assignment, status and closure; a person's manual change would only be
        // overwritten by its next event (QueueingIntegration:ManualChangePolicy). The integration's own writes run inside an IntegrationEventScope.
        if (TigerCS.Application.Modules.QueueingIntegration.QueueManagedTicketGuard.Blocks(ticket, queueingOptions))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.QueueManagedTicket);
        }

        if (!Enum.TryParse<TicketStatus>(request.NewStatus, ignoreCase: true, out var newStatus))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.InvalidStatusTransition);
        }

        if (!await IsCurrentOwnerOrDepartmentAuthorityAsync(callerEmployeeId, callerRoles, ticket, cancellationToken))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        // Closed-ticket immutability (PR correction): rejected before any
        // transaction/write — see TicketAssignmentAppService.AssignAsync's
        // identical remark.
        if (ticket.TicketStatus == TicketStatus.Closed)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }

        // Api enforcement of the retired status, not merely a hidden control:
        // a direct POST naming PendingThirdParty is refused here, before any
        // transaction or write, with the ordinary invalid-transition result.
        // Ticket.ChangeStatus would refuse it too — no arm of the transition
        // table produces it — but rejecting it up front keeps the failure from
        // being reported as "a pending reason is required", which would imply
        // the transition is available once a reason is supplied.
        if (TicketStatusTransitions.IsLegacyOnly(newStatus))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.InvalidStatusTransition);
        }

        // Workflow/Automation phase 2 — structured pending. Entering a
        // Pending status always requires a reason (a ticket is never pending
        // without a recorded why), and, where the ticket carries a request
        // type, it must be allowed by its workflow configuration. The
        // configuration can only narrow the existing status machine — a ticket
        // with no request type keeps the exact pre-phase-2 behavior.
        //
        // PendingCustomer is the only pending kind a ticket can still enter,
        // so CanGoPendingInternal is deliberately no longer consulted: the
        // transition it gated does not exist any more.
        var targetPendingKind = newStatus switch
        {
            TicketStatus.PendingCustomer => PendingKind.Customer,
            _ => (PendingKind?)null
        };

        if (targetPendingKind is not null)
        {
            if (string.IsNullOrWhiteSpace(request.PendingReason))
            {
                return TicketMutationResult.Failure(TicketMutationOutcome.PendingReasonRequired);
            }

            var capabilities = await ResolveCapabilitiesAsync(ticket, cancellationToken);
            if (capabilities?.CanGoPendingCustomer is false)
            {
                return TicketMutationResult.Failure(TicketMutationOutcome.NotAllowedForRequestType);
            }
        }

        ticketRepository.SetRowVersion(ticket, request.RowVersion);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var oldStatus = ticket.TicketStatus;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            ticket.ChangeStatus(newStatus);
        }
        catch (TicketClosedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }
        catch (InvalidTicketStatusTransitionException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.InvalidStatusTransition);
        }
        catch (TicketNotAssignedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketNotAssigned);
        }

        var correlationId = Guid.NewGuid();

        // The pending record and the resume are written in the same
        // transaction as the status change itself, under the same
        // correlation id, so "went pending"/"resumed" is one auditable event
        // with its structured reason — not a status flip plus a detached
        // note.
        if (targetPendingKind is { } enteringKind)
        {
            await pendingRecordRepository.AddAsync(
                new TicketPendingRecord(
                    ticketId, enteringKind, request.PendingReason!, oldStatus, callerEmployeeId, now, correlationId),
                cancellationToken);
        }
        else if (oldStatus is TicketStatus.PendingCustomer or TicketStatus.PendingThirdParty)
        {
            // PendingThirdParty stays in this test deliberately: it is the
            // legacy escape back to InProgress, and a ticket that went pending
            // before the status was retired must still have its open pending
            // record closed rather than left dangling.
            var openPending = await pendingRecordRepository.GetOpenAsync(ticketId, cancellationToken);
            openPending?.Resume(callerEmployeeId, now);
        }

        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)oldStatus, (byte)newStatus,
                callerEmployeeId, actorIsSystem: false, note: request.PendingReason, correlationId, now),
            cancellationToken);

        await auditWriter.WriteAsync(
            callerEmployeeId, "ChangeStatus", "Ticket", ticketId.ToString(),
            beforeValue: oldStatus.ToString(),
            afterValue: targetPendingKind is not null ? $"{newStatus};PendingReason={request.PendingReason}" : newStatus.ToString(),
            correlationId, cancellationToken);

        // The customer hears about work starting (or resuming) and about waiting on them; the handler decides at delivery time whether
        // the ticket has already moved on, so a status that changes again within the dispatch window produces one email, not two.
        await _notificationEvents.QueueStatusChangedAsync(ticket, oldStatus, newStatus, callerEmployeeId, correlationId, now, cancellationToken);

        // ISSUE-018: entering Pending Customer pauses the Resolution SLA
        // (non-Critical), returning to work resumes it and extends the
        // deadline — in this same transaction, so the status and the clock
        // can never disagree.
        await SyncSlaPauseAsync(ticket, now, callerEmployeeId, correlationId, cancellationToken);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (TicketConcurrentlyModifiedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }
        catch (DuplicateWriteException)
        {
            // Only reachable when pausing had to record a just-missed
            // deadline first (the breach idempotency key raced a scheduled
            // job). Nothing was half-applied; the caller re-reads and retries.
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }

    public async Task<TicketMutationResult> ResolveAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        long ticketId,
        ResolveTicketRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        // The Queueing System is the source of truth for a queue ticket's assignment, status and closure; a person's manual change would only be
        // overwritten by its next event (QueueingIntegration:ManualChangePolicy). The integration's own writes run inside an IntegrationEventScope.
        if (TigerCS.Application.Modules.QueueingIntegration.QueueManagedTicketGuard.Blocks(ticket, queueingOptions))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.QueueManagedTicket);
        }

        if (!Enum.TryParse<ResolutionOutcome>(request.ResolutionOutcome, ignoreCase: true, out var outcome))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.InvalidStatusTransition);
        }

        // An explicit denial of Tickets.Resolve always blocks - the assignee and the System Administrator included.
        var resolveOverride = await CallerPermissionOverrides.GetAsync(permissionOverrides, callerEmployeeId, Permissions.TicketsResolve, cancellationToken);
        if (resolveOverride == PermissionEffect.Deny
            || !await IsResolveAuthorizedAsync(callerEmployeeId, callerRoles, ticket, resolveOverride == PermissionEffect.Grant, cancellationToken))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        // Closed-ticket immutability (PR correction): rejected before any
        // transaction/write.
        if (ticket.TicketStatus == TicketStatus.Closed)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }

        if (outcome == ResolutionOutcome.Duplicate)
        {
            var duplicateTarget = request.DuplicateOfTicketId is { } targetId
                ? await ticketRepository.GetByIdAsync(targetId, cancellationToken)
                : null;

            if (duplicateTarget is null || duplicateTarget.ResolutionOutcome == (byte)ResolutionOutcome.Duplicate)
            {
                return TicketMutationResult.Failure(TicketMutationOutcome.DuplicateChainNotAllowed);
            }
        }

        ticketRepository.SetRowVersion(ticket, request.RowVersion);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var oldStatus = ticket.TicketStatus;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            ticket.Resolve(outcome, request.DuplicateOfTicketId);
        }
        catch (TicketClosedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }
        catch (TicketNotEligibleForResolutionException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotEligibleForResolution);
        }

        // Resolving directly out of a Pending status ends that pending
        // period — the pause window must close so the record never dangles
        // open on a Resolved ticket. Only PendingCustomer can reach here now
        // (a legacy PendingThirdParty ticket returns to InProgress first, which
        // closes its record on that step), but the test stays as-is rather than
        // narrowing: a record left open on a Resolved ticket is the failure
        // this guards against, and it costs one repository read.
        if (oldStatus is TicketStatus.PendingCustomer or TicketStatus.PendingThirdParty)
        {
            var openPending = await pendingRecordRepository.GetOpenAsync(ticketId, cancellationToken);
            openPending?.Resume(callerEmployeeId, now);
        }

        await ticketResolutionRepository.AddAsync(
            new TicketResolution(
                ticketId, outcome, request.ResolutionNote, request.ReasonCode, request.DuplicateOfTicketId,
                callerEmployeeId, now),
            cancellationToken);

        var correlationId = Guid.NewGuid();

        // A pause still open at this instant ends here (ISSUE-018/SLA §6):
        // closed out first so the deadline is extended by the paused time
        // BEFORE the breach evaluation below judges the resolution against it,
        // and so no pause is left dangling on a Resolved ticket.
        await SyncSlaPauseAsync(ticket, now, callerEmployeeId, correlationId, cancellationToken);
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)oldStatus, (byte)TicketStatus.Resolved,
                callerEmployeeId, actorIsSystem: false, note: null, correlationId, now),
            cancellationToken);
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.ResolutionOutcome, oldValue: null, (byte)outcome,
                callerEmployeeId, actorIsSystem: false, request.ResolutionNote, correlationId, now),
            cancellationToken);

        await auditWriter.WriteAsync(
            callerEmployeeId, "Resolve", "Ticket", ticketId.ToString(),
            beforeValue: oldStatus.ToString(), afterValue: $"ResolutionOutcome={outcome}", correlationId, cancellationToken);

        // Resolution is the Resolution SLA's achievement event
        // (SLA-Architecture.md §2 — closure deliberately is not), so this is
        // where a late resolution is finalized as a breach. Both clocks are
        // evaluated: a ticket resolved after its First Response deadline with
        // no First Human Response recorded has missed that target too, and
        // once the ticket reaches Closed nothing may touch its SLA state
        // again, so this is the last honest moment to record it.
        //
        // The ticket closes in this same transaction, so a late deadline is
        // recorded as a breach but raises no escalation (settlingClosure).
        //
        // Runs through the same processor and the same idempotency key as
        // the scheduled job and the sweep, so a deadline a job already
        // flagged is not re-recorded here.
        //
        // The resolution row was staged just above in this same unit of work, so a database read cannot see it: its moment (`now`) is
        // handed over, otherwise an on-time resolution was never recorded as Met.
        foreach (var deadlineType in new[] { SlaDeadlineType.FirstResponse, SlaDeadlineType.Resolution })
        {
            await breachProcessor.ProcessDeadlineAsync(
                ticket, deadlineType, now, correlationId, cancellationToken, resolutionAchievedAtUtc: now, settlingClosure: true);
        }

        await breachProcessor.RecordFinalSlaAsync(ticket, now, callerEmployeeId, correlationId, cancellationToken);

        // Resolved -> Closed, same transaction, same actor: the resolver is the closer. This is a consequence of Resolve, not a
        // use of the standalone Close operation, so it needs no Close permission.
        var ownerBeforeClosure = ticket.CurrentOwnerEmployeeId;
        ticket.Close();

        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)TicketStatus.Resolved, (byte)TicketStatus.Closed,
                callerEmployeeId, actorIsSystem: false, note: null, correlationId, now),
            cancellationToken);
        await auditWriter.WriteAsync(
            callerEmployeeId, TicketClosureAuditActions.ClosedByAgent, "Ticket", ticketId.ToString(),
            beforeValue: TicketStatus.Resolved.ToString(), afterValue: TicketStatus.Closed.ToString(), correlationId, cancellationToken);
        await ReleaseAssignmentOnClosureAsync(ticket, ownerBeforeClosure, callerEmployeeId, correlationId, cancellationToken);

        // One customer email for the one action: the Closed email carries the outcome, the note (where policy allows) and the review link.
        await EnqueueLifecycleEventAsync(
            OutboxEventTypes.TicketClosed, OutboxEventTypes.TicketClosedVersion,
            ticket, callerEmployeeId, correlationId, now, cancellationToken);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (TicketConcurrentlyModifiedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }
        catch (DuplicateWriteException)
        {
            // Reachable only since this method began finalizing breach flags:
            // a scheduled deadline job can claim the same breach idempotency
            // key (or the one-auto-escalation-per-ticket index) between this
            // request's read and its commit. The whole transaction rolls
            // back, so the resolution is not half-applied — the caller
            // re-reads and retries, exactly as for a lost RowVersion race.
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }

    public async Task<TicketMutationResult> CloseAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        long ticketId,
        CloseTicketRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        // The Queueing System is the source of truth for a queue ticket's assignment, status and closure; a person's manual change would only be
        // overwritten by its next event (QueueingIntegration:ManualChangePolicy). The integration's own writes run inside an IntegrationEventScope.
        if (TigerCS.Application.Modules.QueueingIntegration.QueueManagedTicketGuard.Blocks(ticket, queueingOptions))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.QueueManagedTicket);
        }

        // Whoever the ticket is currently assigned to may close it, whatever their role or department; everyone else needs
        // the CS-layer role. A read-only caller never qualifies through ownership.
        // An explicit denial of Tickets.Close always blocks - the assignee and the System Administrator included.
        var closeOverride = await CallerPermissionOverrides.GetAsync(permissionOverrides, callerEmployeeId, Permissions.TicketsClose, cancellationToken);
        if (closeOverride == PermissionEffect.Deny)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        var isCurrentOwner = IsCurrentOwner(callerEmployeeId, callerRoles, ticket);
        var hasCloseRole = callerRoles.Any(TicketRoleSets.Close.Contains);
        var closeGranted = closeOverride == PermissionEffect.Grant && !Roles.IsReadOnlyCaller(callerRoles);
        if (!AuthorizationGate.Evaluate(callerRoles, () => isCurrentOwner || hasCloseRole || closeGranted))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        // A grant stands in for the CS-layer role only: someone who closes by grant alone must still be able to modify this ticket
        // (their department, or a ticket they handle) - the grant never widens visibility.
        if (!isCurrentOwner && !hasCloseRole && closeGranted && !AuthorizationOverride.AppliesTo(callerRoles)
            && !await TicketVisibilityRule.CanModifyTicketAsync(
                userDepartmentAssignmentRepository, handlerRepository, callerEmployeeId, callerRoles, ticket, serviceIdentities, cancellationToken))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        // Close is a cross-department right of the CS layer; a CS Agent may use it only on a ticket they can see — and never on one they
        // used to own: ownership ended with the transfer/reassignment, so handling the interaction earlier no longer carries a right to act.
        // The one exception is the RESPONSIBLE CS Agent while a department employee holds the ticket: having handed the work to the department
        // is not a loss of ownership in this sense - they follow it up and close it (TicketVisibilityRule.CanFollowDepartmentWorkAsync).
        // A Closed ticket has no owner: whoever held it last is not "a previous owner who lost it" - they keep the standing they had.
        var followsClosedTicket = !isCurrentOwner
            && await TicketVisibilityRule.CanFollowClosedTicketAsync(userDepartmentAssignmentRepository, callerEmployeeId, ticket, cancellationToken);
        if (!isCurrentOwner && !followsClosedTicket
            && ((await TicketOwnershipRules.WasPreviousOwnerAsync(ticketAssignmentRepository, ticket, callerEmployeeId, cancellationToken)
                    && !await TicketVisibilityRule.CanFollowDepartmentWorkAsync(
                        userDepartmentAssignmentRepository, callerEmployeeId, ticket, cancellationToken))
                || !await TicketVisibilityRule.PassesAgentScopeAsync(
                    userDepartmentAssignmentRepository, handlerRepository, callerEmployeeId, callerRoles, ticket, serviceIdentities, cancellationToken)))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        // Closed-ticket immutability (PR correction): closing an
        // already-Closed ticket is this condition, not NotYetResolved
        // (checked next) — a Closed ticket always has a current resolution,
        // so without this explicit check first it would otherwise fall
        // through to the resolution lookup below. Rejected before any
        // transaction/write.
        if (ticket.TicketStatus == TicketStatus.Closed)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }

        var currentResolution = await ticketResolutionRepository.GetCurrentAsync(ticketId, cancellationToken);
        if (currentResolution is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotYetResolved);
        }

        ticketRepository.SetRowVersion(ticket, request.RowVersion);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var oldStatus = ticket.TicketStatus;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var ownerBeforeClosure = ticket.CurrentOwnerEmployeeId;
        try
        {
            ticket.Close();
        }
        catch (TicketClosedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }
        catch (TicketNotYetResolvedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotYetResolved);
        }

        var correlationId = Guid.NewGuid();

        // Normally a no-op (Resolve already closed any pause); defends the
        // invariant that a Closed ticket never carries an open pause.
        await SyncSlaPauseAsync(ticket, now, callerEmployeeId, correlationId, cancellationToken);

        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)oldStatus, (byte)TicketStatus.Closed,
                callerEmployeeId, actorIsSystem: false, note: null, correlationId, now),
            cancellationToken);

        await auditWriter.WriteAsync(
            callerEmployeeId, "Close", "Ticket", ticketId.ToString(),
            beforeValue: oldStatus.ToString(), afterValue: TicketStatus.Closed.ToString(), correlationId, cancellationToken);
        await ReleaseAssignmentOnClosureAsync(ticket, ownerBeforeClosure, callerEmployeeId, correlationId, cancellationToken);

        await EnqueueLifecycleEventAsync(
            OutboxEventTypes.TicketClosed, OutboxEventTypes.TicketClosedVersion,
            ticket, callerEmployeeId, correlationId, now, cancellationToken);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (TicketConcurrentlyModifiedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }

    /// <summary>
    /// Reopen (MVP-API-Contracts.md §3.11, FR-RES-04), implementing the
    /// approved business rule. A <b>Closed</b> ticket — and only a Closed one,
    /// closed as Resolved — returns to InProgress in a department the
    /// reopening CS user names, unowned, with a fresh Resolution SLA cycle.
    ///
    /// <para>
    /// <b>Authorization is two-part.</b> The role gate is the CS layer —
    /// CS Agent, CS Supervisor and CS Manager
    /// (<see cref="TicketRoleSets.Reopen"/>), the final approved rule — and it
    /// is followed by a
    /// resource-level check that the caller could see this ticket at all
    /// (<see cref="TicketVisibilityRule"/>), so enumerating ticket ids reaches
    /// nothing the agent was not already entitled to. Both run through
    /// <see cref="AuthorizationGate"/>, so ADR-0024's System Administrator
    /// override applies as it does to every other operation.
    /// </para>
    ///
    /// <para>
    /// <b>Concurrency is checked before eligibility</b>, deliberately
    /// inverting the order this method used to run in. Two agents reopening at
    /// once both hold the pre-reopen RowVersion; the loser used to find the
    /// ticket already InProgress and be told "not eligible for reopen", which
    /// is true but misleading — nothing is wrong with the ticket, their copy
    /// is stale. Comparing the token first answers that race with the
    /// concurrency conflict it actually is, and the optimistic check at
    /// SaveChanges still covers the narrower window between this read and the
    /// commit. Either way the second request writes nothing: no second cycle,
    /// no second event, no second email.
    /// </para>
    ///
    /// <para>
    /// <b>Everything commits together</b> — the domain transition, the
    /// archived resolution, the new SLA cycle, the re-run of the existing
    /// assignment automation, the lifecycle history, the typed Reopened event
    /// Ticket Details renders, the audit entries and the customer-email Outbox
    /// row — under one correlation id, or nothing does.
    /// </para>
    /// </summary>
    public async Task<TicketMutationResult> ReopenAsync(
        Guid callerEmployeeId,
        IReadOnlyCollection<string> callerRoles,
        long ticketId,
        ReopenTicketRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        // The Queueing System is the source of truth for a queue ticket's assignment, status and closure; a person's manual change would only be
        // overwritten by its next event (QueueingIntegration:ManualChangePolicy). The integration's own writes run inside an IntegrationEventScope.
        if (TigerCS.Application.Modules.QueueingIntegration.QueueManagedTicketGuard.Blocks(ticket, queueingOptions))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.QueueManagedTicket);
        }

        // Approved rule: the CS layer reopens (Agent/Supervisor/CS Manager).
        // The role set is consulted through the gate, never inline, so the
        // ADR-0024 System Administrator override stays in one place and every
        // other role — Department Employee/Head, GM, Chairman/CEO, Reporting
        // User — is refused here.
        if (!AuthorizationGate.Evaluate(callerRoles, () => callerRoles.Any(TicketRoleSets.Reopen.Contains)))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        // ...and the resource-level half: an agent may only reopen a ticket
        // they may modify under the existing visibility rules (a creator's read-only access is not enough).
        if (!await TicketVisibilityRule.CanModifyTicketAsync(
                userDepartmentAssignmentRepository, handlerRepository, callerEmployeeId, callerRoles, ticket, serviceIdentities, cancellationToken,
                inactivityReopenCutoffUtc: reopenEligibilityService.WindowStartUtc(timeProvider.GetUtcNow().UtcDateTime)))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.Forbidden);
        }

        // Required input, enforced HERE rather than only in model validation:
        // the controller is not the only possible caller, and a reopen with no
        // recorded why is exactly what the approved rule set out to prevent.
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ReopenReasonRequired);
        }

        if (request.TargetDepartmentId <= 0)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TargetDepartmentRequired);
        }

        // See this method's remarks: a stale token is a concurrency conflict,
        // and answering it as one has to happen before the state-based checks
        // that a winning concurrent reopen would otherwise trip.
        if (!ticket.RowVersion.SequenceEqual(request.RowVersion))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        // The approved rule's lifecycle half — Closed, closed as Resolved, the
        // request type still allows Reopen, and the ISSUE-011 window measured
        // from the closure moment in lifecycle history — evaluated by the
        // shared ReopenEligibilityService so this path and the Reopen Approval
        // request/decision path can never disagree about whether a ticket is
        // reopenable. The outcomes below are exactly the ones this method
        // returned when the sequence was inline here.
        var now = timeProvider.GetUtcNow().UtcDateTime;

        // The current resolution decides the one carve-out: a Cancelled that
        // is the chatbot inactivity closure. Read before the eligibility
        // check, and used again below to archive it.
        var currentResolution = await ticketResolutionRepository.GetCurrentAsync(ticketId, cancellationToken);
        var closedForInactivity = currentResolution?.ClosedForCustomerInactivity == true;

        switch (await reopenEligibilityService.EvaluateAsync(ticket, now, cancellationToken, closedForInactivity))
        {
            case ReopenEligibility.NotClosed:
            case ReopenEligibility.ClosureMomentUnknown:
                return TicketMutationResult.Failure(TicketMutationOutcome.NotEligibleForReopen);
            case ReopenEligibility.OutcomeNotReopenable:
                return TicketMutationResult.Failure(TicketMutationOutcome.ResolutionOutcomeNotReopenable);
            case ReopenEligibility.NotAllowedForRequestType:
                return TicketMutationResult.Failure(TicketMutationOutcome.NotAllowedForRequestType);
            case ReopenEligibility.WindowExpired:
                return TicketMutationResult.Failure(TicketMutationOutcome.ReopenWindowExpired);
        }

        // A Closed ticket always has a current resolution; a missing one would
        // be data damage — treated as not eligible rather than crashing, since
        // there is no outcome to archive.
        if (currentResolution is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotEligibleForReopen);
        }

        // Routing validation, reusing Transfer's existing department rules
        // rather than inventing a second set (TicketAssignmentAppService.TransferAsync).
        var targetDepartment = await departmentRepository.GetByIdAsync(request.TargetDepartmentId, cancellationToken);
        if (targetDepartment is null || !targetDepartment.IsActive)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TargetDepartmentInactive);
        }

        // ...including the source department's own narrowing setting, but only
        // where the reopen actually moves the ticket out of it. Reopening into
        // the same department is not a transfer, so it is neither blocked by
        // that setting nor rejected as AlreadyInTargetDepartment: naming the
        // closing department is a legitimate reopen, and the owner is cleared
        // and the automation re-run either way.
        if (request.TargetDepartmentId != ticket.CurrentDepartmentId)
        {
            var sourceSettings = await departmentWorkflowSettingsRepository.GetByDepartmentIdAsync(
                ticket.CurrentDepartmentId, cancellationToken);
            if (sourceSettings is { AllowTransferToOtherDepartments: false })
            {
                return TicketMutationResult.Failure(TicketMutationOutcome.DisabledByDepartmentSettings);
            }
        }

        // Reopening into Collections is a move into Collections: a verified Tower AND Unit are mandatory, checked before anything is written.
        var collectionsDecision = collectionsGuard is null
            ? CollectionsTransferDecision.NotCollections
            : await collectionsGuard.CheckAsync(ticket, request.TargetDepartmentId, request.CollectionsTowerId, request.CollectionsUnitRef, cancellationToken);
        if (collectionsDecision.Refusal is { } collectionsRefusal)
        {
            return TicketMutationResult.Failure(collectionsRefusal);
        }

        ticketRepository.SetRowVersion(ticket, request.RowVersion);

        var previousStatus = ticket.TicketStatus;
        var previousDepartmentId = ticket.CurrentDepartmentId;
        // Closure clears the owner, so the previous owner of a Closed ticket is read from the assignment history (the row closure marked not-current).
        // A ticket closed before that rule still carries its owner and keeps the old path.
        var previousOwnerEmployeeId = ticket.CurrentOwnerEmployeeId ?? await LastAssignedEmployeeAsync(ticket.TicketId, cancellationToken);
        var previousSlaState = ticket.SlaState;
        var reason = Truncate(request.Reason.Trim(), ReopenReasonMaxLength);

        var correlationId = Guid.NewGuid();

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            ticket.Reopen(request.TargetDepartmentId, closedForInactivity);
        }
        catch (TicketNotEligibleForReopenException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotEligibleForReopen);
        }
        catch (TicketResolutionOutcomeNotReopenableException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ResolutionOutcomeNotReopenable);
        }
        catch (ClosedTicketIsTerminalException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ResolutionOutcomeNotReopenable);
        }

        // A pause can never survive into the new cycle: close anything still
        // open on the period being ended (normally nothing — Resolve/Close
        // already did) before the successor period is opened.
        if (slaPauseService is not null)
        {
            await slaPauseService.CloseOpenPauseAsync(ticket, now, callerEmployeeId, correlationId, cancellationToken);
        }

        ticket.RestartSlaClockForReopen();
        currentResolution.Archive();

        // The new Resolution cycle, before the assignment automation so the
        // deadline is available for the activity record below. First Response
        // is carried across untouched — see SlaDueDateService.
        var reopenCycle = await slaDueDateService.StartReopenResolutionCycleAsync(
            ticket, now, callerEmployeeId, correlationId, cancellationToken);

        // The ONE assignment engine, re-evaluated against the department that
        // now owns the work — the same call Transfer makes, for the same
        // reason. Every non-assignable case leaves the ticket in that
        // department's queue, audited.
        // A reopened ticket must have an eligible CS Agent: the previous one when still eligible, otherwise the department rule, otherwise
        // the next agent of the shared rotation (a failure is recorded for staff, never left silent).
        if (collectionsDecision.Unit is { } reopenedUnit)
        {
            await collectionsGuard!.StoreAsync(ticket, reopenedUnit, callerEmployeeId, now, cancellationToken);
        }

        // A reopen into Collections is a new stay there: the unit's tower decides (collector, or the Collections queue), never the previous agent or the rotation.
        var collectionsRouted = collectionsDecision.Unit is not null && collectionsRouting is not null
            && (await collectionsRouting.RouteAsync(ticket, departmentEntry: true, fromCallCenter: false, now, correlationId, cancellationToken)).Handled;
        AutoAssignmentResult? assignment = collectionsRouted
            ? new AutoAssignmentResult(AutoAssignmentOutcome.NoRuleConfigured, ticket.CurrentOwnerEmployeeId)
            : await autoAssignmentService.RestorePreviousCsAgentAsync(
                ticket, previousOwnerEmployeeId, AutoAssignmentTrigger.DepartmentTransfer, now, correlationId, cancellationToken);
        if (assignment is null)
        {
            var configured = await autoAssignmentService.ApplyAsync(
                ticket, now, correlationId, AutoAssignmentTrigger.DepartmentTransfer, cancellationToken);
            assignment = await autoAssignmentService.ApplyRoundRobinFallbackAsync(
                ticket, configured, AutoAssignmentTrigger.DepartmentTransfer, now, correlationId, cancellationToken);
        }

        // Lifecycle history: the status dimension, carrying the agent's reason
        // as its note — the row Ticket Details now reads back through
        // GET /api/tickets/{ticketId}/history.
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)previousStatus, (byte)TicketStatus.InProgress,
                callerEmployeeId, actorIsSystem: false, note: reason, correlationId, now),
            cancellationToken);

        // ...and the SLA dimension, but only when the new cycle actually moved
        // it (Met → Running). A breached clock stays breached, so no row.
        if (ticket.SlaState != previousSlaState)
        {
            await statusHistoryRepository.AddAsync(
                new TicketStatusHistory(
                    ticketId, TicketStatusDimension.SlaState, (byte)previousSlaState, (byte)ticket.SlaState,
                    callerEmployeeId, actorIsSystem: false,
                    note: "New Resolution SLA cycle opened on reopen.", correlationId, now),
                cancellationToken);
        }

        // The typed event, carrying the facts the reason alone cannot express —
        // which department it moved between, where ownership landed, and the
        // new deadline — so the Activity line reads in full without a new
        // activity store. Formatting lives in one place (ReopenActivityFacts).
        var facts = new ReopenActivityFacts(
            previousDepartmentId,
            ticket.CurrentDepartmentId,
            previousOwnerEmployeeId,
            ticket.CurrentOwnerEmployeeId,
            reopenCycle?.ResolutionDueAtUtc,
            ticket.ReopenCount);

        await workflowEventRepository.AddAsync(
            // Where ownership landed is also carried in the typed columns (the type, Reopened, already says why). No
            // transfer reason: a reopen is a lifecycle event, never an escalation and never a counted transfer.
            new TicketWorkflowEvent(
                ticketId, WorkflowEventType.Reopened, now, callerEmployeeId,
                ticketApprovalId: null, facts.Format(), correlationId)
                .WithOwnership(previousDepartmentId, ticket.CurrentDepartmentId, ticket.CurrentOwnerEmployeeId),
            cancellationToken);

        await auditWriter.WriteAsync(
            callerEmployeeId, "Reopen", "Ticket", ticketId.ToString(),
            beforeValue:
                $"{previousStatus};ResolutionOutcome={currentResolution.ResolutionOutcome}"
                + (closedForInactivity ? ";ClosedForCustomerInactivity=True" : string.Empty)
                + $";DepartmentId={previousDepartmentId}"
                + $";AssignedEmployeeId={previousOwnerEmployeeId?.ToString() ?? "DepartmentQueue"}",
            afterValue:
                $"{TicketStatus.InProgress};ReopenCount={ticket.ReopenCount}"
                + $";DepartmentId={ticket.CurrentDepartmentId}"
                + $";AssignedEmployeeId={ticket.CurrentOwnerEmployeeId?.ToString() ?? "DepartmentQueue"}"
                + $";AutoAssignment={assignment.Outcome}"
                + $";ResolutionSlaDueAtUtc={(reopenCycle is { } cycle ? cycle.ResolutionDueAtUtc.ToString("O") : "None")}"
                + $";Reason={reason}",
            correlationId, cancellationToken);

        await EnqueueLifecycleEventAsync(
            OutboxEventTypes.TicketReopened, OutboxEventTypes.TicketReopenedVersion,
            ticket, callerEmployeeId, correlationId, now, cancellationToken);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (TicketConcurrentlyModifiedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }

    /// <summary>
    /// Integration-controlled reopen of a closed / cancelled <b>queue-managed</b> ticket, driven only by the Queueing System (it is the source of
    /// truth). No approval, reopen window or auto-assignment applies: the ticket goes back to Open, unowned, with a new Resolution SLA cycle, and the
    /// assignment event that caused it assigns it next. <paramref name="beforeCommit"/> stages the integration's own state in the same transaction.
    /// </summary>
    public async Task<TicketMutationResult> ReopenForQueueingAsync(
        Guid integrationEmployeeId, long ticketId, string reason, Action<DateTime>? beforeCommit, CancellationToken cancellationToken = default)
    {
        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        var currentResolution = await ticketResolutionRepository.GetCurrentAsync(ticketId, cancellationToken);
        if (!ticket.IsQueueManaged || ticket.TicketStatus != TicketStatus.Closed || currentResolution is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotEligibleForReopen);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var correlationId = Guid.NewGuid();
        var previousOutcome = currentResolution.ResolutionOutcome;
        var previousSlaState = ticket.SlaState;
        var trimmed = Truncate(reason.Trim(), ReopenReasonMaxLength);

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        ticket.ReopenForQueue();
        if (slaPauseService is not null)
        {
            await slaPauseService.CloseOpenPauseAsync(ticket, now, integrationEmployeeId, correlationId, cancellationToken);
        }

        ticket.RestartSlaClockForReopen();
        currentResolution.Archive();
        await slaDueDateService.StartReopenResolutionCycleAsync(ticket, now, integrationEmployeeId, correlationId, cancellationToken);

        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)TicketStatus.Closed, (byte)TicketStatus.Open,
                actorEmployeeId: null, actorIsSystem: true, note: trimmed, correlationId, now),
            cancellationToken);
        if (ticket.SlaState != previousSlaState)
        {
            await statusHistoryRepository.AddAsync(
                new TicketStatusHistory(
                    ticketId, TicketStatusDimension.SlaState, (byte)previousSlaState, (byte)ticket.SlaState,
                    actorEmployeeId: null, actorIsSystem: true, note: "New Resolution SLA cycle opened on reopen.", correlationId, now),
                cancellationToken);
        }

        await auditWriter.WriteAsync(
            integrationEmployeeId, "QueueingReopen", "Ticket", ticketId.ToString(),
            beforeValue: $"{TicketStatus.Closed};ResolutionOutcome={previousOutcome}",
            afterValue: $"{TicketStatus.Open};ReopenCount={ticket.ReopenCount};DepartmentId={ticket.CurrentDepartmentId};Reason={trimmed}",
            correlationId, cancellationToken);

        beforeCommit?.Invoke(now);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is TicketConcurrentlyModifiedException or DuplicateWriteException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }

    /// <summary>
    /// Mirrors the Queueing System closing, as served, a queue ticket it had earlier cancelled (CANCELED -&gt; CLOSED): the TigerCS ticket stays Closed and ownerless, the
    /// resolution outcome changes Cancelled -&gt; Resolved. Nothing is overwritten: the Cancelled resolution row is archived (kept), a new Resolved row is added, the status
    /// history records the outcome change, the audit trail records who/when, and the Resolution SLA clock is settled at the event's time exactly as a normal Resolved closure
    /// does. It is the same closure cycle, so <c>ReopenCount</c> is untouched and no second TicketClosed lifecycle event is queued (that event is keyed by the cycle, and a
    /// queue ticket's customer messages are suppressed anyway). Only for a closed queue-managed ticket whose current outcome is Cancelled.
    /// </summary>
    public async Task<TicketMutationResult> ChangeQueueClosureOutcomeAsync(
        Guid integrationEmployeeId, long ticketId, string reason, string detail, Action<DateTime>? beforeCommit,
        CancellationToken cancellationToken = default, Guid? closedByEmployeeId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        var currentResolution = await ticketResolutionRepository.GetCurrentAsync(ticketId, cancellationToken);
        if (!ticket.IsQueueManaged || ticket.TicketStatus != TicketStatus.Closed
            || currentResolution is null || currentResolution.ResolutionOutcome != ResolutionOutcome.Cancelled)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotEligibleForResolution);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var correlationId = Guid.NewGuid();
        var trimmed = Truncate(reason.Trim(), ReopenReasonMaxLength);
        var actor = closedByEmployeeId ?? integrationEmployeeId;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        ticket.ChangeQueueClosureOutcome(ResolutionOutcome.Resolved);
        currentResolution.Archive();
        await ticketResolutionRepository.AddAsync(
            new TicketResolution(ticketId, ResolutionOutcome.Resolved, trimmed, reasonCode: null, duplicateOfTicketId: null, actor, now),
            cancellationToken);

        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.ResolutionOutcome, (byte)ResolutionOutcome.Cancelled, (byte)ResolutionOutcome.Resolved,
                actorEmployeeId: closedByEmployeeId, actorIsSystem: closedByEmployeeId is null, trimmed, correlationId, now),
            cancellationToken);

        // The owner was released when the ticket was cancelled: carry the serving employee over from that closure.
        if (auditReader is not null
            && (await auditReader.ListForTicketAsync(ticketId, [], [TicketClosureAuditActions.ClosedByQueueingSystem], cancellationToken))
                .Select(a => TicketClosureAuditActions.ServedBy(a.AfterValue))
                .LastOrDefault(id => id is not null) is { } servedBy)
        {
            detail = $"{detail};{TicketClosureAuditActions.ServedByKey}{servedBy}";
        }

        await auditWriter.WriteAsync(
            actor, TicketClosureAuditActions.ClosedByQueueingSystem, "Ticket", ticketId.ToString(),
            beforeValue: $"{TicketStatus.Closed};ResolutionOutcome={ResolutionOutcome.Cancelled}",
            afterValue: $"{TicketStatus.Closed};ResolutionOutcome={ResolutionOutcome.Resolved};Reason={trimmed};{detail};ClosedByEmployeeId={closedByEmployeeId?.ToString() ?? "(none)"};AtUtc={now:O}",
            correlationId, cancellationToken);

        // The Resolved outcome settles the Resolution SLA clock (a Cancelled closure never did) - at the event's own time, preserving every earlier SLA result.
        await breachProcessor.ProcessDeadlineAsync(
            ticket, SlaDeadlineType.Resolution, now, correlationId, cancellationToken,
            resolutionAchievedAtUtc: now, settlingClosure: true);

        beforeCommit?.Invoke(now);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is TicketConcurrentlyModifiedException or DuplicateWriteException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }

    /// <summary>
    /// Brings the SLA pause state in line with the ticket's just-updated
    /// status. A no-op where no <see cref="SlaPauseService"/> is composed
    /// (unit-test compositions that do not exercise SLA pausing).
    /// </summary>
    private Task SyncSlaPauseAsync(
        Ticket ticket, DateTime now, Guid? actorEmployeeId, Guid correlationId, CancellationToken cancellationToken) =>
        slaPauseService is null
            ? Task.CompletedTask
            : slaPauseService.SyncAsync(ticket, now, actorEmployeeId, correlationId, cancellationToken);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    /// <summary>
    /// The ticket's effective workflow capabilities, or null when the ticket
    /// carries no request type — null means "no workflow configuration
    /// applies", never "everything forbidden": enforcement in this service
    /// only narrows the existing status machine where configuration exists.
    /// </summary>
    /// <summary>
    /// System closure for chatbot customer inactivity — the existing lifecycle
    /// (Resolved before Closed, status history, resolution row, audit, Outbox
    /// lifecycle event, pending-record resume) executed without a human
    /// caller, because the customer simply stopped answering the chatbot.
    ///
    /// <para>
    /// <b>No role check, and none is needed:</b> this is not reachable from
    /// any controller. Its only caller is
    /// <c>ChatbotInactivityCloseAppService</c>, which has already re-verified
    /// the interaction (still waiting, not ended, no pending human work) and
    /// supplies the integration account that reported the prompt as the
    /// recorded actor. Status history is written with
    /// <c>actorIsSystem: true</c>, so the timeline reads as an automated
    /// action rather than as that account closing the ticket by hand.
    /// </para>
    ///
    /// <para>
    /// <b>Not "resolved".</b> The resolution outcome is
    /// <see cref="ResolutionOutcome.Cancelled"/> and the note carries
    /// <paramref name="reason"/>; the ticket was closed because the customer
    /// went silent, not because the issue was confirmed fixed. Only
    /// <c>TicketClosed</c> is enqueued for the customer — a "your request was
    /// resolved" email would be false. SLA breach finalization is not run:
    /// nothing was worked, and the ticket is Closed in the same step.
    /// </para>
    ///
    /// <para>
    /// <paramref name="beforeCommit"/> runs after the ticket has been
    /// validated and mutated and before the single SaveChanges, so the
    /// caller's own change (clearing the interaction's timer) commits or rolls
    /// back with the closure — and the interaction's concurrency token turns
    /// a reply that raced the close into a rolled-back, no-op result.
    /// </para>
    /// </summary>
    public async Task<TicketMutationResult> CloseForCustomerInactivityAsync(
        Guid integrationEmployeeId,
        long ticketId,
        string reason,
        Action<DateTime>? beforeCommit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        // A mirrored queue ticket is closed only by the Queueing System; the inactivity job (or anything else) must never close it.
        if (TigerCS.Application.Modules.QueueingIntegration.QueueManagedTicketGuard.Blocks(ticket, queueingOptions))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.QueueManagedTicket);
        }

        if (ticket.TicketStatus == TicketStatus.Closed)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        TicketStatus oldStatus;
        var ownerBeforeClosure = ticket.CurrentOwnerEmployeeId;
        try
        {
            oldStatus = ticket.CloseForCustomerInactivity();
        }
        catch (TicketClosedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }
        catch (TicketNotEligibleForResolutionException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotEligibleForResolution);
        }

        if (oldStatus is TicketStatus.PendingCustomer)
        {
            var openPending = await pendingRecordRepository.GetOpenAsync(ticketId, cancellationToken);
            openPending?.Resume(integrationEmployeeId, now);
        }

        await ticketResolutionRepository.AddAsync(
            TicketResolution.ForCustomerInactivity(ticketId, reason, integrationEmployeeId, now),
            cancellationToken);

        var correlationId = Guid.NewGuid();

        // Straight from Pending Customer to Closed: the open pause ends at
        // this instant, as a system action.
        await SyncSlaPauseAsync(ticket, now, actorEmployeeId: null, correlationId, cancellationToken);
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)oldStatus, (byte)TicketStatus.Resolved,
                actorEmployeeId: null, actorIsSystem: true, note: reason, correlationId, now),
            cancellationToken);
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.ResolutionOutcome, oldValue: null, (byte)ResolutionOutcome.Cancelled,
                actorEmployeeId: null, actorIsSystem: true, note: reason, correlationId, now),
            cancellationToken);
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)TicketStatus.Resolved, (byte)TicketStatus.Closed,
                actorEmployeeId: null, actorIsSystem: true, note: reason, correlationId, now),
            cancellationToken);

        await auditWriter.WriteAsync(
            integrationEmployeeId, "AutoCloseCustomerInactivity", "Ticket", ticketId.ToString(),
            beforeValue: oldStatus.ToString(),
            afterValue: $"{TicketStatus.Closed};ResolutionOutcome={ResolutionOutcome.Cancelled};Reason={reason}",
            correlationId, cancellationToken);
        await ReleaseAssignmentOnClosureAsync(ticket, ownerBeforeClosure, integrationEmployeeId, correlationId, cancellationToken);

        await EnqueueLifecycleEventAsync(
            OutboxEventTypes.TicketClosed, OutboxEventTypes.TicketClosedVersion,
            ticket, integrationEmployeeId, correlationId, now, cancellationToken, ClosureKinds.CustomerInactivity);

        beforeCommit?.Invoke(now);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (TicketConcurrentlyModifiedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }

    /// <summary>
    /// Closes the ticket behind a Genesys document request once its delivery workflow has ended: Resolved → Closed in one
    /// transaction, as a system action by the integration account. A delivered document closes as <see cref="ResolutionOutcome.Resolved"/>
    /// (customer is told it was resolved and closed); a failed one as <see cref="ResolutionOutcome.Cancelled"/> with the distinct
    /// failure <paramref name="reason"/> (only <c>TicketClosed</c> is sent — "resolved" would be false). The reason and the
    /// delivery <paramref name="detail"/> (document type, code, timestamp) are written to the status history and the audit entry.
    /// A ticket that is already Closed (or not closable) is a no-op: nothing is written twice.
    /// </summary>
    public Task<TicketMutationResult> CloseForDocumentDeliveryAsync(
        Guid integrationEmployeeId,
        long ticketId,
        ResolutionOutcome outcome,
        string reason,
        string detail,
        CancellationToken cancellationToken = default) =>
        CloseBySystemAsync(
            integrationEmployeeId, ticketId, outcome, reason, detail, "AutoCloseDocumentDelivery", ClosureKinds.DocumentDelivery,
            ticket => ticket.CloseForDocumentDelivery(outcome), beforeCommit: null, cancellationToken);

    /// <summary>
    /// Closes a ticket that only the AI virtual agent ever handled once it has stayed open past the AI-only time limit: the same system
    /// Resolved → Closed closure as document delivery, outcome <see cref="ResolutionOutcome.Resolved"/> (the ticket ends Closed, not Cancelled) with the supplied
    /// <paramref name="reason"/>, audit action <c>AutoCloseAiOnlyTimeout</c>. The customer receives the single Closed email, which explains that
    /// the request was handled by the virtual assistant and closed automatically after a period without activity (payload closure kind
    /// <see cref="ClosureKinds.AiOnlyTimeout"/>). A ticket already Closed, or one a person owns, is left exactly as it is (nothing written twice).
    /// </summary>
    public Task<TicketMutationResult> CloseForAiOnlyTimeoutAsync(
        Guid integrationEmployeeId,
        long ticketId,
        string reason,
        string detail,
        CancellationToken cancellationToken = default) =>
        CloseBySystemAsync(
            integrationEmployeeId, ticketId, ResolutionOutcome.Resolved, reason, detail, TicketClosureAuditActions.ClosedForAiOnlyTimeout,
            ClosureKinds.AiOnlyTimeout, ticket => ticket.CloseForAiOnlyTimeout(), beforeCommit: null, cancellationToken);

    /// <summary>
    /// Closes the ticket when the Genesys AI reports it finished the conversation: the same Resolved → Closed system closure as document
    /// delivery, outcome Resolved, with the exact <paramref name="reason"/> the caller supplies ("Closed by AI"). A ticket a person owns, or
    /// one already closed (by anyone, for any reason), is left exactly as it is — nothing is overwritten or written twice.
    /// <paramref name="beforeCommit"/> runs before the single SaveChanges so the caller's own change commits or rolls back with the closure.
    /// </summary>
    public Task<TicketMutationResult> CloseForAiCompletionAsync(
        Guid integrationEmployeeId,
        long ticketId,
        string reason,
        string detail,
        Action<DateTime>? beforeCommit = null,
        CancellationToken cancellationToken = default,
        bool releaseAutomaticOwner = false,
        Func<CancellationToken, Task<bool>>? confirmStillEligible = null) =>
        CloseBySystemAsync(
            integrationEmployeeId, ticketId, ResolutionOutcome.Resolved, reason, detail, "AutoCloseByAi", ClosureKinds.AiCompletion,
            ticket =>
            {
                // The caller has established that the owner is only an AUTOMATIC pre-assignment nobody has acted on (see
                // TicketOwnershipRules.IsAutomaticPreAssignmentAsync); it is released in the same write as the closure, so a
                // closure that fails leaves the ticket exactly as it was.
                if (releaseAutomaticOwner && ticket.CurrentOwnerEmployeeId is not null)
                {
                    ticket.ReleaseOwner();
                }

                return ticket.CloseForAiCompletion();
            },
            beforeCommit, cancellationToken, confirmStillEligible: confirmStillEligible);

    /// <summary>
    /// The Queueing System reported that a queue ticket finished (<paramref name="outcome"/> Resolved: the customer was served) or was cancelled
    /// (<paramref name="outcome"/> Cancelled): the same system Resolved -> Closed closure as document delivery, written in one transaction with the status history,
    /// resolution row, SLA settlement and the superseded assignment. The caller's <paramref name="beforeCommit"/> runs before the single SaveChanges, so the
    /// integration's own state commits or rolls back with the closure. A ticket already Closed is left exactly as it is.
    /// </summary>
    public Task<TicketMutationResult> CloseForQueueingAsync(
        Guid integrationEmployeeId,
        long ticketId,
        ResolutionOutcome outcome,
        string reason,
        string detail,
        Action<DateTime>? beforeCommit = null,
        CancellationToken cancellationToken = default,
        Guid? closedByEmployeeId = null) =>
        CloseBySystemAsync(
            integrationEmployeeId, ticketId, outcome, reason, detail, "AutoCloseQueueingSystem", ClosureKinds.QueueingSystem,
            ticket => ticket.CloseByExternalSystem(outcome), beforeCommit, cancellationToken, closedByEmployeeId);

    /// <summary>
    /// Closed tickets have no owner. The domain already cleared <see cref="Ticket.CurrentOwnerEmployeeId"/>; this ends the active
    /// <see cref="TicketAssignment"/> row (superseded, never deleted or edited - the history stays) and records WHO owned the ticket in the audit trail,
    /// in the same transaction as the closure. A ticket that had no owner writes no audit entry.
    /// </summary>
    private async Task ReleaseAssignmentOnClosureAsync(
        Ticket ticket, Guid? previousOwnerEmployeeId, Guid actorEmployeeId, Guid correlationId, CancellationToken cancellationToken)
    {
        if (ticketAssignmentRepository is not null)
        {
            (await ticketAssignmentRepository.GetCurrentAsync(ticket.TicketId, cancellationToken))?.MarkSuperseded(timeProvider.GetUtcNow().UtcDateTime);
        }

        if (previousOwnerEmployeeId is { } previousOwner)
        {
            await auditWriter.WriteAsync(
                actorEmployeeId, AssignmentClearedOnClosureAuditAction, "Ticket", ticket.TicketId.ToString(),
                beforeValue: $"CurrentOwnerEmployeeId={previousOwner}", afterValue: "CurrentOwnerEmployeeId=NULL", correlationId, cancellationToken);
        }
    }

    /// <summary>The employee on the most recent assignment row of the ticket - who owned it last - or null when it never had an owner.</summary>
    private async Task<Guid?> LastAssignedEmployeeAsync(long ticketId, CancellationToken cancellationToken)
    {
        if (ticketAssignmentRepository is null)
        {
            return null;
        }

        return (await ticketAssignmentRepository.ListByTicketIdAsync(ticketId, cancellationToken))
            .OrderByDescending(a => a.TicketAssignmentId).ThenByDescending(a => a.AssignedAtUtc)
            .Select(a => (Guid?)a.AssignedEmployeeId)
            .FirstOrDefault();
    }

    /// <summary>Audit action written when a closure clears the owner; its before-value preserves the previous owner.</summary>
    public const string AssignmentClearedOnClosureAuditAction = "ClearAssignmentOnClosure";

    private async Task<TicketMutationResult> CloseBySystemAsync(
        Guid integrationEmployeeId,
        long ticketId,
        ResolutionOutcome outcome,
        string reason,
        string detail,
        string auditAction,
        string closureKind,
        Func<Ticket, TicketStatus> close,
        Action<DateTime>? beforeCommit,
        CancellationToken cancellationToken,
        Guid? closedByEmployeeId = null,
        Func<CancellationToken, Task<bool>>? confirmStillEligible = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var ticket = await ticketRepository.GetByIdAsync(ticketId, cancellationToken);
        if (ticket is null)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotFound);
        }

        // Every system closure (document delivery, AI completion, AI-only timeout, external system) goes through here: a mirrored queue ticket is closed only while the
        // Queueing System integration is applying its own event (the guard is open inside an IntegrationEventScope), never by a job or another integration.
        if (TigerCS.Application.Modules.QueueingIntegration.QueueManagedTicketGuard.Blocks(ticket, queueingOptions))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.QueueManagedTicket);
        }

        if (ticket.TicketStatus == TicketStatus.Closed)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        reason = reason.Length <= ReopenReasonMaxLength ? reason : reason[..ReopenReasonMaxLength];
        var note = reason;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        TicketStatus oldStatus;
        var ownerBeforeClosure = ticket.CurrentOwnerEmployeeId;
        try
        {
            oldStatus = close(ticket);
        }
        catch (TicketClosedException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.TicketClosed);
        }
        catch (TicketNotEligibleForResolutionException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.NotEligibleForResolution);
        }

        if (oldStatus is TicketStatus.PendingCustomer)
        {
            var openPending = await pendingRecordRepository.GetOpenAsync(ticketId, cancellationToken);
            openPending?.Resume(integrationEmployeeId, now);
        }

        await ticketResolutionRepository.AddAsync(
            new TicketResolution(ticketId, outcome, reason, reasonCode: null, duplicateOfTicketId: null, closedByEmployeeId ?? integrationEmployeeId, now),
            cancellationToken);

        var correlationId = Guid.NewGuid();

        // A closure the external system attributes to an identifiable employee keeps that employee as the actor (never the integration account);
        // without one it stays a system action.
        await SyncSlaPauseAsync(ticket, now, actorEmployeeId: null, correlationId, cancellationToken);
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)oldStatus, (byte)TicketStatus.Resolved,
                actorEmployeeId: closedByEmployeeId, actorIsSystem: closedByEmployeeId is null, note, correlationId, now),
            cancellationToken);
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.ResolutionOutcome, oldValue: null, (byte)outcome,
                actorEmployeeId: closedByEmployeeId, actorIsSystem: closedByEmployeeId is null, note, correlationId, now),
            cancellationToken);
        await statusHistoryRepository.AddAsync(
            new TicketStatusHistory(
                ticketId, TicketStatusDimension.TicketStatus, (byte)TicketStatus.Resolved, (byte)TicketStatus.Closed,
                actorEmployeeId: closedByEmployeeId, actorIsSystem: closedByEmployeeId is null, note, correlationId, now),
            cancellationToken);

        // A queue closure is counted under whoever held the ticket at this moment (closure releases the owner just below).
        if (auditAction == TicketClosureAuditActions.ClosedByQueueingSystem && ownerBeforeClosure is { } servedBy)
        {
            detail = $"{detail};{TicketClosureAuditActions.ServedByKey}{servedBy}";
        }

        await auditWriter.WriteAsync(
            closedByEmployeeId ?? integrationEmployeeId, auditAction, "Ticket", ticketId.ToString(),
            beforeValue: oldStatus.ToString(),
            afterValue: $"{TicketStatus.Closed};ResolutionOutcome={outcome};Reason={reason};{detail};ClosedByEmployeeId={closedByEmployeeId?.ToString() ?? "(none)"};AtUtc={now:O}",
            correlationId, cancellationToken);
        await ReleaseAssignmentOnClosureAsync(ticket, ownerBeforeClosure, integrationEmployeeId, correlationId, cancellationToken);

        if (outcome == ResolutionOutcome.Resolved)
        {
            // Deliberately no TicketResolved event: this closure goes from working straight to Closed in one write, and the single
            // Closed email carries the outcome ("Resolved"). Two emails seconds apart for one action would only confuse the customer.

            // The ticket is already Closed in memory here, so the processor used to answer TicketClosed and the Resolution SLA of a
            // system-closed Resolved ticket was never settled (it stayed Running). Settle the Resolution clock - and only that one - now.
            await breachProcessor.ProcessDeadlineAsync(
                ticket, SlaDeadlineType.Resolution, now, correlationId, cancellationToken,
                resolutionAchievedAtUtc: now, settlingClosure: true);
        }

        // Every system closure tells the customer once, through the single Closed email; the closure kind lets it explain why.
        await EnqueueLifecycleEventAsync(
            OutboxEventTypes.TicketClosed, OutboxEventTypes.TicketClosedVersion,
            ticket, integrationEmployeeId, correlationId, now, cancellationToken, closureKind);

        // Last look before the commit: evidence that arrived since the caller decided rolls the whole closure back.
        if (confirmStillEligible is not null && !await confirmStillEligible(cancellationToken))
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        beforeCommit?.Invoke(now);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is TicketConcurrentlyModifiedException or DuplicateWriteException)
        {
            return TicketMutationResult.Failure(TicketMutationOutcome.ConcurrencyConflict);
        }

        await transaction.CommitAsync(cancellationToken);
        return TicketMutationResult.Success(TicketQueryAppService.ToDetailDto(ticket));
    }

    /// <summary>
    /// Records a customer-facing lifecycle event in the transactional Outbox
    /// (ADR-0013) — the same mechanism <c>TicketCreationAppService</c> uses
    /// for <c>TicketCreated</c>. Added to the caller's unit of work, so the
    /// event commits with the state change or not at all: a rolled-back
    /// resolve/close/reopen leaves no event behind, and nothing is sent
    /// from inside the request (NFR-REL-01). The customer email itself is
    /// rendered and delivered later by the Outbox dispatcher, so an SMTP
    /// failure can never fail this operation.
    /// </summary>
    private Task EnqueueLifecycleEventAsync(
        string eventType,
        int eventVersion,
        Ticket ticket,
        Guid callerEmployeeId,
        Guid correlationId,
        DateTime nowUtc,
        CancellationToken cancellationToken,
        string? closureKind = null) =>
        _notificationEvents.QueueLifecycleAsync(eventType, eventVersion, ticket, callerEmployeeId, correlationId, nowUtc, cancellationToken, closureKind);

    private async Task<WorkflowCapabilities?> ResolveCapabilitiesAsync(Ticket ticket, CancellationToken cancellationToken)
    {
        if (ticket.RequestTypeId is not { } requestTypeId)
        {
            return null;
        }

        var requestType = await requestTypeRepository.GetByIdAsync(requestTypeId, cancellationToken);
        if (requestType is null)
        {
            return null;
        }

        // The ticket's PINNED version is authoritative (Administration /
        // Workflow Designer phase): publishing a newer version never changes
        // what an existing ticket may do. A legacy ticket that carries a
        // request type but no pinned version (classified before versioning,
        // and not backfilled) falls back to the workflow's currently
        // Published version — the same resolution it always had.
        var template = ticket.WorkflowTemplateId is { } pinnedVersionId
            ? await workflowTemplateRepository.GetByIdAsync(pinnedVersionId, cancellationToken)
            : await workflowTemplateRepository.GetPublishedAsync(requestType.WorkflowId, cancellationToken);
        return template is null ? null : WorkflowCapabilities.Resolve(template, requestType);
    }

    private Task<bool> IsCurrentOwnerOrDepartmentAuthorityAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, Ticket ticket, CancellationToken cancellationToken) =>
        AuthorizationGate.EvaluateAsync(callerRoles, async () =>
        {
            if (Roles.IsReadOnlyCaller(callerRoles))
            {
                return false;
            }

            if (ticket.CurrentOwnerEmployeeId == callerEmployeeId)
            {
                return true;
            }

            if (callerRoles.Any(TicketRoleSets.CrossDepartmentSupervisory.Contains))
            {
                return true;
            }

            return callerRoles.Contains(Roles.DepartmentHead)
                && await userDepartmentAssignmentRepository.ExistsAsync(callerEmployeeId, ticket.CurrentDepartmentId, cancellationToken);
        });

    /// <summary>ISSUE-022: Resolve is Department Employee/Head only. A Department Employee must be the ticket's current owner (the one who actually worked it); a Department Head may resolve any ticket in a department they belong to. Both are permission rules, so both run under the ADR-0024 override — the ticket's own eligibility for resolution (<see cref="Ticket.Resolve"/>) is separate, and is not.</summary>
    private Task<bool> IsResolveAuthorizedAsync(
        Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, Ticket ticket, bool granted, CancellationToken cancellationToken) =>
        AuthorizationGate.EvaluateAsync(callerRoles, async () =>
        {
            // The current assignee may always resolve, regardless of role or department.
            if (IsCurrentOwner(callerEmployeeId, callerRoles, ticket))
            {
                return true;
            }

            // A CS Agent Genesys reported as handling this ticket's interaction, while nobody else owns it (TicketOwnershipRules).
            if (await TicketOwnershipRules.IsActingInteractionHandlerAsync(
                    handlerRepository, userDepartmentAssignmentRepository, callerEmployeeId, callerRoles, ticket, cancellationToken, ticketAssignmentRepository))
            {
                return true;
            }

            var hasResolveRole = callerRoles.Any(TicketRoleSets.Resolve.Contains);
            if (!hasResolveRole && !granted)
            {
                return false;
            }

            // A Tickets.Resolve grant replaces only the role requirement. Someone who got it by grant (no Resolve role) is scoped
            // like a Department Head: they must belong to the ticket's current department, and - if a CS Agent - be able to modify the ticket.
            if (callerRoles.Contains(Roles.DepartmentHead) || (!hasResolveRole && granted))
            {
                return !Roles.IsReadOnlyCaller(callerRoles)
                    && await userDepartmentAssignmentRepository.ExistsAsync(callerEmployeeId, ticket.CurrentDepartmentId, cancellationToken)
                    && await TicketVisibilityRule.PassesAgentScopeAsync(
                        userDepartmentAssignmentRepository, handlerRepository, callerEmployeeId, callerRoles, ticket, serviceIdentities, cancellationToken);
            }

            return ticket.CurrentOwnerEmployeeId == callerEmployeeId;
        });

    /// <summary>The user the ticket is currently assigned to — the rule behind owner-based Resolve/Close. Read-only roles never qualify.</summary>
    private static bool IsCurrentOwner(Guid callerEmployeeId, IReadOnlyCollection<string> callerRoles, Ticket ticket) =>
        !Roles.IsReadOnlyCaller(callerRoles) && ticket.CurrentOwnerEmployeeId == callerEmployeeId;
}
