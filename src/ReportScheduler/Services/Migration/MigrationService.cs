using System.Text.Json;
using Hangfire;
using Hangfire.Server;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Operations;

namespace ReportScheduler.Services.Migration;

public sealed class MigrationOptions
{
    /// <summary>Where script packages are written (Mode A and Mode C). Needs room for roughly the size of the data as text.</summary>
    public string ScriptPath { get; set; } = "";
    /// <summary>Days after which a finished run's script folder is deleted by the housekeeping. 0 keeps everything.</summary>
    public int KeepScriptDays { get; set; } = 30;
}

/// <summary>The durable checkpoints, log and watermarks of an execution, kept in the application database. Each call uses its own context, so tables running in parallel never share one.</summary>
public sealed class EfRunStore : IRunStore
{
    private readonly IServiceScopeFactory _scopes;
    /// <summary>The attempt this store writes for. When set, every checkpoint is refused (<see cref="FencedOffException"/>) once a newer attempt owns the run.</summary>
    public Guid? Lease { get; }
    public EfRunStore(IServiceScopeFactory scopes, Guid? lease = null) { _scopes = scopes; Lease = lease; }

    /// <summary>Throws when this attempt no longer owns the run. Called inside the destination transaction right before every commit.</summary>
    public async Task FenceAsync(Guid run, CancellationToken ct)
    {
        if (Lease is null) return;
        using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await db.MigrationRuns.AsNoTracking().Where(r => r.Id == run).Select(r => r.LeaseId).FirstOrDefaultAsync(CancellationToken.None);
        if (owner != Lease) throw new FencedOffException();
    }

    private static RunTableState ToState(MigrationRunTable r) => new()
    {
        RunId = r.RunId, Table = r.TableName, State = r.State, RowsRead = r.RowsRead, RowsInserted = r.RowsInserted, RowsUpdated = r.RowsUpdated, RowsSkipped = r.RowsSkipped, RowsDeleted = r.RowsDeleted,
        Batches = r.Batches, Retries = r.Retries, LastKeyJson = r.LastKeyJson, UpperBound = r.UpperBound, LowerBound = r.LowerBound, Total = r.TotalRows, BatchSize = r.BatchSize, Error = r.Error, StartedUtc = r.StartedUtc, FinishedUtc = r.FinishedUtc,
        InFlightBatch = r.InFlightBatch, InFlightToJson = r.InFlightToJson, FailedBatch = r.FailedBatch, ErrorKind = r.ErrorKind, LastProgressUtc = r.LastProgressUtc, JobHash = r.JobHash
    };

    public async Task<RunTableState> GetTableAsync(Guid run, string table, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.MigrationRunTables.AsNoTracking().FirstOrDefaultAsync(r => r.RunId == run && r.TableName == table, ct);
        if (row is not null) return ToState(row);
        var s = new RunTableState { RunId = run, Table = table }; await SaveTableAsync(s, ct); return s;
    }

