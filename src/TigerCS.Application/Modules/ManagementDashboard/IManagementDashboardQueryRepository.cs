using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.ManagementDashboard;

/// <summary>
/// One group of the Management Dashboard read: the counts for one group (null key = Unclassified). <see cref="RatingSum"/>/<see cref="RatingCount"/> are carried
/// instead of an average so the overall average is the true weighted mean, never a mean of means.
/// </summary>
public sealed record ManagementCompanyRow(
    ManagementGroup? Company,
    int Total,
    int Open,
    int Closed,
    int SlaBreached,
    int SlaMet,
    int SlaBreachEvents,
    int ClosedByHuman,
    int ClosedByAi,
    double RatingSum,
    int RatingCount,
    int Reviewed = 0,
    int NotReviewed = 0,
    int CreatedThenClosed = 0);

/// <summary>The window and mode of a Management Dashboard read. <see cref="RangeEndUtc"/> is exclusive; both are UTC instants of UAE calendar-day boundaries.</summary>
public sealed record ManagementDashboardQuery(
    DateTime RangeStartUtc, DateTime RangeEndUtc, bool ReviewsAreTest, ManagementTicketScope? Scope = null);

/// <summary>The page filters. <c>Filtered</c> narrows to <c>Company</c> (null = Unclassified).</summary>
public sealed record ManagementTicketScope(bool Filtered = false, ManagementGroup? Company = null, int? DepartmentId = null);

/// <summary>The breakdowns under the company cards, over the same scope and range.</summary>
public sealed record ManagementInsights(
    IReadOnlyList<ManagementSourceCountDto> Sources, IReadOnlyList<ManagementClosedByDto> ClosedBy,
    IReadOnlyList<ManagementEmployeeClosureDto> Employees, IReadOnlyList<ManagementDepartmentOptionDto> Departments);

/// <param name="Filtered">True when <paramref name="Company"/> narrows the list (a real group, or null meaning Unclassified).</param>
/// <param name="Company">The group to list, or null (with <paramref name="Filtered"/>) for the Unclassified tickets.</param>
/// <param name="Metric">Which figure's tickets to list.</param>
/// <param name="RangeStartUtc">Inclusive start of the date range (UTC instant of a UAE day start).</param>
/// <param name="RangeEndUtc">Exclusive end of the date range.</param>
/// <param name="ReviewsAreTest">Which reviews count (Test-mode while customer notifications run in test mode).</param>
/// <param name="Page">1-based page.</param>
/// <param name="PageSize">Rows per page.</param>
/// <param name="DepartmentId">Only tickets currently in this department.</param>
/// <param name="FilterSource">True to narrow by original channel; <paramref name="SourceChannelId"/> null then means none recorded.</param>
/// <param name="SourceChannelId">The originating channel.</param>
/// <param name="ClosedBy">Only Closed tickets with this verified closing actor.</param>
/// <param name="ClosedByEmployeeId">Only Closed tickets this employee actually closed.</param>
public sealed record ManagementTicketsQuery(
    bool Filtered, ManagementGroup? Company, ManagementMetric Metric, DateTime RangeStartUtc, DateTime RangeEndUtc, bool ReviewsAreTest, int Page, int PageSize,
    int? DepartmentId = null, bool FilterSource = false, byte? SourceChannelId = null, ClosureActor? ClosedBy = null, Guid? ClosedByEmployeeId = null);

/// <summary>The submitted review of a ticket's current cycle (and of the notification mode's kind), as the Reviewed / Average Review Score drill-downs list it.</summary>
public sealed record ManagementTicketReview(int Rating, string? Comment, DateTime SubmittedAtUtc, DateTime? RequestedAtUtc, int ReopenCycle, string? CustomerName);

/// <summary>A drill-down row. <c>Review</c> and <c>AssignedAgentName</c> (the last assignee; closure clears the owner) are filled only for the review drill-downs (Reviewed, ReviewScore).</summary>
public sealed record ManagementTicketRow(
    long TicketId, string TicketNumber, ManagementGroup? Company, string? DepartmentName, TicketStatus TicketStatus, SlaState SlaState,
    byte? PriorityId, string RequestSummary, DateTime CreatedAtUtc, ManagementTicketReview? Review = null, string? AssignedAgentName = null,
    string? Source = null, DateTime? ClosedAtUtc = null, string? ClosedBy = null, string? ClosedByDetail = null);

/// <summary>One page of a drill-down: the rows, the total the metric counted, and (review drill-downs only) the mean rating of the whole set.</summary>
public sealed record ManagementTicketsPage(IReadOnlyList<ManagementTicketRow> Rows, int TotalCount, double? AverageReviewScore = null);

/// <summary>
/// The Management Dashboard read model. Aggregated in the database and grouped by <see cref="ManagementGroupRules"/> (derived from <c>Tickets.Company</c> and the LCS department; nothing extra is persisted), over every ticket (the management roles hold
/// cross-department view), using the same predicates as the operational Dashboard (<c>Active</c>, <c>LatestClosureBetween</c>, <c>InClosureCategory</c>, the
/// review of the ticket's current cycle) so a figure here means exactly what it means there.
/// </summary>
public interface IManagementDashboardQueryRepository
{
    Task<IReadOnlyList<ManagementCompanyRow>> GetCompanyRowsAsync(ManagementDashboardQuery query, CancellationToken cancellationToken = default);

    /// <summary>The group of each ticket (null = Unclassified), for grouping the Team Performance report's SLA outcomes the same way as every other figure.</summary>
    /// <param name="ticketIds">The tickets to group.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="departmentId">When given, tickets of other departments are left out of the result.</param>
    Task<IReadOnlyDictionary<long, ManagementGroup?>> GetTicketGroupsAsync(
        IReadOnlyCollection<long> ticketIds, CancellationToken cancellationToken = default, int? departmentId = null);

    Task<ManagementInsights> GetInsightsAsync(ManagementDashboardQuery query, CancellationToken cancellationToken = default);

    Task<ManagementTicketsPage> GetTicketsAsync(ManagementTicketsQuery query, CancellationToken cancellationToken = default);
}
