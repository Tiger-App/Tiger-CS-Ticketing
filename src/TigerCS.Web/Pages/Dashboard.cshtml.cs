using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Web.Models;
using TigerCS.Web.Services.Api;
using TigerCS.Web.Services.Auth;

namespace TigerCS.Web.Pages;

/// <summary>One KPI card on the Dashboard. <see cref="Href"/> is the drill-down into the existing ticket queue; emphasis keys map to the fixed palette (critical for breach, gold for attention).</summary>
public sealed record KpiCard(string Label, int Value, string? Emphasis = null, string? Href = null, string? Hint = null, string? Detail = null);

/// <summary>One line of the Closed in Selected Period section: <see cref="Href"/> is the drill-down into the ticket list (null for the average score only while no ticket is reviewed). <see cref="ModalHref"/>, when set, is a modal that script opens in place of following <see cref="Href"/>.</summary>
public sealed record ClosureRow(string Label, string Value, string Key, string? Href = null, string? Hint = null, double? Rating = null, string? ModalHref = null)
{
    /// <summary>The number of stars the rating is shown on — the review's own 1-5 scale.</summary>
    public const int StarCount = 5;

    /// <summary>
    /// How much of star <paramref name="index"/> (0-based) is filled for <see cref="Rating"/>: 1 for a whole star, 0 for an empty one, a fraction for
    /// the star the rating ends in (4.3 fills four stars and 30% of the fifth). Never outside 0..1, whatever the rating.
    /// </summary>
    public double StarFill(int index) => Rating is { } rating ? Math.Clamp(rating - index, 0d, 1d) : 0d;

    /// <summary>
    /// The width, in the star's 24-unit viewBox, of the clip that reveals the filled star for a fill fraction. The glyph (with its stroke) spans x = 2.75 to 21.25,
    /// so a fraction is measured across THAT, not across the whole box — otherwise 70% would read as roughly 80%. A whole star needs no clip (the full box).
    /// </summary>
    public static double StarClipWidth(double fill) => fill >= 1d ? 24d : StarLeft + (StarRight - StarLeft) * Math.Clamp(fill, 0d, 1d);

    private const double StarLeft = 2.75;
    private const double StarRight = 21.25;

    /// <summary>The accessible name of the star rating, with the same one-decimal score that is printed beside it ("1.0 out of 5 stars").</summary>
    public string? StarsLabel => Rating is { } rating
        ? rating.ToString("0.0", CultureInfo.InvariantCulture) + " out of " + StarCount.ToString(CultureInfo.InvariantCulture) + " stars"
        : null;

    /// <summary>Shown in the score area when no ticket has been reviewed in the period.</summary>
    public const string NoReviewsText = "No reviews yet";
}

/// <summary>A titled group of <see cref="ClosureRow"/>s ("Ticket Reviews", "Closed By").</summary>
public sealed record ClosureGroup(string Title, IReadOnlyList<ClosureRow> Rows);

/// <summary>The Closed in Selected Period section: one total in the heading and two compact groups beneath it.</summary>
public sealed record ClosureSummary(int Total, IReadOnlyList<ClosureGroup> Groups)
{
    /// <summary>The total as printed, large, at the start of the heading ("119").</summary>
    public string CountText => Total.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>The words after the total ("Tickets Closed in Selected Period"; singular for exactly one).</summary>
    public string TitleText => Total == 1 ? "Ticket Closed in Selected Period" : "Tickets Closed in Selected Period";

    /// <summary>The whole heading as plain text — what a screen reader and a test read.</summary>
    public string Heading => CountText + " " + TitleText;
}

/// <summary>One bar row of a breakdown card: label left, bar centre, count and percentage right. <see cref="Href"/> is null for an informational row (a value not recorded on the ticket), which is not a drill-down.</summary>
public sealed record DashboardBarRow(string Label, int Count, double Percentage, string? Href, string? Key = null, string? Code = null)
{
    /// <summary>The percentage as displayed — one decimal at most, invariant, never NaN.</summary>
    public string PercentageText => Percentage.ToString("0.#", CultureInfo.InvariantCulture) + "%";

