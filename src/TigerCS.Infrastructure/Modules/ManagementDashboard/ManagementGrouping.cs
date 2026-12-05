using Microsoft.EntityFrameworkCore;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>
/// How the Management Dashboard groups tickets: derived from <c>Tickets.Company</c> and the Leasing Customer Services (<c>LCS</c>) department - never persisted, so no
/// migration. Every Management Dashboard figure, drill-down, company detail and export goes through here, so they cannot group a ticket differently. Counts and row
/// labels apply <see cref="ManagementGroupRules.Of"/> in memory over plain columns; <see cref="InGroup"/> is its SQL filter form (EXISTS in a WHERE only). A test proves
/// the two agree for every company / department combination.
/// </summary>
internal static class ManagementGrouping
{
    /// <summary>The ids of the Leasing Customer Services department(s): the one small lookup the in-memory grouping needs.</summary>
    public static async Task<HashSet<int>> LeasingDepartmentIdsAsync(TigerCsDbContext db, CancellationToken cancellationToken) =>
        (await db.Departments.AsNoTracking()
            .Where(d => d.Code.Trim().ToUpper() == TicketCompanyRules.LeasingDepartmentCode)
            .Select(d => d.DepartmentId).ToListAsync(cancellationToken)).ToHashSet();

    /// <summary>The group of a ticket from the three plain columns that decide it.</summary>
    public static ManagementGroup? GroupOf(TicketCompany? company, int originatingDepartmentId, int currentDepartmentId, HashSet<int> leasingDepartmentIds) =>
        ManagementGroupRules.Of(company, leasingDepartmentIds.Contains(originatingDepartmentId), leasingDepartmentIds.Contains(currentDepartmentId));

    /// <summary>0 = no group (Unclassified), otherwise the <see cref="ManagementGroup"/> value.</summary>
    public static int KeyOf(ManagementGroup? group) => group is { } g ? (int)g : 0;

    /// <summary>
    /// Counts tickets per group (key = <see cref="KeyOf"/>). Grouped in SQL by the three plain columns - never by an expression holding a subquery, which SQL Server
    /// refuses in a GROUP BY - and folded into groups here, so counting uses the one rule.
    /// </summary>
    public static async Task<Dictionary<int, int>> CountByGroupAsync(
        IQueryable<Ticket> tickets, HashSet<int> leasingDepartmentIds, CancellationToken cancellationToken)
    {
        var rows = await tickets
            .GroupBy(t => new { t.Company, t.OriginatingDepartmentId, t.CurrentDepartmentId })
            .Select(g => new { g.Key.Company, g.Key.OriginatingDepartmentId, g.Key.CurrentDepartmentId, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var result = new Dictionary<int, int>();
        foreach (var row in rows)
        {
            var key = KeyOf(GroupOf(row.Company, row.OriginatingDepartmentId, row.CurrentDepartmentId, leasingDepartmentIds));
            result[key] = result.GetValueOrDefault(key) + row.Count;
        }

        return result;
    }

    /// <summary>Narrows to one group, or - for a null group - to the tickets that belong to none. The SQL form of <see cref="ManagementGroupRules.Of"/>.</summary>
    public static IQueryable<Ticket> InGroup(this IQueryable<Ticket> tickets, TigerCsDbContext db, ManagementGroup? group) => group switch
    {
        ManagementGroup.Leasing => tickets.Where(t =>
            t.Company == TicketCompany.Sabeel || t.Company == TicketCompany.Hermas
            || db.Departments.Any(d => d.DepartmentId == t.OriginatingDepartmentId && d.Code.Trim().ToUpper() == TicketCompanyRules.LeasingDepartmentCode)
            || (t.Company == null && db.Departments.Any(d => d.DepartmentId == t.CurrentDepartmentId && d.Code.Trim().ToUpper() == TicketCompanyRules.LeasingDepartmentCode))),
        ManagementGroup.TigerProperties => tickets.Where(t => t.Company == TicketCompany.TigerProperties
            && !db.Departments.Any(d => d.DepartmentId == t.OriginatingDepartmentId && d.Code.Trim().ToUpper() == TicketCompanyRules.LeasingDepartmentCode)),
        ManagementGroup.Tasleeh => tickets.Where(t => t.Company == TicketCompany.Tasleeh
            && !db.Departments.Any(d => d.DepartmentId == t.OriginatingDepartmentId && d.Code.Trim().ToUpper() == TicketCompanyRules.LeasingDepartmentCode)),
        _ => tickets.Where(t => t.Company == null
            && !db.Departments.Any(d => d.DepartmentId == t.OriginatingDepartmentId && d.Code.Trim().ToUpper() == TicketCompanyRules.LeasingDepartmentCode)
            && !db.Departments.Any(d => d.DepartmentId == t.CurrentDepartmentId && d.Code.Trim().ToUpper() == TicketCompanyRules.LeasingDepartmentCode))
    };
}
