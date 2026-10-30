using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Migration;

public sealed class ExecutionReport
{
    public string RunId { get; set; } = "";
    public string PlanName { get; set; } = "";
    public string Mode { get; set; } = "";
    public bool DryRun { get; set; }
    public string State { get; set; } = "completed";
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; set; }
    public double Seconds { get; set; }
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public List<TableOutcome> Tables { get; set; } = new();
    public List<ReconcileTable> Reconcile { get; set; } = new();
    public List<string> Messages { get; set; } = new();
    public string? ScriptDirectory { get; set; }
    public long TotalRead => Tables.Sum(t => t.RowsRead);
    public long TotalInserted => Tables.Sum(t => t.RowsInserted);
    public long TotalUpdated => Tables.Sum(t => t.RowsUpdated);
    public long TotalSkipped => Tables.Sum(t => t.RowsSkipped);
    public long TotalDeleted => Tables.Sum(t => t.RowsDeleted);
    public int TotalRetries => Tables.Sum(t => t.Retries);
    public bool Reconciled => Reconcile.Count > 0 && Reconcile.All(r => r.Ok);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

/// <summary>Mode C's second half, and the way to run a Mode A package against a destination: runs the generated files in order, after checking each against the manifest checksum.</summary>
public sealed class ScriptExecutor
{
    private readonly MigrationContext _x; private readonly string _dir; private readonly RetryPolicy _retry;
    public ScriptExecutor(MigrationContext x, string dir) { _x = x; _dir = dir; _retry = new RetryPolicy(x.Options.MaxRetries, x.Delay); }

