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
    public int? DepartmentId { get; private set; }
    public DashboardOverviewDto? Overview { get; private set; }
    public ApiOutcome Outcome { get; private set; }
    public IReadOnlyList<KpiCard> Cards { get; private set; } = [];
    public ClosureSummary? Closure { get; private set; }
    public IReadOnlyList<DashboardBarCard> BreakdownCards { get; private set; } = [];

    /// <summary>The Closed in Selected Period total's drill-down (every ticket the Reviewed and Not Reviewed counts add up to).</summary>
    public string? ClosedHref { get; private set; }

    public string BackHref => "/ManagementDashboard" + DateQuery("?");

    public string PeriodLabel => Overview is null ? string.Empty : $"{Overview.Filters.DateFrom:MMM d} – {Overview.Filters.DateTo:MMM d, yyyy}";

    public async Task OnGetAsync(string company, DateOnly? dateFrom, DateOnly? dateTo, int? departmentId, CancellationToken cancellationToken)
    {
        DepartmentId = departmentId;
        DateFrom = dateFrom;
        DateTo = dateTo;

        var structure = await client.GetStructureAsync(cancellationToken);
        if (!structure.IsSuccess || structure.Value is null)
        {
            Outcome = structure.Outcome;
            return;
        }

        if (string.Equals(company, ManagementCompanyKeys.Unclassified, StringComparison.OrdinalIgnoreCase))
        {
            (CompanyKey, CompanyName) = (ManagementCompanyKeys.Unclassified, TicketCompanyRules.UnclassifiedLabel);
        }
        else if (structure.Value.Companies.FirstOrDefault(c => string.Equals(c.Key, company, StringComparison.OrdinalIgnoreCase)) is { } known)
        {
            (CompanyKey, CompanyName) = (known.Key, known.Name);
        }
        else
        {
            Outcome = ApiOutcome.NotFound;
            return;
        }

        var result = await client.GetCompanyAsync(CompanyKey, dateFrom, dateTo, cancellationToken, departmentId);
        Outcome = result.Outcome;
        if (!result.IsSuccess || result.Value is not { } overview)
        {
            return;
        }

        Overview = overview;
        string Href(ManagementMetric metric) =>
            $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(CompanyKey)}&metric={metric}"
            + $"&dateFrom={overview.Filters.DateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}&dateTo={overview.Filters.DateTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            + (departmentId is { } d ? $"&departmentId={d.ToString(CultureInfo.InvariantCulture)}" : "");

        var k = overview.Kpis;
        Cards =
        [
            new KpiCard("Open Tickets", k.OpenTickets, null, Href(ManagementMetric.Open), "Active tickets (any age)"),
            new KpiCard("In Department Queue", k.InDepartmentQueue, k.InDepartmentQueue > 0 ? "attention" : null, null, "Active, awaiting an assignee"),
            new KpiCard("SLA Breached", k.SlaBreached, k.SlaBreached > 0 ? "critical" : null, Href(ManagementMetric.SlaBreached), "Active, SLA state Breached"),
            new KpiCard("Due Today", k.DueToday, k.DueToday > 0 ? "attention" : null, null, "Resolution due today (UAE day)")
        ];

        // The same Ticket Reviews / Closed By summary the operational Dashboard builds, with this dashboard's own drill-downs: Reviewed, Not Reviewed and the
        // Average Review Score each open the ticket list behind them (the Average opens the Reviewed tickets with their scores and review details).
        var kind = k.ReviewsAreTestMode ? " (test-mode reviews)" : "";
        var score = k.AverageReviewRating is { } average
            ? average.ToString("0.0", CultureInfo.InvariantCulture) + " / " + TigerCS.Domain.Modules.CustomerReviews.TicketReview.MaxRating.ToString(CultureInfo.InvariantCulture)
            : ClosureRow.NoReviewsText;
        Closure = new ClosureSummary(
            k.ReviewedTickets + k.NotReviewedTickets,
            [
                new ClosureGroup("Ticket Reviews",
                [
                    new ClosureRow("Reviewed", k.ReviewedTickets.ToString(CultureInfo.InvariantCulture), "reviewed", Href(ManagementMetric.Reviewed), "Closed tickets with a customer review submitted" + kind),
                    new ClosureRow("Not Reviewed", k.NotReviewedTickets.ToString(CultureInfo.InvariantCulture), "notreviewed", Href(ManagementMetric.NotReviewed), "Closed tickets without a customer review" + kind),
                    new ClosureRow("Average Review Score", score, "score", k.AverageReviewRating is null ? null : Href(ManagementMetric.ReviewScore), "Mean review score of the Reviewed tickets" + kind, k.AverageReviewRating)
                ]),
                new ClosureGroup("Closed By",
                [
                    new ClosureRow("Human Agent", k.ClosedByAgentTickets.ToString(CultureInfo.InvariantCulture), "agent", Href(ManagementMetric.ClosedByHuman), "Closed tickets closed by a person"),
                    new ClosureRow("AI Agent", k.ClosedByAiTickets.ToString(CultureInfo.InvariantCulture), "ai", Href(ManagementMetric.ClosedByAi), "Closed tickets whose closure was recorded as AI")
                ])
            ]);
        ClosedHref = Href(ManagementMetric.Closed);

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
        if (DepartmentId is { } department) parts.Add("departmentId=" + department.ToString(CultureInfo.InvariantCulture));
        return parts.Count == 0 ? string.Empty : lead + string.Join('&', parts);
    }
}

