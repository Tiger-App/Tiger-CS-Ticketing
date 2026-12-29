namespace TigerCS.Domain.Modules.IdentityAndAccess.Permissions;

/// <summary>The kind of operation a permission controls. Only the actions that exist for a module are defined for it.</summary>
public enum PermissionAction
{
    View,
    Create,
    Edit,
    Delete,
    Export,
    Assign,
    Approve,
    Send,
    Reopen,
    Close,
    Resolve,
    Transfer,
    Escalate,
    Manage
}

/// <summary>
/// One grantable permission: a module (the grouping shown in the UI), the
/// action, and the stable key persisted in <c>UserPermissionOverrides</c> and
/// named on endpoints (<c>[RequirePermission]</c>). Keys are
/// <c>"&lt;Area&gt;.&lt;Action&gt;"</c> and never change once released: they are
/// stored in the database and in audit history.
/// </summary>
/// <param name="Key">Stable persisted key.</param>
/// <param name="Module">Grouping shown in the UI (<see cref="PermissionModules"/>).</param>
/// <param name="Action">What the permission controls.</param>
/// <param name="Name">Short display name.</param>
/// <param name="Description">One-line explanation shown beside the toggle.</param>
/// <param name="IsModuleGate">
/// A module gate decides whether the employee may enter a whole module at all (today: Collections). Unlike every other permission
/// - which only ever <i>adds to</i> or <i>removes from</i> what the role policies allow - a gate is enforced on its own terms: it is
/// effective only when a role baseline carries it or an administrator granted it, so "no grant" means "no access". See
/// <see cref="CollectionsAccess"/>.
/// </param>
/// <param name="EnforceEffective">
/// Evaluated on its own terms, like a module gate but for a single action rather than a whole module: the endpoint is open only to
/// callers whose role baseline carries the permission or who were explicitly granted it, and an explicit denial always refuses. Ordinary
/// permissions only adjust what the role policies already allow, which cannot express "managers and administrators, anyone else by grant"
/// on an endpoint every signed-in employee may otherwise reach (today: <see cref="Permissions.CustomersEdit"/>).
/// </param>
/// <param name="IsReserved">
/// A reserved ("administrator-only") permission can never be <i>granted</i>
/// to a user whose roles do not already carry it. These are the permissions
/// that would let the holder reset an administrator's password, create an
/// administrator, change roles or change permissions - i.e. escalate. They
/// can still be <i>denied</i>.
/// </param>
public sealed record PermissionDefinition(
    string Key,
    string Module,
    PermissionAction Action,
    string Name,
    string Description,
    bool IsReserved = false,
    bool IsModuleGate = false,
    bool EnforceEffective = false)
{
    /// <summary>True for permissions that change data (everything except <see cref="PermissionAction.View"/>); a read-only caller is never granted these.</summary>
    public bool IsMutating => Action != PermissionAction.View;
}

/// <summary>Module names, in display order.</summary>
public static class PermissionModules
{
    public const string Tickets = "Tickets";
    public const string Customers = "Customers";
    public const string Collections = "Collections / Receivables";
    public const string Campaigns = "Campaigns";
    public const string Reports = "Reports";
    public const string Dashboard = "Dashboard";
    public const string EmployeeReviews = "Employee Reviews";
    public const string Interactions = "Pending Interactions";
    public const string Administration = "Administration";

    public static readonly IReadOnlyList<string> Ordered =
    [Tickets, Customers, Collections, Campaigns, Reports, Dashboard, EmployeeReviews, Interactions, Administration];
}

/// <summary>
/// The permission keys, as constants so endpoints, tests and the role
/// baseline refer to them without string literals. The catalog is a fixed,
/// code-defined list (like <see cref="Roles"/>): adding a permission is a
/// code change and needs no migration, because only the <i>overrides</i> are
/// stored.
/// </summary>
public static class Permissions
{
    public const string TicketsView = "Tickets.View";
    public const string TicketsCreate = "Tickets.Create";
    public const string TicketsEdit = "Tickets.Edit";
    public const string TicketsAssign = "Tickets.Assign";
    public const string TicketsApprove = "Tickets.Approve";
    public const string TicketsResolve = "Tickets.Resolve";
    public const string TicketsClose = "Tickets.Close";
    public const string TicketsTransfer = "Tickets.Transfer";
    public const string TicketsTransferAny = "Tickets.TransferAny";
    public const string TicketsReopen = "Tickets.Reopen";
    public const string TicketsEscalate = "Tickets.Escalate";

