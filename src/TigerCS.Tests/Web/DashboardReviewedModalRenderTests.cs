// TigerCS.Web is referenced under an alias — see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml.Linq;
using TigerCS.Application.Modules.IdentityAndAccess.Dto;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using Workbook = TigerCsWeb::TigerCS.Web.Pages.ReviewedTicketsWorkbook;

namespace TigerCS.Tests.Web;

/// <summary>
/// The Reviewed count's modal, end to end through the real Razor pipeline against a fake TigerCS.Api: the count opens the modal for the very period it
/// counted, the modal lists the columns asked for with a full review view per row, search / rating / paging go to the Api (which owns the scope), a refused
/// read shows a refusal and no data, and the Excel export is a real workbook of every matching row. (The count equality itself is proven in SQL by
/// <c>DashboardReviewedTicketsTests</c>.)
/// </summary>
public sealed class DashboardReviewedModalRenderTests
{
    private static readonly Guid ViewerId = Guid.NewGuid();
    private static readonly DashboardAppliedFiltersDto Period = new(new DateOnly(2026, 8, 12), new DateOnly(2026, 9, 10), 2, null, null, null, null, null);

    private static DashboardReviewedTicketDto Review(int n, int rating = 5, string? comment = "Quick and helpful", string? agent = "Alice Anderson") => new(
        1000 + n, $"TG-TST-20260910-{n:D5}", $"Subject number {n}", agent, rating, comment,
        new DateTime(2026, 9, 4, 20, 30, 0, DateTimeKind.Utc),   // 00:30 on 5 Sep in the UAE
        new DateTime(2026, 9, 3, 6, 0, 0, DateTimeKind.Utc), "Carol Customer", 0, false);

