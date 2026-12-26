using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using TigerCS.Application.Modules.Collections;
using TigerCS.Application.Modules.Collections.Abstractions;
using TigerCS.Domain.Modules.Collections;

namespace TigerCS.Infrastructure.Modules.Collections;

/// <summary>
/// The local copy of CRM's unit owners (V010): a complete run is stored in chunks and published atomically, so readers never see a half-loaded feed and a failed
/// load leaves the previous data in place. Links are read in bulk (one statement per few thousand units), never one request per unit.
/// </summary>
public sealed class SqlCollectionsCrmOwnerStore(IConfiguration configuration, ReceivablesSnapshotOptions options) : ICollectionsCrmOwnerStore
{
    private const int Chunk = 1000;

    private string ConnectionString => configuration.GetConnectionString(options.ConnectionStringName)
        ?? throw new InvalidOperationException("The receivables snapshot connection is not configured.");

    public async Task<int> ReplaceAsync(IReadOnlyList<CrmOwnerRow> rows, CancellationToken cancellationToken, string? note = null)
    {
        var run = Guid.NewGuid();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var stage = "opening the connection";
        string? procedure = null;
        SqlConnection? connection = null;
        try
        {
            connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync(cancellationToken);
            var chunks = (rows.Count + Chunk - 1) / Chunk;
            for (var offset = 0; offset < rows.Count; offset += Chunk)
            {
                stage = $"staging chunk {offset / Chunk + 1} of {chunks}";
                procedure = "usp_Collections_StoreCrmUnitOwners";
                var json = JsonSerializer.Serialize(rows.Skip(offset).Take(Chunk).Select(r => new
                {
                    unitKey = r.UnitKey, projectCode = r.ProjectCode, unitNumber = r.UnitNumber, leadId = r.LeadId, leadStatus = r.LeadStatus, customerId = r.CustomerId,
                    unitId = r.UnitId, projectId = r.ProjectId, fullName = r.FullName, mobile = r.Mobile, email = r.Email, phoneNorm = r.PhoneNorm, emailNorm = r.EmailNorm, projectName = r.ProjectName, fullNameArabic = r.FullNameArabic
                }));
                await using var store = new SqlCommand(procedure, connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
                store.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = run;
                store.Parameters.Add("@Json", SqlDbType.NVarChar, -1).Value = json;
                await store.ExecuteNonQueryAsync(cancellationToken);
            }
            stage = "publishing the run";
            procedure = "usp_Collections_PublishCrmUnitOwners";
            await using var publish = new SqlCommand(procedure, connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
            publish.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = run;
            publish.Parameters.Add("@ExpectedRows", SqlDbType.Int).Value = rows.Count;
            publish.Parameters.Add("@Note", SqlDbType.NVarChar, 1000).Value = (object?)(note is { Length: > 1000 } ? note[..1000] : note) ?? DBNull.Value;
            return Convert.ToInt32(await publish.ExecuteScalarAsync(cancellationToken) ?? 0, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (SqlException ex)
        {
            throw CrmOwnerStorageErrors.FromSql(ex, stage, procedure, connection?.Database, timer.ElapsedMilliseconds, rows.Count);
        }
        catch (InvalidOperationException ex)
        {
            throw CrmOwnerStorageErrors.FromOther(ex, stage, procedure, connection?.Database, timer.ElapsedMilliseconds, rows.Count);
        }
        finally
        {
            if (connection is not null) await connection.DisposeAsync();
        }
    }

    public async Task<(int Resolved, int Ambiguous)> ResolveCompaniesAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("dbo.usp_Collections_ResolveCrmOwnerCompanies", connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt32(0), reader.GetInt32(1)) : (0, 0);
    }

    public async Task RecordFailureAsync(string message, CancellationToken cancellationToken)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand("dbo.usp_Collections_RecordCrmOwnerFailure", connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.Add("@Message", SqlDbType.NVarChar, 1000).Value = message.Length > 1000 ? message[..1000] : message;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqlException ex)
        {
            throw CrmOwnerStorageErrors.FromSql(ex, "recording the failure", "usp_Collections_RecordCrmOwnerFailure", null, timer.ElapsedMilliseconds, 0);
        }
    }

    public async Task<CrmOwnerState> GetStateAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("dbo.usp_Collections_GetCrmOwnerState", connection) { CommandType = CommandType.StoredProcedure };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new(false, null, null, null, null, 0, 0);
        return new(reader.GetBoolean(0), reader.IsDBNull(1) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc), reader.IsDBNull(2) ? null : DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5), reader.GetInt32(6),
            reader.FieldCount > 7 ? reader.GetInt32(7) : 0, reader.FieldCount > 8 && !reader.IsDBNull(8) ? reader.GetString(8) : null);
    }

    public async Task<IReadOnlyDictionary<(int CompanyId, string UnitKey), CrmUnitLink>> GetLinksAsync(
        IReadOnlyList<(int CompanyId, string UnitKey)> units, CancellationToken cancellationToken)
    {
        var result = new Dictionary<(int, string), CrmUnitLink>();
        if (units.Count == 0) return result;
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        foreach (var chunk in units.Distinct().Chunk(5000))
        {
            await using var command = new SqlCommand("dbo.usp_Collections_GetCrmUnitLinks", connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
            command.Parameters.Add("@Json", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(chunk.Select(u => new { c = u.CompanyId, k = u.UnitKey }));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) result[(reader.GetInt32(0), reader.GetString(1))] = ReadLink(reader);
        }
        return result;
    }

    // Customer Units: read-only inline SQL over the CURRENT run of dbo.CollectionsCrmUnitOwner (V010 + V012 columns). No new table, procedure or migration.
    // One row per (customer, unit); only Sold (8) and Contract (9, shown as Contract) leads - any other stored status is excluded here as well. Sold wins over Contract.
    private const string CustomerUnitsCte = """
        WITH g AS (
            SELECT o.CrmCustomerId AS CustomerId, o.CrmUnitId AS UnitId,
                   MAX(o.FullName) AS FullName, MAX(o.Mobile) AS Mobile, MAX(o.PhoneNorm) AS PhoneNorm,
                   MAX(o.ProjectId) AS ProjectId, MAX(o.ProjectCode) AS ProjectCode, MAX(o.ProjectName) AS ProjectName,
                   MAX(o.UnitNumber) AS UnitNumber, MAX(o.UnitKey) AS UnitKey, MIN(o.LeadStatus) AS LeadStatus,
                   MAX(o.Email) AS Email   -- the e-mail GetUnitOwners sent for THIS CrmCustomerId (grouped by it); a non-empty value wins over ''
              FROM dbo.CollectionsCrmOwnerState s
              JOIN dbo.CollectionsCrmUnitOwner o ON o.RunId = s.CurrentRunId
             WHERE s.Id = 1 AND o.LeadStatus IN (8, 9) {0}
             GROUP BY o.CrmCustomerId, o.CrmUnitId
        )
        """;

    public async Task<CrmCustomerUnitPage> ListCustomerUnitsAsync(CrmCustomerUnitQuery query, CancellationToken cancellationToken)
    {
        var filter = CustomerUnitsSqlFilter.Build(query);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand { Connection = connection, CommandTimeout = 60 };
        foreach (var p in filter.Parameters)
        {
            var parameter = p.Size > 0 ? command.Parameters.Add(p.Name, p.Type, p.Size) : command.Parameters.Add(p.Name, p.Type);
            parameter.Value = p.Value;
        }
        command.Parameters.Add("@Offset", SqlDbType.Int).Value = (query.Page - 1) * query.PageSize;
        command.Parameters.Add("@PageSize", SqlDbType.Int).Value = query.PageSize;
        var status = "";
        if (query.LeadStatus is { } leadStatus)
        {
            status = " WHERE LeadStatus = @LeadStatus";
            command.Parameters.Add("@LeadStatus", SqlDbType.Int).Value = leadStatus;
        }
        command.CommandText = string.Format(System.Globalization.CultureInfo.InvariantCulture, CustomerUnitsCte, filter.Where) + $"""

            SELECT CustomerId, FullName, Mobile, PhoneNorm, ProjectId, ProjectCode, ProjectName, UnitId, UnitNumber, UnitKey, LeadStatus, Email, COUNT(*) OVER() AS Total
              FROM g{status}
             ORDER BY ProjectId DESC, UnitKey, FullName, CustomerId
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY
            """;
        var rows = new List<CrmCustomerUnitRow>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadUnitRow(reader) with { Email = reader.GetString(11) });
            total = reader.GetInt32(12);
        }
        // An out-of-range page returns no rows, so its total is unknown here; the caller clamps the page from the first page's total.
        return new(rows, total);
    }

    public async Task<IReadOnlyList<CrmUnitProject>> ListUnitProjectsAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT o.ProjectId, MAX(CASE WHEN o.ProjectName <> N'' THEN o.ProjectName ELSE o.ProjectCode END) AS Name
              FROM dbo.CollectionsCrmOwnerState s
              JOIN dbo.CollectionsCrmUnitOwner o ON o.RunId = s.CurrentRunId
             WHERE s.Id = 1 AND o.LeadStatus IN (8, 9)
             GROUP BY o.ProjectId
             ORDER BY Name
            """, connection) { CommandTimeout = 60 };
        var list = new List<CrmUnitProject>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) list.Add(new(reader.GetInt32(0), reader.GetString(1)));
        return list;
    }

    public async Task<IReadOnlyList<CrmCustomerUnitRow>> GetCustomerUnitsAsync(int crmCustomerId, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadCustomerUnitsAsync(crmCustomerId, withArabicName: true, cancellationToken);
        }
        catch (SqlException ex) when (ex.Number == 207)
        {
            // Invalid column name: the database is not yet on V016 (FullNameArabic). Everything else (e-mail included) is already stored, so read without the Arabic name.
            return await ReadCustomerUnitsAsync(crmCustomerId, withArabicName: false, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<CrmCustomerUnitRow>> ReadCustomerUnitsAsync(int crmCustomerId, bool withArabicName, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        // The single-customer profile also needs the contact values GetUnitOwners sent (Email, FullNameArabic); the shared CTE stays untouched, so the Customer Units page is unchanged.
        var arabic = withArabicName ? "MAX(o.FullNameArabic)" : "N''";
        await using var command = new SqlCommand(
            $"""
            WITH g AS (
                SELECT o.CrmCustomerId AS CustomerId, o.CrmUnitId AS UnitId,
                       MAX(o.FullName) AS FullName, MAX(o.Mobile) AS Mobile, MAX(o.PhoneNorm) AS PhoneNorm,
                       MAX(o.ProjectId) AS ProjectId, MAX(o.ProjectCode) AS ProjectCode, MAX(o.ProjectName) AS ProjectName,
                       MAX(o.UnitNumber) AS UnitNumber, MAX(o.UnitKey) AS UnitKey, MIN(o.LeadStatus) AS LeadStatus,
                       MAX(o.Email) AS Email, {arabic} AS FullNameArabic
                  FROM dbo.CollectionsCrmOwnerState s
                  JOIN dbo.CollectionsCrmUnitOwner o ON o.RunId = s.CurrentRunId
                 WHERE s.Id = 1 AND o.LeadStatus IN (8, 9) AND o.CrmCustomerId = @CustomerId
                 GROUP BY o.CrmCustomerId, o.CrmUnitId
            )
            SELECT CustomerId, FullName, Mobile, PhoneNorm, ProjectId, ProjectCode, ProjectName, UnitId, UnitNumber, UnitKey, LeadStatus, Email, FullNameArabic FROM g ORDER BY ProjectName, UnitKey
            """, connection) { CommandTimeout = 60 };
        command.Parameters.Add("@CustomerId", SqlDbType.Int).Value = crmCustomerId;
        var rows = new List<CrmCustomerUnitRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add(ReadUnitRow(reader) with { Email = reader.GetString(11), FullNameArabic = reader.GetString(12) });
        return rows;
    }

    public async Task<IReadOnlyList<CrmContactUnit>> FindUnitsByContactAsync(IReadOnlyList<string> phones, IReadOnlyList<string> emails, CancellationToken cancellationToken)
    {
        var rows = new List<CrmContactUnit>();
        if (phones.Count == 0 && emails.Count == 0) return rows;
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT DISTINCT o.PhoneNorm, o.EmailNorm, o.CrmCustomerId, o.CrmUnitId, o.ProjectCode, o.ProjectName, o.UnitNumber
              FROM dbo.CollectionsCrmOwnerState s
              JOIN dbo.CollectionsCrmUnitOwner o ON o.RunId = s.CurrentRunId
             WHERE s.Id = 1 AND o.LeadStatus IN (8, 9)
               AND ((o.PhoneNorm <> N'' AND o.PhoneNorm IN (SELECT value FROM OPENJSON(@Phones)))
                 OR (o.EmailNorm <> N'' AND o.EmailNorm IN (SELECT value FROM OPENJSON(@Emails))))
            """, connection) { CommandTimeout = 60 };
        command.Parameters.Add("@Phones", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(phones);
        command.Parameters.Add("@Emails", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(emails);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetString(6)));
        return rows;
    }

    private static CrmCustomerUnitRow ReadUnitRow(SqlDataReader r) =>
        new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5), r.GetString(6), r.GetInt32(7), r.GetString(8), r.GetString(9), r.GetInt32(10));

    /// <summary>The columns shared by usp_Collections_GetCrmUnitLinks and result set 4 of usp_Collections_GetUnitReceivables.</summary>
    public static CrmUnitLink ReadLink(SqlDataReader reader)
    {
        var customers = reader.GetInt32(reader.GetOrdinal("Customers"));
        // CompanyAmbiguous: the CRM sale exists but both companies hold the same unit key, so it is tied to neither (V012). Absent column = a server not yet upgraded to V012.
        var companyAmbiguous = false;
        try { var o = reader.GetOrdinal("CompanyAmbiguous"); companyAmbiguous = !reader.IsDBNull(o) && reader.GetBoolean(o); } catch (IndexOutOfRangeException) { }
        return new(customers > 1 ? CrmLinkStatus.Ambiguous : companyAmbiguous ? CrmLinkStatus.CompanyAmbiguous : CrmLinkStatus.Single, customers,
            customers > 1 ? 0 : reader.GetInt32(reader.GetOrdinal("CustomerId")), reader.GetInt32(reader.GetOrdinal("CrmUnitId")), reader.GetInt32(reader.GetOrdinal("LeadId")),
            customers > 1 || companyAmbiguous ? SourceContact.Empty : new SourceContact(reader.GetString(reader.GetOrdinal("FullName")), reader.GetString(reader.GetOrdinal("PhoneNorm")), reader.GetString(reader.GetOrdinal("EmailNorm"))));
    }
}

/// <summary>Turns a database failure of the CRM owner store into the safe, detailed <see cref="CrmOwnerStorageException"/>. The database's own message text is never copied.</summary>
public static class CrmOwnerStorageErrors
{
    public static CrmOwnerStorageException FromSql(SqlException ex, string stage, string? procedure, string? database, long elapsedMs, int rows) =>
        new(CrmOwnerStorageException.BuildSafeMessage(stage, procedure, ex.Number, ex.Class, ex.State, ex.GetType().Name), stage, procedure, ex.Number, ex.Class, ex.State, ex.LineNumber,
            ex.Server, database, ex.ClientConnectionId, elapsedMs, rows, ex.GetType().Name, ex);

    public static CrmOwnerStorageException FromOther(Exception ex, string stage, string? procedure, string? database, long elapsedMs, int rows) =>
        new(CrmOwnerStorageException.BuildSafeMessage(stage, procedure, null, null, null, ex.GetType().Name), stage, procedure, null, null, null, null, null, database, null, elapsedMs, rows, ex.GetType().Name, ex);
}
