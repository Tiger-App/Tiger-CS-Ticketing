using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TigerCS.Api.OpenApi;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Application.Modules.Ticketing.Services;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Infrastructure.Modules.IdentityAndAccess.Authorization;

namespace TigerCS.Api.Controllers;

/// <summary>
/// Customer Units: every CRM customer with a Sold or Booked unit (CRM Contract = Booked), one row per customer-unit relationship, with or without tickets. Read from the local CRM
/// owner snapshot - never a CRM call - and gated by the same <c>Customers.View</c> permission as the Customers directory. A row's <c>customerKey</c> opens the existing
/// Customer Details (<c>GET api/customers/profile/{customerKey}</c>).
/// </summary>
[ApiController]
[Route("api/customer-units")]
[Authorize(Policy = PolicyNames.AuthenticatedStaff)]
[Tags(OpenApiTags.CustomerDirectory)]
[RequirePermission(Permissions.CustomersView)]
public class CustomerUnitsController(CustomerUnitsAppService customerUnits) : ControllerBase
{
    /// <summary>One page (50 rows) of customer-unit relationships, filtered by project, unit number / code, phone (any international or local form) and status (All / Booked / Sold).</summary>
    /// <response code="200">The page; <c>data.status</c> says whether the snapshot is Ready, Stale, SyncFailed, NotConfigured, NotLoaded or Unavailable.</response>
    [HttpGet]
    [ProducesResponseType<CustomerUnitsListResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] CustomerUnitsListRequestDto request, CancellationToken cancellationToken) =>
        Ok(await customerUnits.ListAsync(request, cancellationToken));

    /// <summary>The projects that hold at least one Sold or Booked unit (the Project dropdown).</summary>
    [HttpGet("projects")]
    [ProducesResponseType<CustomerUnitProjectsResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Projects(CancellationToken cancellationToken) => Ok(await customerUnits.ListProjectsAsync(cancellationToken));
}
