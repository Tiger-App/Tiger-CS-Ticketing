using System.Linq.Expressions;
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

        var names = await db.Departments.AsNoTracking().Select(d => new { d.DepartmentId, d.Name }).ToListAsync(cancellationToken);
        var leasingDepartments = await db.Departments.AsNoTracking().Where(d => d.Code == TicketCompanyRules.LeasingDepartmentCode)
            .Select(d => d.DepartmentId).ToListAsync(cancellationToken);
        var leasingTypes = await db.RequestTypes.AsNoTracking().Where(r => leasingDepartments.Contains(r.DepartmentId))
            .Select(r => r.RequestTypeId).ToListAsync(cancellationToken);

        return new ManagementStructure(rows
            .GroupBy(r => (r.CampaignCompanyId, r.CompanyName, r.TicketCompany))
            .OrderBy(g => g.Key.CampaignCompanyId)
            .Select(g => new ManagementCompany(
                g.Key.CampaignCompanyId, ManagementStructure.KeyOf(g.Key.CompanyName), g.Key.CompanyName, g.Key.TicketCompany,
                g.OrderBy(r => r.DepartmentName, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new ManagementUnit(r.DepartmentId, r.DepartmentName, r.RequiresTicketCompany)).ToList()))
            .ToList(), names.ToDictionary(d => d.DepartmentId, d => d.Name), new LeasingMarkers(leasingDepartments, leasingTypes));
    }

    /// <summary>Narrows to one company, or - for a null id - to the tickets that belong to none (Unclassified).</summary>
    public static IQueryable<Ticket> InCompany(this IQueryable<Ticket> tickets, ManagementStructure structure, int? companyId)
    {
        if (structure.LeasingReportingCompany is not { } leasingCompany) return tickets.Where(Configured(structure, companyId));

        var departments = structure.Leasing.DepartmentIds.ToList();
        var types = structure.Leasing.RequestTypeIds.ToList();
        Expression<Func<Ticket, bool>> leasing = t => departments.Contains(t.CurrentDepartmentId) || departments.Contains(t.OriginatingDepartmentId)
            || (t.RequestTypeId != null && types.Contains(t.RequestTypeId.Value));
        var leasingCompanies = structure.Companies.Where(c => TicketCompanyRules.IsLeasingCompany(c.TicketCompany)).ToList();

        if (companyId == leasingCompany.CompanyId)
        {
            return tickets.Where(leasingCompanies.Select(c => Configured(structure, c.CompanyId)).Aggregate(leasing, Or));
        }

        if (leasingCompanies.Any(c => c.CompanyId == companyId)) return tickets.Where(t => false);
        return tickets.Where(Configured(structure, companyId)).Where(Expression.Lambda<Func<Ticket, bool>>(Expression.Not(leasing.Body), leasing.Parameters));
    }

    private static Expression<Func<Ticket, bool>> Or(Expression<Func<Ticket, bool>> left, Expression<Func<Ticket, bool>> right) =>
        Expression.Lambda<Func<Ticket, bool>>(
            Expression.OrElse(left.Body, new Swap(right.Parameters[0], left.Parameters[0]).Visit(right.Body)!), left.Parameters);

    private sealed class Swap(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    /// <summary>The configured placement of one company (or of Unclassified), before the Leasing reporting rule.</summary>
    private static Expression<Func<Ticket, bool>> Configured(ManagementStructure structure, int? companyId)
    {
        var recorded = structure.Recorded.Select(c => c.TicketCompany!.Value).ToList();
        if (companyId is null)
        {
            var mapped = structure.Companies.SelectMany(c => c.Units).Where(u => !u.RequiresTicketCompany).Select(u => u.DepartmentId).ToList();
            return t => (t.Company == null || !recorded.Contains(t.Company.Value)) && !mapped.Contains(t.CurrentDepartmentId);
        }

        if (structure.Find(companyId) is not { } own) return t => false;
        var whole = own.Units.Where(u => !u.RequiresTicketCompany).Select(u => u.DepartmentId).ToList();
        if (structure.Recorded.Any(c => c.CompanyId == companyId))
        {
            var mine = own.TicketCompany!.Value;
            return t => t.Company == mine || (t.Company == null && whole.Contains(t.CurrentDepartmentId));
        }

        var theirs = structure.RecordedCompanyDepartmentIds.ToList();
        var named = own.TicketCompany;
        return t => (t.Company == null || !recorded.Contains(t.Company.Value))
            && (whole.Contains(t.CurrentDepartmentId) || (named != null && t.Company == named && theirs.Contains(t.CurrentDepartmentId)));
    }
}
