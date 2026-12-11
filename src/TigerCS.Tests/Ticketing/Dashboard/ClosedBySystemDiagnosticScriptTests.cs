using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.Notifications;
using TigerCS.Application.Modules.Ticketing.Abstractions;
using TigerCS.Application.Modules.Ticketing.Dto;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Tests.Ticketing.Dashboard;

/// <summary>
/// Keeps the read-only production diagnostic (<c>Diagnose_TigerCS_PROD_ClosedBy_HumanAiSystem_ReadOnly.sql</c>) honest: its own Bucket / Reason CASE expressions are lifted
/// out of the script and run over the same seeded closures the application classifies, and every ticket must land in the bucket the dashboard puts it in.
/// (T-SQL-only parts - temp tables, OUTER APPLY, the date arithmetic - are not executed here; they are covered by a T-SQL parse and by review.)
/// </summary>
public sealed class ClosedBySystemDiagnosticScriptTests : IDisposable
{
    private static readonly CustomerNotificationModePolicy ProductionMode = CustomerNotificationModePolicy.ProductionDefault();
    private readonly DashboardSqliteFixture _db = new();

    public void Dispose() => _db.Dispose();

    private static string ScriptText()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "Diagnose_TigerCS_PROD_ClosedBy_HumanAiSystem_ReadOnly.sql");
            if (File.Exists(path)) return File.ReadAllText(path);
        }

        throw new FileNotFoundException("The diagnostic script was not found above the test output folder.");
    }

    private static string CaseBlock(string script, string alias)
    {
        var match = Regex.Match(script, @"(CASE\s(?:(?!CASE\s).)*?END)\s+AS\s+" + alias + @"\b", RegexOptions.Singleline);
        Assert.True(match.Success, $"CASE ... AS {alias} not found in the script");
        return Regex.Replace(match.Groups[1].Value, @"\bN'", "'");   // T-SQL national-literal prefix only (not the N that ends HUMAN)
    }

    private Ticket Closed(string? action, string afterValue = "Closed")
    {
        using var context = _db.CreateContext();
        var ticket = _db.AddTicket(context, _db.CustomerServiceId, status: TicketStatus.Closed);
        if (action is not null) _db.AddClosureAudit(context, ticket, action, actor: Guid.NewGuid(), afterValue: afterValue);
        return ticket;
    }

    [Fact]
    public async Task TheScriptsBucketsAndReasons_AgreeWithTheDashboardForEveryClosureReason()
    {
        var script = ScriptText();
        var bucketCase = CaseBlock(script, "Bucket");
        var reasonCase = CaseBlock(script, "Reason");

        var expected = new Dictionary<long, (string Bucket, string Reason)>();
        void Add(Ticket t, string bucket, string reason) => expected[t.TicketId] = (bucket, reason);
        Add(Closed(TicketClosureAuditActions.ClosedByAgent), "HUMAN", "Close");
        Add(Closed(TicketClosureAuditActions.ClosedByQueueingSystem, "Closed; ClosedByEmployeeId=" + Guid.NewGuid()), "HUMAN", "AutoCloseQueueingSystem");
        Add(Closed(TicketClosureAuditActions.ClosedByAi), "AI", "AutoCloseByAi");
        Add(Closed(TicketClosureAuditActions.ClosedForCustomerInactivity), "SYSTEM", "AutoCloseCustomerInactivity");
        Add(Closed(TicketClosureAuditActions.ClosedForDocumentDelivery), "SYSTEM", "AutoCloseDocumentDelivery");
        Add(Closed(TicketClosureAuditActions.ClosedForAiOnlyTimeout), "SYSTEM", "AutoCloseAiOnlyTimeout");
        Add(Closed(TicketClosureAuditActions.ClosedByQueueingSystem, "Closed; ClosedByEmployeeId=(none)"), "SYSTEM", "AutoCloseQueueingSystem (no employee named)");
        Add(Closed(null), "SYSTEM", "NO_CLOSING_AUDIT_ROW");
        var reopened = Closed(TicketClosureAuditActions.ClosedByAi);
        using (var write = _db.CreateContext()) _db.AddClosureAudit(write, reopened, TicketClosureAuditActions.ClosedForCustomerInactivity);
        Add(reopened, "SYSTEM", "AutoCloseCustomerInactivity");       // the latest closure decides

        // The script's own expressions, over the latest closing audit row per ticket (what its OUTER APPLY ... TOP 1 ... ORDER BY AuditEntryId DESC returns), aliased l as in the script.
        const string closing = "('Close','AutoCloseByAi','AutoCloseCustomerInactivity','AutoCloseDocumentDelivery','AutoCloseAiOnlyTimeout','AutoCloseQueueingSystem')";
        var sql = $@"
            SELECT t.TicketId, {bucketCase} AS Bucket, {reasonCase} AS Reason
            FROM Tickets t
            LEFT JOIN (SELECT ae.EntityId AS TicketKey, ae.Action AS Action, ae.AfterValue AS AfterValue FROM AuditEntries ae
                       WHERE ae.EntityType = 'Ticket' AND ae.Action IN {closing}
                         AND ae.AuditEntryId = (SELECT MAX(x.AuditEntryId) FROM AuditEntries x WHERE x.EntityType = 'Ticket' AND x.EntityId = ae.EntityId AND x.Action IN {closing})) l
                   ON l.TicketKey = CAST(t.TicketId AS TEXT)
            WHERE t.TicketStatus = 6";

        using var context = _db.CreateContext();
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var actual = new Dictionary<long, (string, string)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) actual[reader.GetInt64(0)] = (reader.GetString(1), reader.GetString(2));
        }

        Assert.Equal(expected.Count, actual.Count);
        foreach (var (id, want) in expected) Assert.Equal(want, actual[id]);

        // And the same buckets the dashboard counts.
        using var appContext = _db.CreateContext();
        var overview = await _db.CreateService(appContext, mode: ProductionMode).GetOverviewAsync(Guid.NewGuid(), [Roles.CsSupervisor], new DashboardOverviewRequestDto());
        Assert.Equal(actual.Values.Count(v => v.Item1 == "HUMAN"), overview.Kpis.ClosedByAgentTickets);
        Assert.Equal(actual.Values.Count(v => v.Item1 == "AI"), overview.Kpis.ClosedByAiTickets);
        Assert.Equal(actual.Values.Count(v => v.Item1 == "SYSTEM"), overview.Kpis.ClosedBySystemTickets);
    }

}
