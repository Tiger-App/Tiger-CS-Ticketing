using Microsoft.EntityFrameworkCore;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>
/// The initial company-department configuration for a new database. The same rows are inserted by the migration for an existing one. After that the
/// table is the configuration: nothing here changes a company that already has departments.
/// </summary>
public static class CompanyDepartmentDefaults
{
    private static readonly (TicketCompany Company, string Code, bool RequiresTicketCompany)[] Rows =
    [
        (TicketCompany.TigerProperties, "CS", false), (TicketCompany.TigerProperties, "COL", false), (TicketCompany.TigerProperties, "REG", false),
        (TicketCompany.TigerProperties, "HO", false), (TicketCompany.TigerProperties, "CC", false), (TicketCompany.TigerProperties, "ACC", false),
        (TicketCompany.Tasleeh, "FM", false),
        (TicketCompany.Sabeel, "LCS", true), (TicketCompany.Hermas, "LCS", true),
        (TicketCompany.Sabeel, TicketCompanyRules.SabeelCustomerServicesCode, false), (TicketCompany.Hermas, TicketCompanyRules.HirmasCustomerServicesCode, false)
    ];

    /// <param name="db">The database.</param>
    /// <param name="onlyUnconfiguredCompanies">True at seeding: a company with any department keeps exactly what it has.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task ApplyAsync(TigerCsDbContext db, bool onlyUnconfiguredCompanies = true, CancellationToken cancellationToken = default)
    {
        var companies = await db.CampaignCompanies.Where(c => c.TicketCompany != null).ToListAsync(cancellationToken);
        var departments = await db.Departments.Select(d => new { d.DepartmentId, d.Code }).ToListAsync(cancellationToken);
        var existing = await db.CompanyDepartments.Select(u => new { u.CampaignCompanyId, u.DepartmentId }).ToListAsync(cancellationToken);
        foreach (var row in Rows)
        {
            var company = companies.FirstOrDefault(c => c.TicketCompany == row.Company);
            var department = departments.FirstOrDefault(d => string.Equals(d.Code.Trim(), row.Code, StringComparison.OrdinalIgnoreCase));
            if (company is null || department is null
                || existing.Any(u => u.CampaignCompanyId == company.CampaignCompanyId
                    && (onlyUnconfiguredCompanies || u.DepartmentId == department.DepartmentId)))
            {
                continue;
            }

            db.CompanyDepartments.Add(new CompanyDepartment(company.CampaignCompanyId, department.DepartmentId, row.RequiresTicketCompany));
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
