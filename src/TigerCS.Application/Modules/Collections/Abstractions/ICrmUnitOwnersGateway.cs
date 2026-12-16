using TigerCS.Domain.Modules.Collections;

namespace TigerCS.Application.Modules.Collections.Abstractions;

/// <summary>One CRM sale relation as the bulk owner feed returns it (<c>GET /TicketingSystem/GetUnitOwners</c>).</summary>
public sealed record CrmUnitOwnerDto(
    int LeadId, int LeadStatus, string? LeadStatusName, int CustomerType, int CustomerId,
    string? FullNameEnglish, string? FullNameArabic, string? MobileNumber, string? Email,
    int UnitId, string? UnitNumber, int ProjectId, string? ProjectCode, string? ProjectName);

public enum CrmUnitOwnersOutcome { Success, Unauthorized, InvalidResponse, Unavailable, NotConfigured }

/// <summary>One page of the CRM owner feed.</summary>
/// <param name="Outcome">How the read ended.</param>
/// <param name="Owners">The relations on this page.</param>
/// <param name="Total">CRM's total, when sent.</param>
/// <param name="Message">CRM's or the gateway's message.</param>
/// <param name="AllStatusesAcknowledged">Only for an all-statuses read: whether CRM echoed <c>includeAllStatuses: true</c>. A CRM that has not been upgraded ignores the parameter and keeps sending Sold / Contract only, so an unacknowledged page must never be taken for the full feed.</param>
public sealed record CrmUnitOwnersPage(CrmUnitOwnersOutcome Outcome, IReadOnlyList<CrmUnitOwnerDto> Owners, int? Total = null, string? Message = null, bool AllStatusesAcknowledged = false);

/// <summary>Bulk, paged read of every unit's CRM sale relations (Sold / Contract leads). Read-only; one request per page, never one per unit.</summary>
public interface ICrmUnitOwnersGateway
{
    Task<CrmUnitOwnersPage> GetPageAsync(int page, int pageSize, CancellationToken cancellationToken);

    /// <summary>
    /// The same feed with <c>includeAllStatuses=true</c>: every lead status with its CRM status id and name, for the Customer Units snapshot only. Collections never calls this.
    /// A gateway that cannot do it answers <c>InvalidResponse</c> rather than silently returning the Sold / Contract feed.
    /// </summary>
    Task<CrmUnitOwnersPage> GetAllStatusesPageAsync(int page, int pageSize, CancellationToken cancellationToken) =>
        Task.FromResult(new CrmUnitOwnersPage(CrmUnitOwnersOutcome.InvalidResponse, [], Message: "This CRM gateway does not support includeAllStatuses."));
}

/// <summary>One stored owner row: the unit key it links to, the CRM identifiers and the contact values (phone / e-mail normalised, empty = missing or invalid).</summary>
public sealed record CrmOwnerRow(
    string UnitKey, string ProjectCode, string UnitNumber, int LeadId, int LeadStatus, int CustomerId, int UnitId, int ProjectId,
    string FullName, string Mobile, string Email, string PhoneNorm, string EmailNorm, string ProjectName = "");

/// <summary><c>UnlinkedRows</c>: owners tied to no company (nothing in PACT holds their unit); <c>AmbiguousRows</c>: owners whose unit key is held by both companies (not tied to either).</summary>
public sealed record CrmOwnerState(bool Loaded, DateTime? LastSuccessUtc, DateTime? LastAttemptUtc, string? LastAttemptStatus, string? LastError, int RowCount, int UnlinkedRows, int AmbiguousRows = 0, string? Note = null);

/// <summary>The CRM side of one unit, aggregated: how many distinct customers hold an eligible sale and, when exactly one, its contact.</summary>
public sealed record CrmUnitLink(CrmLinkStatus Status, int Customers, int CustomerId, int CrmUnitId, int LeadId, SourceContact Contact);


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
}
