using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.ZnodeUpgrade;

/// <summary>
/// Runs the pending steps of one run, strictly one after another, and stops at the first error. Each script runs on its own session
/// (temporary tables and SET options carry across its GO batches, not into the next script). A session application lock in the target
/// database, held for the whole run, keeps any second runner out. Nothing here writes ZnodeMultifront: only the supplied scripts do.
/// </summary>
public sealed class ZupExecutor
{
    private readonly AppDbContext _db;
    private readonly Func<CancellationToken, Task<SqlConnection>> _open;
    public int BatchTimeoutSeconds { get; init; } = 3600;
    /// <summary>Progress callback: step number, total, file name.</summary>
    public Action<int, int, string>? Progress { get; init; }
    /// <summary>After every batch: step number, total steps, file name, batches done, batches in the script (so the bar moves inside a long script).</summary>
    public Action<int, int, string, int, int>? BatchProgress { get; init; }
    private int _stepCount;
    /// <summary>Cancelled when a person presses Stop: the running batch is cancelled on the server at once instead of after the current script.</summary>
    public CancellationToken StopToken { get; init; }

    public ZupExecutor(AppDbContext db, Func<CancellationToken, Task<SqlConnection>> open) { _db = db; _open = open; }

    public static async Task<string> FingerprintAsync(SqlConnection c, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT CAST(@@SERVERNAME AS nvarchar(256)), DB_NAME(), CONVERT(nvarchar(30), d.create_date, 126) FROM sys.databases d WHERE d.database_id = DB_ID()", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ZupException("The database could not be identified.");
        return (r.IsDBNull(0) ? "" : r.GetString(0)) + "|" + r.GetString(1) + "|" + (r.IsDBNull(2) ? "" : r.GetString(2));
    }

    public static string KeyOf(string fingerprint) { var p = fingerprint.Split('|'); return (p[0] + "|" + (p.Length > 1 ? p[1] : "")).ToLowerInvariant(); }

