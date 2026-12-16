namespace TigerCS.Application.Modules.Ticketing.Dto;

/// <summary>
/// The Customer Units filters. <c>LeadStatus</c> is a CRM status id from <c>GET api/customer-units/statuses</c>; null = All Statuses. <c>Phone</c> may be written in any international or local
/// form ("+971 50 123 4567", "00971501234567", "0501234567"); a partial number matches by its digits. <c>Unit</c> is a unit number or a unit code.
/// </summary>
public sealed record CustomerUnitsListRequestDto(int? ProjectId = null, string? Unit = null, string? Phone = null, int? LeadStatus = null, int Page = 1, int PageSize = 50);

/// <summary>One customer-unit relationship (one CRM lead). <c>Status</c> is CRM's own status name, <c>LeadStatus</c> its id. <c>CustomerKey</c> is the existing directory key (<c>crm:{id}</c>).</summary>
public sealed record CustomerUnitRowDto(
    int CrmCustomerId, string CustomerKey, string CustomerName, string? PhoneNumber, int ProjectId, string ProjectName, int UnitId, string UnitNumber, string? UnitCode,
    int LeadId, int LeadStatus, string Status);

/// <summary>
/// How trustworthy the list is. <c>Status</c>: <c>Ready</c>; <c>Stale</c> (older than the freshness limit - rows are shown); <c>SyncFailed</c> (the last refresh failed - the previous complete data is shown);
/// <c>NotConfigured</c> (the Customer Units synchronisation is switched off); <c>NotLoaded</c> (never loaded yet); <c>Unavailable</c> (the local copy could not be read).
/// </summary>
public sealed record CustomerUnitsDataStateDto(string Status, DateTime? LastSuccessUtc, string? Message);

public sealed record CustomerUnitsListResultDto(IReadOnlyList<CustomerUnitRowDto> Items, int TotalCount, int Page, int PageSize, CustomerUnitsDataStateDto Data);

public sealed record CustomerUnitProjectDto(int ProjectId, string Name);
public sealed record CustomerUnitProjectsResultDto(IReadOnlyList<CustomerUnitProjectDto> Projects, CustomerUnitsDataStateDto Data);

public sealed record CustomerUnitStatusDto(int LeadStatus, string Name);
public sealed record CustomerUnitStatusesResultDto(IReadOnlyList<CustomerUnitStatusDto> Statuses, CustomerUnitsDataStateDto Data);
