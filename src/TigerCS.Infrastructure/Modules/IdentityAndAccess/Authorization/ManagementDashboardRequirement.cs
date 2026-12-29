using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using TigerCS.Application.Modules.ManagementDashboard;

namespace TigerCS.Infrastructure.Modules.IdentityAndAccess.Authorization;

/// <summary>
/// The Management Dashboard's role rule (<see cref="ManagementDashboardAccess"/>: Management and CS Manager). Deliberately not a
/// <c>RequireRole</c> requirement: a per-user permission grant satisfies those, and <see cref="SystemAdministratorOverrideHandler"/>
/// skips this type, so nothing widens the list.
/// </summary>
public sealed class ManagementDashboardRequirement : IAuthorizationRequirement;

public sealed class ManagementDashboardHandler : AuthorizationHandler<ManagementDashboardRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ManagementDashboardRequirement requirement)
    {
        if (ManagementDashboardAccess.IsAllowed(context.User.FindAll(ClaimTypes.Role).Select(c => c.Value)))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
