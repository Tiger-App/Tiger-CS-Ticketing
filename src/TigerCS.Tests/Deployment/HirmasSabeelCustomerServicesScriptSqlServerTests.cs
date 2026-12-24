using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.Ticketing.Integration;

namespace TigerCS.Tests.Deployment;

/// <summary>
/// <c>Deploy_TigerCS_PROD_AddHirmasSabeelCustomerServices.sql</c> on a REAL SQL Server: the dry run is the default and leaves nothing behind, the commit creates the
/// two departments with their company and default classification and nothing else, and a re-run changes nothing. Needs <c>TIGERCS_TEST_SQL_SERVER</c> (CI provides it).
/// </summary>
public sealed class HirmasSabeelCustomerServicesScriptSqlServerTests : IDisposable
{
    private const string ScriptName = "Deploy_TigerCS_PROD_AddHirmasSabeelCustomerServices.sql";

    private readonly string? _master = Environment.GetEnvironmentVariable(VisibilitySqlServerFactAttribute.Variable);
    private readonly string _database = $"TigerCsHcsScsTest_{Guid.NewGuid():N}";

    private string ConnectionString => new SqlConnectionStringBuilder(_master!) { InitialCatalog = _database }.ConnectionString;

    public void Dispose()
    {
        if (string.IsNullOrWhiteSpace(_master)) return;
        SqlConnection.ClearAllPools();
        Run(_master, $"IF DB_ID(N'{_database}') IS NOT NULL BEGIN ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]; END");
    }

    private void CreateDatabase()
    {
        Run(_master!, $"CREATE DATABASE [{_database}]");
        using var context = new TigerCsDbContext(new DbContextOptionsBuilder<TigerCsDbContext>().UseSqlServer(ConnectionString).Options);
        context.GetService<IMigrator>().Migrate();
        context.Priorities.Add(new Priority((byte)PriorityLevel.Medium, "Medium", (byte)PriorityLevel.Medium));   // reference data every live database has
        context.SaveChanges();
    }

    private static object? Run(string connectionString, string sql)
    {
        using var connection = new SqlConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        using var reader = command.ExecuteReader();
        object? first = null;
        do
        {
            while (reader.Read()) first ??= reader.GetValue(0);
        }
        while (reader.NextResult());
        return first;
    }

    private int Count(string sql) => Convert.ToInt32(Run(ConnectionString, sql));

    private void Deploy(bool dryRun)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, ScriptName))) directory = directory.Parent!;
        var script = File.ReadAllText(Path.Combine(directory.FullName, ScriptName));
        Assert.Contains("DECLARE @DryRun bit = 1;", script);
        script = script.Replace("N'TigerCS_Ticketing_Prod'", $"N'{_database}'", StringComparison.Ordinal).Replace("N'TGAESHJDBP02'", "@@SERVERNAME", StringComparison.Ordinal);
        Run(ConnectionString, dryRun ? script : script.Replace("DECLARE @DryRun bit = 1;", "DECLARE @DryRun bit = 0;", StringComparison.Ordinal));
    }

    private const string Departments = "SELECT COUNT(*) FROM Departments WHERE Code IN (N'HCS', N'SCS')";

    [VisibilitySqlServerFact]
    public void DryRun_RollsBack_CommitCreatesTheTwoDepartments_AndARerunChangesNothing()
    {
        CreateDatabase();

        Deploy(dryRun: true);
        Assert.Equal(0, Count(Departments));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM RequestTypes"));

        Deploy(dryRun: false);
        Deploy(dryRun: false);

        Assert.Equal(2, Count(Departments));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM CompanyDepartments u JOIN Departments d ON d.DepartmentId = u.DepartmentId JOIN CampaignCompanies c ON c.CampaignCompanyId = u.CampaignCompanyId WHERE d.Code = N'HCS' AND c.TicketCompany = 4 AND u.RequiresTicketCompany = 0"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM CompanyDepartments u JOIN Departments d ON d.DepartmentId = u.DepartmentId JOIN CampaignCompanies c ON c.CampaignCompanyId = u.CampaignCompanyId WHERE d.Code = N'SCS' AND c.TicketCompany = 3 AND u.RequiresTicketCompany = 0"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM RequestTypes WHERE Name = N'General'"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM Categories WHERE Name = N'General'"));
        Assert.Equal(12, Count("SELECT COUNT(*) FROM WorkflowTemplateSteps"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM UserDepartmentAssignments"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM RequestTypeAssignmentRules"));
    }
}
