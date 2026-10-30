using System.Text;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Insights;

public sealed record ColumnInfo(string Name, string Type, bool Nullable, bool IsPrimaryKey, bool IsIdentity);
public sealed record TableInfo(string Schema, string Name, long Rows, List<ColumnInfo> Columns)
{
    public string FullName => $"{Schema}.{Name}";
    public string Quoted => SqlIdent.Quote(Schema) + "." + SqlIdent.Quote(Name);
}
public sealed record ForeignKeyInfo(string Name, string ChildSchema, string ChildTable, List<string> ChildColumns, string ParentSchema, string ParentTable, List<string> ParentColumns);

public sealed class SchemaSnapshot
{
    public List<TableInfo> Tables { get; set; } = new();
    public List<ForeignKeyInfo> ForeignKeys { get; set; } = new();
    /// <summary>Primary keys, unique constraints and unique indexes, with whether the server really enforces them (enabled, no filter).</summary>
    public List<UniqueKeyInfo> UniqueKeys { get; set; } = new();
    /// <summary>True when the database had more tables or columns than the limits allow.</summary>
    public bool Truncated { get; set; }
}

public static class SqlIdent
{
    /// <summary>Bracket-quotes an identifier ("]" doubled). Identifiers come from the catalog, never from user text, but are still quoted.</summary>
    public static string Quote(string name) => "[" + (name ?? "").Replace("]", "]]") + "]";
}

/// <summary>Reads table / column / key metadata (never row data) from one database. Feeds the AI assistant prompt and the data quality checks.</summary>
public static class SchemaCatalog
{
    public const int MaxTables = 400;
    public const int MaxColumns = 6000;

    private const string TablesSql = """
        SELECT TOP (@maxCols) s.name AS schema_name, t.name AS table_name, c.name AS column_name, ty.name AS type_name, c.max_length, c.precision, c.scale,
               c.is_nullable, c.is_identity, c.column_id,
               CASE WHEN EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                                 WHERE i.is_primary_key = 1 AND ic.object_id = c.object_id AND ic.column_id = c.column_id) THEN 1 ELSE 0 END AS is_pk,
               ISNULL((SELECT SUM(ps.row_count) FROM sys.dm_db_partition_stats ps WHERE ps.object_id = t.object_id AND ps.index_id IN (0, 1)), 0) AS row_count
        FROM sys.tables t
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        JOIN sys.columns c ON c.object_id = t.object_id
        JOIN sys.types ty ON ty.user_type_id = c.user_type_id
        WHERE t.is_ms_shipped = 0 AND t.name NOT LIKE N'sys%' AND s.name NOT IN (N'rpt', N'HangFire')
        ORDER BY s.name, t.name, c.column_id;
        """;

    private const string FkSql = """
        SELECT fk.name AS fk_name, cs.name AS child_schema, ct.name AS child_table, ps.name AS parent_schema, pt.name AS parent_table,
               cc.name AS child_column, pc.name AS parent_column, fkc.constraint_column_id
        FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
        JOIN sys.tables ct ON ct.object_id = fk.parent_object_id
        JOIN sys.schemas cs ON cs.schema_id = ct.schema_id
        JOIN sys.tables pt ON pt.object_id = fk.referenced_object_id
        JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
        JOIN sys.columns cc ON cc.object_id = fkc.parent_object_id AND cc.column_id = fkc.parent_column_id
        JOIN sys.columns pc ON pc.object_id = fkc.referenced_object_id AND pc.column_id = fkc.referenced_column_id
        WHERE ct.is_ms_shipped = 0 AND cs.name NOT IN (N'rpt', N'HangFire')
        ORDER BY fk.name, fkc.constraint_column_id;
        """;

    private const string UniqueSql = """
        SELECT s.name, t.name, i.name, i.is_primary_key, i.has_filter, i.is_disabled, c.name, ic.key_ordinal, i.index_id
        FROM sys.indexes i
        JOIN sys.tables t ON t.object_id = i.object_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE (i.is_unique = 1 OR i.is_primary_key = 1 OR i.is_unique_constraint = 1) AND t.is_ms_shipped = 0 AND s.name NOT IN (N'rpt', N'HangFire')
        ORDER BY s.name, t.name, i.index_id, ic.key_ordinal;
        """;

