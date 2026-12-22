extern alias TigerCsWeb;

using System.IO.Compression;
using System.Xml.Linq;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCsWeb::TigerCS.Web.Pages.CampaignTracking;

namespace TigerCS.Tests.CampaignTracking;

public sealed class CampaignTrackingWorkbookTests
{
    private static CampaignRowDto Row(string name, string channel, MetricCellDto attempted, MetricCellDto connected) =>
        new(1, name, 1, "Tiger Properties", null, null, name, channel, "on", false, attempted, connected,
            MetricCellDto.Missing(MetricStates.NotVerified), MetricCellDto.Missing(MetricStates.NotVerified), MetricCellDto.Missing(MetricStates.NotVerified));

    [Fact]
    public void TheSheetCarriesTheDisplayedFigures_TotalsAddUp_AndUnknownIsNotZero()
    {
        var unknown = MetricCellDto.Missing(MetricStates.NotVerified);
        var report = new CampaignTrackingReportDto(new(2026, 11, 1), new(2026, 11, 30), default, default, Guid.NewGuid(), DateTime.UtcNow, true, [],
            new(MetricCellDto.Of(3107), MetricCellDto.Missing(MetricStates.FilteredOut), MetricCellDto.Missing(MetricStates.NotActivated), 2),
            [Row("=HYPERLINK(1)", "Email", MetricCellDto.Missing(MetricStates.NotReported), MetricCellDto.Of(1993)),
             Row("Follow Up", "Email", MetricCellDto.Missing(MetricStates.NotReported), MetricCellDto.Of(1114))],
            [new("Email", 2, MetricCellDto.Missing(MetricStates.NotReported), MetricCellDto.Of(3107), unknown, unknown, unknown)],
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
        Assert.Equal("=HYPERLINK(1)", rows[1][2]);
        Assert.Equal(3107, rows[1..3].Sum(r => long.Parse(r[6])));
        Assert.Equal("3107", rows[3][6]);
        Assert.Equal("Not reported", rows[3][5]);
        Assert.DoesNotContain(rows.Skip(1).SelectMany(r => r.Skip(5)), v => v == "0");

        var summary = Sheet("xl/worksheets/sheet2.xml").ToDictionary(r => r[0], r => r[1]);
        Assert.Equal("3107", summary["Email Outbound Connected"]);
        Assert.Equal("Not Activated", summary["WhatsApp Sent"]);
    }
}
