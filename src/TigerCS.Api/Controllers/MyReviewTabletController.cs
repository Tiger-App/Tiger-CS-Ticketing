using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TigerCS.Api.OpenApi;
using TigerCS.Application.Modules.EmployeeReviews.Dto;
using TigerCS.Application.Modules.EmployeeReviews.Services;
using TigerCS.Infrastructure.Modules.IdentityAndAccess.Authorization;

namespace TigerCS.Api.Controllers;

/// <summary>
/// Self-service rating tablet activation for Customer Service department employees, on tablets an administrator assigned to them. Nothing here
/// registers or reassigns a tablet. Every action works on the signed-in caller's own tablet: no route,
/// query or body accepts an employee id. Administrators keep <c>api/admin/employee-review-devices</c> for any employee.
/// </summary>
[ApiController]
[Route("api/employee-reviews/my-tablet")]
[Authorize(Policy = PolicyNames.AuthenticatedStaff)]
[Tags(OpenApiTags.EmployeeReviews)]
[NoPermissionRequired("Self-service on the caller's own rating tablet; Customer Service membership is checked by the service.")]
public class MyReviewTabletController(EmployeeReviewSelfActivationService selfActivation) : ControllerBase
{
    /// <summary>The caller's own tablets and whether each is activated. Never returns a code.</summary>
    /// <response code="200">The caller's tablets (empty when none is assigned to them).</response>
    /// <response code="403">The caller is not a Customer Service employee.</response>
    [HttpGet]
    [ProducesResponseType<MyReviewTabletsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (CallerId() is not { } caller)
        {
            return Unauthorized();
        }

        var result = await selfActivation.GetAsync(caller, cancellationToken);
        return result.IsSuccess ? Ok(result.Value) : Failure(result.Outcome, result.Error);
    }

    /// <summary>Generates a new 8-character activation code (24 hours, one use) for a tablet assigned to the caller.</summary>
    /// <response code="200">The code — returned once, never cached.</response>
    /// <response code="403">The caller is not a Customer Service employee.</response>
    /// <response code="404">The tablet id is not one of the caller's own, or no tablet is assigned to the caller.</response>
    /// <response code="409">Confirmation is required to replace an activated tablet, or the tablet is switched off.</response>
    /// <response code="429">Too many codes generated.</response>
    [HttpPost("activation-code")]
    [ProducesResponseType<MyActivationCodeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Generate([FromBody] GenerateMyActivationCodeRequestDto request, CancellationToken cancellationToken)
    {
        if (CallerId() is not { } caller)
        {
            return Unauthorized();
        }

        Response.Headers.CacheControl = "no-store";
        var result = await selfActivation.GenerateAsync(caller, request, cancellationToken);
        return result.IsSuccess ? Ok(result.Value) : Failure(result.Outcome, result.Error);
    }

    private ObjectResult Failure(SelfActivationOutcome outcome, string? error) => Problem(
        detail: error,
        statusCode: outcome switch
        {
            SelfActivationOutcome.NotCustomerService => StatusCodes.Status403Forbidden,
            SelfActivationOutcome.NotFound => StatusCodes.Status404NotFound,
            SelfActivationOutcome.TooManyRequests => StatusCodes.Status429TooManyRequests,
            _ => StatusCodes.Status409Conflict
        });

    private Guid? CallerId() =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
}