    public static async Task<SchemaSnapshot> ReadAsync(SqlConnection conn, int timeoutSeconds, CancellationToken ct)
    {
        var snap = new SchemaSnapshot();
        var byKey = new Dictionary<string, TableInfo>(StringComparer.OrdinalIgnoreCase);

        await using (var cmd = new SqlCommand(TablesSql, conn) { CommandTimeout = timeoutSeconds })
        {
            cmd.Parameters.AddWithValue("@maxCols", MaxColumns + 1);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var columns = 0;
            while (await r.ReadAsync(ct))
            {
                if (++columns > MaxColumns) { snap.Truncated = true; break; }
                var schema = r.GetString(0); var table = r.GetString(1); var key = schema + "." + table;
                if (!byKey.TryGetValue(key, out var ti))
                {
                    if (byKey.Count >= MaxTables) { snap.Truncated = true; continue; }
                    ti = new TableInfo(schema, table, Convert.ToInt64(r.GetValue(11)), new List<ColumnInfo>());
                    byKey[key] = ti;
                    snap.Tables.Add(ti);
                }
                ti.Columns.Add(new ColumnInfo(r.GetString(2), FormatType(r.GetString(3), Convert.ToInt32(r.GetValue(4)), Convert.ToInt32(r.GetValue(5)), Convert.ToInt32(r.GetValue(6))),
                    r.GetBoolean(7), Convert.ToInt32(r.GetValue(10)) == 1, r.GetBoolean(8)));
            }
        }

        try
        {
            await using var cmd = new SqlCommand(FkSql, conn) { CommandTimeout = timeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var open = new Dictionary<string, ForeignKeyInfo>(StringComparer.OrdinalIgnoreCase);
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(0);
                var key = r.GetString(1) + "." + r.GetString(2) + "|" + name;
                if (!open.TryGetValue(key, out var fk))
                {
                    fk = new ForeignKeyInfo(name, r.GetString(1), r.GetString(2), new(), r.GetString(3), r.GetString(4), new());
                    open[key] = fk;
                    snap.ForeignKeys.Add(fk);
                }
                fk.ChildColumns.Add(r.GetString(5));
                fk.ParentColumns.Add(r.GetString(6));
            }
        }
        catch (SqlException) { /* foreign keys are a bonus; the tables are what matters */ }

        try
        {
            await using var cmd = new SqlCommand(UniqueSql, conn) { CommandTimeout = timeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var open = new Dictionary<string, UniqueKeyInfo>(StringComparer.OrdinalIgnoreCase);
            while (await r.ReadAsync(ct))
            {
                var key = r.GetString(0) + "." + r.GetString(1) + "|" + Convert.ToInt32(r.GetValue(8));
                if (!open.TryGetValue(key, out var uk))
                {
                    uk = new UniqueKeyInfo(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? "(unnamed)" : r.GetString(2), new(), r.GetBoolean(3), r.GetBoolean(4), r.GetBoolean(5));
                    open[key] = uk; snap.UniqueKeys.Add(uk);
                }
                uk.Columns.Add(r.GetString(6));
            }
        }
        catch (SqlException) { /* without them every repeat is treated as unexplained, which is the cautious direction */ }
        return snap;
    }

    public static string FormatType(string name, int maxLength, int precision, int scale) => name.ToLowerInvariant() switch
    {
        "nvarchar" or "nchar" => $"{name}({(maxLength < 0 ? "max" : (maxLength / 2).ToString())})",
        "varchar" or "char" or "varbinary" or "binary" => $"{name}({(maxLength < 0 ? "max" : maxLength.ToString())})",
        "decimal" or "numeric" => $"{name}({precision},{scale})",
        _ => name
    };

    /// <summary>Compact text description of the schema for the model: one line per table, then the foreign keys. Names and types only.</summary>
    public static string ToPromptText(SchemaSnapshot s, int maxChars)
    {
        var sb = new StringBuilder();
        sb.AppendLine("TABLES (schema.table(column type [PK] [NULL]) ~rows):");
        foreach (var t in s.Tables)
        {
            var line = new StringBuilder();
            line.Append(t.FullName).Append('(');
            line.Append(string.Join(", ", t.Columns.Select(c => $"{c.Name} {c.Type}{(c.IsPrimaryKey ? " PK" : "")}{(c.Nullable ? " NULL" : "")}")));
            line.Append(") ~").Append(t.Rows);
            if (sb.Length + line.Length > maxChars) { sb.AppendLine("... (more tables omitted)"); break; }
            sb.AppendLine(line.ToString());
        }
        if (s.ForeignKeys.Count > 0 && sb.Length < maxChars)
        {
            sb.AppendLine("FOREIGN KEYS (child -> parent):");
            foreach (var fk in s.ForeignKeys)
            {
                var line = $"{fk.ChildSchema}.{fk.ChildTable}({string.Join(",", fk.ChildColumns)}) -> {fk.ParentSchema}.{fk.ParentTable}({string.Join(",", fk.ParentColumns)})";
                if (sb.Length + line.Length > maxChars) { sb.AppendLine("... (more keys omitted)"); break; }
                sb.AppendLine(line);
            }
        }
        return sb.ToString();
    }
}
