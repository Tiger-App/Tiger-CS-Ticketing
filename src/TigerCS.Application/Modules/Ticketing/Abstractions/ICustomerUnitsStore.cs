namespace TigerCS.Application.Modules.Ticketing.Abstractions;

/// <summary>One customer-unit relationship (one CRM lead) of the Customer Units snapshot, with the CRM status id and the status name exactly as CRM sent them.</summary>
public sealed record CustomerUnitRow(
    int LeadId, int LeadStatus, string StatusName, int CustomerId, string FullName, string Mobile, string PhoneNorm,
    int ProjectId, string ProjectCode, string ProjectName, int UnitId, string UnitNumber, string UnitCode);

/// <summary>The Customer Units filters, already normalised. <c>LeadStatus</c> null = every status.</summary>
public sealed record CustomerUnitQuery(int? ProjectId, string? Unit, string? PhoneE164, string? PhoneDigits, int? LeadStatus, int Page, int PageSize);

public sealed record CustomerUnitPage(IReadOnlyList<CustomerUnitRow> Rows, int TotalCount);
public sealed record CustomerUnitStatus(int LeadStatus, string Name);
public sealed record CustomerUnitProject(int ProjectId, string Name);

public sealed record CustomerUnitsState(bool Loaded, DateTime? LastSuccessUtc, DateTime? LastAttemptUtc, string? LastAttemptStatus, string? LastError, int RowCount, string? Note);

/// <summary>
/// The Customer Units snapshot: CRM customer-unit relationships of EVERY lead status, stored apart from the Collections CRM owner snapshot (which keeps its Sold / Contract rule untouched).
/// A complete run is stored and published atomically; a failed or empty load keeps the previous run. Reads are one set-based query; nothing calls CRM per customer.
/// </summary>
public interface ICustomerUnitsStore
{
    Task ReplaceAsync(IReadOnlyList<CustomerUnitRow> rows, string? note, CancellationToken cancellationToken);
    Task RecordFailureAsync(string message, CancellationToken cancellationToken);
    Task<CustomerUnitsState> GetStateAsync(CancellationToken cancellationToken);
    Task<CustomerUnitPage> ListAsync(CustomerUnitQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<CustomerUnitProject>> ListProjectsAsync(CancellationToken cancellationToken);
    /// <summary>The distinct CRM statuses present in the snapshot (id and name), for the Status dropdown.</summary>
    Task<IReadOnlyList<CustomerUnitStatus>> ListStatusesAsync(CancellationToken cancellationToken);
    /// <summary>Every relationship of ONE CRM customer (the profile of a customer with no ticket).</summary>
    Task<IReadOnlyList<CustomerUnitRow>> GetCustomerUnitsAsync(int crmCustomerId, CancellationToken cancellationToken);
}
