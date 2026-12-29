using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Claims;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages.ManagementDashboard;

/// <summary>One row of the company table: its figures and the drill-down link for each.</summary>
public sealed record ManagementRowView(ManagementCompanyStatsDto Stats, Func<ManagementMetric, string> Href);

/// <summary>One slice of the resolution chart.</summary>
public sealed record ManagementSlice(string Name, string CssClass, int Count);

/// <summary>One stacked bar: each part's width is its share of the parts' sum.</summary>
public sealed record ManagementBarView(string CssClass, IReadOnlyList<ManagementBarPart> Parts);

public sealed record ManagementBarPart(string CssClass, int Count);

/// <summary>
/// The figures one rendering of the page showed, kept so Export Excel writes exactly those rather than reading the tickets again. Held for the
/// viewer who saw them, for <see cref="Lifetime"/>.
/// </summary>
public sealed record ManagementSnapshot(string ViewerId, ManagementDashboardDto Data, string? Company, string? Emirate, int? DepartmentId)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>The campaign summary shown with these figures; set when the page loads it.</summary>
    public ManagementCampaignsView? Campaigns { get; set; }

    public static string CacheKey(Guid id) => "management-snapshot:" + id.ToString("N");
}

/// <summary>The campaigns sent in the period, with their links into Campaign Tracking.</summary>
public sealed record ManagementCampaignsView(
    ApiOutcome Outcome, string? Error, CampaignTrackingReportDto? Report, IReadOnlyList<PeriodCampaignDto> Campaigns, string ReportHref, string? Note)
{
    /// <summary>
    /// A dashboard company as campaign companies: the dashboard's companies are the campaign company rows themselves. Null = every company;
    /// "Unclassified" is a ticket concept with no campaign equivalent, so it (and an unknown key) matches none.
    /// </summary>
    public static IReadOnlyList<int>? CampaignCompanyIds(string? company, IReadOnlyList<ManagementCompanyOptionDto> companies) =>
        company is null
            ? null
            : companies.Where(c => string.Equals(c.Key, company, StringComparison.OrdinalIgnoreCase)).Select(c => c.CompanyId).ToList();

    /// <summary>The one campaign company to ask the report for, so its totals are Campaign Tracking's own; null = every company.</summary>
    public static int? ReportCompanyId(string? company, IReadOnlyList<ManagementCompanyOptionDto> companies) =>
        CampaignCompanyIds(company, companies) is [var only] ? only : null;

    /// <summary>Campaign Tracking's per-channel totals for this selection.</summary>
    public IReadOnlyList<ChannelTotalDto> Totals { get; init; } = [];

    public static ManagementCampaignsView From(ApiResult<CampaignTrackingReportDto> result, string? company,
        IReadOnlyList<ManagementCompanyOptionDto> companies, string? emirate, int? departmentId)
    {
        var ids = CampaignCompanyIds(company, companies);
        var report = result.IsSuccess ? result.Value : null;
        var campaigns = report is null
            ? []
            : PeriodCampaigns.From(report).Where(x => ids is null || (x.CompanyId is { } id && ids.Contains(id))).ToList();

        var query = new List<string>();
        if (report is not null)
        {
            query.Add($"from={report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
            query.Add($"to={report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        }

        if (ids is [var only]) query.Add($"companyId={only.ToString(CultureInfo.InvariantCulture)}");
        if (emirate is not null) query.Add($"emirate={Uri.EscapeDataString(emirate)}");
        if (departmentId is { } d) query.Add($"departmentId={d.ToString(CultureInfo.InvariantCulture)}");

        return new(result.Outcome, result.Detail, report, campaigns, "/CampaignTracking" + (query.Count == 0 ? "" : "?" + string.Join('&', query)),
            ids is { Count: 0 } ? "Campaigns have no Unclassified company." : null)
        {
            Totals = report is null || ids is { Count: 0 } ? [] : report.Totals
        };
    }

    /// <summary>The records behind one number: that campaign over the same period.</summary>
    public string RecordsHref(PeriodCampaignDto x, string outcome) =>
        $"/CampaignTracking/Details?campaignId={x.CampaignId.ToString(CultureInfo.InvariantCulture)}&outcome={outcome}"
        + $"&from={Report!.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}&to={Report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
}

/// <summary>
/// The Management Dashboard: an overall summary and one compact summary per configured company, split by department, over one UAE date range. Every figure comes from the Api, which has already
/// refused any caller outside CS Manager / General Manager / Chairman-CEO / System Administrator; this page only lays it out. The existing operational
/// Dashboard is untouched.
/// </summary>
public sealed class IndexModel(ManagementDashboardApiClient client, CampaignTrackingApiClient campaigns, IMemoryCache cache) : PageModel
{
    public Guid? SnapshotId { get; private set; }

    public string? Company { get; private set; }
    public string? Emirate { get; private set; }
    public int? DepartmentId { get; private set; }
    public DateOnly? DateFrom { get; private set; }
    public DateOnly? DateTo { get; private set; }
    public ManagementDashboardDto? Data { get; private set; }
    public ApiOutcome Outcome { get; private set; }

    /// <summary>The selected company's name (its key when the dashboard does not know it).</summary>
    public string CompanyName => Data?.CompanyOptions?.FirstOrDefault(c => string.Equals(c.Key, Company, StringComparison.OrdinalIgnoreCase))?.Name
        ?? Company ?? "All companies";

    public string DepartmentHref(string companyKey, string departmentId, ManagementMetric metric) =>
        $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(companyKey)}&metric={metric}" + PeriodQuery("&") + $"&departmentId={departmentId}";

    public bool HasFilters => DateFrom is not null || DateTo is not null || Company is not null || Emirate is not null || DepartmentId is not null;

    public string PeriodLabel => Data is null ? string.Empty : $"{Data.DateFrom:MMM d} – {Data.DateTo:MMM d, yyyy}";

    public async Task OnGetAsync(DateOnly? dateFrom, DateOnly? dateTo, string? company, string? emirate, int? departmentId,
        CancellationToken cancellationToken)
    {
        SetFilters(dateFrom, dateTo, company, emirate, departmentId);
        var result = await client.GetSummaryAsync(dateFrom, dateTo, cancellationToken, Company, DepartmentId);
        Outcome = result.Outcome;
        Data = result.IsSuccess ? result.Value : null;
        if (Data is not null)
        {
            SnapshotId = Guid.NewGuid();
            cache.Set(ManagementSnapshot.CacheKey(SnapshotId.Value), new ManagementSnapshot(ViewerKey, Data, Company, Emirate, DepartmentId), ManagementSnapshot.Lifetime);
        }
    }

    private string ViewerKey => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    private ManagementSnapshot? Snapshot(Guid? id) =>
        id is { } key && cache.TryGetValue(ManagementSnapshot.CacheKey(key), out ManagementSnapshot? found) && found!.ViewerId == ViewerKey ? found : null;

    /// <summary>
    /// Export Excel. From the page it carries the snapshot id, so the workbook holds exactly the figures on screen; if those are no longer held it
    /// refuses rather than export different ones. Without an id it reads the figures afresh.
    /// </summary>
    public async Task<IActionResult> OnGetExportAsync(DateOnly? dateFrom, DateOnly? dateTo, string? company, string? emirate, int? departmentId,
        Guid? snapshot, CancellationToken cancellationToken)
    {
        SetFilters(dateFrom, dateTo, company, emirate, departmentId);
        var shown = Snapshot(snapshot);
        var data = shown?.Data;
        if (shown is not null)
        {
            SetFilters(dateFrom, dateTo, shown.Company, shown.Emirate, shown.DepartmentId);
        }
        else if (snapshot is not null)
        {
            return new ContentResult
            {
                StatusCode = StatusCodes.Status409Conflict,
                Content = "The figures that were on screen are no longer held. Go back, press Refresh, then export again.",
                ContentType = "text/plain; charset=utf-8"
            };
        }
        else
        {
            var result = await client.GetSummaryAsync(dateFrom, dateTo, cancellationToken, Company, DepartmentId);
            if (result.Outcome == ApiOutcome.Forbidden)
            {
                return Forbid();
            }

            data = result.IsSuccess ? result.Value : null;
        }

        if (data is null)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "The Management Dashboard could not be loaded, so it could not be exported.");
        }

        var view = shown?.Campaigns;
        if (view is null)
        {
            // Chosen dates apply to campaigns too; without them Campaign Tracking's own default applies: this calendar month to today, UAE.
            var report = await campaigns.GetReportAsync(
                new CampaignTrackingRequestDto(
                    HasCustomPeriod ? data.DateFrom : null, HasCustomPeriod ? data.DateTo : null,
                    ManagementCampaignsView.ReportCompanyId(Company, data.CompanyOptions ?? []), Emirate, DepartmentId), cancellationToken);
            view = ManagementCampaignsView.From(report, Company, data.CompanyOptions ?? [], Emirate, DepartmentId);
        }

        var filters = new ManagementExportFilters(
            Company is null ? null : (data.CompanyOptions ?? []).FirstOrDefault(c => string.Equals(c.Key, Company, StringComparison.OrdinalIgnoreCase))?.Name ?? Company,
            DepartmentId is { } d ? (data.Departments ?? []).FirstOrDefault(x => x.DepartmentId == d)?.Name ?? d.ToString(CultureInfo.InvariantCulture) : null,
            Emirate);
        return File(ManagementDashboardWorkbook.Write(data, filters, view), ManagementDashboardWorkbook.ContentType, ManagementDashboardWorkbook.FileName(data));
    }

    /// <summary>
    /// The campaigns of the period, loaded after the page so a slow Genesys read never delays the ticket figures. It is the Campaign Tracking
    /// report itself, so its own permission and company isolation apply.
    /// </summary>
    public async Task<IActionResult> OnGetCampaignsAsync(DateOnly? dateFrom, DateOnly? dateTo, string? company, string? emirate, int? departmentId,
        CancellationToken cancellationToken, Guid? snapshot = null, bool refresh = false)
    {
        SetFilters(dateFrom, dateTo, company, emirate, departmentId);
        var companies = (IReadOnlyList<ManagementCompanyOptionDto>)[];
        if (Company is not null)
        {
            // Without the company list the filter cannot be applied, so nothing is shown rather than every company's campaigns.
            var structure = await client.GetStructureAsync(cancellationToken);
            companies = structure.Value?.Companies ?? [];
        }

        var result = await campaigns.GetReportAsync(
            new CampaignTrackingRequestDto(dateFrom, dateTo, ManagementCampaignsView.ReportCompanyId(Company, companies), Emirate, DepartmentId, Refresh: refresh),
            cancellationToken);
        var view = ManagementCampaignsView.From(result, Company, companies, Emirate, DepartmentId);
        if (Snapshot(snapshot) is { } shown)
        {
            shown.Campaigns = view;
        }

        return Partial("_ManagementCampaigns", view);
    }

    /// <summary>Whether the viewer chose dates. Without them the tickets show the last 30 days and the campaigns the current month.</summary>
    public bool HasCustomPeriod => DateFrom is not null || DateTo is not null;

    /// <summary>The dates a link carries on: only chosen ones, so following it and coming back never turns a default into a chosen range.</summary>
    private string PeriodQuery(string lead) => HasCustomPeriod ? AppliedDateQuery(lead) : string.Empty;

    public string CampaignsHref => "/ManagementDashboard?handler=Campaigns" + PeriodQuery("&") + FilterQuery("&", includeEmirate: true) + SnapshotQuery();

    public string ExportHref => "/ManagementDashboard?handler=Export" + PeriodQuery("&") + FilterQuery("&", includeEmirate: true) + SnapshotQuery();

    /// <summary>This page as the viewer asked for it: without dates it stays on the rolling last 30 days.</summary>
    public string RefreshHref
    {
        get
        {
            var query = (DateQuery("&") + FilterQuery("&", includeEmirate: true)).TrimStart('&');
            return query.Length == 0 ? "/ManagementDashboard" : "/ManagementDashboard?" + query;
        }
    }

    private string SnapshotQuery() => SnapshotId is { } id ? $"&snapshot={id:D}" : string.Empty;

    private void SetFilters(DateOnly? dateFrom, DateOnly? dateTo, string? company, string? emirate, int? departmentId)
    {
        DateFrom = dateFrom;
        DateTo = dateTo;
        Company = string.IsNullOrWhiteSpace(company) || string.Equals(company, ManagementCompanyKeys.All, StringComparison.OrdinalIgnoreCase) ? null : company;
        Emirate = string.IsNullOrWhiteSpace(emirate) ? null : emirate;
        DepartmentId = departmentId;
    }

    /// <summary>The drill-down into the tickets behind a number, over the range the page is showing.</summary>
    public string TicketsHref(string companyKey, ManagementMetric metric) =>
        $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(companyKey)}&metric={metric}" + PeriodQuery("&") + DepartmentQuery("&");

    /// <summary>The overall breakdowns' drill-down: the page's company filter plus one narrowing.</summary>
    public string BreakdownHref(ManagementMetric metric, string name, string value) =>
        TicketsHref(Company ?? ManagementCompanyKeys.All, metric) + $"&{name}={Uri.EscapeDataString(value)}";

    public string CompanyHref(string companyKey) =>
        $"/ManagementDashboard/Company/{Uri.EscapeDataString(companyKey)}" + FirstQuery(PeriodQuery("&") + DepartmentQuery("&"));

    private static string FirstQuery(string query) => query.Length == 0 ? query : "?" + query[1..];

    private string DepartmentQuery(string lead) => DepartmentId is { } d ? $"{lead}departmentId={d.ToString(CultureInfo.InvariantCulture)}" : string.Empty;

    private string FilterQuery(string lead, bool includeEmirate = false) =>
        (Company is null ? string.Empty : $"{lead}company={Uri.EscapeDataString(Company)}") + DepartmentQuery(lead)
        + (includeEmirate && Emirate is not null ? $"{lead}emirate={Uri.EscapeDataString(Emirate)}" : string.Empty);

    private string AppliedDateQuery(string lead) => Data is null
        ? DateQuery(lead)
        : $"{lead}dateFrom={Data.DateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}&dateTo={Data.DateTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    private string DateQuery(string lead)
    {
        var parts = new List<string>();
        if (DateFrom is { } from) parts.Add("dateFrom=" + from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (DateTo is { } to) parts.Add("dateTo=" + to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return parts.Count == 0 ? string.Empty : lead + string.Join('&', parts);
    }

    /// <summary>Text for a percentage; "N/A" when nothing was evaluated (never a misleading 0%).</summary>
    public static string Percent(double? value) => value is { } v ? v.ToString("0.#", CultureInfo.InvariantCulture) + "%" : NotAvailable;

    /// <summary>Text for a review score out of 5; "N/A" when no eligible review exists (never a misleading 0.0).</summary>
    public static string Score(double? value) => value is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) : NotAvailable;

    public const string NotAvailable = "N/A";

    public static string Count(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>The share of <paramref name="part"/> in <paramref name="total"/> as a rounded 0-100 value; null when there is no total to divide by.</summary>
    public static double? Share(int part, int total) => total > 0 ? Math.Round(part * 100d / total, 1, MidpointRounding.AwayFromZero) : null;

    /// <summary>Share text with at most one decimal ("2.4%"); "N/A" without a total.</summary>
    public static string ShareText(int part, int total) => Percent(Share(part, total));

    /// <summary>Colour tone of an SLA Breached count: green when there are none (never red), the breach red otherwise.</summary>
    public static string BreachTone(int breached) => breached > 0 ? "critical" : "success";

    public const string SlaHint =
        "Met / (Met + breach events) over finalized SLA clock cycles (First Response and Resolution) in the period - the Team Performance report's calculation.";

    /// <summary>The unclassified tickets as a share of every ticket received in the period.</summary>
    public double? UnclassifiedShare => Data is null ? null : Share(Data.Unclassified.TotalTickets, Data.Overall.TotalTickets);

    public static string LoadFailureMessage(ApiOutcome outcome) => outcome switch
    {
        ApiOutcome.Forbidden => "You do not have permission to view the Management Dashboard.",
        ApiOutcome.Unreachable or ApiOutcome.BadGateway => "Tiger Ticketing System could not reach the ticketing service.",
        _ => "The Management Dashboard could not be loaded right now. Try again in a moment."
    };
}