    public async Task SaveTableAsync(RunTableState s, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (Lease is { } lease)
        {
            // fenced checkpoint: an older worker can never move a checkpoint the newer attempt relies on; real progress is stamped on the run at the same time
            var mine = await db.MigrationRuns.Where(r => r.Id == s.RunId && r.LeaseId == lease)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.ProgressUtc, r => s.LastProgressUtc ?? r.ProgressUtc), CancellationToken.None);
            if (mine == 0) throw new FencedOffException();
        }
        var row = await db.MigrationRunTables.FirstOrDefaultAsync(r => r.RunId == s.RunId && r.TableName == s.Table, ct);
        if (row is null) { row = new MigrationRunTable { RunId = s.RunId, TableName = s.Table }; db.MigrationRunTables.Add(row); }
        row.State = s.State; row.RowsRead = s.RowsRead; row.RowsInserted = s.RowsInserted; row.RowsUpdated = s.RowsUpdated; row.RowsSkipped = s.RowsSkipped; row.RowsDeleted = s.RowsDeleted; row.Batches = s.Batches; row.Retries = s.Retries;
        row.LastKeyJson = s.LastKeyJson; row.UpperBound = s.UpperBound; row.LowerBound = s.LowerBound; row.TotalRows = s.Total; row.BatchSize = s.BatchSize; row.Error = s.Error is { Length: > 2000 } e ? e[..2000] : s.Error; row.StartedUtc = s.StartedUtc; row.FinishedUtc = s.FinishedUtc;
        row.InFlightBatch = s.InFlightBatch; row.InFlightToJson = s.InFlightToJson is { Length: > 2000 } ? null : s.InFlightToJson; row.FailedBatch = s.FailedBatch; row.ErrorKind = s.ErrorKind; row.LastProgressUtc = s.LastProgressUtc; row.JobHash = s.JobHash;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    public async Task LogAsync(Guid run, string level, string? table, string message, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.MigrationRunLogs.Add(new MigrationRunLog { RunId = run, Level = level, TableName = table, Message = message.Length > 2000 ? message[..2000] : message });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch { /* a log line must never fail a migration */ }
    }

    public async Task<bool> CancelRequestedAsync(Guid run, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.MigrationRuns.AsNoTracking().Where(r => r.Id == run).Select(r => r.CancelRequested).FirstOrDefaultAsync(ct);
    }

    public async Task<string?> GetWatermarkAsync(string scope2, string table, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.MigrationWatermarks.AsNoTracking().Where(w => w.Scope == scope2 && w.TableName == table).Select(w => w.Value).FirstOrDefaultAsync(ct);
    }

    public async Task SetWatermarkAsync(string scope2, string table, string kind, string value, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var w = await db.MigrationWatermarks.FirstOrDefaultAsync(x => x.Scope == scope2 && x.TableName == table, ct);
        if (w is null) { w = new MigrationWatermark { Scope = scope2, TableName = table }; db.MigrationWatermarks.Add(w); }
        w.Kind = kind; w.Value = value; w.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}

public sealed record ServiceResult(string? Error, object? Data = null);

/// <summary>Creating, checking, approving and starting runs. The rules of the approval live here, not in the page.</summary>
public sealed class MigrationService
{
    private readonly AppDbContext _db; private readonly EndpointResolver _resolver; private readonly IBackgroundJobClient _jobs; private readonly Microsoft.Extensions.Options.IOptions<MigrationOptions> _opt; private readonly MonitorAuditor _audit; private readonly IServiceScopeFactory _scopes;

    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public MigrationService(AppDbContext db, EndpointResolver resolver, IBackgroundJobClient jobs, Microsoft.Extensions.Options.IOptions<MigrationOptions> opt, MonitorAuditor audit, IServiceScopeFactory scopes, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    { _db = db; _resolver = resolver; _jobs = jobs; _opt = opt; _audit = audit; _scopes = scopes; _gate = gate; }

    public string ScriptRoot => string.IsNullOrWhiteSpace(_opt.Value.ScriptPath) ? Path.Combine(Path.GetTempPath(), "vishai-migration") : _opt.Value.ScriptPath;

    public async Task<ServiceResult> CreateRunAsync(MigrationPlan plan, bool dryRun, string? user, CancellationToken ct)
    {
        var errors = PlanValidation.Validate(plan);
        if (errors.Count > 0) return new(string.Join(" ", errors));
        var run = new MigrationRun { PlanName = plan.Name.Trim(), PlanJson = plan.ToJson(), PlanHash = plan.Hash(), Mode = plan.Mode, DryRun = dryRun, State = "draft", CreatedBy = user };
        _db.MigrationRuns.Add(run); await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, plan.Destination.Database, "MigrationRun", null, true, 0, $"Run {run.Id} created for plan '{plan.Name}' ({plan.Mode}{(dryRun ? ", dry run" : "")}); {plan.Tables.Count} table(s)");
        return new(null, new { id = run.Id });
    }

