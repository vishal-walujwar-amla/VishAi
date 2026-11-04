using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Operations;

/// <summary>
/// The feed behind VishAI's progress cards: operations tracked in memory (a one-click investigation, a multi-server run, an import) plus every queued or running job
/// read from its run table (data quality scan, performance review, change audit, AI tuning, DBA action, backup). Reading the tables keeps it correct when the job runs
/// in another process, and shows a job that was started before the page was opened.
/// </summary>
public static class OperationsApi
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(6);   // a row still "Running" after this is an orphan, not a live job

    public static void MapOperationsApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/ops").RequireAuthorization();

        api.MapGet("/active", async (HttpContext http, OperationTracker tracker, AppDbContext db, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await ActiveAsync(db, tracker, http.User.Identity?.Name, http.User.IsInRole("Admin"), ct));
        });
    }

    /// <summary>One entry per operation: a job that is both tracked in memory and stored in its run table appears once (the run table wins, the tracker adds live detail).</summary>
    internal static async Task<List<OpDto>> ActiveAsync(AppDbContext db, OperationTracker tracker, string? user, bool admin, CancellationToken ct)
    {
        var list = tracker.Active(user, admin);
        var jobs = await JobsAsync(db, tracker, user, admin, ct);
        list.RemoveAll(o => jobs.Any(j => j.Id == o.Id));
        list.AddRange(jobs);
        return list;
    }

    private static bool Mine(string? owner, string? user, bool admin) => admin || string.Equals(owner, user, StringComparison.OrdinalIgnoreCase);

    private static async Task<long?> TypicalAsync(IQueryable<long> durations, CancellationToken ct) => Eta.Median(await durations.Take(5).ToListAsync(ct));

    internal static OpDto Job(OperationTracker tracker, string key, string kind, string label, DateTime startedUtc, long? expected, string status, string? link, string? message = null)
    {
        var live = tracker.Find(key);                         // fine-grained progress reported by the job itself, when it runs in this process
        var elapsed = (long)Math.Max(0, (DateTime.UtcNow - startedUtc).TotalMilliseconds);
        expected ??= live?.ExpectedMs;
        var (rem, over) = status == "Queued" ? ((long?)null, false) : Eta.Compute(elapsed, expected, live?.Percent);
        return new OpDto
        {
            Id = key, Kind = kind, Label = label, State = "running", ElapsedMs = elapsed, ExpectedMs = expected, RemainingMs = rem, Overrun = over,
            Percent = live?.Percent, Step = live?.Step, Total = live?.Total, Message = live?.Message ?? (status == "Queued" ? "Waiting in the queue…" : message), Link = link
        };
    }

    private static async Task<List<OpDto>> JobsAsync(AppDbContext db, OperationTracker tracker, string? user, bool admin, CancellationToken ct)
    {
        var list = new List<OpDto>();
        var cutoff = DateTime.UtcNow - StaleAfter;

        foreach (var r in await db.InsightRuns.AsNoTracking().Where(x => (x.Status == "Queued" || x.Status == "Running") && x.CreatedUtc > cutoff).ToListAsync(ct))
        {
            if (!Mine(r.TriggeredBy, user, admin)) continue;
            var typical = await TypicalAsync(db.InsightRuns.AsNoTracking().Where(x => x.Kind == r.Kind && x.TargetId == r.TargetId && x.Status == "Completed" && x.DurationMs > 0).OrderByDescending(x => x.Id).Select(x => (long)x.DurationMs), ct)
                          ?? await TypicalAsync(db.InsightRuns.AsNoTracking().Where(x => x.Kind == r.Kind && x.Status == "Completed" && x.DurationMs > 0).OrderByDescending(x => x.Id).Select(x => (long)x.DurationMs), ct);
            var what = r.Kind == "advisor" ? "Performance review" : "Data quality scan";
            list.Add(Job(tracker, "insight:" + r.Id, r.Kind, $"{what} of {r.TargetName}{(string.IsNullOrEmpty(r.DatabaseName) ? "" : " / " + r.DatabaseName)}", r.CreatedUtc, typical, r.Status, r.Kind == "advisor" ? "/Insights/Advisor" : "/Insights/Quality"));
        }

        foreach (var r in await db.ChangeAuditRuns.AsNoTracking().Where(x => (x.Status == "Queued" || x.Status == "Running") && x.CreatedUtc > cutoff).ToListAsync(ct))
        {
            if (!Mine(r.TriggeredBy, user, admin)) continue;
            var typical = await TypicalAsync(db.ChangeAuditRuns.AsNoTracking().Where(x => x.TargetId == r.TargetId && x.Status == "Completed" && x.FinishedUtc != null).OrderByDescending(x => x.Id)
                .Select(x => (long)EF.Functions.DateDiffMillisecond(x.CreatedUtc, x.FinishedUtc!.Value)), ct);
            list.Add(Job(tracker, "audit:" + r.Id, "audit", $"Change and delete audit of {r.TargetName}{(string.IsNullOrEmpty(r.DatabaseName) ? "" : " / " + r.DatabaseName)}", r.CreatedUtc, typical, r.Status, "/Monitor/Changes"));
        }

        foreach (var r in await db.TuningRuns.AsNoTracking().Where(x => x.Status == "Running" && x.CreatedUtc > cutoff).ToListAsync(ct))
            if (Mine(r.TriggeredBy, user, admin)) list.Add(Job(tracker, "tuning:" + r.Id, "tuning", $"AI tuning analysis of {r.TargetName}", r.CreatedUtc, tracker.Typical("tuning"), "Running", "/Monitor/Tuning", "Collecting evidence and asking the model…"));

        foreach (var r in await db.DbaActionRuns.AsNoTracking().Where(x => (x.Status == "Queued" || x.Status == "Running") && x.CreatedUtc > cutoff).ToListAsync(ct))
        {
            if (!Mine(r.TriggeredBy, user, admin)) continue;
            var typical = await TypicalAsync(db.DbaActionRuns.AsNoTracking().Where(x => x.ActionKey == r.ActionKey && x.TargetId == r.TargetId && x.Status == "Succeeded" && x.DurationMs > 0).OrderByDescending(x => x.Id).Select(x => (long)x.DurationMs), ct);
            list.Add(Job(tracker, "dba:" + r.Id, "dba", $"{(string.IsNullOrWhiteSpace(r.Summary) ? r.ActionKey : r.Summary)} on {r.TargetName}", r.StartedUtc ?? r.CreatedUtc, typical, r.Status, "/Monitor"));
        }

        foreach (var r in await db.BackupRuns.AsNoTracking().Include(x => x.Job).Where(x => x.Status == "Running" && x.StartedUtc > cutoff).ToListAsync(ct))
        {
            if (!admin && !string.Equals(r.TriggeredBy, user, StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(Job(tracker, "backup:" + r.Id, "backup", $"Backup of {r.DatabaseName ?? r.Job?.DatabaseName ?? "database"}", r.StartedUtc, r.EstimatedMs, "Running", "/Backups", r.Phase));
        }

        // Znode upgrades can run for hours, so no age cutoff: HoldsLock is the truth (the run's own sweep releases dead ones). A paused run waits for a person.
        // A run that ended in the last two minutes is reported once more with its real outcome, so an open card closes as "stopped", not as "finished".
        var recent = DateTime.UtcNow.AddMinutes(-2);
        foreach (var r in await db.ZupRuns.AsNoTracking().Where(x => (x.HoldsLock && (x.Status == "Queued" || x.Status == "Running" || x.Status == "Paused")) || (!x.HoldsLock && x.FinishedUtc > recent)).ToListAsync(ct))
        {
            if (!Mine(r.CreatedBy, user, admin)) continue;
            var link = $"/ZnodeUpgrade?run={r.Id}&ref={Uri.EscapeDataString(r.ConnRef)}&db={Uri.EscapeDataString(r.DatabaseName)}";
            var label = $"Znode upgrade of {r.DatabaseName}";
            // the card's clock is execution time over every attempt: a retried run does not start again from 0:00, and waiting for a person does not count
            var started = r.Status == "Running" && r.StartedUtc is DateTime st ? st.AddMilliseconds(-r.ExecMs) : (r.StartedUtc ?? r.CreatedUtc);
            OpDto op;
            if (!r.HoldsLock)
            {
                var stopped = !r.Status.StartsWith("Completed");
                op = new OpDto { Id = "znode:" + r.Id, Kind = "znode", Label = label, Link = link, State = stopped ? "stopped" : "done",
                    ElapsedMs = r.ExecMs, Error = stopped ? r.Notification : null };
            }
            else if (r.Status == "Paused")
            {
                // nothing runs while a person decides: no spinner, no ticking clock, no "time left"
                var at = r.TotalSteps > 0 ? $" at step {Math.Min(r.CompletedSteps + 1, r.TotalSteps)} of {r.TotalSteps}" : "";
                op = new OpDto { Id = "znode:" + r.Id, Kind = "znode", Label = label, Link = link, State = "attention",
                    ElapsedMs = r.ExecMs,
                    Message = $"Stopped on an error{at}. Nothing is running: open the run and choose Retry, Skip or Stop." };
            }
            else
            {
                var msg = r.Status == "Running" && r.CancelRequested ? "Stopping: cancelling the running batch…"
                        : r.Status == "Running" && r.ActiveSeq is int a ? ZnodeUpgrade.ZupNotify.Progress(a, r.TotalSteps, r.ActiveFile ?? "") : null;
                op = Job(tracker, "znode:" + r.Id, "znode", label, started, null, r.Status == "Queued" ? "Queued" : "Running", link, msg);
                if (r.CancelRequested) { op.Message = msg; op.RemainingMs = null; op.Overrun = false; }
            }
            if (r.TotalSteps > 0) { op.Percent ??= (int)Math.Round(100.0 * r.CompletedSteps / r.TotalSteps); op.Step ??= r.CompletedSteps; op.Total ??= r.TotalSteps; }
            list.Add(op);
        }
        return list;
    }
}
