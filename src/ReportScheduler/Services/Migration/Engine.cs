using System.Data;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Migration;

public sealed class RunTableState
{
    public Guid RunId { get; set; }
    public string Table { get; set; } = "";
    public string State { get; set; } = "pending";
    public long RowsRead { get; set; }
    public long RowsInserted { get; set; }
    public long RowsUpdated { get; set; }
    public long RowsSkipped { get; set; }
    public long RowsDeleted { get; set; }
    public int Batches { get; set; }
    public int Retries { get; set; }
    public string? LastKeyJson { get; set; }
    public string? UpperBound { get; set; }
    public string? LowerBound { get; set; }
    public int BatchSize { get; set; }
    public string? Error { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public long? Total { get; set; }
    /// <summary>Batch being written whose checkpoint is not saved yet; on resume it is re-applied and the destination tells what was already committed.</summary>
    public int? InFlightBatch { get; set; }
    public string? InFlightToJson { get; set; }
    public int? FailedBatch { get; set; }
    public string? ErrorKind { get; set; }
    public DateTime? LastProgressUtc { get; set; }
    public string? JobHash { get; set; }
}

/// <summary>Where an execution keeps its durable checkpoints, log and watermarks. The real one is the application database; tests use a fake.</summary>
public interface IRunStore
{
    Task<RunTableState> GetTableAsync(Guid run, string table, CancellationToken ct);
    Task SaveTableAsync(RunTableState state, CancellationToken ct);
    Task LogAsync(Guid run, string level, string? table, string message, CancellationToken ct);
    Task<bool> CancelRequestedAsync(Guid run, CancellationToken ct);
    Task<string?> GetWatermarkAsync(string scope, string table, CancellationToken ct);
    Task SetWatermarkAsync(string scope, string table, string kind, string value, CancellationToken ct);
}

/// <summary>Test hook: lets a test make a batch fail, or "crash" the process right after a commit, to prove that recovery never duplicates rows.</summary>
public interface IFaultInjector
{
    Task BeforeCommitAsync(string table, int batch, int attempt, CancellationToken ct);
    Task AfterCommitAsync(string table, int batch, CancellationToken ct);
}

public sealed class RunCancelledException : Exception { public RunCancelledException() : base("The run was cancelled.") { } }

/// <summary>This worker's attempt was replaced by a newer one (retry, resume or take-over). It must stop without committing or checkpointing anything.</summary>
public sealed class FencedOffException : Exception { public FencedOffException() : base("A newer attempt of this run took over; this worker stopped without writing.") { } }

public sealed class MigrationContext
{
    public Guid RunId { get; init; }
    public ResolvedEndpoint Source { get; init; } = null!;
    public ResolvedEndpoint Destination { get; init; } = null!;
    public PlanOptions Options { get; init; } = new();
    public IRunStore Store { get; init; } = null!;
    public string Scope { get; init; } = "";
    public bool DryRun { get; init; }
    public bool AllowDeletes { get; init; }
    public IFaultInjector? Faults { get; init; }
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }
    public Action<string, long, long?>? Progress { get; init; }
    public Func<SqlConnection, CancellationToken, Task<ResourceSample?>>? ResourceProbe { get; init; }
    public bool ReadOnlyIntentOnSource { get; init; }
    /// <summary>
    /// Checked inside every destination transaction right before COMMIT, after the run's application lock was taken on the destination: throws
    /// <see cref="FencedOffException"/> when this attempt no longer owns the run. Lock + check + commit means two attempts can never commit at once.
    /// </summary>
    public Func<CancellationToken, Task>? Fence { get; init; }
    /// <summary>sp_getapplock resource on the destination that serialises the commits of every attempt of this run (null: no lock, e.g. tests of a single worker).</summary>
    public string? LockResource { get; init; }
    /// <summary>A dry run keeps one transaction open on the destination for the whole run, so a child table can see the parent rows that the same dry run has just applied. It is rolled back at the end.</summary>
    public DryRunSession? Session { get; set; }
}

