using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages.ManagementDashboard;

/// <summary>One block of figures: the stats, an id prefix for unique SVG ids, the company key its links drill into (null = every company), the link builder and, for a company card, its View Details link.</summary>
public sealed record ManagementStatsView(
    ManagementCompanyStatsDto Stats, string IdPrefix, string? CompanyKey, Func<string, ManagementMetric, string> TicketsHref, string? DetailsHref = null,
    Func<string, string, ManagementMetric, string>? DepartmentHref = null);

/// <summary>One company-and-channel row of the Latest Campaign Summary with its links into Campaign Tracking.</summary>
public sealed record ManagementCampaignsView(
    ApiOutcome Outcome, string? Error, CampaignTrackingReportDto? Report, IReadOnlyList<LatestCampaignExecutionDto> Latest, string ReportHref, string? Note)
{
    /// <summary>
    /// A dashboard company as campaign companies: the dashboard's companies are the campaign company rows themselves. Null = every company;
    /// "Unclassified" is a ticket concept with no campaign equivalent, so it (and an unknown key) matches none.
    /// </summary>
    public static IReadOnlyList<int>? CampaignCompanyIds(string? company, IReadOnlyList<ManagementCompanyOptionDto> companies) =>
        company is null
            ? null
            : companies.Where(c => string.Equals(c.Key, company, StringComparison.OrdinalIgnoreCase)).Select(c => c.CompanyId).ToList();

    public static ManagementCampaignsView From(ApiResult<CampaignTrackingReportDto> result, string? company,
        IReadOnlyList<ManagementCompanyOptionDto> companies, string? emirate, int? departmentId)
    {
        var ids = CampaignCompanyIds(company, companies);
        var report = result.IsSuccess ? result.Value : null;
        var latest = report is null
            ? []
            : LatestCampaignExecutions.From(report).Where(x => ids is null || (x.CompanyId is { } id && ids.Contains(id))).ToList();

        var query = new List<string>();
        if (report is not null)
        {
            query.Add($"from={report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
            query.Add($"to={report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        }

        if (ids is [var only]) query.Add($"companyId={only.ToString(CultureInfo.InvariantCulture)}");
        if (emirate is not null) query.Add($"emirate={Uri.EscapeDataString(emirate)}");
        if (departmentId is { } d) query.Add($"departmentId={d.ToString(CultureInfo.InvariantCulture)}");

        return new(result.Outcome, result.Detail, report, latest, "/CampaignTracking" + (query.Count == 0 ? "" : "?" + string.Join('&', query)),
            ids is { Count: 0 } ? "Campaigns have no Unclassified company." : null);
    }

    /// <summary>The records behind one number: that campaign on that sending day only.</summary>
    public static string RecordsHref(LatestCampaignExecutionDto x, string outcome)
    {
        var day = x.SendingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"/CampaignTracking/Details?campaignId={x.CampaignId.ToString(CultureInfo.InvariantCulture)}&outcome={outcome}&from={day}&to={day}";
    }
}

/// <summary>The Management Dashboard's small glyphs (24 x 24, stroke = currentColor), in the same line style as the operational Dashboard's.</summary>
public static class ManagementIcons
{
    private const string Stroke = "stroke=\"currentColor\" stroke-width=\"1.8\" stroke-linecap=\"round\" stroke-linejoin=\"round\"";

    private static string P(string d) => $"<path d=\"{d}\" {Stroke}/>";

    public static readonly string Received = P("M4 13l2.5-7h11L20 13v6H4v-6Z") + P("M4 13h4.5l1 2h5l1-2H20");
    public static readonly string Closed = $"<circle cx=\"12\" cy=\"12\" r=\"9\" {Stroke}/>" + P("M8 12.5l2.7 2.7L16 9.5");
    public static readonly string Open = P("M4 6h16M4 12h16M4 18h10");
    public static readonly string SlaCompliance = P("M12 3l7 3v5.5c0 4.2-2.9 7.7-7 9.5-4.1-1.8-7-5.3-7-9.5V6l7-3Z") + P("M9 12l2 2 4-4");
    public static readonly string Breached = P("M12 9v4M12 17h.01M10.3 3.9 2.5 18a1.6 1.6 0 0 0 1.4 2.4h16.2a1.6 1.6 0 0 0 1.4-2.4L13.7 3.9a1.6 1.6 0 0 0-2.8 0Z");
    public static readonly string BreachedNone = $"<circle cx=\"12\" cy=\"12\" r=\"9\" {Stroke}/>" + P("M8 12.5l2.7 2.7L16 9.5");
    public static readonly string Star = P("M12 3.5l2.6 5.3 5.9.9-4.3 4.1 1 5.8L12 16.9 6.8 19.6l1-5.8-4.3-4.1 5.9-.9L12 3.5Z");
    public static readonly string StarOutline = P("M12 3.5l2.6 5.3 5.9.9-4.3 4.1 1 5.8L12 16.9 6.8 19.6l1-5.8-4.3-4.1 5.9-.9L12 3.5Z").Replace("/>", " stroke-dasharray=\"2.4 2.4\"/>");
    public static readonly string Human = $"<circle cx=\"12\" cy=\"8\" r=\"4\" {Stroke}/>" + P("M4 20c1.8-3.2 4.5-5 8-5s6.2 1.8 8 5");
    public static readonly string Ai = $"<rect x=\"5\" y=\"8\" width=\"14\" height=\"10\" rx=\"3\" {Stroke}/>" + P("M12 8V4.5M9.5 12.5h.01M14.5 12.5h.01M9.5 15.5h5");
    public static readonly string Info = $"<circle cx=\"12\" cy=\"12\" r=\"9\" {Stroke}/>" + P("M12 11v5M12 8h.01");
    public static readonly string Arrow = P("M5 12h14M13 6l6 6-6 6");
    public static readonly string Download = P("M12 4v11M7 11l5 5 5-5M5 20h14");
    public static readonly string Tag = P("M20 13l-7 7-9-9V4h7l9 9Z") + P("M8.5 8.5h.01");

    /// <summary>The accent tone (an existing <c>tone-*</c> class) and monogram of each group; the semantic tones stay reserved for status.</summary>
    public static (string Tone, string Mark) Company(string key) => key switch
    {
        "TigerProperties" => ("tone-brand", "TP"),
        "Tasleeh" => ("tone-progress", "T"),
        "Sabeel" => ("tone-secondary", "S"),
        "Hirmas" => ("tone-info", "H"),
        _ => ("tone-neutral", "?")
    };
}

/// <summary>
/// The Management Dashboard: an overall summary and one compact summary per configured company, split by department, over one UAE date range. Every figure comes from the Api, which has already
/// refused any caller outside CS Manager / General Manager / Chairman-CEO / System Administrator; this page only lays it out. The existing operational
/// Dashboard is untouched.
/// </summary>
public sealed class IndexModel(ManagementDashboardApiClient client, CampaignTrackingApiClient campaigns) : PageModel
{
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
        $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(companyKey)}&metric={metric}" + AppliedDateQuery("&") + $"&departmentId={departmentId}";

    public bool HasFilters => DateFrom is not null || DateTo is not null || Company is not null || Emirate is not null || DepartmentId is not null;

    public string PeriodLabel => Data is null ? string.Empty : $"{Data.DateFrom:MMM d} – {Data.DateTo:MMM d, yyyy}";

    public async Task OnGetAsync(DateOnly? dateFrom, DateOnly? dateTo, string? company, string? emirate, int? departmentId,
        CancellationToken cancellationToken)
    {
        SetFilters(dateFrom, dateTo, company, emirate, departmentId);
        var result = await client.GetSummaryAsync(dateFrom, dateTo, cancellationToken, Company, DepartmentId);
        Outcome = result.Outcome;
        Data = result.IsSuccess ? result.Value : null;
    }

    /// <summary>Export Excel: the same figures for the same filters, fetched through the same authorized Api calls.</summary>
    public async Task<IActionResult> OnGetExportAsync(DateOnly? dateFrom, DateOnly? dateTo, string? company, string? emirate, int? departmentId,
        CancellationToken cancellationToken)
    {
        SetFilters(dateFrom, dateTo, company, emirate, departmentId);
        var result = await client.GetSummaryAsync(dateFrom, dateTo, cancellationToken, Company, DepartmentId);
        if (result.Outcome == ApiOutcome.Forbidden)
        {
            return Forbid();
        }

        if (!result.IsSuccess || result.Value is null)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "The Management Dashboard could not be loaded, so it could not be exported.");
        }

        var data = result.Value;
        var report = await campaigns.GetReportAsync(
            new CampaignTrackingRequestDto(data.DateFrom, data.DateTo, Emirate: Emirate, DepartmentId: DepartmentId), cancellationToken);
        var view = ManagementCampaignsView.From(report, Company, data.CompanyOptions ?? [], Emirate, DepartmentId);
        var filters = new ManagementExportFilters(
            Company is null ? null : (data.CompanyOptions ?? []).FirstOrDefault(c => string.Equals(c.Key, Company, StringComparison.OrdinalIgnoreCase))?.Name ?? Company,
            DepartmentId is { } d ? (data.Departments ?? []).FirstOrDefault(x => x.DepartmentId == d)?.Name ?? d.ToString(CultureInfo.InvariantCulture) : null,
            Emirate);
        return File(ManagementDashboardWorkbook.Write(data, filters, view), ManagementDashboardWorkbook.ContentType, ManagementDashboardWorkbook.FileName(data));
    }

    /// <summary>
    /// The Latest Campaign Summary, loaded after the page so a slow Genesys read never delays the ticket figures. It is the Campaign Tracking
    /// report itself, so its own permission and company isolation apply.
    /// </summary>
    public async Task<IActionResult> OnGetCampaignsAsync(DateOnly? dateFrom, DateOnly? dateTo, string? company, string? emirate, int? departmentId,
        CancellationToken cancellationToken)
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
            new CampaignTrackingRequestDto(dateFrom, dateTo, Emirate: Emirate, DepartmentId: DepartmentId), cancellationToken);
        return Partial("_ManagementCampaigns", ManagementCampaignsView.From(result, Company, companies, Emirate, DepartmentId));
    }

    public string CampaignsHref => "/ManagementDashboard?handler=Campaigns" + DataDateQuery("&") + FilterQuery("&", includeEmirate: true);

    public string ExportHref => "/ManagementDashboard?handler=Export" + DataDateQuery("&") + FilterQuery("&", includeEmirate: true);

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
        $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(companyKey)}&metric={metric}" + AppliedDateQuery("&") + DepartmentQuery("&");

    /// <summary>The overall breakdowns' drill-down: the page's company filter plus one narrowing.</summary>
    public string BreakdownHref(ManagementMetric metric, string name, string value) =>
        TicketsHref(Company ?? ManagementCompanyKeys.All, metric) + $"&{name}={Uri.EscapeDataString(value)}";

    public string CompanyHref(string companyKey) =>
        $"/ManagementDashboard/Company/{Uri.EscapeDataString(companyKey)}" + AppliedDateQuery("?") + DepartmentQuery("&");

    private string DepartmentQuery(string lead) => DepartmentId is { } d ? $"{lead}departmentId={d.ToString(CultureInfo.InvariantCulture)}" : string.Empty;

    private string FilterQuery(string lead, bool includeEmirate = false) =>
        (Company is null ? string.Empty : $"{lead}company={Uri.EscapeDataString(Company)}") + DepartmentQuery(lead)
        + (includeEmirate && Emirate is not null ? $"{lead}emirate={Uri.EscapeDataString(Emirate)}" : string.Empty);

    private string DataDateQuery(string lead) => AppliedDateQuery(lead);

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

    /// <summary>Whether a company closed more tickets than it received in the period (closures include tickets received before the period).</summary>
    public static bool ClosedExceedsReceived(ManagementCompanyStatsDto stats) => stats.ClosedTickets > stats.TotalTickets;

    /// <summary>Why Closed can be higher than Received, shown wherever that happens.</summary>
    public const string ClosedExceedsReceivedHint =
        "Closed counts every ticket closed in the period, including tickets received before it, so it can exceed Received.";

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
