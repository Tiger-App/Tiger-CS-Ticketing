using TigerCS.Domain.Modules.IdentityAndAccess;

namespace TigerCS.Web.Services.Auth;

/// <summary>
/// The Web-side gates on <c>/CampaignTracking</c> and its mapping page: the role baseline of <c>CampaignTracking.View</c> / <c>.Manage</c>, or an
/// explicit grant, never when denied. Display-only; the Api enforces the permissions and the company isolation.
/// </summary>
public static class CampaignTrackingPolicy
{
    public const string ViewName = "CampaignTrackingView";
    public const string ManageName = "CampaignTrackingManage";

    public static readonly string[] ViewRoles = [Roles.CsManager, Roles.GeneralManager, Roles.ChairmanCeo, Roles.SystemAdministrator, Roles.Management];

    public static readonly string[] ManageRoles = [Roles.CsManager, Roles.SystemAdministrator];

    public static bool HasRole(CurrentUser? user, string[] roles) =>
        user is not null && user.Roles.Any(r => roles.Contains(r, StringComparer.Ordinal));
}
