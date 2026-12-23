using System.Data;
using System.Diagnostics;
using System.Net;
using System.Text;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Operations;
using ReportScheduler.Services.PostMigration;
using ReportScheduler.Services.ZnodeUpgrade;

namespace ReportScheduler.Services.ScriptJobs;

/// <summary>
/// Hangfire entry points of scheduled script jobs. <see cref="FireAsync"/> is the recurring job (one per scheduled job): it checks the approval
/// and queues a run. <see cref="RunAsync"/> executes a run: the steps one after another, each on its own connection to its own instance and
/// database, as one transaction unless the script holds a statement SQL Server refuses inside one. A failing step is retried as configured,
/// then either stops the job or lets it continue. Nothing runs twice on a guess: a run found Running after a crash is marked interrupted.
/// </summary>
public sealed class SjRunner
{
    private readonly AppDbContext _db; private readonly SjService _svc; private readonly IServiceScopeFactory _scopes; private readonly OperationTracker _tracker;
    private readonly MonitorAuditor _audit; private readonly ILogger<SjRunner> _log;

    public SjRunner(AppDbContext db, SjService svc, IServiceScopeFactory scopes, OperationTracker tracker, MonitorAuditor audit, ILogger<SjRunner> log)
    { _db = db; _svc = svc; _scopes = scopes; _tracker = tracker; _audit = audit; _log = log; }

    // ================================================================== schedule

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [DisableConcurrentExecution(120)]
    [JobDisplayName("Script job schedule {0}")]
    public async Task FireAsync(int jobId, CancellationToken ct)
    {
        var job = await _db.SjJobs.FirstOrDefaultAsync(j => j.Id == jobId, CancellationToken.None);
        if (job is null || job.IsArchived || !job.Enabled || string.IsNullOrWhiteSpace(job.Cron)) { if (job is not null) _svc.Sync(job); return; }
        var steps = await _db.SjSteps.AsNoTracking().Where(s => s.JobId == jobId).OrderBy(s => s.Seq).ToListAsync(CancellationToken.None);
        var hash = SjService.JobHash(job, steps);
        if (job.ApprovedHash != hash) { await _svc.RecordSkippedAsync(job, "the job changed after it was approved; approve it again.", CancellationToken.None); return; }
        await _svc.SweepAsync(CancellationToken.None);
        if (await _db.SjRuns.AnyAsync(r => r.JobId == jobId && (r.Status == "Queued" || r.Status == "Running"), CancellationToken.None))
        { await _svc.RecordSkippedAsync(job, "the previous run is still queued or running.", CancellationToken.None); return; }
        try { await _svc.CreateRunAsync(job, steps, "Schedule", "schedule", 1, null, CancellationToken.None); }
        catch (ZupException ex) { await _svc.RecordSkippedAsync(job, ex.Message, CancellationToken.None); }
    }

