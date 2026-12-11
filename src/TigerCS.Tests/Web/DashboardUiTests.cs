// TigerCS.Web is referenced under an alias — see TigerCS.Tests.csproj.
extern alias TigerCsWeb;

using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Tests.Web.Fakes;
using TigerCsWeb::TigerCS.Web.Models;
using TigerCsWeb::TigerCS.Web.Pages;
using TigerCsWeb::TigerCS.Web.Services;
using TigerCsWeb::TigerCS.Web.Services.Api;

namespace TigerCS.Tests.Web;

/// <summary>
/// The Operational Dashboard page (Dashboard Phase 1): it renders whatever
/// the Api returns (including nothing), every KPI and bar row drills into
/// the EXISTING ticket queue with the matching filter, the filter bar is
/// built from the Api's own option lists, and the customer search quick
/// action survives unchanged.
/// </summary>
public sealed class DashboardUiTests
{
    private static readonly Guid ViewerId = Guid.NewGuid();
    private static readonly DashboardAppliedFiltersDto DefaultFilters =
        new(new DateOnly(2026, 8, 12), new DateOnly(2026, 9, 10), null, null, null, null, null, null);

    // ---------------------------------------------------------------
    // Plumbing
    // ---------------------------------------------------------------

    private static ClaimsPrincipal Principal(params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, ViewerId.ToString()),
            new(ClaimTypes.Name, "Test Agent")
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Test"));
    }

    private static void GivePageContext(PageModel model, ClaimsPrincipal principal) =>
        model.PageContext = new PageContext(new ActionContext(
            new DefaultHttpContext { User = principal }, new RouteData(), new PageActionDescriptor()));

    private static (DashboardModel Model, FakeApiHandler Handler) CreateModel(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder, params string[] roles)
    {
        var handler = new FakeApiHandler(responder);
        var client = new DashboardApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") }, NullLogger<DashboardApiClient>.Instance);
        var model = new DashboardModel(client);
        GivePageContext(model, Principal(roles.Length == 0 ? [Roles.CsAgent] : roles));
        return (model, handler);
    }

    private static DashboardOverviewDto Overview(
        DashboardAppliedFiltersDto? filters = null, DashboardKpisDto? kpis = null, int volumeTotal = 0,
        IReadOnlyList<DashboardBreakdownItemDto>? byChannel = null,
        IReadOnlyList<DashboardBreakdownItemDto>? byStatus = null,
        IReadOnlyList<DashboardBreakdownItemDto>? ageing = null,
        IReadOnlyList<DashboardRecentTicketDto>? recent = null,
        DashboardFilterOptionsDto? options = null) =>
        new(
            filters ?? DefaultFilters,
            kpis ?? new DashboardKpisDto(0, 0, 0, 0, 0, 0),
            volumeTotal,
            byChannel ?? [],
            [],
            [],
            byStatus ?? [],
            [],
            ageing ?? Enum.GetNames<Application.Modules.Ticketing.Abstractions.BacklogAgeBucket>()
                .Select(b => new DashboardBreakdownItemDto(b, b, 0, 0)).ToList(),
            recent ?? [],
            options ?? new DashboardFilterOptionsDto([], [], [], [], [], []));

    private static DashboardOverviewDto EmptyOverview() => Overview();

    private static IReadOnlyDictionary<string, string> Query(string href)
    {
        var parsed = HttpUtility.ParseQueryString(new Uri("http://localhost" + href).Query);
        return parsed.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => parsed[k]!);
    }

    private static string SourceFile(string relativeToSrc, [CallerFilePath] string testFilePath = "")
    {
        var srcDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFilePath)!, "..", ".."));
        return Path.Combine(srcDir, relativeToSrc);
    }

    private static string View(params string[] parts) =>
        File.ReadAllText(SourceFile(Path.Combine(["TigerCS.Web", "Pages", .. parts])));

    // ---------------------------------------------------------------
    // Loading
    // ---------------------------------------------------------------

    [Fact]
    public async Task Dashboard_LoadsSuccessfully_AndBuildsSixKpiCardsAndSixBreakdownCards()
    {
        var overview = Overview(
            kpis: new DashboardKpisDto(12, 3, 4, 1, 2, 5),
            volumeTotal: 10,
            byChannel: [new DashboardBreakdownItemDto("1", "Phone", 7, 70), new DashboardBreakdownItemDto(null, "No channel recorded", 3, 30)],
            byStatus: [new DashboardBreakdownItemDto("InProgress", "InProgress", 6, 60), new DashboardBreakdownItemDto("Resolved", "Resolved", 4, 40)]);
        var (model, handler) = CreateModel((_, _) => FakeApiHandler.JsonResponse(HttpStatusCode.OK, overview));

        await model.OnGetAsync(null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.Equal(ApiOutcome.Success, model.Outcome);
        Assert.NotNull(model.Overview);
        Assert.Contains(handler.Requests, r => r.RequestUri.Contains("api/dashboard/overview", StringComparison.Ordinal));

        // The approved KPI set, in order — the same six for every role; the
        // Api already scoped the numbers.
        Assert.Equal(["Open Tickets", "My Tickets", "In Department Queue", "SLA Breached", "Due Today", "Pending Approval"],
            model.Cards.Select(c => c.Label).ToArray());
        Assert.Equal([12, 3, 4, 1, 2, 5], model.Cards.Select(c => c.Value).ToArray());
        Assert.All(model.Cards, c => Assert.StartsWith("/Tickets?", c.Href));

        Assert.Equal(["Volume by Channel", "Volume by Request Type", "Status", "Volume by Department", "Open Backlog Ageing", "Priority"],
            model.BreakdownCards.Select(c => c.Title).ToArray());
        var channel = model.BreakdownCards.Single(c => c.Title == "Volume by Channel");
        Assert.Equal(10, channel.Total);
        Assert.Equal("70%", channel.Rows[0].PercentageText);
        Assert.Equal("bar-fill--w70", channel.Rows[0].BarWidthClass);
        // Status labels are humanized from the lifecycle names, never invented.
        var status = model.BreakdownCards.Single(c => c.Title == "Status");
        Assert.Equal(["In Progress", "Resolved"], status.Rows.Select(r => r.Label).ToArray());
    }

    [Fact]
    public async Task Dashboard_RendersCleanly_WithNoDataAtAll()
    {
        var (model, _) = CreateModel((_, _) => FakeApiHandler.JsonResponse(HttpStatusCode.OK, EmptyOverview()));

        await model.OnGetAsync(null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.NotNull(model.Overview);
        Assert.Equal(6, model.Cards.Count);
        Assert.All(model.Cards, c => Assert.Equal(0, c.Value));
        Assert.Equal(6, model.BreakdownCards.Count);
        Assert.All(model.BreakdownCards, c => Assert.Equal(0, c.Total));
        // No NaN, no invalid width: an empty widget's rows are all 0%.
        Assert.All(model.BreakdownCards.SelectMany(c => c.Rows), r =>
        {
            Assert.Equal("0%", r.PercentageText);
            Assert.Equal("bar-fill--w0", r.BarWidthClass);
        });
        Assert.Empty(model.Overview.RecentTickets);
        Assert.Equal("Aug 12 – Sep 10, 2026", model.PeriodLabel);
        Assert.False(model.HasFilters);
    }

    [Fact]
    public async Task Dashboard_WhenTheApiFails_ShowsTheErrorState_NotAnException()
    {
        var (model, _) = CreateModel((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await model.OnGetAsync(null, null, null, null, null, null, null, null, CancellationToken.None);

        Assert.Null(model.Overview);
        Assert.Empty(model.Cards);
        Assert.NotEqual(ApiOutcome.Success, model.Outcome);
    }

    // ---------------------------------------------------------------
    // Filters
    // ---------------------------------------------------------------

    [Fact]
    public async Task Dashboard_PassesEveryFilterToTheApi_AndBuildsPickersFromTheApisOptions()
    {
        var options = new DashboardFilterOptionsDto(
            [new DashboardFilterOptionDto("2", "Collections")],
            [new DashboardFilterOptionDto(ViewerId.ToString(), "Hadi Head")],
            [new DashboardFilterOptionDto("1", "Phone"), new DashboardFilterOptionDto("2", "App / Website (Legacy)", null, false)],
            [new DashboardFilterOptionDto("9", "Payment Reminder", 2)],
            [new DashboardFilterOptionDto("Open", "Open")],
            [new DashboardFilterOptionDto("1", "Critical")]);
        var (model, handler) = CreateModel((_, _) => FakeApiHandler.JsonResponse(HttpStatusCode.OK, Overview(options: options)));

        await model.OnGetAsync(
            new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10), 2, ViewerId, 1, 9, "InProgress", 2, CancellationToken.None);

        // Two reads: the overview, and the Customers by Location card (a read of its own). BOTH carry every filter, so the card counts what the page shows.
        Assert.Equal(2, handler.Requests.Count);
        foreach (var path in new[] { "/api/dashboard/overview", "/api/dashboard/customers-by-location" })
        {
            var query = Query(new Uri(handler.Requests.Single(r => new Uri(r.RequestUri).AbsolutePath == path).RequestUri).PathAndQuery);
            Assert.Equal("2026-09-01", query["dateFrom"]);
            Assert.Equal("2026-09-10", query["dateTo"]);
            Assert.Equal("2", query["departmentId"]);
            Assert.Equal(ViewerId.ToString(), query["ownerEmployeeId"]);
            Assert.Equal("1", query["channelId"]);
            Assert.Equal("9", query["requestTypeId"]);
            Assert.Equal("InProgress", query["ticketStatus"]);
            Assert.Equal("2", query["priorityId"]);
        }

        Assert.True(model.HasFilters);
        Assert.Equal("Collections", model.DepartmentLabel(2));
        Assert.Equal("Other departments", model.DepartmentLabel(99));
    }

    [Fact]
    public void DashboardView_FilterBar_IsBuiltFromTheApisOptions_NeverHardCoded()
    {
        var html = View("Dashboard.cshtml");

        foreach (var name in new[] { "dateFrom", "dateTo", "departmentId", "ownerEmployeeId", "channelId", "requestTypeId", "ticketStatus", "priorityId" })
        {
            Assert.Contains($"name=\"{name}\"", html);
        }

        // Every picker iterates the Api's option list for this caller's scope.
        Assert.Contains("options!.Departments", html);
        Assert.Contains("options.Agents", html);
        Assert.Contains("options.Channels", html);
        Assert.Contains("options.RequestTypes", html);
        Assert.Contains("options.Statuses", html);
        Assert.Contains("options.Priorities", html);
        // No literal status or priority list in the view.
        Assert.DoesNotContain("new[] { \"Open\"", html);
        Assert.DoesNotContain("p <= 4", html);
        // Department change refreshes the dependent agent/request-type pickers; clear resets everything.
        Assert.Contains("name=\"departmentId\" data-autosubmit", html);
        Assert.Contains("href=\"/Dashboard\">Clear</a>", html);
    }

    // ---------------------------------------------------------------
    // Drill-down links
    // ---------------------------------------------------------------

    [Fact]
    public async Task KpiDrilldowns_OpenTheExistingTicketQueue_WithTheMatchingFilter()
    {
        var filters = DefaultFilters with { DepartmentId = 2, ChannelId = 6 };
        var (model, _) = CreateModel((_, _) => FakeApiHandler.JsonResponse(HttpStatusCode.OK, Overview(filters)));

        await model.OnGetAsync(null, null, 2, null, 6, null, null, null, CancellationToken.None);

        var byLabel = model.Cards.ToDictionary(c => c.Label, c => Query(c.Href!));

        Assert.Equal("true", byLabel["Open Tickets"]["activeOnly"]);
        Assert.False(byLabel["My Tickets"].ContainsKey("activeOnly"));
        Assert.Equal(ViewerId.ToString(), byLabel["My Tickets"]["ownerEmployeeId"]);
        Assert.Equal("true", byLabel["In Department Queue"]["inDepartmentQueue"]);
        Assert.Equal("true", byLabel["SLA Breached"]["slaBreached"]);
        Assert.Equal("true", byLabel["Due Today"]["dueToday"]);
        Assert.Equal("true", byLabel["Pending Approval"]["pendingApproval"]);

        // The dashboard's dimension filters travel with every KPI; the date
        // range does not — KPIs are current-state.
        Assert.All(byLabel.Values, q =>
        {
            Assert.Equal("2", q["departmentId"]);
            Assert.Equal("6", q["channelId"]);
            Assert.False(q.ContainsKey("createdFrom"));
        });
        Assert.All(model.Cards, c => Assert.StartsWith(DashboardLinks.TicketsPath + "?", c.Href));
    }

    [Fact]
    public void BarRowDrilldowns_ProduceTheMatchingQueueFilter_PerDimension()
    {
        var f = DefaultFilters with { OwnerEmployeeId = ViewerId };

        var channel = Query(DashboardLinks.Channel(f, "6"));
        Assert.Equal("6", channel["channelId"]);
        Assert.Equal("2026-08-12", channel["createdFrom"]);
        Assert.Equal("2026-09-10", channel["createdTo"]);
        Assert.Equal(ViewerId.ToString(), channel["ownerEmployeeId"]);

        Assert.Equal("9", Query(DashboardLinks.RequestType(f, "9"))["requestTypeId"]);
        Assert.Equal("3", Query(DashboardLinks.Department(f, "3"))["departmentId"]);
        Assert.Equal("InProgress", Query(DashboardLinks.Status(f, "InProgress"))["ticketStatus"]);
        Assert.Equal("1", Query(DashboardLinks.Priority(f, "1"))["priorityId"]);

        // Backlog age is current-state: bucket only, no date range.
        var age = Query(DashboardLinks.BacklogAge(f, "OneToThreeDays"));
        Assert.Equal("OneToThreeDays", age["backlogAge"]);
        Assert.False(age.ContainsKey("createdFrom"));

        // A selected status/priority is replaced, not duplicated, by the row's own value.
        var replaced = Query(DashboardLinks.Status(f with { TicketStatus = "Open" }, "Closed"));
        Assert.Equal("Closed", replaced["ticketStatus"]);
    }

    [Fact]
    public async Task BarRows_LinkOnlyWhenTheValueIsRecorded_OnTheTicket()
    {
        var overview = Overview(
            volumeTotal: 4,
            byChannel: [new DashboardBreakdownItemDto("1", "Phone", 3, 75), new DashboardBreakdownItemDto(null, "No channel recorded", 1, 25)]);
        var (model, _) = CreateModel((_, _) => FakeApiHandler.JsonResponse(HttpStatusCode.OK, overview));

        await model.OnGetAsync(null, null, null, null, null, null, null, null, CancellationToken.None);

        var rows = model.BreakdownCards.Single(c => c.Title == "Volume by Channel").Rows;
        Assert.Equal("1", Query(rows[0].Href!)["channelId"]);
        Assert.Null(rows[1].Href);
        Assert.Equal("No channel recorded", rows[1].Label);
    }

    [Fact]
    public void BarCard_KeepsLongListsCompact_BehindViewAll()
    {
        var rows = Enumerable.Range(1, 11).Select(i => new DashboardBarRow($"Type {i}", 1, 9.1, "/Tickets")).ToList();
        var card = new DashboardBarCard("Volume by Request Type", "period", rows, 11, "/Tickets", "none");

        Assert.Equal(DashboardBarCard.TopRowCount, card.TopRows.Count);
        Assert.Equal(3, card.MoreRows.Count);

        var html = View("Dashboard.cshtml");
        Assert.Contains("View all (@Model.Rows.Count)", View("Shared", "_DashboardBarCard.cshtml"));
        Assert.Contains("_DashboardBarCard", html);
        Assert.Contains("_DashboardBarRow", View("Shared", "_DashboardBarCard.cshtml"));
    }

    [Fact]
    public void BarRow_FormatsPercentagesConsistently_AndClampsTheBar()
    {
        Assert.Equal("33.3%", new DashboardBarRow("a", 1, 33.3, null).PercentageText);
        Assert.Equal("50%", new DashboardBarRow("a", 1, 50.0, null).PercentageText);
        Assert.Equal("0%", new DashboardBarRow("a", 0, 0, null).PercentageText);
        Assert.Equal("bar-fill--w100", new DashboardBarRow("a", 1, 140, null).BarWidthClass);
    }

    // ---------------------------------------------------------------
    // Bar width without an inline style (Content-Security-Policy)
    // ---------------------------------------------------------------

    [Theory]
    // The percentage still drives the visual width: the class carries it,
    // rounded to the nearest whole point and clamped to the track.
    [InlineData(0, "bar-fill--w0")]
    [InlineData(0.4, "bar-fill--w0")]
    [InlineData(0.6, "bar-fill--w1")]
    [InlineData(33.3, "bar-fill--w33")]
    [InlineData(58.3, "bar-fill--w58")]
    [InlineData(41.7, "bar-fill--w42")]
    [InlineData(99.9, "bar-fill--w100")]
    [InlineData(100, "bar-fill--w100")]
    [InlineData(140, "bar-fill--w100")]
    [InlineData(-5, "bar-fill--w0")]
    [InlineData(double.NaN, "bar-fill--w0")]
    [InlineData(double.PositiveInfinity, "bar-fill--w0")]
    public void BarRow_TurnsThePercentageIntoAWidthClass_NeverAnInlineStyle(double percentage, string expectedClass)
    {
        var row = new DashboardBarRow("a", 1, percentage, null);

        Assert.Equal(expectedClass, row.BarWidthClass);
        Assert.InRange(row.BarWidthPercent, 0, 100);
    }

    [Fact]
    public void BarRowView_DrawsTheFillWithAClass_AndEmitsNoStyleAttribute()
    {
        var partial = View("Shared", "_DashboardBarRow.cshtml");

        Assert.Contains("class=\"bar-fill @Model.BarWidthClass\"", partial);
        Assert.Contains("class=\"bar-fill bar-fill--muted @Model.BarWidthClass\"", partial);
        Assert.DoesNotContain("style=", partial);
        Assert.DoesNotContain("BarWidth\"", partial);
    }

    [Fact]
    public void NoViewEmitsAnInlineStyleAttribute_BecauseTheCspForbidsInlineStyles()
    {
        // A style attribute would be dropped by the browser under
        // "style-src 'self'", so it can never carry anything the page needs.
        var pagesDirectory = Path.Combine(SourceFile("TigerCS.Web"), "Pages");
        var offenders = Directory
            .EnumerateFiles(pagesDirectory, "*.cshtml", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("style=", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(pagesDirectory, file))
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void SiteCss_DefinesEveryBarWidthClass_ZeroToOneHundred()
    {
        var css = File.ReadAllText(SourceFile(Path.Combine("TigerCS.Web", "wwwroot", "css", "site.css")));

        for (var percent = 0; percent <= 100; percent++)
        {
            // Each class the page can ask for resolves, and to its own width.
            Assert.Contains($".bar-fill--w{percent} {{ width: {percent}%; }}", css, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ContentSecurityPolicy_IsUnchanged_AndStillForbidsInlineStyles()
    {
        // The fix must not have relaxed the policy: styles and scripts stay
        // self-hosted only, with no 'unsafe-inline' / 'unsafe-eval' anywhere.
        // The one deliberate difference from the original policy: Genesys Cloud embeds the site, so frame-ancestors allows
        // this origin and the approved Genesys region instead of 'none' (X-Frame-Options is removed for the same reason).
        var programCs = File.ReadAllText(SourceFile(Path.Combine("TigerCS.Web", "Program.cs")));
        Assert.Contains("[\"Content-Security-Policy\"] = ticketingCsp", programCs, StringComparison.Ordinal);
        var policyStart = programCs.IndexOf("const string ticketingCsp", StringComparison.Ordinal);
        Assert.True(policyStart > 0, "The Content-Security-Policy policy is missing.");
        var policy = programCs[policyStart..programCs.IndexOf("app.Use(", policyStart, StringComparison.Ordinal)];

        foreach (var directive in new[] { "default-src 'self'", "script-src 'self'", "style-src 'self'", "object-src 'none'", "base-uri 'none'", "frame-ancestors 'self' https://apps.mypurecloud.de" })
        {
            Assert.Contains(directive, policy, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("unsafe-inline", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-hashes", policy, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------
    // Recent / Critical + customer search preserved
    // ---------------------------------------------------------------

    [Fact]
    public void DashboardView_RecentCriticalTable_ShowsOperationalColumns_AndLinksToTicketDetails()
    {
        var html = View("Dashboard.cshtml");

        string[] columns = ["Ticket", "Department", "Channel", "Last Action By", "Created"];
        foreach (var column in columns)
        {
            Assert.Contains($"<th scope=\"col\">{column}</th>", html);
        }

        // The agreed column order.
        var positions = columns.Select(c => html.IndexOf($"<th scope=\"col\">{c}</th>", StringComparison.Ordinal)).ToArray();
        Assert.Equal(positions.Order(), positions);
        // Channel and last actor come from the model - never computed or hard-coded in the view.
        Assert.Contains("ticket.ChannelName", html);
        Assert.Contains("ticket.LastActionByName", html);
        Assert.Contains("DashboardChannelStyle.Icon(ticket.ChannelCode)", html);

        foreach (var removed in new[] { "Customer", "Unit / Project", "Request Type", "Priority", "Status", "Assigned To", "SLA" })
        {
            Assert.DoesNotContain($"<th scope=\"col\">{removed}</th>", html);
        }

        Assert.Contains("href=\"/Tickets/@ticket.TicketId\"", html);
        Assert.Contains("DashboardLinks.ViewAll(f)", html);
        // Names come from the Api's joined projection — no per-row name resolution on this page.
        Assert.Contains("ticket.DepartmentName", html);
        Assert.DoesNotContain("ResolveOwnerNameAsync", html);
        // Never a full description, never a misleading ownerless label.
        Assert.DoesNotContain("RequestSummary", html);
        Assert.DoesNotContain("Unassigned", html);
    }

    [Fact]
    public void DashboardView_PreservesTheCustomerSearchQuickAction_AboveTheAnalytics()
    {
        var html = View("Dashboard.cshtml");

        var search = html.IndexOf("class=\"workspace-search\"", StringComparison.Ordinal);
        var filters = html.IndexOf("id=\"dashboardFilters\"", StringComparison.Ordinal);
        var kpis = html.IndexOf("class=\"kpi-grid", StringComparison.Ordinal);

        Assert.True(search > 0, "The customer search section is missing.");
        // The redesigned dashboard leads with the customer search and the
        // KPI cards; the filter form folds behind a disclosure below them.
        Assert.True(search < kpis && kpis < filters, "Customer search must sit above the KPI cards, with the filters folded below.");
        // The same phone-search flow as before: GET /Customers?phoneNumber=…
        Assert.Contains("action=\"/Customers\" method=\"get\"", html);
        Assert.Contains("name=\"phoneNumber\"", html);
        Assert.Contains("+ New Ticket", html);
    }

    // ---------------------------------------------------------------
    // Ticket queue: drill-down parameters pass straight through
    // ---------------------------------------------------------------

    [Fact]
    public async Task TicketQueue_PassesDashboardDrilldownFilters_ToTheQueueEndpoint_AndKeepsThemAcrossPaging()
    {
        var handler = new FakeApiHandler((request, _) =>
            request.RequestUri!.PathAndQuery.StartsWith("/api/tickets", StringComparison.Ordinal)
                ? FakeApiHandler.JsonResponse(HttpStatusCode.OK, new TicketListResultDto([], 0, 1, 20))
            : request.RequestUri.PathAndQuery.StartsWith("/api/channels", StringComparison.Ordinal)
                ? FakeApiHandler.JsonResponse(HttpStatusCode.OK, new[] { new ChannelDto(6, "WhatsApp", "WHATSAPP", true, true, true, 2) })
            : request.RequestUri.PathAndQuery.StartsWith("/api/request-types", StringComparison.Ordinal)
                ? FakeApiHandler.JsonResponse(HttpStatusCode.OK, new[] { new Application.Modules.Administration.Dto.RequestTypeOptionDto(9, "Payment Reminder", 2, 3, true) })
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        HttpClient Client() => new(handler) { BaseAddress = new Uri("http://localhost/") };
        var model = new TicketsModel(
            new TicketsApiClient(Client(), NullLogger<TicketsApiClient>.Instance),
            new TicketNameResolver(
                new UsersApiClient(Client(), NullLogger<UsersApiClient>.Instance),
                new DepartmentsApiClient(Client(), NullLogger<DepartmentsApiClient>.Instance)),
            new ChannelsApiClient(Client(), NullLogger<ChannelsApiClient>.Instance),
            new RequestTypesApiClient(Client(), NullLogger<RequestTypesApiClient>.Instance));
        GivePageContext(model, Principal(Roles.CsAgent));

        await model.OnGetAsync(
            2, null, null, null, null, null, null, null, 1, 20, CancellationToken.None,
            channelId: 6, requestTypeId: 9, activeOnly: false, inDepartmentQueue: true, slaBreached: false, dueToday: false,
            backlogAge: "OverSevenDays", pendingApproval: true, createdFrom: new DateOnly(2026, 8, 12), createdTo: new DateOnly(2026, 9, 10));

        var queueRequest = handler.Requests.First(r =>
            r.RequestUri.Contains("/api/tickets?", StringComparison.Ordinal) && r.RequestUri.Contains("inDepartmentQueue", StringComparison.Ordinal));
        var query = Query(new Uri(queueRequest.RequestUri).PathAndQuery);
        Assert.Equal("2", query["departmentId"]);
        Assert.Equal("6", query["channelId"]);
        Assert.Equal("9", query["requestTypeId"]);
        Assert.Equal("true", query["inDepartmentQueue"]);
        Assert.Equal("OverSevenDays", query["backlogAge"]);
        Assert.Equal("true", query["pendingApproval"]);
        Assert.Equal("2026-08-12", query["createdFrom"]);
        Assert.Equal("2026-09-10", query["createdTo"]);
        Assert.False(query.ContainsKey("activeOnly"));

        Assert.True(model.HasDrilldown);
        Assert.Contains("In Department Queue", model.DrilldownLabels);
        Assert.Contains("Backlog age: > 7 days", model.DrilldownLabels);
        // Names, never raw ids, on the chips.
        Assert.Contains("Channel: WhatsApp", model.DrilldownLabels);
        Assert.Contains("Request type: Payment Reminder", model.DrilldownLabels);
        Assert.DoesNotContain(model.DrilldownLabels, l => l.Contains('#'));

        // The queue view (the Tickets workspace page plus its ticket-list
        // partial) carries the criteria through its own filter form and pagination.
        var view = View("Tickets.cshtml") + View("Shared", "_TicketListView.cshtml");
        foreach (var name in new[] { "channelId", "requestTypeId", "activeOnly", "inDepartmentQueue", "slaBreached", "dueToday", "backlogAge", "pendingApproval", "createdFrom", "createdTo" })
        {
            Assert.Contains($"name=\"{name}\"", view);
            Assert.Contains($"[\"{name}\"] = ", view);
        }

        Assert.Contains("Filtered from Dashboard", view);
    }

    // ---------------------------------------------------------------
    // Closed in Selected Period (Ticket Reviews, Closed By)
    // ---------------------------------------------------------------

    private static string[] ClosureRowValues(ClosureSummary c) => c.Groups.SelectMany(g => g.Rows).Select(r => r.Label + "=" + r.Value).ToArray();

    [Fact]
    public async Task ClosureSection_ShowsTheTotalOnceInTheHeading_AndTwoGroupsWithTheApiValues()
    {
        var overview = Overview(kpis: new DashboardKpisDto(12, 3, 4, 1, 2, 5, ReviewedTickets: 1, NotReviewedTickets: 115, ClosedByAiTickets: 0, ClosedByAgentTickets: 116, AverageReviewRating: 1.0));
        var (model, _) = CreateModel((_, _) => FakeApiHandler.JsonResponse(HttpStatusCode.OK, overview));

        await model.OnGetAsync(null, null, null, null, null, null, null, null, CancellationToken.None);

        var closure = model.Closure!;
        Assert.Equal("116 Tickets Closed in Selected Period", closure.Heading);
        Assert.Equal(["Ticket Reviews", "Closed By"], closure.Groups.Select(g => g.Title).ToArray());
        Assert.Equal(
            ["Reviewed=1", "Not Reviewed=115", "Average Review Score=1.0 / 5", "Human Agent=116", "AI Agent=0", "System / Other=0"],
            ClosureRowValues(closure));
        Assert.Equal(6, model.Cards.Count); // the six operational cards are untouched
    }

    [Theory]
    [InlineData(null, "No reviews yet")]
    [InlineData(4.5, "4.5 / 5")]
    [InlineData(4.0, "4.0 / 5")]
    public void ClosureSection_AverageReviewScore_IsOnItsOwnRow_OrNoReviewsYetWhenNothingIsReviewed(double? average, string expected)
    {
        var overview = Overview(kpis: new DashboardKpisDto(0, 0, 0, 0, 0, 0, ReviewedTickets: average is null ? 0 : 8, NotReviewedTickets: 2, AverageReviewRating: average));

        var closure = DashboardModel.BuildClosureSummary(overview);

        var score = closure.Groups[0].Rows.Single(r => r.Label == "Average Review Score");
        Assert.Equal(expected, score.Value);
        Assert.Equal(average, score.Rating);
        Assert.Equal(average is null, score.Href is null); // opens the Reviewed tickets once any ticket is reviewed
        Assert.Equal(["Reviewed", "Not Reviewed", "Average Review Score"], closure.Groups[0].Rows.Select(r => r.Label).ToArray());
    }

    [Theory]
    [InlineData(1.0, new[] { 1.0, 0, 0, 0, 0 }, "1.0 out of 5 stars")]
    [InlineData(5.0, new[] { 1.0, 1, 1, 1, 1 }, "5.0 out of 5 stars")]
    [InlineData(3.0, new[] { 1.0, 1, 1, 0, 0 }, "3.0 out of 5 stars")]
    [InlineData(4.3, new[] { 1.0, 1, 1, 1, 0.3 }, "4.3 out of 5 stars")]
    [InlineData(2.5, new[] { 1.0, 1, 0.5, 0, 0 }, "2.5 out of 5 stars")]
    [InlineData(0.4, new[] { 0.4, 0, 0, 0, 0 }, "0.4 out of 5 stars")]
    public void ClosureSection_StarRating_FillsWholeStarsAndTheFractionOfTheLast_AndIsLabelledForScreenReaders(double rating, double[] expectedFills, string label)
    {
        var row = new ClosureRow("Average Review Score", rating.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " / 5", "score", Rating: rating);

        var fills = Enumerable.Range(0, ClosureRow.StarCount).Select(row.StarFill).ToArray();
        Assert.Equal(expectedFills.Length, fills.Length);
        for (var i = 0; i < fills.Length; i++)
        {
            Assert.Equal(expectedFills[i], fills[i], precision: 6);
        }

        Assert.Equal(label, row.StarsLabel);
    }

    [Theory]
    [InlineData(-3.0)]
    [InlineData(9.0)]
    public void ClosureSection_StarRating_NeverFillsOutsideZeroToOne_WhateverTheRating(double rating)
    {
        var row = new ClosureRow("Average Review Score", "x", "score", Rating: rating);
        Assert.All(Enumerable.Range(0, ClosureRow.StarCount), i => Assert.InRange(row.StarFill(i), 0d, 1d));
    }

    [Theory]
    [InlineData(0.0, 2.75)]
    [InlineData(0.5, 12.0)]
    [InlineData(0.7, 15.7)]
    [InlineData(1.0, 24.0)]
    public void ClosureSection_PartialStarFill_IsMeasuredAcrossTheStarGlyph_NotTheWholeBox(double fill, double width)
    {
        Assert.Equal(width, ClosureRow.StarClipWidth(fill), precision: 6);
    }

    [Fact]
    public void ClosureSection_WithoutAScore_HasNoStarsAndNoLabel()
    {
        var row = new ClosureRow("Average Review Score", ClosureRow.NoReviewsText, "score");
        Assert.Null(row.StarsLabel);
        Assert.All(Enumerable.Range(0, ClosureRow.StarCount), i => Assert.Equal(0d, row.StarFill(i)));
    }

    [Theory]
    [InlineData(119, "119", "Tickets Closed in Selected Period")]
    [InlineData(1, "1", "Ticket Closed in Selected Period")]
    [InlineData(12345, "12,345", "Tickets Closed in Selected Period")]
    public void ClosureSection_TheHeadingSplitsIntoAProminentCountAndItsWords_ButStillReadsAsOneSentence(int total, string count, string words)
    {
        var summary = new ClosureSummary(total, []);
        Assert.Equal(count, summary.CountText);
        Assert.Equal(words, summary.TitleText);
        Assert.Equal(count + " " + words, summary.Heading);
    }

    [Fact]
    public void ClosureSection_HeadingIsSingularForOneTicket_AndRowsKeepTheirDrilldownLinks()
    {
        var overview = Overview(kpis: new DashboardKpisDto(0, 0, 0, 0, 0, 0, ReviewedTickets: 1, NotReviewedTickets: 0, ClosedByAgentTickets: 1));

        var closure = DashboardModel.BuildClosureSummary(overview);

        Assert.Equal("1 Ticket Closed in Selected Period", closure.Heading);
        var hrefs = closure.Groups.SelectMany(g => g.Rows).Where(r => r.Href is not null).ToDictionary(r => r.Label, r => r.Href!);
        var f = overview.Filters;
        Assert.Equal(DashboardLinks.Reviewed(f), hrefs["Reviewed"]);
        Assert.Equal(DashboardLinks.NotReviewed(f), hrefs["Not Reviewed"]);
        Assert.Equal(DashboardLinks.ClosedByAgent(f), hrefs["Human Agent"]);
        Assert.Equal(DashboardLinks.ClosedByAi(f), hrefs["AI Agent"]);
    }

    [Fact]
    public void ClosureCardDrilldowns_OpenTheClosedTab_WithTheCategory_TheClosureDateRange_AndDimensionFilters()
    {
        var f = DefaultFilters with { DepartmentId = 2, ChannelId = 6 };

        var links = new Dictionary<string, string>
        {
            ["Reviewed"] = DashboardLinks.Reviewed(f),
            ["NotReviewed"] = DashboardLinks.NotReviewed(f),
            ["ClosedByAi"] = DashboardLinks.ClosedByAi(f),
            ["ClosedByAgent"] = DashboardLinks.ClosedByAgent(f),
        };

        foreach (var (category, href) in links)
        {
            Assert.StartsWith(DashboardLinks.TicketsPath + "?", href);
            var q = Query(href);
            Assert.Equal(category, q["closureCategory"]);
            Assert.Equal("Closed", q["ticketStatus"]);
            Assert.Equal("closed", q["view"]);
            // The range travels as the latest CLOSURE date, never the creation date.
            Assert.Equal("2026-08-12", q["closedFrom"]);
            Assert.Equal("2026-09-10", q["closedTo"]);
            Assert.False(q.ContainsKey("createdFrom"));
            Assert.False(q.ContainsKey("createdTo"));
            Assert.Equal("2", q["departmentId"]);
            Assert.Equal("6", q["channelId"]);
        }
    }

    [Theory]
    [InlineData("Open")]
    [InlineData("InProgress")]
    [InlineData("Resolved")]
    [InlineData("Closed")]
    public void ClosureCardDrilldown_AlwaysOpensTheClosedTab_WhateverTheDashboardsStatusFilter(string statusFilter)
    {
        var q = Query(DashboardLinks.ClosedByAi(DefaultFilters with { TicketStatus = statusFilter, DepartmentId = 3 }));

        Assert.Equal("Closed", q["ticketStatus"]);
        Assert.Equal("closed", q["view"]);
        Assert.Equal("ClosedByAi", q["closureCategory"]);
        Assert.Equal("3", q["departmentId"]);
        Assert.Equal("2026-08-12", q["closedFrom"]);
    }

    [Fact]
    public async Task TheReviewCards_SayWhenTheyEvaluateTestModeReviews()
    {
        var overview = Overview(kpis: new DashboardKpisDto(0, 0, 0, 0, 0, 0, ReviewsAreTestMode: true));
        var (model, _) = CreateModel((_, _) => FakeApiHandler.JsonResponse(HttpStatusCode.OK, overview));

        await model.OnGetAsync(null, null, null, null, null, null, null, null, CancellationToken.None);

        var rows = model.Closure!.Groups.SelectMany(g => g.Rows).ToDictionary(r => r.Label);
        Assert.Contains("test-mode reviews", rows["Reviewed"].Hint);
        Assert.Contains("test-mode reviews", rows["Not Reviewed"].Hint);
        Assert.Contains("test-mode reviews", rows["Average Review Score"].Hint);
        Assert.DoesNotContain("test-mode", rows["AI Agent"].Hint);
    }

    [Fact]
    public void TheDashboardView_RendersTheClosureSection_WithLinkedCountsAndAnUnlinkedScore()
    {
        var view = View("Dashboard.cshtml");

        Assert.Contains("Model.Closure", view);
        Assert.Contains("dash-closure__groups", view);
        Assert.Contains("class=\"dash-closure__link\" href=\"@row.Href\"", view);
        // The score is a figure with stars, never a link; the four counts carry their original glyphs.
        Assert.Contains("class=\"dash-stars\" role=\"img\" aria-label=\"@row.StarsLabel\"", view);
        Assert.Contains("dash-closure__empty", view);
        foreach (var key in new[] { "\"reviewed\" =>", "\"notreviewed\" =>", "\"agent\" =>", "\"ai\" =>" })
        {
            Assert.Contains(key, view);
        }
    }

    [Fact]
    public void TheTicketsPage_CarriesTheClosureCategoryThroughToTheQueueEndpoint_AndEveryRefilter()
    {
        var page = File.ReadAllText(SourceFile(Path.Combine("TigerCS.Web", "Pages", "Tickets.cshtml.cs")));
        var list = View("Shared", "_TicketListView.cshtml");
        var client = File.ReadAllText(SourceFile(Path.Combine("TigerCS.Web", "Services", "Api", "TicketsApiClient.cs")));
        var views = File.ReadAllText(SourceFile(Path.Combine("TigerCS.Web", "Models", "TicketsView.cs")));

        Assert.Contains("string? closureCategory = null", page);
        Assert.Contains("Unclassified ? true : null, ClosureCategory, ClosedFrom, ClosedTo", page);
        Assert.Contains("[\"closureCategory\"] = Model.ClosureCategory", list);
        Assert.Contains("[\"closedFrom\"] = Model.ClosedFrom", list);
        Assert.Contains("name=\"closedTo\"", list);
        Assert.Contains("query[\"closedFrom\"]", client);
        Assert.Contains("name=\"closureCategory\"", list);
        Assert.Contains("query[\"closureCategory\"]", client);
        Assert.Contains("\"closureCategory\"", views);
    }

    // ---------------------------------------------------------------
    // Channel decoration: stable colour by id, glyph by code, nothing by display name
    // ---------------------------------------------------------------

    [Theory]
    [InlineData("1", "ch-c1")]
    [InlineData("11", "ch-c11")]
    [InlineData("12", "ch-c12")]
    [InlineData("13", "ch-c1")] // ids beyond the palette wrap
    [InlineData(null, "ch-other")]
    [InlineData("", "ch-other")]
    [InlineData("abc", "ch-other")]
    public void ChannelColour_IsKeyedOnTheChannelId_AndNeverOnItsPositionOrName(string? key, string expected) =>
        Assert.Equal(expected, DashboardChannelStyle.ColorClass(key));

    [Fact]
    public void ChannelIcon_IsKeyedOnTheStableCode_WithAGenericGlyphForAnUnknownChannel()
    {
        string[] codes = ["PHONE", "WHATSAPP", "LIVE_CHAT", "WEBSITE", "MOBILE_APP", "INSTAGRAM", "FACEBOOK", "SOCIAL_DM", "WALK_IN_KIOSK"];
        var icons = codes.Select(DashboardChannelStyle.Icon).ToList();
        Assert.Equal(codes.Length, icons.Distinct().Count()); // every known channel is recognisable by its own glyph

        var generic = DashboardChannelStyle.Icon("A_CHANNEL_ADDED_LATER");
        Assert.DoesNotContain(generic, icons);
        Assert.Equal(generic, DashboardChannelStyle.Icon(null));
        Assert.Equal(DashboardChannelStyle.Icon("PHONE"), DashboardChannelStyle.Icon("phone")); // codes compare case-insensitively
    }

    [Fact]
    public void ChannelPalette_DefinesEveryColourClassTheHelperCanEmit()
    {
        var css = File.ReadAllText(SourceFile(Path.Combine("TigerCS.Web", "wwwroot", "css", "site.css")));
        for (var i = 1; i <= DashboardChannelStyle.PaletteSize; i++)
        {
            Assert.Contains($".dashboard-workspace .ch-c{i} {{ --chc: #", css, StringComparison.Ordinal);
        }

        Assert.Contains(".dashboard-workspace .ch-other { --chc: #", css, StringComparison.Ordinal);
    }

    [Fact]
    public void ChannelSummary_KeepsTheBarFillMarkup_AndColoursBarLegendAndIconFromTheSameClass()
    {
        var partial = View("Shared", "_DashboardSummaryCard.cshtml");

        // The segment keeps the exact width-class markup the Content-Security-Policy test relies on; colour rides on a wrapper.
        Assert.Contains("<span class=\"bar-fill @row.BarWidthClass\"></span>", partial);
        Assert.Contains("summary-seg @DashboardChannelStyle.ColorClass(row.Key)", partial);
        Assert.Contains("channel-legend__item @DashboardChannelStyle.ColorClass(row.Key)", partial);
        Assert.DoesNotContain("style=", partial);
    }
}
