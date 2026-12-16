using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using TigerCS.Application.Modules.Collections;
using TigerCS.Application.Modules.Ticketing.Abstractions;

namespace TigerCS.Infrastructure.Modules.Collections;

/// <summary>
/// The Customer Units snapshot (V016) in the receivables database: every CRM customer-unit relationship of every lead status, stored and published as a complete run, read with one set-based
/// statement per request. Entirely separate from <see cref="SqlCollectionsCrmOwnerStore"/> and its tables.
/// </summary>
public sealed class SqlCustomerUnitsStore(IConfiguration configuration, ReceivablesSnapshotOptions options) : ICustomerUnitsStore
{
    private const int Chunk = 1000;
    private const string Columns = "LeadId, LeadStatus, StatusName, CrmCustomerId, FullName, Mobile, PhoneNorm, ProjectId, ProjectCode, ProjectName, CrmUnitId, UnitNumber, UnitCode";
    private const string Current = "FROM dbo.CustomerUnitsState s JOIN dbo.CustomerUnitRelation r ON r.RunId = s.CurrentRunId WHERE s.Id = 1";

    private string ConnectionString => configuration.GetConnectionString(options.ConnectionStringName)
        ?? throw new InvalidOperationException("The receivables snapshot connection is not configured.");

    public async Task ReplaceAsync(IReadOnlyList<CustomerUnitRow> rows, string? note, CancellationToken cancellationToken)
    {
        var run = Guid.NewGuid();
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        for (var offset = 0; offset < rows.Count; offset += Chunk)
        {
            var json = JsonSerializer.Serialize(rows.Skip(offset).Take(Chunk).Select(r => new
            {
                leadId = r.LeadId, leadStatus = r.LeadStatus, statusName = r.StatusName, customerId = r.CustomerId, fullName = r.FullName, mobile = r.Mobile, phoneNorm = r.PhoneNorm,
                projectId = r.ProjectId, projectCode = r.ProjectCode, projectName = r.ProjectName, unitId = r.UnitId, unitNumber = r.UnitNumber, unitCode = r.UnitCode
            }));
            await using var store = new SqlCommand("dbo.usp_CustomerUnits_Store", connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
            store.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = run;
            store.Parameters.Add("@Json", SqlDbType.NVarChar, -1).Value = json;
            await store.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var publish = new SqlCommand("dbo.usp_CustomerUnits_Publish", connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
        publish.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = run;
        publish.Parameters.Add("@ExpectedRows", SqlDbType.Int).Value = rows.Count;
        publish.Parameters.Add("@Note", SqlDbType.NVarChar, 1000).Value = (object?)(note is { Length: > 1000 } ? note[..1000] : note) ?? DBNull.Value;
        await publish.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecordFailureAsync(string message, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("dbo.usp_CustomerUnits_RecordFailure", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Message", SqlDbType.NVarChar, 1000).Value = message.Length > 1000 ? message[..1000] : message;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<CustomerUnitsState> GetStateAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("dbo.usp_CustomerUnits_GetState", connection) { CommandType = CommandType.StoredProcedure };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new(false, null, null, null, null, 0, null);
        return new(reader.GetBoolean(0), Utc(reader, 1), Utc(reader, 2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    public async Task<CustomerUnitPage> ListAsync(CustomerUnitQuery query, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand { Connection = connection, CommandTimeout = 60 };
        var where = new StringBuilder();
        if (query.ProjectId is { } projectId) { where.Append(" AND r.ProjectId = @ProjectId"); command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId; }
        if (query.LeadStatus is { } leadStatus) { where.Append(" AND r.LeadStatus = @LeadStatus"); command.Parameters.Add("@LeadStatus", SqlDbType.Int).Value = leadStatus; }
        if (!string.IsNullOrWhiteSpace(query.Unit))
        {
            // The unit number as CRM holds it, or the unit code in any written form ('TP136-2219', '136-2219', ' tp136-2219 ').
            where.Append(" AND (r.UnitNumber = @Unit OR r.UnitCode = dbo.fn_CollectionsUnitKey(@Unit) COLLATE Latin1_General_BIN2)");
            command.Parameters.Add("@Unit", SqlDbType.NVarChar, 200).Value = query.Unit.Trim();
        }
        if (!string.IsNullOrEmpty(query.PhoneE164)) { where.Append(" AND r.PhoneNorm = @PhoneE164"); command.Parameters.Add("@PhoneE164", SqlDbType.NVarChar, 50).Value = query.PhoneE164; }
        else if (!string.IsNullOrEmpty(query.PhoneDigits))
        {
            where.Append(" AND REPLACE(REPLACE(r.PhoneNorm, N'+', N''), N' ', N'') LIKE N'%' + @PhoneDigits + N'%'");
            command.Parameters.Add("@PhoneDigits", SqlDbType.NVarChar, 50).Value = query.PhoneDigits;
        }
        command.Parameters.Add("@Offset", SqlDbType.Int).Value = (query.Page - 1) * query.PageSize;
        command.Parameters.Add("@PageSize", SqlDbType.Int).Value = query.PageSize;
        command.CommandText = $"""
            SELECT {Columns}, COUNT(*) OVER() AS Total
              {Current}{where}
             ORDER BY r.ProjectName, r.ProjectCode, r.UnitCode, r.UnitNumber, r.FullName, r.CrmCustomerId, r.LeadId, r.CrmUnitId
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY
            """;
        var rows = new List<CustomerUnitRow>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) { rows.Add(Read(reader)); total = reader.GetInt32(13); }
        return new(rows, total);   // a page past the end has no rows, so its total is unknown here; the caller clamps from page 1
    }

    public async Task<IReadOnlyList<CustomerUnitProject>> ListProjectsAsync(CancellationToken cancellationToken)
    {
        var list = new List<CustomerUnitProject>();
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"SELECT r.ProjectId, MAX(CASE WHEN r.ProjectName <> N'' THEN r.ProjectName ELSE r.ProjectCode END) AS Name {Current} GROUP BY r.ProjectId ORDER BY Name", connection) { CommandTimeout = 60 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) list.Add(new(reader.GetInt32(0), reader.GetString(1)));
        return list;
    }

    public async Task<IReadOnlyList<CustomerUnitStatus>> ListStatusesAsync(CancellationToken cancellationToken)
    {
        var list = new List<CustomerUnitStatus>();
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"SELECT r.LeadStatus, MAX(r.StatusName) AS Name {Current} GROUP BY r.LeadStatus ORDER BY r.LeadStatus", connection) { CommandTimeout = 60 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) list.Add(new(reader.GetInt32(0), reader.GetString(1)));
        return list;
    }

    public async Task<IReadOnlyList<CustomerUnitRow>> GetCustomerUnitsAsync(int crmCustomerId, CancellationToken cancellationToken)
    {
        var rows = new List<CustomerUnitRow>();
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"SELECT {Columns} {Current} AND r.CrmCustomerId = @CustomerId ORDER BY r.ProjectName, r.UnitCode, r.UnitNumber, r.LeadId", connection) { CommandTimeout = 60 };
        command.Parameters.Add("@CustomerId", SqlDbType.Int).Value = crmCustomerId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add(Read(reader));
        return rows;
    }

    private static CustomerUnitRow Read(SqlDataReader r) =>
        new(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetInt32(7), r.GetString(8), r.GetString(9), r.GetInt32(10),
            r.GetString(11), r.GetString(12));

    private static DateTime? Utc(SqlDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : DateTime.SpecifyKind(r.GetDateTime(ordinal), DateTimeKind.Utc);
}