    public async Task<ServiceResult> PreflightAsync(Guid id, string? user, CancellationToken ct)
    {
        var run = await _db.MigrationRuns.FirstOrDefaultAsync(r => r.Id == id, ct); if (run is null) return new("Run not found.");
        if (run.State is "queued" or "running") return new("The run is already in progress.");
        var plan = MigrationPlan.FromJson(run.PlanJson)!;
        var src = await _resolver.ResolveAsync(plan.Source, ct); var dst = await _resolver.ResolveAsync(plan.Destination, ct);
        if (src is null) return new("The source server is not available (it may have been removed)."); if (dst is null) return new("The destination server is not available (it may have been removed).");
        var res = await new PreflightRunner().RunAsync(plan, src, dst, ScriptRoot, ct);
        run.PreflightJson = JsonSerializer.Serialize(res, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        run.ApprovedBy = null; run.ApprovedUtc = null; run.ApprovedHash = null;
        run.State = res.Ok ? "preflighted" : "draft";
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, plan.Destination.Database, "MigrationPreflight", null, res.Ok, res.Errors, $"Run {id}: preflight {(res.Ok ? "passed" : "found " + res.Errors + " error(s)")}, {res.Warnings} warning(s)");
        return new(null, res);
    }

    /// <summary>The approval ties a person, a time and the exact plan together. Typing the destination database name proves they looked at where the data will go. Deleting on the destination needs its own tick.</summary>
    public async Task<ServiceResult> ApproveAsync(Guid id, string? user, string? typedDatabase, bool allowDeletes, CancellationToken ct)
    {
        var run = await _db.MigrationRuns.FirstOrDefaultAsync(r => r.Id == id, ct); if (run is null) return new("Run not found.");
        var plan = MigrationPlan.FromJson(run.PlanJson)!;
        if (run.State != "preflighted") return new("Run the preflight first, and fix its errors.");
        if (run.PlanHash != plan.Hash()) return new("The plan changed after the preflight. Run the preflight again.");
        if (plan.Mode == ExecModes.Script) return new("Script generation never writes to the destination, so it needs no approval. Start it directly.");
        if (!string.Equals(typedDatabase?.Trim(), plan.Destination.Database?.Trim(), StringComparison.OrdinalIgnoreCase)) return new($"Type the destination database name ({plan.Destination.Database}) to approve writing to it.");
        if (allowDeletes && !plan.Tables.Any(t => t.ApplyDeletes)) return new("Deletes were authorised, but no table in the plan asks to carry deletes over.");
        if (_gate is not null)
        {
            var d = await _gate.CheckAsync(new("Migration", plan.Destination.Ref ?? "", plan.Destination.Database, null, null, user, Confirmed: true, Summary: $"approve run {id}{(allowDeletes ? " with deletes" : "")}"), ct);
            if (!d.Allowed) return new(d.Message);
        }
        run.ApprovedBy = user; run.ApprovedUtc = DateTime.UtcNow; run.ApprovedHash = run.PlanHash; run.AllowDeletes = allowDeletes; run.State = "approved";
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, plan.Destination.Database, "MigrationApprove", null, true, 0, $"Run {id}: approved to write to {plan.Destination.Database} on {(await _resolver.ResolveAsync(plan.Destination, ct))?.Server}{(allowDeletes ? "; deletes authorised" : "")}; plan {run.PlanHash}");
        return new(null);
    }

    public async Task<ServiceResult> StartAsync(Guid id, string? user, CancellationToken ct)
    {
        var run = await _db.MigrationRuns.FirstOrDefaultAsync(r => r.Id == id, ct); if (run is null) return new("Run not found.");
        var plan = MigrationPlan.FromJson(run.PlanJson)!;
        if (run.State is "queued" or "running") return new("The run is already in progress.");
        if (plan.Mode == ExecModes.Script) { if (run.State != "preflighted" && run.State != "failed" && run.State != "cancelled") return new("Run the preflight first."); }
        else if (run.DryRun)
        {
            // a dry run applies every batch and rolls it back, so nothing is kept; it needs a passed preflight but no approval
            if (run.State is not ("preflighted" or "completed" or "failed" or "cancelled")) return new("Run the preflight first.");
        }
        else
        {
            if (run.State is not ("approved" or "failed" or "cancelled")) return new("The run has not been approved.");
            if (run.ApprovedHash != plan.Hash() || run.ApprovedBy is null) return new("The approval no longer matches the plan. Run the preflight and approve again.");
        }
        run.State = "queued"; run.CancelRequested = false; run.CancelRequestedUtc = null; run.Error = null; run.FinishedUtc = null;
        run.PendingKind = run.Attempt == 0 ? "start" : "resume"; run.PendingBy = user;
        await _db.SaveChangesAsync(ct);
        run.JobId = _jobs.Enqueue<MigrationJob>(j => j.RunAsync(run.Id, null, CancellationToken.None));
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, plan.Destination.Database, "MigrationStart", null, true, 0, $"Run {id} started ({plan.Mode}{(run.DryRun ? ", dry run" : "")})");
        return new(null, new { jobId = run.JobId });
    }

    public async Task<ServiceResult> CancelAsync(Guid id, string? user, CancellationToken ct)
    {
        var run = await _db.MigrationRuns.FirstOrDefaultAsync(r => r.Id == id, ct); if (run is null) return new("Run not found.");
        if (run.State is not ("queued" or "running")) return new("The run is not running.");
        run.CancelRequested = true; run.CancelRequestedUtc = DateTime.UtcNow; await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "MigrationCancel", null, true, 0, $"Run {id}: cancel requested. Finished batches stay; the run can be started again to continue.");
        return new(null);
    }

    public async Task<ServiceResult> RecordWatermarksAsync(Guid id, string? user, CancellationToken ct)
    {
        var run = await _db.MigrationRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct); if (run is null) return new("Run not found.");
        var plan = MigrationPlan.FromJson(run.PlanJson)!;
        if (plan.Mode != ExecModes.Script) return new("Only script runs need this: direct and hybrid runs record their own watermarks.");
        var manifestPath = Path.Combine(run.ScriptDir ?? "", "manifest.json"); if (!File.Exists(manifestPath)) return new("The script package is no longer on disk.");
        var m = ScriptManifest.FromJson(await File.ReadAllTextAsync(manifestPath, ct)); if (m is null) return new("The manifest is damaged.");
        var store = new EfRunStore(_scopes); var n = 0;
        foreach (var t in m.Tables.Where(t => t.SelectionMode is Incremental.ModifiedDate or Incremental.RowVersion or Incremental.ChangeTracking or Incremental.PkRange && t.SelectionUpper is not null)) { await store.SetWatermarkAsync(plan.Scope(), t.Table, t.SelectionMode, t.SelectionUpper!, ct); n++; }
        await _audit.WriteAsync(user, null, plan.Destination.Database, "MigrationWatermark", null, true, n, $"Run {id}: watermarks saved for {n} table(s) after the scripts were run by hand");
        return new(null, new { saved = n });
    }
}

