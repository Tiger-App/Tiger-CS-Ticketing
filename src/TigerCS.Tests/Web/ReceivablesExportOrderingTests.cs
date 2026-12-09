extern alias TigerCsWeb;

using System.IO.Compression;
using System.Xml.Linq;
using Receivables = TigerCsWeb::TigerCS.Web.Pages.Collections.ReceivablesModel;
using Workbook = TigerCsWeb::TigerCS.Web.Pages.Collections.ReceivablesWorkbook;

namespace TigerCS.Tests.Web;

/// <summary>Receivables Excel export: rows are interleaved across mobile numbers (ordering only, nothing removed or merged); the page keeps its own order.</summary>
public sealed class ReceivablesExportOrderingTests
{
    private static Receivables.UnitLine Unit(int n, string phone) =>
        new($"Customer {n}", phone, "x@example.test", "Tower 1", $"APT-{n}", 100m + n, 40m, 60m + n, [], $"D{n}", []);

    private static List<Receivables.UnitLine> Units(params string[] phones) => phones.Select((p, i) => Unit(i + 1, p)).ToList();

    private static int Adjacent(IEnumerable<Receivables.UnitLine> rows)
    {
        var phones = rows.Select(r => Workbook.Cell(r.Phone)).ToList();
        return Enumerable.Range(1, Math.Max(0, phones.Count - 1)).Count(i => phones[i].Length > 0 && phones[i] == phones[i - 1]);
    }

    [Fact]
    public void EveryRecordIsKept_NothingRemovedMergedOrChanged()
    {
        var input = Units("+971500000001", "+971500000001", "+971500000002", "+971500000001", "+971500000002", "+971500000003");
        var output = Workbook.InterleaveByMobile(input);
        Assert.Equal(input.Count, output.Count);
        Assert.Equal(input.Select(u => u.DetailsId).Order(), output.Select(u => u.DetailsId).Order());
        Assert.All(input, u => Assert.Contains(u, output));   // same records (apartments, amounts, instalments), not copies
    }

    [Fact]
    public void SameNumberRows_AreNotConsecutive_WhenPossible()
    {
        var input = Units("+971500000001", "+971500000001", "+971500000001", "+971500000002", "+971500000002", "+971500000003", "+971500000003", "+971500000004");
        Assert.True(Adjacent(input) > 0);
        Assert.Equal(0, Adjacent(Workbook.InterleaveByMobile(input)));
    }

    [Fact]
    public void TheGreedyOrder_AvoidsAdjacency_EvenWhenAPlainRoundRobinWouldNot()
    {
        // One number with 3 of 5 rows: plain rounds give A B C | A | A (A A adjacent), but A x A y A is possible.
        var output = Workbook.InterleaveByMobile(Units("+971500000001", "+971500000001", "+971500000001", "+971500000002", "+971500000003"));
        Assert.Equal(0, Adjacent(output));
    }

    [Fact]
    public void WhenItIsImpossible_TheUnavoidableRepeatsAreKept_AndNothingIsDropped()
    {
        var input = Units("+971500000001", "+971500000001", "+971500000001", "+971500000001", "+971500000002");
        var output = Workbook.InterleaveByMobile(input);
        Assert.Equal(5, output.Count);
        Assert.Equal(2, Adjacent(output));   // 4 of 5 rows share a number: at best A B A A A... minimum is 2 adjacent pairs
    }

    [Fact]
    public void FormattingVariantsOfOneNumber_AreOneGroup()
    {
        var output = Workbook.InterleaveByMobile(Units("+971501234567", "0501234567", "971501234567", "+971509999999", "+971508888888"));
        Assert.Equal(0, Adjacent(output.Select(u => Unit(0, Normalize(u.Phone)))));
        static string Normalize(string p) => TigerCS.Domain.Modules.Collections.CollectionsContactNormalizer.NormalizePhone(p);
        var phones = output.Select(u => Normalize(u.Phone)).ToList();
        for (var i = 1; i < phones.Count; i++) Assert.NotEqual(phones[i - 1], phones[i]);
    }

    [Fact]
    public void RowsWithoutAMobile_AreNeverGroupedTogether_AndKeepTheirPlace()
    {
        var input = Units("—", "", "+971500000001", "—", "+971500000001");
        var output = Workbook.InterleaveByMobile(input);
        Assert.Equal(5, output.Count);
        Assert.Equal(input.Select(u => u.DetailsId).Order(), output.Select(u => u.DetailsId).Order());
        var blank = Units("—", "", "—");
        Assert.Equal(blank.Select(u => u.DetailsId), Workbook.InterleaveByMobile(blank).Select(u => u.DetailsId));   // nothing to group: order untouched
    }

    [Fact]
    public void WithNoSharedNumbers_OrAnEmptyList_TheOrderIsUntouched()
    {
        var distinct = Units("+971500000001", "+971500000002", "+971500000003");
        Assert.Equal(distinct.Select(u => u.DetailsId), Workbook.InterleaveByMobile(distinct).Select(u => u.DetailsId));
        Assert.Empty(Workbook.InterleaveByMobile([]));
    }

    [Fact]
    public void WithinOneNumber_TheOriginalRelativeOrderIsKept_AndTheInputIsNotMutated()
    {
        var input = Units("+971500000001", "+971500000002", "+971500000001", "+971500000002", "+971500000001");
        var before = input.Select(u => u.DetailsId).ToList();
        var output = Workbook.InterleaveByMobile(input);
        Assert.Equal(before, input.Select(u => u.DetailsId));
        Assert.Equal(["D1", "D3", "D5"], output.Where(u => u.Phone == "+971500000001").Select(u => u.DetailsId));
    }

    [Fact]
    public void LargeInput_IsInterleavedQuickly_AndStaysAPermutation()
    {
        var input = Enumerable.Range(1, 20000).Select(n => Unit(n, "+9715" + (10000000 + n % 3000))).ToList();
        var output = Workbook.InterleaveByMobile(input);
        Assert.Equal(input.Select(u => u.DetailsId).Order(StringComparer.Ordinal), output.Select(u => u.DetailsId).Order(StringComparer.Ordinal));
        Assert.Equal(0, Adjacent(output));
    }

    [Fact]
    public void TheWorkbook_ListsTheInterleavedRows_WithAllColumnsAndAGrandTotalOfEveryRow()
    {
        var input = Units("+971500000001", "+971500000001", "+971500000002", "+971500000002");
        var bytes = Workbook.Write(Workbook.InterleaveByMobile(input));
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var rows = XDocument.Parse(new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEnd()).Descendants(ns + "row")
            .Select(r => r.Elements(ns + "c").Select(c => c.Element(ns + "is")?.Value ?? c.Element(ns + "v")?.Value ?? "").ToList()).ToList();
        Assert.Equal(1 + 4 + 1, rows.Count);
        Assert.All(rows, r => Assert.Equal(10, r.Count));
        var data = rows.Skip(1).Take(4).ToList();
        Assert.Equal(["Customer 1", "Customer 2", "Customer 3", "Customer 4"], data.Select(r => r[0]).Order());
        for (var i = 1; i < data.Count; i++) Assert.NotEqual(data[i - 1][1], data[i][1]);
        Assert.Equal(input.Sum(u => u.Total), decimal.Parse(rows[^1][7], System.Globalization.CultureInfo.InvariantCulture));
    }
}
