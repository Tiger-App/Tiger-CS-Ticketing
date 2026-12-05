using Microsoft.EntityFrameworkCore;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>
/// How the Management Dashboard groups tickets: by the ticket's current department (<see cref="ManagementGroupRules.Of"/>) - never <c>Tickets.Company</c> or the Leasing
/// Location, never persisted, so no migration. Every Management Dashboard figure, drill-down, company detail and export goes through here, so they cannot group a ticket
/// differently. Counts and row labels map the current department id in memory; <see cref="InGroup"/> is the SQL filter form. A test proves the two agree.
/// </summary>
internal static class ManagementGrouping
{
    /// <summary>Department id -> group, for the departments that map to one (the one small lookup the in-memory grouping needs).</summary>
    public static async Task<Dictionary<int, ManagementGroup>> DepartmentGroupsAsync(TigerCsDbContext db, CancellationToken cancellationToken)
    {
        var departments = await db.Departments.AsNoTracking().Select(d => new { d.DepartmentId, d.Code }).ToListAsync(cancellationToken);
        var map = new Dictionary<int, ManagementGroup>();
        foreach (var d in departments)
        {
            if (ManagementGroupRules.Of(d.Code) is { } group) map[d.DepartmentId] = group;
        }

        return map;
    }

    /// <summary>The group of a ticket from its current department id; null (Unclassified) when the department is unmapped.</summary>
    public static ManagementGroup? GroupOf(int currentDepartmentId, Dictionary<int, ManagementGroup> departmentGroups) =>
        departmentGroups.TryGetValue(currentDepartmentId, out var group) ? group : null;

    /// <summary>0 = no group (Unclassified), otherwise the <see cref="ManagementGroup"/> value.</summary>
    public static int KeyOf(ManagementGroup? group) => group is { } g ? (int)g : 0;

    /// <summary>Counts tickets per group (key = <see cref="KeyOf"/>), grouped in SQL by current department and folded into groups here.</summary>
    public static async Task<Dictionary<int, int>> CountByGroupAsync(
        IQueryable<Ticket> tickets, Dictionary<int, ManagementGroup> departmentGroups, CancellationToken cancellationToken)
    {
        var rows = await tickets
            .GroupBy(t => t.CurrentDepartmentId)
            .Select(g => new { DepartmentId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var result = new Dictionary<int, int>();
        foreach (var row in rows)
        {
            var key = KeyOf(GroupOf(row.DepartmentId, departmentGroups));
            result[key] = result.GetValueOrDefault(key) + row.Count;
        }

        return result;
    }

    /// <summary>Narrows to one group, or - for a null group - to the tickets whose current department maps to none. The SQL form of <see cref="ManagementGroupRules.Of"/>.</summary>
    public static IQueryable<Ticket> InGroup(this IQueryable<Ticket> tickets, TigerCsDbContext db, ManagementGroup? group)
    {
        string[] tiger = [.. ManagementGroupRules.TigerPropertiesDepartmentCodes];
        string[] tasleeh = [.. ManagementGroupRules.TasleehDepartmentCodes];
        string[] leasing = [.. ManagementGroupRules.LeasingDepartmentCodes];
        string[] all = [.. tiger, .. tasleeh, .. leasing];
        return group switch
        {
            ManagementGroup.TigerProperties => tickets.Where(t => db.Departments.Any(d => d.DepartmentId == t.CurrentDepartmentId && tiger.Contains(d.Code.Trim().ToUpper()))),
            ManagementGroup.Tasleeh => tickets.Where(t => db.Departments.Any(d => d.DepartmentId == t.CurrentDepartmentId && tasleeh.Contains(d.Code.Trim().ToUpper()))),
            ManagementGroup.Leasing => tickets.Where(t => db.Departments.Any(d => d.DepartmentId == t.CurrentDepartmentId && leasing.Contains(d.Code.Trim().ToUpper()))),
            _ => tickets.Where(t => !db.Departments.Any(d => d.DepartmentId == t.CurrentDepartmentId && all.Contains(d.Code.Trim().ToUpper())))
        };
    }
}