    /// <summary>
    /// The bar's fill width in whole percent, clamped to the track
    /// (percentages already sum to ≤ 100) and rounded to the nearest
    /// point — the exact figure stays in <see cref="PercentageText"/>
    /// beside the bar. A non-finite percentage draws an empty bar rather
    /// than an invalid width.
    /// </summary>
    public int BarWidthPercent =>
        double.IsFinite(Percentage) ? (int)Math.Round(Math.Clamp(Percentage, 0, 100), MidpointRounding.AwayFromZero) : 0;

    /// <summary>
    /// The stylesheet class that draws the fill — <c>bar-fill--w0</c> …
    /// <c>bar-fill--w100</c>, defined in site.css.
    ///
    /// <para>
    /// A class, never an inline <c>style</c> attribute: the app serves a
    /// strict Content-Security-Policy whose <c>style-src 'self'</c> has no
    /// <c>'unsafe-inline'</c>, so a style attribute would be dropped by the
    /// browser and every bar would render at zero width. Keeping the width
    /// in the self-hosted stylesheet also means the bars are correct with
    /// scripts disabled, with no width applied after paint.
    /// </para>
    /// </summary>
    public string BarWidthClass => "bar-fill--w" + BarWidthPercent.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One side of the Customers by Location card: a count, its share of all unique customers and the Customers list it opens (null when the viewer may not open that list).</summary>
public sealed record CustomerLocationSegment(string Key, string Label, int Count, double Percentage, string? Href)
{
    /// <summary>The class that draws the segment's share of the bar — one per whole percent, in the stylesheet (the CSP allows no inline style).</summary>
    public string WidthClass => "bar-fill--w" + Math.Clamp((int)Math.Round(Percentage, MidpointRounding.AwayFromZero), 0, 100).ToString(CultureInfo.InvariantCulture);
}

/// <summary>The Customers by Location card. <see cref="Unknown"/> is null unless there is at least one unknown customer: it is shown only when greater than zero.</summary>
public sealed record CustomerLocationCard(CustomerLocationSegment Within, CustomerLocationSegment Outside, CustomerLocationSegment? Unknown, int Total, string Period)
{
    public const string Title = "Customers by Location";

    /// <summary>Spoken form of the distribution bar, for assistive technology.</summary>
    public string BarLabel =>
        $"{Within.Count} within UAE ({Within.Percentage.ToString("0.#", CultureInfo.InvariantCulture)}%), {Outside.Count} outside UAE ({Outside.Percentage.ToString("0.#", CultureInfo.InvariantCulture)}%)"
        + (Unknown is { } unknown ? $", {unknown.Count} unknown ({unknown.Percentage.ToString("0.#", CultureInfo.InvariantCulture)}%)" : "");
}

/// <summary>One breakdown card. <see cref="TotalHref"/> links to the queue view of everything the card counted; <see cref="TopRows"/>/<see cref="MoreRows"/> keep long lists compact behind a "View all".</summary>
public sealed record DashboardBarCard(string Title, string Subtitle, IReadOnlyList<DashboardBarRow> Rows, int Total, string TotalHref, string EmptyText)
{
    public const int TopRowCount = 8;

    public IReadOnlyList<DashboardBarRow> TopRows => Rows.Take(TopRowCount).ToList();

    public IReadOnlyList<DashboardBarRow> MoreRows => Rows.Skip(TopRowCount).ToList();
}

/// <summary>
/// The Reviewed Tickets modal: the Api's page of reviewed tickets (null when the read failed - <see cref="Outcome"/> then says why) with the search and
/// rating the viewer chose. Every link in it (pages, export, the form's hidden fields) carries the dashboard's applied filters, so a page, the export and
/// the Reviewed count on the dashboard are all one period and one scope.
/// </summary>
public sealed record ReviewedModalModel(DashboardReviewedTicketsDto? Data, ApiOutcome Outcome, string? Search, int? Rating)
{
    /// <summary>Rows beyond this are not exported in one go (50 pages of 100): a narrower period or filter is asked for instead.</summary>
    public const int ExportMaxRows = 5000;

