using System.Globalization;
using System.IO.Compression;
using System.Text;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Web.Models;
using TigerCS.Web.Pages.Collections;

namespace TigerCS.Web.Pages;

/// <summary>
/// The Reviewed Tickets Excel export (.xlsx): one row per reviewed ticket exactly as the dashboard modal lists them (same rows, same score, same UAE review
/// date), plus the customer and the full comment. A pure presentation of <see cref="DashboardReviewedTicketDto"/>: nothing is recalculated here.
/// Written with System.IO.Compression only, through the XML helpers the Receivables workbook already uses.
/// </summary>
public static class ReviewedTicketsWorkbook
{
    public const string ContentType = ReceivablesWorkbook.ContentType;
    public const string SheetName = "Reviewed Tickets";

    public static readonly IReadOnlyList<string> Headers = ["Ticket Number", "Subject", "Assigned Agent", "Customer", "Review Score", "Review Date (UAE)", "Review Comment"];

    private static readonly double[] Widths = [22, 46, 26, 28, 14, 20, 60];
    private const int HeaderStyle = 1, WrappedStyle = 2;
    private const char LastColumn = 'G';

    /// <summary>reviewed-tickets-yyyyMMdd-HHmm.xlsx, stamped in UAE time.</summary>
    public static string FileName(DateTime utcNow) => $"reviewed-tickets-{TicketDisplay.ToUae(utcNow):yyyyMMdd-HHmm}.xlsx";

    /// <summary>The review date as a sheet shows it: UAE time, sortable.</summary>
    public static string ReviewDate(DateTime submittedAtUtc) => TicketDisplay.ToUae(submittedAtUtc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static byte[] Write(IReadOnlyList<DashboardReviewedTicketDto> rows)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var lastRow = rows.Count + 1;
            ReceivablesWorkbook.Add(zip, "[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
            ReceivablesWorkbook.Add(zip, "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            ReceivablesWorkbook.Add(zip, "xl/workbook.xml",
                $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="{SheetName}" sheetId="1" r:id="rId1"/></sheets><definedNames><definedName name="_xlnm._FilterDatabase" localSheetId="0" hidden="1">'{SheetName}'!$A$1:${LastColumn}${lastRow}</definedName></definedNames></workbook>""");
            ReceivablesWorkbook.Add(zip, "xl/_rels/workbook.xml.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
            // Style 0 = default, 1 = bold header on a blue-grey fill, 2 = wrapped, top-aligned text (subject / comment).
            ReceivablesWorkbook.Add(zip, "xl/styles.xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFD9E1F2"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment vertical="center"/></xf><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment vertical="top" wrapText="1"/></xf></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""");
            ReceivablesWorkbook.Add(zip, "xl/worksheets/sheet1.xml", Sheet(rows, lastRow));
        }

        return buffer.ToArray();
    }

    private static string Sheet(IReadOnlyList<DashboardReviewedTicketDto> rows, int lastRow)
    {
        var xml = new StringBuilder(256 + rows.Count * 420);
        xml.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        xml.Append(CultureInfo.InvariantCulture, $"<dimension ref=\"A1:{LastColumn}{lastRow}\"/>");
        xml.Append("""<sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/><selection pane="bottomLeft" activeCell="A2" sqref="A2"/></sheetView></sheetViews><sheetFormatPr defaultRowHeight="15"/>""");
        xml.Append("<cols>");
        for (var i = 0; i < Widths.Length; i++)
            xml.Append(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{Widths[i]}\" customWidth=\"1\"/>");
        xml.Append("</cols><sheetData><row r=\"1\">");
        for (var i = 0; i < Headers.Count; i++) xml.Append(Text($"{(char)('A' + i)}1", Headers[i], HeaderStyle));
        xml.Append("</row>");

        var r = 2;
        foreach (var row in rows)
        {
            xml.Append(CultureInfo.InvariantCulture, $"<row r=\"{r}\">");
            xml.Append(Text($"A{r}", row.TicketNumber)).Append(Text($"B{r}", row.Subject, WrappedStyle)).Append(Text($"C{r}", row.AssignedAgentName))
               .Append(Text($"D{r}", row.CustomerName))
               .Append(CultureInfo.InvariantCulture, $"<c r=\"E{r}\"><v>{row.Rating}</v></c>")
               .Append(Text($"F{r}", ReviewDate(row.SubmittedAtUtc))).Append(Text($"G{r}", row.Comment, WrappedStyle));
            xml.Append("</row>");
            r++;
        }

        xml.Append("</sheetData>");
        xml.Append(CultureInfo.InvariantCulture, $"<autoFilter ref=\"A1:{LastColumn}{lastRow}\"/>");
        xml.Append("</worksheet>");
        return xml.ToString();
    }

    // A text cell is an inline string, never a formula: a customer comment that starts with "=" is shown, not evaluated.
    private static string Text(string cell, string? value, int style = 0) =>
        $"<c r=\"{cell}\" t=\"inlineStr\"{(style == 0 ? "" : $" s=\"{style}\"")}><is><t xml:space=\"preserve\">{ReceivablesWorkbook.Escape(value ?? "")}</t></is></c>";
}
