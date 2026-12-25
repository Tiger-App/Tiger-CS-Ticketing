using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TigerCS.Api.OpenApi;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Infrastructure.Modules.IdentityAndAccess.Authorization;

namespace TigerCS.Api.Controllers;

/// <summary>
/// The Management Dashboard: company-level summary, ticket drill-downs and the company detail. Role-only access - CS Manager, General Manager, Chairman/CEO and
/// System Administrator (<see cref="PolicyNames.ManagementDashboard"/>) - enforced by the policy here AND again inside the application service, for every
/// endpoint including the drill-downs the Excel export and the pages rely on. Read-only: nothing here changes a ticket.
/// </summary>
[ApiController]
[Route("api/management-dashboard")]
[Authorize(Policy = PolicyNames.ManagementDashboard)]
[Tags(OpenApiTags.Dashboard)]
[NoPermissionRequired("Role-gated by design: CS Manager, General Manager, Chairman/CEO and System Administrator only (the ManagementDashboard policy); a per-user permission grant must never widen it.")]
public class ManagementDashboardController(ManagementDashboardAppService service) : ControllerBase
{
    /// <summary>The overall summary and one summary per configured company, split by department, for a UAE date range (default: the last 30 days).</summary>
    /// <response code="200">The summary. Overall equals the companies plus Unclassified.</response>
    /// <response code="403">The caller is not CS Manager, General Manager, Chairman/CEO or System Administrator.</response>
    /// <response code="422">The company is not valid.</response>
    [HttpGet]
    [ProducesResponseType<ManagementDashboardDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetSummary([FromQuery] ManagementDashboardRequestDto request, CancellationToken cancellationToken) =>
        ToActionResult(await service.GetAsync(GetRoles(), request, cancellationToken));

    /// <summary>The tickets behind one number: a group - TigerProperties, Tasleeh, Leasing - (or Unclassified, or all) and a metric (Total, Open, Closed, SlaBreached, ClosedByHuman, ClosedByAi, CreatedThenClosed), optionally narrowed by department, source channel, closing actor or closing employee.</summary>
    /// <response code="200">A page of tickets.</response>
    /// <response code="403">Not a management caller.</response>
    /// <response code="422">The company, metric, source or closedBy value is not valid.</response>
    [HttpGet("tickets")]
    [ProducesResponseType<ManagementTicketsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetTickets([FromQuery] ManagementTicketsRequestDto request, CancellationToken cancellationToken) =>
        ToActionResult(await service.GetTicketsAsync(GetRoles(), request, cancellationToken));

    /// <summary>The configured companies and the departments that can be filtered on.</summary>
    /// <response code="200">The filter options.</response>
    /// <response code="403">The caller is not a management role.</response>
    [HttpGet("structure")]
    [ProducesResponseType<ManagementStructureDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStructure(CancellationToken cancellationToken) =>
        ToActionResult(await service.GetStructureAsync(GetRoles(), cancellationToken));

    /// <summary>One company's detailed dashboard: the operational dashboard's figures and breakdowns narrowed to that company (or Unclassified).</summary>
    /// <response code="200">The company overview.</response>
    /// <response code="403">Not a management caller.</response>
    /// <response code="422">The company is not valid.</response>
    [HttpGet("companies/{company}")]
    [ProducesResponseType<DashboardOverviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetCompany(string company, [FromQuery] ManagementDashboardRequestDto request, CancellationToken cancellationToken)
    {
        var employeeId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(employeeId, out var callerId))
        {
            return Unauthorized();
        }

        return ToActionResult(await service.GetCompanyOverviewAsync(callerId, GetRoles(), company, request, cancellationToken));
    }

    private IActionResult ToActionResult<T>(ManagementDashboardResult<T> result) where T : class => result.Outcome switch
    {
        ManagementDashboardOutcome.Success => Ok(result.Value),
        ManagementDashboardOutcome.Forbidden => Forbid(),
        _ => Problem(
            type: "https://tigercs.internal/problems/management-dashboard-invalid-request",
            title: "Invalid Management Dashboard request",
            detail: "The company must be a configured company key or Unclassified, the metric one of Total, Open, Closed, SlaBreached, ClosedByHuman, ClosedByAi, CreatedThenClosed, Reviewed, NotReviewed, ReviewScore, ClosedByOther, AwaitingClosure, the source a channel id or 'none', and closedBy one of Human, Ai, Customer, System, Unknown.",
            statusCode: StatusCodes.Status422UnprocessableEntity)
    };

    private IReadOnlyCollection<string> GetRoles() => User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray();
}
