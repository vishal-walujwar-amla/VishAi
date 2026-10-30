using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Migration;

public sealed class PreflightTable
{
    public string Table { get; set; } = "";
    public string DestTable { get; set; } = "";
    public long SourceRows { get; set; }
    public long DestinationRows { get; set; }
    public string Strategy { get; set; } = "";
    public string Selection { get; set; } = "";
    public int MappedColumns { get; set; }
    public long EstimatedBatches { get; set; }
    public int Level { get; set; }
}

public sealed class PreflightResult
{
    public List<PreflightItem> Items { get; set; } = new();
    public List<PreflightTable> Tables { get; set; } = new();
    public ConnectivityResult? Source { get; set; }
    public ConnectivityResult? Destination { get; set; }
    public bool Ok => Items.All(i => i.Level != "error");
    public int Errors => Items.Count(i => i.Level == "error");
    public int Warnings => Items.Count(i => i.Level == "warning");
    public long TotalSourceRows => Tables.Sum(t => t.SourceRows);
}

/// <summary>A filter is a read-only condition on the source table. It is checked in two steps: the text must be a plain predicate, then the source compiles it.</summary>
public static class FilterGuard
{
    private static readonly Regex Banned = new(@"\b(INSERT|UPDATE|DELETE|MERGE|DROP|ALTER|CREATE|TRUNCATE|EXEC|EXECUTE|GRANT|REVOKE|DENY|INTO|OPENROWSET|OPENQUERY|OPENDATASOURCE|BULK|SHUTDOWN|WAITFOR|DBCC|BACKUP|RESTORE|KILL|RECONFIGURE|USE|GO)\b|\bxp_\w*|\bsp_\w*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? Check(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return "The filter is empty.";
        if (filter.Length > 2000) return "The filter is too long (2,000 characters at most).";
        if (filter.Contains(';') || filter.Contains("--") || filter.Contains("/*") || filter.Contains("*/")) return "A filter must be a single condition: no semicolons or comments.";
        if (filter.Any(c => c < ' ' && c is not ('\t' or '\n' or '\r'))) return "The filter contains a control character.";
        var cleaned = SqlTokens.Clean(filter);       // text in quotes and [names] do not count
        var m = Banned.Match(cleaned);
        if (m.Success) return $"'{m.Value}' is not allowed in a filter. Use a plain condition such as ModifiedDate >= '2025-01-01' AND StoreId = 7.";
        if (cleaned.Count(c => c == '(') != cleaned.Count(c => c == ')')) return "The brackets in the filter do not match.";
        return null;
    }
}

