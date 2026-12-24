using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;
using TigerCS.Api.OpenApi;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Infrastructure.Modules.IdentityAndAccess.Authorization;

namespace TigerCS.Api.Controllers;

/// <summary>
/// Campaign Tracking: a read-only report of Genesys Cloud e-mail, voice and WhatsApp outbound campaigns, and the mapping of those campaigns to
/// companies. Figures are limited to the caller's companies. Nothing here creates, changes, starts or sends anything in Genesys.
/// </summary>
[ApiController]
[Route("api/campaign-tracking")]
[Authorize(Policy = PolicyNames.AuthenticatedStaff)]
[Tags(OpenApiTags.Reports)]
[CampaignTrackingSchemaMissing]
public class CampaignTrackingController(CampaignTrackingAppService reports, CampaignMappingAppService mapping, ICurrentUserContext currentUser)
    : ControllerBase
{
    /// <summary>The report for a UAE date range (inclusive; default the current month to today).</summary>
    /// <remarks>
    /// A figure has a <c>value</c> only when its <c>state</c> is <c>Reported</c>; otherwise the state says why (NotVerified, NotReported,
    /// NotActivated, PermissionDenied, Unavailable, FilteredOut, NotApplicable). <c>companyId=0</c> means Unassigned. <c>refresh=true</c> reads
    /// Genesys again; <c>snapshotId</c> asks for exactly the figures of an earlier answer.
    /// </remarks>
    /// <response code="200">The report. <c>sources</c> says which Genesys reads succeeded.</response>
    /// <response code="400">Invalid dates or channel.</response>
    /// <response code="403">The caller does not have CampaignTracking.View.</response>
    /// <response code="409">The requested snapshot is no longer held.</response>
    [HttpGet]
    [RequirePermission(Permissions.CampaignTrackingView)]
    [ProducesResponseType<CampaignTrackingReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Get([FromQuery] CampaignTrackingRequestDto request, CancellationToken cancellationToken)
    {
        var result = await reports.GetReportAsync(request, new CampaignViewer(currentUser.EmployeeId, currentUser.Roles), cancellationToken);
        return result.Outcome switch
        {
            CampaignReportOutcome.Success => Ok(result.Report),
            CampaignReportOutcome.SnapshotExpired => Problem(statusCode: StatusCodes.Status409Conflict, title: "Figures expired.", detail: result.Error),
            _ => Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request.", detail: result.Error)
        };
    }

    /// <summary>The conversations behind one campaign's numbers, 50 per page, with customer, project and unit details where known.</summary>
    /// <remarks>
    /// <c>outcome</c> is all, success, failed, open (pending or unknown), machine, busy, noanswer, technical, sendfailed, pending, unknown,
    /// delivered or deliveryfailed. <c>search</c> matches customer name, phone, e-mail, project or unit; <c>all=true</c> returns every
    /// match unpaged (the Excel export). Dates and company isolation are those of the report. Contains personal data.
    /// </remarks>
    /// <response code="200">The records. <c>available=false</c> means they could not be read.</response>
    /// <response code="400">Invalid dates or outcome.</response>
    /// <response code="404">No such campaign among those the caller may see.</response>
    [HttpGet("{campaignId:int}/conversations")]
    [RequirePermission(Permissions.CampaignTrackingView)]
    [ProducesResponseType<CampaignConversationsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Conversations(int campaignId, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery] string? outcome,
        [FromQuery] Guid? snapshotId, CancellationToken cancellationToken, [FromQuery] int page = 1, [FromQuery] string? search = null,
        [FromQuery] bool all = false)
    {
        var result = await reports.GetConversationsAsync(campaignId, from, to, outcome, page, snapshotId,
            new CampaignViewer(currentUser.EmployeeId, currentUser.Roles), cancellationToken, search, all);
        return result.Outcome switch
        {
            CampaignReportOutcome.Success => Ok(result.Page),
            CampaignReportOutcome.NotFound => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found.", detail: result.Error),
            _ => Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request.", detail: result.Error)
        };
    }

    /// <summary>Every discovered campaign with its mapping. <c>discover=true</c> first reads the campaign lists from Genesys.</summary>
    [HttpGet("mappings")]
    [RequirePermission(Permissions.CampaignTrackingManage)]
    [ProducesResponseType<CampaignMappingPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mappings([FromQuery] bool discover, CancellationToken cancellationToken) =>
        Ok(await mapping.GetMappingsAsync(discover, cancellationToken));

    /// <summary>Assigns a campaign's company, emirate and department. A null company makes it Unassigned.</summary>
    [HttpPut("mappings/{campaignId:int}")]
    [RequirePermission(Permissions.CampaignTrackingManage)]
    public async Task<IActionResult> Map(int campaignId, UpdateCampaignMappingDto request, CancellationToken cancellationToken) =>
        ToResult(await mapping.MapAsync(campaignId, request, currentUser.EmployeeId, cancellationToken));

    /// <summary>Assigns one company to several campaigns, keeping each campaign's emirate and department.</summary>
    [HttpPut("mappings/company")]
    [RequirePermission(Permissions.CampaignTrackingManage)]
    public async Task<IActionResult> AssignCompany(BulkCampaignCompanyDto request, CancellationToken cancellationToken) =>
        ToResult(await mapping.AssignCompanyAsync(request, currentUser.EmployeeId, cancellationToken));

    /// <summary>Adds a campaign company.</summary>
    [HttpPost("companies")]
    [RequirePermission(Permissions.CampaignTrackingManage)]
    public async Task<IActionResult> AddCompany(SaveCampaignCompanyDto request, CancellationToken cancellationToken) =>
        ToResult(await mapping.SaveCompanyAsync(null, request, currentUser.EmployeeId, cancellationToken));

    /// <summary>Renames, activates or deactivates a campaign company.</summary>
    [HttpPut("companies/{companyId:int}")]
    [RequirePermission(Permissions.CampaignTrackingManage)]
    public async Task<IActionResult> UpdateCompany(int companyId, SaveCampaignCompanyDto request, CancellationToken cancellationToken) =>
        ToResult(await mapping.SaveCompanyAsync(companyId, request, currentUser.EmployeeId, cancellationToken));

    /// <summary>Who may see which company's campaigns (beyond the cross-company roles). Needs Manage permissions.</summary>
    [HttpGet("company-access")]
    [RequirePermission(Permissions.AdminPermissionsManage)]
    [Authorize(Policy = PolicyNames.SystemAdministrator)]
    [ProducesResponseType<CompanyAccessPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Access(CancellationToken cancellationToken) => Ok(await mapping.GetAccessAsync(cancellationToken));

    /// <summary>Lets an employee see a company's campaigns (they also need CampaignTracking.View).</summary>
    [HttpPost("company-access")]
    [RequirePermission(Permissions.AdminPermissionsManage)]
    [Authorize(Policy = PolicyNames.SystemAdministrator)]
    public async Task<IActionResult> GrantAccess(CompanyAccessChangeDto request, CancellationToken cancellationToken) =>
        ToResult(await mapping.SetAccessAsync(request, granted: true, currentUser.EmployeeId, cancellationToken));

    /// <summary>Removes an employee's access to a company's campaigns.</summary>
    [HttpDelete("company-access/{employeeId:guid}/{companyId:int}")]
    [RequirePermission(Permissions.AdminPermissionsManage)]
    [Authorize(Policy = PolicyNames.SystemAdministrator)]
    public async Task<IActionResult> RevokeAccess(Guid employeeId, int companyId, CancellationToken cancellationToken) =>
        ToResult(await mapping.SetAccessAsync(new(employeeId, companyId), granted: false, currentUser.EmployeeId, cancellationToken));

    private IActionResult ToResult(CampaignMappingResult result) => result.Outcome switch
    {
        CampaignMappingOutcome.Success => NoContent(),
        CampaignMappingOutcome.NotFound => Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found.", detail: result.Error),
        CampaignMappingOutcome.Duplicate => Problem(statusCode: StatusCodes.Status409Conflict, title: "Duplicate.", detail: result.Error),
        _ => Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request.", detail: result.Error)
    };
}

/// <summary>Names the usual cause when the tables are not there: the AddCampaignTracking migration was not applied to this database.</summary>
public sealed class CampaignTrackingSchemaMissingAttribute : ExceptionFilterAttribute
{
    private const int InvalidObjectName = 208;

    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not SqlException { Number: InvalidObjectName } exception) return;

        context.HttpContext.RequestServices.GetRequiredService<ILogger<CampaignTrackingController>>()
            .LogError(exception, "Campaign Tracking tables are missing. Apply the AddCampaignTracking migration to the database the Api uses.");
        context.Result = new ObjectResult(new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = "Database not migrated.",
            Detail = "The Campaign Tracking tables are missing. Apply the AddCampaignTracking migration to the database TigerCS.Api uses."
        }) { StatusCode = StatusCodes.Status503ServiceUnavailable };
        context.ExceptionHandled = true;
    }
}