    public bool HasFilter => !string.IsNullOrWhiteSpace(Search) || Rating is not null;

    public int TotalPages => Data is null ? 1 : Math.Max(1, (int)Math.Ceiling(Data.MatchingCount / (double)Data.PageSize));

    public string PageUrl(int page) => DashboardLinks.ReviewedPage(Data!.Filters, Search, Rating, page);

    public string ExportUrl => DashboardLinks.ReviewedExport(Data!.Filters, Search, Rating);

    /// <summary>"Aug 12 – Sep 10, 2026" - the closure period the count covers.</summary>
    public string PeriodText => Data is null ? string.Empty : $"{Data.Filters.DateFrom:MMM d} – {Data.Filters.DateTo:MMM d, yyyy}";

    /// <summary>"Showing 1–10 of 42".</summary>
    public string RangeText => Data is null || Data.MatchingCount == 0
        ? "No records"
        : $"Showing {(Data.Page - 1) * Data.PageSize + 1}–{Math.Min(Data.Page * Data.PageSize, Data.MatchingCount)} of {Data.MatchingCount:N0}";

    /// <summary>The message a failed read shows in place of the list.</summary>
    public string ErrorText => Outcome switch
    {
        ApiOutcome.Forbidden => "You do not have permission to view reviewed tickets.",
        ApiOutcome.Unauthorized => "Your session has expired. Sign in again.",
        _ => "The reviewed tickets could not be loaded right now. Try again in a moment."
    };

    public static int StatusCodeFor(ApiOutcome outcome) => outcome switch
    {
        ApiOutcome.Success => StatusCodes.Status200OK,
        ApiOutcome.Forbidden => StatusCodes.Status403Forbidden,
        ApiOutcome.Unauthorized => StatusCodes.Status401Unauthorized,
        ApiOutcome.ValidationError => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status502BadGateway
    };
}

/// <summary>
/// The Operational Dashboard (Dashboard Phase 1): the customer search
/// quick action, a filter bar over the existing master data, six KPI
/// cards, six operational breakdown cards and the Recent/Critical list.
/// Every number comes from <c>GET /api/dashboard/overview</c>, which scopes
/// it server-side to the caller's own visible departments and echoes the
/// filters it actually applied — this page never widens, re-filters or
/// computes data of its own; it only renders and links. Each KPI and each
/// bar row links into the existing ticket queue with the matching filters
/// (<see cref="DashboardLinks"/>), never to a page of its own.
/// </summary>
public sealed class DashboardModel(DashboardApiClient dashboardApiClient) : PageModel
{
    // ---- bound filter state (query string) ----
    public DateOnly? DateFrom { get; private set; }
    public DateOnly? DateTo { get; private set; }
    public int? DepartmentId { get; private set; }
    public Guid? OwnerEmployeeId { get; private set; }
    public byte? ChannelId { get; private set; }
    public int? RequestTypeId { get; private set; }
    public string? TicketStatus { get; private set; }
    public byte? PriorityId { get; private set; }

    public CurrentUser? Viewer { get; private set; }
    public DashboardOverviewDto? Overview { get; private set; }
    public ApiOutcome Outcome { get; private set; }
    public IReadOnlyList<KpiCard> Cards { get; private set; } = [];

    /// <summary>The Closed in Selected Period section (total, Ticket Reviews, Closed By), shown beneath <see cref="Cards"/>.</summary>
    public ClosureSummary? Closure { get; private set; }
    public IReadOnlyList<DashboardBarCard> BreakdownCards { get; private set; } = [];

