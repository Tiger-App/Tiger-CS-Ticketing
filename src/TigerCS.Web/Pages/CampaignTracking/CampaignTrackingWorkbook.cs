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
        ["Company", "Emirate", "Department", "Campaign Name", "Channel", "Status", "Sending Date", "Total Attempts", "Connected / Sent", "Failed", "Unknown",
         "Pending", "Success Rate"];

    public static readonly IReadOnlyList<string> DetailHeaders =
        ["Company", "Campaign Name", "Channel", "Emirate", "Department", "Genesys Campaign ID", "Answering machine", "Busy", "No answer",
         "Technical failure", "Sending failed", "Delivery confirmed", "Delivery failed", "Pending", "No recognised outcome", "Skipped",
         "Genesys attempted", "Genesys connected", "Person confirmed"];

    public static string FileName(CampaignTrackingReportDto report) =>
        $"campaign-tracking_{report.From:yyyy-MM-dd}_{report.To:yyyy-MM-dd}.xlsx";

    public static readonly IReadOnlyList<string> RecordHeaders =
        ["Customer Name", "Project", "Unit Code", "Related Units", "Unit Source / Note", "Phone", "Email", "Date (UAE)", "Outcome", "Reason",
         "Duration (seconds)", "Conversation ID", "Wrap-up Code", "Call Analysis / Delivery Status", "SIP Code", "Company", "Emirate", "Department",
         "Campaign Name", "Channel"];

    public static string RecordsFileName(CampaignConversationsDto records) =>
        $"campaign-records_{records.CampaignId}_{records.From:yyyy-MM-dd}_{records.To:yyyy-MM-dd}.xlsx";

    /// <summary>One row per record, with its project and unit. A record with several possible units lists them; none is put in Unit Code.</summary>
    public static byte[] WriteRecords(CampaignConversationsDto records)
    {
        var rows = new List<object[]> { RecordHeaders.Cast<object>().ToArray() };
        rows.AddRange(records.Records.Select(r => new object[]
        {
            r.CustomerName ?? "", r.Unit?.Project ?? "", r.Unit?.UnitCode ?? "",
            string.Join("; ", r.Unit?.RelatedUnits?.Select(u => $"{u.Project} {u.UnitCode}".Trim()) ?? []),
            r.Unit?.Note ?? r.Unit?.Source ?? "", r.Phone ?? "", r.Email ?? "", IndexModel.SentAt(r.StartUtc), r.Outcome, r.Reason,
            r.DurationSeconds is { } seconds ? (long)seconds : "", r.ConversationId, r.WrapUpCode ?? "", r.CallAnalysis ?? r.DeliveryStatus ?? "",
            r.SipCode is { } sip ? (long)sip : "", records.Company, records.Emirate ?? "", records.Department ?? "", records.CampaignName, records.Channel
        }));
        return Package(("Records", rows, [28, 28, 16, 36, 40, 18, 30, 20, 18, 52, 12, 40, 36, 44, 10, 22, 14, 20, 44, 12]));
    }

    public static byte[] Write(CampaignTrackingReportDto report, IReadOnlyList<(string Name, string Value)>? filters = null)
    {
        static object[] Outcome(OutcomeSummaryDto o) =>
            [Cell(o.Total), Cell(o.Success), Cell(o.Failed), Cell(IndexModel.Unknown(o)), Cell(IndexModel.Pending(o)), IndexModel.Rate(o)];

        var rows = new List<object[]> { Headers.Cast<object>().ToArray() };
        rows.AddRange(report.Rows.Select(r => (object[])[r.Company, r.Emirate ?? "", r.Department ?? "", r.CampaignName, r.Channel, IndexModel.StatusText(r.Status), IndexModel.SentAt(r.LastSentUtc), .. Outcome(r.Outcome)]));
        rows.AddRange(report.Totals.Select(t => (object[])[$"Total {t.Channel}", "", "", $"{t.Campaigns} campaign(s)", t.Channel, "", "", .. Outcome(t.Outcome)]));

        var details = new List<object[]> { DetailHeaders.Cast<object>().ToArray() };
        details.AddRange(report.Rows.Select(r =>
        {
            object Count(Func<CampaignOutcomeCounts, int> pick) => r.Breakdown is { } b ? (long)pick(b) : "Unavailable";
            return new[]
            {
                r.Company, r.CampaignName, r.Channel, r.Emirate ?? "", r.Department ?? "", r.GenesysCampaignId,
                Count(b => b.Machine), Count(b => b.Busy), Count(b => b.NoAnswer), Count(b => b.TechnicalFailure), Count(b => b.SendFailed),
                Count(b => b.Delivered), Count(b => b.DeliveryFailed), Count(b => b.Pending), Count(b => b.Unknown), Count(b => b.Skipped),
                Cell(r.Attempted), Cell(r.Connected),
                r.Channel != "Voice" ? "N/A" : Count(b => b.HumanConfirmed)
            };
        }));

        var summary = new List<object[]>
        {
            new object[] { "Measure", "Value" },
            new object[] { "From (UAE)", report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            new object[] { "To (UAE)", report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            new object[] { "Figures read at", UaeCalendar.ToUae(report.FetchedAtUtc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " " + UaeCalendar.ZoneLabel },
            new object[] { "Total Campaigns", (long)report.Summary.TotalCampaigns },
            new object[] { "Total Attempts", report.Summary.TotalAttempts is { } attempts ? Cell(attempts) : "" }
        };
        foreach (var (label, o, success) in new[] { ("Voice", report.Summary.Voice, "successful connections"), ("Email", report.Summary.Email, "sent"), ("WhatsApp", report.Summary.WhatsApp, "sent") })
        {
            summary.Add([$"{label} total attempts", Cell(o.Total)]);
            summary.Add([$"{label} {success}", Cell(o.Success)]);
            summary.Add([$"{label} failed", Cell(o.Failed)]);
            summary.Add([$"{label} unknown", Cell(IndexModel.Unknown(o))]);
            summary.Add([$"{label} pending", Cell(IndexModel.Pending(o))]);
            summary.Add([$"{label} success rate", IndexModel.Rate(o)]);
        }

        summary.Add(["Voice success definition", IndexModel.VoiceSuccessNote]);
        var calls = report.Rows.Where(r => r.Channel == "Voice").ToList();
        summary.Add(["Voice of which person confirmed", report.Summary.Voice.Total.Value is null || calls.Any(r => r.Breakdown is null)
            ? Cell(report.Summary.Voice.Success) : (long)calls.Sum(r => r.Breakdown!.HumanConfirmed)]);
        summary.Add(["Email delivery confirmed", report.Summary.Email.Total.Value is null ? Cell(report.Summary.Email.Total) : (long)report.Summary.Email.Delivered]);
        summary.AddRange((filters ?? []).Select(f => new object[] { $"Filter: {f.Name}", f.Value }));
        summary.AddRange(report.Sources.Where(s => s.Status != "Ok").Select(s => new object[] { $"Not available: {s.Source}", s.Detail ?? s.Status }));

        return Package(("Campaigns", rows, [22, 14, 24, 44, 12, 16, 20, 16, 16, 12, 12, 12, 14]), ("Summary", summary, [34, 60]),
            ("Details", details, [22, 44, 12, 14, 20, 40, 18, 10, 12, 18, 16, 18, 16, 10, 22, 10, 18, 18, 18]));
    }

    private static byte[] Package(params (string Name, List<object[]> Rows, double[] Widths)[] sheets)
    {
        const string head = """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""";
        var numbers = Enumerable.Range(1, sheets.Length).ToList();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var overrides = string.Concat(numbers.Select(i => $"""<Override PartName="/xl/worksheets/sheet{i}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>"""));
            ReceivablesWorkbook.Add(zip, "[Content_Types].xml",
                head + """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>""" + overrides + """<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
            ReceivablesWorkbook.Add(zip, "_rels/.rels",
                head + """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            var entries = string.Concat(numbers.Select(i => $"""<sheet name="{sheets[i - 1].Name}" sheetId="{i}" r:id="rId{i}"/>"""));
            ReceivablesWorkbook.Add(zip, "xl/workbook.xml",
                head + """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""" + entries + "</sheets></workbook>");
            var links = string.Concat(numbers.Select(i => $"""<Relationship Id="rId{i}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{i}.xml"/>"""));
            ReceivablesWorkbook.Add(zip, "xl/_rels/workbook.xml.rels",
                head + """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""" + links + $"""<Relationship Id="rId{sheets.Length + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
            ReceivablesWorkbook.Add(zip, "xl/styles.xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/><xf numFmtId="3" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""");
            foreach (var i in numbers)
                ReceivablesWorkbook.Add(zip, $"xl/worksheets/sheet{i}.xml", Sheet(sheets[i - 1].Rows, sheets[i - 1].Widths));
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
