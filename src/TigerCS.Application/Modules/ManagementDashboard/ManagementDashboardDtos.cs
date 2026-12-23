using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.ManagementDashboard;

/// <summary>The roles that may use the Management Dashboard - the existing role names, nothing new. System Administrator also passes through the central override.</summary>
public static class ManagementDashboardAccess
{
    /// <summary>CS Manager, General Manager and Chairman/CEO (the management tier: the roles the existing ReportsRead policy already admits) plus System Administrator.</summary>
    public static readonly IReadOnlyList<string> AllowedRoles =
    [
        TigerCS.Domain.Modules.IdentityAndAccess.Roles.CsManager,
        TigerCS.Domain.Modules.IdentityAndAccess.Roles.GeneralManager,
        TigerCS.Domain.Modules.IdentityAndAccess.Roles.ChairmanCeo,
        TigerCS.Domain.Modules.IdentityAndAccess.Roles.SystemAdministrator
    ];

    public static bool IsAllowed(IEnumerable<string>? roles) =>
        roles is not null && roles.Any(r => AllowedRoles.Contains(r, StringComparer.Ordinal));
}

/// <summary>
/// The stable keys used on the wire and in URLs for a Management Dashboard group: <c>TigerProperties</c>, <c>Tasleeh</c>, <c>Leasing</c> (every LCS ticket, Sabeel and
/// Hirmas together), "Unclassified" (a department with no group - never an LCS ticket) and "All" = no filter. Sabeel / Hirmas are not keys: they are not reported separately.
/// </summary>
public static class ManagementCompanyKeys
{
    public const string All = "All";
    public const string Unclassified = "Unclassified";

    public static string Of(ManagementGroup? group) => group?.ToString() ?? Unclassified;

