using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Migration;

public sealed record ColumnInfo(string Name, string Type, int MaxLength, int Precision, int Scale, bool Nullable, bool Identity, bool Computed, int Ordinal)
{
    /// <summary>The type as a person would write it: nvarchar(50), decimal(18,2), varchar(max).</summary>
    public string Display => Type.ToLowerInvariant() switch
    {
        "nvarchar" or "nchar" => MaxLength < 0 ? $"{Type}(max)" : $"{Type}({MaxLength / 2})",
        "varchar" or "char" or "varbinary" or "binary" => MaxLength < 0 ? $"{Type}(max)" : $"{Type}({MaxLength})",
        "decimal" or "numeric" => $"{Type}({Precision},{Scale})",
        "datetime2" or "time" or "datetimeoffset" => $"{Type}({Scale})",
        _ => Type
    };
}

public sealed record ForeignKeyInfo(string Name, string Table, string[] Columns, string RefTable, string[] RefColumns);
public sealed record IndexInfo(string Name, string Table, bool Unique, bool Primary, string[] Columns);

public sealed class TableInfo
{
    public string Schema { get; init; } = "dbo";
    public string Name { get; init; } = "";
    public string Full => $"{Schema}.{Name}";
    public long Rows { get; set; }
    public List<ColumnInfo> Columns { get; } = new();
    public string[] PrimaryKey { get; set; } = Array.Empty<string>();
}

public sealed record RoutineInfo(string Schema, string Name, string Kind, string Definition)
{
    public string Full => $"{Schema}.{Name}";
}

/// <summary>Everything the tool needs to know about one database's structure. Read-only metadata; no row data.</summary>
public sealed class SchemaSnapshot
{
    public Dictionary<string, TableInfo> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ForeignKeyInfo> ForeignKeys { get; } = new();
    public List<IndexInfo> Indexes { get; } = new();
    public Dictionary<string, RoutineInfo> Routines { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static string Q(string identifier) => "[" + identifier.Replace("]", "]]") + "]";
    public static string Q(string schema, string name) => Q(schema) + "." + Q(name);

    /// <summary>Finds a table by "Name" or "schema.Name" (the schema defaults to dbo). Null when it does not exist.</summary>
    public TableInfo? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim().Replace("[", "").Replace("]", "");
        if (!n.Contains('.')) n = "dbo." + n;
        return Tables.TryGetValue(n, out var t) ? t : null;
    }