    /// <summary>The Customers by Location figures from their own Api read; null when that read failed or returned nothing — the card is then simply absent and the rest of the dashboard is unaffected.</summary>
    public DashboardCustomerLocationDto? CustomerLocationData { get; private set; }

    /// <summary>True when the card's own Api read failed: the card then says so, rather than vanishing or showing zeros as if nobody were there.</summary>
    public bool CustomerLocationFailed { get; private set; }

    /// <summary>True when the user narrowed anything beyond the defaults — the filter bar then offers "Clear".</summary>
    public bool HasFilters =>
        DateFrom is not null || DateTo is not null || DepartmentId is not null || OwnerEmployeeId is not null
        || ChannelId is not null || RequestTypeId is not null || !string.IsNullOrWhiteSpace(TicketStatus) || PriorityId is not null;

    /// <summary>The effective volume period, as the Api applied it ("Aug 12 – Sep 10, 2026").</summary>
    public string PeriodLabel => Overview is null
        ? string.Empty
        : $"{Overview.Filters.DateFrom:MMM d} – {Overview.Filters.DateTo:MMM d, yyyy}";

    /// <summary>Department name lookup for the request-type picker's groups — from the same picker options the Api returned.</summary>
    public string DepartmentLabel(int? departmentId) =>
        departmentId is { } id && Overview?.FilterOptions.Departments.FirstOrDefault(d => d.Id == id.ToString(CultureInfo.InvariantCulture)) is { } d
            ? d.Label
            : "Other departments";

    public async Task OnGetAsync(
        DateOnly? dateFrom, DateOnly? dateTo, int? departmentId, Guid? ownerEmployeeId,
        byte? channelId, int? requestTypeId, string? ticketStatus, byte? priorityId,
        CancellationToken cancellationToken)
    {
        Viewer = CurrentUser.FromPrincipal(User);
        DateFrom = dateFrom;
        DateTo = dateTo;
        DepartmentId = departmentId;
        OwnerEmployeeId = ownerEmployeeId;
        ChannelId = channelId;
        RequestTypeId = requestTypeId;
        TicketStatus = string.IsNullOrWhiteSpace(ticketStatus) ? null : ticketStatus;
        PriorityId = priorityId;

        var result = await dashboardApiClient.GetOverviewAsync(
            new DashboardOverviewRequestDto(DateFrom, DateTo, DepartmentId, OwnerEmployeeId, ChannelId, RequestTypeId, TicketStatus, PriorityId),
            cancellationToken);
        Outcome = result.Outcome;
        if (!result.IsSuccess || result.Value is null)
        {
            return;
        }

        Overview = result.Value;
        Cards = BuildCards(Overview, Viewer);
        Closure = BuildClosureSummary(Overview);
        BreakdownCards = BuildBreakdownCards(Overview);

        // The card has a read of its own: a failure there costs only the card, never the dashboard.
        var location = await dashboardApiClient.GetCustomersByLocationAsync(
            new DashboardOverviewRequestDto(DateFrom, DateTo, DepartmentId, OwnerEmployeeId, ChannelId, RequestTypeId, TicketStatus, PriorityId), cancellationToken);
        CustomerLocationData = location.IsSuccess ? location.Value : null;
        CustomerLocationFailed = !location.IsSuccess;
    }

