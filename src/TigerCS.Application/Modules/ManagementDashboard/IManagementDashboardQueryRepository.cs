using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.ManagementDashboard;

/// <summary>
/// The counts of one company department (null company = Unclassified). <see cref="RatingSum"/>/<see cref="RatingCount"/> are carried
/// instead of an average so the overall average is the true weighted mean, never a mean of means.
/// </summary>
public sealed record ManagementCompanyRow(
    int? CompanyId,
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
    int CreatedThenClosed = 0,
    int? DepartmentId = null,
    int AwaitingClosure = 0,
    int CreatedStillOpen = 0,
    int CreatedAwaitingClosure = 0);

/// <summary>The company rows and the breakdowns, all counted over one read of the tickets, so they cannot disagree with each other.</summary>
public sealed record ManagementFigures(IReadOnlyList<ManagementCompanyRow> Rows, ManagementInsights Insights);

/// <summary>The window and mode of a Management Dashboard read. <see cref="RangeEndUtc"/> is exclusive; both are UTC instants of UAE calendar-day boundaries.</summary>
public sealed record ManagementDashboardQuery(
    DateTime RangeStartUtc, DateTime RangeEndUtc, bool ReviewsAreTest, ManagementTicketScope? Scope = null);

/// <summary>The page filters. <c>Filtered</c> narrows to <c>CompanyId</c> (null = Unclassified).</summary>
public sealed record ManagementTicketScope(bool Filtered = false, int? CompanyId = null, int? DepartmentId = null);

/// <summary>The breakdowns under the company cards, over the same scope and range.</summary>
public sealed record ManagementInsights(
    IReadOnlyList<ManagementSourceCountDto> Sources, IReadOnlyList<ManagementClosedByDto> ClosedBy,
    IReadOnlyList<ManagementEmployeeClosureDto> Employees, IReadOnlyList<ManagementDepartmentOptionDto> Departments);

/// <summary>Where a ticket is reported.</summary>
public sealed record ManagementPlacement(int? CompanyId, int DepartmentId);

/// <param name="Filtered">True when <paramref name="CompanyId"/> narrows the list (a company, or null meaning Unclassified).</param>
/// <param name="CompanyId">The company to list, or null (with <paramref name="Filtered"/>) for the Unclassified tickets.</param>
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
    bool Filtered, int? CompanyId, ManagementMetric Metric, DateTime RangeStartUtc, DateTime RangeEndUtc, bool ReviewsAreTest, int Page, int PageSize,
    int? DepartmentId = null, bool FilterSource = false, byte? SourceChannelId = null, ClosureActor? ClosedBy = null, Guid? ClosedByEmployeeId = null);

/// <summary>The submitted review of a ticket's current cycle (and of the notification mode's kind), as the Reviewed / Average Review Score drill-downs list it.</summary>
public sealed record ManagementTicketReview(int Rating, string? Comment, DateTime SubmittedAtUtc, DateTime? RequestedAtUtc, int ReopenCycle, string? CustomerName);

/// <summary>A drill-down row. <c>Review</c> and <c>AssignedAgentName</c> (the last assignee; closure clears the owner) are filled only for the review drill-downs (Reviewed, ReviewScore).</summary>
public sealed record ManagementTicketRow(
    long TicketId, string TicketNumber, int? CompanyId, string? DepartmentName, TicketStatus TicketStatus, SlaState SlaState,
    byte? PriorityId, string RequestSummary, DateTime CreatedAtUtc, ManagementTicketReview? Review = null, string? AssignedAgentName = null,
    string? Source = null, DateTime? ClosedAtUtc = null, string? ClosedBy = null, string? ClosedByDetail = null);

/// <summary>One page of a drill-down: the rows, the total the metric counted, and (review drill-downs only) the mean rating of the whole set.</summary>
public sealed record ManagementTicketsPage(IReadOnlyList<ManagementTicketRow> Rows, int TotalCount, double? AverageReviewScore = null);

/// <summary>
/// The Management Dashboard read model. Aggregated in the database and grouped by the configured <see cref="ManagementStructure"/>, over every ticket (the management roles hold
/// cross-department view), using the same predicates as the operational Dashboard (<c>Active</c>, <c>LatestClosureBetween</c>, <c>InClosureCategory</c>, the
/// review of the ticket's current cycle) so a figure here means exactly what it means there.
/// </summary>
public interface IManagementDashboardQueryRepository
{
    Task<ManagementFigures> GetFiguresAsync(ManagementDashboardQuery query, CancellationToken cancellationToken = default);

    /// <summary>The configured companies and their departments.</summary>
    Task<ManagementStructure> GetStructureAsync(CancellationToken cancellationToken = default);

    /// <summary>Every active department with the company keys it can be reported under (the filter's options).</summary>
    Task<IReadOnlyList<ManagementDepartmentOptionDto>> GetDepartmentOptionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Where each ticket is reported, for placing the Team Performance report's SLA outcomes the same way as every other figure.</summary>
    /// <param name="ticketIds">The tickets to place.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="departmentId">When given, tickets of other departments are left out of the result.</param>
    Task<IReadOnlyDictionary<long, ManagementPlacement>> GetPlacementsAsync(
        IReadOnlyCollection<long> ticketIds, CancellationToken cancellationToken = default, int? departmentId = null);

    Task<ManagementTicketsPage> GetTicketsAsync(ManagementTicketsQuery query, CancellationToken cancellationToken = default);
}
