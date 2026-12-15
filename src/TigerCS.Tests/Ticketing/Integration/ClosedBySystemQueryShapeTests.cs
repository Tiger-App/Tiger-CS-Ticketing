using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Infrastructure.Persistence;

namespace TigerCS.Tests.Ticketing.Integration;

/// <summary>
/// The System / Other closure predicate on the T-SQL the SQL Server provider would send (no database needed - <c>ToQueryString</c> only translates).
/// The closure tests run on SQLite, so this is the guard that the new complement predicate translates for SQL Server, stays set-based (correlated
/// EXISTS / NOT EXISTS, no row load, no join that could multiply tickets) and stays bounded: it is the two existing attribution predicates negated,
/// so it may reference AuditEntries no more than the Human and AI queries together do.
/// </summary>
public sealed class ClosedBySystemQueryShapeTests
{
    private static string Sql(TicketClosureCategory category)
    {
        using var db = new TigerCsDbContext(new DbContextOptionsBuilder<TigerCsDbContext>()
            .UseSqlServer("Server=(never-connected);Database=(never-connected);TrustServerCertificate=True;").Options);
        var from = new DateTime(2026, 8, 12, 20, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 9, 12, 20, 0, 0, DateTimeKind.Utc);
        // TicketQueryFilters is internal to Infrastructure: call the very same extension methods the repository calls, by reflection.
        var filters = typeof(TigerCS.Infrastructure.Modules.Ticketing.Repositories.DashboardQueryRepository).Assembly
            .GetType("TigerCS.Infrastructure.Modules.Ticketing.Repositories.TicketQueryFilters", throwOnError: true)!;
        IQueryable<TigerCS.Domain.Modules.Ticketing.Ticket> tickets = db.Tickets.AsNoTracking();
        tickets = (IQueryable<TigerCS.Domain.Modules.Ticketing.Ticket>)filters.GetMethod("LatestClosureBetween")!.Invoke(null, [tickets, db, from, to])!;
        tickets = (IQueryable<TigerCS.Domain.Modules.Ticketing.Ticket>)filters.GetMethod("InClosureCategory")!.Invoke(null, [tickets, db, category, false])!;
        return tickets.ToQueryString();
    }

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    [Fact]
    public void ClosedBySystem_TranslatesForSqlServer_AsNegatedExistsOverTheAttributionPredicates()
    {
        var system = Sql(TicketClosureCategory.ClosedBySystem);
        var agent = Sql(TicketClosureCategory.ClosedByAgent);
        var ai = Sql(TicketClosureCategory.ClosedByAi);
        if (Environment.GetEnvironmentVariable("TIGER_SQL_DUMP") is { Length: > 0 } dir)
        {
            File.WriteAllText(Path.Combine(dir, "closed-by-system.sql"), system);
            File.WriteAllText(Path.Combine(dir, "closed-by-agent.sql"), agent);
            File.WriteAllText(Path.Combine(dir, "closed-by-ai.sql"), ai);
        }

        // Each attribution predicate is already "EXISTS (latest closing row ... AND NOT EXISTS (a later closing row))"; System / Other negates both: +2 NOT EXISTS.
        Assert.Equal(Count(agent, "NOT EXISTS") + Count(ai, "NOT EXISTS") + 2, Count(system, "NOT EXISTS"));
        Assert.DoesNotContain("JOIN [AuditEntries]", system, StringComparison.Ordinal);   // never a join that could multiply tickets
        Assert.DoesNotContain("UNION", system, StringComparison.Ordinal);
        // Bounded: no more AuditEntries scans than the Human and AI queries together (each already carries its own closure-date subquery).
        var attribution = Count(agent, "[AuditEntries]") + Count(ai, "[AuditEntries]");
        Assert.Equal(attribution, Count(system, "[AuditEntries]"));
        // The shared closure-date window is the same one the other cards use, once.
        Assert.Equal(Count(agent, "[TicketStatusHistory]"), Count(system, "[TicketStatusHistory]"));
    }
}