    /// <summary>
    /// The Reviewed Tickets modal's content (<c>?handler=Reviewed</c>): an HTML fragment fetched by script, never a page. The Api scopes it exactly like
    /// the overview behind the Reviewed count; a refusal or failure renders the same fragment with an error and the matching status code.
    /// </summary>
    public async Task<IActionResult> OnGetReviewedAsync(
        DateOnly? dateFrom, DateOnly? dateTo, int? departmentId, Guid? ownerEmployeeId, byte? channelId, int? requestTypeId, string? ticketStatus, byte? priorityId,
        string? search, int? rating, int pageNumber = 1, CancellationToken cancellationToken = default)
    {
        search = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var result = await dashboardApiClient.GetReviewedTicketsAsync(
            new DashboardReviewedTicketsRequestDto(
                dateFrom, dateTo, departmentId, ownerEmployeeId, channelId, requestTypeId, ticketStatus, priorityId,
                search, rating, Math.Max(1, pageNumber), DashboardReviewedTicketsRequestDto.DefaultPageSize),
            cancellationToken);

        Response.Headers.CacheControl = "no-store";
        Response.StatusCode = ReviewedModalModel.StatusCodeFor(result.IsSuccess ? ApiOutcome.Success : result.Outcome);
        return Partial("_DashboardReviewedModal", new ReviewedModalModel(result.IsSuccess ? result.Value : null, result.Outcome, search, rating));
    }

    /// <summary>
    /// The Reviewed Tickets as an Excel workbook (<c>?handler=ReviewedExport</c>): every row the modal's search / rating filter leaves - not just the visible
    /// page - read through the same Api endpoint and permissions, up to <see cref="ReviewedModalModel.ExportMaxRows"/>.
    /// </summary>
    public async Task<IActionResult> OnGetReviewedExportAsync(
        DateOnly? dateFrom, DateOnly? dateTo, int? departmentId, Guid? ownerEmployeeId, byte? channelId, int? requestTypeId, string? ticketStatus, byte? priorityId,
        string? search, int? rating, CancellationToken cancellationToken = default)
    {
        var rows = new List<DashboardReviewedTicketDto>();
        var seen = new HashSet<long>();
        for (var page = 1; ; page++)
        {
            var result = await dashboardApiClient.GetReviewedTicketsAsync(
                new DashboardReviewedTicketsRequestDto(
                    dateFrom, dateTo, departmentId, ownerEmployeeId, channelId, requestTypeId, ticketStatus, priorityId,
                    search, rating, page, DashboardReviewedTicketsRequestDto.MaxPageSize),
                cancellationToken);
            if (!result.IsSuccess || result.Value is not { } data)
            {
                return ExportProblem(ReviewedModalModel.StatusCodeFor(result.Outcome), new ReviewedModalModel(null, result.Outcome, search, rating).ErrorText + " The export could not be created.");
            }

            if (data.MatchingCount > ReviewedModalModel.ExportMaxRows)
            {
                return ExportProblem(StatusCodes.Status413PayloadTooLarge, "Too many reviewed tickets to export at once. Narrow the period or the filters and try again.");
            }

            // A ticket that moved between pages while exporting is listed once.
            rows.AddRange(data.Items.Where(item => seen.Add(item.TicketId)));
            if (data.Items.Count == 0 || rows.Count >= data.MatchingCount)
            {
                break;
            }
        }

        Response.Headers.CacheControl = "no-store";
        return File(ReviewedTicketsWorkbook.Write(rows), ReviewedTicketsWorkbook.ContentType, ReviewedTicketsWorkbook.FileName(DateTime.UtcNow));
    }

    private ContentResult ExportProblem(int status, string message) => new() { StatusCode = status, Content = message, ContentType = "text/plain; charset=utf-8" };

