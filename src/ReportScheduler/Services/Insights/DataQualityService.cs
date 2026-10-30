using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Insights;

public sealed class QualityFinding
{
    public string Id { get; set; } = "";
    /// <summary>structure | integrity | completeness | uniqueness | validity | freshness | custom</summary>
    public string Category { get; set; } = "";
    /// <summary>crit | warn | info</summary>
    public string Severity { get; set; } = "info";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? Table { get; set; }
    public string? Column { get; set; }
    public long? Count { get; set; }
    public long? Total { get; set; }
    /// <summary>Read-only query that shows the offending rows (copy it into the console).</summary>
    public string? Sql { get; set; }
    public string? Suggestion { get; set; }
}

public sealed class QualityReport
{
    public int Score { get; set; } = 100;
    public string Grade { get; set; } = "A";
    public string Summary { get; set; } = "";
    public List<QualityFinding> Findings { get; set; } = new();
    public Dictionary<string, int> CategoryScores { get; set; } = new();
    public int TablesTotal { get; set; }
    public int TablesProfiled { get; set; }
    public int ColumnsProfiled { get; set; }
    public long RowsSampled { get; set; }
    public int RulesRun { get; set; }
    public int RulesFailed { get; set; }
    public List<string> Notes { get; set; } = new();
    public bool Truncated { get; set; }
}