    public const string CustomersView = "Customers.View";
    public const string CustomersSend = "Customers.Send";

    /// <summary>Edit a customer's phone number, project and unit from the Customers directory. Enforced on its own terms: System Administrator and CS Manager, or an explicit grant.</summary>
    public const string CustomersEdit = "Customers.Edit";

    /// <summary>View a customer's change history (who changed which personal detail, from what to what). Personal data, so enforced on its own terms: System Administrator and CS Manager, or an explicit grant.</summary>
    public const string CustomersViewHistory = "Customers.ViewHistory";

    /// <summary>Open the Customer Units list (<c>/Customers/Units</c>): every CRM customer with a Sold or Contract unit. Enforced on its own terms: Call Center (CS Agent / CS Supervisor), CS Manager and System Administrator, anyone else (for example Collections) by grant; an explicit denial always refuses.</summary>
    public const string CustomerUnitsView = "CustomerUnits.View";

    /// <summary>Module gate: may the employee use the Collections module (its pages and module-only endpoints) at all. Separate from the granular View / Edit / Send and Campaigns permissions, which still decide what they may do inside it.</summary>
    public const string CollectionsAccess = "Collections.Access";
    public const string CollectionsView = "Collections.View";
    public const string CollectionsEdit = "Collections.Edit";
    public const string CollectionsSend = "Collections.Send";

    public const string CampaignsView = "Campaigns.View";
    public const string CampaignsExport = "Campaigns.Export";

    public const string ReportsView = "Reports.View";

    /// <summary>Open the Campaign Tracking report. Which companies it shows is decided separately (cross-company roles, else per-user company access).</summary>
    public const string CampaignTrackingView = "CampaignTracking.View";

    /// <summary>Map Genesys campaigns to company, emirate and department, and maintain the campaign companies.</summary>
    public const string CampaignTrackingManage = "CampaignTracking.Manage";

    public const string DashboardView = "Dashboard.View";

    /// <summary>Open the Management Dashboard. Management, CS Manager and System Administrator hold it by role; a grant opens it for a General Manager or the Chairman/CEO only.</summary>
    public const string ManagementDashboardView = "ManagementDashboard.View";

    /// <summary>Open the Employee Reviews dashboard: customer star ratings of employees, within the caller's own scope (everyone for management, their departments for supervisors, only themselves otherwise).</summary>
    public const string EmployeeReviewsView = "EmployeeReviews.View";

    public const string InteractionsView = "Interactions.View";
    public const string InteractionsEdit = "Interactions.Edit";

    public const string AdminUsersView = "Administration.Users.View";
    public const string AdminUsersCreate = "Administration.Users.Create";
    public const string AdminUsersEdit = "Administration.Users.Edit";
    public const string AdminRolesAssign = "Administration.Roles.Assign";
    public const string AdminConfigurationView = "Administration.Configuration.View";
    public const string AdminConfigurationEdit = "Administration.Configuration.Edit";
    public const string AdminPermissionsManage = "Administration.Permissions.Manage";
}

