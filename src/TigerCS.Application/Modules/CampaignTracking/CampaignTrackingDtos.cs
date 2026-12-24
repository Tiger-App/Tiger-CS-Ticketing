namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>Why a figure is (not) a number. Only <see cref="Reported"/> carries a value, so an unknown figure can never be read as zero.</summary>
public static class MetricStates
{
    public const string Reported = "Reported";
    /// <summary>There were attempts, but no conversation or nothing recorded on one says how they ended.</summary>
    public const string NotDetermined = "NotDetermined";
    /// <summary>Genesys returned no such figure for this channel.</summary>
    public const string NotReported = "NotReported";
    public const string NotActivated = "NotActivated";
    public const string PermissionDenied = "PermissionDenied";
    public const string Unavailable = "Unavailable";
    public const string FilteredOut = "FilteredOut";
    public const string NotApplicable = "NotApplicable";

    public static string Label(string state) => state switch
    {
        NotDetermined => "Not determined",
        NotReported => "Not reported",
        NotActivated => "Not Activated",
        PermissionDenied => "No permission",
        Unavailable => "Unavailable",
        FilteredOut => "Filtered out",
        NotApplicable => "N/A",
        _ => state
    };
}

public sealed record MetricCellDto(long? Value, string State)
{
    public static MetricCellDto Of(long value) => new(value, MetricStates.Reported);
    public static MetricCellDto Missing(string state) => new(null, state);
}

/// <summary>
/// <c>CompanyId</c> is a company id, 0 for Unassigned, or null for every company. <c>Channel</c> is All, Email, Voice or WhatsApp.
/// <c>SnapshotId</c> asks for exactly the Genesys figures of an earlier answer (the Excel export does).
/// </summary>
public sealed record CampaignTrackingRequestDto(
    DateOnly? From = null, DateOnly? To = null, int? CompanyId = null, string? Emirate = null, int? DepartmentId = null,
    int? CampaignId = null, string? Channel = null, bool Refresh = false, Guid? SnapshotId = null);

/// <summary>
/// A campaign's outcomes. <c>Total</c>, <c>Success</c> and <c>Failed</c> come from its conversations; <c>SuccessRate</c> is Success / Total in percent.
/// <c>Unclassified</c> counts attempts still pending or with no recognised outcome: they are in Total but in neither Success nor Failed.
/// </summary>
public sealed record OutcomeSummaryDto(MetricCellDto Total, MetricCellDto Success, MetricCellDto Failed, decimal? SuccessRate, int Unclassified,
    int Pending = 0, int Delivered = 0)
{
    /// <summary>Finished attempts with no recognised outcome (not the ones still in progress).</summary>
    public int Unknown => Unclassified - Pending;
}

/// <summary><c>Breakdown</c> is null when the conversations could not be read. <c>Attempted</c> and <c>Connected</c> are Genesys's own campaign metrics.</summary>
public sealed record CampaignRowDto(
    int CampaignId, string GenesysCampaignId, int? CompanyId, string Company, string? Emirate, string? Department, string CampaignName, string Channel,
    string? Status, bool MissingFromGenesys, OutcomeSummaryDto Outcome, CampaignOutcomeCounts? Breakdown, MetricCellDto Attempted, MetricCellDto Connected,
    DateTime? LastSentUtc = null, IReadOnlyList<CampaignExecutionDto>? Executions = null);

/// <summary>One UAE day on which a campaign had conversations. <c>FirstUtc</c> and <c>LastUtc</c> are conversation start times Genesys recorded.</summary>
public sealed record CampaignExecutionDto(DateOnly Date, DateTime FirstUtc, DateTime LastUtc, int Attempts, int Success, int Failed, int Unclassified);

public sealed record CampaignConversationDto(
    string ConversationId, DateTime StartUtc, string? CustomerName, string? Phone, string? Email, string Outcome, string? WrapUpCode,
    string? CallAnalysis, string? DeliveryStatus, string? Error, int? DurationSeconds, string Reason = "", string? Analyzer = null,
    int? SipCode = null, CampaignUnitDto? Unit = null);

/// <summary>
/// The project and unit of one record. <c>UnitCode</c> is set only when one unit is verified; when a customer holds several,
/// they are in <c>RelatedUnits</c> and none is chosen. <c>Source</c> says where it came from, <c>Note</c> why it is missing.
/// </summary>
public sealed record CampaignUnitDto(
    string? Project, string? UnitCode, string? Source, string? Note = null, IReadOnlyList<CampaignRelatedUnitDto>? RelatedUnits = null);