/// <summary>
/// Rule-based data quality scan: structure, referential integrity (declared-but-untrusted and implied keys), completeness, validity,
/// uniqueness and freshness, plus the user's own rules. Metadata checks cover the whole database; column profiling reads a bounded sample.
/// No AI is involved and no row values leave the server: findings carry counts and column names only.
/// </summary>
public sealed class DataQualityService
{
    private static readonly Regex AmountName = new(@"(price|amount|total|qty|quantity|cost|balance|discount|tax|fee|weight)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StrongDateName = new(@"(created|modified|updated|inserted|registered|ordered|placed|submitted)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AuditDateName = new(@"(modified|updated|created|inserted)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Natural keys only on entity-like tables: an Email on Orders or a CountryCode on Addresses repeats legitimately.
    private static readonly Regex UniqueName = new(@"(email|sku|username|loginname|externalid)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EntityTable = new(@"(user|customer|account|member|employee|contact|product|vendor|supplier|person|client|login)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FillName = new(@"(email|sku|code|phone)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] Skip = { "text", "ntext", "image", "geography", "geometry", "hierarchyid", "sql_variant", "timestamp", "rowversion", "xml" };
    private static readonly string[] Strings = { "varchar", "nvarchar", "char", "nchar" };
    private static readonly string[] DateTypes = { "date", "datetime", "datetime2", "smalldatetime" };
    private static readonly string[] Numbers = { "int", "bigint", "smallint", "decimal", "numeric", "money", "smallmoney", "float", "real" };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly AppDbContext _db;
    private readonly MonitorTargets _targets;
    private readonly MonitorAuditor _audit;
    private readonly MonitorOptions _opt;
    private readonly ILogger<DataQualityService> _log;

    public DataQualityService(AppDbContext db, MonitorTargets targets, MonitorAuditor audit, IOptions<MonitorOptions> opt, ILogger<DataQualityService> log)
    {
        _db = db; _targets = targets; _audit = audit; _opt = opt.Value; _log = log;
    }

    // ---------------------------------------------------------------- queueing + persistence

    public async Task<InsightRun> CreateRunAsync(string? user, MonitorTarget t, string? database, CancellationToken ct)
    {
        var run = new InsightRun
        {
            Kind = "quality", TargetId = t.Id, TargetName = t.Name, TriggeredBy = user, Status = "Queued",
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
            var rules = await _db.DataQualityRules.Where(r => r.Enabled && r.TargetId == run.TargetId && (r.DatabaseName == null || r.DatabaseName == run.DatabaseName)).ToListAsync(ct);

            var hints = await _db.DataQualityKeyHints.AsNoTracking().Where(h => h.TargetId == run.TargetId && (h.DatabaseName == null || h.DatabaseName == run.DatabaseName)).ToListAsync(ct);
            var report = await ScanAsync(target, run.DatabaseName, rules, ct, progress, hints.Select(h => new KeyHint(h.TableName, h.ColumnName, h.Mode, (h.KeyColumns ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList())).ToList());
            // ScanAsync recorded LastRun/LastViolations on the tracked rule entities; SaveChanges below persists them.
            run.Score = report.Score;
            run.Summary = report.Summary;
            run.ResultJson = JsonSerializer.Serialize(report, Json);
            run.DurationMs = (int)sw.ElapsedMilliseconds;
            run.Status = "Completed";
            await _db.SaveChangesAsync(ct);
            await _audit.WriteAsync(run.TriggeredBy, target, run.DatabaseName, "QualityScan", null, true, run.DurationMs, report.Summary);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Status = "Failed"; run.Error = "Cancelled.";
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Data quality run {RunId} failed.", runId);
            run.Status = "Failed";
            run.Error = ex is InvalidOperationException ? ex.Message : MonitorService.FriendlyError(ex);
            run.DurationMs = (int)sw.ElapsedMilliseconds;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    // ---------------------------------------------------------------- the scan

    public async Task<QualityReport> ScanAsync(MonitorTarget target, string? database, IReadOnlyList<DataQualityRule> rules, CancellationToken ct, Action<int, string>? progress = null, IReadOnlyList<KeyHint>? hints = null)
    {
        var report = new QualityReport();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, _opt.QualityMaxMinutes)));
        var token = budget.Token;
        var n = 0;
        void Add(QualityFinding f) { f.Id = "q" + (++n); report.Findings.Add(f); }

        progress?.Invoke(2, "Connecting and reading the table and column definitions…");
        await using var conn = await _targets.OpenAsync(target, database, ct);
        var schema = await SchemaCatalog.ReadAsync(conn, _opt.PanelTimeoutSeconds, ct);
        report.TablesTotal = schema.Tables.Count;
        report.Truncated = schema.Truncated;
        if (schema.Truncated) report.Notes.Add($"Large database: only the first {SchemaCatalog.MaxTables} tables / {SchemaCatalog.MaxColumns} columns were examined.");
        if (schema.Tables.Count == 0) report.Notes.Add("No user tables were found in this database.");

        try
        {
            progress?.Invoke(6, $"Checking keys, indexes and design of {schema.Tables.Count:N0} tables…");
            await StructureChecksAsync(conn, schema, Add, report, token);
            progress?.Invoke(16, "Checking relationships: rows that point at nothing…");
            await RelationshipChecksAsync(conn, schema, Add, report, token);
            await ProfileChecksAsync(conn, schema, Add, report, token, progress);
            progress?.Invoke(88, "Looking for duplicates, key by key (a repeat only counts when nothing else tells the rows apart)…");
            await DuplicateChecksAsync(conn, schema, hints ?? Array.Empty<KeyHint>(), Add, report, token, progress);
            progress?.Invoke(92, "Checking how fresh the data is…");
            await FreshnessChecksAsync(conn, schema, Add, report, token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            report.Notes.Add($"The scan reached its {_opt.QualityMaxMinutes}-minute limit and stopped early. The results so far are shown.");
        }

        progress?.Invoke(96, $"Running {rules.Count} custom rule(s)…");
        try { await RunRulesAsync(conn, rules, Add, report, token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { report.Notes.Add("Custom rules were cut short by the scan time limit."); }

        progress?.Invoke(99, "Scoring the results…");
        Finish(report);
        return report;
    }

    private async Task<List<ResultSetDto>> Query(SqlConnection conn, string sql, CancellationToken ct, IEnumerable<SqlParameter>? ps = null, SqlTransaction? tx = null, int maxRows = 5000) =>
        await SqlRunner.RunAsync(conn, sql, ps, Math.Max(5, _opt.QualityQueryTimeoutSeconds), maxRows, ct, tx);

    // ---- 1. structure (metadata only)
    private async Task StructureChecksAsync(SqlConnection conn, SchemaSnapshot schema, Action<QualityFinding> add, QualityReport report, CancellationToken ct)
    {
        var noPk = schema.Tables.Where(t => !t.Columns.Any(c => c.IsPrimaryKey)).OrderByDescending(t => t.Rows).ToList();
        if (noPk.Count > 0)
        {
            var withRows = noPk.Where(t => t.Rows > 0).ToList();
            add(new QualityFinding
            {
                Category = "structure", Severity = withRows.Count > 0 ? "warn" : "info",
                Title = $"{noPk.Count} table(s) have no primary key",
                Detail = "Without a primary key duplicate rows are possible, replication/change tracking is limited and row-level fixes are risky. " + List(noPk.Select(t => $"{t.FullName} ({t.Rows:N0} rows)")),
                Count = noPk.Count, Total = schema.Tables.Count,
                Suggestion = "Add a primary key (or a unique clustered index) on the natural or surrogate key of each table."
            });
        }

        var empty = schema.Tables.Where(t => t.Rows == 0).ToList();
        if (empty.Count > 0 && schema.Tables.Count > 0)
            add(new QualityFinding
            {
                Category = "structure", Severity = "info", Title = $"{empty.Count} table(s) are empty",
                Detail = List(empty.Select(t => t.FullName)), Count = empty.Count, Total = schema.Tables.Count,
                Suggestion = "Confirm they are meant to be empty (unused feature, failed load, or leftover table)."
            });

        try
        {
            var sets = await Query(conn, """
                SELECT N'FOREIGN KEY' AS kind, OBJECT_SCHEMA_NAME(parent_object_id) AS sch, OBJECT_NAME(parent_object_id) AS tbl, name, is_disabled, is_not_trusted FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1
                UNION ALL
                SELECT N'CHECK', OBJECT_SCHEMA_NAME(parent_object_id), OBJECT_NAME(parent_object_id), name, is_disabled, is_not_trusted FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1;
                """, ct);
            var user = schema.Tables.Select(t => t.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bad = (sets.FirstOrDefault()?.Rows ?? new()).Where(r => user.Contains($"{r[1]}.{r[2]}")).ToList();
            if (bad.Count > 0)
                add(new QualityFinding
                {
                    Category = "integrity", Severity = "warn", Title = $"{bad.Count} constraint(s) are disabled or not trusted",
                    Detail = "The server does not enforce (or cannot rely on) these rules, so existing rows may already violate them and the optimizer ignores them. " +
                             List(bad.Select(r => $"{r[0]} {r[3]} on {r[1]}.{r[2]}{(Convert.ToBoolean(r[4]) ? " (disabled)" : " (not trusted)")}")),
                    Count = bad.Count,
                    Suggestion = "Fix violating rows, then re-enable with ALTER TABLE ... WITH CHECK CHECK CONSTRAINT."
                });
        }
        catch (Exception ex) when (ex is SqlException) { report.Notes.Add("Constraint trust check skipped: " + MonitorService.FriendlyError(ex)); }
    }

    // ---- 2. relationships (orphans)
    internal sealed record Relation(string Name, bool Implied, TableInfo Child, List<string> ChildCols, TableInfo Parent, List<string> ParentCols);

    internal static List<Relation> FindRelations(SchemaSnapshot schema, HashSet<string> untrustedForeignKeys)
    {
        var tables = schema.Tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);
        var list = new List<Relation>();
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fk in schema.ForeignKeys)
        {
            declared.Add($"{fk.ChildSchema}.{fk.ChildTable}.{string.Join(",", fk.ChildColumns)}");
            // A trusted, enabled key is enforced by the server: orphans cannot exist, so scanning it is wasted work.
            if (!untrustedForeignKeys.Contains($"{fk.ChildSchema}.{fk.ChildTable}|{fk.Name}")) continue;
            if (tables.TryGetValue($"{fk.ChildSchema}.{fk.ChildTable}", out var child) && tables.TryGetValue($"{fk.ParentSchema}.{fk.ParentTable}", out var parent))
                list.Add(new Relation(fk.Name, false, child, fk.ChildColumns, parent, fk.ParentColumns));
        }

        // Implied keys: a column named exactly like another table's single-column primary key (ZnodeUserId -> ZnodeUser.ZnodeUserId) with no declared key.
        var generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Id", "Name", "Code", "Key", "Type", "Value", "Status", "Version", "Sequence", "Description" };
        var parents = schema.Tables
            .Select(t => (Table: t, Pk: t.Columns.Where(c => c.IsPrimaryKey).ToList()))
            .Where(x => x.Pk.Count == 1 && !generic.Contains(x.Pk[0].Name) && x.Pk[0].Name.Length >= 5)
            .ToList();
        foreach (var (parent, pk) in parents)
        {
            var pkCol = pk[0];
            foreach (var child in schema.Tables)
            {
                if (ReferenceEquals(child, parent)) continue;
                var col = child.Columns.FirstOrDefault(c => string.Equals(c.Name, pkCol.Name, StringComparison.OrdinalIgnoreCase) && !c.IsPrimaryKey
                                                             && string.Equals(BaseType(c.Type), BaseType(pkCol.Type), StringComparison.OrdinalIgnoreCase));
                if (col is null || declared.Contains($"{child.Schema}.{child.Name}.{col.Name}")) continue;
                list.Add(new Relation($"{child.Name}.{col.Name} → {parent.Name}", true, child, new() { col.Name }, parent, new() { pkCol.Name }));
            }
        }
        return list;
    }

    private async Task RelationshipChecksAsync(SqlConnection conn, SchemaSnapshot schema, Action<QualityFinding> add, QualityReport report, CancellationToken ct)
    {
        var untrusted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var sets = await Query(conn, "SELECT OBJECT_SCHEMA_NAME(parent_object_id), OBJECT_NAME(parent_object_id), name FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1;", ct);
            foreach (var r in sets.FirstOrDefault()?.Rows ?? new()) untrusted.Add($"{r[0]}.{r[1]}|{r[2]}");
        }
        catch (SqlException ex) { report.Notes.Add("Key trust lookup skipped: " + MonitorService.FriendlyError(ex)); }

        var relations = FindRelations(schema, untrusted)
            .Where(r => r.Child.Rows > 0 && r.Child.Rows <= _opt.QualityScanRowLimit && r.Parent.Rows <= _opt.QualityScanRowLimit * 4)
            .OrderBy(r => r.Implied).ThenBy(r => r.Child.Rows)
            .ToList();
        var skippedBySize = 0;
        if (relations.Count > _opt.QualityMaxRelationChecks)
        {
            skippedBySize = relations.Count - _opt.QualityMaxRelationChecks;
            relations = relations.Take(_opt.QualityMaxRelationChecks).ToList();
        }
        if (skippedBySize > 0) report.Notes.Add($"{skippedBySize} relationship check(s) were not run (limit {_opt.QualityMaxRelationChecks} per scan; raise Monitor:QualityMaxRelationChecks).");

        foreach (var rel in relations)
        {
            ct.ThrowIfCancellationRequested();
            var on = string.Join(" AND ", rel.ChildCols.Select((c, i) => $"p.{SqlIdent.Quote(rel.ParentCols[i])} = c.{SqlIdent.Quote(c)}"));
            var notNull = string.Join(" AND ", rel.ChildCols.Select(c => $"c.{SqlIdent.Quote(c)} IS NOT NULL"));
            var from = $"FROM {rel.Child.Quoted} c WITH (NOLOCK) WHERE {notNull} AND NOT EXISTS (SELECT 1 FROM {rel.Parent.Quoted} p WITH (NOLOCK) WHERE {on})";
            try
            {
                var sets = await Query(conn, $"SELECT COUNT_BIG(*) {from};", ct);
                var orphans = Convert.ToInt64(sets[0].Rows[0][0], CultureInfo.InvariantCulture);
                if (orphans == 0) continue;
                add(new QualityFinding
                {
                    Category = "integrity", Severity = rel.Implied ? "warn" : "crit",
                    Title = rel.Implied
                        ? $"{orphans:N0} orphan row(s): {rel.Child.FullName}.{string.Join(",", rel.ChildCols)} points to missing {rel.Parent.FullName}"
                        : $"{orphans:N0} orphan row(s) violate foreign key {rel.Name}",
                    Detail = rel.Implied
                        ? $"No foreign key is declared, but {rel.Child.FullName}.{rel.ChildCols[0]} matches the primary key of {rel.Parent.FullName} and {orphans:N0} of {rel.Child.Rows:N0} rows reference a parent that does not exist."
                        : $"{orphans:N0} of {rel.Child.Rows:N0} rows in {rel.Child.FullName} reference a missing parent in {rel.Parent.FullName}. The key is {(rel.Implied ? "implied" : "disabled or not trusted")}.",
                    Table = rel.Child.FullName, Column = string.Join(",", rel.ChildCols), Count = orphans, Total = rel.Child.Rows,
                    Sql = $"SELECT TOP (100) c.* {from};",
                    Suggestion = "Delete or repair the orphan rows (or restore the missing parents), then add or re-validate the foreign key."
                });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw; }
            catch (SqlException ex) { report.Notes.Add($"Relationship {rel.Name} skipped: {MonitorService.FriendlyError(ex)}"); }
        }
    }

    // ---- 3. column profiling (bounded sample)
    internal sealed record ProbeColumn(string Kind, ColumnInfo Column);

    internal static (string Sql, List<ProbeColumn> Probes, int ColumnsProfiled) BuildProfileSql(TableInfo t, int sample)
    {
        var probes = new List<ProbeColumn>();
        var exprs = new List<string>();
        var cols = t.Columns.Where(c => !Skip.Contains(BaseType(c.Type))).Take(60).ToList();
        foreach (var c in cols)
        {
            var q = SqlIdent.Quote(c.Name);
            var bt = BaseType(c.Type);
            exprs.Add($"COUNT_BIG({q})"); probes.Add(new ProbeColumn("nonnull", c));
            if (Strings.Contains(bt))
            {
                exprs.Add($"SUM(CASE WHEN LTRIM(RTRIM({q})) = N'' THEN 1 ELSE 0 END)"); probes.Add(new ProbeColumn("blank", c));
                exprs.Add($"SUM(CASE WHEN {q} <> LTRIM(RTRIM({q})) AND LTRIM(RTRIM({q})) <> N'' THEN 1 ELSE 0 END)"); probes.Add(new ProbeColumn("padded", c));
            }
            else if (DateTypes.Contains(bt))
            {
                exprs.Add($"SUM(CASE WHEN {q} > DATEADD(DAY, 1, SYSDATETIME()) THEN 1 ELSE 0 END)"); probes.Add(new ProbeColumn("future", c));
                exprs.Add($"SUM(CASE WHEN {q} < '1900-01-01' THEN 1 ELSE 0 END)"); probes.Add(new ProbeColumn("ancient", c));
            }
            else if (Numbers.Contains(bt) && AmountName.IsMatch(c.Name) && bt != "tinyint")
            {
                exprs.Add($"SUM(CASE WHEN {q} < 0 THEN 1 ELSE 0 END)"); probes.Add(new ProbeColumn("negative", c));
            }
        }
        var sql = $"SELECT COUNT_BIG(*), {string.Join(", ", exprs)} FROM (SELECT TOP ({sample}) * FROM {t.Quoted} WITH (NOLOCK)) x;";
        return (sql, probes, cols.Count);
    }

    private async Task ProfileChecksAsync(SqlConnection conn, SchemaSnapshot schema, Action<QualityFinding> add, QualityReport report, CancellationToken ct, Action<int, string>? progress = null)
    {
        HashSet<string> uniqueSingle;
        try { uniqueSingle = await UniqueSingleColumnsAsync(conn, ct); }
        catch (SqlException) { uniqueSingle = new(StringComparer.OrdinalIgnoreCase); }

        var tables = schema.Tables.Where(t => t.Rows > 0 && t.Columns.Count > 0).OrderByDescending(t => t.Rows).Take(_opt.QualityMaxTables).ToList();
        if (schema.Tables.Count(t => t.Rows > 0) > tables.Count)
            report.Notes.Add($"Column profiling covered the {tables.Count} largest tables of {schema.Tables.Count(t => t.Rows > 0)} (Monitor:QualityMaxTables).");

        var tableNo = 0;
        foreach (var t in tables)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(20 + 70 * tableNo / Math.Max(1, tables.Count), $"Checking the data of {t.FullName} (table {++tableNo} of {tables.Count})…");
            var (sql, probes, colCount) = BuildProfileSql(t, Math.Max(1000, _opt.QualitySampleRows));
            long sampled;
            long[] values;
            try
            {
                var sets = await Query(conn, sql, ct);
                var row = sets[0].Rows[0];
                sampled = Convert.ToInt64(row[0], CultureInfo.InvariantCulture);
                values = row.Skip(1).Select(v => v is null ? 0L : Convert.ToInt64(v, CultureInfo.InvariantCulture)).ToArray();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw; }
            catch (SqlException ex) { report.Notes.Add($"Profile of {t.FullName} skipped: {MonitorService.FriendlyError(ex)}"); continue; }

            report.TablesProfiled++; report.ColumnsProfiled += colCount; report.RowsSampled += sampled;
            var sampleNote = sampled < t.Rows ? $" (first {sampled:N0} of ~{t.Rows:N0} rows)" : "";
            var nonNull = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var neverUsed = new List<string>();
            for (var i = 0; i < probes.Count; i++)
            {
                var (kind, c) = (probes[i].Kind, probes[i].Column);
                var v = values[i];
                var q = SqlIdent.Quote(c.Name);
                switch (kind)
                {
                    case "nonnull":
                        nonNull[c.Name] = v;
                        if (sampled >= 100 && v == 0 && !c.IsIdentity) neverUsed.Add(c.Name);
                        else if (sampled >= 100 && c.Nullable && !c.IsPrimaryKey && FillName.IsMatch(c.Name) && (sampled - v) * 100.0 / sampled >= 20)
                            add(new QualityFinding
                            {
                                Category = "completeness", Severity = "info", Table = t.FullName, Column = c.Name, Count = sampled - v, Total = sampled,
                                Title = $"{t.FullName}.{c.Name} is empty in {(sampled - v) * 100.0 / sampled:0.#}% of rows",
                                Detail = $"{sampled - v:N0} of {sampled:N0} rows have no value{sampleNote}. Columns like this are usually expected to be filled.",
                                Sql = $"SELECT TOP (100) * FROM {t.Quoted} WITH (NOLOCK) WHERE {q} IS NULL;",
                                Suggestion = "Decide whether the column should be NOT NULL, defaulted, or back-filled."
                            });
                        break;
                    case "blank" when v > 0 && v * 100.0 / Math.Max(1, sampled) >= 1:
                        add(new QualityFinding
                        {
                            Category = "completeness", Severity = "warn", Table = t.FullName, Column = c.Name, Count = v, Total = sampled,
                            Title = $"{t.FullName}.{c.Name} holds empty strings in {v * 100.0 / sampled:0.#}% of rows",
                            Detail = $"{v:N0} rows contain '' or only spaces instead of NULL{sampleNote}. They look filled but carry no information and break NULL-based checks.",
                            Sql = $"SELECT TOP (100) * FROM {t.Quoted} WITH (NOLOCK) WHERE LTRIM(RTRIM({q})) = N'';",
                            Suggestion = $"Convert to NULL: UPDATE {t.Quoted} SET {q} = NULL WHERE LTRIM(RTRIM({q})) = N'';  (review first)"
                        });
                        break;
                    case "padded" when v > 0 && v * 100.0 / Math.Max(1, sampled) >= 1:
                        add(new QualityFinding
                        {
                            Category = "validity", Severity = "info", Table = t.FullName, Column = c.Name, Count = v, Total = sampled,
                            Title = $"{t.FullName}.{c.Name} has leading/trailing spaces in {v * 100.0 / sampled:0.#}% of rows",
                            Detail = $"{v:N0} values differ from their trimmed form{sampleNote}. Lookups and joins on this column can silently miss rows.",
                            Sql = $"SELECT TOP (100) * FROM {t.Quoted} WITH (NOLOCK) WHERE {q} <> LTRIM(RTRIM({q})) AND LTRIM(RTRIM({q})) <> N'';",
                            Suggestion = "Trim on write (application or constraint) and clean existing values."
                        });
                        break;
                    case "future" when v > 0:
                        add(new QualityFinding
                        {
                            Category = "validity", Severity = StrongDateName.IsMatch(c.Name) ? "warn" : "info", Table = t.FullName, Column = c.Name, Count = v, Total = sampled,
                            Title = $"{v:N0} future date(s) in {t.FullName}.{c.Name}",
                            Detail = $"{v:N0} rows have a date more than a day ahead of the server clock{sampleNote}." + (StrongDateName.IsMatch(c.Name) ? " For a created/modified column this means a clock or time-zone problem." : ""),
                            Sql = $"SELECT TOP (100) * FROM {t.Quoted} WITH (NOLOCK) WHERE {q} > DATEADD(DAY, 1, SYSDATETIME()) ORDER BY {q} DESC;",
                            Suggestion = "Check the writing application's clock/time zone, or whether the column intentionally holds future dates."
                        });
                        break;
                    case "ancient" when v > 0:
                        add(new QualityFinding
                        {
                            Category = "validity", Severity = "warn", Table = t.FullName, Column = c.Name, Count = v, Total = sampled,
                            Title = $"{v:N0} implausible date(s) before 1900 in {t.FullName}.{c.Name}",
                            Detail = $"{v:N0} rows hold a date before 1900-01-01{sampleNote}: usually a placeholder such as 0001-01-01 written instead of NULL.",
                            Sql = $"SELECT TOP (100) * FROM {t.Quoted} WITH (NOLOCK) WHERE {q} < '1900-01-01';",
                            Suggestion = "Replace placeholder dates with NULL and stop the source from writing them."
                        });
                        break;
                    case "negative" when v > 0:
                        add(new QualityFinding
                        {
                            Category = "validity", Severity = "warn", Table = t.FullName, Column = c.Name, Count = v, Total = sampled,
                            Title = $"{v:N0} negative value(s) in {t.FullName}.{c.Name}",
                            Detail = $"{v:N0} rows hold a value below zero in a column whose name suggests an amount or quantity{sampleNote}. Valid only for refunds/adjustments.",
                            Sql = $"SELECT TOP (100) * FROM {t.Quoted} WITH (NOLOCK) WHERE {q} < 0;",
                            Suggestion = "Confirm negatives are legitimate (credits) or add a CHECK constraint."
                        });
                        break;
                }
            }
            if (neverUsed.Count > 0)
                add(new QualityFinding
                {
                    Category = "completeness", Severity = "info", Table = t.FullName, Count = neverUsed.Count, Total = t.Columns.Count,
                    Title = $"{neverUsed.Count} column(s) of {t.FullName} are always NULL",
                    Detail = $"{string.Join(", ", neverUsed.Take(12))}{(neverUsed.Count > 12 ? ", …" : "")}: no value in {sampled:N0} rows{sampleNote}.",
                    Suggestion = "Unused columns add noise and storage. Confirm and consider retiring them."
                });
        }
    }

    private async Task DuplicateChecksAsync(SqlConnection conn, SchemaSnapshot schema, IReadOnlyList<KeyHint> hints, Action<QualityFinding> add, QualityReport report, CancellationToken ct, Action<int, string>? progress)
    {
        var tables = schema.Tables.Where(t => t.Rows > 1 && t.Columns.Count > 1).OrderByDescending(t => t.Rows).Take(_opt.QualityMaxTables).ToList();
        var analyzer = new DuplicateAnalyzer((sql, token) => Query(conn, sql, token), _opt.QualityDuplicateRows);
        var n = 0;
        await analyzer.AnalyzeAsync(schema, schema.UniqueKeys, hints, tables, add, report, t => progress?.Invoke(88 + 3 * n++ / Math.Max(1, tables.Count), $"Checking {t.FullName} for duplicates ({n} of {tables.Count})…"), ct);
        if (schema.UniqueKeys.Count == 0) report.Notes.Add("The unique keys of this database could not be read, so every repeat was judged without them.");
    }

    private async Task<HashSet<string>> UniqueSingleColumnsAsync(SqlConnection conn, CancellationToken ct)
    {
        var sets = await Query(conn, """
            SELECT OBJECT_SCHEMA_NAME(i.object_id), OBJECT_NAME(i.object_id), c.name
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE (i.is_unique = 1 OR i.is_unique_constraint = 1) AND OBJECTPROPERTY(i.object_id, 'IsUserTable') = 1
              AND (SELECT COUNT(*) FROM sys.index_columns x WHERE x.object_id = i.object_id AND x.index_id = i.index_id AND x.is_included_column = 0) = 1;
            """, ct, maxRows: 100_000);
        return (sets.FirstOrDefault()?.Rows ?? new()).Select(r => $"{r[0]}.{r[1]}.{r[2]}").ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // ---- 4. freshness
    private async Task FreshnessChecksAsync(SqlConnection conn, SchemaSnapshot schema, Action<QualityFinding> add, QualityReport report, CancellationToken ct)
    {
        var picks = new List<(TableInfo T, ColumnInfo C)>();
        foreach (var t in schema.Tables.Where(t => t.Rows > 0 && t.Rows <= _opt.QualityScanRowLimit))
        {
            var c = t.Columns.Where(x => DateTypes.Contains(BaseType(x.Type)) && BaseType(x.Type) != "date" && AuditDateName.IsMatch(x.Name))
                .OrderBy(x => Regex.IsMatch(x.Name, "modif|updat", RegexOptions.IgnoreCase) ? 0 : 1).FirstOrDefault();
            if (c is not null) picks.Add((t, c));
        }
        foreach (var (t, c) in picks.OrderByDescending(p => p.T.Rows).Take(30))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var sets = await Query(conn, $"SELECT MAX({SqlIdent.Quote(c.Name)}) FROM {t.Quoted} WITH (NOLOCK) WHERE {SqlIdent.Quote(c.Name)} <= DATEADD(DAY, 1, SYSDATETIME());", ct);
                if (sets[0].Rows[0][0] is not string s || !DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var last)) continue;
                var days = (int)(DateTime.Now - last).TotalDays;
                if (days < 90) continue;
                add(new QualityFinding
                {
                    Category = "freshness", Severity = days >= 365 ? "warn" : "info", Table = t.FullName, Column = c.Name, Count = days,
                    Title = $"{t.FullName} has not changed for {days:N0} days",
                    Detail = $"The newest {c.Name} is {last:yyyy-MM-dd}. If this table is fed by a job or an application, the feed may have stopped.",
                    Suggestion = "Check the source job/integration, or ignore if the table is static reference data."
                });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw; }
            catch (SqlException ex) { report.Notes.Add($"Freshness of {t.FullName} skipped: {MonitorService.FriendlyError(ex)}"); }
        }
    }

    // ---- 5. custom rules
    private async Task RunRulesAsync(SqlConnection conn, IReadOnlyList<DataQualityRule> rules, Action<QualityFinding> add, QualityReport report, CancellationToken ct)
    {
        foreach (var rule in rules)
        {
            ct.ThrowIfCancellationRequested();
            report.RulesRun++;
            rule.LastRunUtc = DateTime.UtcNow;
            var (ok, reason) = ValidateRuleSql(rule.Sql);
            if (!ok) { rule.LastError = reason; rule.LastViolations = null; report.RulesFailed++; AddRuleError(rule, reason!, add); continue; }
            try
            {
                var (violations, _) = await CountRuleAsync(conn, rule.Sql, ct);
                rule.LastViolations = violations; rule.LastError = null;
                if (violations <= rule.MaxViolations) continue;
                add(new QualityFinding
                {
                    Category = "custom", Severity = rule.Severity is "crit" or "warn" or "info" ? rule.Severity : "warn",
                    Title = $"Rule '{rule.Name}': {violations:N0} violation(s)",
                    Detail = (string.IsNullOrWhiteSpace(rule.Description) ? "" : rule.Description + " ") + $"Allowed: {rule.MaxViolations:N0}.",
                    Count = violations, Sql = rule.Sql
                });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                var msg = MonitorService.FriendlyError(ex);
                rule.LastError = msg.Length > 1000 ? msg[..1000] : msg; rule.LastViolations = null; report.RulesFailed++;
                AddRuleError(rule, msg, add);
            }
        }
    }

    /// <summary>
    /// Runs a rule inside a transaction that is always rolled back and streams the first result set: the violation count is exact however many rows
    /// come back (only the first 20 are kept as a sample). A single numeric cell is taken as the count itself.
    /// </summary>
    internal async Task<(long Violations, ResultSetDto? Sample)> CountRuleAsync(SqlConnection conn, string sql, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        long violations = 0;
        ResultSetDto? sample = null;
        await using (var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = Math.Max(5, _opt.QualityQueryTimeoutSeconds) })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (r.FieldCount == 0 && await r.NextResultAsync(ct)) { }
            if (r.FieldCount > 0)
            {
                sample = new ResultSetDto();
                for (var i = 0; i < r.FieldCount; i++) sample.Columns.Add(string.IsNullOrEmpty(r.GetName(i)) ? $"(column {i + 1})" : r.GetName(i));
                long rows = 0; object? first = null;
                while (await r.ReadAsync(ct))
                {
                    rows++;
                    if (rows == 1 && r.FieldCount == 1 && !r.IsDBNull(0)) first = r.GetValue(0);
                    if (rows <= 20)
                    {
                        var row = new object?[r.FieldCount];
                        for (var i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i) ? null : SqlRunner.Normalize(r.GetValue(i));
                        sample.Rows.Add(row);
                    }
                }
                sample.Truncated = rows > 20;
                violations = rows == 1 && first is not null && IsNumber(first) ? Convert.ToInt64(Convert.ToDecimal(first, CultureInfo.InvariantCulture)) : rows;
            }
        }
        await tx.RollbackAsync(ct);
        return (violations, sample);
    }

