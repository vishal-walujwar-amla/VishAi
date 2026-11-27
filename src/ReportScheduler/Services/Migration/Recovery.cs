using Hangfire;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Migration;

/// <summary>A table's checkpoint as the recovery view needs it.</summary>
public sealed record RecoveryTable(string Table, string State, int Batches, int? InFlightBatch, int? FailedBatch, string? ErrorKind, string? Error, DateTime? LastProgressUtc, DateTime? FinishedUtc);

/// <summary>What the person sees and may do. <see cref="Actions"/>: retry-failed, resume, stop, force, restart-table, view-error.</summary>
public sealed record RecoveryAssessment(string Status, string Message, IReadOnlyList<string> Actions, string? Table, int? Batch, string? ErrorKind, string? Advice, DateTime? LastProgressUtc, DateTime? HeartbeatUtc, string Checkpoint);

/// <summary>
/// Pure rules of "retry from the failed point" (unit-tested): heartbeat (the worker is alive) and progress (a batch was committed) are judged
/// separately, so a long batch is never treated as a failure, and a run whose worker vanished is offered to another attempt only once it is stale.
/// </summary>
public static class MigrationRecovery
{
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan StopGrace = TimeSpan.FromMinutes(2);

    public static RecoveryAssessment Assess(string state, DateTime? heartbeatUtc, DateTime? progressUtc, DateTime? startedUtc, bool cancelRequested, DateTime? cancelRequestedUtc, string? runError, IReadOnlyList<RecoveryTable> tables, DateTime now)
    {
        var done = tables.Count(t => t.State == "done");
        var focus = tables.Where(t => t.State == "failed").OrderBy(t => t.FinishedUtc).FirstOrDefault()
                    ?? tables.Where(t => t.State is "running" || t.InFlightBatch is not null).OrderBy(t => t.Table).FirstOrDefault()
                    ?? tables.Where(t => t.State is "pending" or "skipped" && t.Batches > 0).OrderBy(t => t.Table).FirstOrDefault();
        var batch = focus is null ? (int?)null : focus.FailedBatch ?? focus.InFlightBatch ?? focus.Batches + 1;
        var lastProgress = new[] { progressUtc }.Concat(tables.Select(t => t.LastProgressUtc)).Where(d => d is not null).Max();
        var checkpoint = $"{done} of {tables.Count} table(s) completed" + (focus is null ? "" : $"; {focus.Table}: {focus.Batches} batch(es) committed");
        string At() => focus is null ? "between tables" : $"{focus.Table}, batch {batch}";
        RecoveryAssessment R(string status, string msg, params string[] actions) =>
            new(status, msg, actions, focus?.Table, batch, focus?.ErrorKind, focus?.ErrorKind is { } k ? ErrorKinds.Advice(k) : null, lastProgress, heartbeatUtc, checkpoint);

        switch (state)
        {
            case "completed": return R("completed", "Migration completed.");
            case "queued": return R("queued", "Waiting for a background worker to pick the run up.");
            case "running":
            {
                if (heartbeatUtc is null || now - heartbeatUtc > MigrationJob.StaleAfter)
                    return R("interrupted", $"The worker stopped reporting (application restart or crash) at {At()}. Completed data is saved. Select Resume Remaining Migration to continue from the last checkpoint.", "resume");
                if (cancelRequested && cancelRequestedUtc is { } c && now - c > StopGrace)
                    return R("stopping", $"Stop was requested {Minutes(now - c)} ago but the worker has not stopped yet (it may be inside a long statement). Wait, or use Force take-over: the old worker is fenced off and cannot commit any more.", "force");
                var since = lastProgress ?? startedUtc;
                if (since is { } s && now - s > StuckAfter)
                    return R("stuck", $"No batch has been committed for {Minutes(now - s)} at {At()}, but the worker is alive (a long batch, blocking, or a slow server). This is not treated as a failure. Wait, or Stop and then Resume.", "stop");
                return R("running", $"Running at {At()}.", "stop");
            }
            case "failed":
                if (focus?.ErrorKind == ErrorKinds.PlanChanged)
                    return R("plan-changed", $"Migration paused at {At()}: the table's structure or mapping changed since rows were copied. Completed data is saved. Review the change, then Restart table (copied rows are matched, not duplicated).", "restart-table", "view-error");
                return focus is null
                    ? R("failed", $"Migration paused before any table could finish: {runError ?? "see the error"}. Completed data is saved. Resolve the issue and select Retry Failed Step to continue.", "retry-failed", "view-error")
                    : R("failed", $"Migration paused at {focus.Table}, batch {batch}. Completed data is saved. Resolve the issue and select Retry Failed Step to continue.", "retry-failed", "view-error");
            case "cancelled":
                return R("cancelled", $"Migration stopped at {At()}. Completed data is saved. Select Resume Remaining Migration to continue.", "resume");
            default:
                return R(state, "The run has not started yet.");
        }
    }

    private static string Minutes(TimeSpan t) => t.TotalMinutes < 1 ? "under a minute" : $"{(int)t.TotalMinutes} min";
}

