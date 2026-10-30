using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Migration;

public sealed class TableTracking
{
    public bool ChangeTracking { get; set; }
    public long? CtMinValidVersion { get; set; }
    public string? CdcInstance { get; set; }
    public HashSet<string> CdcColumns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int Triggers { get; set; }
    public bool Temporal { get; set; }
    public bool MemoryOptimized { get; set; }
}

public sealed class TrackingInfo
{
    public bool DatabaseChangeTracking { get; set; }
    public Dictionary<string, TableTracking> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);
    public TableTracking For(string full) { if (!Tables.TryGetValue(full, out var t)) Tables[full] = t = new TableTracking(); return t; }

    /// <summary>Reads which change-detection mechanisms exist. Every part is optional: a login without the rights simply sees less, and the advisor then recommends from what it can see.</summary>
    public static async Task<TrackingInfo> ReadAsync(SqlConnection c, CancellationToken ct)
    {
        var info = new TrackingInfo();
        async Task Try(string sql, Func<SqlDataReader, Task> row)
        {
            try { await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 }; await using var r = await cmd.ExecuteReaderAsync(ct); while (await r.ReadAsync(ct)) await row(r); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (SqlException) { /* not available on this server or for this login */ }
        }
        await Try("SELECT 1 FROM sys.change_tracking_databases WHERE database_id = DB_ID()", r => { info.DatabaseChangeTracking = true; return Task.CompletedTask; });
        await Try("SELECT SCHEMA_NAME(t.schema_id), t.name, CHANGE_TRACKING_MIN_VALID_VERSION(t.object_id) FROM sys.change_tracking_tables ct JOIN sys.tables t ON t.object_id = ct.object_id", r =>
        { var t = info.For(r.GetString(0) + "." + r.GetString(1)); t.ChangeTracking = true; t.CtMinValidVersion = r.IsDBNull(2) ? null : r.GetInt64(2); return Task.CompletedTask; });
        await Try("SELECT SCHEMA_NAME(schema_id), name, temporal_type, is_memory_optimized FROM sys.tables WHERE is_ms_shipped = 0", r =>
        { var t = info.For(r.GetString(0) + "." + r.GetString(1)); t.Temporal = r.GetByte(2) != 0; t.MemoryOptimized = r.GetBoolean(3); return Task.CompletedTask; });
        await Try("SELECT SCHEMA_NAME(o.schema_id), o.name, COUNT(*) FROM sys.triggers tr JOIN sys.objects o ON o.object_id = tr.parent_id WHERE tr.is_ms_shipped = 0 AND tr.is_disabled = 0 GROUP BY o.schema_id, o.name", r =>
        { info.For(r.GetString(0) + "." + r.GetString(1)).Triggers = r.GetInt32(2); return Task.CompletedTask; });
        await Try("IF OBJECT_ID('cdc.change_tables') IS NOT NULL SELECT source_schema, source_table, capture_instance, object_id FROM cdc.change_tables", r =>
        { var t = info.For(r.GetString(0) + "." + r.GetString(1)); t.CdcInstance ??= r.GetString(2); return Task.CompletedTask; });
        await Try("IF OBJECT_ID('cdc.captured_columns') IS NOT NULL SELECT ct.source_schema, ct.source_table, cc.column_name FROM cdc.captured_columns cc JOIN cdc.change_tables ct ON ct.object_id = cc.object_id", r =>
        { info.For(r.GetString(0) + "." + r.GetString(1)).CdcColumns.Add(r.GetString(2)); return Task.CompletedTask; });
        return info;
    }
}

public sealed record IncrementalOption(string Mode, string? Column, bool Recommended, int Score, string Why, List<string> Limits);

