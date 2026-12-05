using System.Globalization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages.ManagementDashboard;

/// <summary>The tickets behind a Management Dashboard number: the Api lists them with the same predicate the number counted, and refuses a non-management caller.</summary>
public sealed class TicketsModel(ManagementDashboardApiClient client) : PageModel
{
    public const int PageSize = 50;

    public string? Company { get; private set; }
    public string? Metric { get; private set; }
    public DateOnly? DateFrom { get; private set; }
    public DateOnly? DateTo { get; private set; }
    public int PageNumber { get; private set; } = 1;
    public ManagementTicketsDto? Result { get; private set; }
    public ApiOutcome Outcome { get; private set; }

    public string Title => $"{CompanyLabel} · {MetricLabel(Result?.Metric ?? Metric)}";

    public string CompanyLabel => Company is null || string.Equals(Company, ManagementCompanyKeys.All, StringComparison.OrdinalIgnoreCase)
        ? "All Companies"
        : ManagementCompanyKeys.TryParse(Company, out var parsed) && parsed is { } c ? Domain.Modules.Ticketing.TicketCompanyRules.DisplayName(c) : "Unclassified";

    public string BackHref => "/ManagementDashboard" + DateQuery("?");

    public int TotalPages => Result is null ? 1 : Math.Max(1, (int)Math.Ceiling(Result.TotalCount / (double)Result.PageSize));

    public async Task OnGetAsync(string? company, string? metric, DateOnly? dateFrom, DateOnly? dateTo, int page, CancellationToken cancellationToken)
    {
        Company = company;
        Metric = metric;
        DateFrom = dateFrom;
        DateTo = dateTo;
        PageNumber = page < 1 ? 1 : page;
        var response = await client.GetTicketsAsync(company, metric, dateFrom, dateTo, PageNumber, PageSize, cancellationToken);
        Outcome = response.Outcome;
        Result = response.IsSuccess ? response.Value : null;
    }

    public string PageHref(int page) =>
        $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(Company ?? "")}&metric={Uri.EscapeDataString(Metric ?? "")}" + DateQuery("&") + $"&page={page}";

    public static string MetricLabel(string? metric) => metric switch
    {
        "Open" => "Open Tickets",
        "Closed" => "Closed Tickets",
        "SlaBreached" => "SLA Breached Tickets",
        "ClosedByHuman" => "Closed by Human Agent",
        "ClosedByAi" => "Closed by AI Agent",
        _ => "Total Tickets"
    };

    private string DateQuery(string lead)
    {
        var parts = new List<string>();
        if ((Result?.DateFrom ?? DateFrom) is { } from) parts.Add("dateFrom=" + from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if ((Result?.DateTo ?? DateTo) is { } to) parts.Add("dateTo=" + to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return parts.Count == 0 ? string.Empty : lead + string.Join('&', parts);
    }
}