public sealed record CampaignRelatedUnitDto(string Project, string UnitCode);

/// <summary>How many of the campaign's records (after the search) have one outcome; <c>Filter</c> lists them.</summary>
public sealed record CampaignOutcomeTotalDto(string Filter, int Count);

/// <summary>How many of the listed records carry one combination of recorded values.</summary>
public sealed record CampaignReasonDto(string Outcome, string? WrapUpCode, string? CallAnalysis, string? DeliveryStatus, int Count);

/// <summary>
/// The records behind one number of the report. <c>Available</c> is false when the conversations could not be read: the list is then empty
/// because it is unknown, not because there are none. <c>ContactNote</c> says why names are missing, when they are.
/// </summary>
public sealed record CampaignConversationsDto(
    int CampaignId, string CampaignName, string Company, string Channel, string Filter, DateOnly From, DateOnly To, Guid SnapshotId,
    DateTime FetchedAtUtc, bool Available, string? ContactNote, int Total, int Page, int PageSize,
    IReadOnlyList<CampaignReasonDto> Reasons, IReadOnlyList<CampaignConversationDto> Records, IReadOnlyList<CampaignOutcomeTotalDto>? Counts = null,
    string? Search = null, string? Emirate = null, string? Department = null, string? UnitDataNote = null);

/// <summary>Totals are per channel: a person answering a call and a sent message are different things and are never added together.</summary>
public sealed record ChannelTotalDto(string Channel, int Campaigns, OutcomeSummaryDto Outcome);

public sealed record CampaignSummaryDto(OutcomeSummaryDto Voice, OutcomeSummaryDto Email, OutcomeSummaryDto WhatsApp, int TotalCampaigns,
    MetricCellDto? TotalAttempts = null);

public sealed record CampaignSourceStatusDto(string Source, string Status, string? Detail);

public sealed record CampaignOptionDto(int Id, string Name);

public sealed record CampaignFilterOptionsDto(
    IReadOnlyList<CampaignOptionDto> Companies, bool CanSeeUnassigned, IReadOnlyList<string> Emirates,
    IReadOnlyList<CampaignOptionDto> Departments, IReadOnlyList<CampaignOptionDto> Campaigns);

public sealed record CampaignTrackingReportDto(
    DateOnly From, DateOnly To, DateTime FromUtc, DateTime ToUtc, Guid SnapshotId, DateTime FetchedAtUtc, bool IntegrationEnabled,
    IReadOnlyList<CampaignSourceStatusDto> Sources, CampaignSummaryDto Summary, IReadOnlyList<CampaignRowDto> Rows,
    IReadOnlyList<ChannelTotalDto> Totals, CampaignFilterOptionsDto Options, bool NoCompanyAccess);

public sealed record CampaignMappingRowDto(
    int CampaignId, string GenesysCampaignId, string CampaignName, string Channel, string? DivisionName, string? Status, bool MissingFromGenesys,
    int? CompanyId, string? Emirate, int? DepartmentId, DateTime? MappedAtUtc);

public sealed record CampaignCompanyDto(int CompanyId, string Name, bool IsActive, bool IsGroupCompany);

public sealed record CompanyAccessDto(Guid EmployeeId, string EmployeeName, int CompanyId, string CompanyName);

public sealed record EmployeeOptionDto(Guid EmployeeId, string Name);

public sealed record CampaignMappingPageDto(
    IReadOnlyList<CampaignMappingRowDto> Campaigns, IReadOnlyList<CampaignCompanyDto> Companies, IReadOnlyList<CampaignOptionDto> Departments,
    IReadOnlyList<string> Emirates, IReadOnlyList<CampaignSourceStatusDto> Sources);

public sealed record CompanyAccessPageDto(
    IReadOnlyList<CompanyAccessDto> Grants, IReadOnlyList<CampaignCompanyDto> Companies, IReadOnlyList<EmployeeOptionDto> Employees);

public sealed record UpdateCampaignMappingDto(int? CompanyId, string? Emirate, int? DepartmentId);

/// <summary>Assigns one company to several campaigns. Each campaign keeps its emirate and department unless one is given.</summary>
public sealed record BulkCampaignCompanyDto(IReadOnlyList<int>? CampaignIds, int CompanyId, string? Emirate = null, int? DepartmentId = null);

public sealed record SaveCampaignCompanyDto(string Name, bool IsActive = true);

public sealed record CompanyAccessChangeDto(Guid EmployeeId, int CompanyId);
