using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using TigerCS.Application.Modules.IdentityAndAccess.Abstractions;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;

namespace TigerCS.Infrastructure.Modules.IdentityAndAccess.Authorization;

/// <summary>
/// The Management Dashboard's access rule (<see cref="ManagementDashboardAccess"/>). Deliberately not a <c>RequireRole</c> requirement: an
/// unrelated per-user permission grant satisfies those, so nothing widens the list.
/// </summary>
public sealed class ManagementDashboardRequirement : IAuthorizationRequirement;

public sealed class ManagementDashboardHandler(IUserPermissionOverrideRepository overrides, ManagementDashboardGrant grant)
    : AuthorizationHandler<ManagementDashboardRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ManagementDashboardRequirement requirement)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var employeeId))
        {
            return;
        }

        var roles = context.User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        var effects = await overrides.GetEffectsAsync(employeeId);
        PermissionEffect? effect = effects.TryGetValue(Permissions.ManagementDashboardView, out var found) ? found : null;
        if (ManagementDashboardAccess.IsAllowed(roles, effect))
        {
            grant.Granted = effect == PermissionEffect.Grant;
            context.Succeed(requirement);
        }
        else
        {
            // A denial holds even against the generic handlers.
            context.Fail(new AuthorizationFailureReason(this, "Management Dashboard access has not been granted to this user."));
        }
    }
}
