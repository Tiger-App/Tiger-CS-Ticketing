using System.Globalization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages.ManagementDashboard;

/// <summary>
/// "View Company Dashboard": the existing operational dashboard's read (<c>DashboardAppService.GetOverviewAsync</c>) narrowed to one company, rendered with the
/// existing breakdown-card components. Its breakdown rows are figures only: the Management Dashboard's own drill-downs (which carry the company) sit on the headline numbers.
/// </summary>
public sealed class CompanyModel(ManagementDashboardApiClient client) : PageModel
{
    public string CompanyKey { get; private set; } = string.Empty;
    public string CompanyName { get; private set; } = string.Empty;
    public DateOnly? DateFrom { get; private set; }
    public DateOnly? DateTo { get; private set; }
    public DashboardOverviewDto? Overview { get; private set; }
    public ApiOutcome Outcome { get; private set; }
    public IReadOnlyList<KpiCard> Cards { get; private set; } = [];
    public IReadOnlyList<ClosureRow> ClosureRows { get; private set; } = [];
    public IReadOnlyList<DashboardBarCard> BreakdownCards { get; private set; } = [];

    public string BackHref => "/ManagementDashboard" + DateQuery("?");

    public string PeriodLabel => Overview is null ? string.Empty : $"{Overview.Filters.DateFrom:MMM d} – {Overview.Filters.DateTo:MMM d, yyyy}";

    public async Task OnGetAsync(string company, DateOnly? dateFrom, DateOnly? dateTo, CancellationToken cancellationToken)
    {
        DateFrom = dateFrom;
        DateTo = dateTo;

        if (!ManagementDashboardAppService.TryParseCompanyFilter(company, out var filtered, out var parsed) || !filtered)
        {
            Outcome = ApiOutcome.NotFound;
            return;
        }

        CompanyKey = ManagementCompanyKeys.Of(parsed);
        CompanyName = parsed is { } known ? ManagementGroupRules.DisplayName(known) : TicketCompanyRules.UnclassifiedLabel;

        var result = await client.GetCompanyAsync(CompanyKey, dateFrom, dateTo, cancellationToken);
        Outcome = result.Outcome;
        if (!result.IsSuccess || result.Value is not { } overview)
        {
            return;
        }

        Overview = overview;
        string Href(ManagementMetric metric) =>
            $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(CompanyKey)}&metric={metric}"
            + $"&dateFrom={overview.Filters.DateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}&dateTo={overview.Filters.DateTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

        var k = overview.Kpis;
        Cards =
        [
            new KpiCard("Open Tickets", k.OpenTickets, null, Href(ManagementMetric.Open), "Active tickets (any age)"),
            new KpiCard("In Department Queue", k.InDepartmentQueue, k.InDepartmentQueue > 0 ? "attention" : null, null, "Active, awaiting an assignee"),
            new KpiCard("SLA Breached", k.SlaBreached, k.SlaBreached > 0 ? "critical" : null, Href(ManagementMetric.SlaBreached), "Active, SLA state Breached"),
            new KpiCard("Due Today", k.DueToday, k.DueToday > 0 ? "attention" : null, null, "Resolution due today (UAE day)")
        ];

        var kind = k.ReviewsAreTestMode ? " (test-mode reviews)" : "";
        ClosureRows =
        [
            new ClosureRow("Closed", (k.ReviewedTickets + k.NotReviewedTickets).ToString(CultureInfo.InvariantCulture), "closed", Href(ManagementMetric.Closed), "Tickets closed in the period"),
            new ClosureRow("Reviewed", k.ReviewedTickets.ToString(CultureInfo.InvariantCulture), "reviewed", null, "Closed tickets with a customer review" + kind),
            new ClosureRow("Closed by Human Agent", k.ClosedByAgentTickets.ToString(CultureInfo.InvariantCulture), "agent", Href(ManagementMetric.ClosedByHuman), "Closed by a person"),
            new ClosureRow("Closed by AI Agent", k.ClosedByAiTickets.ToString(CultureInfo.InvariantCulture), "ai", Href(ManagementMetric.ClosedByAi), "Closure recorded as AI"),
            k.AverageReviewRating is { } average
                ? new ClosureRow("Average Review Score", average.ToString("0.0", CultureInfo.InvariantCulture), "score", null, "Mean score of the Reviewed tickets" + kind, average)
                : new ClosureRow("Average Review Score", ClosureRow.NoReviewsText, "score", null, "Mean score of the Reviewed tickets" + kind)
        ];

        // The existing builders, with the Operational Dashboard's /Tickets links removed: those lists are not narrowed to this company.
        BreakdownCards = DashboardModel.BuildBreakdownCards(overview)
            .Select(card => card with
            {
                Rows = card.Rows.Select(r => r with { Href = null }).ToList(),
                TotalHref = Href(ManagementMetric.Total)
            }).ToList();
    }

    private string DateQuery(string lead)
    {
        var parts = new List<string>();
        if (DateFrom is { } from) parts.Add("dateFrom=" + from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (DateTo is { } to) parts.Add("dateTo=" + to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return parts.Count == 0 ? string.Empty : lead + string.Join('&', parts);
    }
}
