using System.Globalization;
using System.Web;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Web.Models;

/// <summary>
/// Builds the Operational Dashboard's drill-down links (Dashboard Phase 1).
/// Every KPI and every bar row is a shortcut into the EXISTING ticket queue
/// (<c>/Tickets</c>) with the matching query-string filters — never a
/// one-off page. The dashboard's own dimension filters (department, agent,
/// channel, request type, status, priority) travel with each link so the
/// list shows exactly what the number counted; the date range travels with the
/// volume breakdowns (as the created date) and the four closure KPIs (as the
/// latest closure date); the other KPIs and the backlog are current-state.
/// </summary>
public static class DashboardLinks
{
    public const string TicketsPath = "/Tickets";

    /// <summary>Open Tickets: every active ticket in the filter context.</summary>
    public static string OpenTickets(DashboardAppliedFiltersDto f) => Build(f, includeDates: false, ("activeOnly", "true"));

    /// <summary>My Tickets: every ticket currently assigned to the signed-in user, in any status — the agent filter is replaced by the viewer themself. No active-only filter, so the list shows exactly what the card counted.</summary>
    public static string MyTickets(DashboardAppliedFiltersDto f, Guid viewerEmployeeId) =>
        Build(f with { OwnerEmployeeId = viewerEmployeeId }, includeDates: false, (TicketsViews.QueryKey, TicketsView.My.Key()));

    public static string InDepartmentQueue(DashboardAppliedFiltersDto f) => Build(f, includeDates: false, ("inDepartmentQueue", "true"));

    public static string SlaBreached(DashboardAppliedFiltersDto f) => Build(f, includeDates: false, ("slaBreached", "true"));

    public static string DueToday(DashboardAppliedFiltersDto f) => Build(f, includeDates: false, ("dueToday", "true"));

    public static string PendingApproval(DashboardAppliedFiltersDto f) => Build(f, includeDates: false, ("pendingApproval", "true"));

    // The closure KPIs always represent Closed tickets: the link selects the
    // Closed tab and ticketStatus=Closed whatever the dashboard's status filter
    // says, and carries the date range as the LATEST CLOSURE date
    // (closedFrom/closedTo) — what the cards counted — together with the other
    // dimension filters.
    public static string Reviewed(DashboardAppliedFiltersDto f) => Closure(f, nameof(TicketClosureCategory.Reviewed));

    public const string DashboardPath = "/Dashboard";

    /// <summary>
    /// The Reviewed Tickets modal's content for the dashboard's current period and filters (the Dashboard page's <c>Reviewed</c> handler). The modal is the
    /// Reviewed count's primary drill-down; <see cref="Reviewed"/> (the ticket queue) stays as the link's no-script fallback.
    /// </summary>
    public static string ReviewedModal(DashboardAppliedFiltersDto f) => ReviewedHandler(f, "Reviewed", null, null, null);

    /// <summary>The Reviewed Tickets list as an .xlsx download: exactly the rows the modal lists for the same search and rating.</summary>
    public static string ReviewedExport(DashboardAppliedFiltersDto f, string? search, int? rating) => ReviewedHandler(f, "ReviewedExport", search, rating, null);

    /// <summary>One page of the Reviewed Tickets modal under a search and rating filter.</summary>
    public static string ReviewedPage(DashboardAppliedFiltersDto f, string? search, int? rating, int page) => ReviewedHandler(f, "Reviewed", search, rating, page);

