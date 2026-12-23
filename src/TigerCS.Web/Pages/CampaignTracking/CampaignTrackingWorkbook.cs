using System.Globalization;
using System.IO.Compression;
using System.Text;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Domain.Common;
using TigerCS.Web.Pages.Collections;

namespace TigerCS.Web.Pages.CampaignTracking;

/// <summary>
/// The Campaign Tracking Excel export (.xlsx): a Campaigns sheet with exactly the report's rows and per-channel totals, and a Summary sheet with the
/// period and the four cards. A pure presentation of <see cref="CampaignTrackingReportDto"/>. Text cells are inline strings, never formulas.
/// </summary>
public static class CampaignTrackingWorkbook
{
    public static readonly IReadOnlyList<string> Headers =
        ["Company", "Campaign Name", "Channel", "Status", "Sending Date", "Total Attempts", "Success", "Failed", "Pending / Unknown", "Success Rate"];

    public static readonly IReadOnlyList<string> DetailHeaders =
        ["Company", "Campaign Name", "Channel", "Emirate", "Department", "Genesys Campaign ID", "Answering machine", "Busy", "No answer",
         "Technical failure", "Sending failed", "Delivery confirmed", "Delivery failed", "Pending", "No recognised outcome", "Skipped",
         "Genesys attempted", "Genesys connected"];

    public static string FileName(CampaignTrackingReportDto report) =>
        $"campaign-tracking_{report.From:yyyy-MM-dd}_{report.To:yyyy-MM-dd}.xlsx";

    public static byte[] Write(CampaignTrackingReportDto report)
    {
        static object[] Outcome(OutcomeSummaryDto o) => [Cell(o.Total), Cell(o.Success), Cell(o.Failed), Cell(IndexModel.Open(o)), IndexModel.Rate(o)];

        var rows = new List<object[]> { Headers.Cast<object>().ToArray() };
        rows.AddRange(report.Rows.Select(r => (object[])[r.Company, r.CampaignName, r.Channel, IndexModel.StatusText(r.Status), IndexModel.SentAt(r.LastSentUtc), .. Outcome(r.Outcome)]));
        rows.AddRange(report.Totals.Select(t => (object[])[$"Total {t.Channel}", $"{t.Campaigns} campaign(s)", t.Channel, "", "", .. Outcome(t.Outcome)]));

        var details = new List<object[]> { DetailHeaders.Cast<object>().ToArray() };
        details.AddRange(report.Rows.Select(r =>
        {
            object Count(Func<CampaignOutcomeCounts, int> pick) => r.Breakdown is { } b ? (long)pick(b) : "Unavailable";
            return new[]
            {
                r.Company, r.CampaignName, r.Channel, r.Emirate ?? "", r.Department ?? "", r.GenesysCampaignId,
                Count(b => b.Machine), Count(b => b.Busy), Count(b => b.NoAnswer), Count(b => b.TechnicalFailure), Count(b => b.SendFailed),
                Count(b => b.Delivered), Count(b => b.DeliveryFailed), Count(b => b.Pending), Count(b => b.Unknown), Count(b => b.Skipped),
                Cell(r.Attempted), Cell(r.Connected)
            };
        }));

        var summary = new List<object[]>
        {
            new object[] { "Measure", "Value" },
            new object[] { "From (UAE)", report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            new object[] { "To (UAE)", report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            new object[] { "Figures read at", UaeCalendar.ToUae(report.FetchedAtUtc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " " + UaeCalendar.ZoneLabel },
            new object[] { "Voice answered by a person", Cell(report.Summary.Voice.Success) },
            new object[] { "Email sent", Cell(report.Summary.Email.Success) },
            new object[] { "WhatsApp sent", Cell(report.Summary.WhatsApp.Success) },
            new object[] { "Total Campaigns", (long)report.Summary.TotalCampaigns }
        };
        summary.AddRange(report.Sources.Where(s => s.Status != "Ok").Select(s => new object[] { $"Not available: {s.Source}", s.Detail ?? s.Status }));

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            ReceivablesWorkbook.Add(zip, "[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/worksheets/sheet3.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
            ReceivablesWorkbook.Add(zip, "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            ReceivablesWorkbook.Add(zip, "xl/workbook.xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Campaigns" sheetId="1" r:id="rId1"/><sheet name="Summary" sheetId="2" r:id="rId2"/><sheet name="Details" sheetId="3" r:id="rId4"/></sheets></workbook>""");
            ReceivablesWorkbook.Add(zip, "xl/_rels/workbook.xml.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/><Relationship Id="rId4" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet3.xml"/></Relationships>""");
            ReceivablesWorkbook.Add(zip, "xl/styles.xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/><xf numFmtId="3" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""");
            ReceivablesWorkbook.Add(zip, "xl/worksheets/sheet1.xml", Sheet(rows, [22, 44, 14, 16, 20, 16, 13, 13, 18, 14]));
            ReceivablesWorkbook.Add(zip, "xl/worksheets/sheet2.xml", Sheet(summary, [34, 60]));
            ReceivablesWorkbook.Add(zip, "xl/worksheets/sheet3.xml", Sheet(details, [22, 44, 12, 14, 20, 40, 18, 10, 12, 18, 16, 18, 16, 10, 22, 10, 18, 18]));
        }

        return buffer.ToArray();
    }

    // A number stays a number; an unknown figure is its label, so a SUM in Excel never counts it as zero silently next to real zeros.
    private static object Cell(MetricCellDto cell) => cell.Value is { } value ? value : MetricStates.Label(cell.State);

    private static string Sheet(List<object[]> rows, double[] widths)
    {
        var xml = new StringBuilder();
        xml.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews><cols>""");
        for (var i = 0; i < widths.Length; i++)
            xml.Append(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{widths[i]}\" customWidth=\"1\"/>");
        xml.Append("</cols><sheetData>");
        for (var r = 0; r < rows.Count; r++)
        {
            xml.Append(CultureInfo.InvariantCulture, $"<row r=\"{r + 1}\">");
            for (var c = 0; c < rows[r].Length; c++)
            {
                var reference = $"{(char)('A' + c)}{r + 1}";
                if (rows[r][c] is long number)
                    xml.Append(CultureInfo.InvariantCulture, $"<c r=\"{reference}\" s=\"2\"><v>{number}</v></c>");
                else
                    xml.Append(CultureInfo.InvariantCulture, $"<c r=\"{reference}\" t=\"inlineStr\"{(r == 0 ? " s=\"1\"" : "")}><is><t xml:space=\"preserve\">{ReceivablesWorkbook.Escape(rows[r][c].ToString() ?? "")}</t></is></c>");
            }

            xml.Append("</row>");
        }

        xml.Append("</sheetData></worksheet>");
        return xml.ToString();
    }
}