    /// <summary>
    /// The Customers by Location card from the Api's numbers — nothing is recomputed here. Both counts link to the Customers directory
    /// (<see cref="DashboardLinks.CustomersByLocation"/>) unless the viewer cannot open it (<paramref name="canOpenCustomers"/> false), in
    /// which case they are plain figures rather than links that would only lead to a refusal.
    /// </summary>
    public static CustomerLocationCard? BuildCustomerLocationCard(DashboardAppliedFiltersDto f, DashboardCustomerLocationDto? c, bool canOpenCustomers)
    {
        if (c is null)
        {
            return null;
        }

        string? Href(TigerCS.Domain.Modules.Ticketing.CustomerLocation location) => canOpenCustomers ? DashboardLinks.CustomersByLocation(f, location) : null;
        return new CustomerLocationCard(
            new CustomerLocationSegment("within", "Within UAE", c.WithinUae, c.WithinUaePercentage, Href(TigerCS.Domain.Modules.Ticketing.CustomerLocation.WithinUae)),
            new CustomerLocationSegment("outside", "Outside UAE", c.OutsideUae, c.OutsideUaePercentage, Href(TigerCS.Domain.Modules.Ticketing.CustomerLocation.OutsideUae)),
            // Unknown is data quality, not a headline: only present when there is something to say, and never a drill-down card of its own.
            c.Unknown > 0 ? new CustomerLocationSegment("unknown", "Unknown", c.Unknown, c.UnknownPercentage, Href(TigerCS.Domain.Modules.Ticketing.CustomerLocation.Unknown)) : null,
            c.Total,
            $"{f.DateFrom:MMM d} – {f.DateTo:MMM d, yyyy}");
    }

    /// <summary>The six KPI cards, each a drill-down into the queue. The numbers are already scoped by the Api; card visibility is not an authorization boundary.</summary>
    public static IReadOnlyList<KpiCard> BuildCards(DashboardOverviewDto o, CurrentUser? viewer)
    {
        var f = o.Filters;
        var k = o.Kpis;
        return
        [
            new KpiCard("Open Tickets", k.OpenTickets, null, DashboardLinks.OpenTickets(f), "Active tickets in scope"),
            new KpiCard("My Tickets", k.MyTickets, null,
                viewer is null ? DashboardLinks.OpenTickets(f) : DashboardLinks.MyTickets(f, viewer.EmployeeId), "Tickets currently assigned to you"),
            // Tickets that have a responsible department but no assigned
            // owner sit in that department's queue — never "ownerless".
            new KpiCard("In Department Queue", k.InDepartmentQueue, k.InDepartmentQueue > 0 ? "attention" : null,
                DashboardLinks.InDepartmentQueue(f), "Active, awaiting an assignee"),
            new KpiCard("SLA Breached", k.SlaBreached, k.SlaBreached > 0 ? "critical" : null, DashboardLinks.SlaBreached(f), "Active, SLA state Breached"),
            new KpiCard("Due Today", k.DueToday, k.DueToday > 0 ? "attention" : null, DashboardLinks.DueToday(f), "Resolution due today (UAE day)"),
            new KpiCard("Pending Approval", k.PendingApproval, k.PendingApproval > 0 ? "attention" : null,
                DashboardLinks.PendingApproval(f), "Approvals you can action")
        ];
    }