    // ================================================================== run

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("Script job run {0}")]
    public async Task RunAsync(long runId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var claimed = await _db.SjRuns.Where(r => r.Id == runId && r.Status == "Queued")
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Running").SetProperty(r => r.StartedUtc, now).SetProperty(r => r.HeartbeatUtc, now), CancellationToken.None);
        var run = await _db.SjRuns.FirstOrDefaultAsync(r => r.Id == runId, CancellationToken.None);
        if (run is null) return;
        if (claimed == 0)
        {
            // Hangfire started the job again after its worker disappeared: never run scripts twice on a guess
            if (run.Status == "Running") await _svc.MarkInterruptedAsync(run, "The application restarted while the run was going", CancellationToken.None);
            return;
        }
        using var op = _tracker.Begin("sjob:" + runId, "script-job", $"Script job: {run.JobName}", run.CreatedBy, "migration", link: $"/Migration/Jobs/Run/{runId}");
        using var beat = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var background = BackgroundAsync(runId, stop, beat.Token);
        var sw = Stopwatch.StartNew();
        string final;
        try { final = await ExecuteAsync(run, stop, op, ct); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Script job run {Id} stopped unexpectedly.", runId);
            _db.ChangeTracker.Clear();
            var r = await _db.SjRuns.FirstAsync(x => x.Id == runId, CancellationToken.None);
            await _svc.MarkInterruptedAsync(r, "The run stopped unexpectedly (" + ZupText.Sanitize(ex.Message, 300) + ")", CancellationToken.None);
            final = "Failed";
        }
        finally
        {
            beat.Cancel();
            try { await background; } catch (OperationCanceledException) { }
            await _db.SjRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u.SetProperty(r => r.ExecMs, r => r.ExecMs + sw.ElapsedMilliseconds), CancellationToken.None);
        }
        if (final is "Failed" or "CompletedWithErrors") op.Fail(final == "Failed" ? "A step failed." : "Some steps failed; the job continued.");
        await _audit.WriteAsync(run.CreatedBy, null, null, "ScriptJob" + final, null, final == "Succeeded", (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds),
            $"Script job \"{run.JobName}\" run #{runId} ({run.Trigger.ToLowerInvariant()}) {final}");
        await NotifyAsync(runId, final);
    }

    private async Task<string> ExecuteAsync(SjRun run, CancellationTokenSource stop, OperationTracker.OpScope op, CancellationToken ct)
    {
        var steps = await _db.SjRunSteps.Where(s => s.RunId == run.Id).OrderBy(s => s.Seq).ToListAsync(CancellationToken.None);
        await LogAsync(run.Id, null, "info", $"Started: {steps.Count(s => s.Status == "Pending")} step(s) to run.");
        var halted = false;
        foreach (var step in steps)
        {
            if (step.Status != "Pending") continue;
            if (halted || stop.IsCancellationRequested)
            {
                step.Status = "Cancelled"; step.Note = stop.IsCancellationRequested ? "Not run: the run was stopped." : "Not run: an earlier step failed and stops the job.";
                await _db.SaveChangesAsync(CancellationToken.None);
                continue;
            }
            op.Report(step: step.Seq, total: steps.Count, message: $"Step {step.Seq} of {steps.Count}: {step.Name} on {step.TargetInstance}/{step.TargetDb}");
            await RunStepWithRetriesAsync(run, step, stop.Token, ct);
            if (step.Status == "Cancelled") halted = true;   // stopped by the user
            else if (step.Status == "Failed" && step.OnFailure == "stop") halted = true;
            else if (step.Status == "Failed") await LogAsync(run.Id, step.Id, "warn", $"Step {step.Seq} failed; the job continues (the step is set to continue on failure).");
        }
        var final = SjLogic.Outcome(steps.Select(s => (s.Status, s.OnFailure)), stop.IsCancellationRequested || steps.Any(s => s.Status == "Cancelled" && s.Note == "Stopped by the user."));
        run.Status = final; run.FinishedUtc = DateTime.UtcNow; run.StopRequested = false;
        run.Error = final is "Succeeded" ? null : ZupText.Clip(steps.FirstOrDefault(s => s.Status == "Failed")?.Error ?? (final == "Stopped" ? "Stopped by a user." : null), 1990);
        _db.SjRunLogs.Add(new SjRunLog { RunId = run.Id, Level = final == "Succeeded" ? "info" : final == "Stopped" ? "warn" : "error", Message = final switch
        {
            "Succeeded" => "Finished: every step succeeded.",
            "CompletedWithErrors" => "Finished with errors: some steps failed but were set to continue.",
            "Stopped" => "Stopped. Retry the run to carry on from the stopped step.",
            _ => "Stopped on a failed step. Fix the cause, then Retry from the failed step."
        } });
        await _db.SaveChangesAsync(CancellationToken.None);
        return final;
    }

    private async Task RunStepWithRetriesAsync(SjRun run, SjRunStep step, CancellationToken stop, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        step.Status = "Running"; step.StartedUtc = DateTime.UtcNow; step.Error = null; step.ErrorBatch = null; step.ErrorLine = null;
        await _db.SaveChangesAsync(CancellationToken.None);
        var noTransaction = false; var failures = 0;
        while (true)
        {
            step.Attempts++;
            var (kind, error, batch, line) = await RunAttemptAsync(run, step, noTransaction, stop, ct);
            if (kind == "dtc")
            {
                // The wrapped attempt was rolled back completely (nothing committed), so running it again without the wrapper is safe.
                noTransaction = true;
                await LogAsync(run.Id, step.Id, "warn", $"Step {step.Seq} ({step.Name}) needs a distributed transaction (it writes through a linked server; Azure SQL Database cannot join one): " +
                    $"the attempt was rolled back and the step now runs again batch by batch without a wrapping transaction, like SSMS. Turn off \"One transaction\" on this step to skip this. ({ZupText.Clip(error, 600)})");
                continue;
            }
            if (kind is null)
            {
                step.Status = "Succeeded"; step.FinishedUtc = DateTime.UtcNow; step.DurationMs = total.ElapsedMilliseconds;
                await LogAsync(run.Id, step.Id, "info", $"Step {step.Seq} ({step.Name}) succeeded in {SjLogic.Exact(total.ElapsedMilliseconds)}: {step.BatchesDone} batch(es), {step.RowsAffected} row(s) affected.");
                return;
            }
            step.Error = ZupText.Clip(error, 1990); step.ErrorBatch = batch; step.ErrorLine = line;
            if (kind == "stopped")
            {
                step.Status = "Cancelled"; step.Note = "Stopped by the user."; step.FinishedUtc = DateTime.UtcNow; step.DurationMs = total.ElapsedMilliseconds;
                await LogAsync(run.Id, step.Id, "warn", $"Step {step.Seq} ({step.Name}): {error}");
                return;
            }
            await LogAsync(run.Id, step.Id, "error", $"Step {step.Seq} ({step.Name}), attempt {step.Attempts}: {ZupText.Clip(error, 1800)}");
            failures++;
            if (!SjLogic.Retryable(kind) || failures > step.RetryCount || ct.IsCancellationRequested)
            {
                step.Status = "Failed"; step.FinishedUtc = DateTime.UtcNow; step.DurationMs = total.ElapsedMilliseconds;
                await _db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            await LogAsync(run.Id, step.Id, "warn", $"Retrying step {step.Seq} in {step.RetryDelaySeconds} s (retry {failures} of {step.RetryCount}).");
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop, ct);
            try { await Task.Delay(TimeSpan.FromSeconds(step.RetryDelaySeconds), wait.Token); }
            catch (OperationCanceledException)
            {
                step.Status = stop.IsCancellationRequested ? "Cancelled" : "Failed"; step.Note = stop.IsCancellationRequested ? "Stopped by the user." : null;
                step.FinishedUtc = DateTime.UtcNow; step.DurationMs = total.ElapsedMilliseconds;
                await _db.SaveChangesAsync(CancellationToken.None);
                return;
            }
        }
    }

    /// <summary>
    /// One attempt of a step: null kind = success; else sql | check | stopped | interrupted | dtc (a wrapped attempt that needed a distributed
    /// transaction; it was rolled back) with the error and where it happened.
    /// </summary>
    private async Task<(string? Kind, string Error, int? Batch, int? Line)> RunAttemptAsync(SjRun run, SjRunStep step, bool noTransaction, CancellationToken stop, CancellationToken ct)
    {
        step.BatchesDone = 0; step.RowsAffected = 0;
        if (SjLogic.CheckScript(step.Seq, step.Script, step.TargetDb).FirstOrDefault(i => i.Blocking) is { } refused) return ("check", "The script cannot run: " + refused.Text + " Nothing was run.", null, null);
        if (await _svc.GateAsync(step.TargetRef, CancellationToken.None, step.TargetDb, step.Script, "script job", audited: true) is { } gate) return ("check", "Guardrails: " + gate + " Nothing was run.", null, null);
        var a = PmLogic.Analyze(step.Script);
        var blockers = ZupAtomic.Blockers(a);

        SqlConnection c;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, ct);
            c = await _svc.OpenAsync(step.TargetRef, step.TargetDb, linked.Token);
            var d = await SjService.DescribeAsync(c, linked.Token);
            step.Server = ZupText.Clip(d.Server, 250); step.Platform = d.Platform;
            await _db.SjSteps.Where(s => s.Id == step.StepId).ExecuteUpdateAsync(u => u.SetProperty(s => s.Platform, d.Platform), CancellationToken.None);
        }
        catch (Exception) when (stop.IsCancellationRequested) { return ("stopped", "Stopped before the step connected. Nothing was run.", null, null); }
        catch (Exception ex) when (ex is SqlException or ZupException or InvalidOperationException or OperationCanceledException)
        {
            return ("interrupted", $"Could not connect to {step.TargetInstance} / {step.TargetDb}: {ZupText.Sanitize(ex is SqlException se ? MonitorService.FriendlyError(se) : ex.Message, 600)}", null, null);
        }
        await using var conn = c;
        var messages = new List<string>();
        c.InfoMessage += (_, e) => { foreach (SqlError er in e.Errors) if (messages.Count < 200) messages.Add(ZupText.Sanitize(er.Message, 1000)); };
        // A write through a linked server inside a local transaction becomes a distributed transaction (MSDTC); Azure SQL Database cannot join one.
        var linkedRefs = SjLogic.LinkedServerRefs(step.Script, await LinkedServersAsync(c));
        string? noTranWhy = noTransaction ? "a wrapped attempt needed a distributed transaction"
            : !step.UseTransaction ? "\"One transaction\" is off for this step"
            : linkedRefs.Count > 0 ? $"it uses linked server {string.Join(", ", linkedRefs)}"
            : blockers.Count > 0 ? string.Join("; ", blockers) : null;
        var atomic = noTranWhy is null;
        step.Atomic = atomic; step.BatchesTotal = a.ExecutableBatches;
        await LogAsync(run.Id, step.Id, "info", $"Step {step.Seq}: {step.Name} on {step.TargetInstance} ({step.Server}, {PlatformText(step.Platform)}) / {step.TargetDb}" + (step.Attempts > 1 ? $", attempt {step.Attempts}" : "") + (atomic
            ? ", as one transaction (all or nothing)." : $", batch by batch without a wrapping transaction ({noTranWhy})."));
        if (atomic) await using (var begin = new SqlCommand("BEGIN TRANSACTION", c) { CommandTimeout = 30 }) await begin.ExecuteNonQueryAsync(ct);
        var noexec = false;
        foreach (var b in a.Batches.Where(x => !x.Empty))
        {
            using var batchCt = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
            try
            {
                stop.ThrowIfCancellationRequested();
                for (var rep = 0; rep < b.Repeat; rep++)
                {
                    await using var cmd = new SqlCommand(b.Text, c) { CommandTimeout = step.TimeoutSeconds };
                    var n = await cmd.ExecuteNonQueryAsync(batchCt.Token);
                    if (n > 0) step.RowsAffected += n;
                }
            }
            catch (Exception ex) when (stop.IsCancellationRequested && !ct.IsCancellationRequested && ex is SqlException or OperationCanceledException or InvalidOperationException or IOException)
            {
                await FlushAsync(run.Id, step.Id, messages);
                await TryRollbackAsync(c);
                return ("stopped", $"Stopped during batch {b.Index} (line {b.StartLine}): the batch was cancelled on the server. " + (atomic ? "Everything this step changed was rolled back." : $"Batches before {b.Index} stay applied."), b.Index, b.StartLine);
            }
            catch (SqlException ex) when (c.State == ConnectionState.Open && ex.Class < 20)
            {
                await FlushAsync(run.Id, step.Id, messages);
                await TryRollbackAsync(c);
                var line = ex.LineNumber > 0 ? b.StartLine + ex.LineNumber - 1 : b.StartLine;
                var text = string.Join(" ", ex.Errors.Cast<SqlError>().Select(e => $"Msg {e.Number}, Level {e.Class}, Line {(e.LineNumber > 0 ? b.StartLine + e.LineNumber - 1 : b.StartLine)}: {e.Message}"));
                if (ex.Number == -2) text = $"The batch did not finish within {step.TimeoutSeconds} s and was cancelled. " + text;
                if (atomic && SjLogic.IsDistributedTransactionError(ex.Errors.Cast<SqlError>().Select(e => e.Number))) return ("dtc", ZupText.Sanitize(text), b.Index, line);
                text += atomic ? " Everything this step changed was rolled back." : $" Batches before {b.Index} stay applied.";
                return ("sql", ZupText.Sanitize(text), b.Index, line);
            }
            catch (Exception ex) when (ex is SqlException or IOException or InvalidOperationException || (ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                await FlushAsync(run.Id, step.Id, messages);
                await TryRollbackAsync(c);
                var why = ex is OperationCanceledException ? "The application stopped while this batch was running" : "The connection was lost while this batch was running";
                return ("interrupted", $"{why}: {(atomic ? "the step's transaction was never committed, so SQL Server rolls it back" : "the outcome of this batch is unknown")}. {ZupText.Sanitize(ex.Message, 400)}", b.Index, b.StartLine);
            }
            await FlushAsync(run.Id, step.Id, messages);
            var state = await StateAsync(c);
            if (state is null) noexec = true;   // SET NOEXEC ON (an "already done" guard): the rest only compiles
            else
            {
                if (!string.Equals(state.Value.Db, step.TargetDb, StringComparison.OrdinalIgnoreCase))
                {
                    await TryRollbackAsync(c);
                    return ("check", $"After batch {b.Index} the session is in database {state.Value.Db}, not {step.TargetDb}. Stopped so nothing runs elsewhere." + (atomic ? " The step was rolled back." : ""), b.Index, b.StartLine);
                }
                if (atomic && state.Value.Tran == 0)
                    return ("check", $"Batch {b.Index} ended the step's transaction itself (COMMIT or ROLLBACK inside the script), so the step is no longer all-or-nothing. Remove that statement.", b.Index, b.StartLine);
            }
            step.BatchesDone++;
        }
        if (noexec) await using (var off = new SqlCommand("SET NOEXEC OFF", c) { CommandTimeout = 30 }) await off.ExecuteNonQueryAsync(ct);
        if (atomic)
            await using (var commit = new SqlCommand("WHILE @@TRANCOUNT > 0 COMMIT TRANSACTION", c) { CommandTimeout = 120 }) await commit.ExecuteNonQueryAsync(ct);
        else if (await TranCountAsync(c) > 0)
        {
            await TryRollbackAsync(c);
            return ("sql", "The script ended with a transaction still open; it was rolled back. Add the missing COMMIT.", null, null);
        }
        return (null, "", null, null);
    }

    internal static string PlatformText(string? p) => p switch { "AzureSqlDatabase" => "Azure SQL Database", "ManagedInstance" => "Managed Instance", "SqlServer" => "SQL Server", _ => "unknown platform" };

    // ================================================================== notification

    private async Task NotifyAsync(long runId, string final)
    {
        try
        {
            var run = await _db.SjRuns.AsNoTracking().FirstAsync(r => r.Id == runId);
            var job = await _db.SjJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == run.JobId);
            if (job is null || job.NotifyOn == "never" || (job.NotifyOn == "failure" && final == "Succeeded")) return;
            var (to, _) = SjLogic.ParseEmails(job.NotifyEmails);
            if (to.Count == 0) return;
            var steps = await _db.SjRunSteps.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync();
            var sb = new StringBuilder();
            string H(string? s) => WebUtility.HtmlEncode(s ?? "");
            sb.Append($"<h3 style=\"font-family:Segoe UI,Arial\">Script job \"{H(job.Name)}\": {H(final)}</h3>");
            sb.Append($"<p style=\"font-family:Segoe UI,Arial\">Run #{run.Id} ({H(run.Trigger)}), started {run.StartedUtc:yyyy-MM-dd HH:mm} UTC, ran {H(SjLogic.Exact(run.ExecMs))}.</p>");
            sb.Append("<table cellpadding=\"6\" style=\"border-collapse:collapse;font-family:Segoe UI,Arial;font-size:13px\" border=\"1\"><tr><th>#</th><th>Step</th><th>Instance / database</th><th>Status</th><th>Time</th><th>Error</th></tr>");
            foreach (var s in steps)
                sb.Append($"<tr><td>{s.Seq}</td><td>{H(s.Name)}</td><td>{H(s.TargetInstance)} / {H(s.TargetDb)}</td><td>{H(s.Status)}</td><td>{H(s.DurationMs > 0 ? SjLogic.Exact(s.DurationMs) : "")}</td><td>{H(ZupText.Clip(s.Error ?? s.Note, 600))}</td></tr>");
            sb.Append("</table>");
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<EmailSender>().SendAsync(to, Array.Empty<string>(), $"[VishAi] Script job {job.Name}: {final}", sb.ToString(), Array.Empty<EmailAttachment>(), CancellationToken.None);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Script job run {Id}: the e-mail could not be sent.", runId); }
    }

    // ================================================================== helpers

    private async Task FlushAsync(long runId, long stepId, List<string> messages)
    {
        if (messages.Count == 0) return;
        foreach (var m in messages) _db.SjRunLogs.Add(new SjRunLog { RunId = runId, StepId = stepId, Level = "print", Message = ZupText.Clip(m, 1990)! });
        messages.Clear();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task LogAsync(long runId, long? stepId, string level, string message)
    {
        _db.SjRunLogs.Add(new SjRunLog { RunId = runId, StepId = stepId, Level = level, Message = ZupText.Clip(message, 1990)! });
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static async Task<(string Db, int Tran)?> StateAsync(SqlConnection c)
    {
        await using var cmd = new SqlCommand("SELECT DB_NAME(), @@TRANCOUNT", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? (r.GetString(0), r.GetInt32(1)) : null;
    }

    /// <summary>Names of the linked servers defined on the connected server (none on Azure SQL Database, or when the login cannot see them).</summary>
    private static async Task<List<string>> LinkedServersAsync(SqlConnection c)
    {
        var list = new List<string>();
        try
        {
            await using var cmd = new SqlCommand("SELECT name FROM sys.servers WHERE is_linked = 1", c) { CommandTimeout = 30 };
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add(r.GetString(0));
        }
        catch (SqlException) { /* the text checks still apply */ }
        return list;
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
                if (!stop.IsCancellationRequested && await db.SjRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.StopRequested).FirstOrDefaultAsync(ct)) stop.Cancel();
                if (DateTime.UtcNow - lastBeat >= TimeSpan.FromSeconds(15))
                {
                    await db.SjRuns.Where(r => r.Id == runId && r.Status == "Running").ExecuteUpdateAsync(u => u.SetProperty(r => r.HeartbeatUtc, DateTime.UtcNow), ct);
                    lastBeat = DateTime.UtcNow;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogWarning(ex, "Background check of script job run {Id} failed.", runId); }
        }
    }
}
