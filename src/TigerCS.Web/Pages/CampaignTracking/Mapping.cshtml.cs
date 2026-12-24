using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages.CampaignTracking;

/// <summary>Campaign Mapping: every discovered campaign with its company, emirate and department; the campaign companies; and (System Administrator) company access.</summary>
public sealed class MappingModel(CampaignTrackingApiClient client) : PageModel
{
    public CampaignMappingPageDto? Data { get; private set; }
    public CompanyAccessPageDto? Access { get; private set; }
    public ApiOutcome Outcome { get; private set; }

    [TempData] public string? Message { get; set; }
    [TempData] public string? Error { get; set; }

    public async Task OnGetAsync(bool discover, CancellationToken cancellationToken)
    {
        var result = await client.GetMappingsAsync(discover, cancellationToken);
        Outcome = result.Outcome;
        Data = result.IsSuccess ? result.Value : null;
        if (Data is not null && User.IsInRole(Roles.SystemAdministrator))
        {
            var access = await client.GetAccessAsync(cancellationToken);
            Access = access.IsSuccess ? access.Value : null;
        }
    }

    public async Task<IActionResult> OnPostMapAsync(int campaignId, int? companyId, string? emirate, int? departmentId, CancellationToken cancellationToken)
    {
        var result = await client.MapAsync(campaignId, new(companyId, emirate, departmentId), cancellationToken);
        return Done(result.IsSuccess, "Mapping saved.", result.Detail);
    }

    public async Task<IActionResult> OnPostAssignAsync(int[] campaignIds, int? companyId, string? emirate, int? departmentId,
        CancellationToken cancellationToken)
    {
        if (campaignIds.Length == 0) return Done(false, "", "Tick at least one campaign.");
        if (companyId is not { } company) return Done(false, "", "Choose the company to assign.");
        var result = await client.AssignCompanyAsync(new(campaignIds, company, emirate, departmentId), cancellationToken);
        return Done(result.IsSuccess, $"Company assigned to {campaignIds.Length} campaign(s).", result.Detail);
    }

    public async Task<IActionResult> OnPostAddCompanyAsync(string? name, CancellationToken cancellationToken)
    {
        var result = await client.AddCompanyAsync(new(name ?? ""), cancellationToken);
        return Done(result.IsSuccess, "Company added.", result.Detail);
    }

    public async Task<IActionResult> OnPostUpdateCompanyAsync(int companyId, string? name, bool isActive, CancellationToken cancellationToken)
    {
        var result = await client.UpdateCompanyAsync(companyId, new(name ?? "", isActive), cancellationToken);
        return Done(result.IsSuccess, "Company saved.", result.Detail);
    }

    public async Task<IActionResult> OnPostGrantAsync(Guid employeeId, int companyId, CancellationToken cancellationToken)
    {
        var result = await client.GrantAccessAsync(new(employeeId, companyId), cancellationToken);
        return Done(result.IsSuccess, "Access added.", result.Detail);
    }

    public async Task<IActionResult> OnPostRevokeAsync(Guid employeeId, int companyId, CancellationToken cancellationToken)
    {
        var result = await client.RevokeAccessAsync(employeeId, companyId, cancellationToken);
        return Done(result.IsSuccess, "Access removed.", result.Detail);
    }

    private IActionResult Done(bool success, string message, string? detail)
    {
        if (success) Message = message;
        else Error = detail ?? "The change could not be saved.";
        return RedirectToPage("/CampaignTracking/Mapping");
    }
}
