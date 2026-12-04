extern alias TigerCsWeb;

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Receivables = TigerCsWeb::TigerCS.Web.Pages.Collections.ReceivablesModel;
using Workbook = TigerCsWeb::TigerCS.Web.Pages.Collections.ReceivablesWorkbook;
using Display = TigerCsWeb::TigerCS.Web.Pages.Collections.CollectionsDisplay;

namespace TigerCS.Tests.Web;

/// <summary>
/// Collections > Receivables: the "Export Excel" button (every filtered unit, not just the page; a real .xlsx with a Grand Total row, through the same API read and permissions) and the optional
/// From Date / To Date filter on the instalments' due dates (inclusive, replaces Month / Year, validated, passed to the same read as the export).
/// </summary>
public sealed class ReceivablesExportAndDateRangeTests
{
    private const string Results = "/Collections/Receivables?handler=Results";
    private const string Export = "/Collections/Receivables?handler=Export";

    private static FakeCollectionsApi ApiWithUnits(int units)
    {
        var api = new FakeCollectionsApi();
        for (var n = 1; n <= units; n++)
        {
            api.Rows.Add(FakeCollectionsApi.Unpaid(new DateOnly(2026, 8, 5), 200m + n, "OLD-" + n, "TP124-" + (1000 + n), 1000 + n, "Customer " + n, "T" + n));   // Overdue
            api.Rows.Add(FakeCollectionsApi.Unpaid(new DateOnly(2026, 10, 20), 50m, "NOW-" + n, "TP124-" + (1000 + n), 1000 + n, "Customer " + n, "T" + n));        // Due
        }
        return api;
    }

