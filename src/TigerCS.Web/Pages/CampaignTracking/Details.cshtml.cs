using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages.CampaignTracking;

/// <summary>The records behind one number of the report. The Api decides who may see them; nothing is cached by the browser.</summary>
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DetailsModel(CampaignTrackingApiClient client) : PageModel
{
    public CampaignConversationsDto? Records { get; private set; }
    public string? Error { get; private set; }

    /// <summary>The report's filters, to return to. Only ever appended to the report's own path.</summary>
    public string? Back { get; private set; }

    public async Task<IActionResult> OnGetAsync(int campaignId, DateOnly? from, DateOnly? to, string? outcome, Guid? snapshotId, string? q,
        string? back, CancellationToken cancellationToken, [FromQuery(Name = "p")] int number = 1)
    {
        Back = back;
        var result = await client.GetConversationsAsync(campaignId, from, to, outcome, number, snapshotId, cancellationToken, q);
        if (result.Outcome == ApiOutcome.Forbidden) return Forbid();
        Records = result.IsSuccess ? result.Value : null;
        Error = result.Detail;
        return Page();
    }

    /// <summary>Export Excel: every record matching the outcome and search on screen, not only this page.</summary>
    public async Task<IActionResult> OnGetExportAsync(int campaignId, DateOnly? from, DateOnly? to, string? outcome, Guid? snapshotId, string? q,
        CancellationToken cancellationToken)
    {
        var result = await client.GetConversationsAsync(campaignId, from, to, outcome, 1, snapshotId, cancellationToken, q, all: true);
        if (result.Outcome == ApiOutcome.Forbidden) return Forbid();
        if (!result.IsSuccess || result.Value is not { Available: true } records)
        {
            TempData["CampaignTrackingError"] = result.Detail ?? "The export could not be produced. Reload the report and try again.";
            return RedirectToPage("/CampaignTracking/Index");
        }

        return File(CampaignTrackingWorkbook.WriteRecords(records), Collections.ReceivablesWorkbook.ContentType,
            CampaignTrackingWorkbook.RecordsFileName(records));
    }

    public static readonly (string Filter, string Label)[] VoiceFilters =
        [("all", "All attempts"), ("success", "Human answered"), ("noanswer", "No answer"), ("busy", "Busy"), ("machine", "Answering machine"),
         ("technical", "Technical failure"), ("pending", "Pending"), ("unknown", "Unknown")];

    public static readonly (string Filter, string Label)[] MessageFilters =
        [("all", "All attempts"), ("success", "Sent"), ("sendfailed", "Failed"), ("delivered", "Delivered"), ("deliveryfailed", "Delivery failed"),
         ("pending", "Pending"), ("unknown", "Unknown")];

    public static string Title(string filter) => filter switch
    {
        "failed" => "Failed",
        "open" => "Pending / Unknown",
        _ => VoiceFilters.Concat(MessageFilters).FirstOrDefault(f => f.Filter == filter).Label ?? filter
    };

    public static string Duration(int? seconds) => seconds is { } s ? $"{s / 60}:{s % 60:00}" : "—";

    public string Href(string filter, int page = 1) => "/CampaignTracking/Details?" + Query(filter) + (page > 1 ? $"&p={page}" : "");

    public string ExportHref() => "/CampaignTracking/Details?handler=Export&" + Query(Records!.Filter);

    public string BackHref() => "/CampaignTracking?" + (string.IsNullOrEmpty(Back) ? $"from={Records!.From:yyyy-MM-dd}&to={Records.To:yyyy-MM-dd}" : Back);

    private string Query(string filter) =>
        $"campaignId={Records!.CampaignId}&outcome={filter}&from={Records.From:yyyy-MM-dd}&to={Records.To:yyyy-MM-dd}&snapshotId={Records.SnapshotId}"
        + (Records.Search is null ? "" : $"&q={Uri.EscapeDataString(Records.Search)}")
        + (string.IsNullOrEmpty(Back) ? "" : $"&back={Uri.EscapeDataString(Back)}");
}
