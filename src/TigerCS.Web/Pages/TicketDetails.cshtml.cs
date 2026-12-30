using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.Administration.Dto;
using TigerCS.Application.Modules.ClassificationAndRouting.Dto;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.Notifications.Services;
using TigerCS.Application.Modules.SlaAndEscalation.Dto;
using TigerCS.Application.Modules.Ticketing.ActivityTimeline;
using TigerCS.Application.Modules.Ticketing.CustomerNames;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Web.Models;
using TigerCS.Web.Services;
using TigerCS.Web.Services.Api;
using TigerCS.Web.Services.Auth;

namespace TigerCS.Web.Pages;

/// <summary>
/// One entry in the Activity feed — built from real, separately-fetched
/// facts: the ticket's own CreatedAtUtc, its notes, its escalations and, since
/// the approved Reopen rule, its lifecycle history
/// (<c>GET /api/tickets/{id}/history</c>) and typed workflow events. Nothing
/// here is synthesized.
/// </summary>
/// <param name="Detail">A second line of already-resolved context (e.g. a reopen's department move and new SLA deadline). Never parsed by the view.</param>
/// <param name="Event">The Api timeline event this entry was built from, when it came from the Activity timeline (null for notes, escalations, approvals and the legacy fallback).</param>
public sealed record ActivityEntry(
    DateTime TimestampUtc, string Kind, string Actor, string Description, string? Note, bool IsHuman, string? Detail = null,
    TicketActivityEventDto? Event = null);