public sealed class PreflightRunner
{
    public async Task<PreflightResult> RunAsync(MigrationPlan plan, ResolvedEndpoint src, ResolvedEndpoint dst, string? scriptRoot, CancellationToken ct)
    {
        var res = new PreflightResult(); var items = res.Items;
        void Add(string level, string table, string check, string msg) => items.Add(new PreflightItem(level, table, check, msg));
        var writes = plan.Mode != ExecModes.Script;

        foreach (var e in PlanValidation.Validate(plan)) Add("error", "", "plan", e);
        if (items.Any(i => i.Level == "error")) return res;

        res.Source = await ConnectivityTester.TestAsync(src, false, ct);
        res.Destination = await ConnectivityTester.TestAsync(dst, true, ct);
        Add(res.Source.Ok ? "info" : "error", "", "source connection", res.Source.Ok ? $"{res.Source.Platform} {res.Source.Version} ({res.Source.Edition}), {res.Source.Ms} ms, {(res.Source.Encrypted ? "encrypted" : "not encrypted")}, signed in as {res.Source.Login}." : "The source is not reachable: " + res.Source.Error);
        Add(res.Destination.Ok ? "info" : (writes ? "error" : "warning"), "", "destination connection", res.Destination.Ok ? $"{res.Destination.Platform} {res.Destination.Version} ({res.Destination.Edition}{(res.Destination.ServiceObjective is { Length: > 0 } so ? ", " + so : "")}), {res.Destination.Ms} ms, {(res.Destination.Encrypted ? "encrypted" : "not encrypted")}, signed in as {res.Destination.Login}." : "The destination is not reachable: " + res.Destination.Error);
        foreach (var a in res.Source.Advice.Concat(res.Destination.Advice).Distinct()) Add("info", "", "advice", a);
        if (!res.Source.Ok || !res.Destination.Ok) return res;
        if (res.Source.CanRead == false) Add("error", "", "source permissions", "The source login cannot read the database.");
        if (writes && res.Destination.CanWrite == false) Add("error", "", "destination permissions", "The destination login cannot write to the database (it needs db_datawriter).");
        if (res.Source.CanWrite == true) Add("warning", "", "source permissions", "The source login can also write. The tool only reads from the source, but a read-only login is the safer choice.");
        if (res.Source.Collation != res.Destination.Collation) Add("info", "", "collation", $"The databases use different collations ({res.Source.Collation} / {res.Destination.Collation}). Matching is by exact value, and string keys are compared in binary order, so this is safe; case-insensitive duplicates on the destination are possible if the source is case-sensitive.");
        if (res.Destination.Platform.StartsWith("Azure") && res.Destination.ServiceObjective is "Basic" or "S0" or "S1") Add("warning", "", "destination size", $"The destination is on a small service objective ({res.Destination.ServiceObjective}). Large loads will be slow and may be throttled; consider scaling up for the migration.");

        SchemaSnapshot s, d; TrackingInfo st, dt;
        await using (var sc = await EndpointResolver.OpenAsync(src, ct)) await using (var dc = await EndpointResolver.OpenAsync(dst, ct))
        {
            s = await SchemaSnapshot.ReadAsync(sc, false, ct); d = await SchemaSnapshot.ReadAsync(dc, false, ct);
            st = await TrackingInfo.ReadAsync(sc, ct); dt = await TrackingInfo.ReadAsync(dc, ct);
            var by = plan.Tables.ToDictionary(t => s.Find(t.Table)?.Full ?? t.Table, StringComparer.OrdinalIgnoreCase);
            var jobs = new Dictionary<string, TableJob>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, tp) in by)
            {
                var r = JobBuilder.Build(tp, s, d, by);
                if (r.Job is null) { Add("error", name, "table", r.Error!); continue; }
                jobs[name] = r.Job;
            }
            var order = DependencyOrder.Sort(jobs.Keys, s.ForeignKeys);
            if (order.Cycles.Count > 0) Add("error", string.Join(", ", order.Cycles[0]), "dependencies", "These tables point at each other in a cycle, so no order satisfies every foreign key. The tool never disables constraints; migrate them in two passes by hand.");
            foreach (var t in order.SelfReferencing) Add("warning", t, "dependencies", "The table points at itself. Rows are loaded in key order; a row that points at a higher key than its own is rejected by the foreign key.");
            var level = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); for (var i = 0; i < order.Levels.Count; i++) foreach (var n in order.Levels[i]) level[n] = i;
            foreach (var fk in s.ForeignKeys.Where(f => jobs.ContainsKey(f.Table) && !jobs.ContainsKey(f.RefTable) && !f.Table.Equals(f.RefTable, StringComparison.OrdinalIgnoreCase)))
                Add("warning", fk.Table, "dependencies", $"It points at {fk.RefTable}, which is not selected. The rows it refers to must already exist on the destination (with the same ids).");

            foreach (var (name, j) in jobs)
            {
                var p = j.Plan;
                // column checks
                foreach (var c in j.Cols)
                {
                    var chk = TypeCompatibility.Check(c.S, c.D);
                    if (chk is not null && !(chk.Message.StartsWith("the source allows NULL") && c.Transform?.StartsWith("default:") == true)) Add(chk.Level, name, c.S.Name, chk.Message);
                }
                var mapped = j.Cols.Select(c => c.D.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var dc2 in j.Dst.Columns.Where(c => !mapped.Contains(c.Name) && !c.Nullable && !c.Computed && !c.Identity && !c.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase)))
                    Add("warning", name, dc2.Name, "Required on the destination but not provided by the source: inserts fail unless the column has a default value.");
                var lobs = j.Cols.Count(c => c.D.MaxLength < 0 && ValueKinds.Of(c.D.Type) is ValueKind.Text or ValueKind.Binary or ValueKind.Xml);
                if (lobs > 0) Add("info", name, "large values", $"{lobs} column(s) hold large text or binary values (NVARCHAR(MAX), JSON, VARBINARY(MAX)). They are streamed, not loaded whole; batches are kept smaller by the adaptive batch size.");
                if (p.Strategy == Strategies.Insert && j.Dst.Rows > 0) Add("info", name, "destination rows", $"The destination table already holds about {j.Dst.Rows:N0} row(s). Rows whose key is already there are skipped, never overwritten; use 'upsert' to update them.");
                if (p.Strategy == Strategies.Update && j.Dst.Rows == 0) Add("warning", name, "destination rows", "Strategy 'update' on an empty destination table changes nothing.");

                // identity
                if (j.IdentityCol is not null && p.Identity == IdentityModes.Preserve)
                {
                    if (writes) await CheckPermissionAsync(dst, j.Dst, "ALTER", "Keeping identity values needs ALTER permission on the destination table (SET IDENTITY_INSERT).", Add, name, ct);
                    var existingMax = j.Dst.Rows > 0;
                    if (existingMax) Add("info", name, "identity", "Identity values are kept from the source. Rows already on the destination with the same id are treated as the same row.");
                }
                if (p.Identity == IdentityModes.Remap)
                {
                    Add("info", name, "identity", $"The destination generates new ids. Rows are matched by ({string.Join(", ", p.NaturalKey)}) and child tables are re-pointed to the new ids.");
                    var unique = d.Indexes.Any(i => i.Table.Equals(j.Dst.Full, StringComparison.OrdinalIgnoreCase) && (i.Unique || i.Primary) && i.Columns.Length == j.MatchCols.Count && j.MatchCols.All(m => i.Columns.Contains(m.D.Name, StringComparer.OrdinalIgnoreCase)));
                    if (!unique) Add("warning", name, "natural key", "No unique index covers the natural key on the destination. Matching will scan the table and two source rows with the same key would collide. Add a unique index first.");
                }
                foreach (var t in j.Translations) Add("info", name, t.Col.D.Name, $"Re-pointed to the new ids of {t.ParentDst.Full} through ({string.Join(", ", t.NaturalKey.Select(k => k.Dst))}); the parent table must be migrated first (it is ordered that way).");

                // selection
                await CheckSelectionAsync(p, j, st, src, Add, name, ct);
                var tt = dt.Tables.TryGetValue(j.Dst.Full, out var dtr) ? dtr : null;
                if (tt is { Triggers: > 0 } && writes) Add("warning", name, "triggers", $"{tt.Triggers} enabled trigger(s) on the destination table will fire for migrated rows.");
                if (tt is { Temporal: true } && writes) Add("info", name, "temporal", "The destination is system-versioned: its history table will record the migrated rows as new versions.");
                if (st.Tables.TryGetValue(j.Src.Full, out var str) && str.MemoryOptimized) Add("info", name, "memory-optimized", "Memory-optimized source table: read normally.");

                var batch = Math.Max(1, plan.Options.BatchSize);
                res.Tables.Add(new PreflightTable { Table = name, DestTable = j.Dst.Full, SourceRows = j.Src.Rows, DestinationRows = j.Dst.Rows, Strategy = p.Strategy, Selection = p.Mode, MappedColumns = j.Cols.Count, EstimatedBatches = (j.Src.Rows + batch - 1) / batch, Level = level.GetValueOrDefault(name) });
            }
            res.Tables.Sort((a, b) => a.Level != b.Level ? a.Level.CompareTo(b.Level) : string.Compare(a.Table, b.Table, StringComparison.OrdinalIgnoreCase));
        }

        if (plan.Mode != ExecModes.Direct)
        {
            try { var probe = Path.Combine(scriptRoot ?? Path.GetTempPath(), ".vishai-write-test"); Directory.CreateDirectory(scriptRoot ?? Path.GetTempPath()); await File.WriteAllTextAsync(probe, "x", ct); File.Delete(probe); Add("info", "", "script folder", $"Scripts are written to {scriptRoot}. A package is roughly the size of the data as text; make sure there is room (about {res.TotalSourceRows:N0} rows).");
                var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(scriptRoot ?? Path.GetTempPath()))!).AvailableFreeSpace; if (res.TotalSourceRows > 0 && free < res.TotalSourceRows * 300L) Add("warning", "", "script folder", $"Only {free / 1048576:N0} MB are free on the script drive; the package may need about {res.TotalSourceRows * 300L / 1048576:N0} MB."); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Add("error", "", "script folder", "The script folder cannot be written: " + ex.Message); }
        }
        if (writes) Add("info", "", "approval", "Writing to the destination needs an explicit approval of this exact plan. Nothing is disabled: foreign keys, check constraints and triggers stay on.");
        Add("info", "", "connectivity", "The tool connects to the source and the destination separately and carries the data itself. No linked server, OPENROWSET or direct path between the two servers is used.");
        return res;
    }

    private static async Task CheckPermissionAsync(ResolvedEndpoint ep, TableInfo t, string perm, string message, Action<string, string, string, string> add, string name, CancellationToken ct)
    {
        try
        {
            await using var c = await EndpointResolver.OpenAsync(ep, ct);
            await using var cmd = new SqlCommand("SELECT ISNULL(HAS_PERMS_BY_NAME(@o, 'OBJECT', @p), 0)", c) { CommandTimeout = 30 };
            cmd.Parameters.AddWithValue("@o", SchemaSnapshot.Q(t.Schema, t.Name)); cmd.Parameters.AddWithValue("@p", perm);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) != 1) add("error", name, "permission", message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SqlException) { add("warning", name, "permission", "The permission could not be checked: " + message); }
    }

    private static async Task CheckSelectionAsync(TablePlan p, TableJob j, TrackingInfo st, ResolvedEndpoint src, Action<string, string, string, string> add, string name, CancellationToken ct)
    {
        st.Tables.TryGetValue(j.Src.Full, out var tr);
        ColumnInfo? col = string.IsNullOrWhiteSpace(p.Column) ? null : j.Src.Columns.FirstOrDefault(c => c.Name.Equals(p.Column, StringComparison.OrdinalIgnoreCase));
        switch (p.Mode)
        {
            case Incremental.Full: break;
            case Incremental.ModifiedDate:
                if (col is null) add("error", name, "selection", $"The change-date column {p.Column} does not exist on the source.");
                else if (ValueKinds.Of(col.Type) is not ValueKind.DateTime) add("error", name, "selection", $"{col.Name} is {col.Type}: use a datetime, smalldatetime or datetime2 column.");
                else
                {
                    if (col.Nullable) add("warning", name, "selection", $"{col.Name} allows NULL: rows without a value are never selected by this method.");
                    add("info", name, "selection", "Selecting by a modified date: rows changed after the saved point are copied, with a few minutes of overlap. Deleted rows are not visible to this method. " + IncrementalAdvisor.NoHistory);
                }
                break;
            case Incremental.RowVersion:
                if (col is null || !(col.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase) || col.Type.Equals("rowversion", StringComparison.OrdinalIgnoreCase))) add("error", name, "selection", $"{p.Column} is not a rowversion (timestamp) column on the source.");
                else add("info", name, "selection", "Selecting by rowversion: every insert and update is seen, nothing depends on clocks. Deleted rows are not visible to this method. " + IncrementalAdvisor.NoHistory);
                break;
            case Incremental.PkRange:
                if (j.KeyCols.Count != 1 || ValueKinds.Of(j.KeyCols[0].S.Type) != ValueKind.Number) add("error", name, "selection", "A key range needs a single numeric key column.");
                else add("info", name, "selection", "Selecting by key range: only rows with a higher key than the saved point are new. Updates and deletes of earlier rows are not visible to this method.");
                break;
            case Incremental.ChangeTracking:
                if (tr is not { ChangeTracking: true }) add("error", name, "selection", "Change Tracking is not enabled for this table on the source (ALTER TABLE … ENABLE CHANGE_TRACKING, after enabling it for the database). Choose another method, or enable it before the first full load.");
                else add("info", name, "selection", "Selecting by Change Tracking: inserts and updates since the saved version" + (p.ApplyDeletes ? ", and deletes (authorisation required when the run is approved)" : "; deletes are not carried over") + ". If the retention period has passed, a full load is needed. " + IncrementalAdvisor.NoHistory);
                break;
            case Incremental.Keys:
                add("info", name, "selection", $"Exactly {p.Keys.Count:N0} selected row(s), found by the entity resolver. Rows outside the selection are not touched.");
                break;
            case Incremental.Cdc:
                add("error", name, "selection", "Change Data Capture is detected and recommended by the advisor, but this build cannot execute CDC runs. Use Change Tracking, a rowversion or a modified date.");
                break;
            case Incremental.Filter:
                var g = FilterGuard.Check(p.Filter);
                if (g is not null) add("error", name, "filter", g);
                else
                {
                    try { await using var c = await EndpointResolver.OpenAsync(src, ct); await using var cmd = new SqlCommand($"SET NOEXEC ON; SELECT 1 FROM {SourceSql.From(j, false)} WHERE ({p.Filter}); SET NOEXEC OFF;", c) { CommandTimeout = 30 }; await cmd.ExecuteNonQueryAsync(ct); add("info", name, "filter", "The filter compiles on the source. Deleted rows and history are not visible to a filter."); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (SqlException ex) { add("error", name, "filter", "The source cannot compile the filter: " + ex.Message); }
                }
                break;
        }
    }
}