public sealed class DryRunSession : IAsyncDisposable
{
    public SqlConnection Connection { get; }
    public SqlTransaction Transaction { get; }
    private bool _done;
    private DryRunSession(SqlConnection c, SqlTransaction t) { Connection = c; Transaction = t; }
    public static async Task<DryRunSession> BeginAsync(ResolvedEndpoint destination, CancellationToken ct)
    {
        var c = await EndpointResolver.OpenAsync(destination, ct);
        try { return new DryRunSession(c, (SqlTransaction)await c.BeginTransactionAsync(ct)); } catch { await c.DisposeAsync(); throw; }
    }
    public async Task RollbackAsync() { if (_done) return; _done = true; try { await Transaction.RollbackAsync(CancellationToken.None); } catch { /* the connection may be gone: the server rolls back */ } }
    public async ValueTask DisposeAsync() { await RollbackAsync(); await Transaction.DisposeAsync(); await Connection.DisposeAsync(); }
}

public sealed class TableOutcome
{
    public string Table { get; set; } = "";
    public string State { get; set; } = "done";
    public long RowsRead, RowsInserted, RowsUpdated, RowsSkipped, RowsDeleted;
    public int Batches, Retries;
    public string? Error;
    public double Seconds;
    public string? UpperBound;
    public string? LowerBound;
    public int FinalBatchSize;
    public List<string> Notes { get; } = new();
}

/// <summary>
/// Moves one table with the application as the carrier between two independent connections:
/// read a batch from the source by key range (streaming), load it into a temp table on the destination, apply it there in one transaction (idempotent), save the checkpoint.
/// A repeated batch finds its rows already present and changes nothing, so retry and resume can never duplicate.
/// </summary>
public sealed class TableMover
{
    private readonly MigrationContext _x; private readonly TableJob _j; private readonly RetryPolicy _retry;
    private DateTime _lastProbe = DateTime.MinValue; private ResourceDecision _lastDecision = new(0, false, null);

    public TableMover(MigrationContext x, TableJob job)
    {
        _x = x; _j = job; _retry = new RetryPolicy(x.Options.MaxRetries, x.Delay);
    }

    private static string Watermarkable(string mode) => mode switch { Incremental.ModifiedDate => "date", Incremental.RowVersion => "rowversion", Incremental.ChangeTracking => "version", Incremental.PkRange => "key", _ => "" };

