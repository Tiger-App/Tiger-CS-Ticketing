using TigerCS.Domain.Modules.Collections;

namespace TigerCS.Application.Modules.Collections.Abstractions;

/// <summary>One CRM sale relation as the bulk owner feed returns it (<c>GET /TicketingSystem/GetUnitOwners</c>).</summary>
public sealed record CrmUnitOwnerDto(
    int LeadId, int LeadStatus, string? LeadStatusName, int CustomerType, int CustomerId,
    string? FullNameEnglish, string? FullNameArabic, string? MobileNumber, string? Email,
    int UnitId, string? UnitNumber, int ProjectId, string? ProjectCode, string? ProjectName);

public enum CrmUnitOwnersOutcome { Success, Unauthorized, InvalidResponse, Unavailable, NotConfigured }

public sealed record CrmUnitOwnersPage(CrmUnitOwnersOutcome Outcome, IReadOnlyList<CrmUnitOwnerDto> Owners, int? Total = null, string? Message = null);

/// <summary>Bulk, paged read of every unit's CRM sale relations (Sold / Contract leads). Read-only; one request per page, never one per unit.</summary>
public interface ICrmUnitOwnersGateway
{
    Task<CrmUnitOwnersPage> GetPageAsync(int page, int pageSize, CancellationToken cancellationToken);
}

/// <summary>One stored owner row: the unit key it links to, the CRM identifiers and the contact values (phone / e-mail normalised, empty = missing or invalid).</summary>
public sealed record CrmOwnerRow(
    string UnitKey, string ProjectCode, string UnitNumber, int LeadId, int LeadStatus, int CustomerId, int UnitId, int ProjectId,
    string FullName, string Mobile, string Email, string PhoneNorm, string EmailNorm, string ProjectName = "", string FullNameArabic = "");

/// <summary><c>UnlinkedRows</c>: owners tied to no company (nothing in PACT holds their unit); <c>AmbiguousRows</c>: owners whose unit key is held by both companies (not tied to either).</summary>
public sealed record CrmOwnerState(bool Loaded, DateTime? LastSuccessUtc, DateTime? LastAttemptUtc, string? LastAttemptStatus, string? LastError, int RowCount, int UnlinkedRows, int AmbiguousRows = 0, string? Note = null);

/// <summary>The CRM side of one unit, aggregated: how many distinct customers hold an eligible sale and, when exactly one, its contact.</summary>
public sealed record CrmUnitLink(CrmLinkStatus Status, int Customers, int CustomerId, int CrmUnitId, int LeadId, SourceContact Contact);


/// <summary>The Customer Units page's read of the CRM owner snapshot: filters are already normalised (<c>Unit</c> is a trimmed contains-term, <c>PhoneDigits</c> the digits to find inside the normalised phone). <c>LeadStatus</c> 8 = Sold, 9 = Contract, null = both.</summary>
public sealed record CrmCustomerUnitQuery(int? ProjectId, string? Unit, string? PhoneDigits, int? LeadStatus, int Page, int PageSize);

/// <summary>
/// One customer-unit relationship of the current CRM run (one row per customer and unit; Sold wins over Contract when a customer holds both leads of the unit).
/// <c>Email</c> and <c>FullNameArabic</c> are the values GetUnitOwners sent (empty = CRM sent none / a server not yet on V016); they are read for the single-customer profile only.
/// </summary>
public sealed record CrmCustomerUnitRow(
    int CustomerId, string FullName, string Mobile, string PhoneNorm, int ProjectId, string ProjectCode, string ProjectName, int UnitId, string UnitNumber, string UnitKey, int LeadStatus,
    string Email = "", string FullNameArabic = "");

public sealed record CrmCustomerUnitPage(IReadOnlyList<CrmCustomerUnitRow> Rows, int TotalCount);

public sealed record CrmUnitProject(int ProjectId, string Name);

/// <summary>One unit of one CRM customer, with the normalised contact values it was found by.</summary>
public sealed record CrmContactUnit(
    string PhoneNorm, string EmailNorm, int CustomerId, int UnitId, string ProjectCode, string ProjectName, string UnitNumber);

/// <summary>Stores the bulk CRM owner feed and answers bulk link reads (one set-based query for any number of units).</summary>
public interface ICollectionsCrmOwnerStore
{
    /// <summary>Stores a complete new run and publishes it atomically; the previous run is kept until then. Returns the number of rows that could be tied to one company.</summary>
    Task<int> ReplaceAsync(IReadOnlyList<CrmOwnerRow> rows, CancellationToken cancellationToken, string? note = null);
    Task RecordFailureAsync(string message, CancellationToken cancellationToken);
    /// <summary>Ties the CRM owners that are still without a company to the one company whose PACT snapshot holds their exact unit (run after every receivables refresh). Returns (resolved, ambiguous).</summary>
    Task<(int Resolved, int Ambiguous)> ResolveCompaniesAsync(CancellationToken cancellationToken) => Task.FromResult((0, 0));
    Task<CrmOwnerState> GetStateAsync(CancellationToken cancellationToken);
    /// <summary>The CRM link of each (company, unit key); a unit CRM does not hold is absent from the result. <c>Unavailable</c> is never returned here: callers use <see cref="GetStateAsync"/>.</summary>
    Task<IReadOnlyDictionary<(int CompanyId, string UnitKey), CrmUnitLink>> GetLinksAsync(IReadOnlyList<(int CompanyId, string UnitKey)> units, CancellationToken cancellationToken);

    /// <summary>One page of the current run's customer-unit relationships for the Customer Units page. Read-only, one set-based query; never a CRM call.</summary>
    Task<CrmCustomerUnitPage> ListCustomerUnitsAsync(CrmCustomerUnitQuery query, CancellationToken cancellationToken) => Task.FromResult(new CrmCustomerUnitPage([], 0));
    /// <summary>The projects that hold at least one eligible customer-unit relationship (the page's Project dropdown).</summary>
    Task<IReadOnlyList<CrmUnitProject>> ListUnitProjectsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CrmUnitProject>>([]);
    /// <summary>Every unit of ONE CRM customer in the current run (the profile of a customer with no ticket).</summary>
    Task<IReadOnlyList<CrmCustomerUnitRow>> GetCustomerUnitsAsync(int crmCustomerId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CrmCustomerUnitRow>>([]);
    /// <summary>Every unit of every customer in the current run whose normalised phone or e-mail is exactly one of these.</summary>
    Task<IReadOnlyList<CrmContactUnit>> FindUnitsByContactAsync(IReadOnlyList<string> phones, IReadOnlyList<string> emails, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CrmContactUnit>>([]);
}
