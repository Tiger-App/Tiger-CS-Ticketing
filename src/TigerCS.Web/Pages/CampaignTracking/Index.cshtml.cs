using System.Globalization;
using System.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Web.Services.Api;
using TigerCS.Web.Services.Auth;

namespace TigerCS.Web.Pages.CampaignTracking;

/// <summary>Campaign Tracking: a GET filter form, compact summary cards and one row per campaign, or one campaign's details. Every figure comes from the Api; the page only chooses what to list.</summary>
public sealed class IndexModel(CampaignTrackingApiClient client, ViewerAccessService viewerAccess) : PageModel
{
    public CampaignTrackingRequestDto Filters { get; private set; } = new();
    public CampaignTrackingReportDto? Report { get; private set; }
    public ApiOutcome Outcome { get; private set; }
    public string? Error { get; private set; }
    public bool CanManage { get; private set; }
    public CampaignRowDto? Selected { get; private set; }
    public bool ShowInactive { get; private set; }

    /// <summary>The rows listed, latest sending date first. The Excel export keeps every row of the report.</summary>
    public IReadOnlyList<CampaignRowDto> Visible { get; private set; } = [];

    /// <summary>The summary-card number that was opened when it spans several campaigns: the campaigns that make it up, each with its records.</summary>
    public (string Channel, string Label, IReadOnlyList<(CampaignRowDto Row, long Count)> Parts)? Card { get; private set; }

    /// <summary>Campaigns left out of the list because Genesys reports no attempt for them in the period.</summary>
    public int Hidden { get; private set; }

    public async Task OnGetAsync(DateOnly? from, DateOnly? to, int? companyId, string? emirate, int? departmentId, int? campaignId, string? channel,
        bool refresh, CancellationToken cancellationToken, bool inactive = false)
    {
        ShowInactive = inactive;
        Filters = new(from, to, companyId, emirate, departmentId, campaignId, channel, refresh);
        var result = await client.GetReportAsync(Filters, cancellationToken);
        Outcome = result.Outcome;
        Error = result.Detail;
        Report = result.IsSuccess ? result.Value : null;
        // The clicked campaign, only if it is among the rows this viewer was given.
        Selected = int.TryParse(Request.Query["show"], out var show) ? Report?.Rows.FirstOrDefault(r => r.CampaignId == show) : null;
        var rows = Report?.Rows ?? [];
        // Only a reported zero is "no activity": a campaign whose figures are unknown stays listed, as does one asked for by name.
        Visible = rows.Where(r => ShowInactive || campaignId is not null || r.Outcome.Total.Value != 0)
            .OrderByDescending(r => r.LastSentUtc ?? DateTime.MinValue).ThenBy(r => r.CampaignName, StringComparer.OrdinalIgnoreCase).ToList();
        Hidden = rows.Count - Visible.Count;
        string figure = Request.Query["figure"].ToString(), card = Request.Query["card"].ToString();
        if (Selected is null && CardFigures.FirstOrDefault(f => f.Filter == figure) is { Label: { } label })
        {
            var parts = Parts(card, figure);
            if (parts.Count > 0)
            {
                Card = (card, label, parts);
                Visible = Visible.Where(r => parts.Any(p => p.Row.CampaignId == r.CampaignId)).ToList();
                Hidden = 0;
            }
        }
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

        var report = result.Value;
        var filters = new List<(string, string)>
        {
            ("Company", companyId is null ? "All companies" : companyId == 0 ? "Unassigned"
                : report.Options.Companies.FirstOrDefault(o => o.Id == companyId)?.Name ?? $"#{companyId}"),
            ("Emirate", string.IsNullOrWhiteSpace(emirate) ? "All emirates" : emirate),
            ("Department", departmentId is null ? "All departments" : report.Options.Departments.FirstOrDefault(o => o.Id == departmentId)?.Name ?? $"#{departmentId}"),
            ("Campaign", campaignId is null ? "All campaigns" : report.Options.Campaigns.FirstOrDefault(o => o.Id == campaignId)?.Name ?? $"#{campaignId}"),
            ("Channel", string.IsNullOrWhiteSpace(channel) ? "All" : channel)
        };
        return File(CampaignTrackingWorkbook.Write(report, filters), ReceivablesContentType, CampaignTrackingWorkbook.FileName(result.Value));
    }

    private const string ReceivablesContentType = Collections.ReceivablesWorkbook.ContentType;

    public string ExportHref()
    {
        return $"/CampaignTracking?handler=Export&{FilterQuery()}&snapshotId={Report!.SnapshotId}";
    }

    /// <summary>The same report with one campaign opened (or none).</summary>
    public string ShowHref(int? campaignId)
    {
        var query = FilterQuery();
        if (campaignId is { } id) query["show"] = id.ToString(CultureInfo.InvariantCulture);
        return $"/CampaignTracking?{query}";
    }

    public string InactiveHref(bool show)
    {
        var query = FilterQuery();
        if (show) query["inactive"] = "true";
        else query.Remove("inactive");
        return $"/CampaignTracking?{query}";
    }

    private static readonly (string Filter, string Label)[] CardFigures =
        [("all", "Total"), ("success", "Success"), ("failed", "Failed"), ("unknown", "Unknown"), ("pending", "Pending")];

