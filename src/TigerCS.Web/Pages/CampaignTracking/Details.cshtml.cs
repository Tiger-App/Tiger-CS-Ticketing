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

    public async Task<IActionResult> OnGetAsync(int campaignId, DateOnly? from, DateOnly? to, string? outcome, Guid? snapshotId,
        CancellationToken cancellationToken, [FromQuery(Name = "p")] int number = 1)
    {
        var result = await client.GetConversationsAsync(campaignId, from, to, outcome, number, snapshotId, cancellationToken);
        if (result.Outcome == ApiOutcome.Forbidden) return Forbid();
        Records = result.IsSuccess ? result.Value : null;
        Error = result.Detail;
        return Page();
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

    public string Href(string filter, int page = 1) =>
        $"/CampaignTracking/Details?campaignId={Records!.CampaignId}&outcome={filter}&from={Records.From:yyyy-MM-dd}&to={Records.To:yyyy-MM-dd}&snapshotId={Records.SnapshotId}"
        + (page > 1 ? $"&p={page}" : "");
}
