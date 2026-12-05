using Microsoft.EntityFrameworkCore;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

/// <summary>The department ids by the company their code decides - the one small lookup (a handful of rows) both forms of the grouping rule need.</summary>
internal sealed class DepartmentGroups
{
    public required Dictionary<int, string> CodeById { get; init; }
    public required int[] Leasing { get; init; }
    public required int[] TigerProperties { get; init; }
    public required int[] Tasleeh { get; init; }

    public string? CodeOf(int departmentId) => CodeById.GetValueOrDefault(departmentId);

    public static async Task<DepartmentGroups> LoadAsync(TigerCsDbContext db, CancellationToken cancellationToken)
    {
        var rows = await db.Departments.AsNoTracking().Select(d => new { d.DepartmentId, d.Code }).ToListAsync(cancellationToken);
        var codeById = rows.ToDictionary(r => r.DepartmentId, r => r.Code);
        int[] Ids(Func<string, bool> match) => rows.Where(r => match(r.Code)).Select(r => r.DepartmentId).ToArray();
        return new DepartmentGroups
        {
            CodeById = codeById,
            Leasing = Ids(TicketCompanyRules.IsLeasingDepartment),
            TigerProperties = Ids(c => TicketCompanyRules.FromDepartmentCode(c) == TicketCompany.TigerProperties),
            Tasleeh = Ids(c => TicketCompanyRules.FromDepartmentCode(c) == TicketCompany.Tasleeh)
        };
    }
}

/// <summary>
/// How the Management Dashboard groups tickets - one rule, <see cref="ManagementGroupRules.Of"/>, from <c>Tickets.Company</c> and the originating / current department
/// codes. Never persisted, so no migration. Every figure, drill-down, company detail and export goes through here. Counts and row labels apply the rule in memory over plain
/// columns; <see cref="InGroup"/> is its SQL filter form. A test proves the two agree for every company / department combination.
/// </summary>
internal static class ManagementGrouping
{
    public static ManagementGroup? GroupOf(TicketCompany? company, int originatingDepartmentId, int currentDepartmentId, DepartmentGroups departments) =>
        ManagementGroupRules.Of(company, departments.CodeOf(originatingDepartmentId), departments.CodeOf(currentDepartmentId));

    /// <summary>0 = no group (Unclassified), otherwise the <see cref="ManagementGroup"/> value.</summary>
    public static int KeyOf(ManagementGroup? group) => group is { } g ? (int)g : 0;

    /// <summary>
    /// Counts tickets per group (key = <see cref="KeyOf"/>). Grouped in SQL by the three plain columns - never by an expression holding a subquery, which SQL Server
    /// refuses in a GROUP BY - and folded into groups here, so counting uses the one rule.
    /// </summary>
    public static async Task<Dictionary<int, int>> CountByGroupAsync(
        IQueryable<Ticket> tickets, DepartmentGroups departments, CancellationToken cancellationToken)
    {
        var rows = await tickets
            .GroupBy(t => new { t.Company, t.OriginatingDepartmentId, t.CurrentDepartmentId })
            .Select(g => new { g.Key.Company, g.Key.OriginatingDepartmentId, g.Key.CurrentDepartmentId, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var result = new Dictionary<int, int>();
        foreach (var row in rows)
        {
            var key = KeyOf(GroupOf(row.Company, row.OriginatingDepartmentId, row.CurrentDepartmentId, departments));
            result[key] = result.GetValueOrDefault(key) + row.Count;
        }

        return result;
    }

    /// <summary>Narrows to one group, or - for a null group - to the tickets that belong to none. The SQL form of <see cref="ManagementGroupRules.Of"/>.</summary>
    public static IQueryable<Ticket> InGroup(this IQueryable<Ticket> tickets, DepartmentGroups d, ManagementGroup? group)
    {
        var lcs = d.Leasing;
        var tiger = d.TigerProperties;
        var tasleeh = d.Tasleeh;
        // "Origin decides" = the originating department is one of CS / COL / FM; otherwise the current department decides (Leasing already handled above).
        var decidingOrigin = tiger.Concat(tasleeh).ToArray();
        return group switch
        {
            ManagementGroup.Leasing => tickets.Where(t =>
                t.Company == TicketCompany.Sabeel || t.Company == TicketCompany.Hermas
                || lcs.Contains(t.OriginatingDepartmentId)
                || (t.Company == null && lcs.Contains(t.CurrentDepartmentId))),
            ManagementGroup.TigerProperties => tickets.Where(t => !lcs.Contains(t.OriginatingDepartmentId)
                && (t.Company == TicketCompany.TigerProperties
                    || (t.Company == null && !lcs.Contains(t.CurrentDepartmentId)
                        && (tiger.Contains(t.OriginatingDepartmentId) || (!decidingOrigin.Contains(t.OriginatingDepartmentId) && tiger.Contains(t.CurrentDepartmentId)))))),
            ManagementGroup.Tasleeh => tickets.Where(t => !lcs.Contains(t.OriginatingDepartmentId)
                && (t.Company == TicketCompany.Tasleeh
                    || (t.Company == null && !lcs.Contains(t.CurrentDepartmentId)
                        && (tasleeh.Contains(t.OriginatingDepartmentId) || (!decidingOrigin.Contains(t.OriginatingDepartmentId) && tasleeh.Contains(t.CurrentDepartmentId)))))),
            _ => tickets.Where(t => t.Company == null
                && !lcs.Contains(t.OriginatingDepartmentId) && !lcs.Contains(t.CurrentDepartmentId)
                && !decidingOrigin.Contains(t.OriginatingDepartmentId) && !decidingOrigin.Contains(t.CurrentDepartmentId))
        };
    }
}
