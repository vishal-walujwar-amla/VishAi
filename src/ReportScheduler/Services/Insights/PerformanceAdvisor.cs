using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Insights;

public sealed class AdvisorFinding
{
    public string Id { get; set; } = "";
    /// <summary>index | query | waits | io | maintenance | configuration | blocking | querystore</summary>
    public string Category { get; set; } = "";
    /// <summary>crit | warn | info</summary>
    public string Severity { get; set; } = "info";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? Evidence { get; set; }
    public string? Impact { get; set; }
    public string? Action { get; set; }
    /// <summary>Review-before-run T-SQL. The advisor never executes it; apply it from the console or the AI tuning page.</summary>
    public string? Script { get; set; }
    public string? ScriptNote { get; set; }
}

public sealed class AdvisorReport
{
    public int Score { get; set; } = 100;
    public string Grade { get; set; } = "A";
    public string Summary { get; set; } = "";
    public string? Platform { get; set; }
    public string? Database { get; set; }
    public List<AdvisorFinding> Findings { get; set; } = new();
    public Dictionary<string, int> CategoryScores { get; set; } = new();
    public Dictionary<string, string> Metrics { get; set; } = new();
    public List<string> Notes { get; set; } = new();
}

/// <summary>
/// Rule-based performance review of one database: indexes, queries, waits, IO, statistics, Query Store, settings and live blocking.
/// Reads only DMVs and catalog views (the same library as the Monitoring panels), scores the result and proposes scripts to review.
/// No AI and no row data are involved: query text is stored with literals replaced by "?".
/// </summary>
public sealed class PerformanceAdvisor
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly AppDbContext _db;
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly MonitorAuditor _audit;
    private readonly MonitorOptions _opt;
    private readonly ILogger<PerformanceAdvisor> _log;

    public PerformanceAdvisor(AppDbContext db, MonitorTargets targets, MonitorService monitor, MonitorAuditor audit, IOptions<MonitorOptions> opt, ILogger<PerformanceAdvisor> log)
    {
        _db = db; _targets = targets; _monitor = monitor; _audit = audit; _opt = opt.Value; _log = log;
    }

    // ---------------------------------------------------------------- queueing + persistence

    public async Task<InsightRun> CreateRunAsync(string? user, MonitorTarget t, string? database, CancellationToken ct)
    {
        var run = new InsightRun
        {
            Kind = "advisor", TargetId = t.Id, TargetName = t.Name, TriggeredBy = user, Status = "Queued",
            DatabaseName = string.IsNullOrWhiteSpace(database) ? t.Connection.InitialCatalog : database.Trim()
        };
        _db.InsightRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        return run;
    }

    public async Task ExecuteRunAsync(long runId, CancellationToken ct, Action<int, string>? progress = null)
    {
        var run = await _db.InsightRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            run.Status = "Running";
            await _db.SaveChangesAsync(ct);
            var target = await _targets.GetAsync(run.TargetId, ct) ?? throw new InvalidOperationException("The server no longer exists.");
            progress?.Invoke(8, "Reading the monitoring panels and catalog views…");
            var report = await AnalyzeAsync(target, run.DatabaseName, ct);
            progress?.Invoke(95, "Writing the review…");
            run.Score = report.Score;
            run.Summary = report.Summary;
            run.ResultJson = JsonSerializer.Serialize(report, Json);
            run.DurationMs = (int)sw.ElapsedMilliseconds;
            run.Status = "Completed";
            await _db.SaveChangesAsync(ct);
            await _audit.WriteAsync(run.TriggeredBy, target, run.DatabaseName, "AdvisorReview", null, true, run.DurationMs, report.Summary);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Status = "Failed"; run.Error = "Cancelled.";
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Performance advisor run {RunId} failed.", runId);
            run.Status = "Failed";
            run.Error = ex is InvalidOperationException ? ex.Message : MonitorService.FriendlyError(ex);
            run.DurationMs = (int)sw.ElapsedMilliseconds;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- analysis

    /// <summary>One result row with typed, null-safe access by column name.</summary>
    internal sealed class Row
    {
        private readonly List<string> _cols; private readonly object?[] _v;
        public Row(List<string> cols, object?[] v) { _cols = cols; _v = v; }
        public object? this[string name] { get { var i = _cols.FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase)); return i < 0 ? null : _v[i]; } }
        public string S(string name) => Convert.ToString(this[name], CultureInfo.InvariantCulture) ?? "";
        public double D(string name) => this[name] is null ? 0 : double.TryParse(Convert.ToString(this[name], CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0;
        public long L(string name) => (long)D(name);
        public bool B(string name) => this[name] is bool b ? b : this[name] is not null && (S(name) == "1" || S(name).Equals("true", StringComparison.OrdinalIgnoreCase));
    }

    private static List<Row> Rows(PanelResult p) => p.Error is not null || p.NotApplicable is not null
        ? new() : p.Data.Rows.Select(r => new Row(p.Data.Columns, r)).ToList();

    public async Task<AdvisorReport> AnalyzeAsync(MonitorTarget t, string? database, CancellationToken ct)
    {
        var db = string.IsNullOrWhiteSpace(database) ? t.Connection.InitialCatalog : database.Trim();
        var report = new AdvisorReport { Database = db };
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        report.Platform = platform.Label();
        var n = 0;
        void Add(AdvisorFinding f) { f.Id = "a" + (++n); report.Findings.Add(f); }

        // Panels run in parallel (each on its own connection), at most four at a time.
        var gate = new SemaphoreSlim(4);
        var none = new Dictionary<string, string?>();
        async Task<PanelResult> Panel(string key, Dictionary<string, string?>? args = null)
        {
            await gate.WaitAsync(ct);
            try { return await _monitor.RunPanelAsync(t, key, db, args ?? none, ct); }
            finally { gate.Release(); }
        }
        var tMissing = Panel("missingIndexes"); var tUsage = Panel("indexUsage"); var tFrag = Panel("indexFragmentation", new() { ["minPages"] = "1000" });
        var tStats = Panel("statistics"); var tTop = Panel("topQueries", new() { ["top"] = "10", ["sort"] = "cpu" }); var tWaits = Panel("waits");
        var tIo = Panel("ioLatency"); var tQsStatus = Panel("queryStoreStatus"); var tQsReg = Panel("queryStoreRegressed"); var tDbOpts = Panel("databaseOptions");
        var tVlf = Panel("vlfs"); var tBlock = Panel("blocking"); var tInfo = Panel("serverInfo"); var tSizes = Panel("tableSizes");
        var tCustom = RunCustomQueriesAsync(t, db, gate, ct);
        await Task.WhenAll(tMissing, tUsage, tFrag, tStats, tTop, tWaits, tIo, tQsStatus, tQsReg, tDbOpts, tVlf, tBlock, tInfo, tSizes, tCustom);

        foreach (var (name, task) in new[] { ("Missing indexes", tMissing), ("Index usage", tUsage), ("Fragmentation", tFrag), ("Statistics", tStats), ("Top queries", tTop),
                     ("Waits", tWaits), ("File IO", tIo), ("Query Store status", tQsStatus), ("Query Store regressions", tQsReg), ("Database options", tDbOpts),
                     ("Log VLFs", tVlf), ("Blocking", tBlock), ("Table sizes", tSizes) })
        {
            var r = task.Result;
            if (r.Error is not null) report.Notes.Add($"{name} check skipped: {r.Error}");
            else if (r.NotApplicable is not null) report.Notes.Add($"{name}: {r.NotApplicable}");
        }

        var info = Rows(tInfo.Result).FirstOrDefault();
        FillMetrics(report, info, Rows(tTop.Result));

        CheckMissingIndexes(Rows(tMissing.Result), db, platform, Add);
        CheckUnusedIndexes(Rows(tUsage.Result), Add);
        CheckFragmentation(Rows(tFrag.Result), Add);
        CheckStatistics(Rows(tStats.Result), Add);
        CheckTopQueries(Rows(tTop.Result), db, platform == SqlPlatform.AzureDb, Add);
        CheckWaits(Rows(tWaits.Result), Add);
        CheckIo(Rows(tIo.Result), db, Add);
        CheckQueryStore(Rows(tQsStatus.Result), Rows(tQsReg.Result), Add);
        CheckDatabaseOptions(Rows(tDbOpts.Result), db, Add);
        CheckVlfs(Rows(tVlf.Result), Add);
        CheckBlocking(Rows(tBlock.Result), Add);
        CheckSizes(Rows(tSizes.Result), Add);
        CheckServerSettings(info, platform == SqlPlatform.AzureDb, Add);
        var custom = tCustom.Result;
        CheckDuplicateIndexes(custom.Duplicates, Add);
        CheckForeignKeyIndexes(custom.UnindexedFks, Add);
        CheckHeaps(custom.Heaps, Add);
        report.Notes.AddRange(custom.Notes);

        Finish(report);
        return report;
    }

    // ---- custom catalog queries (not part of the panel library)
    private sealed record CustomData(List<Row> Duplicates, List<Row> UnindexedFks, List<Row> Heaps, List<string> Notes);

    private const string DuplicateIndexSql = """
        WITH ic AS (
          SELECT i.object_id, i.index_id, i.name, i.is_unique, i.type,
            keycols = STUFF((SELECT N',' + c.name + CASE WHEN x.is_descending_key = 1 THEN N' DESC' ELSE N'' END
                             FROM sys.index_columns x JOIN sys.columns c ON c.object_id = x.object_id AND c.column_id = x.column_id
                             WHERE x.object_id = i.object_id AND x.index_id = i.index_id AND x.is_included_column = 0 ORDER BY x.key_ordinal FOR XML PATH(N'')), 1, 1, N'')
          FROM sys.indexes i
          WHERE i.index_id > 0 AND i.is_hypothetical = 0 AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND i.type IN (1, 2) AND OBJECTPROPERTY(i.object_id, 'IsUserTable') = 1)
        SELECT TOP (50) OBJECT_SCHEMA_NAME(a.object_id) AS schema_name, OBJECT_NAME(a.object_id) AS table_name, a.name AS index_name, b.name AS duplicate_of, a.keycols AS key_columns,
          (SELECT SUM(ps.used_page_count) * 8 / 1024 FROM sys.dm_db_partition_stats ps WHERE ps.object_id = a.object_id AND ps.index_id = a.index_id) AS size_mb
        FROM ic a JOIN ic b ON a.object_id = b.object_id AND a.index_id > b.index_id AND a.keycols = b.keycols AND a.type = b.type AND a.is_unique = b.is_unique
        WHERE a.keycols IS NOT NULL ORDER BY size_mb DESC;
        """;

    private const string UnindexedFkSql = """
        SELECT TOP (50) OBJECT_SCHEMA_NAME(fk.parent_object_id) AS schema_name, OBJECT_NAME(fk.parent_object_id) AS table_name, fk.name AS fk_name,
          STUFF((SELECT N',' + QUOTENAME(c.name) FROM sys.foreign_key_columns k JOIN sys.columns c ON c.object_id = k.parent_object_id AND c.column_id = k.parent_column_id
                 WHERE k.constraint_object_id = fk.object_id ORDER BY k.constraint_column_id FOR XML PATH(N'')), 1, 1, N'') AS key_columns,
          (SELECT SUM(ps.row_count) FROM sys.dm_db_partition_stats ps WHERE ps.object_id = fk.parent_object_id AND ps.index_id IN (0, 1)) AS row_count
        FROM sys.foreign_keys fk
        WHERE OBJECTPROPERTY(fk.parent_object_id, 'IsUserTable') = 1
          AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic
                          WHERE ic.object_id = fk.parent_object_id AND ic.index_id > 0 AND ic.key_ordinal = 1
                            AND ic.column_id = (SELECT TOP (1) k2.parent_column_id FROM sys.foreign_key_columns k2 WHERE k2.constraint_object_id = fk.object_id ORDER BY k2.constraint_column_id))
          AND (SELECT SUM(ps.row_count) FROM sys.dm_db_partition_stats ps WHERE ps.object_id = fk.parent_object_id AND ps.index_id IN (0, 1)) >= 10000
        ORDER BY row_count DESC;
        """;

    private const string HeapSql = """
        SELECT TOP (30) OBJECT_SCHEMA_NAME(i.object_id) AS schema_name, OBJECT_NAME(i.object_id) AS table_name, SUM(ps.row_count) AS row_count,
          CAST(SUM(ps.reserved_page_count) * 8 / 1024.0 AS decimal(18,1)) AS reserved_mb
        FROM sys.indexes i JOIN sys.dm_db_partition_stats ps ON ps.object_id = i.object_id AND ps.index_id = i.index_id
        WHERE i.index_id = 0 AND OBJECTPROPERTY(i.object_id, 'IsUserTable') = 1
        GROUP BY i.object_id HAVING SUM(ps.row_count) >= 10000 ORDER BY SUM(ps.row_count) DESC;
        """;

    private async Task<CustomData> RunCustomQueriesAsync(MonitorTarget t, string db, SemaphoreSlim gate, CancellationToken ct)
    {
        var notes = new List<string>();
        async Task<List<Row>> Run(string name, string sql)
        {
            await gate.WaitAsync(ct);
            try
            {
                await using var conn = await _targets.OpenAsync(t, db, ct);
                var sets = await SqlRunner.RunAsync(conn, sql, null, _opt.PanelTimeoutSeconds, 200, ct);
                var set = sets.FirstOrDefault() ?? new ResultSetDto();
                return set.Rows.Select(r => new Row(set.Columns, r)).ToList();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { lock (notes) notes.Add($"{name} check skipped: {MonitorService.FriendlyError(ex)}"); return new(); }
            finally { gate.Release(); }
        }
        var dup = Run("Duplicate indexes", DuplicateIndexSql); var fk = Run("Foreign key index", UnindexedFkSql); var heap = Run("Heap tables", HeapSql);
        await Task.WhenAll(dup, fk, heap);
        return new CustomData(dup.Result, fk.Result, heap.Result, notes);
    }

    // ---- checks (all static-friendly: take rows, add findings)

    private static void FillMetrics(AdvisorReport r, Row? info, List<Row> top)
    {
        if (info is null) return;
        void M(string label, string col, string? suffix = null) { var v = info[col]; if (v is not null && Convert.ToString(v) != "") r.Metrics[label] = Convert.ToString(v, CultureInfo.InvariantCulture) + suffix; }
        M("CPU cores", "cpu_count"); M("Memory (MB)", "physical_memory_mb"); M("Page life expectancy (s)", "ple_sec"); M("MAXDOP", "maxdop");
        M("Cost threshold", "cost_threshold"); M("Edition", "edition"); M("Service tier", "service_tier"); M("Objective", "service_objective");
    }

    internal static string TwoPart(string statement)
    {
        // "[db].[schema].[table]" -> "[schema].[table]"
        var parts = Regex.Matches(statement ?? "", @"\[[^\]]+\]").Select(m => m.Value).ToList();
        return parts.Count >= 2 ? parts[^2] + "." + parts[^1] : statement ?? "";
    }

    private static string SafeName(string s, int max) => Regex.Replace(s, @"[^A-Za-z0-9_]+", "_").Trim('_') is { Length: > 0 } x ? (x.Length <= max ? x : x[..max]) : "idx";

    private static void CheckMissingIndexes(List<Row> rows, string db, SqlPlatform platform, Action<AdvisorFinding> add)
    {
        var mine = rows.Where(r => platform == SqlPlatform.AzureDb || r.S("database_name").Equals(db, StringComparison.OrdinalIgnoreCase)).Take(8).ToList();
        foreach (var r in mine)
        {
            var impact = r.D("improvement_measure");
            if (impact < 1000) continue;
            var table = TwoPart(r.S("table_name"));
            var keys = string.Join(", ", new[] { r.S("equality_columns"), r.S("inequality_columns") }.Where(s => s != ""));
            if (keys == "") continue;
            var inc = r.S("included_columns");
            var name = $"IX_{SafeName(table.Replace("[", "").Replace("]", "").Replace(".", "_"), 40)}_{SafeName(Regex.Replace(keys, @"[\[\]]", "").Replace(", ", "_"), 50)}";
            add(new AdvisorFinding
            {
                Category = "index", Severity = impact >= 5_000_000 ? "crit" : impact >= 100_000 ? "warn" : "info",
                Title = $"Missing index on {table} ({Regex.Replace(keys, @"[\[\]]", "")})",
                Detail = $"The optimizer wanted this index {r.L("user_seeks"):N0} time(s) for seeks and {r.L("user_scans"):N0} for scans, and estimates it would cut the cost of those queries by {r.D("avg_user_impact"):0}%.",
                Evidence = $"improvement score {impact:N0}; last wanted {r.S("last_user_seek")}",
                Impact = "Fewer reads and lower CPU for the queries that filter or join on these columns.",
                Action = "Check existing indexes on the table first and merge overlapping suggestions. Every new index slows writes and uses space.",
                Script = $"CREATE NONCLUSTERED INDEX {SqlIdent.Quote(name)} ON {table} ({keys})" + (inc != "" ? $" INCLUDE ({inc})" : "") + ";",
                ScriptNote = "Add WITH (ONLINE = ON) on Azure SQL or Enterprise edition to avoid blocking while it builds."
            });
        }
    }

    private static void CheckUnusedIndexes(List<Row> rows, Action<AdvisorFinding> add)
    {
        var unused = rows.Where(r => r.S("note") != "" && (r.D("size_mb") >= 1 || r.D("user_updates") >= 1000)).OrderByDescending(r => r.D("user_updates") * Math.Max(1, r.D("size_mb"))).ToList();
        if (unused.Count == 0) return;
        var mb = unused.Sum(r => r.D("size_mb")); var updates = unused.Sum(r => r.D("user_updates"));
        var sb = new StringBuilder("-- Review each one: usage counters reset when the server restarts, so make sure it has been up through a full business cycle.\n");
        foreach (var r in unused.Take(10))
            sb.AppendLine($"DROP INDEX {SqlIdent.Quote(r.S("index_name"))} ON {SqlIdent.Quote(r.S("schema_name"))}.{SqlIdent.Quote(r.S("table_name"))};   -- {r.D("size_mb"):N0} MB, {r.L("user_updates"):N0} writes, 0 reads");
        add(new AdvisorFinding
        {
            Category = "index", Severity = mb >= 500 || updates >= 1_000_000 ? "warn" : "info",
            Title = $"{unused.Count} index(es) are written to but never read ({mb:N0} MB)",
            Detail = $"These nonclustered indexes show no seeks, scans or lookups since the last restart, yet every insert/update/delete ({updates:N0} so far) has to maintain them.",
            Evidence = string.Join("; ", unused.Take(5).Select(r => $"{r.S("table_name")}.{r.S("index_name")} ({r.D("size_mb"):N0} MB)")),
            Impact = "Faster writes, smaller backups and less storage.",
            Action = "Confirm they are not used by rare jobs (month-end), then drop. Keep a CREATE script so you can restore them.",
            Script = sb.ToString().TrimEnd(), ScriptNote = "Dropping an index is not reversible without recreating it. Script it first."
        });
    }

    private static void CheckDuplicateIndexes(List<Row> rows, Action<AdvisorFinding> add)
    {
        if (rows.Count == 0) return;
        var sb = new StringBuilder();
        foreach (var r in rows.Take(10))
            sb.AppendLine($"DROP INDEX {SqlIdent.Quote(r.S("index_name"))} ON {SqlIdent.Quote(r.S("schema_name"))}.{SqlIdent.Quote(r.S("table_name"))};   -- same keys ({r.S("key_columns")}) as {r.S("duplicate_of")}");
        add(new AdvisorFinding
        {
            Category = "index", Severity = "warn",
            Title = $"{rows.Count} duplicate index(es): identical keys on the same table",
            Detail = "Two indexes with the same key columns do the same job; both are maintained on every write and the second only wastes space.",
            Evidence = string.Join("; ", rows.Take(5).Select(r => $"{r.S("table_name")}: {r.S("index_name")} = {r.S("duplicate_of")}")),
            Impact = "Cheaper writes and less storage with no loss in read speed.",
            Action = "Compare the INCLUDE columns, keep the better index and drop the other.",
            Script = sb.ToString().TrimEnd(), ScriptNote = "Check included columns and any index hints in code before dropping."
        });
    }

    private static void CheckForeignKeyIndexes(List<Row> rows, Action<AdvisorFinding> add)
    {
        if (rows.Count == 0) return;
        var sb = new StringBuilder();
        foreach (var r in rows.Take(10))
            sb.AppendLine($"CREATE NONCLUSTERED INDEX {SqlIdent.Quote("IX_" + SafeName(r.S("table_name"), 40) + "_" + SafeName(Regex.Replace(r.S("key_columns"), @"[\[\]]", ""), 50))} ON {SqlIdent.Quote(r.S("schema_name"))}.{SqlIdent.Quote(r.S("table_name"))} ({r.S("key_columns")});");
        add(new AdvisorFinding
        {
            Category = "index", Severity = rows.Any(r => r.D("row_count") >= 1_000_000) ? "warn" : "info",
            Title = $"{rows.Count} foreign key(s) on large tables have no supporting index",
            Detail = "Without an index on the child column, every delete or update on the parent table scans the whole child table, and joins on the key are slow.",
            Evidence = string.Join("; ", rows.Take(5).Select(r => $"{r.S("table_name")}({Regex.Replace(r.S("key_columns"), @"[\[\]]", "")}) {r.D("row_count"):N0} rows")),
            Impact = "Faster parent deletes/updates and joins; fewer blocking incidents.",
            Action = "Create an index that starts with the foreign key columns.", Script = sb.ToString().TrimEnd(),
            ScriptNote = "Add WITH (ONLINE = ON) on Azure SQL or Enterprise edition."
        });
    }

    private static void CheckHeaps(List<Row> rows, Action<AdvisorFinding> add)
    {
        if (rows.Count == 0) return;
        add(new AdvisorFinding
        {
            Category = "index", Severity = rows.Any(r => r.D("row_count") >= 1_000_000) ? "warn" : "info",
            Title = $"{rows.Count} large table(s) are heaps (no clustered index)",
            Detail = "Heaps suffer from forwarded records, cannot reuse space well after deletes, and make lookups and deletes slower.",
            Evidence = string.Join("; ", rows.Take(6).Select(r => $"{r.S("schema_name")}.{r.S("table_name")} {r.D("row_count"):N0} rows")),
            Impact = "More predictable scans, space reuse and faster key lookups.",
            Action = "Add a clustered index (or primary key) on a narrow, unique, ever-increasing column. Test on a copy for the largest tables."
        });
    }

    private static void CheckFragmentation(List<Row> rows, Action<AdvisorFinding> add)
    {
        var todo = rows.Where(r => !r.S("recommendation").Equals("OK", StringComparison.OrdinalIgnoreCase)).OrderByDescending(r => r.D("fragmentation_pct") * r.D("page_count")).ToList();
        if (todo.Count == 0) return;
        var rebuild = todo.Count(r => r.S("recommendation") == "REBUILD");
        var sb = new StringBuilder();
        foreach (var r in todo.Take(12))
            sb.AppendLine($"ALTER INDEX {SqlIdent.Quote(r.S("index_name"))} ON {SqlIdent.Quote(r.S("schema_name"))}.{SqlIdent.Quote(r.S("table_name"))} {r.S("recommendation")};   -- {r.D("fragmentation_pct"):0.#}% of {r.D("size_mb"):N0} MB");
        add(new AdvisorFinding
        {
            Category = "maintenance", Severity = rebuild > 0 && todo.Any(r => r.S("recommendation") == "REBUILD" && r.D("size_mb") >= 500) ? "warn" : "info",
            Title = $"{todo.Count} fragmented index(es) over 1,000 pages ({rebuild} need a rebuild)",
            Detail = "Fragmented indexes read more pages than necessary. On SSD or cloud storage the effect is smaller than on spinning disks, so prioritise the large, heavily scanned ones.",
            Evidence = string.Join("; ", todo.Take(4).Select(r => $"{r.S("table_name")}.{r.S("index_name")} {r.D("fragmentation_pct"):0.#}%")),
            Impact = "Fewer page reads for scans and range seeks; better compression of space.",
            Action = "Schedule index maintenance (rebuild above 30%, reorganize 5-30%) in a quiet window, not in business hours.",
            Script = sb.ToString().TrimEnd(), ScriptNote = "Rebuilds are heavy on log and IO. Use ONLINE = ON where the edition allows."
        });
    }

    private static void CheckStatistics(List<Row> rows, Action<AdvisorFinding> add)
    {
        var stale = rows.Where(r => r.D("rows") >= 1000 && r.D("modified_pct") >= 20 && r.D("days_old") >= 2).OrderByDescending(r => r.D("modification_counter")).ToList();
        if (stale.Count == 0) return;
        var sb = new StringBuilder();
        foreach (var r in stale.Take(12))
            sb.AppendLine($"UPDATE STATISTICS {SqlIdent.Quote(r.S("schema_name"))}.{SqlIdent.Quote(r.S("table_name"))} {SqlIdent.Quote(r.S("stats_name"))} WITH FULLSCAN;   -- {r.D("modified_pct"):0.#}% changed, {r.D("days_old"):N0} days old");
        add(new AdvisorFinding
        {
            Category = "maintenance", Severity = stale.Any(r => r.D("modified_pct") >= 50 && r.D("rows") >= 100_000) ? "warn" : "info",
            Title = $"{stale.Count} statistics are stale (over 20% of rows changed)",
            Detail = "The optimizer chooses plans from statistics. When a large share of a table has changed since they were built, estimates are wrong and plans degrade.",
            Evidence = string.Join("; ", stale.Take(4).Select(r => $"{r.S("table_name")}.{r.S("stats_name")} {r.D("modified_pct"):0.#}% modified")),
            Impact = "Better row estimates, so the optimizer picks the right joins and indexes.",
            Action = "Update statistics (FULLSCAN for important tables) and schedule it after big loads.",
            Script = sb.ToString().TrimEnd()
        });
    }

    private static readonly Regex SystemQuery = new(@"(\bsys\.[a-z_]+|\bINFORMATION_SCHEMA\.|msdb\.dbo\.|\bsp_server_diagnostics|\bfn_dblog)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True for statements that only read the engine's own catalog / DMVs (monitoring tools, SSMS): tuning them helps nobody.</summary>
    internal static bool IsSystemQuery(string? text) => !string.IsNullOrEmpty(text) && SystemQuery.IsMatch(text);

    private static void CheckTopQueries(List<Row> all, string db, bool perDatabase, Action<AdvisorFinding> add)
    {
        var rows = all.Where(r => (perDatabase || r.S("database_name").Equals(db, StringComparison.OrdinalIgnoreCase)) && !IsSystemQuery(r.S("query_text"))).ToList();
        var totalCpu = rows.Sum(r => r.D("total_cpu_ms"));
        foreach (var r in rows.Take(3))
        {
            var avgCpu = r.D("avg_cpu_ms"); var avgReads = r.D("avg_logical_reads"); var share = totalCpu > 0 ? r.D("total_cpu_ms") * 100 / totalCpu : 0;
            // A big share of a tiny total is not a problem: a share only counts when the query really burns CPU.
            var dominant = share >= 40 && r.D("total_cpu_ms") >= 5000 && avgCpu >= 50;
            if (avgCpu < 500 && avgReads < 100_000 && !dominant) continue;
            add(new AdvisorFinding
            {
                Category = "query", Severity = avgCpu >= 5000 || share >= 60 ? "crit" : "warn",
                Title = $"Heavy query{(r.S("object_name") != "" ? " in " + r.S("object_name") : "")}: {avgCpu:N0} ms CPU per run, {r.L("execution_count"):N0} runs",
                Detail = $"Averages {avgCpu:N0} ms CPU, {r.D("avg_duration_ms"):N0} ms elapsed and {avgReads:N0} logical reads per execution; {share:0}% of the CPU used by the top queries. Plan created {r.S("plan_created")}.",
                Evidence = LiteralRedactor.Redact(r.S("query_text"), 700),
                Impact = "Tuning the top consumer frees the most CPU and IO for everything else.",
                Action = "Look at its execution plan for scans, key lookups, implicit conversions and parameter sniffing. Missing/duplicate index findings above often explain it. The AI tuning page can analyse it in depth."
            });
        }
    }

    private static readonly (string Pattern, string Title, string Cause, string Action)[] WaitMap =
    {
        (@"^PAGEIOLATCH_", "Waiting on data page reads from storage", "Data is read from disk because it is not in memory, or storage is slow, or queries scan too much.", "Check missing indexes and heavy scans, memory sizing (page life expectancy) and file IO latency."),
        (@"^(WRITELOG|LOGBUFFER|LOG_RATE_GOVERNOR)$", "Waiting on transaction log writes", "Commits wait for the log to harden to disk, or the Azure log rate cap is reached.", "Batch small transactions, move the log to faster storage, or raise the service tier on Azure SQL."),
        (@"^LCK_M_", "Waiting on locks (blocking)", "Sessions queue behind others holding conflicting locks.", "Shorten transactions, add the indexes that let queries touch fewer rows, consider READ_COMMITTED_SNAPSHOT."),
        (@"^(CXPACKET|CXCONSUMER|CXSYNC_PORT|CXSYNC_CONSUMER)$", "Parallelism waits", "Queries run in parallel; skewed or tiny parallel plans waste threads.", "Review MAXDOP and cost threshold for parallelism (50 is a common starting point) and tune the biggest scans."),
        (@"^SOS_SCHEDULER_YIELD$", "CPU pressure", "Runnable queries wait for CPU time.", "Tune the top CPU queries first; only then add cores / a higher tier."),
        (@"^RESOURCE_SEMAPHORE$", "Waiting on memory grants", "Queries wait for the memory they need for sorts and hashes.", "Fix bad cardinality estimates (statistics), avoid huge sorts, check max server memory."),
        (@"^ASYNC_NETWORK_IO$", "Client is slow to consume results", "The server is ready but the application reads rows slowly, or returns far too many rows.", "Return fewer rows (filter and page in SQL) and fix row-by-row processing in the application."),
        (@"^THREADPOOL$", "Worker thread starvation", "No free workers: usually many long blocked or parallel requests.", "Find and resolve blocking, reduce parallelism and the connection pool size pressure."),
        (@"^(PAGELATCH_UP|PAGELATCH_EX|PAGELATCH_SH)$", "Page latch contention (often TempDB or hot pages)", "Many sessions hit the same in-memory page.", "Use several equally sized TempDB files and avoid sequential-key hot spots on busy tables."),
    };

    private static void CheckWaits(List<Row> rows, Action<AdvisorFinding> add)
    {
        var seen = new HashSet<string>();
        foreach (var r in rows.Take(8))
        {
            var pct = r.D("pct");
            if (pct < 10 || r.D("wait_sec") < 60) continue;
            foreach (var (pattern, title, cause, action) in WaitMap)
            {
                if (!Regex.IsMatch(r.S("wait_type"), pattern) || !seen.Add(title)) continue;
                add(new AdvisorFinding
                {
                    Category = "waits", Severity = pct >= 30 ? "warn" : "info",
                    Title = $"{title} ({r.S("wait_type")}, {pct:0.#}% of waits)",
                    Detail = cause, Evidence = $"{r.D("wait_sec"):N0} s total, {r.D("avg_wait_ms"):N1} ms average over {r.L("waiting_tasks_count"):N0} waits",
                    Impact = "Waits show what the server spends its time waiting for: fixing the top one speeds up everything behind it.", Action = action
                });
                break;
            }
        }
    }

    private static void CheckIo(List<Row> rows, string db, Action<AdvisorFinding> add)
    {
        foreach (var r in rows.Where(r => r.S("database_name").Equals(db, StringComparison.OrdinalIgnoreCase) || r.S("database_name").Equals("tempdb", StringComparison.OrdinalIgnoreCase)).Take(12))
        {
            var isLog = r.S("type_desc").Equals("LOG", StringComparison.OrdinalIgnoreCase);
            var rd = r.D("avg_read_ms"); var wr = r.D("avg_write_ms");
            var readBad = !isLog && rd >= 20 && r.L("num_of_reads") >= 10_000;
            var writeBad = wr >= (isLog ? 10 : 20) && r.L("num_of_writes") >= 10_000;
            if (!readBad && !writeBad) continue;
            var crit = (!isLog && rd >= 50) || wr >= (isLog ? 30 : 50);
            add(new AdvisorFinding
            {
                Category = "io", Severity = crit ? "crit" : "warn",
                Title = $"Slow {(isLog ? "log" : "data")} file IO on {r.S("database_name")}/{r.S("logical_name")}: {(readBad ? $"{rd:N0} ms reads" : "")}{(readBad && writeBad ? ", " : "")}{(writeBad ? $"{wr:N0} ms writes" : "")}",
                Detail = $"Average latency since the last restart (reads {rd:N1} ms over {r.L("num_of_reads"):N0}, writes {wr:N1} ms over {r.L("num_of_writes"):N0}). Healthy is under 10 ms for data and under 5 ms for log.",
                Evidence = $"{r.D("read_mb"):N0} MB read, {r.D("written_mb"):N0} MB written, file size {r.D("size_mb"):N0} MB",
                Impact = "Every query that touches this file waits on storage.", Action = "Reduce IO with indexes and tuning first. If it persists, move to faster storage or a higher tier (IOPS limits)."
            });
        }
    }

    private static void CheckQueryStore(List<Row> status, List<Row> regressed, Action<AdvisorFinding> add)
    {
        var s = status.FirstOrDefault();
        if (s is not null && !s.S("actual_state_desc").Equals("READ_WRITE", StringComparison.OrdinalIgnoreCase))
        {
            var off = string.IsNullOrEmpty(s.S("actual_state_desc")) || s.S("actual_state_desc").Equals("OFF", StringComparison.OrdinalIgnoreCase);
            add(new AdvisorFinding
            {
                Category = "querystore", Severity = off ? "warn" : "info",
                Title = off ? "Query Store is off" : $"Query Store is {s.S("actual_state_desc")}{(s.S("readonly_reason") is { Length: > 0 } rr && rr != "0" ? $" (reason {rr})" : "")}",
                Detail = "Query Store records query plans and runtime statistics over time. Without it you cannot see regressions, compare plans or force a good plan.",
                Impact = "Enables plan regression detection, plan forcing and history for tuning.", Action = "Turn it on (low overhead on current versions) and raise max size if it went read-only.",
                Script = "ALTER DATABASE CURRENT SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = AUTO);",
                ScriptNote = "Available on SQL Server 2016+ and Azure SQL."
            });
        }
        foreach (var r in regressed.Take(5))
        {
            var x = r.D("regression_x");
            add(new AdvisorFinding
            {
                Category = "querystore", Severity = x >= 10 ? "crit" : "warn",
                Title = $"Query {r.S("query_id")} got {x:0.#}x slower after a plan change",
                Detail = $"Currently {r.D("current_avg_ms"):N1} ms on plan {r.S("current_plan_id")}; plan {r.S("best_plan_id")} averaged {r.D("best_avg_ms"):N1} ms ({r.L("executions"):N0} executions, {r.L("plans")} plans).",
                Evidence = LiteralRedactor.Redact(r.S("query_text"), 500),
                Impact = "Forcing the better plan restores the old speed immediately.", Action = "Verify the plan is still valid (indexes exist), force it, then fix the cause (statistics, parameter sniffing).",
                Script = $"EXEC sp_query_store_force_plan @query_id = {r.L("query_id")}, @plan_id = {r.L("best_plan_id")};", ScriptNote = "Undo with sp_query_store_unforce_plan."
            });
        }
    }

    private static void CheckDatabaseOptions(List<Row> rows, string db, Action<AdvisorFinding> add)
    {
        var d = rows.FirstOrDefault(r => r.S("name").Equals(db, StringComparison.OrdinalIgnoreCase)) ?? (rows.Count == 1 ? rows[0] : null);
        if (d is null) return;
        var q = SqlIdent.Quote(d.S("name"));
        void Flag(bool bad, string sev, string title, string detail, string script)
        {
            if (!bad) return;
            add(new AdvisorFinding { Category = "configuration", Severity = sev, Title = title, Detail = detail, Action = "Change the setting.", Impact = "Avoids avoidable stalls and bad plans.", Script = script });
        }
        Flag(d.B("is_auto_close_on"), "warn", "AUTO_CLOSE is on", "The database closes after the last connection and reopens on the next one, causing delays and cache loss.", $"ALTER DATABASE {q} SET AUTO_CLOSE OFF;");
        Flag(d.B("is_auto_shrink_on"), "warn", "AUTO_SHRINK is on", "Automatic shrinking fragments indexes and wastes IO growing and shrinking files in a loop.", $"ALTER DATABASE {q} SET AUTO_SHRINK OFF;");
        Flag(d.S("page_verify_option_desc") is { Length: > 0 } pv && !pv.Equals("CHECKSUM", StringComparison.OrdinalIgnoreCase), "crit", $"PAGE_VERIFY is {d.S("page_verify_option_desc")}, not CHECKSUM", "Without checksums, silent storage corruption can go undetected.", $"ALTER DATABASE {q} SET PAGE_VERIFY CHECKSUM;");
        Flag(d.Has("is_auto_create_stats_on") && !d.B("is_auto_create_stats_on"), "warn", "Automatic statistics creation is off", "The optimizer cannot create the column statistics it needs, so estimates degrade.", $"ALTER DATABASE {q} SET AUTO_CREATE_STATISTICS ON;");
        Flag(d.Has("is_auto_update_stats_on") && !d.B("is_auto_update_stats_on"), "warn", "Automatic statistics update is off", "Statistics go stale as data changes, producing poor plans.", $"ALTER DATABASE {q} SET AUTO_UPDATE_STATISTICS ON;");
        if (d.L("compatibility_level") is > 0 and < 130)
            add(new AdvisorFinding
            {
                Category = "configuration", Severity = "info", Title = $"Compatibility level is {d.L("compatibility_level")}", Impact = "Newer levels unlock the modern cardinality estimator and intelligent query processing.",
                Detail = "Older compatibility levels use older optimizer behaviour and miss newer performance features.", Action = "Test the application on a newer level (use Query Store to catch regressions), then upgrade."
            });
        if (d.Has("is_read_committed_snapshot_on") && !d.B("is_read_committed_snapshot_on") && !d.S("name").Equals("master", StringComparison.OrdinalIgnoreCase))
            add(new AdvisorFinding
            {
                Category = "configuration", Severity = "info", Title = "READ_COMMITTED_SNAPSHOT is off",
                Detail = "Readers block behind writers under the default isolation. Row versioning removes most reader/writer blocking at the cost of TempDB/version store space.",
                Impact = "Far less blocking in busy OLTP systems.", Action = "Test, then enable in a quiet window (needs exclusive access to switch).", Script = $"ALTER DATABASE {q} SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;",
                ScriptNote = "WITH ROLLBACK IMMEDIATE disconnects other sessions. Plan a window."
            });
    }

    private static void CheckVlfs(List<Row> rows, Action<AdvisorFinding> add)
    {
        var r = rows.FirstOrDefault();
        if (r is null) return;
        var count = r.L("vlf_count");
        if (count <= 300) return;
        add(new AdvisorFinding
        {
            Category = "configuration", Severity = count > 1000 ? "warn" : "info", Title = $"{count:N0} virtual log files",
            Detail = "A log grown in many tiny steps has hundreds of virtual log files, which slows recovery, restores and log backups.",
            Evidence = $"{count:N0} VLFs, {r.D("log_size_mb"):N0} MB log", Impact = "Faster startup recovery and log operations.",
            Action = "Take a log backup, shrink the log once, then regrow it in a few large steps (for example 4-8 GB) and set a sensible growth size."
        });
    }

    private static void CheckBlocking(List<Row> rows, Action<AdvisorFinding> add)
    {
        if (rows.Count == 0) return;
        var heads = rows.Select(r => r.S("blocker_session")).Distinct().Take(5).ToList();
        var worst = rows.Max(r => r.D("waiting_sec"));
        add(new AdvisorFinding
        {
            Category = "blocking", Severity = rows.Count >= 5 || worst >= 120 ? "crit" : "warn",
            Title = $"{rows.Count} session(s) blocked right now (longest {worst:N0} s)",
            Detail = $"Head blocker session(s): {string.Join(", ", heads)}. Blocked work is waiting and may time out.",
            Evidence = string.Join("; ", rows.Take(3).Select(r => $"session {r.S("blocked_session")} waits {r.D("waiting_sec"):N0}s on {r.S("wait_type")} ({r.S("blocker_login")})")),
            Impact = "Users see hangs and timeouts while the blocker holds its locks.",
            Action = "Open Monitoring → this server → Blocking to see the statements, ask the owner to commit or roll back, and kill only as a last resort."
        });
    }

    private static void CheckSizes(List<Row> rows, Action<AdvisorFinding> add)
    {
        var over = rows.Where(r => r.D("data_mb") >= 100 && r.D("index_mb") >= r.D("data_mb") * 2).Take(8).ToList();
        if (over.Count == 0) return;
        add(new AdvisorFinding
        {
            Category = "index", Severity = "info", Title = $"{over.Count} table(s) carry far more index than data",
            Detail = "When index storage is more than twice the data, writes pay for many indexes. Often a sign of redundant or unused indexes.",
            Evidence = string.Join("; ", over.Take(4).Select(r => $"{r.S("table_name")}: data {r.D("data_mb"):N0} MB, indexes {r.D("index_mb"):N0} MB")),
            Impact = "Cheaper writes and smaller storage.", Action = "Review the unused and duplicate index findings for these tables."
        });
    }

    private static void CheckServerSettings(Row? info, bool azureDb, Action<AdvisorFinding> add)
    {
        if (info is null || azureDb) return;
        var cores = info.L("cpu_count"); var maxdop = info["maxdop"] is null ? -1 : info.L("maxdop"); var cost = info["cost_threshold"] is null ? -1 : info.L("cost_threshold");
        var maxMem = info.L("max_server_memory_mb"); var physical = info.L("physical_memory_mb");
        if (cost == 5)
            add(new AdvisorFinding
            {
                Category = "configuration", Severity = "info", Title = "Cost threshold for parallelism is the default (5)",
                Detail = "At 5, many small queries go parallel and waste threads. Modern guidance starts at 50 and adjusts from there.", Impact = "Fewer needless parallel plans and CXPACKET waits.",
                Script = "EXEC sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sp_configure 'cost threshold for parallelism', 50; RECONFIGURE;", ScriptNote = "Applies server-wide. Test on non-production first."
            });
        if (maxdop == 0 && cores > 8)
            add(new AdvisorFinding
            {
                Category = "configuration", Severity = "info", Title = $"MAXDOP is 0 on a {cores}-core server",
                Detail = "Unlimited parallelism lets one query take every core. Microsoft guidance caps it at 8 (or the cores per NUMA node).", Impact = "Less thread starvation and fewer parallelism waits.",
                Script = "EXEC sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sp_configure 'max degree of parallelism', 8; RECONFIGURE;", ScriptNote = "Applies server-wide."
            });
        if (maxMem >= 2_147_483_647 && physical > 0)
            add(new AdvisorFinding
            {
                Category = "configuration", Severity = "warn", Title = "Max server memory is unlimited",
                Detail = $"SQL Server can take all {physical:N0} MB and starve the operating system, causing paging. Leave memory for the OS (about 10% or at least 4 GB).",
                Impact = "Avoids OS memory pressure and instability.",
                Script = $"EXEC sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sp_configure 'max server memory (MB)', {Math.Max(1024, physical - Math.Max(4096, physical / 10))}; RECONFIGURE;",
                ScriptNote = "Value shown leaves the larger of 4 GB or 10% for the OS. Adjust if other software shares the machine."
            });
    }

    // ---------------------------------------------------------------- scoring

    private static readonly Dictionary<string, double> Weight = new() { ["crit"] = 10, ["warn"] = 4, ["info"] = 1 };

    public static void Finish(AdvisorReport r)
    {
        var order = new Dictionary<string, int> { ["crit"] = 0, ["warn"] = 1, ["info"] = 2 };
        r.Findings = r.Findings.OrderBy(f => order.GetValueOrDefault(f.Severity, 3)).ToList();
        var pen = r.Findings.GroupBy(f => f.Category).ToDictionary(g => g.Key, g => Math.Min(40.0, g.Sum(f => Weight.GetValueOrDefault(f.Severity, 1))));
        r.Score = (int)Math.Round(Math.Max(0, 100 - pen.Values.Sum()));
        r.Grade = r.Score >= 90 ? "A" : r.Score >= 80 ? "B" : r.Score >= 70 ? "C" : r.Score >= 55 ? "D" : "F";
        foreach (var cat in new[] { "index", "query", "waits", "io", "maintenance", "configuration", "blocking", "querystore" })
            r.CategoryScores[cat] = (int)Math.Round(100 - pen.GetValueOrDefault(cat, 0) * 100 / 40.0);
        var c = r.Findings.Count(f => f.Severity == "crit"); var w = r.Findings.Count(f => f.Severity == "warn"); var i = r.Findings.Count(f => f.Severity == "info");
        r.Summary = $"Score {r.Score} ({r.Grade}): {c} critical, {w} warning(s), {i} suggestion(s).";
    }

    public static AdvisorReport? ReadReport(InsightRun run) =>
        string.IsNullOrEmpty(run.ResultJson) ? null : JsonSerializer.Deserialize<AdvisorReport>(run.ResultJson, Json);
}

internal static class RowExtensions
{
    public static bool Has(this PerformanceAdvisor.Row r, string col) => r[col] is not null;
}