public sealed record RevalidationIssue(string? Table, string Kind, string Text, bool Blocking);

/// <summary>Retry Failed Step, Resume Remaining Migration, Force take-over, Restart table and the re-check that guards them.</summary>
public sealed class MigrationRecoveryService
{
    private readonly AppDbContext _db; private readonly EndpointResolver _resolver; private readonly IBackgroundJobClient _jobs; private readonly MonitorAuditor _audit;
    public MigrationRecoveryService(AppDbContext db, EndpointResolver resolver, IBackgroundJobClient jobs, MonitorAuditor audit) { _db = db; _resolver = resolver; _jobs = jobs; _audit = audit; }

    private static RecoveryTable Rt(MigrationRunTable t) => new(t.TableName, t.State, t.Batches, t.InFlightBatch, t.FailedBatch, t.ErrorKind, t.Error, t.LastProgressUtc, t.FinishedUtc);

    public async Task<object?> InfoAsync(Guid id, CancellationToken ct)
    {
        var r = await _db.MigrationRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (r is null) return null;
        var tables = await _db.MigrationRunTables.AsNoTracking().Where(t => t.RunId == id).OrderBy(t => t.Id).ToListAsync(ct);
        var a = MigrationRecovery.Assess(r.State, r.HeartbeatUtc, r.ProgressUtc, r.StartedUtc, r.CancelRequested, r.CancelRequestedUtc, r.Error, tables.Select(Rt).ToList(), DateTime.UtcNow);
        var attempts = await _db.MigrationRunAttempts.AsNoTracking().Where(x => x.RunId == id).OrderBy(x => x.AttemptNo).ToListAsync(ct);
        return new
        {
            assessment = a,
            tables = tables.Select(t => new { table = t.TableName, t.State, t.Batches, t.InFlightBatch, t.FailedBatch, t.ErrorKind, advice = t.ErrorKind is null ? null : ErrorKinds.Advice(t.ErrorKind), t.Error, t.LastProgressUtc, t.RowsInserted, t.RowsUpdated, t.RowsSkipped, total = t.TotalRows }),
            attempts = attempts.Select(x => new { x.AttemptNo, x.Kind, x.StartedBy, x.StartedUtc, x.EndedUtc, x.Outcome, x.FailedTable, x.FailedBatch, x.ErrorKind, x.Error, x.Checkpoint }),
            run = new { r.State, r.Error, r.Attempt, r.HeartbeatUtc, r.ProgressUtc }
        };
    }

