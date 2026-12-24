using TigerCS.Application.Modules.Collections.Abstractions;

namespace TigerCS.Tests.CustomerUnits;

/// <summary>
/// In-memory CRM owner snapshot for the Customer Units tests. It keeps the rows the real refresh service hands it (so eligibility is proven through the real rule) and answers the
/// three Customer Units reads with the same shape as the SQL: current run only, Sold / Contract only, one row per (customer, unit), Sold over Contract, filters combined with AND,
/// ordered by project id (descending) / unit code / name, one page at a time.
/// </summary>
public sealed class FakeCustomerUnitStore : ICollectionsCrmOwnerStore
{
    public List<CrmOwnerRow> Rows { get; private set; } = [];
    public DateTime? LastSuccessUtc { get; set; } = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
    public bool LastAttemptFailed { get; set; }
    public bool ThrowOnList { get; set; }
    public bool ThrowOnState { get; set; }
    public int ListReads { get; private set; }
    public int ProfileReads { get; private set; }

    public Task<int> ReplaceAsync(IReadOnlyList<CrmOwnerRow> rows, CancellationToken cancellationToken, string? note = null) { Rows = [.. rows]; return Task.FromResult(rows.Count); }
    public Task RecordFailureAsync(string message, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<CrmOwnerState> GetStateAsync(CancellationToken cancellationToken)
    {
        if (ThrowOnState) throw new InvalidOperationException("store down");
        return Task.FromResult(new CrmOwnerState(Rows.Count > 0, Rows.Count > 0 ? LastSuccessUtc : null, null, LastAttemptFailed ? "Failed" : "Succeeded", null, Rows.Count, 0));
    }
    public Task<IReadOnlyDictionary<(int CompanyId, string UnitKey), CrmUnitLink>> GetLinksAsync(IReadOnlyList<(int CompanyId, string UnitKey)> units, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    private IEnumerable<CrmCustomerUnitRow> Grouped(Func<CrmOwnerRow, bool> where) =>
        Rows.Where(r => r.LeadStatus is 8 or 9).Where(where)
            .GroupBy(r => (r.CustomerId, r.UnitId))
            .Select(g => new CrmCustomerUnitRow(
                g.Key.CustomerId, g.Max(r => r.FullName)!, g.Max(r => r.Mobile)!, g.Max(r => r.PhoneNorm)!, g.Max(r => r.ProjectId), g.Max(r => r.ProjectCode)!, g.Max(r => r.ProjectName)!,
                g.Key.UnitId, g.Max(r => r.UnitNumber)!, g.Max(r => r.UnitKey)!, g.Min(r => r.LeadStatus), g.Max(r => r.Email)!, g.Max(r => r.FullNameArabic)!));

    public Task<CrmCustomerUnitPage> ListCustomerUnitsAsync(CrmCustomerUnitQuery q, CancellationToken cancellationToken)
    {
        ListReads++;
        if (ThrowOnList) throw new InvalidOperationException("store down");
        // Same semantics as CustomerUnitsSqlFilter: the unit term is CONTAINED (case-insensitively) in the unit number OR the unit code; the phone digits are CONTAINED in the normalised phone's digits.
        var rows = Grouped(r =>
                (q.ProjectId is null || r.ProjectId == q.ProjectId)
                && (q.Unit is null || r.UnitNumber.Contains(q.Unit, StringComparison.OrdinalIgnoreCase) || r.UnitKey.Contains(q.Unit, StringComparison.OrdinalIgnoreCase))
                && (q.PhoneDigits is null || r.PhoneNorm.Replace("+", "").Contains(q.PhoneDigits, StringComparison.Ordinal)))
            .Where(r => q.LeadStatus is null || r.LeadStatus == q.LeadStatus)
            .OrderByDescending(r => r.ProjectId).ThenBy(r => r.UnitKey, StringComparer.Ordinal).ThenBy(r => r.FullName, StringComparer.Ordinal).ThenBy(r => r.CustomerId)
            .ToList();
        return Task.FromResult(new CrmCustomerUnitPage(rows.Skip((q.Page - 1) * q.PageSize).Take(q.PageSize).ToList(), rows.Count));
    }

    public Task<IReadOnlyList<CrmUnitProject>> ListUnitProjectsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CrmUnitProject>>(Grouped(_ => true).GroupBy(r => r.ProjectId).Select(g => new CrmUnitProject(g.Key, g.First().ProjectName)).OrderBy(p => p.Name).ToList());

    public Task<IReadOnlyList<CrmCustomerUnitRow>> GetCustomerUnitsAsync(int crmCustomerId, CancellationToken cancellationToken)
    {
        ProfileReads++;
        return Task.FromResult<IReadOnlyList<CrmCustomerUnitRow>>(Grouped(r => r.CustomerId == crmCustomerId).ToList());
    }
}
