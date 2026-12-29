using static TigerCS.Domain.Modules.IdentityAndAccess.Permissions.Permissions;

namespace TigerCS.Domain.Modules.IdentityAndAccess.Permissions;

/// <summary>
/// The permissions each fixed role carries <i>before</i> any per-user
/// override - the baseline "Effective permissions" starts from. It restates
/// what the existing role policies and the permission matrix
/// (Solution-Analysis.md section 4.1, <c>PolicyNames</c>) already allow; it
/// does not widen any role. System Administrator holds every permission
/// (ADR-0024). The read-only roles (<see cref="Roles.ReadOnly"/>) hold view
/// permissions only.
///
/// <para>
/// A user holding several roles gets the union of their baselines. The
/// baseline is a description of entitlement; the existing role policies and
/// the application services' business rules (department scope, status
/// rules, ownership) keep deciding what a request may do on top of it.
/// </para>
/// </summary>
public static class RolePermissionDefaults
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Map =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            // Each list restates the role sets the existing services already enforce
            // (TicketRoleSets, SlaRoleSets, PolicyNames). Ownership-based rights (the assigned employee
            // may resolve / close / work their own ticket) are ticket-level and are not role baselines.
            [Roles.CsAgent] = Set(
                TicketsView, TicketsCreate, TicketsEdit, TicketsTransfer, TicketsClose, TicketsReopen, TicketsEscalate,
                CustomersView, CustomersSend, CustomerUnitsView, CollectionsView, CampaignsView, DashboardView,
                InteractionsView, InteractionsEdit, EmployeeReviewsView),
            [Roles.CsSupervisor] = Set(
                TicketsView, TicketsCreate, TicketsEdit, TicketsAssign, TicketsTransfer, TicketsClose, TicketsReopen, TicketsEscalate,
                CustomersView, CustomersSend, CustomerUnitsView, CollectionsView, CollectionsSend, CampaignsView, DashboardView,
                InteractionsView, InteractionsEdit, EmployeeReviewsView),
            [Roles.DepartmentEmployee] = Set(
                TicketsView, TicketsEdit, TicketsResolve, TicketsApprove, TicketsEscalate, CustomersView, DashboardView),
            [Roles.DepartmentHead] = Set(
                TicketsView, TicketsEdit, TicketsAssign, TicketsResolve, TicketsApprove, TicketsEscalate,
                CustomersView, DashboardView),
            [Roles.CsManager] = Set(
                TicketsView, TicketsEdit, TicketsAssign, TicketsTransfer, TicketsTransferAny, TicketsApprove, TicketsClose, TicketsReopen, TicketsEscalate,
                CustomersView, CustomersSend, CustomersEdit, CustomersViewHistory, CustomerUnitsView, Permissions.CollectionsAccess, CollectionsView, CollectionsEdit, CollectionsSend,
                CampaignsView, CampaignsExport, ReportsView, DashboardView, InteractionsView, InteractionsEdit, EmployeeReviewsView,
                CampaignTrackingView, CampaignTrackingManage, ManagementDashboardView),
            [Roles.GeneralManager] = Set(
                TicketsView, TicketsEdit, TicketsApprove, TicketsEscalate,
                CustomersView, CollectionsView, CampaignsView, CampaignsExport, ReportsView, DashboardView, EmployeeReviewsView, CampaignTrackingView),
            [Roles.ChairmanCeo] = Set(
                TicketsView, CustomersView, CollectionsView, CampaignsView, ReportsView, DashboardView, EmployeeReviewsView, CampaignTrackingView),
            // ReportsRead (the API policy) admits CS Manager, General Manager and Chairman/CEO only, so Reporting User has no Reports.View
            // baseline even though its role description mentions reports; granting it is the supported way to open reports for that role.
            [Roles.ReportingUser] = Set(DashboardView),
            // Monitoring and reporting only: view permissions, nothing that sends, edits or assigns.
            [Roles.Management] = Set(TicketsView, DashboardView, ReportsView, CampaignTrackingView, ManagementDashboardView),
            [Roles.SystemAdministrator] = Set([.. PermissionCatalog.All.Select(p => p.Key)])
        };

    private static IReadOnlySet<string> Set(params string[] keys) =>
        new HashSet<string>(keys, StringComparer.Ordinal);

    /// <summary>The baseline of one role; empty for an unknown role name.</summary>
    public static IReadOnlySet<string> ForRole(string role) =>
        Map.TryGetValue(role, out var set) ? set : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The union of the baselines of the given roles.</summary>
    public static IReadOnlySet<string> ForRoles(IEnumerable<string> roles)
    {
        var union = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            union.UnionWith(ForRole(role));
        }

        return union;
    }
}
