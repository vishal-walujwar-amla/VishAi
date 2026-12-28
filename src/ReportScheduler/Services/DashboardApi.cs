using System.Security.Claims;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Pages;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services;

/// <summary>
/// <c>GET /api/dashboard</c>: the dashboard's numbers, read live from the application database and the fleet poller. A section is only
/// included when the person may open the module it summarises (same rule as the menu), and each section reports its own state:
/// <c>ok</c>, <c>unavailable</c> (nothing to show yet, with the reason) or <c>error</c>. Nothing is estimated or made up.
/// </summary>
public static class DashboardApi
{
    public static void MapDashboardApi(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/dashboard", async (HttpContext http, AppDbContext db, ScheduleManager schedules, FleetState fleet, ILoggerFactory logs, CancellationToken ct) =>
        {
            var user = http.User; var log = logs.CreateLogger("Dashboard");
            bool Can(string url) => NavCatalog.All.FirstOrDefault(t => t.Url == url) is { } t && NavCatalog.CanSee(user, t);
            var now = DateTime.UtcNow; var since = now.AddHours(-24);
            var result = new Dictionary<string, object?> { ["generatedUtc"] = now };

            async Task Section(string key, Func<Task<object>> read)
            {
                try { result[key] = await read(); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { log.LogWarning(ex, "Dashboard section {Section} failed", key); result[key] = new { status = "error", message = "This section could not be loaded. Try Refresh." }; }
            }

            if (Can("/Reports"))
                await Section("reports", async () =>
                {
                    var total = await db.Reports.CountAsync(ct);
                    var enabled = await db.Reports.CountAsync(r => r.IsEnabled, ct);
                    var runs24 = await db.ReportRuns.Where(r => r.StartedUtc >= since).GroupBy(r => r.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
                    var recent = await db.ReportRuns.AsNoTracking().OrderByDescending(r => r.StartedUtc).Take(6)
                        .Select(r => new { name = r.Report != null ? r.Report.Name : "(deleted report)", r.Status, r.StartedUtc, r.RowsReturned, r.DurationMs }).ToListAsync(ct);
                    var info = schedules.GetRecurringInfo();
                    var upcoming = (await db.Reports.AsNoTracking().Where(r => r.IsEnabled).Select(r => new { r.Id, r.Name, Db = r.TargetDatabase != null ? r.TargetDatabase.Name : null }).ToListAsync(ct))
                        .Select(r => new { r.Name, database = r.Db, nextUtc = info.TryGetValue(r.Id, out RecurringJobDto? j) ? j.NextExecution : null })
                        .Where(r => r.nextUtc is not null).OrderBy(r => r.nextUtc).Take(5).ToList();
                    return new
                    {
                        status = "ok", total, enabled,
                        succeeded24h = runs24.Where(x => x.Key == "Success").Sum(x => x.N), failed24h = runs24.Where(x => x.Key == "Failed").Sum(x => x.N),
                        recent, upcoming
                    };
                });

            if (Can("/Backups"))
                await Section("backups", async () =>
                {
                    var jobs = await db.BackupJobs.CountAsync(ct);
                    var running = await db.BackupRuns.CountAsync(r => r.Status == "Running" && r.StartedUtc > now.AddHours(-26), ct);
                    var failed = await db.BackupRuns.CountAsync(r => r.Status == "Failed" && r.StartedUtc >= since, ct);
                    var ok = await db.BackupRuns.CountAsync(r => r.Status == "Success" && r.StartedUtc >= since, ct);
                    var last = await db.BackupRuns.AsNoTracking().Where(r => r.Status == "Success").OrderByDescending(r => r.StartedUtc)
                        .Select(r => new { r.StartedUtc, r.DatabaseName, job = r.Job != null ? r.Job.Name : null }).FirstOrDefaultAsync(ct);
                    var recent = await db.BackupRuns.AsNoTracking().OrderByDescending(r => r.StartedUtc).Take(5)
                        .Select(r => new { job = r.Job != null ? r.Job.Name : "(deleted job)", r.DatabaseName, r.Status, r.StartedUtc, r.SizeBytes }).ToListAsync(ct);
                    return new { status = "ok", jobs, running, failed24h = failed, succeeded24h = ok, lastSuccess = last, recent };
                });

            if (Can("/Monitor"))
            {
                await Section("monitoring", () =>
                {
                    var all = fleet.All.ToList();
                    if (all.Count == 0) return Task.FromResult<object>(new { status = "unavailable", message = "No servers are monitored yet. Register a server and switch monitoring on." });
                    var polled = all.Where(s => s.LastPolledUtc is not null).ToList();
                    if (polled.Count == 0) return Task.FromResult<object>(new { status = "unavailable", message = "Waiting for the first health poll.", servers = all.Count });
                    int Count(string st) => all.Count(s => s.State == st);
                    var rank = new Dictionary<string, int> { ["crit"] = 0, ["offline"] = 1, ["warn"] = 2, ["pending"] = 3, ["ok"] = 4 };
                    var attention = all.Where(s => s.State is "crit" or "offline" or "warn").OrderBy(s => rank.GetValueOrDefault(s.State, 5)).ThenBy(s => s.Name).Take(6)
                        .Select(s => new { s.Id, s.Name, s.State, reason = s.Error is { Length: > 0 } ? "Not reachable" : s.Alerts.FirstOrDefault() }).ToList();
                    return Task.FromResult<object>(new
                    {
                        status = "ok", servers = all.Count, ok = Count("ok"), warn = Count("warn"), crit = Count("crit"), offline = Count("offline"), pending = Count("pending"),
                        vpn = Count("vpn"), vpnZones = all.Where(s => s.State == "vpn" && s.Zone is not null).Select(s => s.Zone!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(z => z).ToList(),
                        lastPollUtc = polled.Max(s => s.LastPolledUtc), attention
                    });
                });
                if (Can("/Monitor/Alerts"))
                    await Section("alerts", async () =>
                    {
                        var open = db.MonitorAlerts.Where(a => a.ClosedUtc == null && a.ClearedUtc == null);
                        var counts = await open.GroupBy(a => a.Severity).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
                        var unacked = await open.CountAsync(a => a.AckedUtc == null, ct);
                        var recent = await open.AsNoTracking().OrderByDescending(a => a.Severity == "crit").ThenByDescending(a => a.OpenedUtc).Take(6)
                            .Select(a => new { a.Id, a.Title, target = a.TargetName, a.Severity, a.OpenedUtc, acked = a.AckedUtc != null }).ToListAsync(ct);
                        return new { status = "ok", open = counts.Sum(c => c.N), crit = counts.Where(c => c.Key == "crit").Sum(c => c.N), warn = counts.Where(c => c.Key == "warn").Sum(c => c.N), unacked, recent };
                    });
            }

            if (Can("/Dba/Incidents"))
                await Section("dba", async () =>
                {
                    var open = db.DbaIncidents.Where(i => i.Status != "Resolved");
                    var counts = await open.GroupBy(i => i.Severity).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
                    var recent = await open.AsNoTracking().OrderByDescending(i => i.LastSeenUtc).Take(5).Select(i => new { i.Id, i.Title, i.Severity, i.Status, i.DatabaseName, i.LastSeenUtc }).ToListAsync(ct);
                    return new { status = "ok", open = counts.Sum(c => c.N), critical = counts.Where(c => c.Key is "Critical" or "Emergency").Sum(c => c.N), recent };
                });

            if (Can("/Databases") || Can("/Monitor"))
                await Section("servers", async () => new { status = "ok", registered = await db.TargetDatabases.CountAsync(ct) });

            return Results.Json(result);
        }).RequireAuthorization();
}
