using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TigerCS.Application.Modules.GenesysIntegration.Dto;
using TigerCS.Application.Modules.GenesysIntegration.Services;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.IdentityAndAccess.Fakes;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.BackgroundJobs;
using TigerCS.Tests.GenesysIntegration.Fakes;
using TigerCS.Tests.Ticketing.Fakes;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// AI-to-Human voice routing for COLLECTIONS tickets: the Call Center is the first human follow-up point for an unresolved AI voice conversation, whatever the
/// department the ticket was created in - and a Tower Collector is reached only after the Call Center transfers it. Ordinary Collections tower assignment, the
/// original department, SLA fields and the explicit <c>closedByAi</c> rule are untouched.
/// </summary>
public class VoiceCollectionsFollowUpTests
{
    private static readonly Guid ServiceAccount = Guid.NewGuid();

    private sealed class World
    {
        public required GenesysServiceFixture F { get; init; }
        public required Department Collections { get; init; }
        public required Department Cs { get; init; }
        public required (Guid Id, string GenesysId)[] Agents { get; init; }
        public required VoiceCallReconciler Reconciler { get; init; }
        public VoiceCallReconciliationOptions Options { get; } = new();
        public Ticket Ticket(long id) => F.Tickets.All.Single(t => t.TicketId == id);
    }

    private sealed record Call(long TicketId, string ConversationId);

    private static World NewWorld(int agents = 3)
    {
        var f = new GenesysServiceFixture(callCenterFirst: true, strictAccounts: true, assignOnAnswer: true, collections: true);
        var (cs, _) = f.SeedGenesysDepartment("Customer Service", "CS");
        var list = Enumerable.Range(1, agents)
            .Select(i => (Id: f.AddAgent($"g-agent-{i}", $"Agent {i}"), GenesysId: $"g-agent-{i}"))
            .OrderBy(a => a.Id).ToArray();
        var reconciler = new VoiceCallReconciler(
            new VoiceCallReconcilerTests.FixtureEvidence(f), f.Tickets, f.Interactions, f.AutoAssignment, f.AnsweringAgents, f.UnitOfWork, f.Audit, f.Clock);
        return new World { F = f, Collections = f.CollectionsDepartment!, Cs = cs, Agents = list, Reconciler = reconciler };
    }

    private static async Task<Call> CollectionsCallAsync(World w, string id, string? phone = "+971500000001", string? tower = null, string? unit = null, Department? department = null)
    {
        var r = await w.F.Ingestion.IngestAsync(ServiceAccount, new GenesysInquiryDto(
            id, GenesysChannel.Phone, CustomerPhone: phone, DepartmentId: (department ?? w.Collections).DepartmentId, TowerName: tower, UnitNumber: unit));
        Assert.Equal(GenesysIngestionOutcome.TicketCreated, r.Outcome);
        return new Call(r.Ticket!.TicketId, id);
    }

    private static Task<GenesysTicketUpdateResult> EndAsync(World w, Call c, string reason = "CustomerDisconnect") =>
        w.F.TicketUpdate.UpdateAsync(ServiceAccount, c.TicketId,
            new GenesysTicketUpdateDto(c.ConversationId, Ended: new GenesysConversationEndUpdateDto(DateTime.UtcNow.AddSeconds(-1), reason)));

    private static Task<GenesysTicketUpdateResult> ConnectAsync(World w, Call c, string genesysId) =>
        w.F.TicketUpdate.UpdateAsync(ServiceAccount, c.TicketId,
            new GenesysTicketUpdateDto(c.ConversationId, Routing: new GenesysRoutingUpdateDto(AgentId: genesysId, ConnectedAtUtc: DateTime.UtcNow.AddSeconds(-5))));

    private static Task<VoiceReconcileResult> RunAsync(World w, Call c, bool dryRun = false) => w.Reconciler.TryReconcileAsync(c.TicketId, w.Options, dryRun);

    private static void PassTheWindow(World w) => w.F.Clock.Advance(w.Options.NoAnswerWindow + TimeSpan.FromSeconds(5));