public sealed class TicketDetailsModel(
    TicketsApiClient ticketsApiClient,
    TicketSlaApiClient slaApiClient,
    UsersApiClient usersApiClient,
    TicketNameResolver nameResolver,
    CategoriesApiClient? categoriesApiClient = null,
    RequestTypesApiClient? requestTypesApiClient = null,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : PageModel
{
    public long TicketId { get; private set; }

    /// <summary>
    /// The Tickets view (tab, filters, page) the agent came from, as the
    /// Tickets page remembered it — Ticket Details is a child workspace of
    /// Tickets, and its breadcrumb and back links lead back to that exact
    /// list. Falls back to the bare Tickets workspace when nothing is
    /// remembered (a deep link, a fresh session).
    /// </summary>
    public TicketsContext ReturnContext { get; private set; } = TicketsContext.Default;
    public ApiOutcome Outcome { get; private set; }
    public TicketDetailDto? Ticket { get; private set; }
    public TicketSlaSummaryResponseDto? Sla { get; private set; }
    public IReadOnlyList<TicketNoteResponseDto> Notes { get; private set; } = [];
    public IReadOnlyList<TicketEscalationResponseDto> Escalations { get; private set; } = [];

    /// <summary>
    /// Customer History — this ticket's customer's other tickets, verified
    /// (CrmBuyerCustomerId) or unverified (phone-snapshot fallback), the
    /// current ticket already excluded. Null only when the call itself
    /// failed; an empty <see cref="CustomerHistoryDto.Tickets"/> is a normal,
    /// successful "no previous tickets" result. Never a live CRM call.
    /// </summary>
    public CustomerHistoryDto? CustomerHistory { get; private set; }

    /// <summary>Approvals / Dependencies (Workflow/Automation phase 3) — cycles, requestable requirements, and the derived maintenance/prerequisite states. Null when the call failed; a view with empty lists is the normal "nothing configured" result and renders no section.</summary>
    public TicketApprovalsViewDto? Approvals { get; private set; }

    /// <summary>
    /// Conversation History (Genesys integration phase 1) — every call/chat
    /// recorded against this ticket, oldest first, each with its transcript.
    /// Empty is the normal result for a ticket created by hand; null only
    /// when the call itself failed.
    /// </summary>
    public IReadOnlyList<TicketInteractionDto> Interactions { get; private set; } = [];

    /// <summary>True when the interactions call failed, so the tab says so instead of implying the ticket has no conversations.</summary>
    public bool InteractionsUnavailable { get; private set; }

    /// <summary>Customer satisfaction review cycles; empty when none was requested or the viewer may not see them.</summary>
    public IReadOnlyList<TigerCS.Application.Modules.CustomerReviews.Dto.TicketReviewCycleDto> Reviews { get; private set; } = [];

    public bool ReviewsUnavailable { get; private set; }

    // ---- The customer behind this ticket (the Customer summary card). ----
    // Identity comes from the ticket's own persisted facts as the Api's
    // customer-history read resolves them: CRM Buyer id, else the external
    // verification pair, else the intake phone — the same key the Customers
    // directory uses, so the card's link opens exactly that customer.

    /// <summary>The Customers directory key of this ticket's customer, or null when the ticket carries no customer identity at all.</summary>
    public string? CustomerKey { get; private set; }

    /// <summary>The Customer Profile for this ticket's customer, carrying this ticket so the profile can lead back — null when there is no identity to open.</summary>
    public string? CustomerProfileHref =>
        CustomerKey is null ? null : $"/Customers/{Uri.EscapeDataString(CustomerKey)}?fromTicket={TicketId}";

    /// <summary>The best persisted customer name: the CRM Buyer snapshot, else what the originating call/chat reported, else the history's own name.</summary>
    public string? CustomerDisplayName { get; private set; }

    /// <summary>Where <see cref="CustomerDisplayName"/> came from: a verified CRM/external snapshot, or a name that was only submitted (not verified).</summary>
    public CustomerNameSource CustomerNameSource { get; private set; }

    /// <summary>The customer's phone: the intake snapshot the history read reports, else the originating interaction's caller number.</summary>
    public string? CustomerPhone { get; private set; }

    /// <summary>
    /// The customer's valid email address, or null. Taken from the Api's customer history, which resolves it with the same resolver the
    /// lifecycle emails use; when that call failed, the facts this page already holds are read in the same order (Genesys, then
    /// agent-entered). An invalid value is never shown.
    /// </summary>
    public string? CustomerEmail { get; private set; }
    public string? DepartmentName { get; private set; }
    public string? OwnerName { get; private set; }

    /// <summary>Where the ticket was last transferred to (from the recorded transfer events), or null when it never was.</summary>
    public string? LatestTransferDestination { get; private set; }

    /// <summary>When that transfer was recorded.</summary>
    public DateTime? LatestTransferAtUtc { get; private set; }

    /// <summary>Names for the people the handling summary and transfer entries mention (first handler, resolver, receivers); anyone not resolvable falls back to a short id.</summary>
    public IReadOnlyDictionary<Guid, string> EmployeeNames { get; private set; } = new Dictionary<Guid, string>();

    public string? FirstHandledByName => Ticket?.FirstHandledByName ?? NameFor(Ticket?.FirstHandledByEmployeeId);

    public string? ResolvedByName => Ticket?.ResolvedByName ?? NameFor(Ticket?.ResolvedByEmployeeId);

    private string? NameFor(Guid? employeeId) =>
        employeeId is { } id ? (EmployeeNames.TryGetValue(id, out var name) ? name : TicketDisplay.UnknownEmployeeLabel) : null;
    public IReadOnlyList<DepartmentUserDto> AssignableEmployees { get; private set; } = [];

    /// <summary>
    /// How the current department's member list loaded. Only
    /// <see cref="ApiOutcome.Success"/> with an empty list means "this
    /// department has no active members"; anything else is a failed request
    /// and is said so — never shown as an empty directory.
    /// </summary>
    public ApiOutcome AssignableEmployeesOutcome { get; private set; } = ApiOutcome.Unknown;

    /// <summary>Whether the viewer may assign outside the ticket's department (CS Manager / override) and is therefore offered the whole directory.</summary>
    public bool CanAssignAcrossDepartments { get; private set; }

    /// <summary>The cross-department directory (loaded only for <see cref="CanAssignAcrossDepartments"/> viewers), one row per employee with all their departments.</summary>
    public IReadOnlyList<AssignableUserDto> AssignableUsers { get; private set; } = [];

    /// <summary>How the cross-department directory loaded — distinguishes "nobody" from "could not load" / "not permitted".</summary>
    public ApiOutcome AssignableUsersOutcome { get; private set; } = ApiOutcome.Unknown;

    /// <summary>
    /// The departments the directory is grouped by for the assign control:
    /// the ticket's current department first, then every other department
    /// that has at least one assignable member, by name.
    /// </summary>
    public IReadOnlyList<(int DepartmentId, string Name, IReadOnlyList<AssignableUserDto> Members)> AssignableByDepartment { get; private set; } = [];

    /// <summary>
    /// Whether the viewer holds transfer authority (the Api's own CS Manager
    /// role set, or the System Administrator override) — the only case in
    /// which a Transfer control, and any department to transfer to, is shown.
    /// </summary>
    public bool CanTransfer { get; private set; }

    /// <summary>
    /// The departments the Transfer picker offers, by name: the ACTIVE
    /// directory minus the ticket's current department (the Api rejects both
    /// an inactive target and a no-op transfer), and only ever populated for a
    /// viewer who <see cref="CanTransfer"/>. The picker binds each name to its
    /// existing DepartmentId, so nobody types a number and the transfer
    /// contract is unchanged.
    /// </summary>
    public IReadOnlyList<DepartmentDto> TransferTargets { get; private set; } = [];

    /// <summary>True when the viewer may transfer but the department directory could not be loaded — the form says so instead of offering an empty picker.</summary>
    public bool TransferTargetsUnavailable { get; private set; }

    /// <summary>
    /// Departments the Reopen form offers. Unlike <see cref="TransferTargets"/>
    /// this deliberately INCLUDES the ticket's current department: reopening
    /// into the department that closed it is a legitimate choice the approved
    /// rule allows, and the API accepts it. Populated only for a viewer who
    /// <see cref="CanReopen"/> and only when the ticket is reopen-eligible.
    /// </summary>
    public IReadOnlyList<DepartmentDto> ReopenTargets { get; private set; } = [];

    /// <summary>True when the Reopen form should be offered but the department directory could not be loaded — it says so rather than offering an empty picker.</summary>
    public bool ReopenTargetsUnavailable { get; private set; }

    /// <summary>Whether the viewer's roles allow Reopen at all — the Api still decides, including whether they may act on this ticket.</summary>
    public bool CanReopen { get; private set; }

    /// <summary>
    /// The viewer-and-ticket facts every remaining action affordance is
    /// decided from — built once per render, in <see cref="LoadActionAffordances"/>,
    /// from the viewer's own claims and the server-supplied department
    /// memberships. Null when the ticket could not be loaded or nobody is
    /// signed in, which makes every check below false.
    /// </summary>
    public TicketActionContext? ActionContext { get; private set; }

    /// <summary>Whether an Assign control is worth rendering — mirrors TicketAssignmentAppService.AssignAsync's permission rule.</summary>
    public bool CanAssign { get; private set; }

    /// <summary>
    /// Whether a Change Status control is worth rendering: the permission
    /// half — TicketLifecycleAppService's IsCurrentOwnerOrDepartmentAuthorityAsync,
    /// mirrored by <see cref="TicketActions.CanChangeStatus"/> — AND the
    /// ticket having somewhere to go.
    ///
    /// <para>
    /// The lifecycle half is here rather than in <see cref="TicketActions"/>
    /// because it is not a permission: on a Resolved or Closed ticket the
    /// working sub-machine has no target at all, so the control would open a
    /// picker with nothing legal in it. It is read straight off the domain's
    /// own transition table (<see cref="StatusTargets"/>), not re-derived —
    /// a second copy of the rule is exactly what let the picker offer Open
    /// and Pending Third Party while the domain refused both.
    /// </para>
    /// </summary>
    public bool CanChangeStatus { get; private set; }

    /// <summary>
    /// Exactly the statuses <c>POST /api/tickets/{id}/status</c> would accept
    /// from this ticket's current status, from the domain's single transition
    /// table. Empty on a Resolved or Closed ticket — and on a status the
    /// client does not recognize — which hides the Change Status action
    /// entirely.
    ///
    /// <para>
    /// A ticket sitting in the legacy PendingThirdParty status therefore
    /// offers In Progress and nothing else: its one sanctioned way out.
    /// Nothing offers PendingThirdParty itself, because no arm of the table
    /// produces it.
    /// </para>
    /// </summary>
    public IReadOnlyList<TicketStatus> StatusTargets { get; private set; } = [];

    /// <summary>Whether a Resolve control is worth rendering — mirrors TicketLifecycleAppService.IsResolveAuthorizedAsync, role set AND the ownership/department half.</summary>
    public bool CanResolve { get; private set; }

    /// <summary>Whether a Close control is worth rendering — mirrors TicketLifecycleAppService.CloseAsync's role-only rule. The ticket being Resolved is a separate, lifecycle condition.</summary>
    public bool CanClose { get; private set; }

    /// <summary>
    /// Whether "Take Ownership" is offered: the server's own answer (<c>TicketDetailDto.CanTakeOwnership</c>), computed by the very policy the
    /// <c>POST /ownership</c> endpoint applies - Call Center agent, ticket unassigned/active/human-handling, no explicit Deny - so the control
    /// is never shown for something the Api would refuse, and never hidden when it would accept it.
    /// </summary>
    public bool CanTakeOwnership => Ticket?.CanTakeOwnership == true;

    /// <summary>Whether an Escalate control is worth rendering — true when either escalation tier is open to the viewer.</summary>
    public bool CanEscalate { get; private set; }

    /// <summary>Whether Level 4 may be OFFERED inside that control — CS Manager/GM only, per MVP-ERD.md §2.17.</summary>
    public bool CanEscalateToLevel4 { get; private set; }

    /// <summary>Whether the "Request priority downgrade" control is worth rendering - mirrors PriorityDowngradeAppService.RequestAsync.</summary>
    public bool CanRequestDowngrade { get; private set; }

    /// <summary>The ticket's Pending downgrade request, if any (a downgrade never takes effect until it is approved).</summary>
    public PriorityDowngradeRequestResponseDto? PendingDowngrade { get; private set; }

    /// <summary>Whether the viewer may approve/reject the pending request: a Department Head of this department (or above) who is not the requester.</summary>
    public bool CanDecideDowngrade { get; private set; }

    /// <summary>Priorities lower than the ticket's current one - the only valid downgrade targets.</summary>
    public IReadOnlyList<(byte PriorityId, string Label)> DowngradeTargets { get; private set; } = [];

    /// <summary>The customer's name as people read it; a missing or placeholder name is stated, never printed.</summary>
    public string CustomerNameLabel => CustomerDisplayName
        ?? (CustomerKey is null ? "Customer not identified"
            : CustomerKey.StartsWith("phone:", StringComparison.Ordinal) ? "Unnamed caller"
            : $"{TicketDisplay.LookupSourceLabel(Ticket?.CustomerVerificationSource ?? "Crm")} customer");

    /// <summary>How the customer's identity was established, in user-facing words.</summary>
    public string CustomerVerificationLabel
    {
        get
        {
            if (Ticket is not { } t)
            {
                return "Customer not identified";
            }

            if (t.CrmBuyerUnitId is not null)
            {
                return "Verified via Tiger CRM";
            }

            if (!string.IsNullOrWhiteSpace(t.CustomerVerificationSource))
            {
                return $"Verified via {TicketDisplay.LookupSourceLabel(t.CustomerVerificationSource)}";
            }

            return !string.IsNullOrWhiteSpace(t.ManualProjectName) || !string.IsNullOrWhiteSpace(t.ManualUnitNumber)
                ? "Manual entry / Not externally verified"
                : TicketDisplay.VerificationStatusLabel(t.VerificationStatus);
        }
    }

    /// <summary>The Customer Summary band: who the customer is and how sure the ticket is about it. Null only when the ticket did not load.</summary>
    public TicketCustomerSummary? CustomerSummary => Ticket is null
        ? null
        : TicketCustomerSummary.Build(Ticket, CustomerNameLabel, CustomerDisplayName is not null, CustomerVerificationLabel, CustomerPhone, CustomerProfileHref, CustomerNameSource, CustomerEmail);

    private TicketGuidance? guidance;

    /// <summary>
    /// The "What needs your attention?" card: the next step for this viewer, urgent conditions
    /// and the reasons an action is unavailable — all worded from state and permission flags
    /// this page already derives (no new rule). Built once per render, after the page has loaded.
    /// </summary>
    public TicketGuidance? Guidance => Ticket is null ? null : guidance ??= BuildGuidance(Ticket);

    private TicketGuidance BuildGuidance(TicketDetailDto t)
    {
        const string reopenApproval = "ReopenApproval";
        var now = DateTime.UtcNow;
        var closed = t.TicketStatus == TicketNextAction.Closed;
        var approvals = Approvals;

        var sla = Sla;
        var slaBreached = sla is not null && TicketDisplay.SlaBadgeText(sla, now).CssKey == "breached";
        string? slaText = null;
        if (slaBreached && sla is not null)
        {
            var (kind, due) = sla.ResolutionBreached ? ("Resolution", sla.ResolutionDueAtUtc) : ("First-response", sla.FirstResponseDueAtUtc);
            // A finished ticket's breach is history: "overdue by 3d" would keep growing after it was resolved.
            slaText = t.TicketStatus is TicketNextAction.Resolved or TicketNextAction.Closed
                ? $"The {kind.ToLowerInvariant()} SLA was missed."
                : due is { } dueAt
                    ? $"{kind} SLA is overdue by {TicketDisplay.FormatDuration(now - dueAt)}."
                    : $"{kind} SLA has been breached.";
        }

        var clockRunning = sla?.Explanation is not { HasActivePeriod: false };
        var firstResponsePending = sla is not null && sla.FirstHumanResponseAtUtc is null && clockRunning;

        // Approval cycles of a closed ticket matter only for the reopen request; on an open
        // ticket the reopen type is not part of day-to-day work.
        bool Relevant(string type) => closed == (type == reopenApproval);
        var pending = approvals?.Approvals
            .Where(a => a.IsCurrent && a.Status == "Pending" && Relevant(a.ApprovalType))
            .Select(a => new PendingApprovalFact(TicketDisplay.ApprovalTypeLabel(a.ApprovalType), a.TargetSummary, a.CallerCanDecide))
            .ToList() ?? [];
        var required = approvals?.RequestableApprovals
            .Where(a => Relevant(a.ApprovalType))
            .Select(a => new RequiredApprovalFact(TicketDisplay.ApprovalTypeLabel(a.ApprovalType), a.TargetSummary, a.BlocksWorkUntilApproved, a.CallerCanRequest))
            .ToList() ?? [];
        var reopenApproved = approvals?.Approvals.Any(a => a.ApprovalType == reopenApproval && a.IsCurrent && a.Status == "Approved") ?? false;

        var handlingInteraction = Interactions.LastOrDefault(i => i.HandlingState is not null);
        var handling = handlingInteraction?.HandlingState;

        return TicketNextAction.Build(new TicketGuidanceFacts(
            TicketStatus: t.TicketStatus,
            IsClassified: t.CategoryId is not null,
            HasOwner: t.CurrentOwnerEmployeeId is not null,
            ViewerIsOwner: ActionContext?.IsCurrentOwner ?? false,
            OwnerName: OwnerName,
            DepartmentName: TicketDisplay.AssignedDepartmentLabel(t.CurrentDepartmentId, DepartmentName),
            ReopenCount: t.ReopenCount,
            IsReopenEligible: t.IsReopenEligible,
            PendingCrmVerification: t.VerificationStatus == "PendingCrmVerification",
            HandoffState: t.HandoffState,
            HandoffRequestedAtUtc: t.HandoffRequestedAtUtc,
            HandlingState: handling,
            HumanAccepted: handlingInteraction?.HumanAccepted ?? false,
            HumanResponded: handlingInteraction?.HumanResponded ?? false,
            SlaBreached: slaBreached,
            SlaBreachText: slaText,
            FirstResponsePending: firstResponsePending,
            ResolutionClockPaused: sla?.IsCurrentlyPaused ?? false,
            ViewerIsReadOnly: ActionContext?.IsReadOnlyViewer ?? false,
            CanClassify: CanClassify,
            CanAssign: CanAssign,
            CanTransfer: CanTransfer,
            CanChangeStatus: CanChangeStatus,
            CanResolve: CanResolve,
            CanClose: CanClose,
            CanEscalate: CanEscalate,
            CanReopen: CanReopen,
            CanRequestDowngrade: CanRequestDowngrade,
            CanRecordFirstResponse: CanRecordFirstResponse,
            HasPendingDowngrade: PendingDowngrade is not null,
            CanDecideDowngrade: CanDecideDowngrade,
            PendingApprovals: pending,
            RequiredApprovals: required,
            ReopenApproved: reopenApproved,
            NowUtc: now,
            ClassifyNotice: ClassifyNotice));
    }

    /// <summary>
    /// True when the viewer created this ticket but it belongs to another department and they hold no other grant on it: they may follow it
    /// and change nothing. Every action control is hidden — the Api refuses each modification (403) regardless; this only keeps the page
    /// from offering what would be refused.
    /// </summary>
    public bool IsReadOnlyAccess => Ticket?.IsReadOnlyAccess == true;

    private void ApplyReadOnlyAccess(TicketDetailDto ticket)
    {
        if (!ticket.IsReadOnlyAccess)
        {
            return;
        }

        CanReassign = false;
        ReassignDepartments = [];
        CanAssign = CanAssignAcrossDepartments = CanChangeStatus = CanResolve = CanClose = CanEscalate = CanEscalateToLevel4 = false;
        CanRequestDowngrade = CanDecideDowngrade = CanClassify = CanReopen = false;
        StatusTargets = [];
        DowngradeTargets = [];

        // The one action a Transfer Any Ticket holder keeps on a ticket that is otherwise read-only for them: Transfer.
        if (!(ticket.ViewerCanTransferAnyTicket && CanTransfer))
        {
            CanTransfer = false;
            TransferTargets = [];
        }
        ReopenTargets = [];
    }

    /// <summary>The existing condition for the "Record first response" button: the clock is running, no human has replied, the ticket is not closed, and the viewer is who the Api allows (owner, supervisory role, Department Head of the department).</summary>
    public bool CanRecordFirstResponse =>
        !IsReadOnlyAccess && Ticket?.TicketStatus != "Closed" && Sla is { FirstHumanResponseAtUtc: null } sla && sla.Explanation is not { HasActivePeriod: false } && TicketActions.CanRecordFirstResponse(ActionContext);

    public CurrentUser? Viewer { get; private set; }
    public TicketNameResolver NameResolver => nameResolver;
    public IReadOnlyList<ActivityEntry> ActivityFeed { get; private set; } = [];

    /// <summary>True when the Api's full Activity timeline could not be loaded, so the tab shows the basic feed (creation, status changes, notes, transfers) instead.</summary>
    public bool ActivityTimelineUnavailable { get; private set; }

    /// <summary>Evidence the timeline could not find (e.g. an unmapped Genesys agent), shown under the timeline so a gap is never mistaken for "nothing happened".</summary>
    public IReadOnlyList<string> ActivityEvidenceGaps { get; private set; } = [];

    public string? ActionError { get; private set; }
    public string? OpenSection { get; private set; }

    [TempData]
    public string? ActionSuccess { get; set; }

    [BindProperty] public AssignInput Assign { get; set; } = new();
    [BindProperty] public CollectionsAssignInput CollectionsAssign { get; set; } = new();
    [BindProperty] public ReassignInput Reassign { get; set; } = new();

    /// <summary>Whether the Actions menu offers "Assign / Reassign" (open to every user who works the ticket, not just managers).</summary>
    public bool CanReassign { get; private set; }

    /// <summary>Active departments the Assign / Reassign dialog offers (the ticket's own first), searchable.</summary>
    public IReadOnlyList<DepartmentDto> ReassignDepartments { get; private set; } = [];

    /// <summary>Active members of the ticket's current department - the dialog's initial employee list; other departments are loaded on demand.</summary>
    public IReadOnlyList<DepartmentUserDto> ReassignEmployees => AssignableEmployees;

    /// <summary>Whether the inline Assign / Reassign control beside "Assigned To" is offered: a Collections ticket the viewer may assign (the server's own answer, <c>TicketDetailDto.CanAssignInCollections</c>).</summary>
    /// <summary>The Collections department(s) among the departments the Transfer and Reopen forms offer (matched by the configured code, never by name): moving there needs a Tower and a Unit.</summary>
    public string CollectionsDepartmentIds => string.Join(',',
        TransferTargets.Concat(ReopenTargets)
            .Where(d => string.Equals(d.Code, configuration?["Collections:CollectionsDepartmentCode"] ?? "COL", StringComparison.OrdinalIgnoreCase))
            .Select(d => d.DepartmentId).Distinct());

    public bool CanAssignInCollections => Ticket is { CanAssignInCollections: true } && !IsReadOnlyAccess;

    /// <summary>Every assignment event of the ticket (automatic and manual), oldest first. Empty for tickets without one.</summary>
    public IReadOnlyList<TicketAssignmentHistoryItemDto> AssignmentHistory { get; private set; } = [];
    [BindProperty] public TransferInput Transfer { get; set; } = new();
    [BindProperty] public ClassifyInput Classify { get; set; } = new();

    [BindProperty] public LeasingLocationInput LeasingLocationForm { get; set; } = new();

    /// <summary>
    /// Whether "Set Leasing Location" is offered: a person the Api authorizes (supervisory roles, or a Department Head - the Api checks the department), on an open ticket
    /// whose company is Unclassified or a Leasing company. Presentation only; the Api enforces it again and refuses a ticket that is not a Leasing ticket.
    /// </summary>
    public bool CanSetLeasingLocation { get; private set; }

    /// <summary>
    /// Whether the Classify control is offered: the ticket has no Category yet (the Api's own "already classified" test), is not closed, and
    /// the viewer is not a read-only role. Display only — the Api still decides (department visibility, role set) and can answer 403/422.
    /// Classifying never creates a human handoff.
    /// </summary>
    public bool CanClassify { get; private set; }
    public IReadOnlyList<CategoryDto> ClassifyCategories { get; private set; } = [];
    public IReadOnlyList<RequestTypeOptionDto> ClassifyRequestTypes { get; private set; } = [];

    /// <summary>The Classify form's choices with each category's own request types — the dependency the form follows.</summary>
    public TicketClassifyOptions ClassifyOptions { get; private set; } = TicketClassifyOptions.Failed;

    /// <summary>Set when Classify is offered but cannot be completed (nothing configured, or the lists failed to load); the form is then replaced by this explanation.</summary>
    public ClassifyNotice? ClassifyNotice { get; private set; }

    /// <summary>The ticket's category by name, for a classified ticket — never the raw id.</summary>
    public string? CategoryName { get; private set; }

    /// <summary>The priorities the Classify form offers: the ticket's current one and anything more urgent — a lower urgency is a downgrade, which only an approved request may do.</summary>
    public IReadOnlyList<byte> ClassifyPriorities { get; private set; } = [];
    public bool ClassifyOptionsUnavailable { get; private set; }
    [BindProperty] public StatusInput Status { get; set; } = new();
    [BindProperty] public ResolveInput Resolve { get; set; } = new();
    [BindProperty] public RowVersionInput Close { get; set; } = new();
    [BindProperty] public RowVersionInput TakeOwnership { get; set; } = new();
    [BindProperty] public ReopenInput Reopen { get; set; } = new();
    [BindProperty] public EscalateInput Escalate { get; set; } = new();
    [BindProperty] public DowngradeRequestInput DowngradeRequest { get; set; } = new();
    [BindProperty] public DowngradeDecisionInput DowngradeDecision { get; set; } = new();
    [BindProperty] public NoteInput Note { get; set; } = new();
    [BindProperty] public ApprovalRequestInput ApprovalRequest { get; set; } = new();
    [BindProperty] public ApprovalDecisionInput ApprovalDecision { get; set; } = new();
    [BindProperty] public WorkflowEventInput WorkflowEvent { get; set; } = new();

    public async Task<IActionResult> OnGetAsync(long id, int? reopen, CancellationToken cancellationToken)
    {
        TicketId = id;
        // ?reopen=1 arrives from a customer-workspace "Reopen" link — open
        // the reopen panel so the agent lands directly on the action.
        if (reopen == 1)
        {
            OpenSection = "reopen";
        }

        await LoadAsync(cancellationToken);
        if (Ticket is null && Outcome == ApiOutcome.NotFound)
        {
            return NotFound();
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAssignAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Assign.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("assign", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        // The selection is "employeeId|departmentId" — the (user, department)
        // pair the viewer picked, because a user in several departments can be
        // placed in any of them. Same department as the ticket → a plain
        // Assign. Another department → transfer-and-assign, which needs a
        // reason exactly like a standalone Transfer; the Api enforces that the
        // assignee belongs to the target department.
        if (!TryParseAssignTarget(Assign.Target, out var employeeId, out var departmentId))
        {
            return await ReloadWithErrorAsync("assign", "Choose who to assign the ticket to.", cancellationToken);
        }

        var current = await ticketsApiClient.GetByIdAsync(id, cancellationToken);
        var currentDepartmentId = current.IsSuccess && current.Value is not null ? current.Value.CurrentDepartmentId : (int?)null;

        // Handing an OWNED ticket to someone else (or to another department) must say why; taking one out of the queue
        // stays a plain assignment. The Api enforces the same rule — this just asks before posting.
        var currentOwner = current.IsSuccess ? current.Value?.CurrentOwnerEmployeeId : null;
        var isHandOver = (currentOwner is { } owner && owner != employeeId) || (departmentId is not null && departmentId != currentDepartmentId);
        if (isHandOver && Assign.ReasonCode is (null or TicketTransferReason.Unspecified or TicketTransferReason.SystemRouting))
        {
            return await ReloadWithErrorAsync("assign", "Choose why the ticket is changing hands (for example Unable to resolve or Needs escalation).", cancellationToken);
        }

        if (departmentId is null || departmentId == currentDepartmentId)
        {
            var result = await ticketsApiClient.AssignAsync(
                id, new AssignTicketRequestDto(employeeId, rowVersion, Assign.ReasonCode, string.IsNullOrWhiteSpace(Assign.Reason) ? null : Assign.Reason.Trim()),
                cancellationToken);
            return await HandleMutationAsync(result, "assign", "Ticket assigned.", cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(Assign.Reason))
        {
            return await ReloadWithErrorAsync(
                "assign", "A reason is required when assigning to someone in another department (the ticket is transferred there).", cancellationToken);
        }

        var transferred = await ticketsApiClient.TransferAsync(
            id, new TransferTicketRequestDto(departmentId.Value, Assign.Reason.Trim(), rowVersion, employeeId, Assign.ReasonCode), cancellationToken);
        return await HandleMutationAsync(transferred, "assign", "Ticket transferred and assigned.", cancellationToken);
    }

    /// <summary>
    /// The inline Assign / Reassign beside "Assigned To" on a Collections ticket. With script it answers JSON (the page updates in place); without, it redirects like every other action.
    /// The Api decides who may do it (Collections team, manager, CS Manager) and whether the target is an active Collections employee; this only relays the choice.
    /// </summary>
    public async Task<IActionResult> OnPostCollectionsAssignAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        var wantsJson = string.Equals(Request.Headers["X-Requested-With"], "fetch", StringComparison.Ordinal);
        string? failure = null;
        ApiResult<TicketDetailDto>? result = null;
        if (!Guid.TryParse(CollectionsAssign.EmployeeId, out var employeeId) || employeeId == Guid.Empty)
        {
            failure = "Choose who to assign the ticket to.";
        }
        else if (!TryDecodeRowVersion(CollectionsAssign.RowVersionBase64, out var rowVersion))
        {
            failure = "Could not read the ticket's current version. Reload the page and try again.";
        }
        else
        {
            var reason = string.IsNullOrWhiteSpace(CollectionsAssign.Reason) ? null : CollectionsAssign.Reason.Trim();
            result = await ticketsApiClient.AssignAsync(id, new AssignTicketRequestDto(employeeId, rowVersion, null, reason), cancellationToken);
            if (!result.IsSuccess)
            {
                failure = result.Outcome == ApiOutcome.UnprocessableEntity && result.Detail is null
                    ? "That person cannot be assigned: choose an active member of the Collections team."
                    : DescribeError(result.Outcome, result.Detail);
            }
        }

        if (wantsJson)
        {
            if (failure is not null || result?.Value is not { } updated)
            {
                return new JsonResult(new { ok = false, message = failure ?? "The assignment could not be saved." });
            }

            var ownerName = updated.CurrentOwnerEmployeeId is { } owner
                ? updated.CurrentOwnerName ?? await nameResolver.ResolveOwnerNameAsync(updated.CurrentDepartmentId, owner, cancellationToken)
                : null;
            var history = await ticketsApiClient.GetAssignmentHistoryAsync(id, cancellationToken);
            return new JsonResult(new
            {
                ok = true,
                message = "Ticket assigned.",
                ownerId = updated.CurrentOwnerEmployeeId,
                ownerName = ownerName ?? "Assigned",
                rowVersion = updated.RowVersion,
                history = history.IsSuccess && history.Value is not null
                    ? history.Value.Select(h => new { h.Type, h.ChangedAtUtc, h.PreviousEmployeeName, h.NewEmployeeName, h.ChangedByName, h.Reason, h.TowerCode, h.UnitNumber })
                    : null
            });
        }

        if (failure is not null)
        {
            return await ReloadWithErrorAsync("assign", failure, cancellationToken);
        }

        ActionSuccess = "Ticket assigned.";
        return RedirectToPage(new { id });
    }

    /// <summary>Parses the assign control's "employeeId|departmentId" value (departmentId optional for the single-department control).</summary>
    internal static bool TryParseAssignTarget(string? target, out Guid employeeId, out int? departmentId)
    {
        employeeId = Guid.Empty;
        departmentId = null;
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var parts = target.Split('|', 2);
        if (!Guid.TryParse(parts[0], out employeeId) || employeeId == Guid.Empty)
        {
            return false;
        }

        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1], out var parsed) || parsed <= 0)
            {
                return false;
            }

            departmentId = parsed;
        }

        return true;
    }

    /// <summary>The Tower/Unit choices for a move into Collections, fetched by the Transfer / Reopen forms only when Collections is chosen (it asks CRM, so it is not part of every page load).</summary>
    public async Task<IActionResult> OnGetCollectionsOptionsAsync(long id, CancellationToken cancellationToken)
    {
        var result = await ticketsApiClient.GetCollectionsTransferOptionsAsync(id, cancellationToken);
        return result.IsSuccess
            ? new JsonResult(result.Value)
            : new JsonResult(new { status = "Error", message = DescribeError(result.Outcome, result.Detail), towers = Array.Empty<object>() }) { StatusCode = 200 };
    }

    /// <summary>Assign / Reassign / Transfer dialog: one post. The Api decides who may do it (ticket access, not role) and validates the department and the ACTIVE employee.</summary>
    public async Task<IActionResult> OnPostReassignAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Reassign.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("reassign", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        if (Reassign.TargetDepartmentId < 1)
        {
            return await ReloadWithErrorAsync("reassign", "Choose a department.", cancellationToken);
        }

        Guid? employeeId = null;
        if (!string.IsNullOrWhiteSpace(Reassign.EmployeeId))
        {
            if (!Guid.TryParse(Reassign.EmployeeId, out var parsed) || parsed == Guid.Empty)
            {
                return await ReloadWithErrorAsync("reassign", "Choose an employee from the list, or leave it empty to assign the department only.", cancellationToken);
            }

            employeeId = parsed;
        }

        var comment = string.IsNullOrWhiteSpace(Reassign.Comment) ? null : Reassign.Comment.Trim();
        var result = await ticketsApiClient.ReassignAsync(
            id, new ReassignTicketRequestDto(Reassign.TargetDepartmentId, rowVersion, employeeId, comment, Reassign.CollectionsTowerId, Reassign.CollectionsUnitRef),
            cancellationToken);
        return await HandleMutationAsync(result, "reassign", "Ticket assignment updated.", cancellationToken);
    }

    /// <summary>The ACTIVE employees of one department, for the dialog's Employee dropdown (JSON; the Api's department roster, active members only).</summary>
    public async Task<IActionResult> OnGetReassignEmployeesAsync(long id, int departmentId, CancellationToken cancellationToken)
    {
        var members = new List<DepartmentUserDto>();
        for (var page = 1; page <= 20; page++)
        {
            var result = await usersApiClient.GetDepartmentUsersAsync(departmentId, page, 100, cancellationToken, assignableOnly: true);
            if (!result.IsSuccess || result.Value is null)
            {
                return new JsonResult(new { ok = false, employees = Array.Empty<object>() });
            }

            members.AddRange(result.Value.Items);
            if (result.Value.Items.Count < 100 || members.Count >= result.Value.TotalCount)
            {
                break;
            }
        }

        return new JsonResult(new { ok = true, employees = members.OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).Select(m => new { id = m.EmployeeId, name = m.DisplayName }) });
    }

    public async Task<IActionResult> OnPostTransferAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Transfer.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("transfer", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        if (Transfer.ReasonCode is null or TicketTransferReason.Unspecified or TicketTransferReason.SystemRouting)
        {
            return await ReloadWithErrorAsync("transfer", "Choose why the ticket is being transferred.", cancellationToken);
        }

        var result = await ticketsApiClient.TransferAsync(
            id, new TransferTicketRequestDto(Transfer.TargetDepartmentId, Transfer.Reason, rowVersion, null, Transfer.ReasonCode, Transfer.CollectionsTowerId, Transfer.CollectionsUnitRef), cancellationToken);
        return await HandleMutationAsync(result, "transfer", "Ticket transferred.", cancellationToken);
    }

    public async Task<IActionResult> OnPostSetLeasingLocationAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(LeasingLocationForm.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("leasing", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        if (!TigerCS.Domain.Modules.Ticketing.TicketCompanyRules.TryParseLeasingLocation(LeasingLocationForm.LeasingLocation, out var location))
        {
            return await ReloadWithErrorAsync("leasing", "Choose a Leasing Location (Sharjah or Dubai).", cancellationToken);
        }

        var result = await ticketsApiClient.SetLeasingLocationAsync(id, new SetLeasingLocationRequestDto(location.ToString(), rowVersion), cancellationToken);
        return await HandleMutationAsync(result, "leasing", "Leasing Location saved.", cancellationToken);
    }

    public async Task<IActionResult> OnPostClassifyAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Classify.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("classify", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        if (Classify.CategoryId < 1 || Classify.PriorityId < 1)
        {
            return await ReloadWithErrorAsync("classify", "Choose a category and a priority.", cancellationToken);
        }

        // The request type must belong under the chosen category (the dependency the form follows), and is required whenever that
        // category has request types of its own. Re-read from configuration, never trusted from the posted form.
        var ticketResult = await ticketsApiClient.GetByIdAsync(id, cancellationToken);
        if (ticketResult.IsSuccess && ticketResult.Value is { } ticketToClassify
            && categoriesApiClient is not null && requestTypesApiClient is not null)
        {
            var across = ticketToClassify.IsDefaultClassification || ticketToClassify.CanCorrectClassification;
            var categoriesTask = categoriesApiClient.GetCategoriesAsync(across ? null : ticketToClassify.CurrentDepartmentId, cancellationToken);
            var requestTypesTask = requestTypesApiClient.GetOptionsAsync(across ? null : ticketToClassify.CurrentDepartmentId, cancellationToken);
            await Task.WhenAll(categoriesTask, requestTypesTask);
            if (categoriesTask.Result.IsSuccess && requestTypesTask.Result.IsSuccess)
            {
                var options = across
                    ? TicketClassifyOptions.BuildAcrossDepartments(categoriesTask.Result.Value ?? [], requestTypesTask.Result.Value ?? [])
                    : TicketClassifyOptions.Build(
                        ticketToClassify.CurrentDepartmentId, categoriesTask.Result.Value ?? [], requestTypesTask.Result.Value ?? []);
                if (!Classify.RequestTypeAlreadySet)
                {
                    if (options.CategoryNeedsRequestType(Classify.CategoryId) && Classify.RequestTypeId < 1)
                    {
                        return await ReloadWithErrorAsync("classify", "Choose a request type for that category.", cancellationToken);
                    }

                    if (Classify.RequestTypeId > 0 && !options.Allows(Classify.CategoryId, Classify.RequestTypeId))
                    {
                        return await ReloadWithErrorAsync("classify", "That request type does not belong under the chosen category. Choose a request type from the list for that category.", cancellationToken);
                    }
                }
            }
        }

        var result = await ticketsApiClient.ClassifyAsync(
            id, new ClassifyTicketRequestDto(
                Classify.CategoryId, Classify.PriorityId, Classify.RequestTypeAlreadySet || Classify.RequestTypeId < 1 ? null : Classify.RequestTypeId, rowVersion,
                LeasingLocation: string.IsNullOrWhiteSpace(Classify.LeasingLocation) ? null : Classify.LeasingLocation), cancellationToken);
        return await HandleMutationAsync(result, "classify", "Ticket classified.", cancellationToken);
    }

    public async Task<IActionResult> OnPostChangeStatusAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Status.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("status", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        // The pending reason travels with the status change (required by the
        // API for either Pending target since the structured-pending phase).
        var result = await ticketsApiClient.ChangeStatusAsync(
            id, new ChangeStatusRequestDto(Status.NewStatus, rowVersion, Status.PendingReason), cancellationToken);
        return await HandleMutationAsync(result, "status", "Status updated.", cancellationToken);
    }

    public async Task<IActionResult> OnPostRequestApprovalAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        var result = await ticketsApiClient.RequestApprovalAsync(
            id, new RequestApprovalRequestDto(ApprovalRequest.ApprovalType, ApprovalRequest.Comment), cancellationToken);
        return await HandleApprovalActionAsync(result.IsSuccess, result.Outcome, result.Detail, "Approval requested.", cancellationToken);
    }

    public async Task<IActionResult> OnPostDecideApprovalAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        var result = await ticketsApiClient.DecideApprovalAsync(
            id, ApprovalDecision.ApprovalId,
            new DecideApprovalRequestDto(ApprovalDecision.Decision, ApprovalDecision.Comment), cancellationToken);
        var message = string.Equals(ApprovalDecision.Decision, "Reject", StringComparison.OrdinalIgnoreCase)
            ? "Approval rejected."
            : "Approval granted.";
        return await HandleApprovalActionAsync(result.IsSuccess, result.Outcome, result.Detail, message, cancellationToken);
    }

    public async Task<IActionResult> OnPostRecordEventAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        var result = await ticketsApiClient.RecordWorkflowEventAsync(
            id, new RecordWorkflowEventRequestDto(WorkflowEvent.EventType, WorkflowEvent.Note), cancellationToken);
        return await HandleApprovalActionAsync(result.IsSuccess, result.Outcome, result.Detail, "Recorded.", cancellationToken);
    }

    private async Task<IActionResult> HandleApprovalActionAsync(
        bool isSuccess, ApiOutcome outcome, string? detail, string successMessage, CancellationToken cancellationToken)
    {
        if (isSuccess)
        {
            ActionSuccess = successMessage;
            return RedirectToPage(new { id = TicketId });
        }

        ActionError = DescribeError(outcome, detail);
        OpenSection = "approvals";
        await LoadAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostResolveAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Resolve.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("resolve", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        var result = await ticketsApiClient.ResolveAsync(
            id,
            new ResolveTicketRequestDto(Resolve.ResolutionOutcome, Resolve.ResolutionNote, null, Resolve.DuplicateOfTicketId, rowVersion),
            cancellationToken);
        return await HandleMutationAsync(result, "resolve", "Ticket resolved and closed.", cancellationToken);
    }

    public async Task<IActionResult> OnPostTakeOwnershipAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(TakeOwnership.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("takeOwnership", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        var result = await ticketsApiClient.TakeOwnershipAsync(id, new TakeOwnershipRequestDto(rowVersion), cancellationToken);
        return await HandleMutationAsync(
            result, "takeOwnership", "You now own this ticket. It has moved to the Call Center; Resolve, Close and Transfer are available according to its status.", cancellationToken);
    }

    public async Task<IActionResult> OnPostCloseAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Close.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("close", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        var result = await ticketsApiClient.CloseAsync(id, new CloseTicketRequestDto(rowVersion), cancellationToken);
        return await HandleMutationAsync(result, "close", "Ticket closed.", cancellationToken);
    }

    public async Task<IActionResult> OnPostReopenAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (string.IsNullOrWhiteSpace(Reopen.Reason))
        {
            return await ReloadWithErrorAsync("reopen", "Enter a reason before reopening.", cancellationToken);
        }

        if (Reopen.TargetDepartmentId <= 0)
        {
            return await ReloadWithErrorAsync("reopen", "Choose the department that will take this ticket on.", cancellationToken);
        }

        if (!TryDecodeRowVersion(Reopen.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("reopen", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        var result = await ticketsApiClient.ReopenAsync(
            id, new ReopenTicketRequestDto(Reopen.Reason, Reopen.TargetDepartmentId, rowVersion, Reopen.CollectionsTowerId, Reopen.CollectionsUnitRef), cancellationToken);

        // Stays on this page: the redirect re-reads the ticket, so the agent
        // sees In Progress, the department that now owns it, the resulting
        // assignee (or the department queue), the new Resolution SLA deadline
        // and the reopen in Activity — all as served facts, not as a message.
        return await HandleMutationAsync(result, "reopen", "Ticket reopened — it is In Progress again.", cancellationToken);
    }

    /// <summary>
    /// Records the first human response on the ticket (Source = Manual). The server decides who may
    /// (current owner, supervisory roles, Department Head of the ticket's department) and refuses a
    /// second write, so this handler only relays and reports.
    /// </summary>
    public async Task<IActionResult> OnPostRecordFirstResponseAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Escalate.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("sla", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        var result = await slaApiClient.RecordFirstResponseAsync(
            id, new RecordFirstResponseRequestDto("Manual", null, rowVersion), cancellationToken);

        if (result.IsSuccess)
        {
            ActionSuccess = "First response recorded.";
            return RedirectToPage(new { id });
        }

        // Idempotent from the user's side: a double click (or a second agent) finds it already recorded.
        if (result.Outcome == ApiOutcome.Conflict
            && result.ProblemType?.EndsWith("first-response-already-recorded", StringComparison.Ordinal) == true)
        {
            ActionSuccess = "First response was already recorded.";
            return RedirectToPage(new { id });
        }

        ActionError = DescribeError(result.Outcome, result.Detail);
        OpenSection = "sla";
        await LoadAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostEscalateAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (!TryDecodeRowVersion(Escalate.RowVersionBase64, out var rowVersion))
        {
            return await ReloadWithErrorAsync("escalate", "Could not read the ticket's current version. Reloading.", cancellationToken);
        }

        var triggerType = Escalate.Level == 4 ? "ManualLevel4" : "ManualFlag";
        var result = await slaApiClient.EscalateAsync(
            id, new ManualEscalationRequestDto(Escalate.Level, triggerType, Escalate.Note, rowVersion), cancellationToken);

        if (result.IsSuccess)
        {
            ActionSuccess = $"Escalated to level {Escalate.Level}.";
            return RedirectToPage(new { id });
        }

        ActionError = DescribeError(result.Outcome, result.Detail);
        OpenSection = "escalate";
        await LoadAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostRequestDowngradeAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (string.IsNullOrWhiteSpace(DowngradeRequest.Reason))
        {
            ActionError = "Enter a reason for the downgrade.";
            OpenSection = "downgrade";
            await LoadAsync(cancellationToken);
            return Page();
        }

        var result = await slaApiClient.RequestPriorityDowngradeAsync(
            id, new CreateDowngradeRequestRequestDto(DowngradeRequest.NewPriorityId, DowngradeRequest.Reason), cancellationToken);

        if (result.IsSuccess)
        {
            ActionSuccess = "Downgrade requested. The priority stays unchanged until a Department Head approves it.";
            return RedirectToPage(new { id });
        }

        ActionError = DescribeDowngradeError(result.Outcome, result.Detail);
        OpenSection = "downgrade";
        await LoadAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostApproveDowngradeAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        TryDecodeRowVersion(DowngradeDecision.RowVersionBase64, out var rowVersion);

        var result = await slaApiClient.ApprovePriorityDowngradeAsync(
            DowngradeDecision.RequestId, new ApproveDowngradeRequestRequestDto(rowVersion), cancellationToken);

        if (result.IsSuccess)
        {
            ActionSuccess = "Downgrade approved. The ticket now follows the lower priority's SLA; earlier breaches stay on record.";
            return RedirectToPage(new { id });
        }

        ActionError = DescribeDowngradeError(result.Outcome, result.Detail);
        OpenSection = "downgrade";
        await LoadAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostRejectDowngradeAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (string.IsNullOrWhiteSpace(DowngradeDecision.DecisionNote))
        {
            ActionError = "Enter a note explaining the rejection.";
            OpenSection = "downgrade";
            await LoadAsync(cancellationToken);
            return Page();
        }

        TryDecodeRowVersion(DowngradeDecision.RowVersionBase64, out var rowVersion);
        var result = await slaApiClient.RejectPriorityDowngradeAsync(
            DowngradeDecision.RequestId, new RejectDowngradeRequestRequestDto(DowngradeDecision.DecisionNote, rowVersion), cancellationToken);

        if (result.IsSuccess)
        {
            ActionSuccess = "Downgrade rejected. The priority is unchanged.";
            return RedirectToPage(new { id });
        }

        ActionError = DescribeDowngradeError(result.Outcome, result.Detail);
        OpenSection = "downgrade";
        await LoadAsync(cancellationToken);
        return Page();
    }

    private static string DescribeDowngradeError(ApiOutcome outcome, string? detail) => outcome switch
    {
        ApiOutcome.Conflict => detail ?? "A downgrade request is already pending, or it was already decided. The latest state is shown.",
        ApiOutcome.Forbidden => "You don't have permission to do that (a requester cannot approve their own request).",
        ApiOutcome.UnprocessableEntity => detail ?? "That downgrade isn't valid for this ticket right now.",
        _ => DescribeError(outcome, detail)
    };

    public async Task<IActionResult> OnPostAddNoteAsync(long id, CancellationToken cancellationToken)
    {
        TicketId = id;
        if (string.IsNullOrWhiteSpace(Note.NoteText))
        {
            ActionError = "Enter a note before saving.";
            OpenSection = "note";
            await LoadAsync(cancellationToken);
            return Page();
        }

        var result = await ticketsApiClient.AddNoteAsync(id, new CreateNoteRequestDto(Note.NoteText), cancellationToken);
        if (result.IsSuccess)
        {
            ActionSuccess = "Note added.";
            return RedirectToPage(new { id });
        }

        ActionError = DescribeError(result.Outcome, result.Detail);
        OpenSection = "note";
        await LoadAsync(cancellationToken);
        return Page();
    }

    private async Task<IActionResult> HandleMutationAsync(
        ApiResult<TicketDetailDto> result, string section, string successMessage, CancellationToken cancellationToken)
    {
        if (result.IsSuccess)
        {
            ActionSuccess = successMessage;
            return RedirectToPage(new { id = TicketId });
        }

        ActionError = DescribeError(result.Outcome, result.Detail);
        OpenSection = section;
        await LoadAsync(cancellationToken);
        return Page();
    }

    private async Task<IActionResult> ReloadWithErrorAsync(string section, string message, CancellationToken cancellationToken)
    {
        ActionError = message;
        OpenSection = section;
        await LoadAsync(cancellationToken);
        return Page();
    }

    /// <summary>
    /// Groups the directory for the assign control: one group per department,
    /// the ticket's own department first (even when empty, so the viewer sees
    /// it has nobody), the rest by name. A user in several departments
    /// appears under each of them — the viewer chooses the pair.
    /// </summary>
    internal static IReadOnlyList<(int DepartmentId, string Name, IReadOnlyList<AssignableUserDto> Members)> GroupAssignableByDepartment(
        IReadOnlyList<AssignableUserDto> users, int currentDepartmentId, string? currentDepartmentName)
    {
        var groups = users
            .SelectMany(u => u.Departments.Select(d => (Department: d, User: u)))
            .GroupBy(x => x.Department.DepartmentId)
            .Select(g => (
                DepartmentId: g.Key,
                Name: g.First().Department.Name,
                Members: (IReadOnlyList<AssignableUserDto>)g.Select(x => x.User)
                    .OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList();

        if (groups.All(g => g.DepartmentId != currentDepartmentId))
        {
            groups.Add((currentDepartmentId, currentDepartmentName ?? $"Department #{currentDepartmentId}", []));
        }

        return groups
            .OrderBy(g => g.DepartmentId == currentDepartmentId ? 0 : 1)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool TryDecodeRowVersion(string? base64, out byte[] rowVersion)
    {
        rowVersion = [];
        if (string.IsNullOrEmpty(base64))
        {
            return false;
        }

        try
        {
            rowVersion = Convert.FromBase64String(base64);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Loads the Classify form's choices — the ticket's own department's active categories and request types — only when the control will be shown.</summary>
    private async Task LoadClassifyOptionsAsync(TicketDetailDto ticket, CancellationToken cancellationToken)
    {
        CanClassify =
            categoriesApiClient is not null && requestTypesApiClient is not null
            && (ticket.CategoryId is null || ticket.IsDefaultClassification || ticket.CanCorrectClassification)
            && !string.Equals(ticket.TicketStatus, nameof(TicketStatus.Closed), StringComparison.Ordinal)
            && Viewer is not null
            && !TigerCS.Domain.Modules.IdentityAndAccess.Roles.IsReadOnlyCaller(Viewer.Roles)
            // A queue ticket's classification is internal and fixed (the API refuses to change it): never offer the control.
            && !string.Equals(ticket.IntegrationSource, TigerCS.Domain.Modules.Ticketing.TicketIntegrationSources.QueueingSystem, StringComparison.Ordinal);
        if (!CanClassify)
        {
            return;
        }

        // Replacing a default or correcting a classification can also correct the DEPARTMENT, so every department's choices are offered; a first
        // classification stays within the ticket's own department.
        var acrossDepartments = ticket.IsDefaultClassification || ticket.CanCorrectClassification;
        var categoriesTask = categoriesApiClient!.GetCategoriesAsync(acrossDepartments ? null : ticket.CurrentDepartmentId, cancellationToken);
        var requestTypesTask = requestTypesApiClient!.GetOptionsAsync(acrossDepartments ? null : ticket.CurrentDepartmentId, cancellationToken);
        await Task.WhenAll(categoriesTask, requestTypesTask);

        ClassifyOptionsUnavailable = !categoriesTask.Result.IsSuccess || !requestTypesTask.Result.IsSuccess;
        ClassifyCategories = categoriesTask.Result.Value?.Where(c => acrossDepartments || c.DepartmentId == ticket.CurrentDepartmentId).ToList() ?? [];
        ClassifyRequestTypes = requestTypesTask.Result.Value?.Where(r => (acrossDepartments || r.DepartmentId == ticket.CurrentDepartmentId) && r.HasPublishedWorkflow).ToList() ?? [];
        ClassifyOptions = ClassifyOptionsUnavailable
            ? TicketClassifyOptions.Failed
            : acrossDepartments
                ? TicketClassifyOptions.BuildAcrossDepartments(ClassifyCategories, ClassifyRequestTypes)
                : TicketClassifyOptions.Build(ticket.CurrentDepartmentId, ClassifyCategories, ClassifyRequestTypes);
        ClassifyNotice = ClassifyNotice.For(
            ClassifyOptions,
            TicketDisplay.AssignedDepartmentLabel(ticket.CurrentDepartmentId, nameResolver.TryGetDepartmentName(ticket.CurrentDepartmentId)),
            Viewer, TicketActions.CanTransferTicket(ActionContext));

        var current = ticket.PriorityId ?? 4;
        ClassifyPriorities = Enumerable.Range(1, current).Select(p => (byte)p).ToList();

        // Default to the category the AI's own request type belongs under, otherwise the first one; the request type follows the category.
        // A ticket on the default classification is being REplaced, so the default itself is not offered as the starting choice.
        var defaultCategory = ticket.IsDefaultClassification
            ? ClassifyOptions.Categories.FirstOrDefault(c => !string.Equals(c.Name, TigerCS.Application.Modules.Ticketing.Services.DefaultClassificationService.CategoryName, StringComparison.OrdinalIgnoreCase))
                ?? ClassifyOptions.Categories.FirstOrDefault()
            : ClassifyOptions.CategoryForRequestType(ticket.RequestTypeName) ?? ClassifyOptions.Categories.FirstOrDefault();
        Classify = new ClassifyInput
        {
            RowVersionBase64 = ticket.RowVersion,
            CategoryId = defaultCategory?.CategoryId ?? 0,
            PriorityId = current,
            RequestTypeId = defaultCategory?.RequestTypes.FirstOrDefault()?.RequestTypeId ?? 0,
            RequestTypeAlreadySet = ticket.RequestTypeId is not null && !ticket.IsDefaultClassification && !ticket.CanCorrectClassification,
        };
    }

    /// <summary>Category names by id for this ticket and the customer's other tickets — so no category is ever shown as "#12".</summary>
    public IReadOnlyDictionary<int, string> CategoryNames { get; private set; } = new Dictionary<int, string>();

    /// <summary>A category's name for the history table; "Classified" (not an id) when the directory could not name it.</summary>
    public string CategoryLabel(int? categoryId) =>
        categoryId is not { } id ? "Unclassified" : CategoryNames.TryGetValue(id, out var name) ? name : "Classified";

    /// <summary>The category names, from the active-category directory. Absent (null) rather than an id when one cannot be resolved.</summary>
    private async Task LoadCategoryNameAsync(TicketDetailDto ticket, CancellationToken cancellationToken)
    {
        var needed = ticket.CategoryId is not null || (CustomerHistory?.Tickets.Any(r => r.CategoryId is not null) ?? false);
        if (!needed || categoriesApiClient is null)
        {
            return;
        }

        var result = await categoriesApiClient.GetCategoriesAsync(null, cancellationToken);
        if (!result.IsSuccess || result.Value is null)
        {
            return;
        }

        CategoryNames = result.Value.GroupBy(c => c.CategoryId).ToDictionary(g => g.Key, g => g.First().Name);
        CategoryName = ticket.CategoryId is { } categoryId && CategoryNames.TryGetValue(categoryId, out var name) ? name : null;
    }

    private static string DescribeError(ApiOutcome outcome, string? detail) => outcome switch
    {
        ApiOutcome.Conflict => "This ticket changed since you loaded it. The latest version is now shown — please retry.",
        ApiOutcome.UnprocessableEntity => detail ?? "That action isn't valid for this ticket right now.",
        ApiOutcome.Forbidden => "You don't have permission to do that.",
        ApiOutcome.ValidationError => detail ?? "Check the values you entered.",
        ApiOutcome.NotFound => "That reference could not be found.",
        ApiOutcome.Unreachable or ApiOutcome.BadGateway => "Tiger Ticketing System could not reach the ticketing service.",
        _ => detail ?? "Something went wrong."
    };

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        Viewer = CurrentUser.FromPrincipal(User);
        ReturnContext = TicketsContext.FromCookieValue(Request.Cookies[TicketsContext.CookieName]);
        await nameResolver.PrimeDepartmentsAsync(cancellationToken);

        var detailResult = await ticketsApiClient.GetByIdAsync(TicketId, cancellationToken);
        Outcome = detailResult.Outcome;
        if (!detailResult.IsSuccess || detailResult.Value is null)
        {
            Ticket = null;
            return;
        }

        Ticket = detailResult.Value;
        CanSetLeasingLocation = Viewer is not null
            && !string.Equals(Ticket.TicketStatus, nameof(TicketStatus.Closed), StringComparison.Ordinal)
            && !Ticket.IsReadOnlyAccess
            && Ticket.LeasingLocationApplicable
            && Viewer.Roles.Any(r => TicketRoleSets.CrossDepartmentSupervisory.Contains(r)
                || string.Equals(r, TigerCS.Domain.Modules.IdentityAndAccess.Roles.DepartmentHead, StringComparison.Ordinal));

        var slaTask = slaApiClient.GetSlaAsync(TicketId, cancellationToken);
        var notesTask = ticketsApiClient.GetNotesAsync(TicketId, 1, 50, cancellationToken);
        var escalationsTask = slaApiClient.GetEscalationsAsync(TicketId, cancellationToken);
        var assignableTask = usersApiClient.GetDepartmentUsersAsync(Ticket.CurrentDepartmentId, 1, 100, cancellationToken, assignableOnly: true);
        // The whole directory is fetched only for viewers the Api lets assign
        // across departments; for everyone else the endpoint would answer 403
        // and the call is pointless.
        CanAssignAcrossDepartments = TicketActions.CanAssignAcrossDepartments(Viewer?.Roles);
        var assignableUsersTask = CanAssignAcrossDepartments
            ? usersApiClient.GetAssignableUsersAsync(cancellationToken)
            : Task.FromResult(ApiResult<IReadOnlyList<AssignableUserDto>>.Success([]));
        var customerHistoryTask = ticketsApiClient.GetCustomerHistoryAsync(TicketId, limit: 10, cancellationToken);
        var approvalsTask = ticketsApiClient.GetApprovalsAsync(TicketId, cancellationToken);
        var interactionsTask = ticketsApiClient.GetInteractionsAsync(TicketId, cancellationToken);
        var historyTask = ticketsApiClient.GetLifecycleHistoryAsync(TicketId, cancellationToken);
        var timelineTask = ticketsApiClient.GetActivityTimelineAsync(TicketId, cancellationToken);
        var reviewsTask = ticketsApiClient.GetReviewsAsync(TicketId, cancellationToken);
        var assignmentHistoryTask = ticketsApiClient.GetAssignmentHistoryAsync(TicketId, cancellationToken);
        var downgradesTask = slaApiClient.GetPriorityDowngradeRequestsAsync(TicketId, cancellationToken);

        await Task.WhenAll(
            slaTask, notesTask, escalationsTask, assignableTask, assignableUsersTask, customerHistoryTask, approvalsTask, interactionsTask,
            historyTask, downgradesTask, reviewsTask, timelineTask, assignmentHistoryTask);

        AssignmentHistory = assignmentHistoryTask.Result.IsSuccess && assignmentHistoryTask.Result.Value is not null ? assignmentHistoryTask.Result.Value : [];

        Reviews = reviewsTask.Result.IsSuccess && reviewsTask.Result.Value is not null ? reviewsTask.Result.Value.Cycles : [];
        ReviewsUnavailable = !reviewsTask.Result.IsSuccess;

        PendingDowngrade = downgradesTask.Result.IsSuccess && downgradesTask.Result.Value is not null
            ? downgradesTask.Result.Value.FirstOrDefault(r => r.Status == nameof(PriorityDowngradeRequestStatus.Pending))
            : null;

        Interactions = interactionsTask.Result.IsSuccess && interactionsTask.Result.Value is not null
            ? interactionsTask.Result.Value.Interactions
            : [];
        InteractionsUnavailable = !interactionsTask.Result.IsSuccess;

        Approvals = approvalsTask.Result.IsSuccess ? approvalsTask.Result.Value : null;
        Sla = slaTask.Result.IsSuccess ? slaTask.Result.Value : null;
        Notes = notesTask.Result.IsSuccess && notesTask.Result.Value is not null ? notesTask.Result.Value.Items : [];
        Escalations = escalationsTask.Result.IsSuccess && escalationsTask.Result.Value is not null ? escalationsTask.Result.Value : [];
        AssignableEmployees = assignableTask.Result.IsSuccess && assignableTask.Result.Value is not null ? [.. assignableTask.Result.Value.Items] : [];
        AssignableEmployeesOutcome = assignableTask.Result.Outcome;
        AssignableUsers = assignableUsersTask.Result.IsSuccess && assignableUsersTask.Result.Value is not null ? assignableUsersTask.Result.Value : [];
        AssignableUsersOutcome = assignableUsersTask.Result.Outcome;
        CustomerHistory = customerHistoryTask.Result.IsSuccess ? customerHistoryTask.Result.Value : null;

        var originating = Interactions.FirstOrDefault(i => i.IsOriginatingInteraction) ?? Interactions.FirstOrDefault();
        CustomerPhone = FirstNonEmpty(CustomerHistory?.ResolvedCustomerPhone, CustomerHistory?.PhoneNumberSnapshot, originating?.CustomerPhone);
        // One rule for the name (shared with the Customers directory and profile): CRM snapshot, then the verified external snapshot,
        // then any name that was merely submitted (the chat form / call, then the history's name). A placeholder ("NOT_REGISTERED",
        // "UNKNOWN", "N/A"), a blank or an unsuccessful lookup is skipped, so it never replaces or hides a valid name; with nothing
        // valid the page says "Unnamed caller" rather than printing a placeholder.
        var resolvedName = CustomerNameResolver.Resolve(
            Ticket.CrmBuyerCustomerName, Ticket.ExternalCustomerName, originating?.CustomerName, CustomerHistory?.CustomerDisplayName);
        // A name an agent entered for this phone (New Ticket manual entry / Customer Details edit) is shown first. It is a submitted
        // name, never a verified one, so the verification badge is unchanged.
        if (CustomerNameResolver.FirstValid(CustomerHistory?.ManualCustomerName) is { } manualName)
        {
            resolvedName = new ResolvedCustomerName(manualName, CustomerNameSource.Submitted);
        }

        CustomerDisplayName = resolvedName.Name;
        CustomerNameSource = resolvedName.Source;
        CustomerEmail = ResolveCustomerEmail(CustomerHistory, Interactions);
        CustomerKey = CustomerHistory?.CustomerKey
            ?? CustomerIdentity.FromTicketFacts(Ticket.CrmBuyerCustomerId, Ticket.CustomerVerificationSource, Ticket.ExternalCustomerId, CustomerPhone)?.Key;

        DepartmentName = nameResolver.TryGetDepartmentName(Ticket.CurrentDepartmentId);
        AssignableByDepartment = GroupAssignableByDepartment(AssignableUsers, Ticket.CurrentDepartmentId, DepartmentName);
        // The Api resolves the owner's full name from the employee directory by id; the department-roster lookup is only a fallback for an older Api.
        OwnerName = Ticket.CurrentOwnerEmployeeId is Guid ownerId
            ? Ticket.CurrentOwnerName ?? await nameResolver.ResolveOwnerNameAsync(Ticket.CurrentDepartmentId, ownerId, cancellationToken)
            : null;

        EmployeeNames = BuildEmployeeNames(Ticket, Approvals?.Events ?? []);
        LatestTransferDestination = TicketDisplay.LatestTransferDestination(
            Approvals?.Events ?? [],
            id => EmployeeNames.TryGetValue(id, out var known) ? known : null,
            id => nameResolver.TryGetDepartmentName(id));
        LatestTransferAtUtc = LatestTransferDestination is null
            ? null
            : (Approvals?.Events ?? []).Where(e => e.EventType == "TicketTransferred").Max(e => e.OccurredAtUtc);

        LoadActionAffordances(Ticket);
        await LoadClassifyOptionsAsync(Ticket, cancellationToken);
        await LoadCategoryNameAsync(Ticket, cancellationToken);
        await LoadTransferTargetsAsync(Ticket, cancellationToken);
        await LoadReopenTargetsAsync(Ticket, cancellationToken);
        await LoadReassignOptionsAsync(Ticket, cancellationToken);
        ApplyReadOnlyAccess(Ticket);

        var lifecycleHistory = historyTask.Result.IsSuccess && historyTask.Result.Value is not null
            ? historyTask.Result.Value.Entries
            : [];

        var timeline = timelineTask.Result.IsSuccess ? timelineTask.Result.Value : null;
        ActivityTimelineUnavailable = timeline is null;
        ActivityEvidenceGaps = timeline?.EvidenceGaps ?? [];
        ActivityFeed = BuildActivityFeed(
            Ticket, Notes, Escalations, lifecycleHistory, Approvals?.Events ?? [], Viewer, nameResolver, EmployeeNames, timeline);

        // Pre-fill the RowVersion the forms will post back, and default the
        // employee/status pickers so an untouched form still submits something valid.
        CollectionsAssign = new CollectionsAssignInput { RowVersionBase64 = Ticket.RowVersion };
        Assign = new AssignInput
        {
            RowVersionBase64 = Ticket.RowVersion,
            Target = Ticket.CurrentOwnerEmployeeId is Guid owner ? $"{owner}|{Ticket.CurrentDepartmentId}" : string.Empty,
        };
        Reassign = new ReassignInput { RowVersionBase64 = Ticket.RowVersion, TargetDepartmentId = Ticket.CurrentDepartmentId };
        Transfer = new TransferInput { RowVersionBase64 = Ticket.RowVersion, TargetDepartmentId = TransferTargets.FirstOrDefault()?.DepartmentId ?? 0 };
        // Default the picker to a target it actually offers. The ticket's own
        // current status is never one of them (nothing transitions to itself),
        // so defaulting to it would submit a guaranteed 422 from an untouched
        // form.
        Status = new StatusInput
        {
            RowVersionBase64 = Ticket.RowVersion,
            NewStatus = StatusTargets.Count > 0 ? StatusTargets[0].ToString() : Ticket.TicketStatus
        };
        Resolve = new ResolveInput { RowVersionBase64 = Ticket.RowVersion, ResolutionOutcome = "Resolved" };
        Close = new RowVersionInput { RowVersionBase64 = Ticket.RowVersion };
        TakeOwnership = new RowVersionInput { RowVersionBase64 = Ticket.RowVersion };
        Reopen = new ReopenInput
        {
            RowVersionBase64 = Ticket.RowVersion,
            // Defaults to the department that closed it — the common case, and
            // an explicit choice the agent can change rather than a blank.
            TargetDepartmentId = ReopenTargets.Any(d => d.DepartmentId == Ticket.CurrentDepartmentId)
                ? Ticket.CurrentDepartmentId
                : ReopenTargets.FirstOrDefault()?.DepartmentId ?? 0
        };
        // Default to a level the picker actually offers: a viewer without
        // ManualLevel4 authority is shown levels 1-3, so the default must not
        // be the 4 this ticket's current level would otherwise suggest.
        var nextLevel = NextEscalationLevel(Ticket.EscalationLevel);
        Escalate = new EscalateInput
        {
            RowVersionBase64 = Ticket.RowVersion,
            Level = CanEscalateToLevel4 ? nextLevel : Math.Min(nextLevel, (byte)3)
        };
    }

    /// <summary>
    /// Builds the viewer-and-ticket context the action affordances are decided
    /// from, and evaluates each one against the Api's own canonical rule.
    ///
    /// <para>
    /// The department memberships come from <c>nameResolver.OwnDepartments</c>
    /// — the <c>Departments</c> collection of <c>GET /api/users/me</c>, already
    /// fetched by the <c>PrimeDepartmentsAsync</c> call at the top of
    /// <see cref="LoadAsync"/>, so mirroring the server's department-scoped
    /// rules costs no additional round trip. That endpoint reads the same
    /// UserDepartmentAssignments rows the Api's own ExistsAsync check queries.
    /// </para>
    ///
    /// <para>
    /// Everything here fails closed: no signed-in viewer, or a users/me call
    /// that failed (leaving the memberships empty), hides the
    /// department-scoped controls rather than offering them on an assumption.
    /// </para>
    /// </summary>
    private void LoadActionAffordances(TicketDetailDto ticket)
    {
        ActionContext = Viewer is null
            ? null
            : new TicketActionContext(
                Viewer.Roles,
                Viewer.EmployeeId,
                ticket.CurrentOwnerEmployeeId,
                ticket.CurrentDepartmentId,
                [.. nameResolver.OwnDepartments.Select(d => d.DepartmentId)],
                nameResolver.OwnPermissions.Granted,
                nameResolver.OwnPermissions.Denied,
                ticket.ViewerActsAsInteractionHandler);

        StatusTargets = TicketStatusTransitions.AllowedTargetsFrom(ticket.TicketStatus);

        CanAssign = TicketActions.CanAssign(ActionContext);
        CanChangeStatus = TicketActions.CanChangeStatus(ActionContext) && StatusTargets.Count > 0;
        CanResolve = TicketActions.CanResolve(ActionContext);
        CanClose = TicketActions.CanCloseTicket(ActionContext);
        CanEscalate = TicketActions.CanEscalate(ActionContext);
        CanEscalateToLevel4 = TicketActions.CanEscalateToLevel4(ActionContext);

        var open = ticket.TicketStatus is not (nameof(TicketStatus.Closed) or nameof(TicketStatus.Resolved));
        DowngradeTargets = ticket.PriorityId is { } current
            ? [.. Enum.GetValues<PriorityLevel>().Where(p => (byte)p > current).Select(p => ((byte)p, p.ToString()))]
            : [];
        CanRequestDowngrade = open && PendingDowngrade is null && DowngradeTargets.Count > 0
            && TicketActions.CanRequestPriorityDowngrade(ActionContext);
        CanDecideDowngrade = PendingDowngrade is { } pending
            && Viewer?.EmployeeId != pending.RequestedByEmployeeId
            && TicketActions.CanDecidePriorityDowngrade(ActionContext);
        DowngradeRequest = new DowngradeRequestInput { NewPriorityId = DowngradeTargets.Count > 0 ? DowngradeTargets[0].PriorityId : (byte)0 };
    }

    /// <summary>
    /// Authorization first, then the directory: a viewer without transfer
    /// authority is offered no departments at all (not even their own), and
    /// an authorized viewer is offered only real, active departments other
    /// than the one the ticket is already in. The active-only directory call
    /// is skipped entirely for viewers who cannot transfer.
    /// </summary>
    private async Task LoadReassignOptionsAsync(TicketDetailDto ticket, CancellationToken cancellationToken)
    {
        CanReassign = TicketActions.CanReassign(ActionContext) && ticket.TicketStatus != nameof(TicketStatus.Closed);
        ReassignDepartments = [];
        if (!CanReassign)
        {
            return;
        }

        var active = await nameResolver.GetActiveDepartmentsAsync(cancellationToken);
        if (active is null)
        {
            CanReassign = false;
            return;
        }

        ReassignDepartments =
        [
            .. active.OrderBy(d => d.DepartmentId == ticket.CurrentDepartmentId ? 0 : 1).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
        ];
    }

    private async Task LoadTransferTargetsAsync(TicketDetailDto ticket, CancellationToken cancellationToken)
    {
        // Permission mirrors the API's rule (CS Manager any ticket; CS Agent/Supervisor their own; Supervisor their department),
        // including the viewer's own Tickets.Transfer grant/denial.
        var holdsTransferAny = TicketActions.HoldsTransferAnyGrant(ActionContext);
        var isManager = holdsTransferAny
            || (ActionContext is { } actionContext
                && (actionContext.OverrideApplies
                    || (actionContext.HasAnyRole(TicketRoleSets.TransferAnyTicket) && !actionContext.IsDenied(TigerCS.Domain.Modules.IdentityAndAccess.Permissions.Permissions.TicketsTransferAny))));
        CanTransfer = TicketActions.CanTransferTicket(ActionContext);
        TransferTargets = [];
        TransferTargetsUnavailable = false;

        if (!CanTransfer)
        {
            return;
        }

        var active = await nameResolver.GetActiveDepartmentsAsync(cancellationToken);
        if (active is null)
        {
            TransferTargetsUnavailable = true;
            return;
        }

        TransferTargets =
        [
            .. active
                .Where(d => d.DepartmentId != ticket.CurrentDepartmentId)
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
        ];

        // The viewer's explicit transfer-destination list (Administration -> Users) narrows what is offered, exactly as the Api enforces it: only the
        // departments on it. Departments they merely belong to or can view are never added here, and the System Administrator override is not narrowed.
        // (/me is already loaded for the page; without a list nothing changes.)
        await nameResolver.PrimeOwnDepartmentsAsync(cancellationToken);
        // A Transfer Any Ticket grant means any active department, so it is not narrowed by that list either.
        if (nameResolver.OwnTransferDepartmentIds.Count > 0 && !holdsTransferAny && ActionContext is not { OverrideApplies: true })
        {
            TransferTargets = [.. TransferTargets.Where(d => nameResolver.OwnTransferDepartmentIds.Contains(d.DepartmentId))];
        }

        // A Call Center agent (department identified by CODE, never by name) transfers a classified ticket to the department that owns its
        // request type — selected for them and the only choice offered. The API refuses any other target; the CS Manager is unrestricted.
        var inCallCenter = active.Any(d => d.DepartmentId == ticket.CurrentDepartmentId
            && string.Equals(d.Code, TigerCS.Application.Modules.Reporting.Services.TeamPerformanceAppService.CallCenterDepartmentCode, StringComparison.OrdinalIgnoreCase));
        if (inCallCenter && !isManager && ticket.RequestTypeId is { } requestTypeId && requestTypesApiClient is not null)
        {
            var options = await requestTypesApiClient.GetOptionsAsync(null, cancellationToken);
            var owningDepartmentId = options.IsSuccess ? options.Value?.FirstOrDefault(r => r.RequestTypeId == requestTypeId)?.DepartmentId : null;
            TransferTargets = owningDepartmentId is { } owning
                ? [.. TransferTargets.Where(d => d.DepartmentId == owning)]
                : [];
            TransferTargetsUnavailable = owningDepartmentId is null;
        }
    }

    /// <summary>
    /// The Reopen form's department picker. Role check first, then the
    /// directory — and skipped entirely when the ticket is not reopen-eligible,
    /// so a closed-but-expired ticket costs no directory call. Unlike transfer
    /// this keeps the ticket's current department in the list: reopening into
    /// the department that closed it is allowed.
    /// </summary>
    private async Task LoadReopenTargetsAsync(TicketDetailDto ticket, CancellationToken cancellationToken)
    {
        CanReopen = TicketActions.CanReopenTicket(ActionContext);
        ReopenTargets = [];
        ReopenTargetsUnavailable = false;

        if (!CanReopen || !ticket.IsReopenEligible)
        {
            return;
        }

        var active = await nameResolver.GetActiveDepartmentsAsync(cancellationToken);
        if (active is null)
        {
            ReopenTargetsUnavailable = true;
            return;
        }

        ReopenTargets = [.. active.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static IReadOnlyList<ActivityEntry> BuildActivityFeed(
        TicketDetailDto ticket,
        IReadOnlyList<TicketNoteResponseDto> notes,
        IReadOnlyList<TicketEscalationResponseDto> escalations,
        IReadOnlyList<TicketStatusHistoryEntryDto> lifecycleHistory,
        IReadOnlyList<TicketWorkflowEventDto> workflowEvents,
        CurrentUser? viewer,
        TicketNameResolver nameResolver,
        IReadOnlyDictionary<Guid, string>? employeeNames = null,
        TicketActivityTimelineDto? timeline = null)
    {
        // The Api's full timeline owns creation, conversation milestones, handoffs, ownership, transfers, lifecycle, SLA and closures.
        // This page then adds only what the Api timeline does not carry: notes, escalations and approval-cycle events. Without the
        // timeline (the call failed) the page falls back to the basic feed below, unchanged.
        if (timeline is not null)
        {
            return BuildTimelineFeed(timeline, notes, escalations, workflowEvents, viewer, nameResolver);
        }

        var entries = new List<ActivityEntry>
        {
            new(ticket.CreatedAtUtc, "created", "System", $"Ticket {ticket.TicketNumber} created", null, false)
        };

        foreach (var note in notes)
        {
            var author = TicketNameResolver.ResolveSelfAuthorName(note.AuthorEmployeeId, viewer) ?? note.AuthorName ?? TicketDisplay.UnknownEmployeeLabel;
            entries.Add(new ActivityEntry(note.CreatedAtUtc, "note", author, "added a note", note.NoteText, true));
        }

        foreach (var escalation in escalations)
        {
            var levelLabel = TicketDisplay.EscalationLevelLabel($"Level{escalation.Level}");
            entries.Add(new ActivityEntry(
                escalation.RaisedAtUtc, "escalation", "System",
                $"Escalated to {levelLabel} ({escalation.TriggerType})",
                escalation.NotifiedRoles is null ? null : $"Notified: {escalation.NotifiedRoles}", false));
        }

        // Approval cycles read from the typed workflow events the approval
        // service writes — the request (whose note is the reason, and for a
        // Reopen Approval that reason is the whole point) and the decision.
        // Deliberately separate entries from the reopen below: an approval
        // authorizes an ask, the reopen is the state change, and merging them
        // would claim the ticket moved when it did not.
        foreach (var approvalEvent in workflowEvents)
        {
            if (approvalEvent.EventType == nameof(WorkflowEventType.TicketTransferred))
            {
                entries.Add(DescribeTransfer(approvalEvent, viewer, nameResolver, employeeNames));
                continue;
            }

            if (approvalEvent.EventType is nameof(WorkflowEventType.GenesysAgentConnected) or nameof(WorkflowEventType.GenesysCallTransferred))
            {
                entries.Add(DescribeGenesysAgentEvent(approvalEvent, viewer, employeeNames));
                continue;
            }

            if (DescribeApprovalEvent(approvalEvent.EventType) is not { } description)
            {
                continue;
            }

            var actor = approvalEvent.ActorEmployeeId is { } approvalActorId
                ? TicketNameResolver.ResolveSelfAuthorName(approvalActorId, viewer) ?? TicketDisplay.UnknownEmployeeLabel
                : "System";

            // A handoff request is worded from its stated trigger, so the feed
            // never claims "asked for a human" for a request nobody made.
            if (approvalEvent.EventType == nameof(WorkflowEventType.HandoffRequested))
            {
                description = TicketDisplay.HandoffRequestedActivity(approvalEvent.Note);
                actor = "Genesys";
            }

            entries.Add(new ActivityEntry(
                approvalEvent.OccurredAtUtc, "approval", actor, description, approvalEvent.Note, true));
        }

        // Reopens read from BOTH lifecycle stores, because each holds half of
        // what the entry has to say: the status-history row carries the agent
        // and the reason they typed, the typed Reopened event carries the
        // department move, where ownership landed and the new SLA deadline.
        // Matched by timestamp — one reopen writes both rows inside one
        // transaction at one instant.
        var reopenFacts = workflowEvents
            .Where(e => string.Equals(e.EventType, nameof(WorkflowEventType.Reopened), StringComparison.Ordinal))
            .ToDictionary(e => e.OccurredAtUtc, e => e.Note);

        foreach (var change in lifecycleHistory)
        {
            if (DescribeLifecycleChange(change, ticket) is not { } description)
            {
                continue;
            }

            var actor = change.ActorIsSystem || change.ActorEmployeeId is not { } actorId
                ? "System"
                : TicketNameResolver.ResolveSelfAuthorName(actorId, viewer) ?? TicketDisplay.UnknownEmployeeLabel;

            var isReopen = change is { Dimension: nameof(TicketStatusDimension.TicketStatus), NewValue: nameof(TicketStatus.InProgress) }
                && change.OldValue == nameof(TicketStatus.Closed);

            entries.Add(new ActivityEntry(
                change.OccurredAtUtc,
                isReopen ? "reopen" : "status",
                actor,
                description,
                change.Note,
                !change.ActorIsSystem,
                isReopen && reopenFacts.TryGetValue(change.OccurredAtUtc, out var note)
                    ? DescribeReopenFacts(note, nameResolver)
                    : null));
        }

        return [.. entries.OrderBy(e => e.TimestampUtc)];
    }

    /// <summary>The valid customer email to display: the Api's resolved address, else the page's own facts in the resolver's order.</summary>
    internal static string? ResolveCustomerEmail(CustomerHistoryDto? history, IReadOnlyList<TicketInteractionDto> interactions)
    {
        var ordered = interactions.OrderByDescending(i => i.IsOriginatingInteraction).ThenByDescending(i => i.StartedAtUtc).Select(i => i.CustomerEmail);
        foreach (var candidate in new[] { history?.CustomerEmail }.Concat(ordered).Append(history?.ManualCustomerEmail))
        {
            var normalized = TigerCS.Application.Modules.Notifications.Services.CustomerEmailAddress.Normalize(candidate);
            if (normalized is not null && TigerCS.Application.Modules.Notifications.Services.CustomerEmailAddress.IsValid(normalized))
            {
                return normalized;
            }
        }

        return null;
    }

    private static IReadOnlyList<ActivityEntry> BuildTimelineFeed(
        TicketActivityTimelineDto timeline,
        IReadOnlyList<TicketNoteResponseDto> notes,
        IReadOnlyList<TicketEscalationResponseDto> escalations,
        IReadOnlyList<TicketWorkflowEventDto> workflowEvents,
        CurrentUser? viewer,
        TicketNameResolver nameResolver)
    {
        var reopenFacts = workflowEvents
            .Where(e => string.Equals(e.EventType, nameof(WorkflowEventType.Reopened), StringComparison.Ordinal))
            .ToDictionary(e => e.OccurredAtUtc, e => e.Note);

        var entries = new List<ActivityEntry>();
        foreach (var evt in timeline.Events)
        {
            var kind = evt switch
            {
                { EventType: "TicketReopened" } => "reopen",
                { Closure: not null } => "closure",
                { Severity: "Warning" } => "anomaly",
                { Category: "Ownership" } => "transfer",
                { Category: "Handoff" or "Routing" } => "handoff",
                { Category: "Conversation" } => "conversation",
                { Category: "Sla" } => "sla",
                { Category: "Notification" } => "notification",
                _ => "status"
            };

            // A reopen's department move / new SLA deadline comes from the typed Reopened event, matched by its instant.
            var detail = evt.EventType == "TicketReopened" && reopenFacts.TryGetValue(evt.OccurredAtUtc, out var reopenNote)
                ? DescribeReopenFacts(reopenNote, nameResolver)
                : null;

            entries.Add(new ActivityEntry(
                evt.OccurredAtUtc, kind, evt.ActorName, evt.EventName, evt.Reason,
                evt.ActorType is TimelineActorTypes.Agent or TimelineActorTypes.Supervisor,
                detail, evt));
        }

        foreach (var note in notes)
        {
            var author = TicketNameResolver.ResolveSelfAuthorName(note.AuthorEmployeeId, viewer) ?? note.AuthorName ?? TicketDisplay.UnknownEmployeeLabel;
            entries.Add(new ActivityEntry(note.CreatedAtUtc, "note", author, "added a note", note.NoteText, true));
        }

        foreach (var escalation in escalations)
        {
            var levelLabel = TicketDisplay.EscalationLevelLabel($"Level{escalation.Level}");
            entries.Add(new ActivityEntry(
                escalation.RaisedAtUtc, "escalation", "System",
                $"Escalated to {levelLabel} ({escalation.TriggerType})",
                escalation.NotifiedRoles is null ? null : $"Notified: {escalation.NotifiedRoles}", false));
        }

        // Approval-cycle events only: handoffs, transfers and Genesys agent events are already told, with more evidence, by the timeline.
        var covered = new HashSet<string>
        {
            nameof(WorkflowEventType.TicketTransferred), nameof(WorkflowEventType.GenesysAgentConnected),
            nameof(WorkflowEventType.GenesysCallTransferred), nameof(WorkflowEventType.HandoffRequested),
            nameof(WorkflowEventType.HandoffAssigned), nameof(WorkflowEventType.HandoffStarted),
            nameof(WorkflowEventType.HandoffCompleted), nameof(WorkflowEventType.HandoffCancelled),
            nameof(WorkflowEventType.Reopened)
        };

        foreach (var approvalEvent in workflowEvents.Where(e => !covered.Contains(e.EventType)))
        {
            if (DescribeApprovalEvent(approvalEvent.EventType) is not { } description)
            {
                continue;
            }

            var actor = approvalEvent.ActorEmployeeId is { } actorId
                ? TicketNameResolver.ResolveSelfAuthorName(actorId, viewer) ?? approvalEvent.ActorName ?? TicketDisplay.UnknownEmployeeLabel
                : "System";
            entries.Add(new ActivityEntry(approvalEvent.OccurredAtUtc, "approval", actor, description, approvalEvent.Note, true));
        }

        // Stable: events on the same instant keep the Api's order (it ranks created → conversation → handoff → status → closure).
        return [.. entries.Select((e, index) => (e, index)).OrderBy(x => x.e.TimestampUtc).ThenBy(x => x.index).Select(x => x.e)];
    }

    /// <summary>
    /// A transfer / escalation as the feed reads it: who moved the ticket, to whom or which department, and the recorded
    /// reason. Escalations (Unable to Resolve / Needs Escalation) get their own kind so they stand out in the timeline.
    /// </summary>
    private static ActivityEntry DescribeTransfer(
        TicketWorkflowEventDto transfer, CurrentUser? viewer, TicketNameResolver nameResolver, IReadOnlyDictionary<Guid, string>? employeeNames)
    {
        string NameOf(Guid id) =>
            TicketNameResolver.ResolveSelfAuthorName(id, viewer)
            ?? (employeeNames is not null && employeeNames.TryGetValue(id, out var known) ? known : TicketDisplay.UnknownEmployeeLabel);

        string DepartmentOf(int? id) =>
            id is { } departmentId ? nameResolver.TryGetDepartmentName(departmentId) ?? $"Department #{departmentId}" : "a department";

        var actor = transfer.ActorEmployeeId is { } actorId ? NameOf(actorId) : "System";
        var isEscalation = transfer.TransferReason is nameof(TicketTransferReason.UnableToResolve) or nameof(TicketTransferReason.NeedsEscalation);
        var movedDepartment = transfer.FromDepartmentId != transfer.ToDepartmentId;

        var target = transfer.ToEmployeeId is { } toEmployeeId
            ? movedDepartment ? $"{NameOf(toEmployeeId)} in {DepartmentOf(transfer.ToDepartmentId)}" : NameOf(toEmployeeId)
            : $"the {DepartmentOf(transfer.ToDepartmentId)} queue";

        var verb = isEscalation ? "escalated the ticket to" : movedDepartment ? "transferred the ticket to" : "reassigned the ticket to";
        var detail = movedDepartment ? $"From {DepartmentOf(transfer.FromDepartmentId)} to {DepartmentOf(transfer.ToDepartmentId)}" : null;

        return new ActivityEntry(
            transfer.OccurredAtUtc,
            isEscalation ? "escalation" : "transfer",
            actor,
            $"{verb} {target} — {TicketDisplay.TransferReasonLabel(transfer.TransferReason)}",
            transfer.Note,
            transfer.ActorEmployeeId is not null,
            detail);
    }

    /// <summary>
    /// A Genesys agent taking, or handing on, the customer's conversation. Worded as handling history only — never as an
    /// escalation: a call transfer says the conversation moved, not that the first agent could not resolve the issue. The
    /// event note keeps the verbatim Genesys ids and names, including agents with no TigerCS user.
    /// </summary>
    private static ActivityEntry DescribeGenesysAgentEvent(
        TicketWorkflowEventDto agentEvent, CurrentUser? viewer, IReadOnlyDictionary<Guid, string>? employeeNames)
    {
        string NameOf(Guid id) =>
            TicketNameResolver.ResolveSelfAuthorName(id, viewer)
            ?? (employeeNames is not null && employeeNames.TryGetValue(id, out var known) ? known : TicketDisplay.UnknownEmployeeLabel);

        var receiver = agentEvent.ToEmployeeId is { } toId ? NameOf(toId) : null;

        if (agentEvent.EventType == nameof(WorkflowEventType.GenesysAgentConnected))
        {
            return new ActivityEntry(
                agentEvent.OccurredAtUtc, "genesys", receiver ?? "A Genesys agent",
                "was the first agent to handle the customer's conversation", null, true);
        }

        var from = agentEvent.ActorEmployeeId is { } fromId ? NameOf(fromId) : "A Genesys agent";
        return new ActivityEntry(
            agentEvent.OccurredAtUtc, "genesys", from,
            $"transferred the customer's call to {receiver ?? "another Genesys agent"}",
            agentEvent.Note, true);
    }

    /// <summary>
    /// The people the handling summary and the feed name. The Api resolves every name from the employee directory itself
    /// (<c>FirstHandledByName</c>, <c>ResolvedByName</c>, and the actor/receiver names on each event), so someone who has
    /// since left the department or been deactivated is still named; the page does not walk department member lists.
    /// Anyone the Api could not name keeps the short-id fallback.
    /// </summary>
    private static Dictionary<Guid, string> BuildEmployeeNames(TicketDetailDto ticket, IReadOnlyList<TicketWorkflowEventDto> workflowEvents)
    {
        var names = new Dictionary<Guid, string>();

        void Add(Guid? id, string? name)
        {
            if (id is { } known && !string.IsNullOrWhiteSpace(name))
            {
                names[known] = name;
            }
        }

        Add(ticket.CurrentOwnerEmployeeId, ticket.CurrentOwnerName);
        Add(ticket.FirstHandledByEmployeeId, ticket.FirstHandledByName);
        Add(ticket.ResolvedByEmployeeId, ticket.ResolvedByName);
        foreach (var workflowEvent in workflowEvents)
        {
            Add(workflowEvent.ActorEmployeeId, workflowEvent.ActorName);
            Add(workflowEvent.ToEmployeeId, workflowEvent.ToEmployeeName);
        }

        return names;
    }

    /// <summary>
    /// What an approval-cycle workflow event reads as in the feed, or null
    /// for the dependency events (prerequisites/maintenance), which the
    /// Approvals panel already states as a current condition rather than a
    /// moment, and for <c>Reopened</c>, which the lifecycle row below owns.
    /// </summary>
    private static string? DescribeApprovalEvent(string eventType) => eventType switch
    {
        nameof(WorkflowEventType.ApprovalRequested) => "requested an approval",
        nameof(WorkflowEventType.ApprovalReceived) => "approved the request",
        nameof(WorkflowEventType.CustomerServiceApproved) => "approved the request (Customer Service)",
        nameof(WorkflowEventType.ApprovalRejected) => "rejected the request",

        // The AI ↔ human handoff story, read beside the transcript that led
        // to it. Phrased without an actor for the Genesys-side events, whose
        // ActorEmployeeId is deliberately null — nobody in TigerCS performed
        // them.
        nameof(WorkflowEventType.HandoffRequested) => "a human agent was requested",
        nameof(WorkflowEventType.HandoffAssigned) => "was assigned a human agent",
        nameof(WorkflowEventType.HandoffStarted) => "accepted the customer interaction",
        nameof(WorkflowEventType.HandoffCompleted) => "finished the customer interaction",
        nameof(WorkflowEventType.HandoffCancelled) => "stood down the request for a human agent",

        // A call answered by an agent TigerCS could not hand the ticket to: left unowned in the Call Center queue for a supervisor to assign.
        nameof(WorkflowEventType.ManualAssignmentRequired) => "needs manual assignment",

        // Record-only: the customer's word, not a status change — Resolve
        // and Close still happen through their own actions.
        nameof(WorkflowEventType.CustomerConfirmedResolved) => "recorded that the customer confirmed the issue is resolved",
        nameof(WorkflowEventType.RequestTypeReclassified) => "changed the request type",

        _ => null
    };

    /// <summary>
    /// What one lifecycle row reads as in the feed, or null for rows worth
    /// nothing to a reader: the seeding rows written at creation (already
    /// covered by the "created" entry) and SLA-breach rows (already covered by
    /// the escalation entries they raise).
    /// </summary>
    private static string? DescribeLifecycleChange(TicketStatusHistoryEntryDto change, TicketDetailDto ticket) => change switch
    {
        { OldValue: null } => null,
        { Dimension: nameof(TicketStatusDimension.SlaState) } when change.NewValue == nameof(SlaState.Breached) => null,
        { Dimension: nameof(TicketStatusDimension.TicketStatus) } when
            change.OldValue == nameof(TicketStatus.Closed) && change.NewValue == nameof(TicketStatus.InProgress) =>
            $"reopened ticket {ticket.TicketNumber} — from Closed",
        { Dimension: nameof(TicketStatusDimension.TicketStatus) } =>
            $"changed status: {TicketDisplay.TicketStatusLabel(change.OldValue!)} → {TicketDisplay.TicketStatusLabel(change.NewValue)}",
        { Dimension: nameof(TicketStatusDimension.SlaState) } =>
            $"SLA: {TicketDisplay.SlaStateLabel(change.OldValue!)} → {TicketDisplay.SlaStateLabel(change.NewValue)}",
        { Dimension: nameof(TicketStatusDimension.VerificationStatus) } =>
            $"verification: {TicketDisplay.VerificationStatusLabel(change.OldValue!)} → {TicketDisplay.VerificationStatusLabel(change.NewValue)}",
        { Dimension: nameof(TicketStatusDimension.ResolutionOutcome) } =>
            $"recorded outcome: {change.NewValue}",
        _ => null
    };

    /// <summary>
    /// The reopen entry's second line, from the typed event's facts. Read back
    /// through the same <see cref="ReopenActivityFacts"/> the server wrote them
    /// with — never hand-parsed here — and degrades to no detail line at all if
    /// the note is not one this version understands.
    /// </summary>
    private static string? DescribeReopenFacts(string? note, TicketNameResolver nameResolver)
    {
        if (!ReopenActivityFacts.TryParse(note, out var facts))
        {
            return null;
        }

        var from = nameResolver.TryGetDepartmentName(facts.FromDepartmentId) ?? $"Department #{facts.FromDepartmentId}";
        var to = nameResolver.TryGetDepartmentName(facts.ToDepartmentId) ?? $"Department #{facts.ToDepartmentId}";

        var parts = new List<string> { $"Department: {from} → {to}" };
        parts.Add(facts.ResultingOwnerEmployeeId is null ? "Assigned to: Department queue" : "Reassigned automatically");
        if (facts.ResolutionSlaDueAtUtc is { } due)
        {
            parts.Add($"Resolution SLA due: {due:yyyy-MM-dd HH:mm} UTC");
        }

        return string.Join(" · ", parts);
    }

    private static byte NextEscalationLevel(string current) => current switch
    {
        "None" => 1,
        "Level1" => 2,
        "Level2" => 3,
        _ => 4
    };

    public sealed class AssignInput
    {
        /// <summary>"employeeId|departmentId" — the (user, department) pair chosen in the assign control.</summary>
        [Required]
        public string Target { get; set; } = string.Empty;

        /// <summary>Required only when the chosen department is not the ticket's current one (it becomes the transfer reason).</summary>
        public string? Reason { get; set; }

        /// <summary>Why the ticket changes hands; optional here. Recorded by the Api only when this reassigns a ticket that already has an owner, or transfers it to another department.</summary>
        public TicketTransferReason? ReasonCode { get; set; }
        public string? RowVersionBase64 { get; set; }
    }

    public sealed class ReassignInput
    {
        /// <summary>The department that holds the ticket afterwards (the current one = assign / reassign only; another = transfer).</summary>
        public int TargetDepartmentId { get; set; }

        /// <summary>Optional: an active member of that department. Empty = department-only assignment.</summary>
        public string? EmployeeId { get; set; }

        /// <summary>Optional transfer comment (recorded in history and audit).</summary>
        [StringLength(500)]
        public string? Comment { get; set; }

        public string? RowVersionBase64 { get; set; }
        public int? CollectionsTowerId { get; set; }
        public string? CollectionsUnitRef { get; set; }
    }

    public sealed class CollectionsAssignInput
    {
        /// <summary>The chosen Collections employee.</summary>
        public string? EmployeeId { get; set; }

        /// <summary>Optional: why the ticket is assigned / reassigned. Kept in the assignment history.</summary>
        [StringLength(500)]
        public string? Reason { get; set; }

        public string? RowVersionBase64 { get; set; }
    }

    public sealed class ClassifyInput
    {
        public int CategoryId { get; set; }
        public byte PriorityId { get; set; }
        public int RequestTypeId { get; set; }

        /// <summary>The ticket already has a request type (the Genesys AI set it): classification then only adds the category and priority.</summary>
        public bool RequestTypeAlreadySet { get; set; }
        public string? RowVersionBase64 { get; set; }

        /// <summary>Required (Sharjah or Dubai) only when the ticket has no company and the chosen category belongs to Leasing Customer Services; the Api enforces it.</summary>
        public string? LeasingLocation { get; set; }
    }

    public sealed class LeasingLocationInput
    {
        public string? LeasingLocation { get; set; }
        public string? RowVersionBase64 { get; set; }
    }

    public sealed class TransferInput
    {
        [Required, Range(1, int.MaxValue)]
        public int TargetDepartmentId { get; set; }
        [Required]
        public string Reason { get; set; } = string.Empty;

        /// <summary>Required: a manual transfer always says why (Unable to Resolve / Needs Escalation / ...), so escalations can be reviewed.</summary>
        public TicketTransferReason? ReasonCode { get; set; }
        public string? RowVersionBase64 { get; set; }

        /// <summary>Required when the target is Collections: the tower, then one of the customer's units in it. The Api verifies both against CRM.</summary>
        public int? CollectionsTowerId { get; set; }
        public string? CollectionsUnitRef { get; set; }
    }

    public sealed class StatusInput
    {
        [Required]
        public string NewStatus { get; set; } = "Open";
        public string? RowVersionBase64 { get; set; }

        /// <summary>Required by the API when NewStatus is PendingCustomer — a ticket is never pending without a recorded why.</summary>
        public string? PendingReason { get; set; }
    }

    public sealed class ResolveInput
    {
        [Required]
        public string ResolutionOutcome { get; set; } = "Resolved";
        [Required]
        public string ResolutionNote { get; set; } = string.Empty;
        public long? DuplicateOfTicketId { get; set; }
        public string? RowVersionBase64 { get; set; }
    }

    public sealed class EscalateInput
    {
        [Range(1, 4)]
        public byte Level { get; set; } = 1;
        public string? Note { get; set; }
        public string? RowVersionBase64 { get; set; }
    }

    public sealed class DowngradeRequestInput
    {
        public byte NewPriorityId { get; set; }
        public string? Reason { get; set; }
    }

    public sealed class DowngradeDecisionInput
    {
        public long RequestId { get; set; }
        public string? DecisionNote { get; set; }
        public string? RowVersionBase64 { get; set; }
    }

    public sealed class RowVersionInput
    {
        public string? RowVersionBase64 { get; set; }
    }

    public sealed class ReopenInput
    {
        [Required]
        public string Reason { get; set; } = string.Empty;

        /// <summary>The department that takes the reopened work on. Required by the approved rule; may be the ticket's current department.</summary>
        [Required, Range(1, int.MaxValue)]
        public int TargetDepartmentId { get; set; }

        public string? RowVersionBase64 { get; set; }

        /// <summary>Required when the target is Collections (see <see cref="TransferInput"/>).</summary>
        public int? CollectionsTowerId { get; set; }
        public string? CollectionsUnitRef { get; set; }
    }

    public sealed class NoteInput
    {
        public string NoteText { get; set; } = string.Empty;
    }

    public sealed class ApprovalRequestInput
    {
        public string ApprovalType { get; set; } = string.Empty;
        public string? Comment { get; set; }
    }

    public sealed class ApprovalDecisionInput
    {
        public long ApprovalId { get; set; }
        public string Decision { get; set; } = "Approve";

        /// <summary>Optional on approval; the API requires it on rejection.</summary>
        public string? Comment { get; set; }
    }

    public sealed class WorkflowEventInput
    {
        public string EventType { get; set; } = string.Empty;
        public string? Note { get; set; }
    }
}
