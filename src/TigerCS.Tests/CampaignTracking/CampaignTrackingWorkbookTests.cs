extern alias TigerCsWeb;

using System.IO.Compression;
using System.Xml.Linq;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCsWeb::TigerCS.Web.Pages.CampaignTracking;

namespace TigerCS.Tests.CampaignTracking;

public sealed class CampaignTrackingWorkbookTests
{
    private static OutcomeSummaryDto Outcome(long total, long success, int unknown = 0) =>
        new(MetricCellDto.Of(total), MetricCellDto.Of(success), MetricCellDto.Of(total - success - unknown), Math.Round(success * 100m / total, 1), unknown);

    private static CampaignRowDto Row(string name, OutcomeSummaryDto outcome, CampaignOutcomeCounts? counts) =>
        new(1, "gen-1", 1, "Tiger Properties", null, null, name, "Email", "on", false, outcome, counts,
            MetricCellDto.Missing(MetricStates.NotReported), MetricCellDto.Of(1993));

    [Fact]
    public void TheSheetCarriesTheDisplayedFigures_AndUnknownIsNotZero()
    {
        var unavailable = MetricCellDto.Missing(MetricStates.Unavailable);
        var report = new CampaignTrackingReportDto(new(2026, 11, 1), new(2026, 11, 30), default, default, Guid.NewGuid(), DateTime.UtcNow, true, [],
            new(new(unavailable, unavailable, unavailable, null, 0), Outcome(30, 20, 1), new(unavailable, unavailable, unavailable, null, 0), 2),
            [Row("=HYPERLINK(1)", Outcome(10, 5), CampaignOutcomeCounts.None with { SendFailed = 5 }),
             Row("Follow Up", new(unavailable, unavailable, unavailable, null, 0), null)],
            [new("Email", 2, Outcome(30, 20, 1))],
            new([], true, [], [], []), false);

        using var zip = new ZipArchive(new MemoryStream(CampaignTrackingWorkbook.Write(report)));
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        List<List<string>> Sheet(string name)
        {
            using var stream = zip.GetEntry(name)!.Open();
            var xml = XDocument.Load(stream);
            Assert.Empty(xml.Descendants(ns + "f"));
            return xml.Descendants(ns + "row").Select(r => r.Elements(ns + "c").Select(c => c.Value).ToList()).ToList();
        }

        var rows = Sheet("xl/worksheets/sheet1.xml");
        Assert.Equal(CampaignTrackingWorkbook.Headers, rows[0]);
        Assert.Equal(["Tiger Properties", "", "", "=HYPERLINK(1)", "Email", "On", "—", "10", "5", "5", "0", "0", "50.00%"], rows[1]);
        Assert.Equal(["Unavailable", "Unavailable", "Unavailable"], rows[2][7..10]);
        Assert.Equal("66.70% *", rows[3][12]);
        var details = Sheet("xl/worksheets/sheet3.xml");
        Assert.Equal(CampaignTrackingWorkbook.DetailHeaders, details[0]);
        Assert.Equal("5", details[1][10]);
        Assert.Equal("Unavailable", details[2][10]);

        var summary = Sheet("xl/worksheets/sheet2.xml").ToDictionary(r => r[0], r => r[1]);
        Assert.Equal("20", summary["Email sent"]);
        Assert.Equal("Unavailable", summary["WhatsApp sent"]);
    }
}
