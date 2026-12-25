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

        foreach (var text in new[] { "Total Campaigns", "1,993", "WhatsApp: Not Activated", "Export Excel", "Refresh", "Unassigned", "Campaign Mapping", "Advanced Filters" })
            Assert.Contains(text, html);
        Assert.DoesNotContain("style=\"", html);
        // Technical detail appears only for the campaign that was clicked.
        Assert.DoesNotContain("OUTBOUND-MESSAGE-SENT", html);
        var opened = await client.GetStringAsync("/CampaignTracking?from=2026-11-01&to=2026-11-30&show=1");
        Assert.Contains("OUTBOUND-MESSAGE-SENT", opened);
        Assert.Contains("Sending failed", opened);
        foreach (var text in new[] { "Status: Forced off", "Success rate", "99.70%", "Delivery failed", "Sent does not mean delivered", "All campaigns" })
            Assert.Contains(text, opened);
        // The list itself carries none of the details-only figures.
        // The summary cards show each channel's rate, bar and Unknown / Pending counts; the technical figures stay in the details.
        Assert.Contains("class=\"ct-bar\"", html);
        foreach (var text in new[] { "Forced off", "<progress" })
            Assert.DoesNotContain(text, html);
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

    private sealed class ListApi : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath != "/api/campaign-tracking") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var unread = MetricCellDto.Missing(MetricStates.NotDetermined);
            var unverified = new OutcomeSummaryDto(MetricCellDto.Of(488), unread, unread, null, 488);
            var sent = new OutcomeSummaryDto(MetricCellDto.Of(5), MetricCellDto.Of(5), MetricCellDto.Of(0), 100m, 0);
            var idle = new OutcomeSummaryDto(MetricCellDto.Of(0), MetricCellDto.Of(0), MetricCellDto.Of(0), null, 0);
            CampaignRowDto Row(int id, string name, OutcomeSummaryDto outcome, DateTime? last) => new(id, $"g{id}", null, "Unassigned", null, null, name,
                "Voice", "complete", false, outcome, CampaignOutcomeCounts.None with { Unknown = outcome.Unclassified }, MetricCellDto.Of(0), MetricCellDto.Of(0), last,
                last is { } at ? [new(DateOnly.FromDateTime(at), at, at, outcome.Unclassified, 0, 0, outcome.Unclassified)] : []);
            var report = new CampaignTrackingReportDto(new(2026, 11, 1), new(2026, 11, 30), default, default, Guid.NewGuid(), DateTime.UtcNow, true, [],
                new(unverified, sent, idle, 3),
                [Row(1, "Older campaign", sent, new DateTime(2026, 11, 2)), Row(2, "Idle campaign", idle, null), Row(3, "Latest campaign", unverified, new DateTime(2026, 11, 20))],
                [], new([], true, ["Dubai"], [], []), false);
            return Task.FromResult(FakeGenesys.Json(System.Text.Json.JsonSerializer.SerializeToElement(report,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))));
        }
    }

    [Fact]
    public async Task TheListHidesIdleCampaigns_SortsByLatestSending_AndNeverShowsAnUnverifiedZero()
    {
        using var factory = CollectionsWebHost.Factory(new ListApi());
        var client = factory.CreateClient();

        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/CampaignTracking?from=2026-11-01&to=2026-11-30"));
        Assert.DoesNotContain("Idle campaign", html);
        Assert.Contains("1 campaign(s) with no activity are hidden", html);
        Assert.True(html.IndexOf("Latest campaign", StringComparison.Ordinal) < html.IndexOf("Older campaign", StringComparison.Ordinal));
        Assert.Contains("Not determined", html);
        Assert.DoesNotContain("<details class=\"ct-advanced\" open", html);

        var all = await client.GetStringAsync("/CampaignTracking?from=2026-11-01&to=2026-11-30&inactive=true&emirate=Dubai");
        Assert.Contains("Idle campaign", all);
        Assert.Contains("<details class=\"ct-advanced\" open", all);

        // In the details view a day with unrecognised attempts and no success says so, not 0.
        var opened = await client.GetStringAsync("/CampaignTracking?from=2026-11-01&to=2026-11-30&show=3");
        Assert.Contains("<td class=\"cell-num\">Not determined</td>", opened);
        Assert.DoesNotContain("<td class=\"cell-num\">0</td><td class=\"cell-num\">0</td>", opened);
    }

    [Fact]
    public async Task ASummaryCardNumber_OpensTheCampaignRecordsBehindIt()
    {
        using var factory = CollectionsWebHost.Factory(new ListApi());
        var client = factory.CreateClient();

        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/CampaignTracking?from=2026-11-01&to=2026-11-30"));

        // ListApi's one Voice campaign with unknown calls is the one the card's number must open.
        Assert.Matches("<dt>Unknown</dt>\\s*<dd class=\"\">\\s*<a href=\"/CampaignTracking/Details\\?campaignId=3&outcome=unknown", html);
        Assert.DoesNotContain("outcome=pending", html);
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
