namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>One campaign that was sent in the period, with its figures for the whole period. <c>LastSendingDate</c> is the latest UAE day it had conversations on.</summary>
public sealed record PeriodCampaignDto(
    int CampaignId, int? CompanyId, string Company, string Channel, string CampaignName, DateOnly LastSendingDate, DateTime LastUtc, OutcomeSummaryDto Outcome);

/// <summary>
/// Every campaign with a sending in a Campaign Tracking report's period. The report is already limited to the viewer's companies and the period;
/// nothing is read again here. Only recorded conversations count: a campaign's creation or modification date is never a sending date.
/// </summary>
public static class PeriodCampaigns
{
    public static IReadOnlyList<PeriodCampaignDto> From(CampaignTrackingReportDto report) =>
        report.Rows
            .Where(r => r.Executions is { Count: > 0 })
            .Select(r => (Row: r, Last: r.Executions!.MaxBy(e => e.LastUtc)!))
            .Select(x => new PeriodCampaignDto(x.Row.CampaignId, x.Row.CompanyId, x.Row.Company, x.Row.Channel, x.Row.CampaignName,
                x.Last.Date, x.Last.LastUtc, x.Row.Outcome))
            .OrderBy(x => x.CompanyId is null).ThenBy(x => x.Company, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(x => x.LastUtc).ThenBy(x => x.CampaignName, StringComparer.Ordinal).ThenBy(x => x.Channel, StringComparer.Ordinal)
            .ToList();
}
