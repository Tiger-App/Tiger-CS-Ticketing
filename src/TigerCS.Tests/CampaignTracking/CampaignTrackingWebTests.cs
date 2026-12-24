extern alias TigerCsWeb;

using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Tests.Web;

namespace TigerCS.Tests.CampaignTracking;

/// <summary>The rendered pages over a fake Api: what a CS Manager sees, and that the export is the snapshot on screen.</summary>
public sealed class CampaignTrackingWebTests
{
    private sealed class Api : HttpMessageHandler
    {
        public static readonly Guid Snapshot = Guid.NewGuid();
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!.PathAndQuery);
            if (request.RequestUri!.AbsolutePath == "/api/campaign-tracking")
            {
                var none = new OutcomeSummaryDto(MetricCellDto.Missing(MetricStates.NotActivated), MetricCellDto.Missing(MetricStates.NotActivated),
                    MetricCellDto.Missing(MetricStates.NotActivated), null, 0);
                var email = new OutcomeSummaryDto(MetricCellDto.Of(2000), MetricCellDto.Of(1993), MetricCellDto.Of(7), 99.7m, 0);
                var counts = CampaignOutcomeCounts.None with { Success = 1993, SendFailed = 7, Codes = [new("Wrap-up code", "OUTBOUND-MESSAGE-SENT", 1993)] };
                return Task.FromResult(FakeGenesys.Json(Camel(new CampaignTrackingReportDto(new(2026, 11, 1), new(2026, 11, 30), default, default, Snapshot, DateTime.UtcNow,
                    true, [], new(none, email, none, 1),
                    [new(1, "a", null, "Unassigned", null, null, "Email - Current Month", "Email", "forced_off", false, email, counts,
                        MetricCellDto.Missing(MetricStates.NotReported), MetricCellDto.Of(1993))],
                    [new("Email", 1, email)],
                    new([], true, ["Dubai"], [], []), false))));
            }

            if (request.RequestUri.AbsolutePath == "/api/campaign-tracking/1/conversations")
            {
                return Task.FromResult(FakeGenesys.Json(Camel(new CampaignConversationsDto(1, "Email - Current Month", "Tiger Properties", "Email", "success",
                    new(2026, 11, 1), new(2026, 11, 30), Snapshot, DateTime.UtcNow, true, null, 60, 1, 50, [new("Sent", "OUTBOUND-MESSAGE-SENT", null, "Sent", 60)],
                    [new("conv-1", new DateTime(2026, 11, 5, 9, 30, 0), "Test Customer", null, "test@example.test", "Sent", "OUTBOUND-MESSAGE-SENT", null, "Sent", null, null,
                        "Sent; delivery not confirmed", Unit: new("Tower A", null, "CRM", "Customer has 2 units", [new("Tower A", "A-1"), new("Tower A", "A-2")]))],
                    [new("all", 60), new("success", 60)]))));
            }