    /// <summary>Completed (every pending step ran), Paused (a step failed: the user decides) or Stopped (a person pressed Stop: between steps, or during a batch, which is cancelled).</summary>
    public async Task<string> RunAsync(long runId, CancellationToken ct)
    {
        var run = await _db.ZupRuns.FirstAsync(r => r.Id == runId, CancellationToken.None);
        await using var lockConn = await _open(ct);
        await using (var cmd = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;", lockConn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add(new SqlParameter("@res", SqlDbType.NVarChar, 255) { Value = ZupText.LockResource });
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) < 0) throw new ZupException("Another upgrade is running on this database (its application lock is held). Nothing was run.");
        }
        var fp = await FingerprintAsync(lockConn, ct);
        if (!fp.Equals(run.TargetFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ZupException($"The connection no longer reaches the database this run was created for (was {Show(run.TargetFingerprint)}, now {Show(fp)}). Nothing was run.");

        var steps = await _db.ZupRunSteps.Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync(CancellationToken.None);
        _stepCount = steps.Count;
        foreach (var step in steps.Where(s => s.Status == "Pending"))
        {
            if (StopToken.IsCancellationRequested || await _db.ZupRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.CancelRequested).FirstAsync(CancellationToken.None)) return "Stopped";
            run.ActiveSeq = step.Seq; run.ActiveFile = step.FileName;
            Progress?.Invoke(step.Seq, steps.Count, step.FileName);
            await LogAsync(run.Id, step.Seq, "info", ZupNotify.Progress(step.Seq, steps.Count, step.FileName) + $" (revision {step.RevisionNo}{(step.StartBatch > 1 ? $", from batch {step.StartBatch}" : "")})");
            if (!await RunStepAsync(run, step, ct)) return step.FailureKind == "stopped" ? "Stopped" : "Paused";
            run.CompletedSteps = steps.Count(s => s.Status == "Completed");
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        return "Completed";
    }

    private async Task<bool> RunStepAsync(ZupRun run, ZupRunStep step, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        step.Status = "Running"; step.Attempts++; step.StartedUtc = DateTime.UtcNow; step.FinishedUtc = null;
        step.FailedBatch = null; step.FailureKind = null; step.Error = null; step.ErrorNumber = null; step.ErrorLine = null; step.TranOpenAtFailure = false; step.TranStartBatch = null;
        await _db.SaveChangesAsync(CancellationToken.None);

        var rev = await _db.ZupRevisions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == step.RevisionId, CancellationToken.None);
        if (rev is null || rev.Sha256 != step.Sha256 || ZupText.Sha256(rev.Content) != rev.Sha256)
            return await FailAsync(run, step, sw, "check", "The script revision attached to this step is missing or its checksum does not match. Nothing was run.", null, null, null, null);
        var a = BatchSplitter.Split(rev.Content);
        var f = ZupFacts.Of(a);
        step.BatchesTotal = a.ExecutableBatches;
        if (a.Blocked)
            return await FailAsync(run, step, sw, "check", "The script cannot run as it is: " + string.Join(" ", a.Problems.Where(p => p.Blocking).Select(p => p.Text)), null, null, null, null);
        var other = f.Batches.SelectMany(b => b.UseTargets).FirstOrDefault(u => !u.Equals(run.DatabaseName, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
            return await FailAsync(run, step, sw, "check", $"The script switches to database {other} (USE). Only the selected database {run.DatabaseName} may be changed by this run. Edit the script.", null, null, null, null);
        var excluded = ParseBatches(step.ExcludedBatches);
        // all-or-nothing unless SQL Server would refuse a statement of the script inside a transaction, or the user turned it off for this step
        var blockers = ZupAtomic.Blockers(a, excluded);
        var atomic = !step.NoTransaction && blockers.Count == 0;
        step.Atomic = atomic;
        if (step.NoTransaction) await LogAsync(run.Id, step.Seq, "warn", "Runs without the protecting transaction (chosen for this step): if it fails, the batches before the failure stay applied.");
        else if (!atomic) await LogAsync(run.Id, step.Seq, "warn", $"Cannot run as one transaction because SQL Server refuses these statements inside one ({string.Join("; ", blockers.Take(5))}). It runs batch by batch: if it fails, the batches before the failure stay applied.");

        // the prerequisite version, read with the same query, before a script that starts from a known version
        if (ZupVersion.Known(step.FromVersion) is not null && step.StartBatch <= 1)
        {
            ZupVersionInfo? now = null; string? why = null;
            try { await using var vc = await _open(ct); now = await ZupVersion.ReadAsync(vc, ct); } catch (ZupException ex) { why = ex.Message; }
            if (now is null || !ZupVersion.Same(now.VersionName, step.FromVersion))
                return await FailAsync(run, step, sw, "check", $"This script starts from version {step.FromVersion}, but the database reports {ZupNotify.Version(now?.VersionName, why)}. Nothing in it was run.", null, null, null, null);
            await LogAsync(run.Id, step.Seq, "info", $"Version check before the script: {now.VersionName} as required.");
        }

        step.BatchesDone = a.Batches.Count(b => !b.Empty && b.Index < step.StartBatch);
        await using var c = await _open(ct);
        var messages = new List<string>();
        c.InfoMessage += (_, e) => { foreach (SqlError er in e.Errors) if (messages.Count < 200) messages.Add(ZupText.Sanitize(er.Message, 1000)); };
        c.FireInfoMessageEventOnUserErrors = false;
        int? tranStart = null; ZupBatch? lastRun = null; var noexec = false;
        // disposed before the connection: whatever way this method ends, an uncommitted transaction is not handed back to the pool
        await using var guard = new RollbackOnExit(atomic ? c : null);
        if (atomic)
        {
            await using (var begin = new SqlCommand("BEGIN TRANSACTION", c) { CommandTimeout = 30 }) await begin.ExecuteNonQueryAsync(ct);
            tranStart = step.StartBatch;
            await LogAsync(run.Id, step.Seq, "info", "Runs as one transaction: nothing is kept unless every batch succeeds and the version check passes.");
        }

        foreach (var b in a.Batches.Where(x => !x.Empty && x.Index >= step.StartBatch))
        {
            if (excluded.Contains(b.Index)) { await LogAsync(run.Id, step.Seq, "warn", $"Batch {b.Index} (line {b.StartLine}) excluded for this run by the user: {step.ExclusionReason}", b.Index, b.StartLine); continue; }
            var bw = Stopwatch.StartNew();
            // Stop cancels the batch on the server (an attention signal), so a long script ends within seconds, not after it finishes
            using var batchCt = CancellationTokenSource.CreateLinkedTokenSource(ct, StopToken);
            try
            {
                StopToken.ThrowIfCancellationRequested();
                for (var rep = 0; rep < b.Repeat; rep++)
                {
                    await using var cmd = new SqlCommand(b.Text, c) { CommandTimeout = BatchTimeoutSeconds };
                    await cmd.ExecuteNonQueryAsync(batchCt.Token);
                }
            }
            // first: SqlClient reports a cancelled command as a SqlException too, which must not be read as a script error
            catch (Exception ex) when (StopToken.IsCancellationRequested && !ct.IsCancellationRequested && ex is SqlException or OperationCanceledException or InvalidOperationException or IOException)
            {
                await FlushAsync(run.Id, step.Seq, b.Index, messages);
                var tc = 0;
                try { tc = c.State == ConnectionState.Open ? await TranCountAsync(c) : 0; } catch (InvalidOperationException) { }
                if (atomic || tc > 0) await TryRollbackAsync(c);
                step.TranOpenAtFailure = atomic || tc > 0; step.TranStartBatch = tranStart ?? (tc > 0 ? b.Index : null);
                var who = await _db.ZupRuns.AsNoTracking().Where(r => r.Id == run.Id).Select(r => r.CancelRequestedBy).FirstOrDefaultAsync(CancellationToken.None);
                run.CancelRequestedBy = who;
                var text = $"Stopped by {(string.IsNullOrWhiteSpace(who) ? "a user" : who)} during batch {b.Index} (line {b.StartLine}): the batch was cancelled on the server. " + (atomic
                    ? "Everything this script changed in this attempt was rolled back: the database is as it was before the script."
                    : $"This script ran without a protecting transaction: batches before {b.Index} stay applied, and statements of batch {b.Index} that finished before the cancel may be applied{(tc > 0 ? " (its open transaction was rolled back)" : "")}.");
                return await FailAsync(run, step, sw, "stopped", text, b, null, b.StartLine, bw, "Stopped");
            }
            catch (SqlException ex) when (c.State == ConnectionState.Open && ex.Class < 20)
            {
                await FlushAsync(run.Id, step.Seq, b.Index, messages);
                var tc = await TranCountAsync(c);
                var open = tranStart is not null || tc > 0;
                if (tc > 0) await RollbackAsync(run.Id, step.Seq, c);
                var line = ex.LineNumber > 0 ? b.StartLine + ex.LineNumber - 1 : b.StartLine;
                var text = string.Join(" ", ex.Errors.Cast<SqlError>().Select(e => $"Msg {e.Number}, Level {e.Class}, State {e.State}, Line {(e.LineNumber > 0 ? b.StartLine + e.LineNumber - 1 : b.StartLine)}: {e.Message}"));
                if (ex.Number == -2) text = $"The batch did not finish within {BatchTimeoutSeconds} s and was cancelled. {(atomic ? "" : "Statements before the cancellation may have committed. ")}" + text;
                if (atomic) text += " Everything this script changed in this attempt was rolled back: the database is as it was before the script.";
                if (atomic && ex.Errors.Cast<SqlError>().Any(e => ZupAtomic.NotInTransactionErrors.Contains(e.Number)))
                    text += " SQL Server does not allow this statement inside a transaction: retry with \"Run without the protecting transaction\".";
                step.TranOpenAtFailure = open; step.TranStartBatch = tranStart ?? (tc > 0 ? b.Index : null);
                return await FailAsync(run, step, sw, "sql", text, b, ex.Number, line, bw);
            }
            catch (Exception ex) when (ex is SqlException or IOException or InvalidOperationException || (ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                await FlushAsync(run.Id, step.Seq, b.Index, messages);
                step.TranOpenAtFailure = true; step.TranStartBatch = tranStart ?? b.Index;
                if (atomic) await TryRollbackAsync(c);
                var why = ex is OperationCanceledException ? "The application stopped while this batch was running" : "The connection was lost while this batch was running";
                var outcome = atomic ? "the script's transaction was never committed, so SQL Server rolls it back" : "its outcome is unknown";
                return await FailAsync(run, step, sw, "interrupted", $"{why}: {outcome}. {ZupText.Sanitize(ex.Message, 500)}", b, ex is SqlException s ? s.Number : null, b.StartLine, bw);
            }
            await FlushAsync(run.Id, step.Seq, b.Index, messages);

            // still in the selected database, and track a transaction that spans batches. Znode scripts guard themselves with SET NOEXEC ON
            // ("already executed"): from then on SQL Server only compiles, so the check returns no row and the rest of the file runs nothing.
            var state = await StateAsync(c);
            if (state is null)
            {
                if (!noexec) await LogAsync(run.Id, step.Seq, "info", $"After batch {b.Index} the script switched on SET NOEXEC (its own \"already executed\" check): the remaining batches are only compiled, not executed.", b.Index, b.StartLine);
                noexec = true; step.BatchesDone++; lastRun = b;
                BatchProgress?.Invoke(step.Seq, _stepCount, step.FileName, step.BatchesDone, step.BatchesTotal);
                continue;
            }
            var (dbName, tranCount) = state.Value;
            if (!string.Equals(dbName, run.DatabaseName, StringComparison.OrdinalIgnoreCase))
            {
                if (tranCount > 0) await RollbackAsync(run.Id, step.Seq, c);
                step.TranOpenAtFailure = tranCount > 0; step.TranStartBatch = tranCount > 0 ? tranStart ?? b.Index : null;
                return await FailAsync(run, step, sw, "sql", $"After batch {b.Index} the session is in database {dbName}, not {run.DatabaseName}. Stopped so nothing runs outside the selected database.", b, null, b.StartLine, bw);
            }
            if (atomic && tranCount == 0) return await LostTransactionAsync(run, step, sw, b, tranStart, bw);
            tranStart = tranCount > 0 ? tranStart ?? b.Index : null;
            step.BatchesDone++; lastRun = b;
            BatchProgress?.Invoke(step.Seq, _stepCount, step.FileName, step.BatchesDone, step.BatchesTotal);
            await LogAsync(run.Id, step.Seq, "info", $"Batch {b.Index} (line {b.StartLine}{(b.Repeat > 1 ? $", run {b.Repeat} times" : "")}) completed.", b.Index, b.StartLine, (int)bw.ElapsedMilliseconds);
        }

        // the session belongs to this tool: switch compile-only mode off so the end-of-script check sees the real transaction state
        if (noexec)
        {
            await using (var off = new SqlCommand("SET NOEXEC OFF", c) { CommandTimeout = 30 }) await off.ExecuteNonQueryAsync(CancellationToken.None);
            if (!atomic && (await StateAsync(c))?.TranCount > 0) tranStart ??= lastRun?.Index;
        }
        ZupVersionInfo? after = null; string? afterWhy = null;
        if (atomic)
        {
            var endCount = (await StateAsync(c))?.TranCount ?? 0;
            if (endCount == 0 && lastRun is not null) return await LostTransactionAsync(run, step, sw, lastRun, tranStart, null);
            if (endCount > 1 && lastRun is not null)
            {
                await RollbackAsync(run.Id, step.Seq, c);
                step.TranOpenAtFailure = true; step.TranStartBatch = tranStart;
                return await FailAsync(run, step, sw, "sql", "The script ended with its own transaction still open (BEGIN TRANSACTION without COMMIT). Everything this script changed in this attempt was rolled back: the database is as it was before the script.", lastRun, null, lastRun.StartLine, null);
            }
            // read inside the transaction (another session would wait on its locks): a wrong version undoes the whole script
            try { after = await ZupVersion.ReadAsync(c, ct); } catch (ZupException ex) { afterWhy = ex.Message; } catch (SqlException ex) { afterWhy = ZupText.Sanitize(ex.Message, 300); }
            step.VersionAfter = after?.VersionName;
            if (step.ToVersion is not null && (after is null || !ZupVersion.Same(after.VersionName, step.ToVersion)))
            {
                await RollbackAsync(run.Id, step.Seq, c);
                step.TranOpenAtFailure = true; step.TranStartBatch = tranStart; step.VersionAfter = null;
                return await FailAsync(run, step, sw, "check", $"Every batch ran, but the version checkpoint failed: expected {step.ToVersion} after this script, the database reported {ZupNotify.Version(after?.VersionName, afterWhy)}. The whole script was rolled back: the database is as it was before the script.", null, null, null, null);
            }
            try
            {
                await using var commit = new SqlCommand("COMMIT TRANSACTION", c) { CommandTimeout = 300 };
                await commit.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is SqlException or IOException or InvalidOperationException)
            {
                // the commit may or may not have reached the server: unknown, the user checks
                step.Atomic = false; step.TranOpenAtFailure = false; step.TranStartBatch = null;
                return await FailAsync(run, step, sw, "interrupted", "The commit of this script's transaction was not confirmed (the connection failed): it may or may not be applied. Check the version, then choose where to continue. " + ZupText.Sanitize(ex.Message, 500), lastRun, null, lastRun?.StartLine, null);
            }
            await LogAsync(run.Id, step.Seq, "info", "Committed: every batch of this script is applied.");
        }
        else
        {
            if (tranStart is not null && lastRun is not null)
            {
                await RollbackAsync(run.Id, step.Seq, c);
                step.TranOpenAtFailure = true; step.TranStartBatch = tranStart;
                return await FailAsync(run, step, sw, "sql", $"The script ended with a transaction still open (begun in batch {tranStart}). It was rolled back so nothing half-done stays.", lastRun, null, lastRun.StartLine, null);
            }

            // the version after the script (informational), and the checkpoint when the script records a known version
            try { await using var vc = await _open(ct); after = await ZupVersion.ReadAsync(vc, ct); } catch (ZupException ex) { afterWhy = ex.Message; } catch (SqlException ex) { afterWhy = ZupText.Sanitize(ex.Message, 300); }
            step.VersionAfter = after?.VersionName;
            if (step.ToVersion is not null && (after is null || !ZupVersion.Same(after.VersionName, step.ToVersion)))
                return await FailAsync(run, step, sw, "check", $"Every batch ran, but the version checkpoint failed: expected {step.ToVersion} after this script, the database reports {ZupNotify.Version(after?.VersionName, afterWhy)}.", null, null, null, null);
        }

        step.Status = "Completed"; step.FinishedUtc = DateTime.UtcNow; step.DurationMs = (int)sw.ElapsedMilliseconds; step.TotalMs += sw.ElapsedMilliseconds;
        await LogAsync(run.Id, step.Seq, "info", $"Step {step.Seq} completed in {sw.Elapsed.TotalSeconds:0.#} s. Version now: {ZupNotify.Version(after?.VersionName, afterWhy)}.", null, null, (int)sw.ElapsedMilliseconds);
        return true;
    }

    private async Task<bool> FailAsync(ZupRun run, ZupRunStep step, Stopwatch sw, string kind, string error, ZupBatch? batch, int? number, int? line, Stopwatch? bw, string resolution = "Open")
    {
        step.Status = "Failed"; step.FailureKind = kind; step.Error = ZupText.Sanitize(error, 3900); step.ErrorNumber = number; step.ErrorLine = line;
        step.FailedBatch = batch?.Index; step.FinishedUtc = DateTime.UtcNow; step.DurationMs = (int)sw.ElapsedMilliseconds; step.TotalMs += sw.ElapsedMilliseconds;
        _db.ZupIssues.Add(new ZupIssue
        {
            RunId = run.Id, StepId = step.Id, Seq = step.Seq, ScriptId = step.ScriptId, RevisionId = step.RevisionId, RevisionNo = step.RevisionNo, FileName = step.FileName,
            Kind = "Failed", Batch = batch?.Index, SqlText = batch?.Text, Error = step.Error, ErrorNumber = number, Line = line, UserName = run.CreatedBy, Resolution = resolution,
            ResolvedBy = resolution == "Open" ? null : run.CancelRequestedBy, ResolvedUtc = resolution == "Open" ? null : DateTime.UtcNow
        });
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = run.Id, Seq = step.Seq, Level = "error", Batch = batch?.Index, Line = line, DurationMs = (int?)bw?.ElapsedMilliseconds, Text = ZupText.Sanitize($"Step {step.Seq} failed{(batch is null ? "" : $" in batch {batch.Index}")}: {error}", 3900) });
        await _db.SaveChangesAsync(CancellationToken.None);
        return false;
    }

    /// <summary>
    /// The script's own ROLLBACK (or a COMMIT without its own BEGIN) ended the protecting transaction: earlier batches of this attempt were undone
    /// or committed without the end-of-script checks. Stop here rather than carry on unprotected; the retry starts from the first batch of the attempt.
    /// </summary>
    private Task<bool> LostTransactionAsync(ZupRun run, ZupRunStep step, Stopwatch sw, ZupBatch b, int? tranStart, Stopwatch? bw)
    {
        step.Atomic = false; step.TranOpenAtFailure = true; step.TranStartBatch = tranStart;
        return FailAsync(run, step, sw, "sql", $"Batch {b.Index} ended the transaction that protects this script (a ROLLBACK, or a COMMIT without its own BEGIN TRANSACTION, in the script). " +
            $"Batches {tranStart}–{b.Index} were probably undone. Check the script; retry it from batch {tranStart} (its own checks skip what already exists), or retry with \"Run without the protecting transaction\".", b, null, b.StartLine, bw);
    }

    private sealed class RollbackOnExit(SqlConnection? c) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { if (c is not null) await TryRollbackAsync(c); }
    }

    private static async Task TryRollbackAsync(SqlConnection c)
    {
        // the session may already be gone, in which case the server has rolled back
        try { if (c.State == ConnectionState.Open) await RollbackCoreAsync(c); }
        catch (Exception ex) when (ex is SqlException or IOException or InvalidOperationException) { }
    }

    /// <summary>A script's SET NOEXEC ON would turn the ROLLBACK into a compile-only no-op, so it is switched off first (its own batch).</summary>
    private static async Task RollbackCoreAsync(SqlConnection c)
    {
        await using (var off = new SqlCommand("SET NOEXEC OFF", c) { CommandTimeout = 30 }) await off.ExecuteNonQueryAsync(CancellationToken.None);
        await using var cmd = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION", c) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task LogAsync(long runId, int? seq, string level, string text, int? batch = null, int? line = null, int? ms = null)
    {
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Seq = seq, Level = level, Batch = batch, Line = line, DurationMs = ms, Text = ZupText.Sanitize(text, 3900) });
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task FlushAsync(long runId, int seq, int batch, List<string> messages)
    {
        if (messages.Count == 0) return;
        foreach (var m in messages) _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Seq = seq, Level = "message", Batch = batch, Text = m });
        messages.Clear();
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private static async Task<int> TranCountAsync(SqlConnection c)
    {
        try { await using var cmd = new SqlCommand("SELECT @@TRANCOUNT", c) { CommandTimeout = 30 }; return Convert.ToInt32(await cmd.ExecuteScalarAsync()); }
        catch (SqlException) { return 0; }
    }

    /// <summary>Database and open transaction count of the script's session; null while SET NOEXEC is on (nothing is executed, no row comes back).</summary>
    private static async Task<(string Db, int TranCount)?> StateAsync(SqlConnection c)
    {
        await using var cmd = new SqlCommand("SELECT DB_NAME(), @@TRANCOUNT", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return (r.GetString(0), r.GetInt32(1));
    }

    private async Task RollbackAsync(long runId, int seq, SqlConnection c)
    {
        try
        {
            await RollbackCoreAsync(c);
            await LogAsync(runId, seq, "warn", "An open transaction was rolled back.");
        }
        catch (SqlException ex) { await LogAsync(runId, seq, "error", "The open transaction could not be rolled back: " + ZupText.Sanitize(ex.Message, 500)); }
    }

    public static HashSet<int> ParseBatches(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => int.TryParse(x, out var n) ? n : 0).Where(n => n > 0).ToHashSet();

    private static string Show(string fingerprint) { var p = fingerprint.Split('|'); return p.Length >= 2 ? $"{p[0]} / {p[1]}" : fingerprint; }
}
