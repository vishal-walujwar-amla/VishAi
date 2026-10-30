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
            var user = http.User.Identity?.Name; var admin = http.User.IsInRole("Admin");
            var list = tracker.Active(user, admin);
            var jobs = await JobsAsync(db, tracker, user, admin, ct);
            list.RemoveAll(o => jobs.Any(j => j.Id == o.Id));      // the run table is the truth for a job that is also tracked in memory
            list.AddRange(jobs);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(list);
        });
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
        return list;
    }
}
