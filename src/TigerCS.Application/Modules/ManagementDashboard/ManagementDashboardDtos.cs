using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Application.Modules.ManagementDashboard;

/// <summary>
/// Who may use the Management Dashboard. Management, CS Manager and System Administrator by role, each with the navigation item;
/// General Manager and Chairman/CEO only with an explicit grant of <c>ManagementDashboard.View</c>; nobody else, grant or not.
/// </summary>
public static class ManagementDashboardAccess
{
    /// <summary>The roles that see the navigation item.</summary>
    public static readonly IReadOnlyList<string> NavigationRoles = [Roles.Management, Roles.CsManager, Roles.SystemAdministrator];

    /// <summary>The roles that need an explicit grant.</summary>
    public static readonly IReadOnlyList<string> GrantableRoles = [Roles.GeneralManager, Roles.ChairmanCeo];

    /// <param name="roles">The caller's roles.</param>
    /// <param name="permissionEffect">The caller's own override of <c>ManagementDashboard.View</c>, or null.</param>
    public static bool IsAllowed(IEnumerable<string>? roles, PermissionEffect? permissionEffect = null)
    {
        var held = roles?.ToHashSet(StringComparer.Ordinal) ?? [];
        if (held.Contains(Roles.SystemAdministrator)) { return true; }
        if (permissionEffect == PermissionEffect.Deny) { return false; }
        return NavigationRoles.Any(held.Contains) || (permissionEffect == PermissionEffect.Grant && GrantableRoles.Any(held.Contains));
    }
}

/// <summary>Request-scoped: set by the API's authorization handler when the caller was let in by an explicit grant, so the application service agrees.</summary>
public sealed class ManagementDashboardGrant
{
    public bool Granted { get; set; }
}

/// <summary>The keys used on the wire and in URLs besides the configured companies' own (<see cref="ManagementStructure.KeyOf"/>).</summary>
public static class ManagementCompanyKeys
{
    /// <summary>No company filter.</summary>
    public const string All = "All";

    /// <summary>Tickets no company can be determined for.</summary>
    public const string Unclassified = "Unclassified";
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
    CreatedThenClosed,

    /// <summary>Closed in the range by neither a person nor the AI Agent (automation, or no verifiable closer).</summary>
    ClosedByOther,

    /// <summary>Tickets Resolved and not yet Closed, any age: neither in the Open backlog nor Closed.</summary>
    AwaitingClosure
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
    int CreatedThenClosedTickets = 0,
    string? Location = null,
    IReadOnlyList<ManagementCompanyStatsDto>? Departments = null,
    int AwaitingClosureTickets = 0,
    int CreatedStillOpenTickets = 0,
    int CreatedAwaitingClosureTickets = 0)
{
    /// <summary>"Other / System": the closures credited to neither a person nor the AI Agent, so Human + AI + Other = Closed.</summary>
    public int ClosedByOther => ClosedTickets - ClosedByHumanAgent - ClosedByAiAgent;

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

/// <param name="DepartmentId">The department.</param>
/// <param name="Name">Its name.</param>
/// <param name="CompanyKeys">The companies it can be reported under ("Unclassified" included when a ticket there may have no company).</param>
public sealed record ManagementDepartmentOptionDto(int DepartmentId, string Name, IReadOnlyList<string>? CompanyKeys = null);

/// <summary>A configured company. <c>Location</c> is its Leasing Location, where it has one.</summary>
public sealed record ManagementCompanyOptionDto(int CompanyId, string Key, string Name, string? Location = null);

/// <summary>The company and department filter options.</summary>
public sealed record ManagementStructureDto(
    IReadOnlyList<ManagementCompanyOptionDto> Companies, IReadOnlyList<ManagementDepartmentOptionDto> Departments);

/// <summary>
/// The Management Dashboard. <see cref="Overall"/> is exactly the sum of the <see cref="Companies"/> and <see cref="Unclassified"/> for every count, and each
/// company is the sum of its departments. <c>UnclassifiedNeedingCompany</c> counts the unclassified tickets received in the period that sit in a shared
/// department with no matching company recorded.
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
    IReadOnlyList<ManagementDepartmentOptionDto>? Departments = null,
    IReadOnlyList<ManagementCompanyOptionDto>? CompanyOptions = null,
    int UnclassifiedNeedingCompany = 0);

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
    string? ClosedByDetail = null,
    string? CompanyName = null);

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
    double? AverageReviewScore = null,
    string? CompanyName = null);