    /// <summary>The dashboard filters as the Reviewed handlers read them - the period always explicit, so the list covers the very days the card counted.</summary>
    public static IReadOnlyList<(string Name, string Value)> ReviewedFilterFields(DashboardAppliedFiltersDto f)
    {
        var fields = new List<(string, string)>
        {
            ("dateFrom", f.DateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("dateTo", f.DateTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        };
        if (f.DepartmentId is int departmentId) fields.Add(("departmentId", departmentId.ToString(CultureInfo.InvariantCulture)));
        if (f.OwnerEmployeeId is Guid ownerId) fields.Add(("ownerEmployeeId", ownerId.ToString()));
        if (f.ChannelId is byte channelId) fields.Add(("channelId", channelId.ToString(CultureInfo.InvariantCulture)));
        if (f.RequestTypeId is int requestTypeId) fields.Add(("requestTypeId", requestTypeId.ToString(CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(f.TicketStatus)) fields.Add(("ticketStatus", f.TicketStatus));
        if (f.PriorityId is byte priorityId) fields.Add(("priorityId", priorityId.ToString(CultureInfo.InvariantCulture)));
        return fields;
    }

    private static string ReviewedHandler(DashboardAppliedFiltersDto f, string handler, string? search, int? rating, int? page)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["handler"] = handler;
        foreach (var (name, value) in ReviewedFilterFields(f)) query[name] = value;
        if (!string.IsNullOrWhiteSpace(search)) query["search"] = search.Trim();
        if (rating is int stars) query["rating"] = stars.ToString(CultureInfo.InvariantCulture);
        // "page" is the Razor Pages route key (the page's own path), so the pager uses its own name.
        if (page is int number and > 1) query["pageNumber"] = number.ToString(CultureInfo.InvariantCulture);
        return $"{DashboardPath}?{query}";
    }

    public static string NotReviewed(DashboardAppliedFiltersDto f) => Closure(f, nameof(TicketClosureCategory.NotReviewed));

    public static string ClosedByAi(DashboardAppliedFiltersDto f) => Closure(f, nameof(TicketClosureCategory.ClosedByAi));

    public static string ClosedByAgent(DashboardAppliedFiltersDto f) => Closure(f, nameof(TicketClosureCategory.ClosedByAgent));

    public static string ClosedBySystem(DashboardAppliedFiltersDto f) => Closure(f, nameof(TicketClosureCategory.ClosedBySystem));

    private static string Closure(DashboardAppliedFiltersDto f, string category) =>
        Build(f with { TicketStatus = nameof(TicketStatus.Closed) }, includeDates: false,
            (TicketsViews.QueryKey, TicketsView.Closed.Key()),
            ("closureCategory", category),
            ("closedFrom", f.DateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("closedTo", f.DateTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    public static string Channel(DashboardAppliedFiltersDto f, string channelId) =>
        Build(f with { ChannelId = byte.Parse(channelId, CultureInfo.InvariantCulture) }, includeDates: true);

    public static string RequestType(DashboardAppliedFiltersDto f, string requestTypeId) =>
        Build(f with { RequestTypeId = int.Parse(requestTypeId, CultureInfo.InvariantCulture) }, includeDates: true);

    public static string Department(DashboardAppliedFiltersDto f, string departmentId) =>
        Build(f with { DepartmentId = int.Parse(departmentId, CultureInfo.InvariantCulture) }, includeDates: true);

    public static string Status(DashboardAppliedFiltersDto f, string ticketStatus) =>
        Build(f with { TicketStatus = ticketStatus }, includeDates: true);

    public static string Priority(DashboardAppliedFiltersDto f, string priorityId) =>
        Build(f with { PriorityId = byte.Parse(priorityId, CultureInfo.InvariantCulture) }, includeDates: true);

    /// <summary>A backlog age bucket: active tickets of that age — current-state, so no date range.</summary>
    public static string BacklogAge(DashboardAppliedFiltersDto f, string bucket) => Build(f, includeDates: false, ("backlogAge", bucket));

    /// <summary>The "View all" link for the Recent/Critical list: the active backlog in the filter context.</summary>
    public static string ViewAll(DashboardAppliedFiltersDto f) => OpenTickets(f);

    /// <summary>Every ticket created in the range, in the filter context — the volume breakdowns' own total.</summary>
    public static string VolumeTotal(DashboardAppliedFiltersDto f) => Build(f, includeDates: true);

    public const string CustomersPath = "/Customers";

    /// <summary>
    /// A Customers by Location count: the Customers directory filtered to that location, carrying the dashboard's date range and every filter
    /// it applied. The directory evaluates it with the very query the card was counted with, so the list's total is the number on the card.
    /// </summary>
    public static string CustomersByLocation(DashboardAppliedFiltersDto f, CustomerLocation location)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["location"] = CustomerLocationKeys.ToKey(location)!;
        query["dateFrom"] = f.DateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        query["dateTo"] = f.DateTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (f.DepartmentId is int departmentId) query["departmentId"] = departmentId.ToString(CultureInfo.InvariantCulture);
        if (f.OwnerEmployeeId is Guid ownerId) query["ownerEmployeeId"] = ownerId.ToString();
        if (f.ChannelId is byte channelId) query["channelId"] = channelId.ToString(CultureInfo.InvariantCulture);
        if (f.RequestTypeId is int requestTypeId) query["requestTypeId"] = requestTypeId.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(f.TicketStatus)) query["ticketStatus"] = f.TicketStatus;
        if (f.PriorityId is byte priorityId) query["priorityId"] = priorityId.ToString(CultureInfo.InvariantCulture);
        return $"{CustomersPath}?{query}";
    }

    private static string Build(DashboardAppliedFiltersDto f, bool includeDates, params (string Name, string Value)[] extra)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (f.DepartmentId is int departmentId) query["departmentId"] = departmentId.ToString(CultureInfo.InvariantCulture);
        if (f.OwnerEmployeeId is Guid ownerId) query["ownerEmployeeId"] = ownerId.ToString();
        if (f.ChannelId is byte channelId) query["channelId"] = channelId.ToString(CultureInfo.InvariantCulture);
        if (f.RequestTypeId is int requestTypeId) query["requestTypeId"] = requestTypeId.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(f.TicketStatus)) query["ticketStatus"] = f.TicketStatus;
        if (f.PriorityId is byte priorityId) query["priorityId"] = priorityId.ToString(CultureInfo.InvariantCulture);
        if (includeDates)
        {
            query["createdFrom"] = f.DateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            query["createdTo"] = f.DateTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        foreach (var (name, value) in extra)
        {
            query[name] = value;
        }

        return query.Count == 0 ? TicketsPath : $"{TicketsPath}?{query}";
    }
}
