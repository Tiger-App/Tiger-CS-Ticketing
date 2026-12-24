using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.CampaignTracking;
using TigerCS.Domain.Modules.CampaignTracking;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.CampaignTracking;

public sealed class CampaignTrackingRepository(TigerCsDbContext db) : ICampaignTrackingRepository
{
    public Task<List<GenesysCampaign>> ListCampaignsAsync(CancellationToken cancellationToken) => db.GenesysCampaigns.ToListAsync(cancellationToken);

    public Task<GenesysCampaign?> FindCampaignAsync(int recordId, CancellationToken cancellationToken) =>
        db.GenesysCampaigns.FirstOrDefaultAsync(c => c.GenesysCampaignRecordId == recordId, cancellationToken);

    public Task<List<CampaignCompany>> ListCompaniesAsync(CancellationToken cancellationToken) => db.CampaignCompanies.ToListAsync(cancellationToken);

    public Task<List<CampaignCompanyAccess>> ListAccessAsync(Guid? employeeId, CancellationToken cancellationToken) =>
        db.CampaignCompanyAccess.Where(a => employeeId == null || a.EmployeeId == employeeId).ToListAsync(cancellationToken);

    public async Task<List<(int DepartmentId, string Name, bool IsActive, string Code)>> ListDepartmentsAsync(CancellationToken cancellationToken) =>
        (await db.Departments.AsNoTracking().Select(d => new { d.DepartmentId, d.Name, d.IsActive, d.Code }).ToListAsync(cancellationToken))
        .Select(d => (d.DepartmentId, d.Name, d.IsActive, d.Code)).ToList();

    public async Task<List<(Guid EmployeeId, string Name)>> ListActiveEmployeesAsync(CancellationToken cancellationToken) =>
        (await db.Employees.AsNoTracking().Where(e => e.DeactivatedAtUtc == null).Select(e => new { e.EmployeeId, e.DisplayName }).ToListAsync(cancellationToken))
        .Select(e => (e.EmployeeId, e.DisplayName)).ToList();

    public async Task<List<DispatchedUnit>> ListDispatchedUnitsAsync(IReadOnlyList<string> genesysContactIds, CancellationToken cancellationToken)
    {
        var found = new List<DispatchedUnit>();
        foreach (var chunk in genesysContactIds.Distinct().Chunk(1000))
        {
            var rows = await db.CollectionsDispatchItems.AsNoTracking()
                .Where(i => i.GenesysContactId != null && chunk.Contains(i.GenesysContactId))
                .Select(i => new { i.GenesysContactId, i.ProjectName, i.UnitCode })
                .ToListAsync(cancellationToken);
            found.AddRange(rows.Select(r => new DispatchedUnit(r.GenesysContactId!, r.ProjectName, r.UnitCode)));
        }

        return found;
    }

    public void Add(GenesysCampaign campaign) => db.GenesysCampaigns.Add(campaign);
    public void Add(CampaignCompany company) => db.CampaignCompanies.Add(company);
    public void Add(CampaignCompanyAccess access) => db.CampaignCompanyAccess.Add(access);
    public void Remove(CampaignCompanyAccess access) => db.CampaignCompanyAccess.Remove(access);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);
}