    public async Task<TableOutcome> RunAsync(CancellationToken ct)
    {
        var t = _j.Plan.Table; var sw = Stopwatch.StartNew();
        var st = await _x.Store.GetTableAsync(_x.RunId, t, ct);
        var o = new TableOutcome { Table = t };
        if (st.State == "done") { Fill(o, st); o.Notes.Add("Already finished in an earlier attempt of this run."); await Log("info", $"{t} already finished in an earlier attempt: not run again.", ct); return o; }
        var hash = JobHash(_j);
        if (st.Batches > 0 && st.JobHash is not null && st.JobHash != hash)
        {
            st.State = "failed"; st.ErrorKind = ErrorKinds.PlanChanged; st.FinishedUtc = DateTime.UtcNow;
            st.Error = $"The columns, keys or mapping of {t} changed since {st.Batches} batch(es) were committed with the earlier shape, so it was not resumed. Check the change, then choose \"Restart table\" (rows already copied are matched, not duplicated) or start a new run.";
            await Save(st, CancellationToken.None); await Log("error", st.Error, CancellationToken.None);
            Fill(o, st); o.State = "failed"; o.Error = st.Error; return o;
        }
        st.JobHash = hash;
        var resumedBatch = st.InFlightBatch;
        st.State = "running"; st.StartedUtc ??= DateTime.UtcNow; st.Error = null; st.ErrorKind = null; st.FailedBatch = null;
        if (st.BatchSize <= 0) st.BatchSize = Math.Clamp(_x.Options.BatchSize, _x.Options.MinBatchSize, _x.Options.MaxBatchSize);
        await Save(st, ct);
        await Log("info", $"Starting {t} ({_j.Plan.Mode}, {_j.Plan.Strategy}, batch {st.BatchSize:N0}){(st.Batches > 0 ? $"; resuming after {st.Batches} committed batch(es)" : "")}{(resumedBatch is { } rb ? $"; batch {rb} was interrupted before its checkpoint and is reconciled against the destination first" : "")}.", ct);

        try
        {
            var mode = _j.Plan.Mode;
            // lower point: the plan's explicit start, else the saved watermark
            string? lower = _j.Plan.From;
            if (lower is null && _x.Options.UseWatermarks && Watermarkable(mode) != "") lower = await _x.Store.GetWatermarkAsync(_x.Scope, t, ct);
            st.LowerBound = lower;
            var ctIncremental = mode == Incremental.ChangeTracking && lower is not null;
            if (mode == Incremental.Cdc) throw new NotSupportedException("Change Data Capture runs are not executed by this build. Use Change Tracking, a row version or a modified date.");

            // the upper bound is fixed once, when the table first starts, so a restart reads exactly the same set
            if (st.UpperBound is null)
            {
                var up = SourceSql.UpperSql(_j);
                if (up is not null) st.UpperBound = await Retrying(async () => { await using var c = await OpenSource(ct); await using var cmd = new SqlCommand(up, c) { CommandTimeout = _x.Options.CommandTimeoutSeconds }; var v = await cmd.ExecuteScalarAsync(ct); return v is null or DBNull ? "" : Convert.ToString(v, CultureInfo.InvariantCulture)!; }, st, ct);
                else if (mode == Incremental.PkRange && _j.Plan.To is not null) st.UpperBound = _j.Plan.To;
                if (st.UpperBound == "") st.UpperBound = null;
                await Save(st, ct);
            }
            if (mode == Incremental.ChangeTracking && lower is not null && long.TryParse(lower, out var from) && st.UpperBound is not null)
                await CheckChangeTrackingVersionAsync(from, ct);
            var inc = SourceSql.Predicate(_j, lower, st.UpperBound, _j.Plan.OverlapMinutes);

            if (mode == Incremental.Keys) st.Total = _j.Plan.Keys.Count;
            if (st.Total is null)
                st.Total = await Retrying(async () => { await using var c = await OpenSource(ct); var (sql, ps) = SourceSql.Count(_j, ctIncremental, inc); await using var cmd = Command(c, sql, ps, ctIncremental, lower); return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)); }, st, ct);
            _x.Progress?.Invoke(t, st.RowsRead, st.Total);

