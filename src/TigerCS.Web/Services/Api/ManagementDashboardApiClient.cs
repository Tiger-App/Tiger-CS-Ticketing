using System.Globalization;
using System.Web;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Dto;

namespace TigerCS.Web.Services.Api;

/// <summary>Calls TigerCS.Api's <c>api/management-dashboard</c> endpoints. The Api is the authorization point (CS Manager, General Manager, Chairman/CEO, System Administrator); a 403 is surfaced as <see cref="ApiOutcome.Forbidden"/>.</summary>
public sealed class ManagementDashboardApiClient(HttpClient httpClient, ILogger<ManagementDashboardApiClient> logger)
    : ApiClientBase(httpClient, logger)
{
    public Task<ApiResult<ManagementDashboardDto>> GetSummaryAsync(DateOnly? dateFrom, DateOnly? dateTo, CancellationToken cancellationToken,
        string? company = null, int? departmentId = null) =>
        GetAsync<ManagementDashboardDto>(Path("api/management-dashboard", Filters(Dates(dateFrom, dateTo), company, departmentId)), cancellationToken);

    public Task<ApiResult<ManagementStructureDto>> GetStructureAsync(CancellationToken cancellationToken) =>
        GetAsync<ManagementStructureDto>("api/management-dashboard/structure", cancellationToken);

    public Task<ApiResult<DashboardOverviewDto>> GetCompanyAsync(string company, DateOnly? dateFrom, DateOnly? dateTo, CancellationToken cancellationToken,
        int? departmentId = null) =>
        GetAsync<DashboardOverviewDto>(Path($"api/management-dashboard/companies/{Uri.EscapeDataString(company)}",
            Filters(Dates(dateFrom, dateTo), null, departmentId)), cancellationToken);

    public Task<ApiResult<ManagementTicketsDto>> GetTicketsAsync(
        string? company, string? metric, DateOnly? dateFrom, DateOnly? dateTo, int page, int pageSize, CancellationToken cancellationToken,
        int? departmentId = null, string? source = null, string? closedBy = null, Guid? employeeId = null)
    {
        var query = Filters(Dates(dateFrom, dateTo), null, departmentId);
        if (!string.IsNullOrWhiteSpace(source)) query["source"] = source;
        if (!string.IsNullOrWhiteSpace(closedBy)) query["closedBy"] = closedBy;
        if (employeeId is { } employee) query["employeeId"] = employee.ToString();
        if (!string.IsNullOrWhiteSpace(company)) query["company"] = company;
        if (!string.IsNullOrWhiteSpace(metric)) query["metric"] = metric;
        query["page"] = page.ToString(CultureInfo.InvariantCulture);
        query["pageSize"] = pageSize.ToString(CultureInfo.InvariantCulture);
        return GetAsync<ManagementTicketsDto>(Path("api/management-dashboard/tickets", query), cancellationToken);
    }

    private static System.Collections.Specialized.NameValueCollection Filters(
        System.Collections.Specialized.NameValueCollection query, string? company, int? departmentId)
    {
        if (!string.IsNullOrWhiteSpace(company)) query["company"] = company;
        if (departmentId is { } department) query["departmentId"] = department.ToString(CultureInfo.InvariantCulture);
        return query;
    }

    private static System.Collections.Specialized.NameValueCollection Dates(DateOnly? from, DateOnly? to)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (from is DateOnly f) query["dateFrom"] = f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (to is DateOnly t) query["dateTo"] = t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return query;
    }

    private static string Path(string path, System.Collections.Specialized.NameValueCollection query) =>
        query.Count == 0 ? path : $"{path}?{query}";
}
