using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages;

/// <summary>
/// Customer Units (<c>/Customers/Units</c>): every CRM customer with a Sold or Booked unit, one row per customer-unit relationship, ticket or no ticket. The list is one server-side page
/// (50 rows) of the local CRM snapshot; nothing about tickets, interactions, payments or documents is loaded here - the customer name opens the existing Customer Details
/// (<c>/Customers/crm%3A{id}</c>), which loads those only then.
/// </summary>
public sealed class CustomerUnitsModel(CustomerUnitsApiClient client) : PageModel
{
    public int? ProjectId { get; private set; }
    public string? Unit { get; private set; }
    public string? Phone { get; private set; }
    /// <summary>The selected CRM status id; null = All Statuses (the default).</summary>
    public int? LeadStatus { get; private set; }
    public int PageNumber { get; private set; } = 1;
    public int PageSize => CustomerUnitsAppService.DefaultPageSize;

    public ApiOutcome Outcome { get; private set; } = ApiOutcome.Success;
    public IReadOnlyList<CustomerUnitRowDto> Rows { get; private set; } = [];
    public IReadOnlyList<CustomerUnitProjectDto> Projects { get; private set; } = [];
    /// <summary>The CRM statuses present in the snapshot - the dropdown is built from them, never hard-coded.</summary>
    public IReadOnlyList<CustomerUnitStatusDto> Statuses { get; private set; } = [];
    public int TotalCount { get; private set; }
    public CustomerUnitsDataStateDto? Data { get; private set; }

    public int TotalPages => TotalCount == 0 ? 1 : (int)Math.Ceiling(TotalCount / (double)PageSize);
    public bool HasFilters => ProjectId is not null || !string.IsNullOrWhiteSpace(Unit) || !string.IsNullOrWhiteSpace(Phone) || LeadStatus is not null;

    // "page" is a reserved Razor Pages route value (the page name), so it is bound from the query string explicitly.
    public async Task OnGetAsync(int? projectId, string? unit, string? phone, int? leadStatus, [FromQuery(Name = "page")] int page, CancellationToken cancellationToken)
    {
        ProjectId = projectId;
        Unit = string.IsNullOrWhiteSpace(unit) ? null : unit.Trim();
        Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        LeadStatus = leadStatus;
        PageNumber = page < 1 ? 1 : page;

        var projects = await client.ListProjectsAsync(cancellationToken);
        if (projects.IsSuccess && projects.Value is not null) Projects = projects.Value.Projects;

        var statuses = await client.ListStatusesAsync(cancellationToken);
        if (statuses.IsSuccess && statuses.Value is not null) Statuses = statuses.Value.Statuses;

        var result = await client.ListAsync(new CustomerUnitsListRequestDto(ProjectId, Unit, Phone, LeadStatus, PageNumber), cancellationToken);
        Outcome = result.Outcome;
        if (result.IsSuccess && result.Value is not null)
        {
            Rows = result.Value.Items;
            TotalCount = result.Value.TotalCount;
            PageNumber = result.Value.Page;
            Data = result.Value.Data;
        }
    }

    /// <summary>Whether the table can be trusted to be there at all (a list with a data problem shows its message instead of "no results").</summary>
    public bool DataMissing => Data is { Status: "NotConfigured" or "NotLoaded" or "Unavailable" };

    public string PageUrl(int page)
    {
        var query = System.Web.HttpUtility.ParseQueryString(string.Empty);
        if (ProjectId is { } projectId) query["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Unit is not null) query["unit"] = Unit;
        if (Phone is not null) query["phone"] = Phone;
        if (LeadStatus is { } leadStatus) query["leadStatus"] = leadStatus.ToString(System.Globalization.CultureInfo.InvariantCulture);
        query["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"/Customers/Units?{query}";
    }
}
