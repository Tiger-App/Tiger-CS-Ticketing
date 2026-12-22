using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TigerCS.Api.OpenApi;
using TigerCS.Application.Modules.CrmMessages.Dto;
using TigerCS.Application.Modules.CrmMessages.Services;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Infrastructure.Modules.IdentityAndAccess.Authorization;

namespace TigerCS.Api.Controllers;

/// <summary>
/// The Customer Details <b>Messages History</b> tab: the messages Tiger CRM has sent a customer (newest first, filtered and
/// paged by CRM) and the content of one of them.
///
/// <para>
/// Same door as the Customer Profile: signed-in staff (<c>AuthenticatedStaff</c>) holding <c>Customers.View</c>, and the customer must
/// be visible to the caller (a customer they cannot see is a 404). Nothing is stored in TigerCS: each call reads CRM through the
/// existing authenticated CRM integration (<see cref="CustomerMessagesAppService"/>). CRM being down is a 503, never an empty list.
/// </para>
/// </summary>
[ApiController]
[Route("api/customers/{customerKey}/messages")]
[Authorize(Policy = PolicyNames.AuthenticatedStaff)]
[Tags(OpenApiTags.CustomerDirectory)]
public sealed class CustomerMessagesController(CustomerMessagesAppService messages) : ControllerBase
{
    /// <summary>One page of the customer's messages, newest first.</summary>
    /// <param name="customerKey">The directory key, <c>crm:{customerId}</c>. Only CRM customers have message history.</param>
    /// <param name="type">Message type filter (CRM's own type name).</param>
    /// <param name="status">Status filter (CRM's own status name).</param>
    /// <param name="from">First day, inclusive (<c>yyyy-MM-dd</c>).</param>
    /// <param name="to">Last day, inclusive (<c>yyyy-MM-dd</c>).</param>
    /// <param name="page">1-based page (default 1).</param>
    /// <param name="pageSize">Rows per page (default 25, at most 100).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet]
    [RequirePermission(Permissions.CustomersView)]
    [ProducesResponseType<CustomerMessagesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> List(
        string customerKey, [FromQuery] string? type, [FromQuery] string? status, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken)
    {
        if (Caller() is not { } caller)
        {
            return Unauthorized();
        }

        var result = await messages.ListAsync(
            caller.EmployeeId, caller.Roles, customerKey, new CustomerMessagesRequest(type, status, from, to, page, pageSize), cancellationToken);
        return result.IsSuccess ? Ok(result.Value) : Failure(result);
    }

    /// <summary>The content of one message (an email's body, for instance). CRM confirms the message is this customer's.</summary>
    /// <param name="customerKey">The directory key, <c>crm:{customerId}</c>.</param>
    /// <param name="messageId">CRM's message id from the list.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("{messageId}/content")]
    [RequirePermission(Permissions.CustomersView)]
    [ProducesResponseType<CustomerMessageContentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetContent(string customerKey, string messageId, CancellationToken cancellationToken)
    {
        if (Caller() is not { } caller)
        {
            return Unauthorized();
        }

        var result = await messages.GetContentAsync(caller.EmployeeId, caller.Roles, customerKey, messageId, cancellationToken);
        if (!result.IsSuccess)
        {
            return Failure(result);
        }

        Response.Headers.CacheControl = "private, no-store";
        return Ok(result.Value);
    }

    private IActionResult Failure<T>(CustomerMessagesResult<T> result)
    {
        var status = result.Outcome switch
        {
            CustomerMessagesOutcome.InvalidRequest => StatusCodes.Status400BadRequest,
            CustomerMessagesOutcome.NotFound => StatusCodes.Status404NotFound,
            CustomerMessagesOutcome.SourceRejected => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status503ServiceUnavailable
        };

        var problem = Problem(
            type: $"https://tigercs.internal/problems/{(result.Code ?? "customer-messages").ToLowerInvariant().Replace('_', '-')}",
            title: "Customer messages", detail: result.Message, statusCode: status);
        if (problem.Value is ProblemDetails details)
        {
            details.Extensions["code"] = result.Code;
        }

        return problem;
    }

    private (Guid EmployeeId, IReadOnlyCollection<string> Roles)? Caller()
    {
        var idValue = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return idValue is not null && Guid.TryParse(idValue, out var employeeId)
            ? (employeeId, User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList())
            : null;
    }
}
