using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.Dba;

public sealed record DigestBody(string Name, bool Enabled, string Frequency, string LocalTime, string? DayOfWeek, string? TimeZoneId, int ChannelId, string Recipients, string? Environment);

/// <summary>Phase 3 endpoints: collector workers and pools, digests, Azure resource series, baselines.</summary>
internal static class DbaPhase3Api
{
    public static readonly Regex PoolName = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,59}$", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"^[^@\s,;]+@[^@\s,;]+\.[^@\s,;]+$", RegexOptions.Compiled);
    private static IResult Err(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);
    private static string Iso(DateTime? d) => d is null ? "" : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static string User(HttpContext c) => c.User.Identity?.Name ?? "unknown";
    private static bool IsAdmin(HttpContext c) => c.User.IsInRole(Roles.Admin);
    private static bool IsOperator(HttpContext c) => c.User.IsInRole(Roles.Admin) || c.User.IsInRole(Roles.Operator);

    private static async Task<(string? Error, string? Recipients)> ValidateDigest(DigestBody b, AppDbContext db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Length > 100) return ("Give the digest a name (up to 100 characters).", null);
        if (b.Frequency is not ("Daily" or "Weekly")) return ("Frequency must be Daily or Weekly.", null);
        if (!TimeOnly.TryParseExact(b.LocalTime ?? "", "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return ("Time must be HH:mm.", null);
        if (b.Frequency == "Weekly" && !Enum.TryParse<DayOfWeek>(b.DayOfWeek, true, out _)) return ("Choose the day of the week.", null);
        if (!string.IsNullOrWhiteSpace(b.TimeZoneId) && DbaTime.FindZone(b.TimeZoneId) is null) return ("Unknown time zone.", null);
        if (!string.IsNullOrWhiteSpace(b.Environment) && !DbaIntelApi.Environments.Contains(b.Environment)) return ("Unknown environment.", null);
        var ch = await db.DbaNotificationChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Id == b.ChannelId, ct);
        if (ch is null) return ("Choose a channel.", null);
        var list = b.Recipients.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (list.Length == 0) return ("Add at least one recipient.", null);
        foreach (var r in list) if (!(ch.Kind == "Email" ? Email.IsMatch(r) : PhoneNumbers.IsValid(r))) return ($"'{r}' is not a valid {(ch.Kind == "Email" ? "email address" : "phone number in international format, for example +14155550123")}.", null);
        return (null, string.Join(", ", list));
    }

    public static void Map(RouteGroupBuilder api)
    {
        // ------------------------------------------------------------------ collector workers and pools
        api.MapGet("/workers", async (AppDbContext db, IOptions<DbaOptions> opt, HttpContext http, CancellationToken ct) =>
        {
            var o = opt.Value; var now = DateTime.UtcNow; var dead = Math.Max(30, o.WorkerDeadAfterSeconds);
            var workers = await db.DbaWorkers.AsNoTracking().OrderByDescending(w => w.LastSeenUtc).ToListAsync(ct);
            var profiles = await db.DbaTargetProfiles.AsNoTracking().Where(p => p.MonitoringEnabled).ToListAsync(ct);
            var pools = profiles.GroupBy(p => string.IsNullOrWhiteSpace(p.CollectorPool) ? "default" : p.CollectorPool).Select(g =>
            {
                var live = workers.Count(w => w.LastSeenUtc >= now.AddSeconds(-dead) && DbaScheduler.PoolsOf(w.Pools).Contains(g.Key, StringComparer.OrdinalIgnoreCase));
                return new { pool = g.Key, connections = g.Count(), liveWorkers = live, served = live > 0 };
            }).OrderBy(p => p.pool).ToList();
            return Results.Ok(new
            {
                now = Iso(now), deadAfterSeconds = dead,
                workers = workers.Select(w => new { w.WorkerId, w.Role, pools = DbaScheduler.PoolsOf(w.Pools), host = w.HostName, pid = w.ProcessId, w.Version, startedUtc = Iso(w.StartedUtc), lastSeenUtc = Iso(w.LastSeenUtc), alive = w.LastSeenUtc >= now.AddSeconds(-dead), w.RunsCompleted, lastError = IsOperator(http) ? w.LastError : null }),
                pools, thisProcess = new { pools = DbaScheduler.PoolsOf(o.Pools), runsCollectors = o.RunCollectors, runsDispatcher = o.RunDispatcher }
            });
        });

        // ------------------------------------------------------------------ digests
        api.MapGet("/digests", async (AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Err("This action needs the Operator role.", 403);
            var rows = await db.DbaDigests.AsNoTracking().OrderBy(d => d.Name).ToListAsync(ct);
            var ch = await db.DbaNotificationChannels.AsNoTracking().ToDictionaryAsync(c => c.Id, c => $"{c.Name} ({c.Kind})", ct);
            return Results.Ok(rows.Select(d => new { d.Id, d.Name, d.Enabled, d.Frequency, d.LocalTime, d.DayOfWeek, d.TimeZoneId, d.ChannelId, channel = ch.GetValueOrDefault(d.ChannelId, "?"), d.Recipients, d.Environment, lastSentUtc = Iso(d.LastSentUtc), nextDueUtc = Iso(NextDue(d)) }));
        });
        api.MapPost("/digests", async (DigestBody b, AppDbContext db, HttpContext http, CancellationToken ct) => await SaveDigest(null, b, db, http, ct));
        api.MapPut("/digests/{id:int}", async (int id, DigestBody b, AppDbContext db, HttpContext http, CancellationToken ct) => await SaveDigest(id, b, db, http, ct));
        api.MapDelete("/digests/{id:int}", async (int id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Err("This action needs the Admin role.", 403);
            var d = await db.DbaDigests.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (d is null) return Err("Digest not found.", 404);
            db.DbaDigests.Remove(d);
            db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = "DigestDeleted", Entity = "digest", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = d.Name });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/digests/{id:int}/send", async (int id, AppDbContext db, DbaDigestService svc, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Err("This action needs the Operator role.", 403);
            var d = await db.DbaDigests.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (d is null) return Err("Digest not found.", 404);
            await svc.EnqueueAsync(d, DateTime.UtcNow, "manual-" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture), ct);
            db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = "DigestSentNow", Entity = "digest", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = d.Name });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true, note = "Queued: it is sent within seconds and appears in the delivery queue." });
        });
        api.MapPost("/digests/preview", async (DigestBody b, AppDbContext db, DbaDigestService svc, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Err("This action needs the Operator role.", 403);
            if (b.Frequency is not ("Daily" or "Weekly")) return Err("Frequency must be Daily or Weekly.");
            var (subject, html, text) = await svc.PreviewAsync(new DbaDigest { Name = string.IsNullOrWhiteSpace(b.Name) ? "Summary" : b.Name, Frequency = b.Frequency, Environment = string.IsNullOrWhiteSpace(b.Environment) ? null : b.Environment }, DateTime.UtcNow, ct);
            return Results.Ok(new { subject, html, text });
        });

        // ------------------------------------------------------------------ Azure resources
        api.MapGet("/targets/{id:int}/azure", async (int id, int? hours, AppDbContext db, DbaPolicyService policies, CancellationToken ct) =>
        {
            var h = Math.Clamp(hours ?? 24, 1, 72); var now = DateTime.UtcNow; var since = now.AddHours(-h);
            var profile = await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == id, ct);
            if (profile is null) return Err("Connection not found.", 404);
            var info = await db.DbaTargetInfos.AsNoTracking().FirstOrDefaultAsync(i => i.TargetId == id, ct);
            if (info is null || !(PlatformClass.IsAzureSqlDatabaseFamily(info.PlatformClass) || info.PlatformClass == PlatformClass.ManagedInstance))
                return Results.Ok(new { applicable = false, reason = DbaCapabilityMatrix.NotApplicableReason(Collectors.AzureResources, info?.PlatformClass ?? PlatformClass.Unknown) });
            var pol = (await policies.ResolverAsync<AzurePolicy>(PolicyKeys.Azure, id, profile.Environment, ct))(null);
            var rows = await db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == id && m.CollectedUtc >= since && (m.Metric == "az.db" || m.Metric == "az.pool" || m.Metric == "az.mi")).OrderBy(m => m.CollectedUtc).ToListAsync(ct);
            object Pts(IEnumerable<AzPoint> pts, Func<AzPoint, double?> f) => pts.Where(p => f(p).HasValue).Select(p => new { t = Iso(p.EndUtc), v = Math.Round(f(p)!.Value, 1) }).ToList();
            var items = rows.GroupBy(r => (r.Metric, r.Scope)).Select(g =>
            {
                var pts = g.Select(r => AzureEvaluator.FromJson(r.Scope, r.CollectedUtc, r.Extra)).Where(x => x is not null).Select(x => x!).OrderBy(x => x.EndUtc).ToList();
                var last = pts[^1]; var (spct, sknown) = AzureEvaluator.StoragePercent(last);
                return new
                {
                    scope = g.Key.Scope, kind = g.Key.Metric == "az.pool" ? "Pool" : g.Key.Metric == "az.mi" ? "Instance" : "Database", sku = last.Sku, latestUtc = Iso(last.EndUtc),
                    latest = new { last.Cpu, last.DataIo, last.LogWrite, last.Workers, last.Sessions, storagePct = sknown ? Math.Round(spct!.Value, 1) : (double?)null, storageUsedGb = last.StorageUsedMb / 1024.0, storageLimitGb = last.StorageLimitMb / 1024.0 },
                    series = new { cpu = Pts(pts, p => p.Cpu), dataIo = Pts(pts, p => p.DataIo), logWrite = Pts(pts, p => p.LogWrite), workers = Pts(pts, p => p.Workers), sessions = Pts(pts, p => p.Sessions) }
                };
            }).OrderByDescending(x => x.latest.Cpu ?? 0).ToList();
            // scale operations and state changes: the history of each database's service objective
            var snaps = await db.DbaConfigSnapshots.AsNoTracking().Where(s => s.TargetId == id && s.Kind == "AzureDb").OrderBy(s => s.CollectedUtc).ToListAsync(ct);
            var changes = new List<object>();
            foreach (var g in snaps.GroupBy(s => s.ScopeName))
            {
                DbaConfigSnapshot? prev = null;
                foreach (var s in g)
                {
                    if (prev is not null) changes.Add(new { atUtc = Iso(s.CollectedUtc), database = g.Key, from = prev.Json, to = s.Json });
                    prev = s;
                }
            }
            return Results.Ok(new
            {
                applicable = true, hours = h, thresholds = new { pol.CpuWarnPct, pol.CpuCritPct, pol.IoWarnPct, pol.IoCritPct, pol.WorkersWarnPct, pol.WorkersCritPct, pol.SessionsWarnPct, pol.SessionsCritPct, pol.StorageWarnPct, pol.StorageCritPct },
                platform = info.PlatformClass, connectedDatabase = info.ConnectedDatabase,
                note = "Azure's resource statistics arrive in five-minute readings a few minutes behind real time.", items, history = changes.OrderByDescending(c => ((dynamic)c).atUtc).Take(50),
                databases = await db.DbaDatabases.AsNoTracking().Where(d => d.TargetId == id && d.State != "DROPPED").OrderBy(d => d.Name).Select(d => new { d.Name, d.State, included = d.Included }).ToListAsync(ct)
            });
        });
    }

    /// <summary>The next scheduled moment after now: schedule instants are one period apart, so the latest one at or before now + one period is it.</summary>
    internal static DateTime? NextDue(DbaDigest d, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var next = DbaDigestService.LatestDue(d, now.Add(d.Frequency == "Weekly" ? TimeSpan.FromDays(7) : TimeSpan.FromDays(1)));
        return next is { } n && n > now ? n : null;
    }

    private static async Task<IResult> SaveDigest(int? id, DigestBody b, AppDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!IsAdmin(http)) return Err("This action needs the Admin role.", 403);
        var (error, recipients) = await ValidateDigest(b, db, ct);
        if (error is not null) return Err(error);
        DbaDigest? row = null;
        if (id is { } did) { row = await db.DbaDigests.FirstOrDefaultAsync(x => x.Id == did, ct); if (row is null) return Err("Digest not found.", 404); }
        else db.DbaDigests.Add(row = new DbaDigest { CreatedBy = http.User.Identity?.Name });
        row.Name = b.Name.Trim(); row.Enabled = b.Enabled; row.Frequency = b.Frequency; row.LocalTime = b.LocalTime; row.DayOfWeek = b.Frequency == "Weekly" ? b.DayOfWeek : null; row.TimeZoneId = string.IsNullOrWhiteSpace(b.TimeZoneId) ? null : b.TimeZoneId;
        row.ChannelId = b.ChannelId; row.Recipients = recipients!; row.Environment = string.IsNullOrWhiteSpace(b.Environment) ? null : b.Environment;
        // A digest that has just been created or rescheduled waits for its next time: it does not fire immediately for a moment that has already passed.
        row.LastDueUtc = DbaDigestService.LatestDue(row, DateTime.UtcNow);
        db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = id is null ? "DigestCreated" : "DigestChanged", Entity = "digest", EntityId = id?.ToString(CultureInfo.InvariantCulture), Detail = $"{row.Name}; {row.Frequency} {row.LocalTime}" });
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { id = row.Id });
    }
}
