using Microsoft.AspNetCore.Authorization;
using TigerCS.Application.Modules.ManagementDashboard;

namespace TigerCS.Web.Services.Auth;

/// <summary>
/// The Web-side gate on <c>/ManagementDashboard</c> and its navigation item: CS Manager, General Manager, Chairman/CEO and System Administrator - the same role list the
/// Api's <c>ManagementDashboard</c> policy and <c>ManagementDashboardAppService</c> enforce. Role-only: no per-user permission grant opens it. The Api is the
/// enforcement point; this decides only what the Web renders, so a refused call shows the Api's 403 as "no permission", never someone else's data.
/// </summary>
public static class ManagementDashboardPolicy
{
    public const string Name = "ManagementDashboard";

    public static bool AppliesTo(CurrentUser? user) => user is not null && ManagementDashboardAccess.IsAllowed(user.Roles);

    public static void Configure(AuthorizationPolicyBuilder policy) =>
        policy.RequireAuthenticatedUser().RequireRole(ManagementDashboardAccess.AllowedRoles);
}
