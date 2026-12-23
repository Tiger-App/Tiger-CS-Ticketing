namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>The most recent actual sending of one company on one channel: a campaign and the UAE day it had conversations on.</summary>
public sealed record LatestCampaignExecutionDto(
    int CampaignId, int? CompanyId, string Company, string Channel, string CampaignName, DateOnly SendingDate, DateTime LastUtc, OutcomeSummaryDto Outcome);

/// <summary>
/// Reads the latest execution per company and channel out of a Campaign Tracking report. The report is already limited to the viewer's companies;
/// nothing is read again here. Only recorded conversations count: a campaign's creation or modification date is never a sending date.
/// </summary>
public static class LatestCampaignExecutions
{
    public static IReadOnlyList<LatestCampaignExecutionDto> From(CampaignTrackingReportDto report) =>
        report.Rows
            .Where(r => r.Executions is { Count: > 0 })
            .SelectMany(r => r.Executions!.Select(e => (Row: r, Execution: e)))
            .GroupBy(x => (x.Row.CompanyId, x.Row.Channel))
            .Select(g => g.OrderByDescending(x => x.Execution.LastUtc).ThenBy(x => x.Row.CampaignName, StringComparer.Ordinal).First())
            .Select(x => new LatestCampaignExecutionDto(x.Row.CampaignId, x.Row.CompanyId, x.Row.Company, x.Row.Channel, x.Row.CampaignName,
                x.Execution.Date, x.Execution.LastUtc,
                CampaignTrackingAppService.Summarise(x.Execution.Attempts, x.Execution.Success, x.Execution.Failed, x.Execution.Unclassified)))
            .OrderBy(x => x.CompanyId is null).ThenBy(x => x.Company, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Channel, StringComparer.Ordinal)
            .ToList();
}