    public static async Task<SchemaSnapshot> ReadAsync(SqlConnection c, bool withRoutines, CancellationToken ct)
    {
        var s = new SchemaSnapshot();

        const string tablesSql = """
            SELECT SCHEMA_NAME(t.schema_id), t.name, ISNULL(SUM(CASE WHEN p.index_id IN (0, 1) THEN p.row_count END), 0)
            FROM sys.tables t LEFT JOIN sys.dm_db_partition_stats p ON p.object_id = t.object_id
            WHERE t.is_ms_shipped = 0 GROUP BY t.schema_id, t.name
            """;
        await using (var cmd = new SqlCommand(tablesSql, c) { CommandTimeout = 120 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) { var t = new TableInfo { Schema = r.GetString(0), Name = r.GetString(1), Rows = r.GetInt64(2) }; s.Tables[t.Full] = t; }

        const string colsSql = """
            SELECT SCHEMA_NAME(t.schema_id), t.name, c.name, ty.name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.is_computed, c.column_id
            FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE t.is_ms_shipped = 0 ORDER BY t.object_id, c.column_id
            """;
        await using (var cmd = new SqlCommand(colsSql, c) { CommandTimeout = 120 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                if (s.Tables.TryGetValue(r.GetString(0) + "." + r.GetString(1), out var t))
                    t.Columns.Add(new ColumnInfo(r.GetString(2), r.GetString(3), r.GetInt16(4), r.GetByte(5), r.GetByte(6), r.GetBoolean(7), r.GetBoolean(8), r.GetBoolean(9), r.GetInt32(10)));

        const string idxSql = """
            SELECT SCHEMA_NAME(t.schema_id), t.name, i.name, i.is_unique, i.is_primary_key, c.name, ic.key_ordinal
            FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE t.is_ms_shipped = 0 AND i.type > 0 AND i.name IS NOT NULL ORDER BY t.object_id, i.index_id, ic.key_ordinal
            """;
        var idx = new Dictionary<string, (string Schema, string Table, bool U, bool P, List<string> Cols)>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new SqlCommand(idxSql, c) { CommandTimeout = 120 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var key = r.GetString(0) + "." + r.GetString(1) + "|" + r.GetString(2);
                if (!idx.TryGetValue(key, out var e)) idx[key] = e = (r.GetString(0), r.GetString(1), r.GetBoolean(3), r.GetBoolean(4), new List<string>());
                e.Cols.Add(r.GetString(5));
            }
        foreach (var (key, e) in idx)
        {
            var name = key[(key.IndexOf('|') + 1)..];
            s.Indexes.Add(new IndexInfo(name, e.Schema + "." + e.Table, e.U, e.P, e.Cols.ToArray()));
            if (e.P && s.Tables.TryGetValue(e.Schema + "." + e.Table, out var t)) t.PrimaryKey = e.Cols.ToArray();
        }

        const string fkSql = """
            SELECT fk.name, SCHEMA_NAME(pt.schema_id), pt.name, pc.name, SCHEMA_NAME(rt.schema_id), rt.name, rc.name
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.tables pt ON pt.object_id = fk.parent_object_id JOIN sys.columns pc ON pc.object_id = pt.object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id JOIN sys.columns rc ON rc.object_id = rt.object_id AND rc.column_id = fkc.referenced_column_id
            ORDER BY fk.object_id, fkc.constraint_column_id
            """;
        var fks = new Dictionary<string, (string T, string R, List<string> C, List<string> RC)>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new SqlCommand(fkSql, c) { CommandTimeout = 120 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(0) + "|" + r.GetString(1) + "." + r.GetString(2);
                if (!fks.TryGetValue(name, out var e)) fks[name] = e = (r.GetString(1) + "." + r.GetString(2), r.GetString(4) + "." + r.GetString(5), new List<string>(), new List<string>());
                e.C.Add(r.GetString(3)); e.RC.Add(r.GetString(6));
            }
        foreach (var (key, e) in fks) s.ForeignKeys.Add(new ForeignKeyInfo(key[..key.IndexOf('|')], e.T, e.C.ToArray(), e.R, e.RC.ToArray()));

        if (withRoutines)
        {
            const string rSql = """
                SELECT SCHEMA_NAME(o.schema_id), o.name, o.type, m.definition
                FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id
                WHERE o.is_ms_shipped = 0 AND o.type IN ('P', 'V', 'FN', 'IF', 'TF', 'TR')
                """;
            await using var cmd = new SqlCommand(rSql, c) { CommandTimeout = 180 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var kind = r.GetString(2).Trim() switch { "P" => "Stored procedure", "V" => "View", "TR" => "Trigger", _ => "Function" };
                var ro = new RoutineInfo(r.GetString(0), r.GetString(1), kind, r.IsDBNull(3) ? "" : r.GetString(3));
                s.Routines[ro.Full] = ro;
            }
        }
        return s;
    }
}

/// <summary>Reads a database name list from a server, for the pickers.</summary>
public static class MigrationCatalog
{
    public static async Task<List<string>> DatabasesAsync(SqlConnection c, CancellationToken ct)
    {
        var list = new List<string>();
        await using var cmd = new SqlCommand("SELECT name FROM sys.databases WHERE state = 0 AND database_id > 4 ORDER BY name", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
        return list;
    }
}

public sealed record Difference(string Area, string Object, string Kind, string Detail, string? Source = null, string? Destination = null);

/// <summary>Compares two schema snapshots. Pure: no database is touched, so every rule is unit-tested.</summary>
public static class SchemaComparer
{
    /// <summary>Whitespace, comments and letter case do not make a stored procedure "different".</summary>
    public static string NormalizeCode(string? code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        var s = Regex.Replace(code, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        s = Regex.Replace(s, @"--[^\r\n]*", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.ToLowerInvariant();
    }

    public static string CodeHash(string? code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeCode(code))))[..16];

    public static List<Difference> Compare(SchemaSnapshot src, SchemaSnapshot dst)
    {
        var d = new List<Difference>();

        foreach (var (k, t) in src.Tables.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!dst.Tables.TryGetValue(k, out var o)) { d.Add(new("Table", k, "Missing in destination", $"{t.Columns.Count} column(s), {t.Rows:N0} row(s) in the source")); continue; }
            var oc = o.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            var sc = t.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var c in t.Columns)
            {
                if (!oc.TryGetValue(c.Name, out var x)) { d.Add(new("Column", $"{k}.{c.Name}", "Missing in destination", c.Display + (c.Nullable ? " null" : " not null"), c.Display, null)); continue; }
                var diffs = new List<string>();
                if (!string.Equals(c.Display, x.Display, StringComparison.OrdinalIgnoreCase)) diffs.Add($"type {c.Display} → {x.Display}");
                if (c.Nullable != x.Nullable) diffs.Add($"{(c.Nullable ? "null" : "not null")} → {(x.Nullable ? "null" : "not null")}");
                if (c.Identity != x.Identity) diffs.Add($"identity {(c.Identity ? "yes" : "no")} → {(x.Identity ? "yes" : "no")}");
                if (diffs.Count > 0) d.Add(new("Column", $"{k}.{c.Name}", "Different", string.Join("; ", diffs), c.Display, x.Display));
            }
            foreach (var c in o.Columns) if (!sc.ContainsKey(c.Name)) d.Add(new("Column", $"{k}.{c.Name}", "Only in destination", c.Display + (c.Nullable ? " null" : " not null"), null, c.Display));
            if (!t.PrimaryKey.SequenceEqual(o.PrimaryKey, StringComparer.OrdinalIgnoreCase))
                d.Add(new("Primary key", k, "Different", $"({string.Join(", ", t.PrimaryKey)}) → ({string.Join(", ", o.PrimaryKey)})", string.Join(", ", t.PrimaryKey), string.Join(", ", o.PrimaryKey)));
        }
        foreach (var (k, t) in dst.Tables.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            if (!src.Tables.ContainsKey(k)) d.Add(new("Table", k, "Only in destination", $"{t.Columns.Count} column(s), {t.Rows:N0} row(s) in the destination"));

        string IdxKey(IndexInfo i) => i.Table + "|" + i.Name;
        var di = dst.Indexes.ToDictionary(IdxKey, StringComparer.OrdinalIgnoreCase);
        foreach (var i in src.Indexes.OrderBy(IdxKey, StringComparer.OrdinalIgnoreCase))
        {
            if (!dst.Tables.ContainsKey(i.Table)) continue;       // the table itself is already reported
            if (!di.TryGetValue(IdxKey(i), out var o)) { d.Add(new("Index", $"{i.Table}.{i.Name}", "Missing in destination", $"({string.Join(", ", i.Columns)}){(i.Unique ? " unique" : "")}")); continue; }
            if (!i.Columns.SequenceEqual(o.Columns, StringComparer.OrdinalIgnoreCase) || i.Unique != o.Unique)
                d.Add(new("Index", $"{i.Table}.{i.Name}", "Different", $"({string.Join(", ", i.Columns)}){(i.Unique ? " unique" : "")} → ({string.Join(", ", o.Columns)}){(o.Unique ? " unique" : "")}"));
        }
        var si = src.Indexes.Select(IdxKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var i in dst.Indexes.Where(i => !si.Contains(IdxKey(i)) && src.Tables.ContainsKey(i.Table)).OrderBy(IdxKey, StringComparer.OrdinalIgnoreCase))
            d.Add(new("Index", $"{i.Table}.{i.Name}", "Only in destination", $"({string.Join(", ", i.Columns)}){(i.Unique ? " unique" : "")}"));

        string FkKey(ForeignKeyInfo f) => f.Table + "|" + string.Join(",", f.Columns) + ">" + f.RefTable + "(" + string.Join(",", f.RefColumns) + ")";
        var dfk = dst.ForeignKeys.Select(FkKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sfk = src.ForeignKeys.Select(FkKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in src.ForeignKeys.Where(f => !dfk.Contains(FkKey(f)) && dst.Tables.ContainsKey(f.Table)).OrderBy(FkKey, StringComparer.OrdinalIgnoreCase))
            d.Add(new("Foreign key", f.Name, "Missing in destination", $"{f.Table}({string.Join(", ", f.Columns)}) → {f.RefTable}({string.Join(", ", f.RefColumns)})"));
        foreach (var f in dst.ForeignKeys.Where(f => !sfk.Contains(FkKey(f)) && src.Tables.ContainsKey(f.Table)).OrderBy(FkKey, StringComparer.OrdinalIgnoreCase))
            d.Add(new("Foreign key", f.Name, "Only in destination", $"{f.Table}({string.Join(", ", f.Columns)}) → {f.RefTable}({string.Join(", ", f.RefColumns)})"));

        foreach (var (k, r) in src.Routines.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!dst.Routines.TryGetValue(k, out var o)) { d.Add(new(r.Kind, k, "Missing in destination", "Exists in the source only", r.Definition, null)); continue; }
            if (CodeHash(r.Definition) != CodeHash(o.Definition))
                d.Add(new(r.Kind, k, "Different", $"{LineDelta(r.Definition, o.Definition)} (spacing, comments and letter case are ignored)", r.Definition, o.Definition));
        }
        foreach (var (k, r) in dst.Routines.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            if (!src.Routines.ContainsKey(k)) d.Add(new(r.Kind, k, "Only in destination", "Exists in the destination only", null, r.Definition));
        return d;
    }

    /// <summary>"12 lines differ (source 80 lines, destination 83 lines)" - a rough size of the change, to rank what to read first.</summary>
    public static string LineDelta(string? a, string? b)
    {
        var x = (a ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var y = (b ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var sx = x.GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count()); var sy = y.GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count());
        var diff = 0;
        foreach (var (l, n) in sx) diff += Math.Max(0, n - (sy.TryGetValue(l, out var m) ? m : 0));
        foreach (var (l, n) in sy) diff += Math.Max(0, n - (sx.TryGetValue(l, out var m) ? m : 0));
        return $"{diff} line(s) differ (source {x.Count}, destination {y.Count})";
    }
}
