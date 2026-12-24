using System.Globalization;
using System.Web;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.CampaignTracking;

namespace TigerCS.Web.Services.Api;

/// <summary>Calls TigerCS.Api's <c>api/campaign-tracking</c> endpoints. The Api decides who may see what; this client only relays.</summary>
public sealed class CampaignTrackingApiClient(HttpClient httpClient, ILogger<CampaignTrackingApiClient> logger) : ApiClientBase(httpClient, logger)
{
    private const string Root = "api/campaign-tracking";

    public Task<ApiResult<CampaignTrackingReportDto>> GetReportAsync(CampaignTrackingRequestDto request, CancellationToken cancellationToken)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (request.From is { } from) query["from"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (request.To is { } to) query["to"] = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (request.CompanyId is { } company) query["companyId"] = company.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(request.Emirate)) query["emirate"] = request.Emirate;
        if (request.DepartmentId is { } department) query["departmentId"] = department.ToString(CultureInfo.InvariantCulture);
        if (request.CampaignId is { } campaign) query["campaignId"] = campaign.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(request.Channel)) query["channel"] = request.Channel;
        if (request.Refresh) query["refresh"] = "true";
        if (request.SnapshotId is { } snapshot) query["snapshotId"] = snapshot.ToString();
        return GetAsync<CampaignTrackingReportDto>($"{Root}?{query}", cancellationToken);
    }

    public Task<ApiResult<CampaignConversationsDto>> GetConversationsAsync(int campaignId, DateOnly? from, DateOnly? to, string? outcome, int page,
        Guid? snapshotId, CancellationToken cancellationToken, string? search = null, bool all = false)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (from is { } f) query["from"] = f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (to is { } t) query["to"] = t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(outcome)) query["outcome"] = outcome;
        if (page > 1) query["page"] = page.ToString(CultureInfo.InvariantCulture);
        if (snapshotId is { } snapshot) query["snapshotId"] = snapshot.ToString();
        if (!string.IsNullOrWhiteSpace(search)) query["search"] = search.Trim();
        if (all) query["all"] = "true";
        return GetAsync<CampaignConversationsDto>($"{Root}/{campaignId.ToString(CultureInfo.InvariantCulture)}/conversations?{query}", cancellationToken);
    }

    public Task<ApiResult<CampaignMappingPageDto>> GetMappingsAsync(bool discover, CancellationToken cancellationToken) =>
        GetAsync<CampaignMappingPageDto>($"{Root}/mappings?discover={(discover ? "true" : "false")}", cancellationToken);

    public Task<ApiResult<object?>> AssignCompanyAsync(BulkCampaignCompanyDto request, CancellationToken cancellationToken) =>
        PutAsync<BulkCampaignCompanyDto, object?>($"{Root}/mappings/company", request, cancellationToken);

    public Task<ApiResult<object?>> MapAsync(int campaignId, UpdateCampaignMappingDto request, CancellationToken cancellationToken) =>
        PutAsync<UpdateCampaignMappingDto, object?>($"{Root}/mappings/{campaignId.ToString(CultureInfo.InvariantCulture)}", request, cancellationToken);

    public Task<ApiResult> AddCompanyAsync(SaveCampaignCompanyDto request, CancellationToken cancellationToken) =>
        PostAsync($"{Root}/companies", request, cancellationToken);

    public Task<ApiResult<object?>> UpdateCompanyAsync(int companyId, SaveCampaignCompanyDto request, CancellationToken cancellationToken) =>
        PutAsync<SaveCampaignCompanyDto, object?>($"{Root}/companies/{companyId.ToString(CultureInfo.InvariantCulture)}", request, cancellationToken);

    public Task<ApiResult<CompanyAccessPageDto>> GetAccessAsync(CancellationToken cancellationToken) =>
        GetAsync<CompanyAccessPageDto>($"{Root}/company-access", cancellationToken);

    public Task<ApiResult> GrantAccessAsync(CompanyAccessChangeDto request, CancellationToken cancellationToken) =>
        PostAsync($"{Root}/company-access", request, cancellationToken);

    public Task<ApiResult> RevokeAccessAsync(Guid employeeId, int companyId, CancellationToken cancellationToken) =>
        DeleteAsync($"{Root}/company-access/{employeeId}/{companyId.ToString(CultureInfo.InvariantCulture)}", cancellationToken);
}
