using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Monitoring;

/// <summary>One tabular result: JSON-friendly values only.</summary>
public sealed class ResultSetDto
{
    public List<string> Columns { get; set; } = new();
    public List<object?[]> Rows { get; set; } = new();
    /// <summary>True when more rows existed than the row limit allowed.</summary>
    public bool Truncated { get; set; }
}

/// <summary>Runs T-SQL and turns every result set into plain rows. Used by the panels, the console and the AI evidence collector.</summary>
public static class SqlRunner
{
    public static async Task<List<ResultSetDto>> RunAsync(SqlConnection conn, string sql, IEnumerable<SqlParameter>? parameters,
        int timeoutSeconds, int maxRows, CancellationToken ct, SqlTransaction? tx = null, int maxResultSets = 20, bool keepBinary = false)
    {
        await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = timeoutSeconds, CommandType = CommandType.Text };
        if (parameters is not null)
            foreach (var p in parameters) cmd.Parameters.Add(new SqlParameter(p.ParameterName, p.Value) { SqlDbType = p.SqlDbType, Size = p.Size });

        var sets = new List<ResultSetDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        do
        {
            if (r.FieldCount == 0) continue;           // statements without a result set (e.g. DECLARE / SET)
            var set = new ResultSetDto();
            var names = new string[r.FieldCount];
            for (var i = 0; i < r.FieldCount; i++)
            {
                var n = r.GetName(i);
                names[i] = string.IsNullOrEmpty(n) ? $"(column {i + 1})" : n;
            }
            set.Columns.AddRange(names);

            while (await r.ReadAsync(ct))
            {
                if (set.Rows.Count >= maxRows) { set.Truncated = true; break; }
                var row = new object?[r.FieldCount];
                for (var i = 0; i < row.Length; i++)
                {
                    var v = r.IsDBNull(i) ? null : r.GetValue(i);
                    row[i] = keepBinary && v is byte[] ? v : Normalize(v);   // keepBinary: internal callers (audit row decoding) need the full bytes
                }
                set.Rows.Add(row);
            }
            sets.Add(set);
            if (sets.Count >= maxResultSets) break;
        } while (await r.NextResultAsync(ct));
        return sets;
    }

    /// <summary>Values the JSON serializer and the browser handle without surprises.</summary>
    public static object? Normalize(object? v) => v switch
    {
        null => null,
        byte[] b => b.Length > 16 ? "0x" + Convert.ToHexString(b[..16]) + "…" : "0x" + Convert.ToHexString(b),
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
        TimeSpan t => t.ToString(),
        Guid g => g.ToString(),
        decimal m => m,
        long or int or short or byte or bool or double or float or string => v,
        _ => v.ToString()
    };

    public static async Task<object?> ScalarAsync(SqlConnection conn, string sql, int timeoutSeconds, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = timeoutSeconds };
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is DBNull ? null : v;
    }
}