    public sealed record RuleTestResult(long Violations, ResultSetDto? Sample, int DurationMs, string? Error);

    /// <summary>Runs a rule once (read-only, rolled back) so the author sees its violation count and a sample before saving it.</summary>
    public async Task<RuleTestResult> TestRuleAsync(MonitorTarget target, string? database, string? sql, CancellationToken ct)
    {
        var (ok, reason) = ValidateRuleSql(sql);
        if (!ok) return new RuleTestResult(0, null, 0, reason);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using var conn = await _targets.OpenAsync(target, database, ct);
            var (violations, sample) = await CountRuleAsync(conn, sql!, ct);
            return new RuleTestResult(violations, sample, (int)sw.ElapsedMilliseconds, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return new RuleTestResult(0, null, (int)sw.ElapsedMilliseconds, MonitorService.FriendlyError(ex));
        }
    }

    private static void AddRuleError(DataQualityRule rule, string reason, Action<QualityFinding> add) =>
        add(new QualityFinding { Category = "custom", Severity = "info", Title = $"Rule '{rule.Name}' could not run", Detail = reason, Sql = rule.Sql });

    /// <summary>A rule is one read-only SELECT. Its violation count is a single numeric cell, or else the number of rows returned.</summary>
    public static (bool Ok, string? Reason) ValidateRuleSql(string? sql)
    {
        var (ok, reason) = QueryAssistant.CheckReadOnly(sql);
        return ok ? (true, null) : (false, reason);
    }

