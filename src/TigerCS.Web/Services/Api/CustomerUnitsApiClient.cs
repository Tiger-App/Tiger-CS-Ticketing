using System.Globalization;
using System.Web;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.Ticketing.Dto;

namespace TigerCS.Web.Services.Api;

/// <summary>Calls TigerCS.Api's Customer Units read (<c>GET api/customer-units</c>, <c>GET api/customer-units/projects</c>): the local CRM snapshot, never a CRM call.</summary>
public sealed class CustomerUnitsApiClient(HttpClient httpClient, ILogger<CustomerUnitsApiClient> logger) : ApiClientBase(httpClient, logger)
{
    public Task<ApiResult<CustomerUnitsListResultDto>> ListAsync(CustomerUnitsListRequestDto request, CancellationToken cancellationToken)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (request.ProjectId is { } projectId) query["projectId"] = projectId.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(request.Unit)) query["unit"] = request.Unit;
        if (!string.IsNullOrWhiteSpace(request.Phone)) query["phone"] = request.Phone;
        if (!string.IsNullOrWhiteSpace(request.Status)) query["status"] = request.Status;
        query["page"] = request.Page.ToString(CultureInfo.InvariantCulture);
        return GetAsync<CustomerUnitsListResultDto>($"api/customer-units?{query}", cancellationToken);
    }

    public Task<ApiResult<CustomerUnitProjectsResultDto>> ListProjectsAsync(CancellationToken cancellationToken) =>
        GetAsync<CustomerUnitProjectsResultDto>("api/customer-units/projects", cancellationToken);
}