/// <summary>The Hangfire job. Hangfire re-queues it if the host stops mid-run; the checkpoints make the second attempt continue where the first stopped, and every batch is idempotent.</summary>
public sealed class MigrationJob
{
    private readonly AppDbContext _db; private readonly EndpointResolver _resolver; private readonly IServiceScopeFactory _scopes; private readonly Microsoft.Extensions.Options.IOptions<MigrationOptions> _opt; private readonly MonitorAuditor _audit; private readonly OperationTracker _tracker; private readonly ILogger<MigrationJob> _log;
    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public MigrationJob(AppDbContext db, EndpointResolver resolver, IServiceScopeFactory scopes, Microsoft.Extensions.Options.IOptions<MigrationOptions> opt, MonitorAuditor audit, OperationTracker tracker, ILogger<MigrationJob> log, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    { _db = db; _resolver = resolver; _scopes = scopes; _opt = opt; _audit = audit; _tracker = tracker; _log = log; _gate = gate; }

    /// <summary>Script packages hold data as text. Finished ones are deleted after <c>Migration:KeepScriptDays</c> (0 keeps everything); a package of a run that is still active is never touched.</summary>
    private async Task CleanOldPackagesAsync()
    {
        try
        {
            var days = _opt.Value.KeepScriptDays; if (days <= 0) return;
            var root = string.IsNullOrWhiteSpace(_opt.Value.ScriptPath) ? Path.Combine(Path.GetTempPath(), "vishai-migration") : _opt.Value.ScriptPath; if (!Directory.Exists(root)) return;
            var active = await _db.MigrationRuns.AsNoTracking().Where(r => r.State == "queued" || r.State == "running" || r.State == "approved" || r.State == "preflighted").Select(r => r.ScriptDir).ToListAsync();
            foreach (var d in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(d); if (name.Length != 32 || !name.All(Uri.IsHexDigit)) continue;      // only folders this tool made
                if (active.Contains(d, StringComparer.OrdinalIgnoreCase) || Directory.GetLastWriteTimeUtc(d) > DateTime.UtcNow.AddDays(-days)) continue;
                try { Directory.Delete(d, true); } catch (IOException) { /* in use: next time */ }
            }
        }
        catch (Exception ex) { _log.LogDebug(ex, "Script package clean-up skipped."); }
    }

    /// <summary>A worker that has not written its heartbeat for this long is gone (crash, killed process): another attempt may take the run over.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("DB migration {0}")]
    public async Task RunAsync(Guid runId, PerformContext? context, CancellationToken ct)
    {
        // claim: only a queued run, or a running one whose worker stopped reporting, gets a new lease; everything older is fenced off from now on
        var lease = Guid.NewGuid(); var now = DateTime.UtcNow; var stale = now - StaleAfter;
        var claimed = await _db.MigrationRuns.Where(r => r.Id == runId && (r.State == "queued" || (r.State == "running" && (r.HeartbeatUtc == null || r.HeartbeatUtc < stale))))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.LeaseId, lease).SetProperty(r => r.HeartbeatUtc, now).SetProperty(r => r.Attempt, r => r.Attempt + 1), CancellationToken.None);
        var run = await _db.MigrationRuns.FirstOrDefaultAsync(r => r.Id == runId, CancellationToken.None);
        if (run is null) { _log.LogWarning("Migration run {Id} no longer exists.", runId); return; }
        if (claimed == 0) { _log.LogInformation("Migration run {Id} is owned by a live worker or not queued ({State}); this job does nothing.", runId, run.State); return; }
        var kind = run.State == "running" ? "takeover" : run.PendingKind ?? "start";
        await CleanOldPackagesAsync();
        var plan = MigrationPlan.FromJson(run.PlanJson)!;
        var store = new EfRunStore(_scopes, lease);
        var attempt = new MigrationRunAttempt { RunId = runId, AttemptNo = run.Attempt, Kind = kind, LeaseId = lease, StartedBy = kind == "takeover" ? "automatic" : run.PendingBy ?? run.ApprovedBy ?? run.CreatedBy, Checkpoint = await CheckpointTextAsync(runId) };
        _db.MigrationRunAttempts.Add(attempt);
        run.State = "running"; run.StartedUtc ??= DateTime.UtcNow; run.Error = null; run.PendingKind = null; await _db.SaveChangesAsync(CancellationToken.None);
        await store.LogAsync(runId, "info", null, kind switch
        {
            "takeover" => $"Attempt {run.Attempt}: the previous worker stopped reporting, so this attempt took the run over. The old worker is fenced off and cannot write any more. Continuing from the last checkpoint ({attempt.Checkpoint}).",
            "start" => $"Run started ({plan.Mode}{(run.DryRun ? ", dry run" : "")}).",
            _ => $"Attempt {run.Attempt} ({kind}) by {attempt.StartedBy}: continuing from the last checkpoint ({attempt.Checkpoint}). Completed tables and committed batches are kept."
        }, ct);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var beat = new CancellationTokenSource();
        var fenced = false;
        var heartbeat = HeartbeatAsync(runId, lease, stop, () => fenced = true, beat.Token);
        string outcome = "failed";
        try
        {
            var src = await _resolver.ResolveAsync(plan.Source, ct); var dst = await _resolver.ResolveAsync(plan.Destination, ct);
            if (src is null || dst is null) throw new InvalidOperationException("A server of this plan is no longer available.");
            // Guardrails before anything touches the destination (dry runs too: they write and roll back). Script mode only writes files.
            if (plan.Mode != ExecModes.Script && _gate is not null)
                await _gate.EnsureAsync(new("Migration", plan.Destination.Ref ?? "", plan.Destination.Database, null, null, run.ApprovedBy ?? run.CreatedBy, Confirmed: true, Summary: $"run {runId} attempt {run.Attempt}{(run.DryRun ? " (dry run)" : "")}"), CancellationToken.None);
            var root = string.IsNullOrWhiteSpace(_opt.Value.ScriptPath) ? Path.Combine(Path.GetTempPath(), "vishai-migration") : _opt.Value.ScriptPath;
            var dir = plan.Mode == ExecModes.Direct ? null : Path.Combine(root, runId.ToString("N")); run.ScriptDir = dir; await _db.SaveChangesAsync(CancellationToken.None);
            using var op = _tracker.Begin("migration:" + runId.ToString("N")[..12], "migration", $"DB migration: {plan.Name}", run.CreatedBy, "migration");
            var x = new MigrationContext
            {
                RunId = runId, Source = src, Destination = dst, Options = plan.Options, Store = store, Scope = plan.Scope(), DryRun = run.DryRun, AllowDeletes = run.AllowDeletes,
                Progress = (table, done, total) => op.Report(message: $"{table}: {done:N0}{(total is { } t && t > 0 ? $" of {t:N0}" : "")} rows"),
                Fence = token => store.FenceAsync(runId, token), LockResource = "VishAi_Migration_" + runId.ToString("N")
            };
            var report = await new MigrationExecutor().RunAsync(plan, x, dir, reconcile: true, stop.Token);
            var error = report.State == "failed" ? report.Messages.FirstOrDefault() ?? report.Tables.FirstOrDefault(t => t.State == "failed")?.Error ?? "See the report." : null;
            if (error is { Length: > 1800 }) error = error[..1800];
            var json = report.ToJson(); var state = report.State;
            // the end state is written only while this attempt still owns the run
            var mine = await _db.MigrationRuns.Where(r => r.Id == runId && r.LeaseId == lease).ExecuteUpdateAsync(u => u.SetProperty(r => r.ReportJson, json).SetProperty(r => r.State, state)
                .SetProperty(r => r.FinishedUtc, DateTime.UtcNow).SetProperty(r => r.Error, error).SetProperty(r => r.HeartbeatUtc, (DateTime?)null), CancellationToken.None);
            if (mine == 0) throw new FencedOffException();
            outcome = report.State;
            await _audit.WriteAsync(run.ApprovedBy ?? run.CreatedBy, null, plan.Destination.Database, "MigrationFinished", null, report.State == "completed", (int)Math.Min(int.MaxValue, report.TotalInserted + report.TotalUpdated), $"Run {runId} {report.State}: {report.TotalInserted:N0} inserted, {report.TotalUpdated:N0} updated, {report.TotalDeleted:N0} deleted, {report.TotalSkipped:N0} already there, {report.TotalRetries} retries{(report.Reconcile.Count > 0 ? "; reconciliation " + (report.Reconciled ? "matched" : "found differences") : "")}");
        }
        catch (Exception ex) when (ex is FencedOffException || fenced)
        {
            // a newer attempt owns the run: leave its state alone, only record that this worker stood down
            outcome = "fenced";
            await LogUnfencedAsync(runId, "warn", "An older worker of this run stopped: a newer attempt took over, and this worker wrote nothing after that.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // the host is stopping: keep "running" but drop the heartbeat, so the re-queued job takes over at once instead of waiting for it to go stale
            outcome = "interrupted";
            await _db.MigrationRuns.Where(r => r.Id == runId && r.LeaseId == lease).ExecuteUpdateAsync(u => u.SetProperty(r => r.HeartbeatUtc, (DateTime?)null), CancellationToken.None);
            await store.LogAsync(runId, "warn", null, "The host stopped. The run continues from its last checkpoint when the job is picked up again.", CancellationToken.None);
            throw;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stop was pressed while a command was running: the command was cancelled on the server and its batch rolled back
            outcome = "cancelled";
            await FinishOwnedAsync(runId, lease, "cancelled", null);
            await store.LogAsync(runId, "warn", null, "Stopped on request while a batch was running: that batch was rolled back. Completed work is kept; Resume continues from the last checkpoint.", CancellationToken.None);
        }
        catch (Exception ex)
        {
            await FinishOwnedAsync(runId, lease, "failed", ex.Message.Length > 1800 ? ex.Message[..1800] : ex.Message);
            await store.LogAsync(runId, "error", null, "Run failed: " + ex.Message, CancellationToken.None);
        }
        finally
        {
            beat.Cancel();
            try { await heartbeat; } catch (OperationCanceledException) { }
            await EndAttemptAsync(attempt.Id, runId, outcome);
        }
    }

