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
    public int? DepartmentId { get; private set; }
    public string? Source { get; private set; }
    public string? ClosedBy { get; private set; }
    public Guid? EmployeeId { get; private set; }
    public ManagementTicketsDto? Result { get; private set; }
    public ApiOutcome Outcome { get; private set; }

    public string Title => $"{CompanyLabel} · {MetricLabel(Result?.Metric ?? Metric)}";

    public string CompanyLabel => Company is null || string.Equals(Company, ManagementCompanyKeys.All, StringComparison.OrdinalIgnoreCase)
        ? "All Companies"
        : ManagementCompanyKeys.TryParse(Company, out var parsed) && parsed is { } g ? Domain.Modules.Ticketing.ManagementGroupRules.DisplayName(g) : "Unclassified";

    /// <summary>The review drill-downs (Reviewed, Average Review Score) list each ticket's score and review.</summary>
    public bool ShowsReviews => string.Equals(Result?.Metric ?? Metric, nameof(ManagementMetric.Reviewed), StringComparison.OrdinalIgnoreCase)
        || string.Equals(Result?.Metric ?? Metric, nameof(ManagementMetric.ReviewScore), StringComparison.OrdinalIgnoreCase);

    /// <summary>The score as filled and empty stars (text, so it needs no icon font and reads the same in print).</summary>
    public static string Stars(int rating) => new string('\u2605', Math.Clamp(rating, 0, 5)) + new string('\u2606', 5 - Math.Clamp(rating, 0, 5));

    public static string UaeStamp(DateTime utc) => TigerCS.Domain.Common.UaeCalendar.ToUae(utc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string BackHref => "/ManagementDashboard" + DateQuery("?");

    public int TotalPages => Result is null ? 1 : Math.Max(1, (int)Math.Ceiling(Result.TotalCount / (double)Result.PageSize));

    public async Task OnGetAsync(string? company, string? metric, DateOnly? dateFrom, DateOnly? dateTo, int page, int? departmentId, string? source,
        string? closedBy, Guid? employeeId, CancellationToken cancellationToken)
    {
        DepartmentId = departmentId;
        Source = source;
        ClosedBy = closedBy;
        EmployeeId = employeeId;
        Company = company;
        Metric = metric;
        DateFrom = dateFrom;
        DateTo = dateTo;
        PageNumber = page < 1 ? 1 : page;
        var response = await client.GetTicketsAsync(company, metric, dateFrom, dateTo, PageNumber, PageSize, cancellationToken,
            departmentId, source, closedBy, employeeId);
        Outcome = response.Outcome;
        Result = response.IsSuccess ? response.Value : null;
    }

    public string PageHref(int page) =>
        $"/ManagementDashboard/Tickets?company={Uri.EscapeDataString(Company ?? "")}&metric={Uri.EscapeDataString(Metric ?? "")}" + DateQuery("&")
        + NarrowingQuery() + $"&page={page}";

    private string NarrowingQuery() =>
        (DepartmentId is { } d ? $"&departmentId={d.ToString(CultureInfo.InvariantCulture)}" : "")
        + (Source is null ? "" : $"&source={Uri.EscapeDataString(Source)}")
        + (ClosedBy is null ? "" : $"&closedBy={Uri.EscapeDataString(ClosedBy)}")
        + (EmployeeId is { } e ? $"&employeeId={e}" : "");

    /// <summary>What narrows the list beyond the company and figure, in words.</summary>
    public string? NarrowingLabel
    {
        get
        {
            var first = Result?.Tickets.FirstOrDefault();
            var parts = new List<string>();
            if (DepartmentId is not null) parts.Add("Department: " + (first?.DepartmentName ?? "selected"));
            if (Source is not null) parts.Add("Source: " + (first?.Source ?? "selected"));
            if (ClosedBy is not null) parts.Add("Closed by: " + ClosedBy);
            if (EmployeeId is not null) parts.Add("Closed by: " + (first?.ClosedBy ?? "selected employee"));
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    /// <summary>A row's group key as the label shown in the table.</summary>
    public static string GroupLabel(string key) =>
        ManagementCompanyKeys.TryParse(key, out var parsed) && parsed is { } g ? Domain.Modules.Ticketing.ManagementGroupRules.DisplayName(g) : key;

    public static string MetricLabel(string? metric) => metric switch
    {
        "Open" => "Open Tickets",
        "Closed" => "Closed Tickets",
        "SlaBreached" => "SLA Breached Tickets",
        "ClosedByHuman" => "Closed by Human Agent",
        "ClosedByAi" => "Closed by AI Agent",
        "Reviewed" => "Reviewed Tickets",
        "NotReviewed" => "Not Reviewed Tickets",
        "ReviewScore" => "Average Review Score",
        "CreatedThenClosed" => "Created in Period and Closed",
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
