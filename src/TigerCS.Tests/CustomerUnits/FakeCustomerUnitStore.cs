using TigerCS.Application.Modules.Ticketing.Abstractions;

namespace TigerCS.Tests.CustomerUnits;

/// <summary>
/// In-memory Customer Units snapshot. It keeps the rows the REAL refresh service hands it and answers the reads with the same shape as the SQL: current run only, filters combined with AND,
/// ordered by project / unit code / name, one page at a time. (The SQL itself is exercised on a real SQL Server only; see docs/Customer-Units.md.)
/// </summary>
public sealed class FakeCustomerUnitStore : ICustomerUnitsStore
{
    public List<CustomerUnitRow> Rows { get; private set; } = [];
    public string? Note { get; private set; }
    public string? Failure { get; private set; }
    public DateTime? LastSuccessUtc { get; set; } = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
    public bool LastAttemptFailed { get; set; }
    public bool ThrowOnList { get; set; }
    public bool ThrowOnState { get; set; }
    public int ListReads { get; private set; }
    public int ProfileReads { get; private set; }

    public Task ReplaceAsync(IReadOnlyList<CustomerUnitRow> rows, string? note, CancellationToken cancellationToken) { Rows = [.. rows]; Note = note; Failure = null; return Task.CompletedTask; }
    public Task RecordFailureAsync(string message, CancellationToken cancellationToken) { Failure = message; return Task.CompletedTask; }
    public Task<CustomerUnitsState> GetStateAsync(CancellationToken cancellationToken)
    {
        if (ThrowOnState) throw new InvalidOperationException("store down");
        return Task.FromResult(new CustomerUnitsState(Rows.Count > 0, Rows.Count > 0 ? LastSuccessUtc : null, null, LastAttemptFailed || Failure is not null ? "Failed" : "Succeeded", Failure, Rows.Count, Note));
    }

    public Task<CustomerUnitPage> ListAsync(CustomerUnitQuery q, CancellationToken cancellationToken)
    {
        ListReads++;
        if (ThrowOnList) throw new InvalidOperationException("store down");
        var unitKey = q.Unit is null ? null : TigerCS.Domain.Modules.Collections.CollectionsUnitKey.Normalize(q.Unit);
        var rows = Rows
            .Where(r => (q.ProjectId is null || r.ProjectId == q.ProjectId)
                && (q.LeadStatus is null || r.LeadStatus == q.LeadStatus)
                && (q.Unit is null || string.Equals(r.UnitNumber, q.Unit, StringComparison.OrdinalIgnoreCase) || (r.UnitCode.Length > 0 && r.UnitCode == unitKey))
                && (q.PhoneE164 is null || r.PhoneNorm == q.PhoneE164)
                && (q.PhoneDigits is null || r.PhoneNorm.Replace("+", "").Contains(q.PhoneDigits)))
            .OrderBy(r => r.ProjectName, StringComparer.Ordinal).ThenBy(r => r.UnitCode, StringComparer.Ordinal).ThenBy(r => r.UnitNumber, StringComparer.Ordinal)
            .ThenBy(r => r.FullName, StringComparer.Ordinal).ThenBy(r => r.CustomerId).ThenBy(r => r.LeadId).ToList();
        return Task.FromResult(new CustomerUnitPage(rows.Skip((q.Page - 1) * q.PageSize).Take(q.PageSize).ToList(), rows.Count));
    }

    public Task<IReadOnlyList<CustomerUnitProject>> ListProjectsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CustomerUnitProject>>(Rows.GroupBy(r => r.ProjectId).Select(g => new CustomerUnitProject(g.Key, g.First().ProjectName.Length > 0 ? g.First().ProjectName : g.First().ProjectCode)).OrderBy(p => p.Name).ToList());

    public Task<IReadOnlyList<CustomerUnitStatus>> ListStatusesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CustomerUnitStatus>>(Rows.GroupBy(r => r.LeadStatus).Select(g => new CustomerUnitStatus(g.Key, g.Max(r => r.StatusName)!)).OrderBy(s => s.LeadStatus).ToList());

    public Task<IReadOnlyList<CustomerUnitRow>> GetCustomerUnitsAsync(int crmCustomerId, CancellationToken cancellationToken)
    {
        ProfileReads++;
        return Task.FromResult<IReadOnlyList<CustomerUnitRow>>(Rows.Where(r => r.CustomerId == crmCustomerId).ToList());
    }
}

/// <summary>A CRM feed fake for the all-statuses read: it acknowledges <c>includeAllStatuses</c> like an upgraded CRM, or like an old CRM it ignores the parameter and filters to Sold / Contract.</summary>
public sealed class FakeAllStatusesGateway : TigerCS.Application.Modules.Collections.Abstractions.ICrmUnitOwnersGateway
{
    public List<TigerCS.Application.Modules.Collections.Abstractions.CrmUnitOwnerDto> Owners { get; } = [];
    public bool CrmSupportsAllStatuses { get; set; } = true;
    public TigerCS.Application.Modules.Collections.Abstractions.CrmUnitOwnersOutcome Outcome { get; set; } = TigerCS.Application.Modules.Collections.Abstractions.CrmUnitOwnersOutcome.Success;
    public int AllStatusesRequests { get; private set; }
    public int DefaultRequests { get; private set; }

    public Task<TigerCS.Application.Modules.Collections.Abstractions.CrmUnitOwnersPage> GetPageAsync(int page, int pageSize, CancellationToken cancellationToken)
    {
        DefaultRequests++;
        var sales = Owners.Where(o => o.LeadStatus is 8 or 9).Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return Task.FromResult(new TigerCS.Application.Modules.Collections.Abstractions.CrmUnitOwnersPage(Outcome, sales, sales.Count));
    }

    public Task<TigerCS.Application.Modules.Collections.Abstractions.CrmUnitOwnersPage> GetAllStatusesPageAsync(int page, int pageSize, CancellationToken cancellationToken)
    {
        AllStatusesRequests++;
        var source = CrmSupportsAllStatuses ? Owners : Owners.Where(o => o.LeadStatus is 8 or 9).ToList();
        return Task.FromResult(new TigerCS.Application.Modules.Collections.Abstractions.CrmUnitOwnersPage(
            Outcome, source.Skip((page - 1) * pageSize).Take(pageSize).ToList(), source.Count, AllStatusesAcknowledged: CrmSupportsAllStatuses));
    }
}
