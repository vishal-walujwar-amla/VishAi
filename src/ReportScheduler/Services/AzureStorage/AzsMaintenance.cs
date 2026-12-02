using System.Security.Claims;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.AzureStorage;

/// <summary>Queue reset: which queue ("all", "scan" = inventories and dry runs, "delete" = deleting runs) and whether running ones are stopped too.</summary>
public sealed record AzsQueueResetBody(string? Scope, bool IncludeRunning, string? Confirm);
/// <summary>History cleanup: finished runs older than this many days (1..3650), optionally only one kind, typed confirmation "DELETE".</summary>
public sealed record AzsHistoryClearBody(int OlderThanDays, string? Kind, string? Confirm);

/// <summary>
/// Administrator maintenance of the storage runs: how full each queue is, emptying a queue, restarting the overview counters, and deleting old run
/// history. Nothing here touches a storage account, and the storage audit trail is never deleted (every action here writes to it).
/// </summary>
public sealed class AzsMaintenance
{
    public const string QueueResetConfirm = "RESET";
    public const string HistoryClearConfirm = "DELETE";
    public const string CountersResetOp = "CountersReset";

    private readonly AppDbContext _db;
    private readonly AzsService _svc;
    private readonly IBackgroundJobClient _jobs;
    private readonly AzureStorageOptions _opt;

    public AzsMaintenance(AppDbContext db, AzsService svc, IBackgroundJobClient jobs, IOptions<AzureStorageOptions> opt)
    { _db = db; _svc = svc; _jobs = jobs; _opt = opt.Value; }

    private static bool IsDelete(AzsRun r) => r.Kind == "Execute" || r.Mode == "Delete";

    /// <summary>When the counters were last reset (null = never): the newest successful reset in the audit trail, so the reset itself is audited.</summary>
    public async Task<DateTime?> CountersSinceAsync(CancellationToken ct) =>
        await _db.AzsAudit.AsNoTracking().Where(e => e.Operation == CountersResetOp && e.Success).OrderByDescending(e => e.Id).Select(e => (DateTime?)e.WhenUtc).FirstOrDefaultAsync(ct);

    /// <summary>The start of the overview's "last 7 days" window: seven days ago, or the last counters reset if that is later.</summary>
    public async Task<DateTime> CountWindowStartAsync(DateTime nowUtc, CancellationToken ct)
    {
        var since = nowUtc.AddDays(-7);
        return await CountersSinceAsync(ct) is { } r && r > since ? r : since;
    }

    public async Task<object> StatusAsync(CancellationToken ct)
    {
        var active = await _db.AzsRuns.AsNoTracking().Where(r => r.Active).Select(r => new { r.Kind, r.Mode, r.Status, r.CreatedUtc }).ToListAsync(ct);
        object Q(bool delete)
        {
            var rs = active.Where(r => (r.Kind == "Execute" || r.Mode == "Delete") == delete).ToList();
            return new { queued = rs.Count(r => r.Status == "Queued"), running = rs.Count(r => r.Status == "Running"), oldestQueuedUtc = rs.Where(r => r.Status == "Queued").Select(r => (DateTime?)r.CreatedUtc).Min() };
        }
        var finished = _db.AzsRuns.AsNoTracking().Where(r => !r.Active);
        return new
        {
            scan = Q(false), delete = Q(true),
            countersSinceUtc = await CountersSinceAsync(ct),
            history = new
            {
                finishedRuns = await finished.CountAsync(ct),
                items = await _db.AzsRunItems.AsNoTracking().CountAsync(ct),
                oldestUtc = await finished.Select(r => (DateTime?)r.CreatedUtc).MinAsync(ct),
                failed = await finished.CountAsync(r => r.Status == "Failed" || r.Status == "CompletedWithErrors", ct)
            }
        };
    }

