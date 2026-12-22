namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>Why a figure is (not) a number. Only <see cref="Reported"/> carries a value, so an unknown figure can never be read as zero.</summary>
public static class MetricStates
{
    public const string Reported = "Reported";
    /// <summary>No verified definition for this message-level figure is configured.</summary>
    public const string NotVerified = "NotVerified";
    /// <summary>Genesys returned no such figure for this channel.</summary>
    public const string NotReported = "NotReported";
    public const string NotActivated = "NotActivated";
    public const string PermissionDenied = "PermissionDenied";
    public const string Unavailable = "Unavailable";
    public const string FilteredOut = "FilteredOut";
    public const string NotApplicable = "NotApplicable";

    public static string Label(string state) => state switch
    {
        NotVerified => "Not verified",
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

public sealed record CampaignRowDto(
    int CampaignId, string GenesysCampaignId, int? CompanyId, string Company, string? Emirate, string? Department, string CampaignName, string Channel,
    string? Status, bool MissingFromGenesys, MetricCellDto Attempted, MetricCellDto Connected, MetricCellDto Sent, MetricCellDto Failed, MetricCellDto Delivered);

/// <summary>Totals are per channel: a connected call, a connected e-mail and a sent message are different things and are never added together.</summary>
public sealed record ChannelTotalDto(string Channel, int Campaigns, MetricCellDto Attempted, MetricCellDto Connected, MetricCellDto Sent,
    MetricCellDto Failed, MetricCellDto Delivered);

public sealed record CampaignSummaryDto(MetricCellDto EmailOutboundConnected, MetricCellDto VoiceCallAttempts, MetricCellDto WhatsAppSent, int TotalCampaigns);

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

/// <summary>Assigns one company to several campaigns. Each campaign keeps its emirate and department.</summary>
public sealed record BulkCampaignCompanyDto(IReadOnlyList<int>? CampaignIds, int CompanyId);

public sealed record SaveCampaignCompanyDto(string Name, bool IsActive = true);

public sealed record CompanyAccessChangeDto(Guid EmployeeId, int CompanyId);