    /// <summary>
    /// The Closed in Selected Period section. Unlike the six cards above it is not current-state: it always counts Closed tickets, by latest
    /// closure date within the dashboard's date range, honouring every other dashboard filter except status. The total is Reviewed + Not
    /// Reviewed (every scoped closed ticket); each count links to the Tickets list for the same category, period and scope. The average
    /// score is over exactly the Reviewed tickets, on the review's own 1-5 scale.
    /// </summary>
    public static ClosureSummary BuildClosureSummary(DashboardOverviewDto o)
    {
        var f = o.Filters;
        var k = o.Kpis;
        // In test mode the review rows evaluate Test-mode reviews (UAT); say so.
        var kind = k.ReviewsAreTestMode ? " (test-mode reviews)" : "";
        var score = k.AverageReviewRating is { } average
            ? average.ToString("0.0", CultureInfo.InvariantCulture) + " / " + TigerCS.Domain.Modules.CustomerReviews.TicketReview.MaxRating.ToString(CultureInfo.InvariantCulture)
            : ClosureRow.NoReviewsText;
        return new ClosureSummary(
            k.ReviewedTickets + k.NotReviewedTickets,
            [
                new ClosureGroup("Ticket Reviews",
                [
                    new ClosureRow("Reviewed", k.ReviewedTickets.ToString(CultureInfo.InvariantCulture), "reviewed", DashboardLinks.Reviewed(f), "Closed tickets with a customer review submitted" + kind, ModalHref: DashboardLinks.ReviewedModal(f)),
                    new ClosureRow("Not Reviewed", k.NotReviewedTickets.ToString(CultureInfo.InvariantCulture), "notreviewed", DashboardLinks.NotReviewed(f), "Closed tickets without a customer review" + kind),
                    // The average opens the very Reviewed tickets it is the mean of, with each one's score and review (nothing to open while no ticket is reviewed).
                    new ClosureRow("Average Review Score", score, "score", k.AverageReviewRating is null ? null : DashboardLinks.Reviewed(f), "Mean review score of the Reviewed tickets" + kind, k.AverageReviewRating,
                        ModalHref: k.AverageReviewRating is null ? null : DashboardLinks.ReviewedModal(f))
                ]),
                new ClosureGroup("Closed By",
                [
                    new ClosureRow("Human Agent", k.ClosedByAgentTickets.ToString(CultureInfo.InvariantCulture), "agent", DashboardLinks.ClosedByAgent(f), "Closed tickets closed by a person"),
                    new ClosureRow("AI Agent", k.ClosedByAiTickets.ToString(CultureInfo.InvariantCulture), "ai", DashboardLinks.ClosedByAi(f), "Closed tickets whose closure was recorded as AI"),
                    new ClosureRow("System / Other", k.ClosedBySystemTickets.ToString(CultureInfo.InvariantCulture), "system", DashboardLinks.ClosedBySystem(f), "Closed tickets not attributed to a human or AI agent: customer-inactivity, document-delivery and AI-timeout closures, unattributed system closures, or no closing record")
                ])
            ]);
    }

    /// <summary>The six breakdown cards in the approved layout order: Channel, Request Type, Status / Department, Backlog Ageing, Priority.</summary>
    public static IReadOnlyList<DashboardBarCard> BuildBreakdownCards(DashboardOverviewDto o)
    {
        var f = o.Filters;
        var volumeHref = DashboardLinks.VolumeTotal(f);
        var period = $"Tickets created {f.DateFrom:MMM d} – {f.DateTo:MMM d, yyyy}";

        return
        [
            new DashboardBarCard("Volume by Channel", period,
                Rows(o.VolumeByChannel, key => DashboardLinks.Channel(f, key), label => label),
                o.VolumeTotal, volumeHref, "No tickets in this period."),
            new DashboardBarCard("Volume by Request Type", period,
                Rows(o.VolumeByRequestType, key => DashboardLinks.RequestType(f, key), label => label),
                o.VolumeTotal, volumeHref, "No tickets in this period."),
            new DashboardBarCard("Status", period,
                Rows(o.StatusBreakdown, key => DashboardLinks.Status(f, key), TicketDisplay.TicketStatusLabel),
                o.VolumeTotal, volumeHref, "No tickets in this period."),
            new DashboardBarCard("Volume by Department", period,
                Rows(o.VolumeByDepartment, key => DashboardLinks.Department(f, key), label => label),
                o.VolumeTotal, volumeHref, "No tickets in this period."),
            new DashboardBarCard("Open Backlog Ageing", "Current open backlog by age — not limited by the date range",
                Rows(o.BacklogAgeing, key => DashboardLinks.BacklogAge(f, key), TicketDisplay.BacklogAgeLabel),
                o.Kpis.OpenTickets, DashboardLinks.OpenTickets(f), "No open backlog in scope."),
            new DashboardBarCard("Priority", period,
                Rows(o.PriorityBreakdown, key => DashboardLinks.Priority(f, key), label => label),
                o.VolumeTotal, volumeHref, "No tickets in this period.")
        ];
    }