            if (request.RequestUri.AbsolutePath == "/api/campaign-tracking/mappings")
            {
                return Task.FromResult(FakeGenesys.Json(Camel(new CampaignMappingPageDto(
                    [new(1, "a", "Email - Current Month", "Email", "Tiger_Properties", "on", false, null, null, null, null)],
                    [new(1, "Tiger Properties", true, true)], [], ["Dubai"], []))));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        // FakeGenesys.Json serializes property names as written; the Api answers camelCase.
        private static System.Text.Json.JsonElement Camel<T>(T value) =>
            System.Text.Json.JsonSerializer.SerializeToElement(value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    }

    [Fact]
    public async Task ThePageShowsFiguresOrReasons_AndExportUsesTheSnapshotOnScreen()
    {
        var api = new Api();
        using var factory = CollectionsWebHost.Factory(api);
        var client = factory.CreateClient();

        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/CampaignTracking?from=2026-11-01&to=2026-11-30&channel=Email"));

        foreach (var text in new[] { "Total Attempts", "Success Rate", "99.7%", "Total Campaigns", "1,993", "Not Activated", "Export Excel", "Refresh", "Unassigned", "Campaign Mapping", "Forced off" })
            Assert.Contains(text, html);
        Assert.DoesNotContain("style=\"", html);
        // Technical detail appears only for the campaign that was clicked.
        Assert.DoesNotContain("OUTBOUND-MESSAGE-SENT", html);
        var opened = await client.GetStringAsync("/CampaignTracking?from=2026-11-01&to=2026-11-30&show=1");
        Assert.Contains("OUTBOUND-MESSAGE-SENT", opened);
        Assert.Contains("Sending failed", opened);
        var records = Regex.Match(html, "href=\"(/CampaignTracking/Details\\?campaignId=1&outcome=success[^\"]*)\"").Groups[1].Value;
        var details = WebUtility.HtmlDecode(await client.GetStringAsync(records));
        foreach (var text in new[] { "Test Customer", "test@example.test", "conv-1", "05 Nov 2026 13:30", "Next", "Delivered", "Unit Code", "Tower A",
            "2 units, campaign unit unknown", "A-2", "Sent; delivery not confirmed", "View Details", "Export Excel" })
            Assert.Contains(text, details);
        // Raw Genesys values are inside the collapsed technical details, not in a column.
        Assert.DoesNotContain("<th scope=\"col\">Conversation ID</th>", details);
        Assert.Contains("<details class=\"ct-tech\">", details);
        var recordsFile = await client.GetAsync(Regex.Match(details, "href=\"(/CampaignTracking/Details\\?handler=Export[^\"]*)\"").Groups[1].Value);
        using (var workbook = new ZipArchive(await recordsFile.Content.ReadAsStreamAsync()))
        {
            using var reader = new StreamReader(workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var xml = await reader.ReadToEndAsync();
            foreach (var text in new[] { "Unit Code", "Related Units", "Tower A A-1; Tower A A-2", "conv-1" }) Assert.Contains(text, xml);
        }

        Assert.Contains(api.Requests, r => r.Contains("all=true"));
        Assert.DoesNotContain("style=\"", details);
        Assert.Contains("site.css", details); // inside the site layout
        Assert.Contains(api.Requests, r => r.StartsWith("/api/campaign-tracking/1/conversations", StringComparison.Ordinal) && r.Contains("outcome=success"));
        var export = Regex.Match(html, "href=\"(/CampaignTracking\\?handler=Export[^\"]*)\"").Groups[1].Value;
        Assert.Contains($"snapshotId={Api.Snapshot}", export);
        Assert.Contains("channel=Email", export);

        var file = await client.GetAsync(export);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.Content.Headers.ContentType!.MediaType);
        using var zip = new ZipArchive(await file.Content.ReadAsStreamAsync());
        using var sheet = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        Assert.Contains("<v>1993</v>", await sheet.ReadToEndAsync());
        Assert.Contains(api.Requests, r => r.Contains($"snapshotId={Api.Snapshot}"));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Apply the AddCampaignTracking migration.")]
    [InlineData(HttpStatusCode.NotFound, "has no Campaign Tracking endpoint")]
    [InlineData(HttpStatusCode.InternalServerError, "The TigerCS.Api log shows the error.")]
    public async Task AFailedReportSaysWhy(HttpStatusCode status, string expected)
    {
        using var factory = CollectionsWebHost.Factory(new Failing(status));
        var html = WebUtility.HtmlDecode(await factory.CreateClient().GetStringAsync("/CampaignTracking"));
        Assert.Contains(expected, html);
    }

    private sealed class Failing(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("{\"detail\":\"Apply the AddCampaignTracking migration.\"}", System.Text.Encoding.UTF8, "application/problem+json")
            });
    }

    [Fact]
    public async Task TheMappingPageRenders()
    {
        using var factory = CollectionsWebHost.Factory(new Api());
        var html = await factory.CreateClient().GetStringAsync("/CampaignTracking/Mapping");
        Assert.Contains("Email - Current Month", html);
        Assert.Contains("Unassigned", html);
        Assert.Contains("__RequestVerificationToken", html);
        Assert.Contains("form=\"bulk-assign\"", html);
        Assert.Contains("Assign to ticked", html);
        Assert.DoesNotContain("style=\"", html);
    }
}
