using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>Reads the configured company structure and applies it in SQL. <see cref="InCompany"/> is the query form of <see cref="ManagementStructure.CompanyIdOf"/>.</summary>
internal static class ManagementGrouping
{
    public static async Task<ManagementStructure> LoadStructureAsync(this TigerCsDbContext db, CancellationToken cancellationToken)
    {
        var rows = await (from unit in db.CompanyDepartments.AsNoTracking()
                          join company in db.CampaignCompanies.AsNoTracking() on unit.CampaignCompanyId equals company.CampaignCompanyId
                          join department in db.Departments.AsNoTracking() on unit.DepartmentId equals department.DepartmentId
                          where company.IsActive
                          select new
                          {
                              company.CampaignCompanyId, CompanyName = company.Name, company.TicketCompany,
                              department.DepartmentId, DepartmentName = department.Name, unit.RequiresTicketCompany
                          })
            .ToListAsync(cancellationToken);

        return new ManagementStructure(rows
            .GroupBy(r => (r.CampaignCompanyId, r.CompanyName, r.TicketCompany))
            .OrderBy(g => g.Key.CampaignCompanyId)
            .Select(g => new ManagementCompany(
                g.Key.CampaignCompanyId, ManagementStructure.KeyOf(g.Key.CompanyName), g.Key.CompanyName, g.Key.TicketCompany,
                g.OrderBy(r => r.DepartmentName, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new ManagementUnit(r.DepartmentId, r.DepartmentName, r.RequiresTicketCompany)).ToList()))
            .ToList());
    }

    /// <summary>Narrows to one company, or - for a null id - to the tickets that belong to none (Unclassified).</summary>
    public static IQueryable<Ticket> InCompany(this IQueryable<Ticket> tickets, ManagementStructure structure, int? companyId)
    {
        if (companyId is null)
        {
            var mapped = structure.Companies.SelectMany(c => c.Units).Where(u => !u.RequiresTicketCompany).Select(u => u.DepartmentId).ToList();
            tickets = tickets.Where(t => !mapped.Contains(t.CurrentDepartmentId));
            foreach (var company in structure.Companies)
            {
                var (recorded, shared) = Shared(company);
                if (shared.Count > 0) tickets = tickets.Where(t => !(t.Company == recorded && shared.Contains(t.CurrentDepartmentId)));
            }

            return tickets;
        }

        if (structure.Find(companyId) is not { } own) return tickets.Where(t => false);
        var whole = own.Units.Where(u => !u.RequiresTicketCompany).Select(u => u.DepartmentId).ToList();
        var (ticketCompany, conditional) = Shared(own);
        tickets = tickets.Where(t => whole.Contains(t.CurrentDepartmentId)
            || (t.Company == ticketCompany && conditional.Contains(t.CurrentDepartmentId)));

        // Another company's recorded-company match wins over this company's whole department.
        foreach (var other in structure.Companies.Where(c => c.CompanyId != companyId))
        {
            var (recorded, shared) = Shared(other);
            var overlap = shared.Intersect(whole).ToList();
            if (overlap.Count > 0) tickets = tickets.Where(t => !(t.Company == recorded && overlap.Contains(t.CurrentDepartmentId)));
        }

        return tickets;
    }

    private static (TicketCompany? Company, List<int> Departments) Shared(ManagementCompany company) =>
        company.TicketCompany is { } recorded
            ? (recorded, company.Units.Where(u => u.RequiresTicketCompany).Select(u => u.DepartmentId).ToList())
            : (null, []);
}