    // ---- the rule ----------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("+971500000001", null, null)]          // registered-looking customer, tower and unit not captured
    [InlineData("+971500000001", "Tower 1", "1001")]    // known tower and unit
    [InlineData(null, null, null)]                      // unregistered / unknown caller
    [InlineData(null, "Unknown Tower", "9999")]         // unknown tower
    public async Task UnresolvedCollectionsVoiceCall_GoesToTheCallCenterFirst_ByRoundRobin_WhateverIsKnownAboutTheCustomerProjectUnitOrTower(string? phone, string? tower, string? unit)
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, $"c-{phone}-{tower}", phone, tower, unit);
        var originating = w.Ticket(call.TicketId).OriginatingDepartmentId;
        Assert.Equal(w.Collections.DepartmentId, originating);
        await EndAsync(w, call);
        PassTheWindow(w);

        var result = await RunAsync(w, call);

        Assert.Equal(VoiceReconcileOutcome.AssignedRoundRobin, result.Outcome);
        var t = w.Ticket(call.TicketId);
        Assert.Equal(w.F.CallCenter!.DepartmentId, t.CurrentDepartmentId);                    // Call Center first, never a Tower Collector
        Assert.Equal(w.Agents[0].Id, t.CurrentOwnerEmployeeId);                               // existing Round Robin
        Assert.Null(t.AiAgentOwnerEmployeeId);
        Assert.Equal(originating, t.OriginatingDepartmentId);                                 // routing history: the department of origin is kept
        Assert.Contains("-COL-", t.TicketNumber);
        Assert.True(w.F.InteractionFor(call.ConversationId)!.RequiresHumanFollowUp);
        Assert.Null(t.FirstHumanResponseAtUtc);                                               // an assignment is not a human response
        Assert.Single(w.F.TicketAssignments.Added, a => a.TicketId == call.TicketId);
        Assert.Single(w.F.Audit.Entries, e => e.Action == GenesysAuditActions.VoiceNoAnswerConcluded && e.EntityId == call.TicketId.ToString());
    }

    [Fact]
    public async Task ProcessingTheSameCollectionsTicketTwice_IsIdempotent_NoSecondAssignmentOrTicket()
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, "c-idem");
        await EndAsync(w, call);
        PassTheWindow(w);
        await RunAsync(w, call);
        var tickets = w.F.Tickets.All.Count;
        var audits = w.F.Audit.Entries.Count;

        var again = await RunAsync(w, call);

        Assert.Equal(VoiceReconcileOutcome.Skipped, again.Outcome);
        Assert.Equal(tickets, w.F.Tickets.All.Count);
        Assert.Equal(audits, w.F.Audit.Entries.Count);
        Assert.Single(w.F.TicketAssignments.Added, a => a.TicketId == call.TicketId);
    }

    [Fact]
    public async Task EndedAloneNeverClosesOrRoutesACollectionsTicket_InsideTheWindow()
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, "c-end-only");
        await EndAsync(w, call);

        var t = w.Ticket(call.TicketId);
        Assert.NotEqual(TicketStatus.Closed, t.TicketStatus);
        Assert.Equal(w.Collections.DepartmentId, t.CurrentDepartmentId);                      // nothing moves before the no-answer window
        Assert.NotNull(t.AiAgentOwnerEmployeeId);
    }

    [Theory]
    [InlineData("CustomerDisconnect")]
    [InlineData("AiFailure")]
    [InlineData("VirtualAgentDisconnect")]
    public async Task EveryEndReason_WithoutResolution_IsFollowedUpByTheCallCenter(string reason)
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, $"c-{reason}");
        await EndAsync(w, call, reason);
        PassTheWindow(w);

        Assert.Equal(VoiceReconcileOutcome.AssignedRoundRobin, (await RunAsync(w, call)).Outcome);
        Assert.Equal(w.F.CallCenter!.DepartmentId, w.Ticket(call.TicketId).CurrentDepartmentId);
    }

    [Fact]
    public async Task NoEligibleCallCenterAgent_QueuesTheCollectionsTicketInTheCallCenter_NotWithATowerCollector_AndRetriesWithoutWriting()
    {
        var w = NewWorld(agents: 0);
        var call = await CollectionsCallAsync(w, "c-nobody");
        await EndAsync(w, call);
        PassTheWindow(w);

        var first = await RunAsync(w, call);

        Assert.Equal(VoiceReconcileOutcome.LeftUnassignedForFollowUp, first.Outcome);
        var t = w.Ticket(call.TicketId);
        Assert.Equal(w.F.CallCenter!.DepartmentId, t.CurrentDepartmentId);                    // the Call Center queue
        Assert.Null(t.CurrentOwnerEmployeeId);
        Assert.True(w.F.InteractionFor(call.ConversationId)!.RequiresHumanFollowUp);
        var writes = w.F.Audit.Entries.Count;
        Assert.Equal(VoiceReconcileOutcome.QueuedNoEligibleAgent, (await RunAsync(w, call)).Outcome);
        Assert.Equal(writes, w.F.Audit.Entries.Count);

        var hire = w.F.AddAgent("g-late", "Late");
        Assert.Equal(VoiceReconcileOutcome.AssignedRoundRobin, (await RunAsync(w, call)).Outcome);
        Assert.Equal(hire, w.Ticket(call.TicketId).CurrentOwnerEmployeeId);
    }

    [Fact]
    public async Task ALateGenesysHumanConnection_PreservesTheAnsweringAgent_AndDatesTheFirstResponse_NoRoundRobin()
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, "c-late-answer");
        await EndAsync(w, call);
        w.F.Clock.Advance(TimeSpan.FromSeconds(100));

        await ConnectAsync(w, call, w.Agents[2].GenesysId);
        PassTheWindow(w);
        var result = await RunAsync(w, call);

        Assert.Equal(VoiceReconcileOutcome.Skipped, result.Outcome);
        Assert.Equal(w.Agents[2].Id, w.Ticket(call.TicketId).CurrentOwnerEmployeeId);
        Assert.All(w.F.Rotation.Rows.Values, r => Assert.Null(r.LastAssignedEmployeeId));
    }

    [Fact]
    public async Task ALateConnectionAfterTheCallWasRouted_DoesNotRestartTheSlaClock_OrDuplicateTheTicket()
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, "c-routed-then-connect");
        var created = w.Ticket(call.TicketId).CreatedAtUtc;
        await EndAsync(w, call);
        PassTheWindow(w);
        await RunAsync(w, call);
        var tickets = w.F.Tickets.All.Count;

        await ConnectAsync(w, call, w.Agents[1].GenesysId);

        var t = w.Ticket(call.TicketId);
        Assert.Equal(created, t.CreatedAtUtc);
        Assert.NotNull(t.FirstHumanResponseAtUtc);                                              // the human's connect time, not the routing time
        Assert.Equal(tickets, w.F.Tickets.All.Count);
    }

    [Fact]
    public async Task SuccessfulAiClosure_OfACollectionsTicket_ClosesItWithoutTheCallCenter()
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, "c-ai-closes");
        await EndAsync(w, call);
        w.F.Clock.Advance(TimeSpan.FromSeconds(60));

        var closed = await w.F.TicketUpdate.UpdateAsync(ServiceAccount, call.TicketId, new GenesysTicketUpdateDto(call.ConversationId, ClosedByAi: true));
        PassTheWindow(w);
        var result = await RunAsync(w, call);

        Assert.True(closed.ClosedByAi);
        Assert.Equal(VoiceReconcileOutcome.Skipped, result.Outcome);
        Assert.Equal(TicketStatus.Closed, w.Ticket(call.TicketId).TicketStatus);
        Assert.DoesNotContain(w.F.TicketAssignments.Added, a => a.TicketId == call.TicketId);
    }

    [Fact]
    public async Task ClosedByAi_IsRefusedOnceTheCollectionsTicketNeedsAPerson()
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, "c-too-late");
        await EndAsync(w, call);
        PassTheWindow(w);
        await RunAsync(w, call);

        var late = await w.F.TicketUpdate.UpdateAsync(ServiceAccount, call.TicketId, new GenesysTicketUpdateDto(call.ConversationId, ClosedByAi: true));

        Assert.False(late.ClosedByAi);
        Assert.NotEqual(TicketStatus.Closed, w.Ticket(call.TicketId).TicketStatus);
    }

    [Fact]
    public async Task NonCollectionsVoiceBehaviour_IsUnchanged()
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, "c-cs", department: w.Cs);
        await EndAsync(w, call);
        PassTheWindow(w);

        Assert.Equal(VoiceReconcileOutcome.AssignedRoundRobin, (await RunAsync(w, call)).Outcome);
        Assert.Equal(w.F.CallCenter!.DepartmentId, w.Ticket(call.TicketId).CurrentDepartmentId);
        Assert.Equal(w.Cs.DepartmentId, w.Ticket(call.TicketId).OriginatingDepartmentId);
    }

    [Fact]
    public async Task DryRun_WritesNothing_ForACollectionsTicket()
    {
        var w = NewWorld();
        var call = await CollectionsCallAsync(w, "c-dry");
        await EndAsync(w, call);
        PassTheWindow(w);
        var audits = w.F.Audit.Entries.Count;

        var result = await RunAsync(w, call, dryRun: true);

        Assert.Equal(VoiceReconcileOutcome.WouldAct, result.Outcome);
        Assert.Equal(audits, w.F.Audit.Entries.Count);
        Assert.Equal(w.Collections.DepartmentId, w.Ticket(call.TicketId).CurrentDepartmentId);
        Assert.Null(w.Ticket(call.TicketId).CurrentOwnerEmployeeId);
    }

    // ---- existing stuck tickets ---------------------------------------------------------------------------------------------------

    /// <summary>A Collections ticket stuck from before the fix: call ended, flagged for follow-up, still with the AI Agent in Collections, days old.</summary>
    private static async Task<Call> StuckCollectionsTicketAsync(World w, string id)
    {
        var call = await CollectionsCallAsync(w, id);
        await EndAsync(w, call);
        w.F.InteractionFor(id)!.MarkRequiresHumanFollowUp();
        w.F.Clock.Advance(TimeSpan.FromDays(3));
        return call;
    }

    [Fact]
    public async Task OldStuckCollectionsTicket_IsHeldByTheRecurringJob_UntilBacklogRecoveryIsApproved()
    {
        var w = NewWorld();
        var call = await StuckCollectionsTicketAsync(w, "c-stuck");

        var held = await RunAsync(w, call);

        Assert.Equal(VoiceReconcileClass.CollectionsBacklogAwaitingApproval, held.Class);
        Assert.Equal(w.Collections.DepartmentId, w.Ticket(call.TicketId).CurrentDepartmentId);   // production data is not touched without approval
        Assert.DoesNotContain(w.F.TicketAssignments.Added, a => a.TicketId == call.TicketId);

        w.Options.CollectionsBacklogRecoveryEnabled = true;
        Assert.Equal(VoiceReconcileOutcome.AssignedRoundRobin, (await RunAsync(w, call)).Outcome);
    }

    private static (VoiceFollowUpRecoveryService Service, ServiceProvider Provider) Recovery(World w)
    {
        var services = new ServiceCollection();
        services.AddSingleton(w.Reconciler);
        services.AddSingleton<ICallCenterReconciliationRunLock, FreeLock>();
        var provider = services.BuildServiceProvider();
        var service = new VoiceFollowUpRecoveryService(
            provider.GetRequiredService<IServiceScopeFactory>(), new FixedOptions(w.Options), provider.GetRequiredService<ICallCenterReconciliationRunLock>(),
            NullLogger<VoiceFollowUpRecoveryService>.Instance);
        return (service, provider);
    }

    private sealed class FreeLock : ICallCenterReconciliationRunLock
    {
        public Task<IAsyncDisposable?> TryAcquireAsync(CancellationToken cancellationToken = default) => Task.FromResult<IAsyncDisposable?>(new Handle());
        private sealed class Handle : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    }

    private sealed class FixedOptions(VoiceCallReconciliationOptions value) : IOptionsMonitor<VoiceCallReconciliationOptions>
    {
        public VoiceCallReconciliationOptions CurrentValue => value;
        public VoiceCallReconciliationOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<VoiceCallReconciliationOptions, string?> listener) => null;
    }

    [Fact]
    public async Task Recovery_DryRunWritesNothing_LiveRunRoutesTheNamedTicketsToTheCallCenter_AndASecondRunIsIdempotent()
    {
        var w = NewWorld();
        var stuck = await StuckCollectionsTicketAsync(w, "c-rec-1");
        var (service, provider) = Recovery(w);
        await using var _ = provider;
        var audits = w.F.Audit.Entries.Count;
        var tickets = w.F.Tickets.All.Count;

        var dry = await service.RecoverAsync([stuck.TicketId], dryRun: true);
        Assert.True(dry.DryRun);
        Assert.Equal(1, dry.WouldRoute);
        Assert.Equal(audits, w.F.Audit.Entries.Count);
        Assert.Equal(w.Collections.DepartmentId, w.Ticket(stuck.TicketId).CurrentDepartmentId);

        var live = await service.RecoverAsync([stuck.TicketId, stuck.TicketId], dryRun: false);
        Assert.Equal(1, live.Routed);
        var t = w.Ticket(stuck.TicketId);
        Assert.Equal(w.F.CallCenter!.DepartmentId, t.CurrentDepartmentId);
        Assert.Equal(w.Agents[0].Id, t.CurrentOwnerEmployeeId);
        Assert.Equal(w.Collections.DepartmentId, t.OriginatingDepartmentId);
        Assert.Equal(tickets, w.F.Tickets.All.Count);                                           // no duplicate ticket

        var again = await service.RecoverAsync([stuck.TicketId], dryRun: false);
        Assert.Equal(0, again.Routed);
        Assert.Single(w.F.TicketAssignments.Added, a => a.TicketId == stuck.TicketId);
    }

    [Fact]
    public async Task Recovery_RefusesAnEmptyOrOversizedList_AndNeverTouchesATicketAPersonAnswered()
    {
        var w = NewWorld();
        var answered = await StuckCollectionsTicketAsync(w, "c-rec-answered");
        await ConnectAsync(w, answered, w.Agents[1].GenesysId);
        var (service, provider) = Recovery(w);
        await using var _ = provider;

        var none = await service.RecoverAsync([], dryRun: false);
        Assert.Equal(0, none.Examined);
        var tooMany = await service.RecoverAsync(Enumerable.Range(1, VoiceFollowUpRecoveryService.MaxTickets + 1).Select(i => (long)i).ToList(), dryRun: false);
        Assert.Equal(0, tooMany.Examined);

        var result = await service.RecoverAsync([answered.TicketId], dryRun: false);
        Assert.Equal(0, result.Routed);
        Assert.Equal(w.Agents[1].Id, w.Ticket(answered.TicketId).CurrentOwnerEmployeeId);     // the human who answered keeps the ticket
    }

    // ---- pending human assignment (display) ------------------------------------------------------------------------------------------

    private static TicketQueryAppService Query(World w) =>
        new(w.F.Tickets, w.F.DepartmentAssignments, w.F.Resolutions, w.F.StatusHistory, TigerCS.Application.Modules.Ticketing.Services.ReopenPolicy.Default, TimeProvider.System,
            handlerRepository: FakeTicketInteractionHandlerRepository.Permissive(), ticketAssignmentRepository: w.F.TicketAssignments,
            unassignedWorkRepository: new VoiceCallReconcilerTests.FixtureEvidence(w.F));

    private static async Task<TicketDetailDto> DetailAsync(World w, Call c)
    {
        var result = await Query(w).GetDetailAsync(Guid.NewGuid(), [Roles.CsManager], c.TicketId);
        Assert.Equal(TicketQueryOutcome.Success, result.Outcome);
        return result.Response!;
    }

    [Fact]
    public async Task WithNoEligibleCallCenterAgent_TheTicketShowsPendingHumanAssignment_NotActiveAi_AndTheAiHistoryIsKept()
    {
        var w = NewWorld(agents: 0);
        var call = await CollectionsCallAsync(w, "c-pending");
        var duringCall = await DetailAsync(w, call);
        Assert.True(duringCall.IsAiVirtualAgent);                                               // a live call really is the virtual agent's
        Assert.False(duringCall.IsPendingHumanAssignment);

        await EndAsync(w, call);
        PassTheWindow(w);
        Assert.Equal(VoiceReconcileOutcome.LeftUnassignedForFollowUp, (await RunAsync(w, call)).Outcome);

        var detail = await DetailAsync(w, call);
        Assert.True(detail.IsPendingHumanAssignment);
        Assert.False(detail.IsAiVirtualAgent);                                                  // never misleading active-AI ownership
        Assert.Null(detail.CurrentOwnerEmployeeId);
        Assert.Equal(w.F.CallCenter!.DepartmentId, detail.CurrentDepartmentId);                // in the Call Center queue
        Assert.NotNull(w.Ticket(call.TicketId).AiAgentOwnerEmployeeId);                         // AI history preserved
        Assert.True(w.F.InteractionFor(call.ConversationId)!.RequiresHumanFollowUp);

        var hire = w.F.AddAgent("g-hire", "Hire");                                              // once a person owns it, the flag clears
        await RunAsync(w, call);
        var owned = await DetailAsync(w, call);
        Assert.False(owned.IsPendingHumanAssignment);
        Assert.Equal(hire, owned.CurrentOwnerEmployeeId);
    }

    // ---- recovery reports only what actually happened ---------------------------------------------------------------------------------

    [Fact]
    public async Task Recovery_ReportsRoutedOnlyWhenRoutingWasWritten_AndDistinguishesAssignedQueuedUnchangedSkippedAndFailed()
    {
        var w = NewWorld(agents: 0);
        var queued = await StuckCollectionsTicketAsync(w, "c-r-queued");
        var skipped = await CollectionsCallAsync(w, "c-r-live");                                  // live call: not eligible
        var (service, provider) = Recovery(w);
        await using var _ = provider;

        var dry = await service.RecoverAsync([queued.TicketId, skipped.TicketId], dryRun: true);
        Assert.Equal(0, dry.Routed);                                                              // a dry run routes nothing, ever
        Assert.Equal(1, dry.WouldRoute);
        Assert.Contains(dry.Items, i => i.TicketId == skipped.TicketId && i.Result == nameof(VoiceFollowUpRecoveryKind.Skipped));

        var first = await service.RecoverAsync([queued.TicketId, skipped.TicketId, 987654], dryRun: false);
        Assert.Equal(1, first.Queued);                                                           // moved to the Call Center queue: nobody eligible yet
        Assert.Equal(0, first.Assigned);
        Assert.Equal(1, first.Routed);
        Assert.Equal(2, first.Skipped);                                                          // the live call and the unknown ticket id
        Assert.Equal(0, first.Failed);
        Assert.Equal(w.F.CallCenter!.DepartmentId, w.Ticket(queued.TicketId).CurrentDepartmentId);

        var second = await service.RecoverAsync([queued.TicketId], dryRun: false);               // nothing eligible, nothing written: NOT routed again
        Assert.Equal(0, second.Routed);
        Assert.Equal(1, second.Unchanged);

        w.F.AddAgent("g-recovery-hire", "Hire");
        var third = await service.RecoverAsync([queued.TicketId], dryRun: false);
        Assert.Equal(1, third.Assigned);
        Assert.Equal(1, third.Routed);
        Assert.Equal(0, third.Queued);
        Assert.Equal(VoiceFollowUpRecoveryKind.Assigned.ToString(), Assert.Single(third.Items).Result);

        var fourth = await service.RecoverAsync([queued.TicketId], dryRun: false);               // already handled: unchanged, not routed
        Assert.Equal(0, fourth.Routed);
        Assert.Equal(1, fourth.Skipped + fourth.Unchanged);
    }

    [Theory]
    [InlineData(VoiceReconcileOutcome.AssignedRoundRobin, VoiceFollowUpRecoveryKind.Assigned)]
    [InlineData(VoiceReconcileOutcome.AssignedToAnsweringAgent, VoiceFollowUpRecoveryKind.Assigned)]
    [InlineData(VoiceReconcileOutcome.AssignedToLastOfferedAgent, VoiceFollowUpRecoveryKind.Assigned)]
    [InlineData(VoiceReconcileOutcome.LeftUnassignedForFollowUp, VoiceFollowUpRecoveryKind.Queued)]
    [InlineData(VoiceReconcileOutcome.QueuedNoEligibleAgent, VoiceFollowUpRecoveryKind.Unchanged)]
    [InlineData(VoiceReconcileOutcome.FlaggedMappingPending, VoiceFollowUpRecoveryKind.Unchanged)]
    [InlineData(VoiceReconcileOutcome.Skipped, VoiceFollowUpRecoveryKind.Skipped)]
    [InlineData(VoiceReconcileOutcome.NoLongerApplicable, VoiceFollowUpRecoveryKind.Skipped)]
    [InlineData(VoiceReconcileOutcome.LostRace, VoiceFollowUpRecoveryKind.Skipped)]
    [InlineData(VoiceReconcileOutcome.WouldAct, VoiceFollowUpRecoveryKind.WouldRoute)]
    public void RecoveryKind_MapsEveryReconcilerOutcome(VoiceReconcileOutcome outcome, VoiceFollowUpRecoveryKind expected) =>
        Assert.Equal(expected, VoiceFollowUpRecoveryService.Classify(outcome));

    // ---- routing diagnostics --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AMaintenanceInquiryResolvedToCollections_WritesARoutingMismatchAudit_WithoutChangingTheRouting()
    {
        var w = NewWorld();
        w.F.Departments.AddDepartment("Maintenance", "MNT");

        var r = await w.F.Ingestion.IngestAsync(ServiceAccount, new GenesysInquiryDto(
            "c-mismatch", GenesysChannel.Phone, CustomerPhone: "+971500000009", DepartmentId: w.Collections.DepartmentId, Subject: "Phone call - Maintenance"));

        Assert.Equal(GenesysIngestionOutcome.TicketCreated, r.Outcome);
        Assert.Equal(w.Collections.DepartmentId, w.Ticket(r.Ticket!.TicketId).CurrentDepartmentId);   // diagnostic only
        Assert.Contains(w.F.Audit.Entries, e => e.Action == GenesysAuditActions.DepartmentRoutingMismatch);
    }
}