/// <summary>Chooses the safest way to select "only what changed" from what the source database actually offers, and says what each way cannot see.</summary>
public static class IncrementalAdvisor
{
    private static readonly Regex ChangeColumn = new(@"(modif|updat|chang|last_?edit|lastwrite|dt_?mod)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public const string NoHistory = "Only the current values are copied. The states a row had between two runs cannot be reconstructed from a table that keeps no history.";

    public static List<IncrementalOption> Recommend(TableInfo t, TableTracking? tr, IReadOnlyCollection<IndexInfo> indexes, bool dbChangeTracking, IReadOnlyDictionary<string, (long Total, long Nulls)>? dateStats = null)
    {
        var list = new List<IncrementalOption>();
        var hasKey = t.PrimaryKey.Length > 0;
        var colsByName = t.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        if (tr is { ChangeTracking: true } && hasKey)
            list.Add(new(Incremental.ChangeTracking, null, true, 100, "Change Tracking is on for this table. It records inserts, updates and deletes by primary key and is maintained by SQL Server itself, so nothing is missed.",
                new() { "Only changes after the saved version can be read; if the retention period passed, a full load is needed." + (tr.CtMinValidVersion is { } v ? $" Oldest usable version now: {v}." : ""), "Deleted rows are carried over only if you authorise deletes for the run.", NoHistory }));
        else if (dbChangeTracking && hasKey)
            list.Add(new(Incremental.ChangeTracking, null, false, 5, "Change Tracking is on for the database but not for this table. Ask the owner to enable it (ALTER TABLE … ENABLE CHANGE_TRACKING) before the first full load.", new() { "Changes made before it was enabled are not recorded." }));

        if (tr is { CdcInstance: not null } && tr.CdcColumns.Count > 0)
            list.Add(new(Incremental.Cdc, null, tr is not { ChangeTracking: true }, 90, $"Change Data Capture instance '{tr.CdcInstance}' exists. It reads the transaction log, including deletes and every intermediate update.",
                new() { "Needs the capture job (SQL Server Agent) to be running; changes are available only until the cleanup retention passes.", "The migrated columns must all be captured columns.", NoHistory + " CDC can show intermediate changes, but this tool applies the net result." }));

        var rv = t.Columns.FirstOrDefault(c => c.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase) || c.Type.Equals("rowversion", StringComparison.OrdinalIgnoreCase));
        if (rv is not null && hasKey)
            list.Add(new(Incremental.RowVersion, rv.Name, list.All(o => !o.Recommended), 80, $"Column [{rv.Name}] is a rowversion: SQL Server changes it on every insert and update, so it does not depend on any application or clock.",
                new() { "Deleted rows are invisible to it.", "The tool reads below MIN_ACTIVE_ROWVERSION() so a transaction that is still open is never skipped.", NoHistory }));

        foreach (var c in t.Columns.Where(c => ValueKinds.Of(c.Type) is ValueKind.DateTime or ValueKind.DateTimeOffset && ChangeColumn.IsMatch(c.Name)))
        {
            var indexed = indexes.Any(i => i.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase) && i.Columns.Length > 0 && i.Columns[0].Equals(c.Name, StringComparison.OrdinalIgnoreCase));
            long total = 0, nulls = 0; var known = false; if (dateStats is not null && dateStats.TryGetValue(c.Name, out var st)) { (total, nulls) = st; known = true; }
            var reliable = !c.Nullable || (known && nulls == 0);
            var why = $"Column [{c.Name}] looks like a modified date." + (reliable ? "" : known ? $" But {nulls:N0} of {total:N0} rows have no value, so those rows would never be selected." : " It allows NULL, so rows without a value would never be selected. Check the data first.") + (indexed ? "" : " It has no index to start from, so each run scans the table.");
            list.Add(new(Incremental.ModifiedDate, c.Name, reliable && list.All(o => !o.Recommended) , reliable ? 60 : 20, why,
                new() { "Only as reliable as whatever sets it: direct updates, bulk loads or triggers that skip it are missed.", "Deleted rows are invisible to it.", "The tool re-reads a few minutes before the saved point (overlap) to survive late commits and clock differences.", NoHistory }));
        }

        var pk = hasKey && t.PrimaryKey.Length == 1 && colsByName.TryGetValue(t.PrimaryKey[0], out var pkc) && ValueKinds.Of(pkc.Type) == ValueKind.Number && pkc.Identity ? pkc : null;
        if (pk is not null)
            list.Add(new(Incremental.PkRange, pk.Name, list.All(o => !o.Recommended), 30, $"[{pk.Name}] is an increasing identity key, so new rows can be taken by range.",
                new() { "Updates to rows that already moved are invisible.", "Deleted rows are invisible.", NoHistory }));

        list.Add(new(Incremental.Full, null, list.All(o => !o.Recommended), 10, "Read the whole table every time. Always correct for inserts and updates; slowest.", new() { "Rows deleted on the source stay on the destination unless you clean them up yourself.", NoHistory }));
        return list.OrderByDescending(o => o.Recommended).ThenByDescending(o => o.Score).ToList();
    }
}