    /// <summary>
    /// Empties a queue: every queued run in scope is stopped before it starts (its background job is deleted). With <paramref name="b"/>.IncludeRunning
    /// the running ones are asked to stop as well (they stop between files; a delete already sent to Azure is recorded). Typed confirmation "RESET".
    /// </summary>
    public async Task<(int Stopped, int Stopping)> ResetQueueAsync(AzsQueueResetBody b, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!string.Equals(b.Confirm?.Trim(), QueueResetConfirm, StringComparison.Ordinal)) throw new AzsException($"Type {QueueResetConfirm} to confirm.");
        var scope = (b.Scope ?? "all").Trim().ToLowerInvariant();
        if (scope is not ("all" or "scan" or "delete")) throw new AzsException("Choose the queue: all, scan or delete.");
        var runs = (await _db.AzsRuns.Where(r => r.Active).ToListAsync(ct)).Where(r => scope == "all" || IsDelete(r) == (scope == "delete")).ToList();
        var who = user.Identity?.Name ?? "an administrator";
        int stopped = 0, stopping = 0;
        foreach (var r in runs)
        {
            if (r.Status == "Queued")
            {
                r.Status = "Stopped"; r.Active = false; r.FinishedUtc = DateTime.UtcNow; r.Error = $"Removed from the queue by {who} (queue reset).";
                if (r.HangfireJobId is not null) try { _jobs.Delete(r.HangfireJobId); } catch (Exception) { /* the job finds the run Stopped and returns */ }
                stopped++;
            }
            else if (b.IncludeRunning && !r.StopRequested) { r.StopRequested = true; stopping++; }
        }
        await _db.SaveChangesAsync(ct);
        await _svc.AuditAsync(user, null, null, null, "QueueReset", true, $"queue {scope}: {stopped} queued run(s) removed, {stopping} running run(s) asked to stop" + (b.IncludeRunning ? "" : " (running runs left alone)"));
        return (stopped, stopping);
    }

    /// <summary>Restarts the overview counters (failed runs, reclaimed space, ...) from now. Runs and their history are not changed.</summary>
    public async Task<DateTime> ResetCountersAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        await _svc.AuditAsync(user, null, null, null, CountersResetOp, true, "The overview counters count from now on. Run history is unchanged.");
        return (await CountersSinceAsync(ct))!.Value;
    }

    /// <summary>
    /// Deletes finished runs older than the given age, with their file lists. Never deleted: active runs, a dry run an active delete is working from,
    /// and anything younger than one day (so a dry run that may still be executed, or an interrupted delete that may still be continued, stays).
    /// The storage audit trail is kept in full.
    /// </summary>
    public async Task<(int Runs, int Items)> ClearHistoryAsync(AzsHistoryClearBody b, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!string.Equals(b.Confirm?.Trim(), HistoryClearConfirm, StringComparison.Ordinal)) throw new AzsException($"Type {HistoryClearConfirm} to confirm.");
        if (b.OlderThanDays is < 1 or > 3650) throw new AzsException("Keep at least the last day: choose 1 to 3650 days.");
        var kind = string.IsNullOrWhiteSpace(b.Kind) || b.Kind == "all" ? null : b.Kind.Trim();
        if (kind is not (null or "Inventory" or "Preview" or "Cleanup" or "Execute" or "Skipped")) throw new AzsException("Unknown run kind.");
        // a dry run stays usable for PreviewValidHours: never delete inside that window, whatever was asked
        var cutoff = DateTime.UtcNow.AddDays(-b.OlderThanDays);
        var validFrom = DateTime.UtcNow.AddHours(-Math.Max(24, _opt.PreviewValidHours));
        if (cutoff > validFrom) cutoff = validFrom;

        var needed = _db.AzsRuns.Where(r => r.Active && r.SourceRunId != null).Select(r => r.SourceRunId!.Value);
        var q = _db.AzsRuns.Where(r => !r.Active && (r.FinishedUtc ?? r.CreatedUtc) < cutoff && !needed.Contains(r.Id));
        q = kind switch { null => q, "Skipped" => q.Where(r => r.Status == "Skipped"), _ => q.Where(r => r.Kind == kind) };
        var ids = await q.Select(r => r.Id).ToListAsync(ct);
        int runs = 0, items = 0;
        foreach (var chunk in ids.Chunk(1000))
        {
            // one chunk is one unit: its file lists and the runs go together (the app's context retries, so the transaction runs in its strategy)
            await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var i = await _db.AzsRunItems.Where(x => chunk.Contains(x.RunId)).ExecuteDeleteAsync(ct);
                var r = await _db.AzsRuns.Where(x => chunk.Contains(x.Id) && !x.Active).ExecuteDeleteAsync(ct);
                await tx.CommitAsync(ct);
                items += i; runs += r;
            });
        }
        await _svc.AuditAsync(user, null, null, null, "HistoryCleared", true,
            $"deleted {runs} finished run(s) older than {b.OlderThanDays} day(s){(kind is null ? "" : " of kind " + kind)} with {items} file-list row(s); the audit trail is kept");
        return (runs, items);
    }
}