    internal static long CountViolations(ResultSetDto? set)
    {
        if (set is null) return 0;
        if (set.Rows.Count == 1 && set.Columns.Count == 1 && set.Rows[0][0] is not null && IsNumber(set.Rows[0][0]!))
            return Convert.ToInt64(Convert.ToDecimal(set.Rows[0][0], CultureInfo.InvariantCulture));
        return set.Rows.Count;
    }

    private static bool IsNumber(object o) => o is long or int or short or byte or decimal or double or float;

    // ---------------------------------------------------------------- scoring

    private static readonly Dictionary<string, double> Weight = new() { ["crit"] = 8, ["warn"] = 3, ["info"] = 0.5 };

    /// <summary>100 minus a weighted penalty (each category loses at most 40 points so one noisy area cannot zero the score).</summary>
    public static void Finish(QualityReport r)
    {
        var order = new Dictionary<string, int> { ["crit"] = 0, ["warn"] = 1, ["info"] = 2 };
        r.Findings = r.Findings.OrderBy(f => order.GetValueOrDefault(f.Severity, 3)).ThenByDescending(f => f.Count ?? 0).ToList();
        var penaltyByCat = r.Findings.GroupBy(f => f.Category).ToDictionary(g => g.Key, g => Math.Min(40.0, g.Sum(f => Weight.GetValueOrDefault(f.Severity, 0.5))));
        var total = penaltyByCat.Values.Sum();
        r.Score = (int)Math.Round(Math.Max(0, 100 - total));
        r.Grade = r.Score >= 90 ? "A" : r.Score >= 80 ? "B" : r.Score >= 70 ? "C" : r.Score >= 55 ? "D" : "F";
        foreach (var cat in new[] { "structure", "integrity", "completeness", "validity", "uniqueness", "freshness", "custom" })
            r.CategoryScores[cat] = (int)Math.Round(100 - penaltyByCat.GetValueOrDefault(cat, 0) * 100 / 40.0);
        var crit = r.Findings.Count(f => f.Severity == "crit"); var warn = r.Findings.Count(f => f.Severity == "warn"); var info = r.Findings.Count(f => f.Severity == "info");
        r.Summary = $"Score {r.Score} ({r.Grade}): {crit} critical, {warn} warning(s), {info} note(s) across {r.TablesTotal} table(s); {r.ColumnsProfiled:N0} columns profiled" + (r.RulesRun > 0 ? $", {r.RulesRun} custom rule(s) run." : ".");
    }

    // ---------------------------------------------------------------- helpers

    public static string BaseType(string type)
    {
        var i = type.IndexOf('(');
        return (i < 0 ? type : type[..i]).ToLowerInvariant();
    }

    private static string List(IEnumerable<string> items)
    {
        var all = items.ToList();
        var sb = new StringBuilder();
        sb.Append(string.Join("; ", all.Take(12)));
        if (all.Count > 12) sb.Append($"; … and {all.Count - 12} more");
        return sb.ToString();
    }

    public static QualityReport? ReadReport(InsightRun run) =>
        string.IsNullOrEmpty(run.ResultJson) ? null : JsonSerializer.Deserialize<QualityReport>(run.ResultJson, Json);
}
