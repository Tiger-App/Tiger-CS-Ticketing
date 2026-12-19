using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Web.Services.Api;
using TigerCS.Web.Services.Auth;

namespace TigerCS.Web.Pages;

/// <summary>
/// Customer Units (<c>/Customers/Units</c>): every CRM customer with a Sold or Contract unit, one row per customer-unit relationship, ticket or no ticket. The list is one server-side page
/// (50 rows) of the local CRM snapshot; nothing about tickets, interactions, payments or documents is loaded here - the customer name opens the existing Customer Details
/// (<c>/Customers/crm%3A{id}</c>), which loads those only then.
/// </summary>
public sealed class CustomerUnitsModel(CustomerUnitsApiClient client, ViewerAccessService viewerAccess) : PageModel
{
    public static readonly IReadOnlyList<string> StatusOptions = ["All", "Sold", "Contract"];

    public int? ProjectId { get; private set; }
    public string? Unit { get; private set; }
    public string? Phone { get; private set; }
    public string Status { get; private set; } = "All";
    public int PageNumber { get; private set; } = 1;
    public int PageSize => CustomerUnitsAppService.DefaultPageSize;

    public ApiOutcome Outcome { get; private set; } = ApiOutcome.Success;
    public IReadOnlyList<CustomerUnitRowDto> Rows { get; private set; } = [];
    public IReadOnlyList<CustomerUnitProjectDto> Projects { get; private set; } = [];
    public int TotalCount { get; private set; }
    public CustomerUnitsDataStateDto? Data { get; private set; }

    public int TotalPages => TotalCount == 0 ? 1 : (int)Math.Ceiling(TotalCount / (double)PageSize);
    public bool HasFilters => ProjectId is not null || !string.IsNullOrWhiteSpace(Unit) || !string.IsNullOrWhiteSpace(Phone) || Status != "All";

    // "page" is a reserved Razor Pages route value (the page name), so it is bound from the query string explicitly.
    public async Task<IActionResult> OnGetAsync(int? projectId, string? unit, string? phone, string? status, [FromQuery(Name = "page")] int page, CancellationToken cancellationToken)
    {
        // Customer Units has its own permission (CustomerUnits.View: Call Center / CS Manager by role, anyone else by grant). The Api enforces the same rule; this only avoids an empty error page.
        var viewer = CurrentUser.FromPrincipal(User);
        if (!(await viewerAccess.GetAsync(cancellationToken)).HoldsEffective(Permissions.CustomerUnitsView, viewer?.Roles ?? []))
        {
            return Forbid();
        }

        ProjectId = projectId;
        Unit = string.IsNullOrWhiteSpace(unit) ? null : unit.Trim();
        Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        Status = StatusOptions.FirstOrDefault(o => string.Equals(o, status, StringComparison.OrdinalIgnoreCase)) ?? "All";
        PageNumber = page < 1 ? 1 : page;

        var projects = await client.ListProjectsAsync(cancellationToken);
        if (projects.IsSuccess && projects.Value is not null) Projects = projects.Value.Projects;

        var result = await client.ListAsync(new CustomerUnitsListRequestDto(ProjectId, Unit, Phone, Status == "All" ? null : Status, PageNumber), cancellationToken);
        Outcome = result.Outcome;
        if (result.IsSuccess && result.Value is not null)
        {
            Rows = result.Value.Items;
            TotalCount = result.Value.TotalCount;
            PageNumber = result.Value.Page;
            Data = result.Value.Data;
        }

        return Page();
    }

    /// <summary>Whether the table can be trusted to be there at all (a list with a data problem shows its message instead of "no results").</summary>
    public bool DataMissing => Data is { Status: "NotConfigured" or "NotLoaded" or "Unavailable" };

    public string PageUrl(int page)
    {
        var query = System.Web.HttpUtility.ParseQueryString(string.Empty);
        if (ProjectId is { } projectId) query["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Unit is not null) query["unit"] = Unit;
        if (Phone is not null) query["phone"] = Phone;
        if (Status != "All") query["status"] = Status;
        query["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"/Customers/Units?{query}";
    }
}