    private List<(CampaignRowDto Row, long Count)> Parts(string channel, string filter) =>
        (Report?.Rows ?? []).Where(r => r.Channel == channel)
            .Select(r => (Row: r, Count: filter switch
            {
                "all" => r.Outcome.Total.Value ?? 0,
                "success" => r.Outcome.Success.Value ?? 0,
                "failed" => r.Outcome.Failed.Value ?? 0,
                "unknown" => r.Outcome.Total.Value is null ? 0 : r.Outcome.Unknown,
                _ => r.Outcome.Total.Value is null ? 0 : r.Outcome.Pending
            }))
            .Where(p => p.Count > 0).OrderByDescending(p => p.Count).ToList();

    /// <summary>
    /// A summary-card number opens what it counts: the records themselves when one campaign holds it all, otherwise the campaigns that
    /// make it up. Null for zero or an unknown figure.
    /// </summary>
    public string? CardHref(string channel, string filter)
    {
        var parts = Parts(channel, filter);
        if (parts.Count == 0) return null;
        if (parts.Count == 1) return RecordsHref(parts[0].Row.CampaignId, filter);
        var query = FilterQuery();
        query["card"] = channel;
        query["figure"] = filter;
        return $"/CampaignTracking?{query}";
    }

    /// <summary>The records behind a figure; a figure that is not determined opens the attempts that leave it so. Null when there are none to list.</summary>
    public string? FigureHref(CampaignRowDto row, MetricCellDto cell, string filter) =>
        cell.Value is not null ? RecordsHref(row.CampaignId, filter)
        : row.Outcome.Unclassified > 0 ? RecordsHref(row.CampaignId, row.Outcome.Unknown > 0 ? "unknown" : "pending")
        : null;

    /// <summary>A day's count, never shown as zero while some of that day's attempts have no recognised outcome.</summary>
    public static string Verified(int count, int unclassified) =>
        count == 0 && unclassified > 0 ? MetricStates.Label(MetricStates.NotDetermined) : count.ToString("N0", CultureInfo.InvariantCulture);

    private System.Collections.Specialized.NameValueCollection FilterQuery()
    {
        var report = Report!;
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["from"] = report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        query["to"] = report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (Filters.CompanyId is { } company) query["companyId"] = company.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(Filters.Emirate)) query["emirate"] = Filters.Emirate;
        if (Filters.DepartmentId is { } department) query["departmentId"] = department.ToString(CultureInfo.InvariantCulture);
        if (Filters.CampaignId is { } campaign) query["campaignId"] = campaign.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(Filters.Channel)) query["channel"] = Filters.Channel;
        if (ShowInactive) query["inactive"] = "true";
        return query;
    }

    /// <summary>The records behind a number: same campaign, dates and read as this report. <c>back</c> returns to these filters.</summary>
    public string RecordsHref(int campaignId, string outcome) =>
        $"/CampaignTracking/Details?campaignId={campaignId}&outcome={outcome}&from={Report!.From:yyyy-MM-dd}&to={Report.To:yyyy-MM-dd}&snapshotId={Report.SnapshotId}"
        + $"&back={Uri.EscapeDataString(FilterQuery().ToString()!)}";

    public static MetricCellDto Unknown(OutcomeSummaryDto outcome) =>
        outcome.Total.Value is null ? outcome.Total : MetricCellDto.Of(outcome.Unknown);

    public static MetricCellDto Pending(OutcomeSummaryDto outcome) =>
        outcome.Total.Value is null ? outcome.Total : MetricCellDto.Of(outcome.Pending);

    public static string SentAt(DateTime? utc) => utc is { } value
        ? Domain.Common.UaeCalendar.ToUae(value).ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture)
        : "—";

    public static string Clock(DateTime utc) => Domain.Common.UaeCalendar.ToUae(utc).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Success / Total; an asterisk when some attempts have no outcome yet.</summary>
    public static string Rate(OutcomeSummaryDto outcome) => outcome.SuccessRate is { } rate
        ? rate.ToString("0.00", CultureInfo.InvariantCulture) + "%" + (outcome.Unclassified > 0 ? " *" : "")
        : "—";

    public static IEnumerable<(string Name, int Count)> Breakdown(string channel, CampaignOutcomeCounts b) => channel == "Voice"
        ? [("Connected to AI flow, person not confirmed (success)", b.Success - b.HumanConfirmed), ("Person confirmed (success)", b.HumanConfirmed), ("Answering machine", b.Machine), ("Busy", b.Busy), ("No answer", b.NoAnswer),
           ("Technical failure", b.TechnicalFailure), ("Pending", b.Pending), ("No recognised outcome", b.Unknown), ("Skipped, not attempted", b.Skipped)]
        : [("Sent (success)", b.Success), ("Sending failed", b.SendFailed), ("Delivery confirmed", b.Delivered), ("Delivery failed", b.DeliveryFailed),
           ("Pending", b.Pending), ("No recognised outcome", b.Unknown), ("Skipped, not attempted", b.Skipped)];

    /// <summary>Shown wherever voice success is shown, so a connection is not read as a conversation with a person.</summary>
    public const string VoiceSuccessNote = "Voice success means the call connected to the AI flow or a person answered; it does not confirm human contact.";

    /// <summary>Genesys's campaignStatus ("on", "forced_off", ...) as words.</summary>
    public static string StatusText(string? status) => string.IsNullOrWhiteSpace(status)
        ? "Not reported"
        : char.ToUpperInvariant(status[0]) + status[1..].Replace('_', ' ').ToLowerInvariant();

    /// <summary>A number, or why there is none. Never zero for an unknown figure.</summary>
    public static string Text(MetricCellDto cell) =>
        cell.Value is { } value ? value.ToString("N0", CultureInfo.InvariantCulture) : MetricStates.Label(cell.State);
}
