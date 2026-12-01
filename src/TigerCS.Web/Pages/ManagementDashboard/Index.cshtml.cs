using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages.ManagementDashboard;

/// <summary>One block of figures: the stats, an id prefix for unique SVG ids, the company key its links drill into (null = every company) and the link builder.</summary>
public sealed record ManagementStatsView(ManagementCompanyStatsDto Stats, string IdPrefix, string? CompanyKey, Func<string, ManagementMetric, string> TicketsHref);

/// <summary>
/// The Management Dashboard: an overall summary and four compact company summaries over one UAE date range. Every figure comes from the Api, which has already
/// refused any caller outside CS Manager / General Manager / Chairman-CEO / System Administrator; this page only lays it out. The existing operational
/// Dashboard is untouched.
/// </summary>
public sealed class IndexModel(ManagementDashboardApiClient client) : PageModel
{
    public DateOnly? DateFrom { get; private set; }
    public DateOnly? DateTo { get; private set; }
    public ManagementDashboardDto? Data { get; private set; }
    public ApiOutcome Outcome { get; private set; }

    public bool HasFilters => DateFrom is not null || DateTo is not null;

    public string PeriodLabel => Data is null ? string.Empty : $"{Data.DateFrom:MMM d} – {Data.DateTo:MMM d, yyyy}";

    public async Task OnGetAsync(DateOnly? dateFrom, DateOnly? dateTo, CancellationToken cancellationToken)
    {
        DateFrom = dateFrom;
        DateTo = dateTo;
        var result = await client.GetSummaryAsync(dateFrom, dateTo, cancellationToken);
        Outcome = result.Outcome;
        Data = result.IsSuccess ? result.Value : null;
    }

    /// <summary>Export Excel: the same figures for the same range, fetched through the same authorized Api call.</summary>
    public async Task<IActionResult> OnGetExportAsync(DateOnly? dateFrom, DateOnly? dateTo, CancellationToken cancellationToken)
    {
        var result = await client.GetSummaryAsync(dateFrom, dateTo, cancellationToken);
        if (result.Outcome == ApiOutcome.Forbidden)
        {
            return Forbid();
        }

        if (!result.IsSuccess || result.Value is null)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "The Management Dashboard could not be loaded, so it could not be exported.");
        }

        return File(ManagementDashboardWorkbook.Write(result.Value), ManagementDashboardWorkbook.ContentType, ManagementDashboardWorkbook.FileName(result.Value));
    }

    public string ExportHref => "/ManagementDashboard?handler=Export" + DateQuery("&");

    /// <summary>The drill-down into the tickets behind a number, over the range the page is showing.</summary>
    public string TicketsHref(string companyKey, ManagementMetric metric) =>
        $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(companyKey)}&metric={metric}" + AppliedDateQuery("&");

    public string CompanyHref(string companyKey) =>
        $"/ManagementDashboard/Company/{Uri.EscapeDataString(companyKey)}" + AppliedDateQuery("?");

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

    public static string Percent(double? value) => value is { } v ? v.ToString("0.#", CultureInfo.InvariantCulture) + "%" : "—";

    public static string Score(double? value) => value is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) : "—";

    public static string LoadFailureMessage(ApiOutcome outcome) => outcome switch
    {
        ApiOutcome.Forbidden => "You do not have permission to view the Management Dashboard.",
        ApiOutcome.Unreachable or ApiOutcome.BadGateway => "Tiger Ticketing System could not reach the ticketing service.",
        _ => "The Management Dashboard could not be loaded right now. Try again in a moment."
    };
}
