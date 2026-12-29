using TigerCS.Application.Modules.CampaignTracking;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Domain.Common;

namespace TigerCS.Web.Pages.ManagementDashboard;

/// <summary>The filters an export was taken with, by name; null = not filtered.</summary>
public sealed record ManagementExportFilters(string? Company = null, string? Department = null, string? Emirate = null);

/// <summary>
/// The Management Dashboard Excel export (.xlsx): the same figures the page shows for the same UAE date range - a summary row per company, Unclassified and the overall row, then sheets for
/// departments, sources, closing actors, employee closures and the period's campaigns - written with System.IO.Compression only, like the other in-repo workbooks. A pure presentation of <see cref="ManagementDashboardDto"/>;
/// nothing is recomputed here. The data itself comes from the Api, which has already refused any caller who is not a management role.
/// </summary>
public static class ManagementDashboardWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string SheetName = "Management Dashboard";

    public static readonly IReadOnlyList<string> Headers =
    [
        "Company", "Total Tickets", "Open Tickets", "Closed Tickets", "SLA Breached Tickets", "SLA Compliance %",
        "Average Review Score", "Closed by Human Agent", "Closed by AI Agent", "Received Now Closed", "Closure Rate %",
        "Closed by Other / System", "Received Still Open", "Received Awaiting Closure", "Awaiting Closure (current)",
        "Reviewed Tickets", "Not Reviewed Tickets", "SLA Met", "SLA Evaluated"
    ];

    private static readonly double[] Widths = [26, 14, 14, 14, 20, 18, 20, 22, 20, 20, 16, 24, 20, 26, 26, 20, 22, 12, 16];

    public static string FileName(ManagementDashboardDto data) =>
        $"management-dashboard_{data.DateFrom:yyyy-MM-dd}_{data.DateTo:yyyy-MM-dd}.xlsx";

    /// <summary>The summary rows in export order: the companies, Unclassified, then the overall row.</summary>
    public static IReadOnlyList<ManagementCompanyStatsDto> Rows(ManagementDashboardDto data) =>
        [.. data.Companies, data.Unclassified, data.Overall];

    public static byte[] Write(ManagementDashboardDto data, ManagementExportFilters? filters = null, ManagementCampaignsView? campaigns = null)
    {
        filters ??= new ManagementExportFilters();
        var sheets = new List<(string Name, string Xml)> { (SheetName, Sheet(data, filters)) };
        sheets.AddRange(DetailSheets(data, campaigns));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var overrides = string.Concat(sheets.Select((_, n) =>
                $"""<Override PartName="/xl/worksheets/sheet{n + 1}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>"""));
            Add(zip, "[Content_Types].xml",
                $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>{overrides}<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
            Add(zip, "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            var names = string.Concat(sheets.Select((x, n) => $"""<sheet name="{Escape(x.Name)}" sheetId="{n + 1}" r:id="rId{n + 1}"/>"""));
            Add(zip, "xl/workbook.xml",
                $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>{names}</sheets></workbook>""");
            var links = string.Concat(sheets.Select((_, n) =>
                $"""<Relationship Id="rId{n + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{n + 1}.xml"/>"""));
            Add(zip, "xl/_rels/workbook.xml.rels",
                $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{links}<Relationship Id="rId{sheets.Count + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
            // Style 0 = default, 1 = bold header on a blue-grey fill, 2 = number 0.0, 3 = bold label, 4 = bold integer (the overall row), 5 = bold 0.0, 6 = bold title.
            Add(zip, "xl/styles.xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><numFmts count="1"><numFmt numFmtId="164" formatCode="0.0"/></numFmts><fonts count="3"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="14"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFD9E1F2"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="2"><border><left/><right/><top/><bottom/><diagonal/></border><border><left/><right/><top style="thin"><color auto="1"/></top><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="7"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1"/><xf numFmtId="164" fontId="1" fillId="0" borderId="1" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1"/><xf numFmtId="0" fontId="2" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""");
            for (var n = 0; n < sheets.Count; n++) Add(zip, $"xl/worksheets/sheet{n + 1}.xml", sheets[n].Xml);
        }
        return buffer.ToArray();
    }

    private static string Sheet(ManagementDashboardDto data, ManagementExportFilters filters)
    {
        var rows = Rows(data);
        var xml = new StringBuilder(1024 + rows.Count * 512);
        xml.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        xml.Append("<sheetFormatPr defaultRowHeight=\"15\"/><cols>");
        for (var i = 0; i < Widths.Length; i++)
            xml.Append(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{Widths[i]}\" customWidth=\"1\"/>");
        xml.Append("</cols><sheetData>");
        xml.Append("<row r=\"1\">").Append(Text("A1", "Management Dashboard", 6)).Append("</row>");
        xml.Append("<row r=\"2\">").Append(Text("A2", $"Period (UAE): {data.DateFrom:yyyy-MM-dd} to {data.DateTo:yyyy-MM-dd} · Figures as of {UaeCalendar.ToUae(data.GeneratedAtUtc):yyyy-MM-dd HH:mm:ss} UAE")).Append("</row>");
        xml.Append("<row r=\"3\">").Append(Text("A3",
            $"Company: {filters.Company ?? "All"} · Department: {filters.Department ?? "All"} · Emirate (campaigns only): {filters.Emirate ?? "All"}"
            + (data.UnclassifiedNeedingCompany > 0 ? $" · Unclassified needing Hirmas or Sabeel: {data.UnclassifiedNeedingCompany}" : string.Empty))).Append("</row>");
        xml.Append("<row r=\"4\">");
        for (var i = 0; i < Headers.Count; i++) xml.Append(Text($"{(char)('A' + i)}4", Headers[i], 1));
        xml.Append("</row>");

        var r = 5;
        foreach (var row in rows)
        {
            var overall = ReferenceEquals(row, data.Overall);
            xml.Append(CultureInfo.InvariantCulture, $"<row r=\"{r}\">");
            xml.Append(Text($"A{r}", row.CompanyName, overall ? 3 : 0))
               .Append(Int($"B{r}", row.TotalTickets, overall)).Append(Int($"C{r}", row.OpenTickets, overall)).Append(Int($"D{r}", row.ClosedTickets, overall))
               .Append(Int($"E{r}", row.SlaBreachedTickets, overall)).Append(Decimal($"F{r}", row.SlaCompliancePercent, overall))
               .Append(Decimal($"G{r}", row.AverageReviewScore, overall)).Append(Int($"H{r}", row.ClosedByHumanAgent, overall)).Append(Int($"I{r}", row.ClosedByAiAgent, overall))
               .Append(Int($"J{r}", row.CreatedThenClosedTickets, overall)).Append(Decimal($"K{r}", row.ClosureRatePercent, overall))
               .Append(Int($"L{r}", row.ClosedByOther, overall)).Append(Int($"M{r}", row.CreatedStillOpenTickets, overall))
               .Append(Int($"N{r}", row.CreatedAwaitingClosureTickets, overall)).Append(Int($"O{r}", row.AwaitingClosureTickets, overall))
               .Append(Int($"P{r}", row.ReviewedTickets, overall)).Append(Int($"Q{r}", row.NotReviewedTickets, overall))
               .Append(Int($"R{r}", row.SlaMet, overall)).Append(Int($"S{r}", row.SlaEvaluated, overall));
            xml.Append("</row>");
            r++;
        }

        xml.Append("</sheetData></worksheet>");
        return xml.ToString();
    }

    private static IEnumerable<(string Name, string Xml)> DetailSheets(ManagementDashboardDto data, ManagementCampaignsView? campaigns)
    {
        yield return ("Departments", Table(
            ["Company", "Department", "Total Tickets", "Open Tickets", "Closed Tickets", "SLA Breached Tickets", "SLA Compliance %",
                "Average Review Score", "Closed by Human Agent", "Closed by AI Agent", "Received Now Closed", "Closure Rate %",
                "Closed by Other / System", "Received Still Open", "Received Awaiting Closure", "Awaiting Closure (current)",
                "Reviewed Tickets", "Not Reviewed Tickets", "SLA Met", "SLA Evaluated"],
            data.Companies.Append(data.Unclassified).SelectMany(c => (c.Departments ?? []).Select(d => new object?[]
            {
                c.CompanyName, d.CompanyName, d.TotalTickets, d.OpenTickets, d.ClosedTickets, d.SlaBreachedTickets, d.SlaCompliancePercent,
                d.AverageReviewScore, d.ClosedByHumanAgent, d.ClosedByAiAgent, d.CreatedThenClosedTickets, d.ClosureRatePercent,
                d.ClosedByOther, d.CreatedStillOpenTickets, d.CreatedAwaitingClosureTickets, d.AwaitingClosureTickets,
                d.ReviewedTickets, d.NotReviewedTickets, d.SlaMet, d.SlaEvaluated
            }))));
        yield return ("Tickets by Source", Table(["Source", "Tickets received"],
            (data.Sources ?? []).Select(x => new object?[] { x.Name, x.Tickets })));
        yield return ("Closed By", Table(["Closed by", "Tickets closed"],
            (data.ClosedBy ?? []).Select(x => new object?[]
            {
                x.ClosedBy,
                x.ClosedBy == nameof(ClosureActor.Customer) ? "Not recorded" : x.Tickets
            })));
        yield return ("Employee Closures", Table(["Employee", "Tickets closed"],
            (data.Employees ?? []).Select(x => new object?[] { x.EmployeeName, x.Tickets })));
        if (campaigns is null) yield break;

        var report = campaigns.Report;
        // The same cells as Campaign Tracking's export: a number stays a number, an unknown figure is its label.
        static object? Figure(MetricCellDto cell) => cell.Value is { } value ? value : MetricStates.Label(cell.State);
        static object?[] Figures(OutcomeSummaryDto o) =>
        [
            Figure(o.Total), Figure(o.Success), Figure(o.Failed),
            o.Total.Value is null ? MetricStates.Label(o.Total.State) : o.Unknown,
            o.Total.Value is null ? MetricStates.Label(o.Total.State) : o.Pending,
            (double?)o.SuccessRate
        ];

        IEnumerable<object?[]> rows = campaigns.Campaigns.Select(x => (object?[])
        [
            x.Company, x.CampaignName, x.Channel, x.LastSendingDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), .. Figures(x.Outcome)
        ]).ToList();
        rows = rows.Concat(campaigns.Totals.Select(t => (object?[])[$"Total {t.Channel}", $"{t.Campaigns} campaign(s)", t.Channel, null, .. Figures(t.Outcome)]));
        if (report is not null)
        {
            rows = rows.Append([$"Period (UAE): {report.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} to {report.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"]);
        }

        // Why the sheet is empty or incomplete is said in the sheet, never left to read as "nothing was sent".
        var note = report is null
            ? campaigns.Outcome == Services.Api.ApiOutcome.Forbidden
                ? "No permission to view Campaign Tracking."
                : campaigns.Error ?? "Campaign results could not be loaded."
            : string.Join("; ", report.Sources.Where(x => x.Status != "Ok").Select(x => $"Incomplete - {x.Source}: {x.Detail ?? x.Status}"));
        if (note.Length > 0) rows = rows.Append([note]);
        yield return ("Campaigns", Table(
            ["Company", "Campaign", "Channel", "Last sending date (UAE)", "Attempts", "Success", "Failed", "Unknown", "Pending", "Success Rate %"], rows));
    }

    /// <summary>A header row and data rows. Strings are text, whole numbers and decimals are numbers, null is an empty cell.</summary>
    private static string Table(IReadOnlyList<string> headers, IEnumerable<object?[]> rows)
    {
        var xml = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><cols>""");
        for (var i = 0; i < headers.Count; i++)
            xml.Append(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"24\" customWidth=\"1\"/>");
        xml.Append("</cols><sheetData><row r=\"1\">");
        for (var i = 0; i < headers.Count; i++) xml.Append(Text($"{(char)('A' + i)}1", headers[i], 1));
        xml.Append("</row>");
        var r = 2;
        foreach (var row in rows)
        {
            xml.Append(CultureInfo.InvariantCulture, $"<row r=\"{r}\">");
            for (var i = 0; i < row.Length; i++)
            {
                var cell = $"{(char)('A' + i)}{r}";
                xml.Append(row[i] switch
                {
                    null => $"<c r=\"{cell}\"/>",
                    int number => Int(cell, number, false),
                    long number => Int(cell, checked((int)number), false),
                    double number => Decimal(cell, number, false),
                    var other => Text(cell, Convert.ToString(other, CultureInfo.InvariantCulture) ?? string.Empty)
                });
            }

            xml.Append("</row>");
            r++;
        }

        return xml.Append("</sheetData></worksheet>").ToString();
    }

    private static string Text(string cell, string value, int style = 0) =>
        $"<c r=\"{cell}\" t=\"inlineStr\"{(style == 0 ? "" : $" s=\"{style}\"")}><is><t xml:space=\"preserve\">{Escape(value)}</t></is></c>";

    private static string Int(string cell, int value, bool bold) =>
        $"<c r=\"{cell}\"{(bold ? " s=\"4\"" : "")}><v>{value.ToString(CultureInfo.InvariantCulture)}</v></c>";

    /// <summary>A null figure (nothing to measure) is an empty cell, never a zero that would read as a result.</summary>
    private static string Decimal(string cell, double? value, bool bold) => value is { } v
        ? $"<c r=\"{cell}\" s=\"{(bold ? 5 : 2)}\"><v>{v.ToString("0.0", CultureInfo.InvariantCulture)}</v></c>"
        : $"<c r=\"{cell}\"{(bold ? " s=\"4\"" : "")}/>";

    private static string Escape(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsSurrogate(ch) || ch == 0xFFFE || ch == 0xFFFF || (ch < 0x20 && ch is not ('\t' or '\n' or '\r'))) continue;
            text.Append(ch switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", _ => ch.ToString() });
        }
        return text.ToString();
    }

    private static void Add(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
}