/// <summary>
/// The operational Dashboard's glyph, tone and colour key for a KPI card or closure row, keyed on the label / key - decoration only, so the company detail's cards
/// look exactly like the Dashboard's. The numbers, labels and links always come from the model.
/// </summary>
public static class DashboardKpiStyle
{
    private const string S = "stroke=\"currentColor\" stroke-width=\"1.8\"";

    public static string Tone(string label) => label switch
    {
        "Open Tickets" => "info",
        "My Tickets" => "secondary",
        "In Department Queue" => "progress",
        "SLA Breached" => "critical",
        "Due Today" => "warning",
        "Pending Approval" => "brand",
        _ => "info",
    };

    public static string Key(string label) => label switch
    {
        "Open Tickets" => "open",
        "My Tickets" => "mine",
        "In Department Queue" => "queue",
        "SLA Breached" => "sla",
        "Due Today" => "due",
        "Pending Approval" => "approval",
        _ => "other",
    };

    public static string KpiIcon(string label) => label switch
    {
        "In Department Queue" => $"<path d=\"M4 6h16M4 12h16M4 18h10\" {S} stroke-linecap=\"round\"/>",
        "SLA Breached" => "<path d=\"M12 9v4M12 17h.01M10.3 3.9 2.5 18a1.6 1.6 0 0 0 1.4 2.4h16.2a1.6 1.6 0 0 0 1.4-2.4L13.7 3.9a1.6 1.6 0 0 0-2.8 0Z\" stroke=\"currentColor\" stroke-width=\"1.6\"/>",
        "Due Today" => $"<circle cx=\"12\" cy=\"12\" r=\"9\" {S}/><path d=\"M12 7v5l3 2\" {S} stroke-linecap=\"round\"/>",
        _ => "<rect x=\"5\" y=\"4\" width=\"14\" height=\"16\" rx=\"1.5\" stroke=\"currentColor\" stroke-width=\"1.6\"/><path d=\"M9 9h6M9 13h6M9 17h3\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\"/>",
    };

    public static string ClosureIcon(string key) => key switch
    {
        "reviewed" => "<path d=\"M12 3.5l2.6 5.3 5.9.9-4.3 4.1 1 5.8L12 16.9 6.8 19.6l1-5.8-4.3-4.1 5.9-.9L12 3.5Z\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linejoin=\"round\"/>",
        "notreviewed" => "<path d=\"M12 3.5l2.6 5.3 5.9.9-4.3 4.1 1 5.8L12 16.9 6.8 19.6l1-5.8-4.3-4.1 5.9-.9L12 3.5Z\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linejoin=\"round\" stroke-dasharray=\"2.4 2.4\"/>",
        "agent" => "<circle cx=\"12\" cy=\"8\" r=\"4\" stroke=\"currentColor\" stroke-width=\"1.8\"/><path d=\"M4 20c1.8-3.2 4.5-5 8-5s6.2 1.8 8 5\" stroke=\"currentColor\" stroke-width=\"1.8\" stroke-linecap=\"round\"/><path d=\"M15.5 17.5l1.6 1.6 3-3\" stroke=\"currentColor\" stroke-width=\"1.8\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/>",
        "ai" => "<rect x=\"5\" y=\"8\" width=\"14\" height=\"10\" rx=\"3\" stroke=\"currentColor\" stroke-width=\"1.7\"/><path d=\"M12 8V4.5M9.5 12.5h.01M14.5 12.5h.01M9.5 15.5h5\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>",
        _ => "",
    };
}