    /// <summary>Parses a group key. Returns false for anything that is not a real group or "Unclassified" (null / "All" are the caller's "no filter").</summary>
    public static bool TryParse(string? key, out ManagementGroup? group)
    {
        group = null;
        if (string.Equals(key?.Trim(), Unclassified, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(key) && !char.IsDigit(key.Trim()[0])
            && Enum.TryParse<ManagementGroup>(key.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            group = parsed;
            return true;
        }

        return false;
    }
}

/// <summary>What a Management Dashboard number counts - the ticket list behind it is the same predicate.</summary>
public enum ManagementMetric
{
    /// <summary>Tickets created in the date range.</summary>
    Total,

    /// <summary>The current open backlog (active tickets, any age) - the operational Dashboard's Open Tickets.</summary>
    Open,

    /// <summary>Tickets whose latest closure falls in the date range.</summary>
    Closed,

    /// <summary>Active tickets whose SLA state is Breached - the operational Dashboard's SLA Breached.</summary>
    SlaBreached,

    /// <summary>Closed in the range by a person (the dashboard's Closed by Agent).</summary>
    ClosedByHuman,

    /// <summary>Closed in the range by the AI Agent (the dashboard's Closed by AI).</summary>
    ClosedByAi,

    /// <summary>Closed in the range with a submitted customer review of the current cycle - the Ticket Reviews "Reviewed" count.</summary>
    Reviewed,

    /// <summary>Closed in the range with no submitted review of the current cycle - the Ticket Reviews "Not Reviewed" count.</summary>
    NotReviewed,

    /// <summary>The Reviewed tickets with each one's score and review details - the set the Average Review Score is the mean of.</summary>
    ReviewScore,

    /// <summary>Tickets created in the date range that are Closed now - the numerator of the Closure Rate.</summary>
    CreatedThenClosed
}

/// <param name="DateFrom">First UAE calendar day (inclusive). Defaults to the last 30 UAE days with <paramref name="DateTo"/>.</param>
/// <param name="DateTo">Last UAE calendar day (inclusive).</param>
/// <param name="Company">A company key or "Unclassified" to narrow every ticket figure, or null / "All".</param>
/// <param name="DepartmentId">Narrows every ticket figure to tickets currently in this department.</param>
public sealed record ManagementDashboardRequestDto(DateOnly? DateFrom = null, DateOnly? DateTo = null, string? Company = null, int? DepartmentId = null);

/// <summary>One company's (or the overall) figures. Every figure is a count of distinct tickets; <see cref="SlaCompliancePercent"/> and <see cref="AverageReviewScore"/> are null when there is nothing to measure.</summary>
public sealed record ManagementCompanyStatsDto(
    string CompanyKey,
    string CompanyName,
    int TotalTickets,
    int OpenTickets,
    int ClosedTickets,
    int SlaBreachedTickets,
    double? SlaCompliancePercent,
    double? AverageReviewScore,
    int ClosedByHumanAgent,
    int ClosedByAiAgent,
    int SlaMet = 0,
    int SlaEvaluated = 0,
    int ReviewedTickets = 0,
    int NotReviewedTickets = 0,
    int CreatedThenClosedTickets = 0)
{
    /// <summary>Of the tickets created in the period, the share that is Closed now; null when none was created.</summary>
    public double? ClosureRatePercent => TotalTickets > 0
        ? Math.Round(CreatedThenClosedTickets * 100d / TotalTickets, 1, MidpointRounding.AwayFromZero) : null;
}

/// <summary>Tickets created in the period by the channel they originally entered on. A null <c>ChannelId</c> means none was recorded.</summary>
public sealed record ManagementSourceCountDto(byte? ChannelId, string Name, int Tickets);

/// <summary>Tickets closed in the period by one kind of closing actor.</summary>
public sealed record ManagementClosedByDto(string ClosedBy, int Tickets);

/// <summary>Tickets closed in the period that this employee actually closed.</summary>
public sealed record ManagementEmployeeClosureDto(Guid EmployeeId, string EmployeeName, int Tickets);

public sealed record ManagementDepartmentOptionDto(int DepartmentId, string Name);

/// <summary>
/// The Management Dashboard. <see cref="Overall"/> is exactly the sum of the three <see cref="Companies"/> (Tiger Properties, Tasleeh, Leasing) and <see cref="Unclassified"/>
/// for every count, so the page reconciles by construction; <see cref="Unclassified"/> holds only tickets of a department with no group - never a Leasing (LCS) ticket.
/// </summary>
public sealed record ManagementDashboardDto(
    DateOnly DateFrom,
    DateOnly DateTo,
    DateTime GeneratedAtUtc,
    bool ReviewsAreTestMode,
    ManagementCompanyStatsDto Overall,
    IReadOnlyList<ManagementCompanyStatsDto> Companies,
    ManagementCompanyStatsDto Unclassified,
    IReadOnlyList<ManagementSourceCountDto>? Sources = null,
    IReadOnlyList<ManagementClosedByDto>? ClosedBy = null,
    IReadOnlyList<ManagementEmployeeClosureDto>? Employees = null,
    IReadOnlyList<ManagementDepartmentOptionDto>? Departments = null);

/// <param name="Company">A company key, "Unclassified", or null/"All" for every company.</param>
/// <param name="Metric">One of <see cref="ManagementMetric"/>.</param>
/// <param name="DateFrom">First UAE calendar day (inclusive).</param>
/// <param name="DateTo">Last UAE calendar day (inclusive).</param>
/// <param name="Page">1-based page.</param>
/// <param name="PageSize">Rows per page (1-200, default 50).</param>
/// <param name="DepartmentId">Only tickets currently in this department.</param>
/// <param name="Source">Only tickets that originally entered on this channel id, or "none" for no recorded channel.</param>
/// <param name="ClosedBy">Only Closed tickets whose closing actor is this <see cref="ClosureActor"/>.</param>
/// <param name="EmployeeId">Only Closed tickets this employee actually closed.</param>
public sealed record ManagementTicketsRequestDto(
    string? Company = null,
    string? Metric = null,
    DateOnly? DateFrom = null,
    DateOnly? DateTo = null,
    int Page = 1,
    int PageSize = 50,
    int? DepartmentId = null,
    string? Source = null,
    string? ClosedBy = null,
    Guid? EmployeeId = null);

public sealed record ManagementTicketRowDto(
    long TicketId,
    string TicketNumber,
    string Company,
    string? DepartmentName,
    string TicketStatus,
    string SlaState,
    byte? PriorityId,
    string RequestSummary,
    DateTime CreatedAtUtc,
    ManagementTicketReviewDto? Review = null,
    string? AssignedAgentName = null,
    string? Source = null,
    DateTime? ClosedAtUtc = null,
    string? ClosedBy = null,
    string? ClosedByDetail = null);

/// <summary>A ticket's current-cycle customer review, shown by the Reviewed and Average Review Score drill-downs.</summary>
public sealed record ManagementTicketReviewDto(
    int Rating,
    string? Comment,
    DateTime SubmittedAtUtc,
    DateTime? RequestedAtUtc,
    int ReopenCycle,
    string? CustomerName);

public sealed record ManagementTicketsDto(
    string Company,
    string Metric,
    DateOnly DateFrom,
    DateOnly DateTo,
    int Page,
    int PageSize,
    int TotalCount,
    IReadOnlyList<ManagementTicketRowDto> Tickets,
    double? AverageReviewScore = null);