    /// <summary>
    /// Re-checks a stopped run before it continues: both servers reachable with this login, every planned table still buildable against today's
    /// schema, and every table with committed batches still written the same way (same job hash). Nothing is changed.
    /// </summary>
    public async Task<(bool Ok, List<RevalidationIssue> Issues)> RevalidateAsync(Guid id, CancellationToken ct)
    {
        var issues = new List<RevalidationIssue>();
        var r = await _db.MigrationRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new InvalidOperationException("Run not found.");
        var plan = MigrationPlan.FromJson(r.PlanJson)!;
        if (!r.DryRun && plan.Mode != ExecModes.Script && (r.ApprovedHash != plan.Hash() || r.ApprovedBy is null))
            issues.Add(new(null, "approval", "The approval no longer matches the plan. Run the preflight and approve again.", true));
        var src = await _resolver.ResolveAsync(plan.Source, ct); var dst = await _resolver.ResolveAsync(plan.Destination, ct);
        if (src is null || dst is null) { issues.Add(new(null, ErrorKinds.Connection, "A server of this plan is no longer registered.", true)); return (false, issues); }
        SchemaSnapshot s, d;
        try
        {
            await using var sc = await EndpointResolver.OpenAsync(src, ct); await using var dc = await EndpointResolver.OpenAsync(dst, ct);
            s = await SchemaSnapshot.ReadAsync(sc, false, ct); d = await SchemaSnapshot.ReadAsync(dc, false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            issues.Add(new(null, ErrorKinds.Of(ex), "Could not connect and read both databases: " + MonitorService.FriendlyError(ex), true));
            return (false, issues);
        }
        var byName = plan.Tables.ToDictionary(t => s.Find(t.Table)?.Full ?? t.Table, StringComparer.OrdinalIgnoreCase);
        var saved = await _db.MigrationRunTables.AsNoTracking().Where(t => t.RunId == id).ToDictionaryAsync(t => t.TableName, StringComparer.OrdinalIgnoreCase, ct);
        foreach (var (name, tp) in byName)
        {
            var b = JobBuilder.Build(tp, s, d, byName);
            if (b.Job is null) { issues.Add(new(tp.Table, ErrorKinds.Schema, b.Error ?? "The table cannot be migrated with today's structure.", true)); continue; }
            if (saved.TryGetValue(b.Job.Plan.Table, out var st) && st.State != "done" && st.Batches > 0 && st.JobHash is not null && st.JobHash != TableMover.JobHash(b.Job))
                issues.Add(new(b.Job.Plan.Table, ErrorKinds.PlanChanged, $"{b.Job.Plan.Table}: the columns, keys or mapping changed since {st.Batches} batch(es) were committed. Use Restart table for it (rows already there are matched, not duplicated).", true));
        }
        return (!issues.Any(i => i.Blocking), issues);
    }

    /// <summary>
    /// Continues the same run: completed tables and committed batches are kept, the failed or interrupted batch is reconciled and retried, the rest
    /// follows in dependency order. "resume" on a run whose worker vanished and "force" fence the old worker off first (new lease) so it can never
    /// write next to the new attempt.
    /// </summary>
    public async Task<ServiceResult> RetryAsync(Guid id, string kind, string? user, CancellationToken ct)
    {
        var r = await _db.MigrationRuns.FirstOrDefaultAsync(x => x.Id == id, ct); if (r is null) return new("Run not found.");
        var tables = await _db.MigrationRunTables.Where(t => t.RunId == id).ToListAsync(ct);
        var a = MigrationRecovery.Assess(r.State, r.HeartbeatUtc, r.ProgressUtc, r.StartedUtc, r.CancelRequested, r.CancelRequestedUtc, r.Error, tables.Select(Rt).ToList(), DateTime.UtcNow);
        if (!a.Actions.Contains(kind)) return new(a.Status switch
        {
            "running" or "stuck" => "The run is still going (its worker is alive). Stop it first, or wait.",
            "queued" => "The run is already waiting for a worker.",
            "completed" => "The run is already completed.",
            "plan-changed" => "A table's structure changed since rows were copied: use Restart table for it first.",
            _ => $"That action is not available now ({a.Status})."
        });
        var (ok, issues) = await RevalidateAsync(id, ct);
        if (!ok) return new("Not continued: " + string.Join(" ", issues.Where(i => i.Blocking).Select(i => i.Text)), new { issues });

        if (r.State == "running") { r.LeaseId = Guid.NewGuid(); r.HeartbeatUtc = null; }          // the old worker is fenced off from this moment
        foreach (var t in tables.Where(t => t.State is "failed" or "skipped" or "running")) { t.State = "pending"; t.Error = null; }
        r.State = "queued"; r.CancelRequested = false; r.CancelRequestedUtc = null; r.Error = null; r.FinishedUtc = null; r.PendingKind = kind; r.PendingBy = user;
        await _db.SaveChangesAsync(ct);
        r.JobId = _jobs.Enqueue<MigrationJob>(j => j.RunAsync(id, null, CancellationToken.None));
        await _db.SaveChangesAsync(ct);
        _db.MigrationRunLogs.Add(new MigrationRunLog { RunId = id, Level = "info", Message = $"{Label(kind)} requested by {user}: {a.Checkpoint}. Completed work is kept; the run continues from the last checkpoint." });
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, MigrationPlan.FromJson(r.PlanJson)?.Destination.Database, "MigrationRetry", null, true, 0, $"Run {id}: {Label(kind)} from {a.Checkpoint}");
        return new(null, new { ok = true, issues });
    }

    /// <summary>Starts one table again from its first batch (after its structure or mapping changed). Rows already on the destination are matched by key and not duplicated.</summary>
    public async Task<ServiceResult> RestartTableAsync(Guid id, string? table, string? user, CancellationToken ct)
    {
        var r = await _db.MigrationRuns.FirstOrDefaultAsync(x => x.Id == id, ct); if (r is null) return new("Run not found.");
        if (r.State is "queued" or "running") return new("Stop the run first.");
        var t = await _db.MigrationRunTables.FirstOrDefaultAsync(x => x.RunId == id && x.TableName == table, ct); if (t is null) return new("That table is not part of this run.");
        if (t.State == "done") return new("That table already finished.");
        var was = t.Batches;
        t.State = "pending"; t.Batches = 0; t.LastKeyJson = null; t.UpperBound = null; t.LowerBound = null; t.TotalRows = null; t.InFlightBatch = null; t.InFlightToJson = null;
        t.FailedBatch = null; t.ErrorKind = null; t.Error = null; t.JobHash = null; t.RowsRead = 0; t.RowsInserted = 0; t.RowsUpdated = 0; t.RowsSkipped = 0;
        if (r.State == "failed" && !await _db.MigrationRunTables.AnyAsync(x => x.RunId == id && x.Id != t.Id && x.State == "failed", ct)) r.State = "cancelled";   // nothing failed any more: offer Resume
        _db.MigrationRunLogs.Add(new MigrationRunLog { RunId = id, Level = "warn", TableName = t.TableName, Message = $"{t.TableName} restarted from its first batch by {user} (it had {was} committed batch(es)). Rows already on the destination are matched by key, not duplicated." });
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "MigrationRestartTable", null, true, 0, $"Run {id}: {t.TableName} restarted from the first batch");
        return new(null, new { ok = true });
    }

    private static string Label(string kind) => kind switch { "retry-failed" => "Retry Failed Step", "resume" => "Resume Remaining Migration", "force" => "Force take-over", _ => kind };
}
