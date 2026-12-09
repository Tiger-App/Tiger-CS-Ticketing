using System.Globalization;
using System.IO.Compression;
using System.Text;
using TigerCS.Domain.Modules.Collections;

namespace TigerCS.Web.Pages.Collections;

/// <summary>
/// The Receivables Excel export (.xlsx): one row per unit exactly as the page lists it (the same units, the same Due / Overdue / Total), then a Grand Total row.
/// A pure presentation of <see cref="ReceivablesModel.UnitLine"/>: nothing is recalculated here except the grand total, which is the sum of the exported rows.
/// Written with System.IO.Compression only (no spreadsheet dependency), like the Campaigns review workbook, which this does not touch.
/// </summary>
public static class ReceivablesWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string SheetName = "Receivables";
    public const string GrandTotalLabel = "Grand Total";

    public static readonly IReadOnlyList<string> Headers = ["Customer Name", "Mobile", "Email", "Tower", "Apartment", "Due", "Overdue", "Total (AED)", "Due Months", "Overdue Months"];

    private static readonly double[] Widths = [34, 18, 32, 24, 16, 16, 16, 18, 52, 52];
    private const int WrappedStyle = 6;
    private const char LastColumn = 'J';

    /// <summary>The page shows a dash for a missing mobile / email; a spreadsheet cell stays empty instead.</summary>
    public static string Cell(string? value) => string.IsNullOrWhiteSpace(value) || value.Trim() == "—" ? "" : value.Trim();

    /// <summary>
    /// Export ordering only (the page keeps its own order): interleaves the units across mobile numbers so rows sharing a number are not consecutive. Units are grouped by normalized mobile and dealt out
    /// round-robin, the group with the most units left first (ties: the group whose next unit comes first in the page order), never the number just written while another is available. That avoids
    /// consecutive rows with the same number whenever it is possible at all. Nothing is removed, merged or changed: the result is a permutation of the input, and units of one number keep their relative order.
    /// A unit without a usable mobile is never grouped with another.
    /// </summary>
    public static IReadOnlyList<ReceivablesModel.UnitLine> InterleaveByMobile(IReadOnlyList<ReceivablesModel.UnitLine> units)
    {
        var groups = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var i = 0; i < units.Count; i++)
        {
            var phone = CollectionsContactNormalizer.NormalizePhone(Cell(units[i].Phone));
            var key = phone.Length > 0 ? "p:" + phone : "u:" + i;
            if (!groups.TryGetValue(key, out var queue)) groups[key] = queue = new Queue<int>();
            queue.Enqueue(i);
        }
        if (groups.Count == units.Count || groups.Count <= 1) return units;   // nothing shares a number (or everything does): nothing to interleave

        var pending = new PriorityQueue<Queue<int>, (int Remaining, int Next)>();
        foreach (var queue in groups.Values) pending.Enqueue(queue, (-queue.Count, queue.Peek()));
        var ordered = new List<ReceivablesModel.UnitLine>(units.Count);
        Queue<int>? last = null;
        while (pending.Count > 0)
        {
            var group = pending.Dequeue();
            Queue<int>? held = null;
            if (ReferenceEquals(group, last) && pending.Count > 0) { held = group; group = pending.Dequeue(); }
            ordered.Add(units[group.Dequeue()]);
            last = group;
            if (group.Count > 0) pending.Enqueue(group, (-group.Count, group.Peek()));
            if (held is not null) pending.Enqueue(held, (-held.Count, held.Peek()));
        }
        return ordered;
    }

    public static byte[] Write(IReadOnlyList<ReceivablesModel.UnitLine> units)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
            Add(zip, "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            var lastDataRow = units.Count + 1;   // the filter covers the header and the units, never the Grand Total row
            Add(zip, "xl/workbook.xml",
                $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="{SheetName}" sheetId="1" r:id="rId1"/></sheets><definedNames><definedName name="_xlnm._FilterDatabase" localSheetId="0" hidden="1">{SheetName}!$A$1:${LastColumn}${lastDataRow}</definedName></definedNames></workbook>""");
            Add(zip, "xl/_rels/workbook.xml.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
            // Style 0 = default, 1 = bold header on a blue-grey fill, 2 = number #,##0.00, 3 = bold label, 4 = bold number #,##0.00 (the Grand Total row), 5 = bold right-aligned header (amount columns), 6 = wrapped text, top-aligned (the Due Months / Overdue Months columns, which can list many months).
            Add(zip, "xl/styles.xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFD9E1F2"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="2"><border><left/><right/><top/><bottom/><diagonal/></border><border><left/><right/><top style="thin"><color auto="1"/></top><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="7"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment vertical="center"/></xf><xf numFmtId="4" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1"/><xf numFmtId="4" fontId="1" fillId="0" borderId="1" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment horizontal="right" vertical="center"/></xf><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment vertical="top" wrapText="1"/></xf></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""");
            Add(zip, "xl/worksheets/sheet1.xml", Sheet(units, lastDataRow));
        }
        return buffer.ToArray();
    }

    private static string Sheet(IReadOnlyList<ReceivablesModel.UnitLine> units, int lastDataRow)
    {
        var xml = new StringBuilder(256 + units.Count * 360);
        xml.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        xml.Append(CultureInfo.InvariantCulture, $"<dimension ref=\"A1:{LastColumn}{lastDataRow + 1}\"/>");
        xml.Append("""<sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/><selection pane="bottomLeft" activeCell="A2" sqref="A2"/></sheetView></sheetViews><sheetFormatPr defaultRowHeight="15"/>""");
        xml.Append("<cols>");
        for (var i = 0; i < Widths.Length; i++)
            xml.Append(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{Widths[i]}\" customWidth=\"1\"/>");
        xml.Append("</cols><sheetData><row r=\"1\">");
        for (var i = 0; i < Headers.Count; i++) xml.Append(Text($"{(char)('A' + i)}1", Headers[i], i is >= 5 and <= 7 ? 5 : 1));
        xml.Append("</row>");

        var r = 2;
        decimal due = 0m, overdue = 0m, total = 0m;
        foreach (var unit in units)
        {
            xml.Append(CultureInfo.InvariantCulture, $"<row r=\"{r}\">");
            xml.Append(Text($"A{r}", unit.Customer)).Append(Text($"B{r}", Cell(unit.Phone))).Append(Text($"C{r}", Cell(unit.Email)))
               .Append(Text($"D{r}", unit.Tower)).Append(Text($"E{r}", unit.Apartment))
               .Append(Number($"F{r}", unit.Due, 2)).Append(Number($"G{r}", unit.Overdue, 2)).Append(Number($"H{r}", unit.Total, 2))
               .Append(Text($"I{r}", ReceivablesModel.MonthBreakdown(unit.Instalments, ReceivablesModel.Due), WrappedStyle)).Append(Text($"J{r}", ReceivablesModel.MonthBreakdown(unit.Instalments, ReceivablesModel.Overdue), WrappedStyle));
            xml.Append("</row>");
            due += unit.Due; overdue += unit.Overdue; total += unit.Total;
            r++;
        }
        // Grand Total: live SUM formulas over the exported rows (so an Excel filter or edit stays honest) with the computed value cached for viewers that do not calculate.
        xml.Append(CultureInfo.InvariantCulture, $"<row r=\"{r}\">");
        xml.Append(Text($"A{r}", GrandTotalLabel, 3)).Append(Text($"B{r}", "", 3)).Append(Text($"C{r}", "", 3)).Append(Text($"D{r}", "", 3)).Append(Text($"E{r}", "", 3));
        foreach (var (column, value) in new[] { ('F', due), ('G', overdue), ('H', total) })
            xml.Append(Formula($"{column}{r}", units.Count == 0 ? "0" : $"SUM({column}2:{column}{r - 1})", value, 4));
        xml.Append(Text($"I{r}", "", 3)).Append(Text($"J{r}", "", 3));   // the monthly breakdowns have no grand total
        xml.Append("</row></sheetData>");
        xml.Append(CultureInfo.InvariantCulture, $"<autoFilter ref=\"A1:{LastColumn}{lastDataRow}\"/>");
        xml.Append("</worksheet>");
        return xml.ToString();
    }

    private static string Text(string cell, string? value, int style = 0) =>
        $"<c r=\"{cell}\" t=\"inlineStr\"{(style == 0 ? "" : $" s=\"{style}\"")}><is><t xml:space=\"preserve\">{Escape(value ?? "")}</t></is></c>";

    private static string Number(string cell, decimal value, int style) =>
        $"<c r=\"{cell}\" s=\"{style}\"><v>{Round(value)}</v></c>";

    private static string Formula(string cell, string formula, decimal cached, int style) =>
        $"<c r=\"{cell}\" s=\"{style}\"><f>{formula}</f><v>{Round(cached)}</v></c>";

    private static string Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>XML-escapes a cell and drops the characters XML 1.0 cannot carry (control characters, lone surrogates), so a stray character in a customer name can never corrupt the workbook.</summary>
    internal static string Escape(string value)
    {
        var text = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) { text.Append(ch).Append(value[++i]); continue; }
            if (char.IsSurrogate(ch) || ch == 0xFFFE || ch == 0xFFFF || (ch < 0x20 && ch is not ('\t' or '\n' or '\r'))) continue;
            text.Append(ch switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", _ => ch.ToString() });
        }
        return text.ToString();
    }

    internal static void Add(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
}
