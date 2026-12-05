using System.Globalization;
using System.IO.Compression;
using System.Text;
using TigerCS.Application.Modules.ManagementDashboard;

namespace TigerCS.Web.Pages.ManagementDashboard;

/// <summary>
/// The Management Dashboard Excel export (.xlsx): the same figures the page shows for the same UAE date range - one row per group (Tiger Properties, Tasleeh, Leasing), Unclassified, and the overall
/// row (the sum of the others) - written with System.IO.Compression only, like the other in-repo workbooks. A pure presentation of <see cref="ManagementDashboardDto"/>;
/// nothing is recomputed here. The data itself comes from the Api, which has already refused any caller who is not a management role.
/// </summary>
public static class ManagementDashboardWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string SheetName = "Management Dashboard";

    public static readonly IReadOnlyList<string> Headers =
    [
        "Company", "Total Tickets", "Open Tickets", "Closed Tickets", "SLA Breached Tickets", "SLA Compliance %",
        "Average Review Score", "Closed by Human Agent", "Closed by AI Agent"
    ];

    private static readonly double[] Widths = [26, 14, 14, 14, 20, 18, 20, 22, 20];

    public static string FileName(ManagementDashboardDto data) =>
        $"management-dashboard_{data.DateFrom:yyyy-MM-dd}_{data.DateTo:yyyy-MM-dd}.xlsx";

    /// <summary>The rows in export order: the three groups (Tiger Properties, Tasleeh, Leasing), Unclassified, then the overall row.</summary>
    public static IReadOnlyList<ManagementCompanyStatsDto> Rows(ManagementDashboardDto data) =>
        [.. data.Companies, data.Unclassified, data.Overall];

    public static byte[] Write(ManagementDashboardDto data)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
            Add(zip, "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Add(zip, "xl/workbook.xml",
                $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="{SheetName}" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            Add(zip, "xl/_rels/workbook.xml.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
            // Style 0 = default, 1 = bold header on a blue-grey fill, 2 = number 0.0, 3 = bold label, 4 = bold integer (the overall row), 5 = bold 0.0, 6 = bold title.
            Add(zip, "xl/styles.xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><numFmts count="1"><numFmt numFmtId="164" formatCode="0.0"/></numFmts><fonts count="3"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="14"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFD9E1F2"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="2"><border><left/><right/><top/><bottom/><diagonal/></border><border><left/><right/><top style="thin"><color auto="1"/></top><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="7"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1"/><xf numFmtId="164" fontId="1" fillId="0" borderId="1" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1"/><xf numFmtId="0" fontId="2" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""");
            Add(zip, "xl/worksheets/sheet1.xml", Sheet(data));
        }
        return buffer.ToArray();
    }

    private static string Sheet(ManagementDashboardDto data)
    {
        var rows = Rows(data);
        var xml = new StringBuilder(1024 + rows.Count * 512);
        xml.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        xml.Append("<sheetFormatPr defaultRowHeight=\"15\"/><cols>");
        for (var i = 0; i < Widths.Length; i++)
            xml.Append(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{Widths[i]}\" customWidth=\"1\"/>");
        xml.Append("</cols><sheetData>");
        xml.Append("<row r=\"1\">").Append(Text("A1", "Management Dashboard", 6)).Append("</row>");
        xml.Append("<row r=\"2\">").Append(Text("A2", $"Period (UAE): {data.DateFrom:yyyy-MM-dd} to {data.DateTo:yyyy-MM-dd}")).Append("</row>");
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
               .Append(Decimal($"G{r}", row.AverageReviewScore, overall)).Append(Int($"H{r}", row.ClosedByHumanAgent, overall)).Append(Int($"I{r}", row.ClosedByAiAgent, overall));
            xml.Append("</row>");
            r++;
        }

        xml.Append("</sheetData></worksheet>");
        return xml.ToString();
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