    private sealed class FakeApi(int reviewed, double? average, Func<int, DashboardReviewedTicketDto>? row = null, HttpStatusCode? reviewsStatus = null) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            var path = request.RequestUri.AbsolutePath;
            if (path == "/api/dashboard/reviewed-tickets" && reviewsStatus is { } status)
            {
                return Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(new { title = "refused", status = (int)status }) });
            }

            object? body = path switch
            {
                "/api/users/me" => new CurrentUserResponseDto(ViewerId, "Test Supervisor", [Roles.CsSupervisor], [new DepartmentMembershipDto(2, "Customer Service", true)], true),
                "/api/departments" => new[] { new DepartmentDto(2, "Customer Service") },
                "/api/dashboard/overview" => new DashboardOverviewDto(
                    Period, new DashboardKpisDto(0, 0, 0, 0, 0, 0, ReviewedTickets: reviewed, NotReviewedTickets: 3, AverageReviewRating: average), 0, [], [], [], [], [], [], [],
                    new DashboardFilterOptionsDto([new DashboardFilterOptionDto("2", "Customer Service")], [], [], [], [], [])),
                "/api/dashboard/customers-by-location" => null,
                "/api/dashboard/reviewed-tickets" => ReviewedPage(request),
                _ => null,
            };

            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType()) });
        }

        /// <summary>Serves <c>reviewed</c> rows, narrowed by the rating the request names, in pages - what the real endpoint does.</summary>
        private DashboardReviewedTicketsDto ReviewedPage(HttpRequestMessage request)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var page = int.Parse(query["page"] ?? "1");
            var pageSize = int.Parse(query["pageSize"] ?? "10");
            var all = Enumerable.Range(1, reviewed).Select(n => (row ?? (i => Review(i)))(n)).ToList();
            if (int.TryParse(query["rating"], out var rating)) all = all.Where(r => r.Rating == rating).ToList();
            if (query["search"] is { Length: > 0 } search) all = all.Where(r => r.Subject.Contains(search, StringComparison.OrdinalIgnoreCase) || r.TicketNumber.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
            return new DashboardReviewedTicketsDto(Period, reviewed, average, all.Count, page, pageSize, false, all.Skip((page - 1) * pageSize).Take(pageSize).ToList());
        }
    }

    private static async Task<(HttpStatusCode Status, string Html)> GetAsync(FakeApi api, string url)
    {
        using var factory = CollectionsWebHost.Factory(api);
        using var client = factory.CreateClient();
        var response = await client.GetAsync(url);
        // Razor encodes non-ASCII (– — ★) and & in attributes; assertions read the text a browser would.
        return (response.StatusCode, HttpUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    private const string Modal = "/Dashboard?handler=Reviewed&dateFrom=2026-08-12&dateTo=2026-09-10&departmentId=2";

    // ---------------------------------------------------------------
    // The dashboard: the count opens the modal for the period it counted
    // ---------------------------------------------------------------

    [Fact]
    public async Task TheReviewedCount_OpensTheModalForTheAppliedPeriodAndFilters_AndStillLinksToTheQueue()
    {
        var (_, html) = await GetAsync(new FakeApi(42, 4.3), "/Dashboard");

        var anchor = Regex.Match(html, "<a class=\"dash-closure__link\" href=\"([^\"]+)\" data-reviewed-modal=\"([^\"]+)\"").Groups;
        Assert.Equal("/Dashboard?handler=Reviewed&dateFrom=2026-08-12&dateTo=2026-09-10&departmentId=2", HttpUtility.HtmlDecode(anchor[2].Value));
        Assert.StartsWith("/Tickets?", HttpUtility.HtmlDecode(anchor[1].Value));   // no-script / new-tab fallback: the ticket queue, as before
        Assert.Contains("closureCategory=Reviewed", HttpUtility.HtmlDecode(anchor[1].Value));
        Assert.Matches("data-closure=\"reviewed\"[^>]*>\\s*<a[^>]*>.*?<strong class=\"dash-closure__value\">42</strong>", html.Replace("\n", " "));

        Assert.Contains("id=\"reviewedModal\"", html);
        Assert.Contains("dashboard-reviewed.js", html);
        Assert.DoesNotContain("style=\"", Regex.Match(html, "<div class=\"reviews-modal\".*?</script>", RegexOptions.Singleline).Value);   // CSP: no inline styles
    }

    [Fact]
    public async Task OtherClosureCounts_AreNotModalLinks()
    {
        var (_, html) = await GetAsync(new FakeApi(1, 5.0), "/Dashboard");

        // Only the two Ticket Review figures built over the Reviewed set open the modal: the Reviewed count and the Average Review Score (the mean of those very tickets).
        Assert.Equal(2, Regex.Matches(html, "data-reviewed-modal=").Count);
        Assert.Matches("data-closure=\"reviewed\"[^>]*>\\s*<a [^>]*data-reviewed-modal=", html);
        Assert.Matches("<a [^>]*data-stat=\"review-score\"", html);
        // Not Reviewed and the Closed By counts stay plain links to the ticket queue.
        Assert.DoesNotMatch("data-closure=\"notreviewed\"[^>]*>\\s*<a [^>]*data-reviewed-modal=", html);
    }

    // ---------------------------------------------------------------
    // The modal
    // ---------------------------------------------------------------

    [Fact]
    public async Task TheModal_ListsTheRequestedColumns_WithTotalsAverageAndAViewReviewActionPerRow()
    {
        var api = new FakeApi(3, 4.3);
        var (status, html) = await GetAsync(api, Modal);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain("<html", html);   // a fragment, not a page
        foreach (var header in new[] { "Ticket", "Subject", "Assigned Agent", "Review Score", "Review Date (UAE)" })
        {
            Assert.Contains($">{header}</th>", html);
        }

        Assert.Matches("data-reviewed-total>\\s*<strong>3</strong>\\s*<span>Reviewed tickets", html);
        Assert.Contains("4.3 / 5", html);
        Assert.Contains("Aug 12 – Sep 10, 2026", html);

        var row = Regex.Match(html, "<tr data-review-row=\"1001\">.*?</tr>", RegexOptions.Singleline).Value;
        Assert.Contains("<a class=\"ticket-id-link\" href=\"/Tickets/1001\">TG-TST-20260910-00001</a>", row);   // ticket number opens the ticket
        Assert.Contains("Subject number 1", row);
        Assert.Contains("Alice Anderson", row);
        Assert.Contains("★★★★★", row);
        Assert.Contains("5 Sep 2026 00:30", row);                       // UTC 20:30 on the 4th is 00:30 on the 5th in the UAE
        Assert.Contains("data-review-view=\"1001\"", row);
        Assert.Equal(3, Regex.Matches(html, "data-review-view=\"").Count);
        Assert.Equal(3, Regex.Matches(html, "<section [^>]*data-review-detail=").Count);
    }

    [Fact]
    public async Task ViewReview_ShowsTheFullReview_Score_Comment_Reviewer_Dates()
    {
        var (_, html) = await GetAsync(new FakeApi(1, 5.0, n => Review(n, rating: 3, comment: "It took a while.\nBut it was fixed.")), Modal);

        var detail = Regex.Match(html, "<section [^>]*data-review-detail=\"1001\".*?</section>", RegexOptions.Singleline).Value;
        Assert.Contains("hidden", Regex.Match(detail, "<section[^>]*>").Value);   // the list shows first
        Assert.Contains("3 / 5", detail);
        Assert.Contains("★★★☆☆", detail);
        Assert.Contains("It took a while.", detail);
        Assert.Contains("But it was fixed.", detail);
        Assert.Contains("Carol Customer", detail);                                  // the reviewer
        Assert.Contains("Alice Anderson", detail);
        Assert.Contains("5 Sep 2026 00:30 (UAE)", detail);                          // review date
        Assert.Contains("3 Sep 2026 10:00 (UAE)", detail);                          // review requested
        Assert.Contains("Original resolution", detail);
        Assert.Contains("data-review-back", detail);
    }

    [Fact]
    public async Task ViewReview_SaysSoWhenThereIsNoCommentOrAgent()
    {
        var (_, html) = await GetAsync(new FakeApi(1, 5.0, n => Review(n, comment: null, agent: null)), Modal);

        Assert.Contains("The customer left no comment.", html);
        Assert.Contains("<td>—</td>", html);
    }

    [Fact]
    public async Task SearchRatingAndPage_AreHandedToTheApi_AndTheListCarriesThemOn()
    {
        var api = new FakeApi(25, 4.0, n => Review(n, rating: n % 2 == 0 ? 4 : 5));
        var (_, html) = await GetAsync(api, Modal + "&search=%20Subject%20&rating=4&pageNumber=2");

        var request = HttpUtility.ParseQueryString(new Uri("http://x" + api.Requests.Single(r => r.StartsWith("/api/dashboard/reviewed-tickets"))).Query);
        Assert.Equal("Subject", request["search"]);                 // trimmed
        Assert.Equal("4", request["rating"]);
        Assert.Equal("2", request["page"]);
        Assert.Equal("2026-08-12", request["dateFrom"]);
        Assert.Equal("2", request["departmentId"]);

        Assert.Contains("Showing 11–12 of 12", html);               // 12 even-numbered reviews (rating 4), page 2 of 2
        Assert.Contains("value=\"Subject\"", html);
        Assert.Matches("<option value=\"4\" selected(=\"selected\")?>4 stars</option>", html);
        var next = HttpUtility.HtmlDecode(Regex.Match(html, "href=\"([^\"]+)\" data-reviewed-nav>1</a>").Groups[1].Value);
        Assert.Contains("search=Subject", next);                    // paging keeps the filters
        Assert.Contains("rating=4", next);
        Assert.Contains("dateFrom=2026-08-12", next);
        Assert.Contains("Clear", html);
    }

    [Fact]
    public async Task Paging_ShowsThePagerOnlyWhenThereIsMoreThanOnePage()
    {
        var (_, one) = await GetAsync(new FakeApi(10, 5.0), Modal);
        var (_, many) = await GetAsync(new FakeApi(35, 5.0), Modal);

        Assert.DoesNotContain("class=\"pagination\"", one);
        Assert.Contains("Showing 1–10 of 10", one);
        Assert.Contains("class=\"pagination\"", many);
        Assert.Contains("Showing 1–10 of 35", many);
        Assert.Contains("Page 1 of 4", many);
    }

    [Fact]
    public async Task AnEmptyPeriod_SaysSo_AndAFilterThatMatchesNothingSaysThat()
    {
        var (_, none) = await GetAsync(new FakeApi(0, null), Modal);
        var (_, unmatched) = await GetAsync(new FakeApi(4, 5.0), Modal + "&search=zzz");

        Assert.Contains("No reviewed tickets in this period.", none);
        Assert.Contains("No reviewed tickets match your search.", unmatched);
        Assert.Matches("data-reviewed-total>\\s*<strong>4</strong>", unmatched);   // the total stays the dashboard's own, not the filtered count
    }

    [Fact]
    public async Task ARefusedRead_ShowsARefusalAndNoReviews_WithTheMatchingStatus()
    {
        var (forbidden, forbiddenHtml) = await GetAsync(new FakeApi(5, 5.0, reviewsStatus: HttpStatusCode.Forbidden), Modal);
        var (down, downHtml) = await GetAsync(new FakeApi(5, 5.0, reviewsStatus: HttpStatusCode.InternalServerError), Modal);

        Assert.Equal(HttpStatusCode.Forbidden, forbidden);
        Assert.Contains("You do not have permission to view reviewed tickets.", forbiddenHtml);
        Assert.DoesNotContain("data-review-row", forbiddenHtml);
        Assert.DoesNotContain("Export to Excel", forbiddenHtml);
        Assert.Equal(HttpStatusCode.BadGateway, down);
        Assert.Contains("could not be loaded", downHtml);
    }

    [Fact]
    public async Task TheExportLink_CarriesTheSamePeriodScopeSearchAndRating()
    {
        var (_, html) = await GetAsync(new FakeApi(4, 5.0), Modal + "&search=abc&rating=5");

        var href = HttpUtility.HtmlDecode(Regex.Match(html, "href=\"([^\"]+)\" data-reviewed-export").Groups[1].Value);
        Assert.Equal("/Dashboard?handler=ReviewedExport&dateFrom=2026-08-12&dateTo=2026-09-10&departmentId=2&search=abc&rating=5", href);
    }

    // ---------------------------------------------------------------
    // Export to Excel
    // ---------------------------------------------------------------

    private static List<List<string>> Grid(byte[] xlsx)
    {
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        using var zip = new ZipArchive(new MemoryStream(xlsx), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return XDocument.Parse(reader.ReadToEnd()).Descendants(ns + "row")
            .Select(r => r.Elements(ns + "c").Select(c => c.Element(ns + "is")?.Value ?? c.Element(ns + "v")?.Value ?? "").ToList()).ToList();
    }

    [Fact]
    public async Task Export_IsARealXlsxOfEveryMatchingRow_NotJustThePage()
    {
        var api = new FakeApi(230, 4.0);   // 3 pages of 100
        using var factory = CollectionsWebHost.Factory(api);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/Dashboard?handler=ReviewedExport&dateFrom=2026-08-12&dateTo=2026-09-10&departmentId=2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Workbook.ContentType, response.Content.Headers.ContentType!.MediaType);
        Assert.Matches(@"^reviewed-tickets-\d{8}-\d{4}\.xlsx$", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        var grid = Grid(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(["Ticket Number", "Subject", "Assigned Agent", "Customer", "Review Score", "Review Date (UAE)", "Review Comment"], grid[0]);
        Assert.Equal(1 + 230, grid.Count);
        Assert.Equal(230, grid.Skip(1).Select(r => r[0]).Distinct().Count());
        Assert.Equal(["TG-TST-20260910-00001", "Subject number 1", "Alice Anderson", "Carol Customer", "5", "2026-09-05 00:30", "Quick and helpful"], grid[1]);
        Assert.All(api.Requests.Where(r => r.StartsWith("/api/dashboard/reviewed-tickets")), r => Assert.Contains("pageSize=100", r));
    }

    [Fact]
    public async Task Export_HonoursTheSearchAndRating_AndNeverEvaluatesACommentAsAFormula()
    {
        var api = new FakeApi(6, 4.0, n => Review(n, rating: n <= 2 ? 1 : 5, comment: n == 1 ? "=HYPERLINK(\"http://evil\")" : "fine"));
        using var factory = CollectionsWebHost.Factory(api);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/Dashboard?handler=ReviewedExport&dateFrom=2026-08-12&dateTo=2026-09-10&rating=1");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var grid = Grid(bytes);

        Assert.Equal(1 + 2, grid.Count);
        Assert.Equal("=HYPERLINK(\"http://evil\")", grid[1][6]);
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var sheet = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        Assert.DoesNotContain("<f>", sheet.ReadToEnd());   // text cells are inline strings
    }

    [Fact]
    public async Task Export_WhenTheReadIsRefused_IsAnErrorNotAnEmptyWorkbook()
    {
        using var factory = CollectionsWebHost.Factory(new FakeApi(5, 5.0, reviewsStatus: HttpStatusCode.Forbidden));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/Dashboard?handler=ReviewedExport");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("You do not have permission", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Export_OfMoreThanTheCap_AsksForANarrowerRequest()
    {
        using var factory = CollectionsWebHost.Factory(new FakeApi(5001, 5.0));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/Dashboard?handler=ReviewedExport");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }
}