            var after = KeyCodec.Decode(st.LastKeyJson);
            if (mode == Incremental.Keys)
            {
                // exactly the selected rows, a parameter-sized chunk at a time; the checkpoint is the number of finished chunks
                var chunks = SourceSql.KeyChunks(_j, st.BatchSize).ToList();
                for (var ci = st.Batches; ci < chunks.Count; ci++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await _x.Store.CancelRequestedAsync(_x.RunId, ct)) throw new RunCancelledException();
                    await ApplyResourceAwarenessAsync(st, ct);
                    var batchNo = ci + 1; var (ksql, kps) = SourceSql.KeysBatch(_j, chunks[ci]);
                    await BeginBatchAsync(st, batchNo, null, ct);
                    var counts = await _retry.RunAsync(attempt => CopyAndApplySqlAsync(ksql, kps, false, null, batchNo, attempt, ct),
                        (n, ex, wait) => { st.Retries++; _ = Log("warn", $"Batch {batchNo} of {t} hit a temporary error ({Short(ex)}). Retry {n} in {wait.TotalSeconds:0.#} s. Nothing was committed twice: the batch is idempotent.", ct); }, ct);
                    if (_x.Faults is not null) await _x.Faults.AfterCommitAsync(t, batchNo, ct);
                    st.Batches = batchNo; st.RowsRead += counts.Read; st.RowsInserted += counts.Ins; st.RowsUpdated += counts.Upd; st.RowsSkipped += counts.Skip;
                    await EndBatchAsync(st, batchNo, resumedBatch, counts, ct); resumedBatch = null;
                    if (!_x.DryRun) await Save(st, ct);
                    _x.Progress?.Invoke(t, st.RowsRead, st.Total);
                }
                if (st.RowsRead < _j.Plan.Keys.Count) o.Notes.Add($"{_j.Plan.Keys.Count - st.RowsRead:N0} selected row(s) no longer exist on the source.");
            }
            else
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (await _x.Store.CancelRequestedAsync(_x.RunId, ct)) throw new RunCancelledException();
                await ApplyResourceAwarenessAsync(st, ct);

                var batchSw = Stopwatch.StartNew();
                var size = st.BatchSize;
                var upTo = await Retrying(async () =>
                {
                    await using var c = await OpenSource(ct);
                    var (sql, ps) = SourceSql.Boundary(_j, ctIncremental, inc, after, size);
                    await using var cmd = Command(c, sql, ps, ctIncremental, lower);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (!await r.ReadAsync(ct)) return null;
                    var parts = new string[_j.KeyCols.Count];
                    for (var i = 0; i < parts.Length; i++) parts[i] = KeyCodec.Format(r.GetValue(i), _j.KeyCols[i].S);
                    return parts;
                }, st, ct);
                if (upTo is null) break;

                var batchNo = st.Batches + 1; var throttled = false;
                await BeginBatchAsync(st, batchNo, upTo, ct);
                var counts = await _retry.RunAsync(async attempt =>
                {
                    if (attempt > 1) { st.Retries++; }
                    return await CopyAndApplyAsync(inc, ctIncremental, lower, after, upTo, batchNo, attempt, ct);
                }, (n, ex, wait) => { throttled |= TransientErrors.IsThrottle(ex); st.Retries++; _ = Log("warn", $"Batch {batchNo} of {t} hit a temporary error ({Short(ex)}). Retry {n} in {wait.TotalSeconds:0.#} s. Nothing was committed twice: the batch is idempotent.", ct); }, ct);

                if (_x.Faults is not null) await _x.Faults.AfterCommitAsync(t, batchNo, ct);
                st.Batches = batchNo; st.RowsRead += counts.Read; st.RowsInserted += counts.Ins; st.RowsUpdated += counts.Upd; st.RowsSkipped += counts.Skip;
                after = upTo; st.LastKeyJson = System.Text.Json.JsonSerializer.Serialize(upTo);
                await EndBatchAsync(st, batchNo, resumedBatch, counts, ct); resumedBatch = null;
                st.BatchSize = AdaptiveBatch.Next(st.BatchSize, batchSw.Elapsed, throttled, _lastDecision.Shrink, _x.Options);
                if (!_x.DryRun) await Save(st, ct); else { /* a dry run keeps its position in memory only */ }
                _x.Progress?.Invoke(t, st.RowsRead, st.Total);
                if (counts.Read == 0) break;
            }

            if (mode == Incremental.ChangeTracking && _j.Plan.ApplyDeletes && ctIncremental)
            {
                if (!_x.AllowDeletes) o.Notes.Add("This table asks to carry over deletes, but the run was not authorised to delete. Deleted rows were left on the destination.");
                else await ApplyDeletesAsync(st, lower!, ct);
            }
            else if (mode != Incremental.Full && mode != Incremental.ChangeTracking && mode != Incremental.Filter && mode != Incremental.Keys) o.Notes.Add("Rows deleted on the source are not visible to this selection method and were not removed from the destination.");

            if (!_x.DryRun && _x.Options.UseWatermarks && Watermarkable(mode) != "" && st.UpperBound is not null)
            {
                var wm = mode == Incremental.PkRange && _j.Plan.To is not null ? null : st.UpperBound;
                if (wm is not null) await _x.Store.SetWatermarkAsync(_x.Scope, t, mode, wm, ct);
            }
            st.State = "done"; st.FinishedUtc = DateTime.UtcNow; await Save(st, ct);
            await Log("info", $"Finished {t}: {st.RowsRead:N0} read, {st.RowsInserted:N0} inserted, {st.RowsUpdated:N0} updated, {st.RowsSkipped:N0} already there{(_x.DryRun ? " (dry run: nothing was kept)" : "")}.", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { st.State = "pending"; await Save(st, CancellationToken.None); throw; }
        catch (RunCancelledException) { st.State = "pending"; await Save(st, CancellationToken.None); throw; }
        catch (Exception ex) when (ex is not InjectedCrash and not FencedOffException)
        {
            // the in-flight batch stays recorded: after a timeout or a lost connection nobody knows whether it committed, so the retry reconciles it
            st.State = "failed"; st.Error = Short(ex, 1800); st.FinishedUtc = DateTime.UtcNow; st.FailedBatch = st.InFlightBatch; st.ErrorKind = ErrorKinds.Of(ex);
            await Save(st, CancellationToken.None);
            await Log("error", $"{t} failed{(st.FailedBatch is { } fb ? $" at batch {fb}" : "")} ({st.ErrorKind}): {Short(ex, 600)}", CancellationToken.None);
            Fill(o, st); o.State = "failed"; o.Error = st.Error; o.Seconds = sw.Elapsed.TotalSeconds; return o;
        }
        Fill(o, st); o.Seconds = sw.Elapsed.TotalSeconds; return o;
    }

    /// <summary>Stable hash of what decides how rows are written: staging shape, keys, mapping, the apply statement and the selection method.</summary>
    public static string JobHash(TableJob j) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        DestSql.CreateStage(j) + "\n" + DestSql.Apply(j, j.Plan.Strategy, DestSql.NeedsIdentityInsert(j)) + "\n" + j.Plan.Mode + "|" + j.Plan.Column)))[..32];

    private async Task BeginBatchAsync(RunTableState st, int batchNo, string[]? upTo, CancellationToken ct)
    {
        if (_x.DryRun) return;
        st.InFlightBatch = batchNo; st.InFlightToJson = upTo is null ? null : System.Text.Json.JsonSerializer.Serialize(upTo);
        await Save(st, ct);
    }

    private async Task EndBatchAsync(RunTableState st, int batchNo, int? resumedBatch, Counts counts, CancellationToken ct)
    {
        st.InFlightBatch = null; st.InFlightToJson = null; st.LastProgressUtc = DateTime.UtcNow;
        if (resumedBatch == batchNo)
            await Log("info", $"Batch {batchNo} of {_j.Plan.Table} reconciled after the interruption: {counts.Skip:N0} row(s) were already on the destination (committed before the run stopped), {counts.Ins:N0} inserted and {counts.Upd:N0} updated now. Nothing was written twice.", ct);
    }

    private static void Fill(TableOutcome o, RunTableState s)
    {
        o.RowsRead = s.RowsRead; o.RowsInserted = s.RowsInserted; o.RowsUpdated = s.RowsUpdated; o.RowsSkipped = s.RowsSkipped; o.RowsDeleted = s.RowsDeleted; o.Batches = s.Batches; o.Retries = s.Retries; o.UpperBound = s.UpperBound; o.LowerBound = s.LowerBound; o.FinalBatchSize = s.BatchSize; o.State = s.State;
    }

    private static string Short(Exception ex, int max = 300) { var m = ex is AggregateException a && a.InnerException is not null ? a.InnerException.Message : ex.Message; m = m.Replace("\r", " ").Replace("\n", " "); return m.Length > max ? m[..max] + "…" : m; }
    private Task Log(string level, string message, CancellationToken ct) => _x.Store.LogAsync(_x.RunId, level, _j.Plan.Table, message, ct);
    private Task Save(RunTableState s, CancellationToken ct) { s.RunId = _x.RunId; s.Table = _j.Plan.Table; return _x.Store.SaveTableAsync(s, ct); }
    private Task<SqlConnection> OpenSource(CancellationToken ct) => EndpointResolver.OpenAsync(_x.Source, ct, _x.ReadOnlyIntentOnSource);

    private SqlCommand Command(SqlConnection c, string sql, List<SqlParameter> ps, bool ct, string? ctFrom)
    {
        var cmd = new SqlCommand(sql, c) { CommandTimeout = _x.Options.CommandTimeoutSeconds };
        foreach (var p in ps) cmd.Parameters.Add(Clone(p));
        if (ct && !cmd.Parameters.Contains("@ctFrom")) cmd.Parameters.Add(new SqlParameter("@ctFrom", SqlDbType.BigInt) { Value = long.Parse(ctFrom!, CultureInfo.InvariantCulture) });
        return cmd;
    }

    private static SqlParameter Clone(SqlParameter p) => new(p.ParameterName, p.SqlDbType) { Value = p.Value, Size = p.Size, Precision = p.Precision, Scale = p.Scale };

    private async Task<T> Retrying<T>(Func<Task<T>> action, RunTableState st, CancellationToken ct) =>
        await _retry.RunAsync(_ => action(), (n, ex, wait) => { st.Retries++; _ = Log("warn", $"A read hit a temporary error ({Short(ex)}). Retry {n} in {wait.TotalSeconds:0.#} s.", ct); }, ct);

    private async Task CheckChangeTrackingVersionAsync(long from, CancellationToken ct)
    {
        await using var c = await OpenSource(ct);
        await using var cmd = new SqlCommand($"SELECT CHANGE_TRACKING_MIN_VALID_VERSION(OBJECT_ID(@t))", c) { CommandTimeout = 60 };
        cmd.Parameters.AddWithValue("@t", _j.SrcQ);
        var v = await cmd.ExecuteScalarAsync(ct);
        if (v is not null and not DBNull && Convert.ToInt64(v) > from)
            throw new InvalidOperationException($"Change Tracking no longer has the changes since version {from} (the oldest it keeps is {v}). The retention period passed: run a full load again.");
    }

    private async Task ApplyResourceAwarenessAsync(RunTableState st, CancellationToken ct)
    {
        if (!_x.Options.WatchDestinationResources) return;
        if ((DateTime.UtcNow - _lastProbe).TotalSeconds < 15) { if (_lastDecision.PauseMs > 0) await Task.Delay(_lastDecision.PauseMs, ct); return; }
        _lastProbe = DateTime.UtcNow;
        try
        {
            await using var c = await EndpointResolver.OpenAsync(_x.Destination, ct);
            var probe = _x.ResourceProbe ?? ((cn, token) => ResourceGuard.SampleAsync(cn, token));
            var sample = await probe(c, ct);
            _lastDecision = sample is null ? new ResourceDecision(0, false, null) : ResourceGuard.Decide(sample);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { _lastDecision = new ResourceDecision(0, false, null); }
        if (_lastDecision.Reason is not null) { await Log("warn", "Destination pressure: " + _lastDecision.Reason, ct); if (_lastDecision.PauseMs > 0) await Task.Delay(_lastDecision.PauseMs, ct); }
    }

    private sealed record Counts(long Read, long Ins, long Upd, long Skip);

    private Task<Counts> CopyAndApplyAsync(Where inc, bool ctJoin, string? lower, string[]? after, string[] upTo, int batchNo, int attempt, CancellationToken ct)
    {
        var (sql, ps) = SourceSql.Batch(_j, ctJoin, inc, after, upTo);
        return CopyAndApplySqlAsync(sql, ps, ctJoin, lower, batchNo, attempt, ct);
    }

    private async Task<Counts> CopyAndApplySqlAsync(string sql, List<SqlParameter> ps, bool ctJoin, string? lower, int batchNo, int attempt, CancellationToken ct)
    {
        var session = _x.Session;
        await using var src = await OpenSource(ct);
        SqlConnection? own = session is null ? await EndpointResolver.OpenAsync(_x.Destination, ct) : null;
        var dst = session?.Connection ?? own!; var sessionTx = session?.Transaction;
        try
        {
            if (session is not null) await using (var drop = new SqlCommand($"IF OBJECT_ID('tempdb..{DestSql.Stage}') IS NOT NULL DROP TABLE {DestSql.Stage};", dst, sessionTx)) await drop.ExecuteNonQueryAsync(ct);
            await using (var create = new SqlCommand(DestSql.CreateStage(_j), dst, sessionTx) { CommandTimeout = _x.Options.CommandTimeoutSeconds }) await create.ExecuteNonQueryAsync(ct);

            await using (var cmd = Command(src, sql, ps, ctJoin, lower))
            // SequentialAccess + EnableStreaming: large NVARCHAR(MAX) / JSON values flow through in pieces instead of being held in memory whole
            await using (var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct))
            {
                using var bulk = new SqlBulkCopy(dst, SqlBulkCopyOptions.Default, sessionTx) { DestinationTableName = DestSql.Stage, BulkCopyTimeout = _x.Options.CommandTimeoutSeconds, EnableStreaming = true, BatchSize = 0 };
                for (var i = 0; i < reader.FieldCount; i++) bulk.ColumnMappings.Add(reader.GetName(i), reader.GetName(i));
                await bulk.WriteToServerAsync(reader, ct);
            }

            long read;
            await using (var count = new SqlCommand($"SELECT COUNT_BIG(*) FROM {DestSql.Stage}", dst, sessionTx)) read = Convert.ToInt64(await count.ExecuteScalarAsync(ct));
            if (read == 0) return new Counts(0, 0, 0, 0);

            SqlTransaction tx = sessionTx ?? (SqlTransaction)await dst.BeginTransactionAsync(ct);
            try
            {
                if (session is null) await LockAsync(dst, tx, ct);
                await using var apply = new SqlCommand(DestSql.Apply(_j, _j.Plan.Strategy, DestSql.NeedsIdentityInsert(_j)), dst, tx) { CommandTimeout = _x.Options.CommandTimeoutSeconds };
                var ins = new SqlParameter("@ins", SqlDbType.BigInt) { Direction = ParameterDirection.Output }; var upd = new SqlParameter("@upd", SqlDbType.BigInt) { Direction = ParameterDirection.Output }; var skip = new SqlParameter("@skip", SqlDbType.BigInt) { Direction = ParameterDirection.Output };
                apply.Parameters.AddRange(new[] { ins, upd, skip });
                await apply.ExecuteNonQueryAsync(ct);
                if (_x.Faults is not null) await _x.Faults.BeforeCommitAsync(_j.Plan.Table, batchNo, attempt, ct);
                if (session is null && !_x.DryRun && _x.Fence is not null) await _x.Fence(ct);
                if (session is null) { if (_x.DryRun) await tx.RollbackAsync(ct); else await tx.CommitAsync(ct); }
                else await using (var drop = new SqlCommand($"DROP TABLE {DestSql.Stage};", dst, tx)) await drop.ExecuteNonQueryAsync(ct);          // the dry run's own transaction stays open; the next batch starts from a clean staging table
                return new Counts(read, Convert.ToInt64(ins.Value), Convert.ToInt64(upd.Value), Convert.ToInt64(skip.Value));
            }
            catch { if (session is null) { try { await tx.RollbackAsync(CancellationToken.None); } catch { /* the connection may already be gone; the server rolls back */ } } throw; }
            finally { if (session is null) await tx.DisposeAsync(); }
        }
        finally { if (own is not null) await own.DisposeAsync(); }
    }

    /// <summary>The run's exclusive application lock on the destination, owned by this transaction: commits of two attempts of one run are serialised.</summary>
    private async Task LockAsync(SqlConnection dst, SqlTransaction tx, CancellationToken ct)
    {
        if (_x.LockResource is null) return;
        await using var cmd = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @ms; SELECT @r;", dst, tx) { CommandTimeout = _x.Options.CommandTimeoutSeconds + 30 };
        cmd.Parameters.AddWithValue("@res", _x.LockResource); cmd.Parameters.AddWithValue("@ms", _x.Options.CommandTimeoutSeconds * 1000);
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) < 0)
            throw new TimeoutException("Another attempt of this run still holds the destination lock (it may still be finishing a batch). Wait until it stops, then retry.");
    }

    private async Task ApplyDeletesAsync(RunTableState st, string lower, CancellationToken ct)
    {
        var from = long.Parse(lower, CultureInfo.InvariantCulture); var to = long.Parse(st.UpperBound!, CultureInfo.InvariantCulture);
        long deleted = 0;
        await _retry.RunAsync(async _ =>
        {
            var session = _x.Session;
            await using var src = await OpenSource(ct);
            SqlConnection? own = session is null ? await EndpointResolver.OpenAsync(_x.Destination, ct) : null; var dst = session?.Connection ?? own!;
            try
            {
                if (session is not null) await using (var drop = new SqlCommand($"IF OBJECT_ID('tempdb..{DestSql.DelStage}') IS NOT NULL DROP TABLE {DestSql.DelStage};", dst, session.Transaction)) await drop.ExecuteNonQueryAsync(ct);
                await using (var create = new SqlCommand(DestSql.CreateDeleteStage(_j), dst, session?.Transaction)) await create.ExecuteNonQueryAsync(ct);
                var (sql, ps) = SourceSql.Deleted(_j, from, to);
                await using (var cmd = new SqlCommand(sql, src) { CommandTimeout = _x.Options.CommandTimeoutSeconds })
                {
                    foreach (var p in ps) cmd.Parameters.Add(Clone(p));
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    using var bulk = new SqlBulkCopy(dst, SqlBulkCopyOptions.Default, session?.Transaction) { DestinationTableName = DestSql.DelStage, BulkCopyTimeout = _x.Options.CommandTimeoutSeconds, EnableStreaming = true };
                    for (var i = 0; i < r.FieldCount; i++) bulk.ColumnMappings.Add(r.GetName(i), r.GetName(i));
                    await bulk.WriteToServerAsync(r, ct);
                }
                SqlTransaction tx = session?.Transaction ?? (SqlTransaction)await dst.BeginTransactionAsync(ct);
                try
                {
                    if (session is null) await LockAsync(dst, tx, ct);
                    await using var del = new SqlCommand(DestSql.ApplyDeletes(_j), dst, tx) { CommandTimeout = _x.Options.CommandTimeoutSeconds };
                    var p2 = new SqlParameter("@del", SqlDbType.BigInt) { Direction = ParameterDirection.Output }; del.Parameters.Add(p2);
                    await del.ExecuteNonQueryAsync(ct);
                    if (session is null && !_x.DryRun && _x.Fence is not null) await _x.Fence(ct);
                    if (session is null) { if (_x.DryRun) await tx.RollbackAsync(ct); else await tx.CommitAsync(ct); }
                    deleted = Convert.ToInt64(p2.Value); return 0;
                }
                finally { if (session is null) await tx.DisposeAsync(); }
            }
            finally { if (own is not null) await own.DisposeAsync(); }
        }, null, ct);
        st.RowsDeleted += deleted;
        await Log("info", $"{_j.Plan.Table}: {deleted:N0} row(s) deleted on the destination because they were deleted on the source (authorised for this run){(_x.DryRun ? " (dry run: rolled back)" : "")}.", ct);
    }
}

/// <summary>Thrown by a test to imitate the process dying: nothing after the throw runs, exactly as in a real crash.</summary>
public sealed class InjectedCrash : Exception { public InjectedCrash(string m) : base(m) { } }
