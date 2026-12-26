namespace TigerCS.Application.Modules.Ticketing.Dto;

/// <summary>
/// The Customer Units filters. <c>Status</c> is <c>All</c> (default), <c>Sold</c> or <c>Contract</c>. <c>Phone</c> may be written in any international or local form
/// ("+971 50 123 4567", "00971501234567", "0501234567"); a partial number matches by its digits. <c>Unit</c> is a unit number or a unit code.
/// </summary>
public sealed record CustomerUnitsListRequestDto(int? ProjectId = null, string? Unit = null, string? Phone = null, string? Status = null, int Page = 1, int PageSize = 50);

/// <summary>One customer-unit relationship. <c>Email</c> is the full address the CRM owner snapshot holds for this same CRM customer id (null = CRM sent none). <c>CustomerKey</c> is the existing directory key (<c>crm:{id}</c>) the Customer Details route uses.</summary>
public sealed record CustomerUnitRowDto(
    int CrmCustomerId, string CustomerKey, string CustomerName, string? PhoneNumber, int ProjectId, string ProjectName, int UnitId, string UnitNumber, string UnitCode, string Status, string? Email = null);

/// <summary>
/// How trustworthy the list is. <c>Status</c>: <c>Ready</c>; <c>Stale</c> (older than the freshness limit - rows are shown); <c>SyncFailed</c> (the last refresh failed - the previous
/// complete data is shown); <c>NotConfigured</c> (the CRM owner sync is switched off); <c>NotLoaded</c> (never loaded yet); <c>Unavailable</c> (the local copy could not be read).
/// </summary>
public sealed record CustomerUnitsDataStateDto(string Status, DateTime? LastSuccessUtc, string? Message);

public sealed record CustomerUnitsListResultDto(IReadOnlyList<CustomerUnitRowDto> Items, int TotalCount, int Page, int PageSize, CustomerUnitsDataStateDto Data);

public sealed record CustomerUnitProjectDto(int ProjectId, string Name);

public sealed record CustomerUnitProjectsResultDto(IReadOnlyList<CustomerUnitProjectDto> Projects, CustomerUnitsDataStateDto Data);
