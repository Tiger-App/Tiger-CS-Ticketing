using Microsoft.AspNetCore.Authorization;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;

namespace TigerCS.Web.Services.Auth;

/// <summary>
/// The Web-side gate on <c>/ManagementDashboard</c> and its navigation item - the rule the Api enforces (<see cref="ManagementDashboardAccess"/>).
/// The Api is the enforcement point; this decides only what the Web renders.
/// </summary>
public static class ManagementDashboardPolicy
{
    public const string Name = "ManagementDashboard";

    /// <summary>The navigation item: Management, CS Manager and System Administrator (whom a denial does not restrict). A granted role reaches the page by its address.</summary>
    public static bool ShowsInNavigation(CurrentUser? user, ViewerPermissions access) =>
        user is not null && user.Roles.Any(ManagementDashboardAccess.NavigationRoles.Contains)
        && (user.Roles.Contains(Roles.SystemAdministrator) || !access.IsDenied(Permissions.ManagementDashboardView));

    public static void Configure(AuthorizationPolicyBuilder policy) =>
        policy.RequireAuthenticatedUser().AddRequirements(new ManagementDashboardPageRequirement());
}

public sealed class ManagementDashboardPageRequirement : IAuthorizationRequirement;

public sealed class ManagementDashboardPageHandler(ViewerAccessService access) : AuthorizationHandler<ManagementDashboardPageRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ManagementDashboardPageRequirement requirement)
    {
        if (CurrentUser.FromPrincipal(context.User) is not { } user) { return; }
        var permissions = await access.GetAsync();
        PermissionEffect? effect = permissions.IsDenied(Permissions.ManagementDashboardView) ? PermissionEffect.Deny
            : permissions.Granted.Contains(Permissions.ManagementDashboardView) ? PermissionEffect.Grant : null;
        if (ManagementDashboardAccess.IsAllowed(user.Roles, effect)) { context.Succeed(requirement); }
    }
}