    public static string Sha256File(string path) { using var fs = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(fs)); }

    public async Task<List<string>> VerifyFilesAsync(ScriptManifest m, CancellationToken ct)
    {
        var problems = new List<string>();
        foreach (var t in m.Tables) foreach (var f in t.Files)
        {
            var path = Path.Combine(_dir, f.Name);
            if (!File.Exists(path)) { problems.Add($"{f.Name} is missing."); continue; }
            if (!string.Equals(await Task.Run(() => Sha256File(path), ct), f.Sha256, StringComparison.OrdinalIgnoreCase)) problems.Add($"{f.Name} was changed after it was generated (checksum differs).");
        }
        return problems;
    }

    public async Task<List<TableOutcome>> ExecuteAsync(ScriptManifest m, CancellationToken ct)
    {
        var problems = await VerifyFilesAsync(m, ct);
        if (problems.Count > 0) throw new InvalidOperationException("The script package does not match its manifest: " + string.Join(" ", problems.Take(3)));
        var outcomes = new List<TableOutcome>();
        foreach (var t in m.Tables.OrderBy(x => x.Order))
        {
            ct.ThrowIfCancellationRequested();
            var o = new TableOutcome { Table = t.Table }; var sw = Stopwatch.StartNew();
            var st = await _x.Store.GetTableAsync(_x.RunId, t.Table, ct); st.RunId = _x.RunId; st.Table = t.Table;
            if (st.State == "done") { Copy(o, st); outcomes.Add(o); continue; }
            st.State = "running"; st.StartedUtc ??= DateTime.UtcNow; st.Total = t.ExpectedRows; st.LowerBound = t.SelectionFrom; st.UpperBound = t.SelectionUpper; await _x.Store.SaveTableAsync(st, ct);
            try
            {
                foreach (var f in t.Files.Where(f => f.Batch > st.Batches).OrderBy(f => f.Batch))
                {
                    ct.ThrowIfCancellationRequested();
                    if (await _x.Store.CancelRequestedAsync(_x.RunId, ct)) throw new RunCancelledException();
                    var text = await File.ReadAllTextAsync(Path.Combine(_dir, f.Name), ct);
                    var counts = await _retry.RunAsync(async attempt =>
                    {
                        // a dry run executes the files inside one outer transaction (their own BEGIN/COMMIT nest), so later tables can see earlier ones; it is rolled back at the end
                        var session = _x.Session; SqlConnection? own = session is null ? await EndpointResolver.OpenAsync(_x.Destination, ct) : null;
                        try
                        {
                            await using var cmd = new SqlCommand(text, session?.Connection ?? own!, session?.Transaction) { CommandTimeout = _x.Options.CommandTimeoutSeconds };
                            await using var r = await cmd.ExecuteReaderAsync(ct);
                            if (!await r.ReadAsync(ct)) return (0L, 0L, 0L);
                            return (r.GetInt64(3), r.GetInt64(4), r.GetInt64(5));
                        }
                        finally { if (own is not null) await own.DisposeAsync(); }
                    }, (n, ex, wait) => { st.Retries++; _ = _x.Store.LogAsync(_x.RunId, "warn", t.Table, $"File {f.Name} hit a temporary error ({ex.Message.Split('\n')[0]}). Retry {n} in {wait.TotalSeconds:0.#} s. The file is idempotent.", ct); }, ct);
                    if (_x.Faults is not null) await _x.Faults.AfterCommitAsync(t.Table, f.Batch, ct);
                    st.Batches = f.Batch; st.RowsRead += f.Rows; st.RowsInserted += counts.Item1; st.RowsUpdated += counts.Item2; st.RowsSkipped += counts.Item3;
                    if (!_x.DryRun) await _x.Store.SaveTableAsync(st, ct);
                    _x.Progress?.Invoke(t.Table, st.RowsRead, t.ExpectedRows);
                }
                if (!_x.DryRun && _x.Options.UseWatermarks && t.SelectionMode is Incremental.ModifiedDate or Incremental.RowVersion or Incremental.ChangeTracking or Incremental.PkRange && t.SelectionUpper is not null)
                    await _x.Store.SetWatermarkAsync(_x.Scope, t.Table, t.SelectionMode, t.SelectionUpper, ct);
                st.State = "done"; st.FinishedUtc = DateTime.UtcNow; await _x.Store.SaveTableAsync(st, ct);
                await _x.Store.LogAsync(_x.RunId, "info", t.Table, $"Executed {t.Files.Count} script file(s): {st.RowsInserted:N0} inserted, {st.RowsUpdated:N0} updated, {st.RowsSkipped:N0} already there{(_x.DryRun ? " (dry run: rolled back)" : "")}.", ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { st.State = "pending"; await _x.Store.SaveTableAsync(st, CancellationToken.None); throw; }
            catch (RunCancelledException) { st.State = "pending"; await _x.Store.SaveTableAsync(st, CancellationToken.None); throw; }
            catch (Exception ex) when (ex is not InjectedCrash)
            {
                st.State = "failed"; st.Error = ex.Message.Length > 1800 ? ex.Message[..1800] : ex.Message; await _x.Store.SaveTableAsync(st, CancellationToken.None);
                await _x.Store.LogAsync(_x.RunId, "error", t.Table, "Failed: " + st.Error, CancellationToken.None);
            }
            Copy(o, st); o.Seconds = sw.Elapsed.TotalSeconds; outcomes.Add(o);
            if (st.State == "failed") break;      // the manifest is in dependency order: later tables may need this one
        }
        return outcomes;
    }

    private static void Copy(TableOutcome o, RunTableState s)
    {
        o.RowsRead = s.RowsRead; o.RowsInserted = s.RowsInserted; o.RowsUpdated = s.RowsUpdated; o.RowsSkipped = s.RowsSkipped; o.Batches = s.Batches; o.Retries = s.Retries; o.State = s.State; o.Error = s.Error; o.UpperBound = s.UpperBound; o.LowerBound = s.LowerBound;
    }
}

/// <summary>Runs a whole plan: reads both structures, builds a job per table, orders by foreign keys, runs the chosen mode, reconciles, reports.</summary>
public sealed class MigrationExecutor
{
    public async Task<ExecutionReport> RunAsync(MigrationPlan plan, MigrationContext x, string? scriptDir, bool reconcile, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var rep = new ExecutionReport { RunId = x.RunId.ToString(), PlanName = plan.Name, Mode = plan.Mode, DryRun = x.DryRun, Source = $"{x.Source.Server} / {x.Source.Database}", Destination = $"{x.Destination.Server} / {x.Destination.Database}", ScriptDirectory = scriptDir };
        SchemaSnapshot src, dst;
        try
        {
            await using var sc = await EndpointResolver.OpenAsync(x.Source, ct, x.ReadOnlyIntentOnSource); await using var dc = await EndpointResolver.OpenAsync(x.Destination, ct);
            src = await SchemaSnapshot.ReadAsync(sc, false, ct); dst = await SchemaSnapshot.ReadAsync(dc, false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Fail(rep, sw, "Could not read the database structure: " + ex.Message); }

        var byName = plan.Tables.ToDictionary(t => src.Find(t.Table)?.Full ?? t.Table, StringComparer.OrdinalIgnoreCase);
        var jobs = new Dictionary<string, TableJob>(StringComparer.OrdinalIgnoreCase); var errors = new List<string>();
        foreach (var (name, tp) in byName)
        {
            var r = JobBuilder.Build(tp, src, dst, byName);
            if (r.Job is null) errors.Add(r.Error!); else jobs[name] = r.Job;
        }
        if (errors.Count > 0) return Fail(rep, sw, errors.ToArray());

        var order = DependencyOrder.Sort(jobs.Keys, src.ForeignKeys);
        if (order.Cycles.Count > 0) return Fail(rep, sw, $"These tables point at each other in a cycle, so no order can satisfy every foreign key: {string.Join(", ", order.Cycles[0])}. Migrate them in two passes by hand (insert with the cyclic column NULL, then update it).");
        foreach (var t in order.SelfReferencing) rep.Messages.Add($"{t} points at itself. Rows are loaded in key order, so a row that points at a higher key than its own will be rejected by the foreign key; the tool never disables constraints.");
        var ordered = order.Levels.SelectMany(l => l).Select(n => jobs[n]).ToList();

        DryRunSession? session = null;
        try
        {
            if (x.DryRun && plan.Mode != ExecModes.Script) { session = await DryRunSession.BeginAsync(x.Destination, ct); x.Session = session; rep.Messages.Add("Dry run: everything is applied inside one transaction on the destination, one table at a time, and rolled back at the end. Nothing is kept."); }
            switch (plan.Mode)
            {
                case ExecModes.Direct: await RunDirectAsync(rep, x, order, jobs, src, ct); break;
                case ExecModes.Script:
                {
                    var gen = new ScriptGenerator(x, scriptDir ?? throw new InvalidOperationException("No script folder."));
                    var m = await gen.GenerateAsync(ordered, plan, x.RunId.ToString(), ct);
                    rep.Tables.AddRange(m.Tables.Select(t => new TableOutcome { Table = t.Table, State = "scripted", RowsRead = t.ExpectedRows, Batches = t.Files.Count, LowerBound = t.SelectionFrom, UpperBound = t.SelectionUpper }));
                    rep.Messages.Add($"Scripts written: {m.TotalFiles} file(s), {m.TotalRows:N0} row(s). Nothing was written to the destination.");
                    break;
                }
                case ExecModes.Hybrid:
                {
                    var gen = new ScriptGenerator(x, scriptDir ?? throw new InvalidOperationException("No script folder."));
                    ScriptManifest m;
                    var manifestPath = Path.Combine(scriptDir, "manifest.json");
                    if (File.Exists(manifestPath) && ScriptManifest.FromJson(await File.ReadAllTextAsync(manifestPath, ct)) is { } existing && existing.PlanHash == plan.Hash() && existing.RunId == x.RunId.ToString()) m = existing;       // a resumed run re-uses the package it already generated
                    else m = await gen.GenerateAsync(ordered, plan, x.RunId.ToString(), ct);
                    rep.Messages.Add($"Scripts generated and kept for audit: {m.TotalFiles} file(s), {m.TotalRows:N0} row(s).");
                    rep.Tables.AddRange(await new ScriptExecutor(x, scriptDir).ExecuteAsync(m, ct));
                    break;
                }
            }
        }
        catch (RunCancelledException) { rep.State = "cancelled"; rep.Messages.Add("The run was cancelled. Finished batches stay; start it again to continue."); return Finish(rep, sw); }
        finally { if (session is not null) { x.Session = null; await session.DisposeAsync(); } }

        if (rep.Tables.Any(t => t.State == "failed")) rep.State = "failed";
        if (reconcile && plan.Mode != ExecModes.Script && !x.DryRun)
        {
            foreach (var t in rep.Tables.Where(t => t.State == "done"))
            {
                ct.ThrowIfCancellationRequested();
                if (!jobs.TryGetValue(src.Find(t.Table)?.Full ?? t.Table, out var job)) continue;
                rep.Reconcile.Add(await Reconciler.RunAsync(job, x, t.LowerBound, t.UpperBound, ct));
                await x.Store.LogAsync(x.RunId, rep.Reconcile[^1].Ok ? "info" : "error", t.Table, rep.Reconcile[^1].Ok ? $"Reconciled: {rep.Reconcile[^1].SourceRowsInScope:N0} source row(s) in scope all match on the destination." : $"Reconciliation found {rep.Reconcile[^1].MissingOnDestination:N0} missing and {rep.Reconcile[^1].Different:N0} different row(s).{(rep.Reconcile[^1].Error is null ? "" : " " + rep.Reconcile[^1].Error)}", ct);
            }
            if (rep.State == "completed" && rep.Reconcile.Any(r => !r.Ok)) { rep.State = "failed"; rep.Messages.Add("The data was written but reconciliation found differences. Read the reconcile section before relying on the destination."); }
        }
        return Finish(rep, sw);
    }

    private static ExecutionReport Fail(ExecutionReport r, Stopwatch sw, params string[] messages) { r.State = "failed"; r.Messages.AddRange(messages); return Finish(r, sw); }
    private static ExecutionReport Finish(ExecutionReport r, Stopwatch sw) { r.FinishedUtc = DateTime.UtcNow; r.Seconds = sw.Elapsed.TotalSeconds; return r; }

    private static async Task RunDirectAsync(ExecutionReport rep, MigrationContext x, DependencyResult order, Dictionary<string, TableJob> jobs, SchemaSnapshot src, CancellationToken ct)
    {
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var level in order.Levels)
        {
            using var gate = new SemaphoreSlim(x.DryRun ? 1 : Math.Max(1, x.Options.MaxParallelTables));
            var tasks = level.Select(async name =>
            {
                var job = jobs[name];
                var blocked = src.ForeignKeys.Where(f => f.Table.Equals(name, StringComparison.OrdinalIgnoreCase) && failed.Contains(f.RefTable)).Select(f => f.RefTable).FirstOrDefault();
                if (blocked is not null)
                {
                    var st = await x.Store.GetTableAsync(x.RunId, job.Plan.Table, ct); st.RunId = x.RunId; st.Table = job.Plan.Table; st.State = "skipped"; st.Error = $"Skipped: its parent table {blocked} did not finish."; await x.Store.SaveTableAsync(st, ct);
                    return new TableOutcome { Table = job.Plan.Table, State = "skipped", Error = st.Error };
                }
                await gate.WaitAsync(ct);
                try { return await new TableMover(x, job).RunAsync(ct); } finally { gate.Release(); }
            }).ToList();
            foreach (var o in await Task.WhenAll(tasks)) { rep.Tables.Add(o); if (o.State is "failed" or "skipped") failed.Add(src.Find(o.Table)?.Full ?? o.Table); }
        }
    }
}
