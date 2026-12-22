using System.Globalization;
using System.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Web.Services.Api;
using TigerCS.Web.Services.Auth;

namespace TigerCS.Web.Pages.CampaignTracking;

/// <summary>Campaign Tracking: a GET filter form, four summary cards and one row per campaign. Every figure comes from the Api; the page computes nothing.</summary>
public sealed class IndexModel(CampaignTrackingApiClient client, ViewerAccessService viewerAccess) : PageModel
{
    public CampaignTrackingRequestDto Filters { get; private set; } = new();
    public CampaignTrackingReportDto? Report { get; private set; }
    public ApiOutcome Outcome { get; private set; }
    public string? Error { get; private set; }
    public bool CanManage { get; private set; }

    public async Task OnGetAsync(DateOnly? from, DateOnly? to, int? companyId, string? emirate, int? departmentId, int? campaignId, string? channel,
        bool refresh, CancellationToken cancellationToken)
    {
        Filters = new(from, to, companyId, emirate, departmentId, campaignId, channel, refresh);
        var result = await client.GetReportAsync(Filters, cancellationToken);
        Outcome = result.Outcome;
        Error = result.Detail;
        Report = result.IsSuccess ? result.Value : null;
        var roleAllows = CampaignTrackingPolicy.HasRole(CurrentUser.FromPrincipal(User), CampaignTrackingPolicy.ManageRoles);
        CanManage = (await viewerAccess.GetAsync(cancellationToken))
            .CanReach(Domain.Modules.IdentityAndAccess.Permissions.Permissions.CampaignTrackingManage, roleAllows);
    }

    /// <summary>Export Excel: the figures of the snapshot on screen, fetched through the same authorized Api call with the same filters.</summary>
    public async Task<IActionResult> OnGetExportAsync(DateOnly? from, DateOnly? to, int? companyId, string? emirate, int? departmentId, int? campaignId,
        string? channel, Guid snapshotId, CancellationToken cancellationToken)
    {
        var result = await client.GetReportAsync(
            new(from, to, companyId, emirate, departmentId, campaignId, channel, SnapshotId: snapshotId), cancellationToken);
        if (result.Outcome == ApiOutcome.Forbidden) return Forbid();
        if (!result.IsSuccess || result.Value is null)
        {
            TempData["CampaignTrackingError"] = result.Detail ?? "The export could not be produced. Reload the report and try again.";
            return RedirectToPage(new { from = from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to = to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), companyId, emirate, departmentId, campaignId, channel });
        }

        return File(CampaignTrackingWorkbook.Write(result.Value), ReceivablesContentType, CampaignTrackingWorkbook.FileName(result.Value));
    }

    private const string ReceivablesContentType = Collections.ReceivablesWorkbook.ContentType;

    public string ExportHref()
    {
        var report = Report!;
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["handler"] = "Export";
        query["from"] = report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        query["to"] = report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (Filters.CompanyId is { } company) query["companyId"] = company.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(Filters.Emirate)) query["emirate"] = Filters.Emirate;
        if (Filters.DepartmentId is { } department) query["departmentId"] = department.ToString(CultureInfo.InvariantCulture);
        if (Filters.CampaignId is { } campaign) query["campaignId"] = campaign.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(Filters.Channel)) query["channel"] = Filters.Channel;
        query["snapshotId"] = report.SnapshotId.ToString();
        return $"/CampaignTracking?{query}";
    }

    /// <summary>Genesys's campaignStatus ("on", "forced_off", ...) as words.</summary>
    public static string StatusText(string? status) => string.IsNullOrWhiteSpace(status)
        ? "Not reported"
        : char.ToUpperInvariant(status[0]) + status[1..].Replace('_', ' ').ToLowerInvariant();

    /// <summary>A number, or why there is none. Never zero for an unknown figure.</summary>
    public static string Text(MetricCellDto cell) =>
        cell.Value is { } value ? value.ToString("N0", CultureInfo.InvariantCulture) : MetricStates.Label(cell.State);
}
