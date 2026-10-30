using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services;

/// <summary>Runs a report query against a target Azure SQL database and returns every result set.</summary>
public sealed class ReportExecutor
{
    private readonly ReportingOptions _opt;
    private readonly ConnectionProtector _protector;

    public ReportExecutor(IOptions<ReportingOptions> opt, ConnectionProtector protector)
    {
        _opt = opt.Value;
        _protector = protector;
    }

    public Task<IReadOnlyList<DataTable>> ExecuteAsync(TargetDatabase db, string sql, int timeoutSeconds, int? maxRows, CancellationToken ct)
        => ExecuteRawAsync(_protector.Unprotect(db.ConnectionStringProtected), sql, timeoutSeconds, maxRows, ct);

    public async Task<IReadOnlyList<DataTable>> ExecuteRawAsync(string connectionString, string sql, int timeoutSeconds, int? maxRows, CancellationToken ct)
    {
        SqlSafety.EnsureAllowed(sql, _opt.BlockedKeywords);

        var csb = new SqlConnectionStringBuilder(connectionString) { ApplicationName = "ReportScheduler" };
        if (_opt.UseReadOnlyIntent) csb.ApplicationIntent = ApplicationIntent.ReadOnly;

        var limit = Math.Max(1, maxRows ?? _opt.MaxRowsPerResult);
        var results = new List<DataTable>();

        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync(ct);

        SqlTransaction? tx = null;
        if (_opt.WrapInRollbackTransaction)
            tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = Math.Max(5, timeoutSeconds) };
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                do
                {
                    if (reader.FieldCount == 0) continue;   // e.g. SET NOCOUNT / statements with no result
                    results.Add(await ReadTableAsync(reader, results.Count + 1, limit, ct));
                }
                while (await reader.NextResultAsync(ct));
            }
        }
        finally
        {
            if (tx is not null)
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { /* proc may have ended the tx */ }
                await tx.DisposeAsync();
            }
        }

        return results;
    }

    private static async Task<DataTable> ReadTableAsync(SqlDataReader reader, int index, int limit, CancellationToken ct)
    {
        var table = new DataTable($"Result {index}");
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var name = reader.GetName(i);
            if (string.IsNullOrWhiteSpace(name)) name = $"Column{i + 1}";
            var unique = name;
            var n = 2;
            while (table.Columns.Contains(unique)) unique = $"{name}_{n++}";

            Type type;
            try { type = reader.GetFieldType(i) ?? typeof(object); } catch { type = typeof(object); }
            table.Columns.Add(unique, type);
        }

        var values = new object[reader.FieldCount];
        var truncated = false;
        while (await reader.ReadAsync(ct))
        {
            if (table.Rows.Count >= limit) { truncated = true; break; }
            reader.GetValues(values);
            table.Rows.Add(values);
        }

        table.ExtendedProperties["Truncated"] = truncated;
        return table;
    }

    /// <summary>Opens a connection and returns a short description, or throws.</summary>
    public static async Task<string> TestConnectionAsync(string connectionString, CancellationToken ct)
    {
        var csb = new SqlConnectionStringBuilder(connectionString) { ApplicationName = "ReportScheduler", ConnectTimeout = 20 };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT DB_NAME(), CAST(SERVERPROPERTY('Edition') AS nvarchar(128)), SUSER_SNAME()", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return $"Connected to '{r.GetString(0)}' on {conn.DataSource} ({r.GetString(1)}) as {r.GetString(2)}.";
    }
}