public sealed record DependencyResult(List<List<string>> Levels, List<List<string>> Cycles, List<string> SelfReferencing);

public static class DependencyOrder
{
    /// <summary>Parents before children. Tables in one level do not depend on each other and may run in parallel. Tables in a foreign-key cycle cannot be ordered and are returned separately.</summary>
    public static DependencyResult Sort(IEnumerable<string> tables, IEnumerable<ForeignKeyInfo> fks)
    {
        var set = new HashSet<string>(tables, StringComparer.OrdinalIgnoreCase);
        var parents = set.ToDictionary(t => t, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var self = new List<string>();
        foreach (var f in fks)
        {
            if (!set.Contains(f.Table) || !set.Contains(f.RefTable)) continue;
            if (f.Table.Equals(f.RefTable, StringComparison.OrdinalIgnoreCase)) { if (!self.Contains(f.Table, StringComparer.OrdinalIgnoreCase)) self.Add(f.Table); continue; }
            parents[f.Table].Add(f.RefTable);
        }
        var levels = new List<List<string>>(); var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remaining = set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(t => parents[t].All(done.Contains)).ToList();
            if (ready.Count == 0) break;
            levels.Add(ready); foreach (var r in ready) done.Add(r); remaining.RemoveAll(done.Contains);
        }
        var cycles = new List<List<string>>();
        if (remaining.Count > 0) cycles.Add(remaining);
        return new DependencyResult(levels, cycles, self);
    }
}

public sealed record TypeCheck(string Level, string Message);

public static class TypeCompatibility
{
    private static int Rank(string t) => t.ToLowerInvariant() switch { "tinyint" => 1, "smallint" => 2, "int" => 3, "bigint" => 4, _ => 0 };

    /// <summary>Can values of the source column be stored in the destination column? "error" cannot, "warning" can but may lose data or fail on some values, null is fine.</summary>
    public static TypeCheck? Check(ColumnInfo s, ColumnInfo d)
    {
        var st = s.Type.ToLowerInvariant(); var dt = d.Type.ToLowerInvariant();
        if (ValueKinds.Of(s.Type) == ValueKind.Unsupported) return new("error", $"type {s.Type} cannot be migrated by this tool (spatial, hierarchyid, sql_variant, text/ntext/image are not supported); convert it or leave the column out");
        if (s.Nullable && !d.Nullable && d.Name.Length > 0) return new("warning", "the source allows NULL but the destination does not: rows with NULL will fail unless you give the column a default");
        if (st == dt)
        {
            if (st is "nvarchar" or "nchar" or "varchar" or "char" or "varbinary" or "binary")
            {
                var sl = s.MaxLength < 0 ? int.MaxValue : st.StartsWith('n') ? s.MaxLength / 2 : s.MaxLength; var dl = d.MaxLength < 0 ? int.MaxValue : dt.StartsWith('n') ? d.MaxLength / 2 : d.MaxLength;
                if (dl < sl) return new("warning", $"destination is shorter ({d.Display}) than the source ({s.Display}); long values will be rejected");
            }
            if (st is "decimal" or "numeric" && (d.Precision - d.Scale < s.Precision - s.Scale || d.Scale < s.Scale)) return new("warning", $"destination {d.Display} is narrower than source {s.Display}; large or very precise values will fail or be rounded");
            if (st is "datetime2" or "time" or "datetimeoffset" && d.Scale < s.Scale) return new("warning", $"destination keeps fewer fractional seconds ({d.Display}) than the source ({s.Display})");
            return null;
        }
        if (Rank(st) > 0 && Rank(dt) > 0) return Rank(dt) >= Rank(st) ? null : new("warning", $"{s.Display} into {d.Display}: values outside the smaller range will fail");
        if (st is "varchar" && dt is "nvarchar" or "varchar" or "char" || st is "char" && dt is "nchar" or "nvarchar" or "varchar" or "char" || st is "nvarchar" && dt is "nvarchar" or "nchar" || st is "nchar" && dt is "nvarchar" or "nchar") return null;
        if (st is "nvarchar" or "nchar" && dt is "varchar" or "char") return new("warning", "Unicode text into a non-Unicode column: characters outside the code page become '?'");
        if (st is "datetime" or "smalldatetime" or "date" && dt is "datetime2") return null;
        if (st == "datetime2" && dt is "datetime" or "smalldatetime") return new("warning", "datetime2 into datetime loses precision and range");
        if (st == "date" && dt is "datetime" or "smalldatetime") return null;
        if (Rank(st) > 0 && dt is "decimal" or "numeric" or "bigint" or "float" or "money") return null;
        if (st is "decimal" or "numeric" or "money" or "smallmoney" && dt is "decimal" or "numeric" or "money" or "float") return null;
        if (st == "bit" && Rank(dt) > 0) return null;
        if (st is "uniqueidentifier" && dt is "varchar" or "nvarchar" or "char") return new("warning", "GUID into text");
        return new("error", $"{s.Display} cannot be stored in {d.Display}");
    }
}