    private static IReadOnlyList<DashboardBarRow> Rows(
        IReadOnlyList<DashboardBreakdownItemDto> items, Func<string, string> hrefForKey, Func<string, string> labelFor) =>
        items.Select(i => new DashboardBarRow(
            // Api labels are master-data names already; status and age
            // bucket labels are enum names the display helpers humanize.
            i.Key is null ? i.Label : labelFor(i.Label),
            i.Count,
            i.Percentage,
            i.Key is null ? null : hrefForKey(i.Key),
            i.Key,
            i.Code)).ToList();
}

/// <summary>
/// Decoration for channels on the Dashboard — a glyph keyed on the channel's stable <c>Code</c> and a colour keyed on its id, never on its
/// display name or position, so a channel keeps the same icon and colour in the volume card, its legend, the stacked bar and the ticket
/// table whatever the filters or the date range. A channel the map does not know (an administrator-added one) gets the generic glyph and
/// the next palette colour for its id; nothing here decides what is shown, only how.
/// </summary>
public static class DashboardChannelStyle
{
    /// <summary>The palette has this many colours (<c>.ch-c1</c> … in site.css); ids beyond it wrap.</summary>
    public const int PaletteSize = 12;

    private const string S = "stroke=\"currentColor\" stroke-width=\"1.8\" stroke-linecap=\"round\" stroke-linejoin=\"round\"";

    /// <summary>The colour class for a channel id (<c>ch-c1</c> … <c>ch-c12</c>); <c>ch-other</c> for the unmapped / not-recorded rows, which have no id.</summary>
    public static string ColorClass(string? key) =>
        int.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0
            ? "ch-c" + (((id - 1) % PaletteSize) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "ch-other";

    /// <summary>Inner SVG markup (24x24 viewBox, currentColor strokes) for a channel code.</summary>
    public static string Icon(string? code) => (code ?? string.Empty).ToUpperInvariant() switch
    {
        "PHONE" => $"<path d=\"M5 4h4l2 5-2.5 1.5a11 11 0 0 0 5 5L15 13l5 2v4a2 2 0 0 1-2 2A16 16 0 0 1 3 6a2 2 0 0 1 2-2Z\" {S}/>",
        "WHATSAPP" => $"<path d=\"M12 3a9 9 0 0 0-7.7 13.6L3 21l4.5-1.2A9 9 0 1 0 12 3Z\" {S}/><path d=\"M9 9c0 3.3 2.7 6 6 6l1.2-1.6-2-1-.9.8a3.6 3.6 0 0 1-1.6-1.6l.8-.9-1-2L9 9Z\" {S}/>",
        "LIVE_CHAT" => $"<path d=\"M4 5h16v11H9l-5 4V5Z\" {S}/><path d=\"M8.5 10.5h.01M12 10.5h.01M15.5 10.5h.01\" {S}/>",
        "WEBSITE" => $"<circle cx=\"12\" cy=\"12\" r=\"9\" {S}/><path d=\"M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18\" {S}/>",
        "MOBILE_APP" => $"<rect x=\"7\" y=\"2.5\" width=\"10\" height=\"19\" rx=\"2.2\" {S}/><path d=\"M11 18.5h2\" {S}/>",
        "INSTAGRAM" => $"<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" rx=\"5\" {S}/><circle cx=\"12\" cy=\"12\" r=\"3.6\" {S}/><path d=\"M16.8 7.2h.01\" {S}/>",
        "FACEBOOK" => $"<path d=\"M14 8h2V5h-2.5A3.5 3.5 0 0 0 10 8.5V11H8v3h2v6h3v-6h2.2l.6-3H13V8.5c0-.3.3-.5 1-.5Z\" {S}/>",
        "SOCIAL_DM" => $"<path d=\"M21 3 3 10l7 3 3 7 8-17Z\" {S}/><path d=\"M10 13l11-10\" {S}/>",
        "WALK_IN_KIOSK" => $"<path d=\"M3 21V9l9-6 9 6v12\" {S}/><path d=\"M9 21v-6h6v6\" {S}/>",
        _ => $"<path d=\"M5 12h.01M12 12h.01M19 12h.01\" {S}/>",
    };
}
