using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.GenesysIntegration.Services;
using TigerCS.Application.Modules.Ticketing.Abstractions;

namespace TigerCS.Infrastructure.BackgroundJobs;

/// <summary>One open AI voice ticket whose call ended and that still needs a person, as the recovery sees it.</summary>
/// <param name="Class">The reconciler's classification (<c>NoAnswerConcluded</c> = would be routed; anything else says why it would be left alone).</param>
/// <param name="Backlog">The call ended longer ago than the look-back: a stuck ticket from before the Call Center-first rule, not a new call.</param>
/// <param name="InCollections">The ticket currently sits in Collections.</param>
public sealed record VoiceFollowUpRecoveryItem(
    long TicketId, string TicketNumber, int CurrentDepartmentId, int OriginatingDepartmentId, DateTime? CallEndReceivedAtUtc,
    string Class, bool Backlog, bool InCollections, string Outcome, Guid? AssignedEmployeeId);

/// <summary>The result of a recovery preview or run. <see cref="DryRun"/> true means NOTHING was written.</summary>
public sealed record VoiceFollowUpRecoveryResult(bool DryRun, int Examined, int WouldRoute, int Routed, IReadOnlyList<VoiceFollowUpRecoveryItem> Items, string? Note = null);

/// <summary>
/// <b>Dry-run-first recovery</b> of open AI voice tickets whose conversation ended and that need human follow-up but are stuck (most importantly Collections tickets
/// that the previous Call Center exclusion left on the AI Agent). It reuses <see cref="VoiceCallReconciler"/> end to end - the same rules, the same Round Robin, the same
/// audit and history - so a recovered ticket is routed to the Call Center and dealt exactly as a new call would be:
/// <list type="bullet">
/// <item>no ticket is created and no ticket is duplicated;</item>
/// <item>the SLA periods, due dates, first-response and resolution fields, department of origin, assignment history and AI interaction history are untouched;</item>
/// <item>a ticket a person answered / owns / released, or that is not Open, is never touched; a second run changes nothing (idempotent, concurrency-safe per ticket);</item>
/// <item>the preview writes nothing; a live run needs an explicit, bounded list of ticket ids taken from a preview (no "recover everything" switch) and takes the same
/// single-flight lock as the recurring assignment jobs.</item>
/// </list>
/// </summary>
public sealed class VoiceFollowUpRecoveryService(
    IServiceScopeFactory scopeFactory, IOptionsMonitor<VoiceCallReconciliationOptions> options, ICallCenterReconciliationRunLock runLock,
    ILogger<VoiceFollowUpRecoveryService> logger)
{
    /// <summary>The most tickets a single call examines or writes.</summary>
    public const int MaxTickets = 200;

    private VoiceCallReconciliationOptions RecoveryOptions(bool dryRun)
    {
        var current = options.CurrentValue;
        return new VoiceCallReconciliationOptions
        {
            Enabled = true,
            DryRun = dryRun,
            NoAnswerWindowSeconds = current.NoAnswerWindowSeconds,
            LookbackHours = current.LookbackHours,
            IntervalSeconds = current.IntervalSeconds,
            BatchSize = current.BatchSize,
            MaxActionsPerRun = MaxTickets,
            CollectionsBacklogRecoveryEnabled = true,   // this IS the approved path
        };
    }

    /// <summary>Lists the stuck tickets and what recovery would do with each. Writes nothing.</summary>
    public async Task<VoiceFollowUpRecoveryResult> PreviewAsync(CancellationToken cancellationToken = default)
    {
        var settings = RecoveryOptions(dryRun: true);
        var items = new List<VoiceFollowUpRecoveryItem>();
        long after = 0;
        var pageSize = Math.Clamp(settings.BatchSize, 1, 1000);
        var now = DateTime.UtcNow;

        for (var page = 0; page < 20 && items.Count < MaxTickets; page++)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var reconciler = scope.ServiceProvider.GetRequiredService<VoiceCallReconciler>();
            var batch = await reconciler.ListAsync(after, settings, cancellationToken);
            if (batch.Count == 0)
            {
                break;
            }

            foreach (var (evidence, classification) in batch)
            {
                after = Math.Max(after, evidence.TicketId);
                if (classification.Action != VoiceReconcileAction.ConcludeNoAnswer)
                {
                    continue;
                }

                var result = await reconciler.TryReconcileAsync(evidence.TicketId, settings, dryRun: true, cancellationToken);
                items.Add(new VoiceFollowUpRecoveryItem(
                    evidence.TicketId, evidence.TicketNumber, evidence.CurrentDepartmentId, evidence.OriginatingDepartmentId, evidence.VoiceEndReceivedAtUtc,
                    classification.Class.ToString(), Backlog: evidence.VoiceEndReceivedAtUtc is { } end && end < now - settings.Lookback,
                    InCollections: await reconciler.IsCollectionsDepartmentAsync(evidence.CurrentDepartmentId, cancellationToken), result.Outcome.ToString(), AssignedEmployeeId: null));
                if (items.Count >= MaxTickets)
                {
                    break;
                }
            }

            if (batch.Count < pageSize)
            {
                break;
            }
        }

        return new VoiceFollowUpRecoveryResult(
            DryRun: true, items.Count, items.Count(i => i.Outcome == nameof(VoiceReconcileOutcome.WouldAct)), Routed: 0, items,
            "Preview only - nothing was written. A live run needs this list's ticket ids and dryRun=false.");
    }

    /// <summary>
    /// Recovers exactly the named tickets (each is re-evaluated at write time; one that is no longer eligible is skipped). <paramref name="dryRun"/> true writes nothing.
    /// </summary>
    public async Task<VoiceFollowUpRecoveryResult> RecoverAsync(IReadOnlyCollection<long> ticketIds, bool dryRun, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticketIds);
        var ids = ticketIds.Where(id => id > 0).Distinct().Take(MaxTickets + 1).ToList();
        if (ids.Count == 0 || ids.Count > MaxTickets)
        {
            return new VoiceFollowUpRecoveryResult(dryRun, 0, 0, 0, [], $"Name between 1 and {MaxTickets} ticket ids (taken from the preview).");
        }

        var settings = RecoveryOptions(dryRun);
        IAsyncDisposable? handle = null;
        if (!dryRun)
        {
            handle = await runLock.TryAcquireAsync(cancellationToken);
            if (handle is null)
            {
                return new VoiceFollowUpRecoveryResult(dryRun, 0, 0, 0, [], "Another assignment run is in progress; nothing was written. Try again shortly.");
            }
        }

        await using var _ = handle;
        var items = new List<VoiceFollowUpRecoveryItem>();
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<VoiceCallReconciler>().TryReconcileAsync(id, settings, dryRun, cancellationToken);
                items.Add(new VoiceFollowUpRecoveryItem(id, string.Empty, 0, 0, null, result.Class.ToString(), false, false, result.Outcome.ToString(), result.AssignedEmployeeId));
                if (!dryRun && result.Outcome is VoiceReconcileOutcome.AssignedRoundRobin or VoiceReconcileOutcome.LeftUnassignedForFollowUp)
                {
                    logger.LogInformation("Voice follow-up recovery: ticket #{TicketId} routed to the Call Center ({Outcome}).", id, result.Outcome);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Voice follow-up recovery FAILED for ticket #{TicketId}; nothing was kept for it. Re-run is safe.", id);
                items.Add(new VoiceFollowUpRecoveryItem(id, string.Empty, 0, 0, null, "Failed", false, false, "Failed", null));
            }
        }

        var routed = items.Count(i => i.Outcome is nameof(VoiceReconcileOutcome.AssignedRoundRobin) or nameof(VoiceReconcileOutcome.LeftUnassignedForFollowUp));
        return new VoiceFollowUpRecoveryResult(
            dryRun, items.Count, items.Count(i => i.Outcome == nameof(VoiceReconcileOutcome.WouldAct)), routed, items,
            dryRun ? "Dry run - nothing was written." : null);
    }
}
