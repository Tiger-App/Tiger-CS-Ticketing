using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.ManagementDashboard;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure.Modules.ManagementDashboard;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.Ticketing.Integration;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>The one-read dashboard figures as SQL Server executes them. A throw-away database; SKIPPED without <c>TIGERCS_TEST_SQL_SERVER</c>.</summary>
public sealed class ManagementDashboardSqlServerTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);
    private readonly string? _master = Environment.GetEnvironmentVariable(VisibilitySqlServerFactAttribute.Variable);
    private readonly string _database = $"TigerCsMgmtTest_{Guid.NewGuid():N}";

    private TigerCsDbContext CreateContext() => new(new DbContextOptionsBuilder<TigerCsDbContext>()
        .UseSqlServer(new SqlConnectionStringBuilder(_master!) { InitialCatalog = _database }.ConnectionString).Options);

    private void Master(string sql)
    {
        using var connection = new SqlConnection(_master);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (string.IsNullOrWhiteSpace(_master)) return;
        SqlConnection.ClearAllPools();
        Master($"IF DB_ID(N'{_database}') IS NOT NULL BEGIN ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]; END");
    }

    [VisibilitySqlServerFact]
    public async Task OpenResolvedAndClosedTickets_AreCountedOnceEach_OnSqlServer()
    {
        Master($"CREATE DATABASE [{_database}]");
        int departmentId;
        using (var context = CreateContext())
        {
            context.Database.Migrate();
            var department = context.Departments.FirstOrDefault(d => d.Code == "CS");
            if (department is null)
            {
                context.Departments.Add(department = new Department("Customer Service", "CS"));
                context.SaveChanges();
            }

            departmentId = department.DepartmentId;
            await CompanyDepartmentDefaults.ApplyAsync(context, onlyUnconfiguredCompanies: false);

            var n = 0;
            Ticket Add()
            {
                var ticket = Ticket.CreateUnclassified($"TG-MGT-20260910-{++n:D4}", departmentId, "AC not cooling", Now.AddHours(-2));
                context.Tickets.Add(ticket);
                context.SaveChanges();
                return ticket;
            }

            Add();
            var resolved = Add();
            var closed = Add();
            context.Database.ExecuteSqlInterpolated($"UPDATE dbo.Tickets SET TicketStatus = 5 WHERE TicketId = {resolved.TicketId}");
            context.Database.ExecuteSqlInterpolated($"UPDATE dbo.Tickets SET TicketStatus = 6 WHERE TicketId = {closed.TicketId}");
            context.TicketStatusHistoryEntries.Add(new TicketStatusHistory(
                closed.TicketId, TicketStatusDimension.TicketStatus, (byte)TicketStatus.Open, (byte)TicketStatus.Closed,
                actorEmployeeId: null, actorIsSystem: true, note: null, Guid.NewGuid(), Now.AddHours(-1)));
            context.SaveChanges();
        }

        using var read = CreateContext();
        var repository = new ManagementDashboardQueryRepository(read);
        var figures = await repository.GetFiguresAsync(new ManagementDashboardQuery(Now.AddDays(-1), Now.AddDays(1), false, new ManagementTicketScope()));

        var row = Assert.Single(figures.Rows);
        Assert.Equal((3, 1, 1, 1), (row.Total, row.Open, row.AwaitingClosure, row.Closed));
        Assert.Equal((1, 1, 1), (row.CreatedStillOpen, row.CreatedAwaitingClosure, row.CreatedThenClosed));
        Assert.Equal(1, figures.Insights.ClosedBy.Single(c => c.ClosedBy == nameof(ClosureActor.Unknown)).Tickets);
        Assert.Equal(3, figures.Insights.Sources.Sum(s => s.Tickets));
    }
}
