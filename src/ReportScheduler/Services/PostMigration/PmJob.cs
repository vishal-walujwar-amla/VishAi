using System.Data;
using System.Diagnostics;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Operations;
using ReportScheduler.Services.ZnodeUpgrade;

namespace ReportScheduler.Services.PostMigration;

/// <summary>
/// Runs the scripts of a Post 10x Migration run one at a time, in order, each in the database it is meant for (target or source). A script runs
/// as one transaction unless it contains a statement SQL Server refuses inside one; then batch by batch, and continuing starts at the failed batch.
/// The first error stops the run (Failed) and waits for a person: continue (retry that script), skip it with a reason, or close the run.
/// </summary>
public sealed class PmJob
{
    private readonly AppDbContext _db; private readonly PmService _svc; private readonly IServiceScopeFactory _scopes; private readonly OperationTracker _tracker;
    private readonly MonitorAuditor _audit; private readonly ILogger<PmJob> _log;

    public PmJob(AppDbContext db, PmService svc, IServiceScopeFactory scopes, OperationTracker tracker, MonitorAuditor audit, ILogger<PmJob> log)
    { _db = db; _svc = svc; _scopes = scopes; _tracker = tracker; _audit = audit; _log = log; }

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("Post 10x Migration run {0}")]
    public async Task RunAsync(long runId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var claimed = await _db.PmRuns.Where(r => r.Id == runId && r.Status == "Queued")
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Running").SetProperty(r => r.StartedUtc, now).SetProperty(r => r.HeartbeatUtc, now).SetProperty(r => r.StopRequested, false), CancellationToken.None);
        var run = await _db.PmRuns.FirstOrDefaultAsync(r => r.Id == runId, CancellationToken.None);
        if (run is null) return;
        if (claimed == 0)
        {
            // Hangfire started the job again after the worker that ran it disappeared: never run a script twice on a guess, ask the user
            if (run.Status == "Running") await _svc.MarkInterruptedAsync(run, "The application restarted while the run was going", CancellationToken.None);
            return;
        }
        using var op = _tracker.Begin("postmig:" + runId, "post-migration", $"Post 10x Migration: {run.MenuName} on {run.TargetDb}", run.CreatedBy, "migration", link: $"/PostMigration/{run.MenuId}?run={runId}");
        using var beat = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var heartbeat = BackgroundAsync(runId, stop, beat.Token);
        var sw = Stopwatch.StartNew();
        string final;
        try { final = await ExecuteAsync(run, stop.Token, op, ct); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Post 10x Migration run {Id} stopped unexpectedly.", runId);
            _db.ChangeTracker.Clear();
            var r = await _db.PmRuns.FirstAsync(x => x.Id == runId, CancellationToken.None);
            await _svc.MarkInterruptedAsync(r, "The run stopped unexpectedly (" + ZupText.Sanitize(ex.Message, 300) + ")", CancellationToken.None);
            final = "Failed";
        }
        finally
        {
            beat.Cancel();
            try { await heartbeat; } catch (OperationCanceledException) { }
            await _db.PmRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u.SetProperty(r => r.ExecMs, r => r.ExecMs + sw.ElapsedMilliseconds), CancellationToken.None);
        }
        if (final == "Failed") op.Fail("A script failed: the run waits for a decision.");
        await _audit.WriteAsync(run.CreatedBy, null, run.TargetDb, "PostMigration" + final, null, final == "Completed", (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds), $"Post 10x Migration run #{runId} ({run.MenuName}) {final.ToLowerInvariant()}");
    }

    private async Task<string> ExecuteAsync(PmRun run, CancellationToken stop, OperationTracker.OpScope op, CancellationToken ct)
    {
        var steps = await _db.PmRunSteps.Where(s => s.RunId == run.Id).OrderBy(s => s.Seq).ToListAsync(CancellationToken.None);
        await LogAsync(run.Id, null, "info", "Started.");
        foreach (var step in steps)
        {
            if (step.Status is "Completed" or "Skipped") continue;
            op.Report(step: step.Seq, total: steps.Count, message: $"Script {step.Seq} of {steps.Count}: {step.FileName}");
            var ok = await RunStepAsync(run, step, stop, ct);
            if (!ok) return await FinishAsync(run, step.FailureKind == "stopped" ? "Stopped" : "Failed", step.Error);
        }
        return await FinishAsync(run, "Completed", null);
    }

    private async Task<string> FinishAsync(PmRun run, string status, string? error)
    {
        run.Status = status; run.FinishedUtc = DateTime.UtcNow; run.Error = error is null ? null : ZupText.Clip(error, 1990); run.StopRequested = false;
        _db.PmRunLogs.Add(new PmRunLog { RunId = run.Id, Level = status == "Completed" ? "info" : status == "Stopped" ? "warn" : "error",
            Message = status switch { "Completed" => "Completed: every chosen script ran or was skipped.", "Stopped" => "Stopped. Continue the run to carry on from the stopped script.", _ => "Stopped on an error: continue (retry the script), skip it with a reason, or close the run." } });
        await _db.SaveChangesAsync(CancellationToken.None);
        return status;
    }

    private async Task<bool> RunStepAsync(PmRun run, PmRunStep step, CancellationToken stop, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        step.Status = "Running"; step.Attempts++; step.StartedUtc = DateTime.UtcNow; step.FinishedUtc = null; step.Error = null; step.FailureKind = null; step.ErrorBatch = null; step.ErrorLine = null;
        await _db.SaveChangesAsync(CancellationToken.None);
        var onSource = step.RunsOn == "Source";
        var dbName = onSource ? run.SourceDb : run.TargetDb;
        if (onSource && run.SourceRef is null) return await FailAsync(run, step, sw, "check", "This script runs on the source database, but the run has no source.", null, null);
        var a = PmLogic.Analyze(PmLogic.Substitute(step.Content, run.TargetDb, run.SourceDb));
        if (a.Blocked) return await FailAsync(run, step, sw, "check", "The script cannot run: " + string.Join(" ", a.Problems.Where(p => p.Blocking).Select(p => p.Text)), null, null);
        if (a.UseTargets.FirstOrDefault(u => !u.Equals(dbName, StringComparison.OrdinalIgnoreCase)) is { } other)
            return await FailAsync(run, step, sw, "check", $"The script switches to database {other} with USE: only {dbName} is allowed. Nothing was run.", null, null);
        var blockers = ZupAtomic.Blockers(a);
        var atomic = blockers.Count == 0;
        step.Atomic = atomic; step.BatchesTotal = a.ExecutableBatches;
        if (atomic) step.StartBatch = 1;
        step.BatchesDone = a.Batches.Count(b => !b.Empty && b.Index < step.StartBatch);

        // Guardrails, checked for every script as it starts: lock switch, Allow changes, the application database, and forbidden commands in the script.
        try { await _svc.GuardAsync(onSource ? run.SourceRef : run.TargetRef, dbName, PmLogic.Substitute(step.Content, run.TargetDb, run.SourceDb), null, run.CreatedBy, $"run {run.Id} step {step.Seq}", CancellationToken.None); }
        catch (ZupException ex) { return await FailAsync(run, step, sw, "check", "Guardrails refused this script before it ran: " + ex.Message, null, null); }

        SqlConnection c;
        try
        {
            c = onSource ? await _svc.OpenAsync(run.SourceRef, run.SourceDb, ct) : await _svc.OpenAsync(run.TargetRef, run.TargetDb, ct);
            var fp = await ZupExecutor.FingerprintAsync(c, ct);
            if (fp != (onSource ? run.SourceFingerprint : run.TargetFingerprint))
            {
                await c.DisposeAsync();
                return await FailAsync(run, step, sw, "check", $"The {(onSource ? "source" : "target")} connection now reaches a different database than when this run was created. Nothing was run.", null, null);
            }
        }
        catch (Exception ex) when (ex is SqlException or ZupException or InvalidOperationException)
        {
            return await FailAsync(run, step, sw, "check", $"Could not connect to the {(onSource ? "source" : "target")} database: {ZupText.Sanitize(ex is SqlException se ? MonitorService.FriendlyError(se) : ex.Message, 600)}", null, null);
        }
        await using var conn = c;
        var messages = new List<string>();
        c.InfoMessage += (_, e) => { foreach (SqlError er in e.Errors) if (messages.Count < 200) messages.Add(ZupText.Sanitize(er.Message, 1000)); };
        await LogAsync(run.Id, step.Id, "info", $"Step {step.Seq}: {step.FileName} on {(onSource ? "source" : "target")} database {dbName}" + (atomic
            ? ", as one transaction (all or nothing)."
            : $", batch by batch from batch {step.StartBatch} (no protecting transaction: {string.Join("; ", blockers)})."));
        if (atomic) await using (var begin = new SqlCommand("BEGIN TRANSACTION", c) { CommandTimeout = 30 }) await begin.ExecuteNonQueryAsync(ct);
        var noexec = false;
        foreach (var b in a.Batches.Where(x => !x.Empty && x.Index >= step.StartBatch))
        {
            using var batchCt = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
            try
            {
                stop.ThrowIfCancellationRequested();
                for (var rep = 0; rep < b.Repeat; rep++)
                {
                    await using var cmd = new SqlCommand(b.Text, c) { CommandTimeout = _svc.BatchTimeoutSeconds };
                    var n = await cmd.ExecuteNonQueryAsync(batchCt.Token);
                    if (n > 0) step.RowsAffected += n;
                }
            }
            catch (Exception ex) when (stop.IsCancellationRequested && !ct.IsCancellationRequested && ex is SqlException or OperationCanceledException or InvalidOperationException or IOException)
            {
                await FlushAsync(run.Id, step.Id, messages);
                await TryRollbackAsync(c);
                if (!atomic) step.StartBatch = b.Index;
                return await FailAsync(run, step, sw, "stopped", $"Stopped during batch {b.Index} (line {b.StartLine}): the batch was cancelled on the server. " + (atomic
                    ? "Everything this script changed was rolled back."
                    : $"Batches before {b.Index} stay applied; continuing starts at batch {b.Index}."), b.Index, b.StartLine);
            }
            catch (SqlException ex) when (c.State == ConnectionState.Open && ex.Class < 20)
            {
                await FlushAsync(run.Id, step.Id, messages);
                await TryRollbackAsync(c);
                if (!atomic) step.StartBatch = b.Index;
                var line = ex.LineNumber > 0 ? b.StartLine + ex.LineNumber - 1 : b.StartLine;
                var text = string.Join(" ", ex.Errors.Cast<SqlError>().Select(e => $"Msg {e.Number}, Level {e.Class}, Line {(e.LineNumber > 0 ? b.StartLine + e.LineNumber - 1 : b.StartLine)}: {e.Message}"));
                if (ex.Number == -2) text = $"The batch did not finish within {_svc.BatchTimeoutSeconds} s and was cancelled. " + text;
                text += atomic ? " Everything this script changed was rolled back." : $" Batches before {b.Index} stay applied; continuing starts at batch {b.Index}.";
                return await FailAsync(run, step, sw, "sql", ZupText.Sanitize(text), b.Index, line);
            }
            catch (Exception ex) when (ex is SqlException or IOException or InvalidOperationException || (ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                await FlushAsync(run.Id, step.Id, messages);
                await TryRollbackAsync(c);
                if (!atomic) step.StartBatch = b.Index;
                var why = ex is OperationCanceledException ? "The application stopped while this batch was running" : "The connection was lost while this batch was running";
                return await FailAsync(run, step, sw, "interrupted", $"{why}: {(atomic ? "the script's transaction was never committed, so SQL Server rolls it back" : "the outcome of this batch is unknown")}. {ZupText.Sanitize(ex.Message, 400)}", b.Index, b.StartLine);
            }
            await FlushAsync(run.Id, step.Id, messages);
            // still in the chosen database? A script that switched on SET NOEXEC (its own "already done" guard) returns no row: it only compiles from then on.
            var state = await StateAsync(c);
            if (state is null) { if (!noexec) await LogAsync(run.Id, step.Id, "info", $"After batch {b.Index} the script switched on SET NOEXEC: the remaining batches are only compiled."); noexec = true; }
            else
            {
                if (!string.Equals(state.Value.Db, dbName, StringComparison.OrdinalIgnoreCase))
                {
                    await TryRollbackAsync(c);
                    return await FailAsync(run, step, sw, "sql", $"After batch {b.Index} the session is in database {state.Value.Db}, not {dbName}. Stopped so nothing runs elsewhere." + (atomic ? " The script was rolled back." : ""), b.Index, b.StartLine);
                }
                if (atomic && state.Value.Tran == 0)
                    return await FailAsync(run, step, sw, "sql", $"Batch {b.Index} ended the script's transaction itself (COMMIT or ROLLBACK inside the script), so the script is no longer all-or-nothing. Remove that statement and run it again.", b.Index, b.StartLine);
            }
            step.BatchesDone++;
            if (!atomic) { step.StartBatch = b.Index + 1; await _db.SaveChangesAsync(CancellationToken.None); }
        }
        if (noexec) await using (var off = new SqlCommand("SET NOEXEC OFF", c) { CommandTimeout = 30 }) await off.ExecuteNonQueryAsync(ct);
        var tran = await TranCountAsync(c);
        if (atomic)
            await using (var commit = new SqlCommand("WHILE @@TRANCOUNT > 0 COMMIT TRANSACTION", c) { CommandTimeout = 120 }) await commit.ExecuteNonQueryAsync(ct);
        else if (tran > 0)
        {
            await TryRollbackAsync(c);
            return await FailAsync(run, step, sw, "sql", "The script ended with a transaction still open; it was rolled back. Add the missing COMMIT.", null, null);
        }
        step.Status = "Completed"; step.FinishedUtc = DateTime.UtcNow; step.StartBatch = 1; step.TotalMs += sw.ElapsedMilliseconds;
        _db.PmRunLogs.Add(new PmRunLog { RunId = run.Id, StepId = step.Id, Message = $"Step {step.Seq} ({step.FileName}) completed in {PmLogic.Exact(sw.ElapsedMilliseconds)}: {step.BatchesDone} batch(es), {step.RowsAffected} row(s) affected." });
        await _db.SaveChangesAsync(CancellationToken.None);
        return true;
    }

    private async Task<bool> FailAsync(PmRun run, PmRunStep step, Stopwatch sw, string kind, string error, int? batch, int? line)
    {
        step.Status = "Failed"; step.FailureKind = kind; step.Error = ZupText.Clip(error, 1990); step.ErrorBatch = batch; step.ErrorLine = line;
        step.FinishedUtc = DateTime.UtcNow; step.TotalMs += sw.ElapsedMilliseconds;
        if (step.Atomic) step.BatchesDone = 0;
        _db.PmRunLogs.Add(new PmRunLog { RunId = run.Id, StepId = step.Id, Level = kind == "stopped" ? "warn" : "error", Message = $"Step {step.Seq} ({step.FileName}): {ZupText.Clip(error, 1900)}" });
        await _db.SaveChangesAsync(CancellationToken.None);
        return false;
    }

    private async Task FlushAsync(long runId, long stepId, List<string> messages)
    {
        if (messages.Count == 0) return;
        foreach (var m in messages) _db.PmRunLogs.Add(new PmRunLog { RunId = runId, StepId = stepId, Level = "print", Message = ZupText.Clip(m, 1990) });
        messages.Clear();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task LogAsync(long runId, long? stepId, string level, string message)
    {
        _db.PmRunLogs.Add(new PmRunLog { RunId = runId, StepId = stepId, Level = level, Message = ZupText.Clip(message, 1990) });
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static async Task<(string Db, int Tran)?> StateAsync(SqlConnection c)
    {
        await using var cmd = new SqlCommand("SELECT DB_NAME(), @@TRANCOUNT", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? (r.GetString(0), r.GetInt32(1)) : null;
    }

    private static async Task<int> TranCountAsync(SqlConnection c)
    {
        await using var cmd = new SqlCommand("SELECT @@TRANCOUNT", c) { CommandTimeout = 30 };
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task TryRollbackAsync(SqlConnection c)
    {
        try
        {
            if (c.State != ConnectionState.Open) return;
            await using var cmd = new SqlCommand("SET NOEXEC OFF; IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION", c) { CommandTimeout = 120 };
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception) { /* closing the unpooled connection ends the session, which rolls back whatever is still open */ }
    }

    /// <summary>Every 2 s: is a stop requested? Every 15 s: the heartbeat that tells the sweep this run is alive.</summary>
    private async Task BackgroundAsync(long runId, CancellationTokenSource stop, CancellationToken ct)
    {
        var lastBeat = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                if (!stop.IsCancellationRequested && await db.PmRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.StopRequested).FirstOrDefaultAsync(ct)) stop.Cancel();
                if (DateTime.UtcNow - lastBeat >= TimeSpan.FromSeconds(15))
                {
                    await db.PmRuns.Where(r => r.Id == runId && r.Status == "Running").ExecuteUpdateAsync(u => u.SetProperty(r => r.HeartbeatUtc, DateTime.UtcNow), ct);
                    lastBeat = DateTime.UtcNow;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogWarning(ex, "Background check of Post 10x Migration run {Id} failed.", runId); }
        }
    }
}