public sealed record DiscoveryTable(string Table, string? DestTable, bool DestExists, List<ColumnMap> Columns, List<PreflightItem> Findings, List<IncrementalOption> Options, string[] Key, string IdentityColumn, bool HasIdentity);

public static class PlanDiscovery
{
    /// <summary>Builds the starting point of a plan for the chosen tables: destination table, column mapping, key, identity handling and the recommended way to select changes. Everything is a suggestion the person can change.</summary>
    public static List<DiscoveryTable> Discover(IEnumerable<string> tables, SchemaSnapshot src, SchemaSnapshot dst, TrackingInfo? tracking, bool dbChangeTracking)
    {
        var result = new List<DiscoveryTable>();
        foreach (var name in tables)
        {
            var s = src.Find(name); var findings = new List<PreflightItem>();
            if (s is null) { result.Add(new(name, null, false, new(), new() { new("error", name, "source", "The table does not exist on the source.") }, new(), Array.Empty<string>(), "", false)); continue; }
            var d = dst.Find(name);
            var cols = new List<ColumnMap>();
            var identity = s.Columns.FirstOrDefault(c => c.Identity);
            if (d is null) findings.Add(new("error", s.Full, "destination table", "The table does not exist on the destination. Create it first (the Compare databases page lists what is missing); this tool never creates or alters tables."));
            else
            {
                var dcols = d.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var c in s.Columns)
                {
                    if (c.Computed) { findings.Add(new("info", s.Full, c.Name, "Computed column: left out (the destination computes it).")); continue; }
                    if (c.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase)) { findings.Add(new("info", s.Full, c.Name, "rowversion column: left out (the destination generates its own).")); continue; }
                    if (!dcols.TryGetValue(c.Name, out var dc)) { findings.Add(new("warning", s.Full, c.Name, "Not on the destination: left out.")); continue; }
                    if (dc.Computed) { findings.Add(new("info", s.Full, c.Name, "Computed on the destination: left out.")); continue; }
                    var chk = TypeCompatibility.Check(c, dc); if (chk is not null) findings.Add(new(chk.Level, s.Full, c.Name, chk.Message));
                    cols.Add(new ColumnMap { Source = c.Name, Dest = dc.Name });
                }
                var mapped = new HashSet<string>(cols.Select(c => c.Dest), StringComparer.OrdinalIgnoreCase);
                foreach (var dc in d.Columns.Where(x => !mapped.Contains(x.Name) && !x.Nullable && !x.Computed && !x.Identity && !x.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase)))
                    findings.Add(new("warning", d.Full, dc.Name, "Required on the destination but not provided by the source. Inserts fail unless the column has a default (the tool does not check for one); give it a constant in the mapping if needed."));
            }
            var key = s.PrimaryKey;
            if (key.Length == 0) findings.Add(new("error", s.Full, "key", "The table has no primary key. Resume, matching and reconciliation need a unique key: add one, or name the unique columns in the plan."));
            var opts = IncrementalAdvisor.Recommend(s, tracking is not null && tracking.Tables.TryGetValue(s.Full, out var t2) ? t2 : null, src.Indexes, dbChangeTracking);
            if (tracking is not null && tracking.Tables.TryGetValue(s.Full, out var tt) && tt.Temporal) findings.Add(new("warning", s.Full, "temporal", "System-versioned (temporal) table: the history table is not copied; the destination builds its own history."));
            result.Add(new(s.Full, d?.Full, d is not null, cols, findings, opts, key, identity?.Name ?? "", identity is not null));
        }
        return result;
    }
}