    private static string Entry(byte[] xlsx, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(xlsx), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    /// <summary>Rows of the sheet as text, cell by cell (inline strings and numbers; the formula of a cell is ignored in favour of its cached value).</summary>
    private static List<List<string>> Grid(byte[] xlsx)
    {
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        return XDocument.Parse(Entry(xlsx, "xl/worksheets/sheet1.xml")).Descendants(ns + "row")
            .Select(r => r.Elements(ns + "c").Select(c => c.Element(ns + "is")?.Value ?? c.Element(ns + "v")?.Value ?? "").ToList()).ToList();
    }

    // ---------------- Export Excel ----------------

    [Fact]
    public async Task TheButton_IsAtTheTopRightOfThePage_AndPointsAtTheExportOfTheCurrentFilters()
    {
        using var factory = CollectionsWebHost.Factory(new FakeCollectionsApi()); using var client = factory.CreateClient();
        var html = await (await client.GetAsync("/Collections/Receivables?status=overdue&towerId=7&dateFrom=2026-03-01&dateTo=2026-04-30")).Content.ReadAsStringAsync();
        var actions = Regex.Match(html, "<div class=\"page-header__actions\">(.*?)</div>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("data-export-excel", actions); Assert.Contains(">Export Excel<", actions);
        var href = WebUtility.HtmlDecode(Regex.Match(actions, "data-export-excel[^>]*|<a[^>]*data-export-excel[^>]*").Value);
        foreach (var kept in new[] { "handler=Export", "status=overdue", "towerId=7", "dateFrom=2026-03-01", "dateTo=2026-04-30" }) Assert.Contains(kept, href);
        Assert.Contains("receivables.js", html);
    }

    [Fact]
    public async Task Export_IsARealXlsx_WithTheEightColumns_EveryFilteredUnit_AndAGrandTotalRow()
    {
        var api = ApiWithUnits(230);                                             // 3 pages of 100
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var response = await client.GetAsync(Export + "&minTotal=");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Workbook.ContentType, response.Content.Headers.ContentType!.MediaType);
        Assert.Matches(@"^receivables-\d{8}-\d{4}\.xlsx$", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal((byte)'P', bytes[0]); Assert.Equal((byte)'K', bytes[1]);   // a zip container
        var grid = Grid(bytes);
        Assert.Equal(["Customer Name", "Mobile", "Email", "Tower", "Apartment", "Due", "Overdue", "Total (AED)", "Due Months", "Overdue Months"], grid[0]);
        Assert.Equal(1 + 230 + 1, grid.Count);                                   // header + EVERY unit (not the 25 of a page) + Grand Total
        Assert.Equal(230, grid.Skip(1).Take(230).Select(r => r[0]).Distinct().Count());
        var last = grid[^1];
        Assert.Equal("Grand Total", last[0]);
        var dueTotal = 230 * 50m; var overdueTotal = Enumerable.Range(1, 230).Sum(n => 200m + n);
        Assert.Equal([dueTotal.ToString("0.00"), overdueTotal.ToString("0.00"), (dueTotal + overdueTotal).ToString("0.00")], last.Skip(5).Take(3).ToList());
        Assert.Equal(grid.Skip(1).Take(230).Sum(r => decimal.Parse(r[7])), decimal.Parse(last[7]));   // the grand total is the sum of the exported rows
        Assert.Contains("SUM(H2:H231)", Entry(bytes, "xl/worksheets/sheet1.xml"));
    }

    [Fact]
    public async Task Export_ReadsEveryPageOnce_AtTheApiMaximumPageSize_AndNeverMoreCallsThanPages()
    {
        var api = ApiWithUnits(230);
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        await client.GetAsync(Export);
        var calls = api.Calls("/receivables/instalments").Select(Uri.UnescapeDataString).ToList();
        Assert.Equal(3, calls.Count);                                            // ceil(230 / 100): the first read also tells how many pages there are
        Assert.All(calls, c => Assert.Contains("pageSize=100", c));
        Assert.Equal([1, 2, 3], calls.Select(c => int.Parse(Regex.Match(c, @"[?&]page=(\d+)").Groups[1].Value)).Order());
        api.Requests.Clear();
        await client.GetAsync(Export + "&search=nobody-matches-this");           // a small result: ONE call
        Assert.Single(api.Calls("/receivables/instalments"));
    }

    [Fact]
    public async Task Export_UsesTheSameFiltersAsThePage_IncludingTheDateRange()
    {
        var api = ApiWithUnits(3);
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        const string filters = "&towerId=7&towerId=9&floor=2&status=overdue&search=Customer&minTotal=250&dateFrom=2026-08-01&dateTo=2026-08-31";
        await client.GetAsync(Results + filters);
        await client.GetAsync(Export + filters);
        var page = Uri.UnescapeDataString(api.Calls("/receivables/instalments").First()); var export = Uri.UnescapeDataString(api.Calls("/receivables/instalments").Last());
        Assert.NotEqual(page, export);                                           // only the paging differs ...
        string Without(string call) => Regex.Replace(call, @"[?&]pageSize=\d+", "");
        Assert.Equal(Without(page), Without(export));                            // ... everything else (tower, floor, status, search, min total, dates) is identical
        foreach (var kept in new[] { "towerIds=7", "towerIds=9", "floors=2", "status=overdue", "search=Customer", "minTotal=250", "dateFrom=2026-08-01", "dateTo=2026-08-31" }) Assert.Contains(kept, export);
    }

    [Fact]
    public async Task Export_IsRefused_WhenTheApiRefusesTheCaller_AndWhenTheSourceFails_WithTheirOwnStatus()
    {
        foreach (var (status, expected) in new[] { (HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadGateway), (HttpStatusCode.BadRequest, HttpStatusCode.BadRequest) })
        {
            var api = ApiWithUnits(1); api.Status = status;
            using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
            var response = await client.GetAsync(Export);
            Assert.Equal(expected, response.StatusCode);                         // never a file, never an empty workbook that reads as "zero receivables"
            Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
        }
    }

    [Fact]
    public async Task Export_WithAnInvalidRange_IsRejected_WithoutAnyDataCall()
    {
        var api = ApiWithUnits(1);
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var response = await client.GetAsync(Export + "&dateFrom=2026-09-30&dateTo=2026-09-01");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("From Date must not be after To Date", await response.Content.ReadAsStringAsync());
        Assert.Empty(api.Calls("/receivables/instalments"));
    }

    [Fact]
    public async Task Export_OfAWindowNothingIsDueIn_IsAnEmptyWorkbookWithAZeroGrandTotal_AndNoDataCall()
    {
        var api = ApiWithUnits(1);
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var nextYear = Display.DubaiToday().Year + 1;
        var response = await client.GetAsync(Export + $"&dateFrom={nextYear}-01-01");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var grid = Grid(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(2, grid.Count); Assert.Equal(["Grand Total", "", "", "", "", "0.00", "0.00", "0.00", "", ""], grid[1]);
        Assert.Empty(api.Calls("/receivables/instalments"));
    }

    // ---------------- Workbook ----------------

    private static Receivables.UnitLine Unit(string customer, string phone, string email, decimal due, decimal overdue) =>
        new(customer, phone, email, "Tower 124", "TP124-1001", due + overdue, due, overdue, [], "unit-1", []);

    [Fact]
    public void Workbook_ShowsAMissingMobileAndEmailAsEmptyCells_NotAsDashes_AndEscapesText()
    {
        var bytes = Workbook.Write([Unit("A & B <Ltd> \"x\"\u0001", "—", "—", 10.005m, 0m), Unit("Plain", "+971500000001", "p@example.test", 0m, 99.994m)]);
        var xml = Entry(bytes, "xl/worksheets/sheet1.xml");
        XDocument.Parse(xml);                                                    // well-formed XML even with markup and control characters in a name
        Assert.Contains("A &amp; B &lt;Ltd&gt; &quot;x&quot;", xml);
        var grid = Grid(bytes);
        Assert.Equal(["A & B <Ltd> \"x\"", "", "", "Tower 124", "TP124-1001", "10.01", "0.00", "10.01", "", ""], grid[1]);   // 10.005 rounds half away from zero, like the page
        Assert.Equal(["Plain", "+971500000001", "p@example.test", "Tower 124", "TP124-1001", "0.00", "99.99", "99.99", "", ""], grid[2]);
        Assert.Equal(["Grand Total", "", "", "", "", "10.01", "99.99", "110.00", "", ""], grid[3]);
        Assert.Contains("<autoFilter ref=\"A1:J3\"/>", xml);                     // the filter stops above the Grand Total row
        Assert.Contains("state=\"frozen\"", xml);
    }

    [Fact]
    public void Workbook_IsAValidPackage_WithTheEntriesExcelNeeds_AndNoUnits_IsHeaderPlusZeroTotal()
    {
        var bytes = Workbook.Write([]);
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.Equal(["[Content_Types].xml", "_rels/.rels", "xl/_rels/workbook.xml.rels", "xl/styles.xml", "xl/workbook.xml", "xl/worksheets/sheet1.xml"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToList());
        foreach (var entry in zip.Entries) { using var s = entry.Open(); XDocument.Load(s); }   // every part is well-formed
        Assert.Equal(2, Grid(bytes).Count);
        Assert.Equal("Receivables", Regex.Match(Entry(bytes, "xl/workbook.xml"), "<sheet name=\"([^\"]+)\"").Groups[1].Value);
    }

    // ---------------- Due Months / Overdue Months (Excel only) ----------------

    private static Receivables.InstalmentLine Inst(int year, int month, int day, decimal remaining, string status) =>
        new(1, "Voucher", new DateOnly(year, month, day), remaining + 500m, 500m, remaining, status, null);

    private static Receivables.UnitLine UnitOf(params Receivables.InstalmentLine[] lines) =>
        new("Customer", "+971500000001", "c@example.test", "Tower 124", "TP124-1001",
            lines.Sum(l => l.Remaining), lines.Where(l => l.Status == "Due").Sum(l => l.Remaining), lines.Where(l => l.Status == "Overdue").Sum(l => l.Remaining), lines, "unit-1", []);

    [Fact]
    public void MonthBreakdown_GroupsByMonthAndYear_SumsRemainingAmounts_AndSortsChronologicallyAcrossYears()
    {
        var lines = new[]
        {
            Inst(2027, 1, 20, 15200m, "Due"), Inst(2026, 12, 3, 4000m, "Due"), Inst(2026, 12, 28, 6000m, "Due"),      // two instalments in Dec 2026, Jan 2027 listed first on purpose
            Inst(2026, 11, 9, 100m, "Overdue"), Inst(2025, 12, 1, 70.5m, "Overdue"), Inst(2026, 10, 1, 2500m, "Overdue"), Inst(2026, 10, 31, 2500m, "Overdue"),
        };
        Assert.Equal("Dec 2026 (10,000.00) / Jan 2027 (15,200.00)", Receivables.MonthBreakdown(lines, "Due"));
        Assert.Equal("Dec 2025 (70.50) / Oct 2026 (5,000.00) / Nov 2026 (100.00)", Receivables.MonthBreakdown(lines, "Overdue"));   // 2025 sorts before 2026 whatever the input order
    }

    [Fact]
    public void MonthBreakdown_UsesTheRemainingAmount_ForAPartiallyPaidInstalment_NotTheOriginal()
    {
        var partlyPaid = new Receivables.InstalmentLine(1, "V", new DateOnly(2026, 9, 5), 1000m, 750m, 250m, "Overdue", 30);
        Assert.Equal("Sep 2026 (250.00)", Receivables.MonthBreakdown([partlyPaid], "Overdue"));
        Assert.Equal("", Receivables.MonthBreakdown([partlyPaid], "Due"));
    }

    [Fact]
    public void MonthBreakdown_IsEmpty_WhenNothingIsOutstandingOfThatStatus()
    {
        Assert.Equal("", Receivables.MonthBreakdown([], "Due"));
        Assert.Equal("", Receivables.MonthBreakdown([Inst(2026, 10, 5, 0m, "Due")], "Due"));
    }

    [Fact]
    public void Workbook_PutsTheBreakdownsInTheLastTwoColumns_AsText_WhileTheAmountColumnsStayNumeric_AndTheyAddUpExactly()
    {
        var unit = UnitOf(Inst(2026, 12, 3, 4000.10m, "Due"), Inst(2026, 12, 28, 5999.90m, "Due"), Inst(2027, 1, 20, 15200m, "Due"),
            Inst(2026, 10, 2, 4999.99m, "Overdue"), Inst(2026, 11, 9, 100.01m, "Overdue"));
        var bytes = Workbook.Write([unit, UnitOf(Inst(2026, 8, 1, 10m, "Overdue"))]);
        var grid = Grid(bytes);
        Assert.Equal(["Customer", "+971500000001", "c@example.test", "Tower 124", "TP124-1001", "25200.00", "5100.00", "30300.00",
            "Dec 2026 (10,000.00) / Jan 2027 (15,200.00)", "Oct 2026 (4,999.99) / Nov 2026 (100.01)"], grid[1]);
        Assert.Equal("", grid[2][8]); Assert.Equal("Aug 2026 (10.00)", grid[2][9]);          // nothing Due: the cell stays empty
        // The monthly parts add up to the row's Due and Overdue amounts to the cent.
        decimal Parts(string text) => text.Length == 0 ? 0m : text.Split(" / ").Sum(p => decimal.Parse(Regex.Match(p, @"\(([\d,\.]+)\)").Groups[1].Value.Replace(",", "")));
        Assert.Equal(decimal.Parse(grid[1][5]), Parts(grid[1][8])); Assert.Equal(decimal.Parse(grid[1][6]), Parts(grid[1][9]));
        // Amount columns are numbers (no t="inlineStr"); the breakdowns are text.
        var sheet = Entry(bytes, "xl/worksheets/sheet1.xml");
        foreach (var cell in new[] { "F2", "G2", "H2" }) Assert.Matches($"<c r=\"{cell}\" s=\"2\"><v>", sheet);
        foreach (var cell in new[] { "I2", "J2" }) Assert.Matches($"<c r=\"{cell}\" t=\"inlineStr\"", sheet);
        Assert.Equal(10, grid[^1].Count); Assert.Equal("Grand Total", grid[^1][0]);   // still ONE Grand Total row, ten cells wide
        Assert.Equal(["", ""], grid[^1].Skip(8).ToList());                                      // no grand total for the breakdowns
        Assert.Equal(4, grid.Count);                                                           // header + one row per unit + Grand Total
    }

    [Fact]
    public async Task TheExport_CarriesTheMonthlyBreakdown_ButTheWebTableDoesNot()
    {
        var api = new FakeCollectionsApi();
        api.Rows.Add(FakeCollectionsApi.Unpaid(new DateOnly(2025, 12, 5), 100m, "A"));
        api.Rows.Add(FakeCollectionsApi.Unpaid(new DateOnly(2026, 8, 5), 200m, "B"));
        api.Rows.Add(FakeCollectionsApi.Unpaid(new DateOnly(2026, 8, 20), 50m, "C"));
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var grid = Grid(await client.GetByteArrayAsync(Export + "&minTotal="));
        Assert.Equal("Dec 2025 (100.00) / Aug 2026 (250.00)", grid[1][9]);          // the same unit, instalments across two years, two in one month
        Assert.Equal("", grid[1][8]);
        var html = await (await client.GetAsync(Results)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Due Months", html); Assert.DoesNotContain("Overdue Months", html); Assert.DoesNotContain("Aug 2026 (", html);   // detail rows show plain dates ("05 Aug 2026"), never the month totals
    }

    [Fact]
    public void Workbook_ForApartmentTP139C21001_ShowsOct2026AndNov2026InOverdueMonths_AndNothingInDueMonths()
    {
        var unit = new Receivables.UnitLine("Customer 139", "+971500000139", "c@example.test", "Tower 139", "TP139-C2-1001", 77593.62m, 0m, 77593.62m,
            [new(1, "Voucher B", new DateOnly(2026, 11, 15), 70000m, 3028.88m, 66971.12m, "Overdue", 19), new(2, "Voucher A", new DateOnly(2026, 10, 15), 12000m, 1377.50m, 10622.50m, "Overdue", 50)], "unit-139", []);
        var row = Grid(Workbook.Write([unit]))[1];
        Assert.Equal("", row[8]);
        Assert.Equal("Oct 2026 (10,622.50) / Nov 2026 (66,971.12)", row[9]);
    }

    [Fact]
    public async Task TheGeneratedXlsx_ForApartmentTP139C21001_HasBothMonthColumns_ReconcilesWithOverdue_AndReadsInstalmentsOnce()
    {
        var api = new FakeCollectionsApi();
        api.Rows.Add(FakeCollectionsApi.Unpaid(new DateOnly(2026, 8, 15), 10622.50m, "V-AUG", "TP139-C2-1001", 139, "Customer 139", "5001"));
        api.Rows.Add(FakeCollectionsApi.Unpaid(new DateOnly(2026, 9, 15), 66971.12m, "V-SEP", "TP139-C2-1001", 139, "Customer 139", "5001"));
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var bytes = await client.GetByteArrayAsync(Export + "&minTotal=");
        var grid = Grid(bytes);
        Assert.Equal(["Customer Name", "Mobile", "Email", "Tower", "Apartment", "Due", "Overdue", "Total (AED)", "Due Months", "Overdue Months"], grid[0]);
        Assert.Equal(3, grid.Count);                                                  // header + ONE row for the apartment + Grand Total
        var row = grid[1];
        Assert.Equal("TP139-C2-1001", row[4]);
        Assert.Equal("0.00", row[5]); Assert.Equal("77593.62", row[6]);
        Assert.Equal("", row[8]);                                                     // nothing Due: empty
        Assert.Equal("Aug 2026 (10,622.50) / Sep 2026 (66,971.12)", row[9]);   // the fake API's business date is 2026-10-09, so August and September are Overdue
        Assert.Equal(10622.50m + 66971.12m, decimal.Parse(row[6], CultureInfo.InvariantCulture));   // the parts reconcile exactly with Overdue
        var sheet = Entry(bytes, "xl/worksheets/sheet1.xml");
        Assert.Matches("<c r=\"I2\" t=\"inlineStr\" s=\"6\">", sheet); Assert.Matches("<c r=\"J2\" t=\"inlineStr\" s=\"6\">", sheet);   // wrapped style
        Assert.Contains("wrapText=\"1\"", Entry(bytes, "xl/styles.xml"));
        Assert.Matches("<col min=\"9\" max=\"9\" width=\"(5\\d|[6-9]\\d)", sheet); Assert.Matches("<col min=\"10\" max=\"10\" width=\"(5\\d|[6-9]\\d)", sheet);   // wide enough for several months
        Assert.Single(api.Calls("/receivables/instalments"));                          // the instalments come with the units: no per-unit lookups (no N+1)
    }

    // ---------------- Date range ----------------

    [Fact]
    public async Task TheFilterBar_HasFromDateAndToDate_KeepsMonthAndYear_AndRestoresTheRangeFromTheUrl()
    {
        using var factory = CollectionsWebHost.Factory(new FakeCollectionsApi()); using var client = factory.CreateClient();
        var html = await (await client.GetAsync("/Collections/Receivables?dateFrom=2026-03-01&dateTo=2026-04-15")).Content.ReadAsStringAsync();
        Assert.Contains("for=\"receivableDateFrom\"", html); Assert.Contains("for=\"receivableDateTo\"", html);
        Assert.Matches("name=\"dateFrom\"[^>]*value=\"2026-03-01\"|value=\"2026-03-01\"[^>]*name=\"dateFrom\"", html);
        Assert.Matches("name=\"dateTo\"[^>]*value=\"2026-04-15\"|value=\"2026-04-15\"[^>]*name=\"dateTo\"", html);
        Assert.Contains("data-month-select", html); Assert.Contains("data-year-select", html);   // Month and Year are still there
        Assert.Contains("From Date", html); Assert.Contains("To Date", html);
        var empty = await (await client.GetAsync("/Collections/Receivables")).Content.ReadAsStringAsync();
        Assert.Matches("name=\"dateFrom\"[^>]*value=\"\"", empty);               // both optional: empty by default
    }

    [Theory]
    [InlineData("dateFrom=2026-03-01&dateTo=2026-03-31", "2026-03-01", "2026-03-31")]
    [InlineData("dateFrom=2026-03-10&dateTo=2026-03-10", "2026-03-10", "2026-03-10")]        // one day: From may equal To (both inclusive)
    [InlineData("dateFrom=2026-03-10", "2026-03-10", "MONTHEND")]                              // From only: up to the end of the current month
    [InlineData("dateTo=2026-03-10", "2000-01-01", "2026-03-10")]                              // To only: from the beginning
    [InlineData("dateTo=2999-01-01&dateFrom=2026-03-10", "2026-03-10", "MONTHEND")]            // nothing from next month on is ever read
    public async Task TheRange_IsSentToTheSameReadAsInclusiveDueDates(string query, string from, string to)
    {
        var api = new FakeCollectionsApi();
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var response = await client.GetAsync($"{Results}&{query.Replace("2999", "2100")}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var today = Display.DubaiToday();
        var monthEnd = new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1);
        var call = Assert.Single(api.Calls("/receivables/instalments"));          // ONE data call
        Assert.Contains($"dateFrom={from}", call);
        Assert.Contains($"dateTo={(to == "MONTHEND" ? monthEnd.ToString("yyyy-MM-dd") : to)}", call);
    }

    [Fact]
    public async Task AFromDateAfterTheCurrentMonth_HasNothingDueYet_AndMakesNoDataCall()
    {
        var api = new FakeCollectionsApi();
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var next = new DateOnly(Display.DubaiToday().Year, Display.DubaiToday().Month, 1).AddMonths(1);
        var html = await (await client.GetAsync($"{Results}&dateFrom={next:yyyy-MM-dd}")).Content.ReadAsStringAsync();
        Assert.Contains("Nothing is due in this period yet.", html);
        Assert.Empty(api.Calls("/receivables/instalments"));
    }

    [Theory]
    [InlineData("dateFrom=2026-04-02&dateTo=2026-04-01", "From Date must not be after To Date")]
    [InlineData("dateFrom=1999-12-31", "between the years 2000 and 2100")]
    [InlineData("dateTo=2101-01-01", "between the years 2000 and 2100")]
    [InlineData("dateFrom=not-a-date", "From Date is not a valid date")]
    [InlineData("dateTo=31/12/2026", "To Date is not a valid date")]
    public async Task AnInvalidRange_IsReportedInPlaceOfResults_WithoutAnyDataCall(string query, string message)
    {
        var api = new FakeCollectionsApi();
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var html = await (await client.GetAsync($"{Results}&{query}")).Content.ReadAsStringAsync();
        Assert.Contains("data-date-range-error", html); Assert.Contains(message, html);
        Assert.DoesNotContain("data-unit-row", html);
        Assert.Empty(api.Calls("/receivables/instalments"));
    }

    [Fact]
    public async Task ACustomRange_ReplacesMonthAndYear_SoTheyNeverConflict_AndMonthAndYearStillWorkWithoutOne()
    {
        var api = new FakeCollectionsApi();
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        await client.GetAsync($"{Results}&month=9&year=2026&dateFrom=2026-01-15&dateTo=2026-02-14");
        var call = Assert.Single(api.Calls("/receivables/instalments"));
        Assert.Contains("dateFrom=2026-01-15", call); Assert.Contains("dateTo=2026-02-14", call);   // the range, not September
        api.Requests.Clear();
        await client.GetAsync($"{Results}&month=9&year=2026");                                         // Month / Year alone: unchanged behaviour
        call = Assert.Single(api.Calls("/receivables/instalments"));
        Assert.Contains("dateFrom=2026-09-01", call); Assert.Contains("dateTo=2026-09-30", call);
        // The page itself shows the range and an empty Month / Year (what is applied is what is displayed).
        var shell = await (await client.GetAsync("/Collections/Receivables?month=9&year=2026&dateFrom=2026-01-15")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<option value=\"9\" selected", shell); Assert.DoesNotContain("<option value=\"2026\" selected", shell);
    }

    [Fact]
    public async Task EveryPagingLinkAndTheExportLink_KeepTheRange_AndDropMonthAndYear()
    {
        var api = new FakeCollectionsApi();
        for (var n = 0; n < 30; n++) api.Rows.Add(FakeCollectionsApi.Unpaid(new DateOnly(2026, 9, 1 + n % 20), 300m, "INV-" + n, "TP124-" + (1000 + n), 200 + n, "Customer " + n, "T" + n));
        using var factory = CollectionsWebHost.Factory(api); using var client = factory.CreateClient();
        var html = await (await client.GetAsync($"{Results}&month=9&year=2026&dateFrom=2026-09-02&dateTo=2026-09-20&minTotal=250&status=overdue")).Content.ReadAsStringAsync();
        var links = Regex.Matches(html, "data-results-link href=\"([^\"]+)\"").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();
        Assert.NotEmpty(links);
        Assert.All(links, link =>
        {
            foreach (var kept in new[] { "dateFrom=2026-09-02", "dateTo=2026-09-20", "minTotal=250", "status=overdue" }) Assert.Contains(kept, link);
            Assert.DoesNotContain("month=", link); Assert.DoesNotContain("year=", link);
        });
        var shell = await (await client.GetAsync("/Collections/Receivables?dateFrom=2026-09-02&month=9&year=2026")).Content.ReadAsStringAsync();
        var export = WebUtility.HtmlDecode(Regex.Match(shell, "<a[^>]*data-export-excel[^>]*href=\"([^\"]+)\"|<a[^>]*href=\"([^\"]+)\"[^>]*data-export-excel").Groups.Cast<Group>().Skip(1).First(g => g.Success).Value);
        Assert.Contains("dateFrom=2026-09-02", export); Assert.DoesNotContain("month=", export);
    }

    [Fact]
    public void ValidateRange_AcceptsEitherEndAlone_OneDay_AndRejectsAnInvertedOrOutOfBoundsPair()
    {
        Assert.Null(Receivables.ValidateRange(null, null));
        Assert.Null(Receivables.ValidateRange(new DateOnly(2026, 5, 1), null));
        Assert.Null(Receivables.ValidateRange(null, new DateOnly(2026, 5, 1)));
        Assert.Null(Receivables.ValidateRange(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 1)));
        Assert.NotNull(Receivables.ValidateRange(new DateOnly(2026, 5, 2), new DateOnly(2026, 5, 1)));
        Assert.NotNull(Receivables.ValidateRange(new DateOnly(1999, 1, 1), null));
    }
}