    /// <summary>Writes the end state only while this attempt still owns the run.</summary>
    private async Task FinishOwnedAsync(Guid runId, Guid lease, string state, string? error)
    {
        using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.MigrationRuns.Where(r => r.Id == runId && r.LeaseId == lease)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, state).SetProperty(r => r.Error, error).SetProperty(r => r.FinishedUtc, DateTime.UtcNow).SetProperty(r => r.HeartbeatUtc, (DateTime?)null), CancellationToken.None);
    }

    private async Task LogUnfencedAsync(Guid runId, string level, string message) => await new EfRunStore(_scopes).LogAsync(runId, level, null, message, CancellationToken.None);

    /// <summary>"3 of 5 table(s) done; dbo.C after batch 3 (batch 4 to reconcile)": where the work stood, for the attempt history.</summary>
    private async Task<string> CheckpointTextAsync(Guid runId)
    {
        var rows = await _db.MigrationRunTables.AsNoTracking().Where(t => t.RunId == runId).ToListAsync(CancellationToken.None);
        if (rows.Count == 0) return "nothing committed yet";
        var open = rows.Where(r => r.State != "done").OrderBy(r => r.TableName).Select(r => $"{r.TableName} after batch {r.Batches}{(r.InFlightBatch is { } b ? $" (batch {b} to reconcile)" : "")}").Take(3);
        var text = $"{rows.Count(r => r.State == "done")} table(s) done" + (open.Any() ? "; " + string.Join("; ", open) : "");
        return text.Length > 990 ? text[..990] : text;
    }

    private async Task EndAttemptAsync(long attemptId, Guid runId, string outcome)
    {
        try
        {
            using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var a = await db.MigrationRunAttempts.FirstAsync(x => x.Id == attemptId, CancellationToken.None);
            var failed = await db.MigrationRunTables.AsNoTracking().Where(t => t.RunId == runId && t.State == "failed").OrderBy(t => t.FinishedUtc).FirstOrDefaultAsync(CancellationToken.None);
            a.Outcome = outcome; a.EndedUtc = DateTime.UtcNow;
            if (outcome == "failed" && failed is not null) { a.FailedTable = failed.TableName; a.FailedBatch = failed.FailedBatch; a.ErrorKind = failed.ErrorKind; a.Error = failed.Error; }
            else if (outcome == "failed") a.Error = await db.MigrationRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.Error).FirstOrDefaultAsync(CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Could not close attempt {Id} of migration run {Run}.", attemptId, runId); }
    }

    /// <summary>Every 15 s: heartbeat (only while this attempt owns the run) and the Stop button. A lost lease or Stop cancels the running command at once.</summary>
    private async Task HeartbeatAsync(Guid runId, Guid lease, CancellationTokenSource stop, Action onFenced, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            try
            {
                using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var mine = await db.MigrationRuns.Where(r => r.Id == runId && r.LeaseId == lease).ExecuteUpdateAsync(u => u.SetProperty(r => r.HeartbeatUtc, DateTime.UtcNow), ct);
                if (mine == 0) { onFenced(); stop.Cancel(); return; }
                if (await db.MigrationRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.CancelRequested).FirstOrDefaultAsync(ct)) { stop.Cancel(); return; }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogWarning(ex, "Heartbeat of migration run {Id} failed.", runId); }
        }
    }
}
