using System.Web;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;

namespace TigerCS.Web.Services.Api;

/// <summary>Calls TigerCS.Api's <c>api/users</c> and <c>api/departments</c> endpoints.</summary>
public sealed class UsersApiClient(HttpClient httpClient, ILogger<UsersApiClient> logger) : ApiClientBase(httpClient, logger)
{
    public Task<ApiResult<CurrentUserResponseDto>> GetMeAsync(CancellationToken cancellationToken) =>
        GetAsync<CurrentUserResponseDto>("api/users/me", cancellationToken);

    /// <summary>
    /// The only member-listing endpoint the Api exposes. There is no
    /// department-name or employee-name lookup by id — see the contract
    /// gaps documented in the PR description — so this is used as a
    /// best-effort resolver: page through a department's members looking
    /// for one specific employee id.
    /// </summary>
    public Task<ApiResult<PagedResultDto<DepartmentUserDto>>> GetDepartmentUsersAsync(
        int departmentId, int page, int pageSize, CancellationToken cancellationToken, bool assignableOnly = false)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["activeOnly"] = "true";
        if (assignableOnly)
        {
            // An assignment dropdown never offers a service / integration account (the Api enforces the same rule on every assignment).
            query["assignableOnly"] = "true";
        }

        query["page"] = page.ToString();
        query["pageSize"] = pageSize.ToString();

        return GetAsync<PagedResultDto<DepartmentUserDto>>($"api/departments/{departmentId}/users?{query}", cancellationToken);
    }

    /// <summary>
    /// The cross-department assignee directory (<c>GET api/users/assignable</c>,
    /// CS Manager and above): every active employee with roles and all their
    /// department memberships. A failed call is reported as its outcome —
    /// never flattened into an empty list.
    /// </summary>
    public Task<ApiResult<IReadOnlyList<AssignableUserDto>>> GetAssignableUsersAsync(CancellationToken cancellationToken) =>
        GetAsync<IReadOnlyList<AssignableUserDto>>("api/users/assignable", cancellationToken);
}