/// <summary>The complete, ordered permission catalog.</summary>
public static class PermissionCatalog
{
    public static readonly IReadOnlyList<PermissionDefinition> All =
    [
        new(Permissions.TicketsView, PermissionModules.Tickets, PermissionAction.View, "View tickets", "Open the ticket list, ticket details, history and notes."),
        new(Permissions.TicketsCreate, PermissionModules.Tickets, PermissionAction.Create, "Create tickets", "Create a ticket from a verified customer interaction."),
        new(Permissions.TicketsEdit, PermissionModules.Tickets, PermissionAction.Edit, "Edit tickets", "Classify, add notes, change status and resolve."),
        new(Permissions.TicketsAssign, PermissionModules.Tickets, PermissionAction.Assign, "Assign tickets", "Assign or reassign a ticket to an employee (within the department scope the role allows)."),
        new(Permissions.TicketsTransfer, PermissionModules.Tickets, PermissionAction.Transfer, "Transfer tickets", "Move a ticket to another department. Never bypasses ticket visibility, status or department workflow settings."),
        new(Permissions.TicketsTransferAny, PermissionModules.Tickets, PermissionAction.Transfer, "Transfer Any Ticket",
            "Call Center employees only: transfer any open ticket, whatever its current department, to any active department, and open the ticket to do so. Separate from Accessible Departments, Reassign Ticket (Assign tickets), Manage Users and System Administrator; ticket status, Collections Tower/Unit and audit rules still apply. Needs Transfer tickets not to be denied."),
        new(Permissions.TicketsApprove, PermissionModules.Tickets, PermissionAction.Approve, "Approve requests", "Decide ticket approvals and priority-downgrade requests."),
        new(Permissions.TicketsResolve, PermissionModules.Tickets, PermissionAction.Resolve, "Resolve tickets", "Resolve a ticket. The employee a ticket is assigned to can always resolve it unless this is denied; a grant never bypasses ticket visibility, status or workflow rules."),
        new(Permissions.TicketsClose, PermissionModules.Tickets, PermissionAction.Close, "Close tickets", "Close a resolved ticket. The assigned employee can always close their own ticket unless this is denied; a grant never bypasses ticket visibility, status or workflow rules."),
        new(Permissions.TicketsReopen, PermissionModules.Tickets, PermissionAction.Reopen, "Reopen tickets", "Reopen a closed ticket (a reason is mandatory)."),
        new(Permissions.TicketsEscalate, PermissionModules.Tickets, PermissionAction.Escalate, "Escalate tickets", "Raise SLA escalations and record first responses."),

        new(Permissions.CustomersView, PermissionModules.Customers, PermissionAction.View, "View customers", "Search customers, open customer profiles, history and documents."),
        new(Permissions.CustomersSend, PermissionModules.Customers, PermissionAction.Send, "Send customer documents", "Send customer documents by e-mail / SMS."),
        new(Permissions.CustomersEdit, PermissionModules.Customers, PermissionAction.Edit, "Edit customers",
            "Correct a customer's phone number, project and unit from the Customers directory. System Administrators and CS Managers have it; anyone else needs it granted. Local to Tiger Ticketing: nothing is sent to Tiger CRM, PACT or Tasleeh and no ticket is changed.",
            EnforceEffective: true),
        new(Permissions.CustomersViewHistory, PermissionModules.Customers, PermissionAction.View, "View customer change history",
            "See who changed a customer's name, phone numbers, e-mail, details and properties, and what they were before. The history holds personal data, so System Administrators and CS Managers have it; anyone else needs it granted. Read-only: nobody can edit or delete a history entry.",
            EnforceEffective: true),

        new(Permissions.CustomerUnitsView, PermissionModules.Customers, PermissionAction.View, "View customer units",
            "Open Customer Units: every customer with a Sold or Contract unit, searchable by project, unit and phone. Call Center (CS Agents and Supervisors), CS Managers and System Administrators have it; anyone else, for example Collections staff, needs it granted. Opening a customer from the list still needs View customers.",
            EnforceEffective: true),

        new(Permissions.CollectionsAccess, PermissionModules.Collections, PermissionAction.View, "Access Collections module",
            "Open the Collections module: campaigns, receivables, review and dispatch, reconciliation, Genesys history and tower assignments. System Administrators and CS Managers always have it; anyone else needs it granted. It opens the door only: what the user can do inside still follows the View / Run / Send / Campaign permissions, and it does not affect tickets assigned to the Collections department or the Payment tab on customers and tickets.",
            IsModuleGate: true),
        new(Permissions.CollectionsView, PermissionModules.Collections, PermissionAction.View, "View collections", "Receivables, instalments, payment summaries and review runs."),
        new(Permissions.CollectionsEdit, PermissionModules.Collections, PermissionAction.Edit, "Run collections jobs", "Refresh review runs, reconciliation, suppression sweep, cancel dispatches."),
        new(Permissions.CollectionsSend, PermissionModules.Collections, PermissionAction.Send, "Send collections dispatches", "Create collections dispatches and retry admin e-mails."),

        new(Permissions.CampaignsView, PermissionModules.Campaigns, PermissionAction.View, "View campaigns", "Campaign preview."),
        new(Permissions.CampaignsExport, PermissionModules.Campaigns, PermissionAction.Export, "Export campaigns", "Export a campaign list."),

        new(Permissions.CampaignTrackingView, PermissionModules.Campaigns, PermissionAction.View, "View campaign tracking",
            "Open the Campaign Tracking report (Genesys e-mail, voice and WhatsApp campaign figures) and export it. CS Managers, General Managers, the Chairman/CEO and System Administrators see every company; anyone else needs this granted and sees only the companies given to them on the Campaign Mapping page.",
            EnforceEffective: true),
        new(Permissions.CampaignTrackingManage, PermissionModules.Campaigns, PermissionAction.Manage, "Manage campaign mapping",
            "Assign campaigns to a company, emirate and department, and maintain the campaign company list. The mapping page lists every campaign of every company (no figures). CS Managers and System Administrators have it.",
            EnforceEffective: true),

        new(Permissions.ReportsView, PermissionModules.Reports, PermissionAction.View, "View reports", "Team performance and executive reports."),

        new(Permissions.DashboardView, PermissionModules.Dashboard, PermissionAction.View, "View dashboard", "Dashboard KPIs and overview."),
        new(Permissions.ManagementDashboardView, PermissionModules.Dashboard, PermissionAction.View, "View Management Dashboard",
            "The executive Management Dashboard across every company. Management, CS Managers and System Administrators have it by role. A grant applies to a General Manager or the Chairman/CEO only; granting it to anyone else has no effect."),

        new(Permissions.EmployeeReviewsView, PermissionModules.EmployeeReviews, PermissionAction.View, "View employee reviews",
            "Customer star ratings and comments left for employees on review tablets. Management sees every employee, a supervisor the employees of their departments, anyone else only their own reviews.",
            EnforceEffective: true),

        new(Permissions.InteractionsView, PermissionModules.Interactions, PermissionAction.View, "View pending interactions", "List customer interactions waiting for a human."),
        new(Permissions.InteractionsEdit, PermissionModules.Interactions, PermissionAction.Edit, "Handle pending interactions", "Start, complete or cancel a pending interaction."),

        new(Permissions.AdminUsersView, PermissionModules.Administration, PermissionAction.View, "View users", "Open Administration → Users."),
        new(Permissions.AdminUsersCreate, PermissionModules.Administration, PermissionAction.Create, "Create users", "Create employee accounts.", IsReserved: true),
        new(Permissions.AdminUsersEdit, PermissionModules.Administration, PermissionAction.Edit, "Edit users", "Edit profile, activation, departments, password reset and unlock.", IsReserved: true),
        new(Permissions.AdminRolesAssign, PermissionModules.Administration, PermissionAction.Assign, "Assign roles", "Change the roles of an employee.", IsReserved: true),
        new(Permissions.AdminConfigurationView, PermissionModules.Administration, PermissionAction.View, "View configuration", "Departments, request types, channels, workflows, SLA and Genesys routing."),
        new(Permissions.AdminConfigurationEdit, PermissionModules.Administration, PermissionAction.Edit, "Edit configuration", "Change departments, request types, channels, workflows and routing."),
        new(Permissions.AdminPermissionsManage, PermissionModules.Administration, PermissionAction.Manage, "Manage permissions", "Open Manage Permissions and change per-user permission overrides.", IsReserved: true)
    ];

    private static readonly Dictionary<string, PermissionDefinition> ByKey =
        All.ToDictionary(p => p.Key, StringComparer.Ordinal);

    public static bool IsKnown(string key) => ByKey.ContainsKey(key);

    public static PermissionDefinition? Find(string key) => ByKey.GetValueOrDefault(key);
}
