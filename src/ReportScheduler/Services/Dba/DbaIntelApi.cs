using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.Dba;

public sealed record ProfileBody(bool MonitoringEnabled, string? Environment, string? Customer, string? Region, string? Application, string? ScheduleTimeZoneId, string? ServerTimeZoneId,
    string? DeploymentOverride, string? IncludeDatabases, string? ExcludeDatabases, string? Notes, string? CollectorPool = null);
public sealed record CollectBody(string? Collector);
public sealed record AckBody(string? Comment);
public sealed record CommentBody(string? Text);
public sealed record SuppressBody(DateTime? UntilUtc, string? Reason);
public sealed record PolicyBody(string Key, string Scope, int? TargetId, string? Database, string? Environment, JsonObject? Overrides);
public sealed record ChannelBody(string Kind, string Name, bool Enabled, JsonObject? Config, string? Secret);
public sealed record RouteBody(string Name, bool Enabled, int Priority, string MinSeverity, string? Environment, int? TargetId, string? DatabasePattern, string? RuleIdPattern, int ChannelId, string Recipients,
    bool SendRecovery, int ReminderMinutes, int EscalateAfterMinutes, string? EscalationRecipients);
public sealed record TestBody(string? Recipient);
public sealed record MaintenanceBody(string Name, string Scope, string? ScopeKey, string Kind, DateTime? StartUtc, DateTime? EndUtc, string? WeeklyDays, string? WeeklyStartLocal, int? DurationMinutes, string? TimeZoneId, string Reason);

/// <summary>JSON endpoints behind the DBA Intelligence pages. All require sign-in; writes also need the custom header (CSRF guard) and the right role.</summary>
public static class DbaIntelApi
{
    public static readonly string[] Environments = { "Production", "Staging", "Test", "Development", "DR" };
    private static readonly Regex Email = new(@"^[^@\s,;]+@[^@\s,;]+\.[^@\s,;]+$", RegexOptions.Compiled);
    private static readonly Regex Phone = new(@"^\+[1-9]\d{6,14}$", RegexOptions.Compiled);
    private static IResult Err(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);
    private static string User(HttpContext c) => c.User.Identity?.Name ?? "unknown";
    private static bool IsAdmin(HttpContext c) => c.User.IsInRole(Roles.Admin);
    private static bool IsOperator(HttpContext c) => c.User.IsInRole(Roles.Admin) || c.User.IsInRole(Roles.Operator);
    private static IResult Forbid(string need) => Err($"This action needs the {need} role.", 403);

    private static (int Page, int Size) Paging(int? page, int? size) => (Math.Max(1, page ?? 1), Math.Clamp(size ?? 50, 1, 200));
    private static object Paged<T>(IEnumerable<T> items, int total, int page, int size) => new { items, total, page, pageSize = size };
    private static string Iso(DateTime? d) => d is null ? "" : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static void MapDbaIntelApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/dba").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Err("Missing request header.");
            return await next(ctx);
        });

        // ------------------------------------------------------------------ overview + targets
        api.MapGet("/overview", async (AppDbContext db, DbaStatusService status, DbaPolicyService policies, HttpContext http, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var targets = await db.TargetDatabases.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct);
            var ids = targets.Select(t => t.Id).ToList();
            var st = await status.ComputeAsync(ids, now, ct);
            var profiles = await db.DbaTargetProfiles.AsNoTracking().Where(p => ids.Contains(p.TargetId)).ToDictionaryAsync(p => p.TargetId, ct);
            var infos = await db.DbaTargetInfos.AsNoTracking().Where(i => ids.Contains(i.TargetId)).ToDictionaryAsync(i => i.TargetId, ct);
            var rows = targets.Select(t =>
            {
                profiles.TryGetValue(t.Id, out var p); infos.TryGetValue(t.Id, out var i); var s = st[t.Id];
                return new
                {
                    id = t.Id, name = t.Name, group = t.MonitorGroup, monitored = p?.MonitoringEnabled == true, environment = p?.Environment ?? "Production", platform = i?.PlatformClass, platformLabel = i is null ? null : PlatformClass.Label(i.PlatformClass),
                    status = s.Status, reasons = s.Reasons.Take(4), openIncidents = s.OpenIncidents, worstSeverity = s.WorstSeverity
                };
            }).ToList();
            var byStatus = rows.GroupBy(r => r.status).ToDictionary(g => g.Key, g => g.Count());
            var active = await db.DbaIncidents.AsNoTracking().Where(i => i.Status != IncidentStatus.Resolved).Select(i => new { i.Severity, i.Status }).ToListAsync(ct);
            var outbox = await db.DbaOutbox.AsNoTracking().GroupBy(o => o.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
            var banners = new List<object>();
            var global = await policies.EffectiveAsync<BackupPolicy>(PolicyKeys.Backup, null, null, null, ct);
            if (rows.Any(r => r.monitored && r.platform is PlatformClass.OnPrem or PlatformClass.AzureVm) && !global.FullTimeConfirmed)
                banners.Add(new { kind = "warning", text = $"The full-backup time in the policy ({global.FullDay} {global.FullTime}) is an unconfirmed default. Check it against the real backup job, then mark it confirmed in Policies." });
            if (await db.DbaNotificationChannels.AsNoTracking().CountAsync(c => c.Enabled, ct) == 0)
                banners.Add(new { kind = "info", text = "No notification channel is set up yet: incidents are recorded but nobody is told. Add an email channel and a routing rule in Notifications." });
            var failed = outbox.Where(o => o.Key is "Failed" or "DeadLetter").Sum(o => o.N);
            if (failed > 0) banners.Add(new { kind = "danger", text = $"{failed} notification(s) could not be delivered. They stay visible in Notifications until they are sent or retried." });
            return Results.Ok(new
            {
                now = Iso(now), role = IsAdmin(http) ? "Admin" : IsOperator(http) ? "Operator" : "Viewer",
                summary = new { total = rows.Count, monitored = rows.Count(r => r.monitored), byStatus },
                incidents = new { open = active.Count, critical = active.Count(i => i.Severity is "Critical" or "Emergency"), warning = active.Count(i => i.Severity == "Warning"), acknowledged = active.Count(i => i.Status == IncidentStatus.Acknowledged), suppressed = active.Count(i => i.Status == IncidentStatus.Suppressed) },
                outbox = new { pending = outbox.Where(o => o.Key is "Pending" or "Sending").Sum(o => o.N), failed = outbox.Where(o => o.Key == "Failed").Sum(o => o.N), deadLetter = outbox.Where(o => o.Key == "DeadLetter").Sum(o => o.N) },
                banners, targets = rows
            });
        });

        api.MapGet("/targets", async (string? q, string? environment, string? status, bool? monitored, int? page, int? pageSize, AppDbContext db, DbaStatusService st, CancellationToken ct) =>
        {
            var (pg, size) = Paging(page, pageSize);
            var targets = await db.TargetDatabases.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct);
            var ids = targets.Select(t => t.Id).ToList();
            var statuses = await st.ComputeAsync(ids, DateTime.UtcNow, ct);
            var profiles = await db.DbaTargetProfiles.AsNoTracking().Where(p => ids.Contains(p.TargetId)).ToDictionaryAsync(p => p.TargetId, ct);
            var infos = await db.DbaTargetInfos.AsNoTracking().Where(i => ids.Contains(i.TargetId)).ToDictionaryAsync(i => i.TargetId, ct);
            var rows = targets.Select(t => { profiles.TryGetValue(t.Id, out var p); infos.TryGetValue(t.Id, out var i); return (t, p, i, s: statuses[t.Id]); })
                .Where(x => string.IsNullOrWhiteSpace(q) || x.t.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || (x.p?.Customer ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || (x.p?.Application ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                .Where(x => string.IsNullOrWhiteSpace(environment) || string.Equals(x.p?.Environment ?? "Production", environment, StringComparison.OrdinalIgnoreCase))
                .Where(x => string.IsNullOrWhiteSpace(status) || x.s.Status == status)
                .Where(x => monitored is null || (x.p?.MonitoringEnabled == true) == monitored).ToList();
            var items = rows.Skip((pg - 1) * size).Take(size).Select(x => new
            {
                id = x.t.Id, name = x.t.Name, monitored = x.p?.MonitoringEnabled == true, environment = x.p?.Environment ?? "Production", customer = x.p?.Customer, region = x.p?.Region, application = x.p?.Application,
                platform = x.i?.PlatformClass, platformLabel = x.i is null ? null : PlatformClass.Label(x.i.PlatformClass), version = x.i?.ProductVersion, status = x.s.Status, reasons = x.s.Reasons.Take(3), openIncidents = x.s.OpenIncidents
            });
            return Results.Ok(Paged(items, rows.Count, pg, size));
        });

        api.MapGet("/targets/{id:int}", async (int id, AppDbContext db, DbaStatusService st, DbaEvaluationService eval, DbaPolicyService policies, CancellationToken ct) =>
        {
            var t = await db.TargetDatabases.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.IsActive, ct);
            if (t is null) return Err("Connection not found.", 404);
            var now = DateTime.UtcNow;
            var profile = await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == id, ct) ?? new DbaTargetProfile { TargetId = id, MonitoringEnabled = false };
            var info = await db.DbaTargetInfos.AsNoTracking().FirstOrDefaultAsync(i => i.TargetId == id, ct);
            var status = (await st.ComputeAsync(new[] { id }, now, ct))[id];
            var caps = await db.DbaCapabilities.AsNoTracking().Where(c => c.TargetId == id).OrderBy(c => c.Key).ToListAsync(ct);
            var findings = await db.DbaFindings.AsNoTracking().Where(f => f.TargetId == id && f.Active).OrderByDescending(f => f.Severity == "Emergency" ? 3 : f.Severity == "Critical" ? 2 : f.Severity == "Warning" ? 1 : 0).ThenBy(f => f.RuleId).ToListAsync(ct);
            var incidents = await db.DbaIncidents.AsNoTracking().Where(i => i.TargetId == id).OrderByDescending(i => i.Status != "Resolved").ThenByDescending(i => i.OpenedUtc).Take(25).ToListAsync(ct);

            var serverZone = DbaTime.FindZone(profile.ServerTimeZoneId); var offset = info?.ServerUtcOffsetMinutes ?? 0;
            var scheduleZone = DbaTime.FindZone(profile.ScheduleTimeZoneId) ?? serverZone;
            var times = new
            {
                utc = Iso(now),
                server = DbaTime.Describe(now, serverZone, offset), serverZoneConfigured = serverZone is not null,
                schedule = DbaTime.Describe(now, scheduleZone, offset), scheduleZoneName = scheduleZone?.Id ?? "server time",
                machine = DbaTime.Describe(now, TimeZoneInfo.Local, 0), machineZone = TimeZoneInfo.Local.Id,
                warning = serverZone is null && info is not null ? "The SQL Server time zone is not configured: backup times from msdb use a fixed UTC offset, so times from the other half of the year can be an hour off after a daylight-saving change. Set it in Settings." : null
            };

            object? backups = null;
            var hosted = info is not null && DbaEvaluationService.BackupPlatform(info.PlatformClass) && profile.MonitoringEnabled;     // SQL Server you host, and Azure SQL Database
            var azureSpace = info is not null && PlatformClass.IsAzureSqlDatabaseFamily(info.PlatformClass);
            if (hosted)
            {
                var a = await policies.EffectiveAsync<AlertingPolicy>(PolicyKeys.Alerting, id, profile.Environment, null, ct);
                var be = await eval.EvaluateBackupsAsync(id, profile, info!, a, now, ignoreStale: true, ct);
                backups = be is null ? new { available = false, note = "No backup history has been collected yet." } : new
                {
                    available = true, stale = be.Stale, complete = be.HistoryComplete, collectedUtc = Iso(be.LastOk?.StartedUtc), horizonUtc = Iso(be.HistoryHorizonUtc),
                    databases = be.Databases.Select(x => new
                    {
                        name = x.Database.Name, state = x.Database.State, recoveryModel = x.Database.RecoveryModel, isSystem = x.Database.IsSystem, included = x.Database.Included,
                        applicable = x.Result.Applicable, notApplicableReason = x.Result.NotApplicableReason, verdict = x.Result.Verdict, schedule = x.Result.ScheduleCompliance, chain = x.Result.ChainEvidence,
                        diffBase = x.Result.DifferentialBase, media = x.Result.MediaAccessibility, verification = x.Result.Verification, restoreTest = x.Result.LastRestoreTest,
                        freshness = x.Result.Freshness.Select(f => new { f.Kind, last = Iso(f.LastFinishUtc), f.AgeMinutes, f.IntervalMinutes, f.Never, f.Breached, f.AlertBreached }),
                        issues = x.Result.Issues.Select(i => new { i.RuleId, i.Kind, i.Status, i.Severity, i.Title, i.Summary })
                    })
                };
            }

            object? volumes = null;
            if (hosted)
            {
                var pol = (await policies.ResolverAsync<DiskPolicy>(PolicyKeys.Disk, id, profile.Environment, ct))(null);
                if (azureSpace) pol = DbaEvaluationService.AzureSpacePolicy(pol);
                var since = now.AddDays(-14);
                var samples = await db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == id && m.Metric == "disk.volume" && m.CollectedUtc >= since).OrderBy(m => m.CollectedUtc).ToListAsync(ct);
                var prior = findings.Where(f => f.RuleId is RuleIds.DiskUtilization or RuleIds.DiskFreeSpace).ToList();
                volumes = samples.GroupBy(s => s.Scope).Select(g =>
                {
                    var last = g.Last(); var hist = g.Take(g.Count() - 1).Select(s => new VolumeSample(s.Scope, s.Value, s.Value2 ?? 0, s.CollectedUtc)).ToList();
                    var r = DiskEvaluator.Evaluate(new VolumeSample(g.Key, last.Value, last.Value2 ?? 0, last.CollectedUtc), hist, pol, prior.Where(f => f.ObjectName == g.Key).Select(f => f.Severity).OrderByDescending(DbaSeverity.Rank).FirstOrDefault());
                    var every = Math.Max(1, g.Count() / 60);
                    return new
                    {
                        mount = g.Key, totalGb = r.TotalGb, freeGb = r.FreeGb, usedPct = r.UsedPct, status = r.Status, severity = r.Severity, growthGbPerDay = r.GrowthGbPerDay, daysToFull = r.DaysToFull, forecastNote = r.ForecastNote,
                        collectedUtc = Iso(last.CollectedUtc), roles = last.Extra is null ? null : JsonNode.Parse(last.Extra), history = g.Where((_, i) => i % every == 0).Select(s => new { t = Iso(s.CollectedUtc), used = Math.Round((s.Value - (s.Value2 ?? 0)) / Math.Max(s.Value, 1) * 100, 1) })
                    };
                }).OrderByDescending(v => v.usedPct).ToList();
            }

            return Results.Ok(new
            {
                id, name = t.Name, group = t.MonitorGroup, profile = new { profile.MonitoringEnabled, profile.Environment, profile.Customer, profile.Region, profile.Application, profile.ScheduleTimeZoneId, profile.ServerTimeZoneId, profile.DeploymentOverride, profile.IncludeDatabases, profile.ExcludeDatabases, profile.Notes, profile.CollectorPool },
                info = info is null ? null : new { info.PlatformClass, platformLabel = PlatformClass.Label(info.PlatformClass), info.EngineEdition, info.Edition, info.ProductVersion, info.CompatibilityLevel, info.ServiceTier, info.ServiceObjective, info.ElasticPool, info.CpuCount, info.MemoryMb, info.IsHadrEnabled, discoveredUtc = Iso(info.DiscoveredUtc), info.Error },
                status = new { status.Status, status.Reasons, status.Collectors, status.OpenIncidents }, times, capabilities = caps.Select(c => new { c.Key, label = Cap.Label(c.Key), c.Status, c.Detail, c.Remediation, checkedUtc = Iso(c.CheckedUtc) }),
                backups, volumes,
                findings = findings.Select(f => new { f.Id, f.RuleId, f.DatabaseName, f.ObjectName, f.Severity, f.Status, f.Confidence, f.Title, f.Summary, firstSeenUtc = Iso(f.FirstSeenUtc), lastSeenUtc = Iso(f.LastSeenUtc), f.IncidentId }),
                incidents = incidents.Select(i => new { i.Id, i.Title, i.Severity, i.Status, i.DatabaseName, openedUtc = Iso(i.OpenedUtc), resolvedUtc = Iso(i.ResolvedUtc) })
            });
        });

        api.MapPut("/targets/{id:int}/profile", async (int id, ProfileBody b, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Forbid("Admin");
            if (!await db.TargetDatabases.AnyAsync(t => t.Id == id, ct)) return Err("Connection not found.", 404);
            var env = string.IsNullOrWhiteSpace(b.Environment) ? "Production" : b.Environment!.Trim();
            if (!Environments.Contains(env, StringComparer.OrdinalIgnoreCase)) return Err("Environment must be one of: " + string.Join(", ", Environments) + ".");
            env = Environments.First(e => string.Equals(e, env, StringComparison.OrdinalIgnoreCase));
            foreach (var z in new[] { b.ScheduleTimeZoneId, b.ServerTimeZoneId })
                if (!string.IsNullOrWhiteSpace(z) && DbaTime.FindZone(z) is null) return Err($"Unknown time zone '{z}'. Use a Windows id (India Standard Time) or an IANA id (Asia/Kolkata).");
            if (!string.IsNullOrWhiteSpace(b.DeploymentOverride) && b.DeploymentOverride is not (PlatformClass.OnPrem or PlatformClass.AzureVm)) return Err("Deployment override must be OnPremSqlServer or AzureVm.");
            foreach (var (label, v) in new[] { ("Customer", b.Customer), ("Region", b.Region), ("Application", b.Application) }) if ((v?.Length ?? 0) > 100) return Err($"{label} is too long (100 characters).");
            if ((b.IncludeDatabases?.Length ?? 0) > 1000 || (b.ExcludeDatabases?.Length ?? 0) > 1000) return Err("Database patterns are too long (1000 characters).");
            if ((b.Notes?.Length ?? 0) > 2000) return Err("Notes are too long (2000 characters).");
            if (!string.IsNullOrWhiteSpace(b.CollectorPool) && !DbaPhase3Api.PoolName.IsMatch(b.CollectorPool.Trim())) return Err("The collector pool is a short name of letters, digits, dash and underscore (for example default or dc2).");

            var row = await db.DbaTargetProfiles.FirstOrDefaultAsync(p => p.TargetId == id, ct);
            var wasEnabled = row?.MonitoringEnabled ?? false;
            if (row is null) db.DbaTargetProfiles.Add(row = new DbaTargetProfile { TargetId = id });
            row.MonitoringEnabled = b.MonitoringEnabled; row.Environment = env; row.Customer = Clean(b.Customer); row.Region = Clean(b.Region); row.Application = Clean(b.Application);
            row.ScheduleTimeZoneId = Clean(b.ScheduleTimeZoneId); row.ServerTimeZoneId = Clean(b.ServerTimeZoneId); row.DeploymentOverride = Clean(b.DeploymentOverride);
            row.IncludeDatabases = Clean(b.IncludeDatabases); row.ExcludeDatabases = Clean(b.ExcludeDatabases); row.Notes = Clean(b.Notes); row.CollectorPool = string.IsNullOrWhiteSpace(b.CollectorPool) ? "default" : b.CollectorPool.Trim(); row.UpdatedUtc = DateTime.UtcNow; row.UpdatedBy = User(http);
            db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = wasEnabled == b.MonitoringEnabled ? "TargetProfileChanged" : b.MonitoringEnabled ? "MonitoringEnabled" : "MonitoringDisabled", Entity = "target", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = $"environment={env}; scheduleZone={row.ScheduleTimeZoneId}; serverZone={row.ServerTimeZoneId}; deployment={row.DeploymentOverride}" });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/targets/{id:int}/collect", async (int id, CollectBody b, AppDbContext db, DbaCollectionService collect, DbaEvaluationService eval, Microsoft.Extensions.Options.IOptions<DbaOptions> dbaOpt, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var profile = await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == id, ct);
            if (profile is not { MonitoringEnabled: true }) return Err("Switch monitoring on for this connection first.");
            var which = string.IsNullOrWhiteSpace(b.Collector) || b.Collector == "all" ? new[] { Collectors.Inventory }.Concat(Collectors.All.Where(c => c != Collectors.Inventory)).ToArray() : new[] { b.Collector! };
            if (which.Any(w => !Collectors.All.Contains(w))) return Err("Unknown collector.");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(120));
            var runs = new List<object>();
            await DbaScheduler.EnsureScheduleRowsAsync(db, DateTime.UtcNow, ct);
            var worker = $"manual:{User(http)}";
            foreach (var c in which)
            {
                // The same lease the scheduler uses: a manual run never overlaps a scheduled one for the same check.
                if (!DbaScheduler.PoolsOf(dbaOpt.Value.Pools).Contains(string.IsNullOrWhiteSpace(profile.CollectorPool) ? "default" : profile.CollectorPool, StringComparer.OrdinalIgnoreCase) || !dbaOpt.Value.RunCollectors)
                {
                    // This process does not serve the connection's pool (it may not even reach the server): ask the worker that does, by making the check due now.
                    var due = await db.DbaCollectorSchedules.FirstOrDefaultAsync(s => s.TargetId == id && s.Collector == c, ct);
                    if (due is not null) { due.NextDueUtc = DateTime.UtcNow; await db.SaveChangesAsync(ct); }
                    runs.Add(new { Collector = c, Status = "Queued", Rows = 0, DurationMs = 0, Completeness = "None", Error = $"This connection is served by collector pool '{profile.CollectorPool}'. The check is due now and the worker for that pool will run it within a few seconds." });
                    continue;
                }
                if (!await DbaScheduler.TryClaimAsync(db, worker, id, c, DateTime.UtcNow, dbaOpt.Value.LeaseSeconds, ct)) { runs.Add(new { Collector = c, Status = "Busy", Rows = 0, DurationMs = 0, Completeness = "None", Error = "This check is already running; try again in a moment." }); continue; }
                var run = await collect.RunAsync(id, c, cts.Token);
                await DbaScheduler.FinishScheduleAsync(db, id, c, run, DateTime.UtcNow, dbaOpt.Value, ct);
                foreach (var f in DbaEvaluationService.FamiliesAfter(c)) await eval.EvaluateAsync(id, f, DateTime.UtcNow, cts.Token);
                runs.Add(new { run.Collector, run.Status, run.Rows, run.DurationMs, run.Completeness, run.Error });
            }
            db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = "CollectRequested", Entity = "target", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = string.Join(",", which) });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { runs });
        });

        api.MapGet("/targets/{id:int}/backups", async (int id, string? database, string? kind, bool? problemsOnly, int? take, AppDbContext db, DbaEvaluationService eval, DbaPolicyService policies, CancellationToken ct) =>
        {
            var profile = await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == id, ct);
            var info = await db.DbaTargetInfos.AsNoTracking().FirstOrDefaultAsync(i => i.TargetId == id, ct);
            if (profile is null || info is null) return Err("This connection has not been discovered yet.", 404);
            if (!DbaEvaluationService.BackupPlatform(info.PlatformClass)) return Results.Ok(new { applicable = false, reason = DbaCapabilityMatrix.NotApplicableReason(Collectors.BackupHistory, info.PlatformClass) });
            if (string.IsNullOrWhiteSpace(database)) return Err("Choose a database.");
            var now = DateTime.UtcNow;
            var a = await policies.EffectiveAsync<AlertingPolicy>(PolicyKeys.Alerting, id, profile.Environment, null, ct);
            var be = await eval.EvaluateBackupsAsync(id, profile, info, a, now, ignoreStale: true, ct);
            var hit = be?.Databases.FirstOrDefault(d => string.Equals(d.Database.Name, database, StringComparison.OrdinalIgnoreCase));
            if (hit is null) return Err("No backup evidence for this database yet.", 404);
            var serverZone = DbaTime.FindZone(profile.ServerTimeZoneId); var offset = info.ServerUtcOffsetMinutes ?? 0;
            string Srv(DateTime d) => DbaTime.UtcToLocal(d, serverZone, offset).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            string Sch(DateTime d) => DbaTime.UtcToLocal(d, hit.Value.Zone, offset).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var occ = hit.Value.Result.Occurrences.Where(o => string.IsNullOrWhiteSpace(kind) || o.Kind == kind).Where(o => problemsOnly != true || o.Status is not (OccStatus.Completed or OccStatus.NotApplicable or OccStatus.Pending))
                .OrderByDescending(o => o.ScheduledUtc).Take(Math.Clamp(take ?? 300, 1, 1000)).Select(o => new
                {
                    o.Kind, scheduledUtc = Iso(o.ScheduledUtc), scheduledServer = Srv(o.ScheduledUtc), scheduledSchedule = Sch(o.ScheduledUtc), deadlineUtc = Iso(o.DeadlineUtc), o.Status, completedUtc = Iso(o.CompletedUtc),
                    completedServer = o.CompletedUtc is { } c ? Srv(c) : null, o.DelayMinutes, o.Evidence
                });
            var recent = await db.DbaBackupObservations.AsNoTracking().Where(o => o.TargetId == id && o.DatabaseName == database).OrderByDescending(o => o.FinishUtc).Take(40)
                .Select(o => new { o.Type, startUtc = Iso(o.StartUtc), finishUtc = Iso(o.FinishUtc), o.SizeBytes, o.CompressedBytes, o.IsCopyOnly, o.HasChecksum, o.IsEncrypted, o.IsDamaged, o.DeviceType }).ToListAsync(ct);
            return Results.Ok(new { applicable = hit.Value.Result.Applicable, reason = hit.Value.Result.NotApplicableReason, verdict = hit.Value.Result.Verdict, scheduleZone = hit.Value.Zone?.Id ?? "server time", occurrences = occ, recent });
        });

        // ------------------------------------------------------------------ incidents + findings
        api.MapGet("/incidents", async (string? status, string? severity, int? targetId, string? ruleId, string? q, int? page, int? pageSize, AppDbContext db, CancellationToken ct) =>
        {
            var (pg, size) = Paging(page, pageSize);
            var query = db.DbaIncidents.AsNoTracking().AsQueryable();
            query = status switch { "resolved" => query.Where(i => i.Status == IncidentStatus.Resolved), "all" => query, null or "" or "active" => query.Where(i => i.Status != IncidentStatus.Resolved), _ => query.Where(i => i.Status == status) };
            if (!string.IsNullOrWhiteSpace(severity)) query = query.Where(i => i.Severity == severity);
            if (targetId is { } t) query = query.Where(i => i.TargetId == t);
            if (!string.IsNullOrWhiteSpace(ruleId)) query = query.Where(i => i.RuleId == ruleId);
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(i => i.Title.Contains(q) || (i.DatabaseName != null && i.DatabaseName.Contains(q)));
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(i => i.Severity == "Emergency" ? 3 : i.Severity == "Critical" ? 2 : i.Severity == "Warning" ? 1 : 0).ThenByDescending(i => i.OpenedUtc).Skip((pg - 1) * size).Take(size).ToListAsync(ct);
            var ids = rows.Select(r => r.TargetId).Distinct().ToList();
            var names = await db.TargetDatabases.AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
            return Results.Ok(Paged(rows.Select(i => new
            {
                i.Id, i.TargetId, target = names.GetValueOrDefault(i.TargetId, "?"), i.DatabaseName, i.RuleId, i.Title, i.Severity, i.Status, openedUtc = Iso(i.OpenedUtc), lastSeenUtc = Iso(i.LastSeenUtc), resolvedUtc = Iso(i.ResolvedUtc),
                i.AckedBy, ackedUtc = Iso(i.AckedUtc), i.EscalationLevel, i.GapCount, suppressedUntilUtc = Iso(i.SuppressedUntilUtc), i.SuppressionReason
            }), total, pg, size));
        });

        api.MapGet("/incidents/{id:long}", async (long id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var i = await db.DbaIncidents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (i is null) return Err("Incident not found.", 404);
            var events = await db.DbaIncidentEvents.AsNoTracking().Where(e => e.IncidentId == id).OrderBy(e => e.AtUtc).ThenBy(e => e.Id).ToListAsync(ct);
            var name = await db.TargetDatabases.AsNoTracking().Where(t => t.Id == i.TargetId).Select(t => t.Name).FirstOrDefaultAsync(ct);
            var findings = await db.DbaFindings.AsNoTracking().Where(f => f.IncidentId == id).OrderBy(f => f.RuleId).ToListAsync(ct);
            var notes = IsOperator(http) ? await db.DbaOutbox.AsNoTracking().Where(o => o.IncidentId == id).OrderByDescending(o => o.Id).Take(30).Select(o => new { o.Id, o.Kind, o.Status, o.Attempts, o.LastError, createdUtc = Iso(o.CreatedUtc), sentUtc = Iso(o.SentUtc) }).ToListAsync(ct) : null;
            return Results.Ok(new
            {
                i.Id, i.TargetId, target = name, i.DatabaseName, i.RuleId, i.Title, i.Severity, i.Status, openedUtc = Iso(i.OpenedUtc), lastSeenUtc = Iso(i.LastSeenUtc), resolvedUtc = Iso(i.ResolvedUtc), i.AckedBy, ackedUtc = Iso(i.AckedUtc),
                i.EscalationLevel, i.GapCount, i.Occurrences, suppressedUntilUtc = Iso(i.SuppressedUntilUtc), i.SuppressionReason, detail = RecommendationDetail.FromJson(i.DetailJson),
                findings = findings.Select(f => new { f.Id, f.RuleId, f.Severity, f.Status, f.Title, f.Summary, f.Active, detail = RecommendationDetail.FromJson(f.DetailJson) }),
                events = events.Select(e => new { atUtc = Iso(e.AtUtc), e.Kind, e.By, e.Text }), notifications = notes
            });
        });

        api.MapPost("/incidents/{id:long}/ack", async (long id, AckBody b, DbaIncidentManager mgr, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var err = await mgr.AcknowledgeAsync(id, User(http), b.Comment?.Trim(), ct);
            return err is null ? Results.Ok(new { ok = true }) : Err(err);
        });
        api.MapPost("/incidents/{id:long}/comment", async (long id, CommentBody b, DbaIncidentManager mgr, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var err = await mgr.CommentAsync(id, User(http), b.Text ?? "", ct);
            return err is null ? Results.Ok(new { ok = true }) : Err(err);
        });
        api.MapPost("/incidents/{id:long}/suppress", async (long id, SuppressBody b, DbaIncidentManager mgr, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            if (b.UntilUtc is null) return Err("Choose when the exception ends.");
            var err = await mgr.SuppressAsync(id, User(http), DateTime.SpecifyKind(b.UntilUtc.Value, DateTimeKind.Utc), b.Reason ?? "", ct);
            return err is null ? Results.Ok(new { ok = true }) : Err(err);
        });

        api.MapGet("/findings", async (bool? activeOnly, int? targetId, string? ruleId, string? status, string? severity, int? page, int? pageSize, AppDbContext db, CancellationToken ct) =>
        {
            var (pg, size) = Paging(page, pageSize);
            var query = db.DbaFindings.AsNoTracking().AsQueryable();
            if (activeOnly != false) query = query.Where(f => f.Active);
            if (targetId is { } t) query = query.Where(f => f.TargetId == t);
            if (!string.IsNullOrWhiteSpace(ruleId)) query = query.Where(f => f.RuleId == ruleId);
            if (!string.IsNullOrWhiteSpace(status)) query = query.Where(f => f.Status == status);
            if (!string.IsNullOrWhiteSpace(severity)) query = query.Where(f => f.Severity == severity);
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(f => f.LastSeenUtc).Skip((pg - 1) * size).Take(size).ToListAsync(ct);
            return Results.Ok(Paged(rows.Select(f => new { f.Id, f.TargetId, f.RuleId, f.RuleVersion, f.DatabaseName, f.ObjectName, f.Severity, f.Status, f.Confidence, f.Title, f.Summary, f.Active, firstSeenUtc = Iso(f.FirstSeenUtc), lastSeenUtc = Iso(f.LastSeenUtc), f.IncidentId }), total, pg, size));
        });

        api.MapGet("/rules", () => Results.Ok(DbaRuleCatalog.All.Select(r => new { r.Id, r.Name, r.Category, r.DefaultSeverity, r.Applicability, r.Description, r.Impact, r.Action, r.Alternatives, r.ExpectedBenefit, r.Risks, r.Prerequisites, r.Permissions, r.Validation, r.Rollback, r.DocUrl, version = RuleIds.Version })));

        // ------------------------------------------------------------------ policies
        api.MapGet("/policies", async (string key, string? scope, int? targetId, string? database, string? environment, AppDbContext db, DbaPolicyService svc, CancellationToken ct) =>
        {
            if (!PolicyKeys.All.Contains(key)) return Err("Unknown policy.");
            scope ??= "Global";
            if (!PolicyResolver.ScopeOrder.Contains(scope)) return Err("Unknown scope.");
            if ((scope is "Instance" or "Database") && targetId is null) return Err("Choose a connection.");
            if (scope == "Database" && string.IsNullOrWhiteSpace(database)) return Err("Choose a database.");
            if (scope == "Environment" && string.IsNullOrWhiteSpace(environment)) return Err("Choose an environment.");
            string? env = environment;
            if (targetId is { } t) env = (await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == t, ct))?.Environment ?? "Production";
            var layers = await svc.LayersAsync(key, targetId, env, scope == "Database" ? database : null, ct);
            var type = PolicyKeys.TypeOf(key);
            var resolve = typeof(PolicyResolver).GetMethod(nameof(PolicyResolver.Resolve))!.MakeGenericMethod(type);
            var scopeIdx = Array.IndexOf(PolicyResolver.ScopeOrder, scope);
            var above = layers.Where(l => Array.IndexOf(PolicyResolver.ScopeOrder, l.Scope) < scopeIdx).ToList();
            var inherited = resolve.Invoke(null, new object[] { above })!;
            var effective = resolve.Invoke(null, new object[] { layers.Where(l => Array.IndexOf(PolicyResolver.ScopeOrder, l.Scope) <= scopeIdx).ToList() })!;
            var scopeKey = scope switch { "Global" => "", "Environment" => environment!, "Instance" => PolicyResolver.InstanceKey(targetId!.Value), _ => PolicyResolver.DatabaseKey(targetId!.Value, database!) };
            var own = layers.FirstOrDefault(l => l.Scope == scope && l.ScopeKey == scopeKey)?.Overrides ?? new JsonObject();
            var fields = JsonSerializer.SerializeToNode(effective)!.AsObject().Select(kv => new
            {
                name = kv.Key, type = kv.Value is JsonValue v ? (v.TryGetValue<bool>(out _) ? "bool" : v.TryGetValue<int>(out _) ? "int" : v.TryGetValue<double>(out _) ? "number" : "string") : "string",
                value = kv.Value, inherited = JsonSerializer.SerializeToNode(inherited)!.AsObject()[kv.Key], overridden = own.Any(o => string.Equals(o.Key, kv.Key, StringComparison.OrdinalIgnoreCase)), help = DbaPolicyDocs.Help(key, kv.Key)
            });
            return Results.Ok(new { key, scope, scopeKey, fields, overrides = own, layers = layers.Select(l => new { l.Scope, l.ScopeKey, count = l.Overrides.Count }) });
        });

        api.MapPut("/policies", async (PolicyBody b, AppDbContext db, DbaPolicyService svc, HttpContext http, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Forbid("Admin");
            if (!PolicyKeys.All.Contains(b.Key)) return Err("Unknown policy.");
            if (!PolicyResolver.ScopeOrder.Contains(b.Scope)) return Err("Unknown scope.");
            var scope = b.Scope; string scopeKey; string? env = b.Environment;
            switch (scope)
            {
                case "Global": scopeKey = ""; break;
                case "Environment": if (string.IsNullOrWhiteSpace(b.Environment) || !Environments.Contains(b.Environment)) return Err("Choose a valid environment."); scopeKey = b.Environment; break;
                case "Instance": if (b.TargetId is null) return Err("Choose a connection."); scopeKey = PolicyResolver.InstanceKey(b.TargetId.Value); break;
                default: if (b.TargetId is null || string.IsNullOrWhiteSpace(b.Database)) return Err("Choose a connection and a database."); scopeKey = PolicyResolver.DatabaseKey(b.TargetId.Value, b.Database); break;
            }
            if (b.TargetId is { } t) env = (await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == t, ct))?.Environment ?? "Production";
            var type = PolicyKeys.TypeOf(b.Key);
            var template = JsonSerializer.SerializeToNode(Activator.CreateInstance(type))!.AsObject();
            var clean = new JsonObject();
            foreach (var (name, value) in b.Overrides ?? new JsonObject())
            {
                var known = template.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase));
                if (known.Key is null) return Err($"Unknown setting '{name}'.");
                clean[known.Key] = value?.DeepClone();
            }
            var err = await svc.SaveAsync(scope, scopeKey, b.Key, clean, b.TargetId, env, scope == "Database" ? b.Database : null, User(http), ct);
            return err is null ? Results.Ok(new { ok = true }) : Err(err);
        });

        // ------------------------------------------------------------------ notification channels, routing, outbox
        api.MapGet("/channels", async (AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var rows = await db.DbaNotificationChannels.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
            return Results.Ok(rows.Select(c => new { c.Id, c.Kind, c.Name, c.Enabled, config = JsonNode.Parse(c.ConfigJson), hasSecret = !string.IsNullOrEmpty(c.SecretProtected), secret = string.IsNullOrEmpty(c.SecretProtected) ? "" : "••••••••", lastTestUtc = Iso(c.LastTestUtc), c.LastTestResult, adapterAvailable = true }));
        });

        api.MapPost("/channels", async (ChannelBody b, AppDbContext db, ConnectionProtector prot, HttpContext http, CancellationToken ct) => await SaveChannel(null, b, db, prot, http, ct));
        api.MapPut("/channels/{id:int}", async (int id, ChannelBody b, AppDbContext db, ConnectionProtector prot, HttpContext http, CancellationToken ct) => await SaveChannel(id, b, db, prot, http, ct));
        api.MapDelete("/channels/{id:int}", async (int id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Forbid("Admin");
            var c = await db.DbaNotificationChannels.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (c is null) return Err("Channel not found.", 404);
            if (await db.DbaRoutingRules.AnyAsync(r => r.ChannelId == id, ct)) return Err("This channel is used by a routing rule. Remove the rule first.");
            db.DbaNotificationChannels.Remove(c);
            db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = "ChannelDeleted", Entity = "channel", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = c.Name });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/channels/{id:int}/test", async (int id, TestBody b, AppDbContext db, DbaOutboxDispatcher dispatcher, HttpContext http, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Forbid("Admin");
            var kind = await db.DbaNotificationChannels.AsNoTracking().Where(c => c.Id == id).Select(c => c.Kind).FirstOrDefaultAsync(ct);
            if (kind is null) return Err("Channel not found.", 404);
            var to = b.Recipient?.Trim() ?? "";
            if (!(kind == "Email" ? Email.IsMatch(to) : Phone.IsMatch(to))) return Err(kind == "Email" ? "Enter a valid test email address." : "Enter the test phone number in international format, for example +14155550123.");
            var r = await dispatcher.TestAsync(id, b.Recipient.Trim(), User(http), ct);
            return Results.Ok(new { success = r.Success, error = r.Error });
        });

        api.MapGet("/routing", async (AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var rules = await db.DbaRoutingRules.AsNoTracking().OrderBy(r => r.Priority).ThenBy(r => r.Id).ToListAsync(ct);
            var ch = await db.DbaNotificationChannels.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);
            return Results.Ok(rules.Select(r => new { r.Id, r.Name, r.Enabled, r.Priority, r.MinSeverity, r.Environment, r.TargetId, r.DatabasePattern, r.RuleIdPattern, r.ChannelId, channel = ch.GetValueOrDefault(r.ChannelId, "?"), r.Recipients, r.SendRecovery, r.ReminderMinutes, r.EscalateAfterMinutes, r.EscalationRecipients }));
        });
        api.MapPost("/routing", async (RouteBody b, AppDbContext db, HttpContext http, CancellationToken ct) => await SaveRoute(null, b, db, http, ct));
        api.MapPut("/routing/{id:int}", async (int id, RouteBody b, AppDbContext db, HttpContext http, CancellationToken ct) => await SaveRoute(id, b, db, http, ct));
        api.MapDelete("/routing/{id:int}", async (int id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsAdmin(http)) return Forbid("Admin");
            var r = await db.DbaRoutingRules.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Err("Rule not found.", 404);
            db.DbaRoutingRules.Remove(r);
            db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = "RoutingDeleted", Entity = "routing", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = r.Name });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/outbox", async (string? status, int? incidentId, int? page, int? pageSize, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var (pg, size) = Paging(page, pageSize);
            var q = db.DbaOutbox.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(status)) q = status == "problem" ? q.Where(o => o.Status == "Failed" || o.Status == "DeadLetter") : q.Where(o => o.Status == status);
            if (incidentId is { } i) q = q.Where(o => o.IncidentId == i);
            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(o => o.Id).Skip((pg - 1) * size).Take(size).ToListAsync(ct);
            var ch = await db.DbaNotificationChannels.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);
            return Results.Ok(Paged(rows.Select(o => new { o.Id, o.IncidentId, o.ChannelId, channel = ch.GetValueOrDefault(o.ChannelId, "?"), o.Kind, o.Subject, o.Recipients, o.Status, o.Attempts, nextAttemptUtc = Iso(o.NextAttemptUtc), createdUtc = Iso(o.CreatedUtc), sentUtc = Iso(o.SentUtc), o.LastError }), total, pg, size));
        });
        api.MapPost("/outbox/{id:long}/retry", async (long id, DbaOutboxDispatcher d, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var err = await d.RetryAsync(id, User(http), ct);
            return err is null ? Results.Ok(new { ok = true }) : Err(err);
        });

        // ------------------------------------------------------------------ maintenance + suppressions + audit
        api.MapGet("/maintenance", async (AppDbContext db, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var windows = await db.DbaMaintenanceWindows.AsNoTracking().OrderByDescending(w => w.Id).Take(200).ToListAsync(ct);
            var sup = await db.DbaSuppressions.AsNoTracking().Where(s => s.UntilUtc > now.AddDays(-30)).OrderByDescending(s => s.UntilUtc).Take(200).ToListAsync(ct);
            return Results.Ok(new
            {
                windows = windows.Select(w => new { w.Id, w.Name, w.Enabled, w.Scope, w.ScopeKey, w.Kind, startUtc = Iso(w.StartUtc), endUtc = Iso(w.EndUtc), w.WeeklyDays, w.WeeklyStartLocal, w.DurationMinutes, w.TimeZoneId, w.Reason, w.CreatedBy, active = MaintenanceMatcher.ActiveUntil(w, now) is not null, activeUntilUtc = Iso(MaintenanceMatcher.ActiveUntil(w, now)) }),
                suppressions = sup.Select(s => new { s.Id, s.TargetId, s.DatabaseName, s.RuleId, untilUtc = Iso(s.UntilUtc), s.Reason, s.CreatedBy, active = s.UntilUtc > now })
            });
        });
        api.MapPost("/maintenance", async (MaintenanceBody b, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Length > 150) return Err("Give the window a name (up to 150 characters).");
            if (string.IsNullOrWhiteSpace(b.Reason)) return Err("A reason is required.");
            if (b.Scope is not ("All" or "Environment" or "Instance" or "Database")) return Err("Scope must be All, Environment, Instance or Database.");
            if (b.Scope != "All" && string.IsNullOrWhiteSpace(b.ScopeKey)) return Err("Choose what the window applies to.");
            if (b.Scope == "Environment" && !Environments.Contains(b.ScopeKey!)) return Err("Unknown environment.");
            if (b.Scope == "Instance" && !int.TryParse(b.ScopeKey, out var tid)) return Err("Choose a connection.");
            if (b.Scope == "Database" && !Regex.IsMatch(b.ScopeKey ?? "", @"^\d+\|.+")) return Err("Database scope must be 'connectionId|databaseName'.");
            if (b.Kind == "OneOff")
            {
                if (b.StartUtc is null || b.EndUtc is null) return Err("Choose a start and an end.");
                if (b.EndUtc <= b.StartUtc) return Err("The end must be after the start.");
                if (b.EndUtc - b.StartUtc > TimeSpan.FromDays(30)) return Err("A one-off window can last at most 30 days. Use a weekly window for recurring work.");
                if (b.EndUtc < DateTime.UtcNow) return Err("The window has already ended.");
            }
            else if (b.Kind == "Weekly")
            {
                if (string.IsNullOrWhiteSpace(b.WeeklyDays) || !TimeOnly.TryParseExact(b.WeeklyStartLocal ?? "", "HH:mm", out _) || b.DurationMinutes is not (> 0 and <= 1440)) return Err("Weekly windows need days, a start time (HH:mm) and a length of 1 to 1440 minutes.");
                if (!string.IsNullOrWhiteSpace(b.TimeZoneId) && DbaTime.FindZone(b.TimeZoneId) is null) return Err("Unknown time zone.");
            }
            else return Err("Kind must be OneOff or Weekly.");
            var w = new DbaMaintenanceWindow
            {
                Name = b.Name.Trim(), Scope = b.Scope, ScopeKey = b.Scope == "All" ? null : b.ScopeKey, Kind = b.Kind, StartUtc = b.StartUtc is null ? null : DateTime.SpecifyKind(b.StartUtc.Value, DateTimeKind.Utc), EndUtc = b.EndUtc is null ? null : DateTime.SpecifyKind(b.EndUtc.Value, DateTimeKind.Utc),
                WeeklyDays = b.WeeklyDays, WeeklyStartLocal = b.WeeklyStartLocal, DurationMinutes = b.DurationMinutes, TimeZoneId = b.TimeZoneId, Reason = b.Reason.Trim(), CreatedBy = User(http)
            };
            db.DbaMaintenanceWindows.Add(w);
            db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = "MaintenanceCreated", Entity = "maintenance", Detail = $"{w.Name}; {w.Scope} {w.ScopeKey}; {w.Kind}; {w.Reason}" });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { id = w.Id });
        });
        api.MapDelete("/maintenance/{id:int}", async (int id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var w = await db.DbaMaintenanceWindows.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (w is null) return Err("Window not found.", 404);
            db.DbaMaintenanceWindows.Remove(w);
            db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = "MaintenanceDeleted", Entity = "maintenance", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = w.Name });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/audit", async (string? action, string? user, int? page, int? pageSize, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!IsOperator(http)) return Forbid("Operator");
            var (pg, size) = Paging(page, pageSize);
            var q = db.DbaAuditEvents.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(action)) q = q.Where(a => a.Action == action);
            if (!string.IsNullOrWhiteSpace(user)) q = q.Where(a => a.UserName == user);
            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(a => a.Id).Skip((pg - 1) * size).Take(size).ToListAsync(ct);
            return Results.Ok(Paged(rows.Select(a => new { a.Id, atUtc = Iso(a.AtUtc), a.UserName, a.Action, a.Entity, a.EntityId, a.Detail }), total, pg, size));
        });

        DbaPerfApi.Map(api);
        DbaPhase3Api.Map(api);

        // ------------------------------------------------------------------ export
        api.MapGet("/export", async (string what, string? format, int? targetId, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var (headers, rows) = await ExportRows(what, targetId, db, http, ct);
            if (headers is null) return Err("Unknown export, or you do not have access to it.");
            var fmt = string.Equals(format, "xlsx", StringComparison.OrdinalIgnoreCase) ? "xlsx" : "csv";
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
            if (fmt == "csv") return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(ToCsv(headers, rows))).ToArray(), "text/csv; charset=utf-8", $"vishai-dba-{what}-{stamp}.csv");
            using var wb = new XLWorkbook(); var ws = wb.AddWorksheet(what.Length > 30 ? what[..30] : what);
            for (var c = 0; c < headers.Length; c++) { ws.Cell(1, c + 1).Value = headers[c]; ws.Cell(1, c + 1).Style.Font.Bold = true; }
            for (var r = 0; r < rows.Count; r++) for (var c = 0; c < headers.Length; c++) ws.Cell(r + 2, c + 1).SetValue(SafeCell(rows[r][c]));
            ws.Columns().AdjustToContents(1, 100);
            using var ms = new MemoryStream(); wb.SaveAs(ms);
            return Results.File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"vishai-dba-{what}-{stamp}.xlsx");
        });
    }

    // ---------------------------------------------------------------------- helpers
    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Spreadsheet formula injection: a cell that starts with = + - @ is stored as text.</summary>
    public static string SafeCell(string? v) => string.IsNullOrEmpty(v) ? "" : (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + v : v);

    public static string ToCsv(string[] headers, List<string[]> rows)
    {
        static string Q(string s) => "\"" + SafeCell(s).Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headers.Select(Q)));
        foreach (var r in rows) sb.AppendLine(string.Join(",", r.Select(Q)));
        return sb.ToString();
    }

    private static async Task<(string[]? Headers, List<string[]> Rows)> ExportRows(string what, int? targetId, AppDbContext db, HttpContext http, CancellationToken ct)
    {
        var names = await db.TargetDatabases.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        string N(int id) => names.GetValueOrDefault(id, "?");
        switch (what)
        {
            case "incidents":
            {
                var q = db.DbaIncidents.AsNoTracking().AsQueryable(); if (targetId is { } t) q = q.Where(i => i.TargetId == t);
                var rows = await q.OrderByDescending(i => i.OpenedUtc).Take(20000).ToListAsync(ct);
                return (new[] { "Id", "Server", "Database", "Rule", "Title", "Severity", "Status", "Opened (UTC)", "Resolved (UTC)", "Acknowledged by", "Escalation level" },
                    rows.Select(i => new[] { i.Id.ToString(CultureInfo.InvariantCulture), N(i.TargetId), i.DatabaseName ?? "", i.RuleId, i.Title, i.Severity, i.Status, Iso(i.OpenedUtc), Iso(i.ResolvedUtc), i.AckedBy ?? "", i.EscalationLevel.ToString(CultureInfo.InvariantCulture) }).ToList());
            }
            case "gaps":
            {
                var q = db.DbaBackupGaps.AsNoTracking().AsQueryable(); if (targetId is { } t) q = q.Where(g => g.TargetId == t);
                var rows = await q.OrderByDescending(g => g.ScheduledUtc).Take(50000).ToListAsync(ct);
                return (new[] { "Server", "Database", "Kind", "Scheduled (UTC)", "Alert deadline (UTC)", "Status", "Completed (UTC)", "Delay (min)", "Evidence" },
                    rows.Select(g => new[] { N(g.TargetId), g.DatabaseName, g.Kind, Iso(g.ScheduledUtc), Iso(g.DeadlineUtc), g.Status, Iso(g.CompletedUtc), g.DelayMinutes?.ToString(CultureInfo.InvariantCulture) ?? "", g.Evidence ?? "" }).ToList());
            }
            case "volumes":
            {
                var since = DateTime.UtcNow.AddDays(-1);
                var q = db.DbaMetricSamples.AsNoTracking().Where(m => m.Metric == "disk.volume" && m.CollectedUtc >= since); if (targetId is { } t) q = q.Where(m => m.TargetId == t);
                var rows = (await q.ToListAsync(ct)).GroupBy(m => (m.TargetId, m.Scope)).Select(g => g.OrderByDescending(x => x.CollectedUtc).First()).OrderBy(m => m.TargetId).ThenBy(m => m.Scope).ToList();
                return (new[] { "Server", "Volume", "Total (GB)", "Free (GB)", "Used (%)", "Collected (UTC)" },
                    rows.Select(m => new[] { N(m.TargetId), m.Scope, m.Value.ToString("0.0", CultureInfo.InvariantCulture), (m.Value2 ?? 0).ToString("0.0", CultureInfo.InvariantCulture), (m.Value <= 0 ? 0 : (m.Value - (m.Value2 ?? 0)) / m.Value * 100).ToString("0.0", CultureInfo.InvariantCulture), Iso(m.CollectedUtc) }).ToList());
            }
            case "findings":
            {
                var q = db.DbaFindings.AsNoTracking().Where(f => f.Active); if (targetId is { } t) q = q.Where(f => f.TargetId == t);
                var rows = await q.OrderByDescending(f => f.LastSeenUtc).Take(20000).ToListAsync(ct);
                return (new[] { "Server", "Database", "Object", "Rule", "Severity", "Status", "Confidence", "Title", "Summary", "First seen (UTC)", "Last seen (UTC)" },
                    rows.Select(f => new[] { N(f.TargetId), f.DatabaseName ?? "", f.ObjectName ?? "", f.RuleId, f.Severity, f.Status, f.Confidence, f.Title, f.Summary ?? "", Iso(f.FirstSeenUtc), Iso(f.LastSeenUtc) }).ToList());
            }
            case "recommendations":
            {
                var q = db.DbaRecommendations.AsNoTracking().Where(r => r.Status == "Open"); if (targetId is { } t) q = q.Where(r => r.TargetId == t);
                var rows = await q.OrderByDescending(r => r.Score).Take(20000).ToListAsync(ct);
                return (new[] { "Server", "Database", "Object", "Rule", "Severity", "Confidence", "Title", "Summary", "First seen (UTC)", "Last seen (UTC)", "Script for review" },
                    rows.Select(r => new[] { N(r.TargetId), r.DatabaseName ?? "", r.ObjectName ?? "", r.RuleId, r.Severity, r.Confidence, r.Title, r.Summary ?? "", Iso(r.FirstSeenUtc), Iso(r.LastSeenUtc), RecommendationDetail.FromJson(r.DetailJson)?.ReviewScript ?? "" }).ToList());
            }
            case "deadlocks":
            {
                var q = db.DbaDeadlockEvents.AsNoTracking().AsQueryable(); if (targetId is { } t) q = q.Where(d => d.TargetId == t);
                var rows = await q.OrderByDescending(d => d.OccurredUtc).Take(20000).ToListAsync(ct);
                return (new[] { "Server", "Occurred (UTC)", "Databases", "Objects", "Sessions", "Summary" }, rows.Select(d => new[] { N(d.TargetId), Iso(d.OccurredUtc), d.Databases ?? "", d.Objects ?? "", d.ProcessCount.ToString(CultureInfo.InvariantCulture), d.Summary ?? "" }).ToList());
            }
            case "notifications" when IsOperator(http):
            {
                var rows = await db.DbaOutbox.AsNoTracking().OrderByDescending(o => o.Id).Take(20000).ToListAsync(ct);
                return (new[] { "Id", "Incident", "Kind", "Subject", "Status", "Attempts", "Created (UTC)", "Sent (UTC)", "Last error" },
                    rows.Select(o => new[] { o.Id.ToString(CultureInfo.InvariantCulture), o.IncidentId?.ToString(CultureInfo.InvariantCulture) ?? "", o.Kind, o.Subject, o.Status, o.Attempts.ToString(CultureInfo.InvariantCulture), Iso(o.CreatedUtc), Iso(o.SentUtc), o.LastError ?? "" }).ToList());
            }
            default: return (null, new List<string[]>());
        }
    }

    private static async Task<IResult> SaveChannel(int? id, ChannelBody b, AppDbContext db, ConnectionProtector prot, HttpContext http, CancellationToken ct)
    {
        if (!IsAdmin(http)) return Forbid("Admin");
        if (b.Kind is not ("Email" or "WhatsApp" or "Sms")) return Err("Kind must be Email, WhatsApp or Sms.");
        if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Length > 100) return Err("Give the channel a name (up to 100 characters).");
        var cfg = b.Config ?? new JsonObject();
        if (b.Kind == "Email")
        {
            var parsed = EmailChannelConfig.Parse(cfg.ToJsonString());
            if (!parsed.UseAppSmtp)
            {
                if (string.IsNullOrWhiteSpace(parsed.Host)) return Err("Enter the SMTP host, or choose to use the report scheduler's email settings.");
                if (parsed.Port is < 1 or > 65535) return Err("The SMTP port must be 1 to 65535.");
                if (!Email.IsMatch(parsed.FromAddress ?? "")) return Err("Enter a valid sender address.");
                if (parsed.Security is not ("Auto" or "StartTls" or "SslOnConnect" or "None")) return Err("Security must be Auto, StartTls, SslOnConnect or None.");
            }
        }
        string? configError = b.Kind switch { "WhatsApp" => WhatsAppChannelConfig.Parse(cfg.ToJsonString()).Validate(), "Sms" => SmsChannelConfig.Parse(cfg.ToJsonString()).Validate(), _ => null };
        if (configError is not null) return Err(configError);
        DbaNotificationChannel? row = null;
        if (id is { } cid) { row = await db.DbaNotificationChannels.FirstOrDefaultAsync(c => c.Id == cid, ct); if (row is null) return Err("Channel not found.", 404); }
        else db.DbaNotificationChannels.Add(row = new DbaNotificationChannel());
        // The secret is write-only: it is encrypted on save, never returned, never logged. An empty value keeps the existing secret.
        var secretChanged = !string.IsNullOrEmpty(b.Secret) && b.Secret != "••••••••";
        var needsSecret = b.Kind == "WhatsApp" || (b.Kind == "Sms" && SmsChannelConfig.Parse(cfg.ToJsonString()).Provider == "Twilio");
        if (needsSecret && !secretChanged && string.IsNullOrEmpty(row.SecretProtected)) { if (id is null) db.DbaNotificationChannels.Remove(row); return Err(b.Kind == "WhatsApp" ? "Enter the access token for the WhatsApp Business account." : "Enter the Twilio auth token."); }
        if (secretChanged) row.SecretProtected = prot.Protect(b.Secret!);
        row.Kind = b.Kind; row.Name = b.Name.Trim(); row.Enabled = b.Enabled; row.ConfigJson = cfg.ToJsonString(); row.UpdatedUtc = DateTime.UtcNow; row.UpdatedBy = User(http);
        db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = id is null ? "ChannelCreated" : "ChannelChanged", Entity = "channel", EntityId = id?.ToString(CultureInfo.InvariantCulture), Detail = $"{row.Kind} '{row.Name}' enabled={row.Enabled}{(secretChanged ? "; secret changed" : "")}" });
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { id = row.Id });
    }

    private static async Task<IResult> SaveRoute(int? id, RouteBody b, AppDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!IsAdmin(http)) return Forbid("Admin");
        if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Length > 100) return Err("Give the rule a name (up to 100 characters).");
        if (!DbaSeverity.All.Contains(b.MinSeverity)) return Err("Minimum severity must be Info, Warning, Critical or Emergency.");
        var channel = await db.DbaNotificationChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Id == b.ChannelId, ct);
        if (channel is null) return Err("Choose a channel.");
        if (!string.IsNullOrWhiteSpace(b.Environment) && !Environments.Contains(b.Environment)) return Err("Unknown environment.");
        if (b.ReminderMinutes is < 0 or > 10080 || b.EscalateAfterMinutes is < 0 or > 10080) return Err("Reminder and escalation times must be 0 to 10080 minutes.");
        foreach (var (label, list) in new[] { ("Recipients", b.Recipients), ("Escalation recipients", b.EscalationRecipients ?? "") })
        {
            foreach (var r in list.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!(channel.Kind == "Email" ? Email.IsMatch(r) : Phone.IsMatch(r))) return Err($"{label}: '{r}' is not a valid {(channel.Kind == "Email" ? "email address" : "phone number in international format, for example +14155550123")}.");
        }
        if (string.IsNullOrWhiteSpace(b.Recipients)) return Err("Add at least one recipient.");
        DbaRoutingRule? row = null;
        if (id is { } rid) { row = await db.DbaRoutingRules.FirstOrDefaultAsync(r => r.Id == rid, ct); if (row is null) return Err("Rule not found.", 404); }
        else db.DbaRoutingRules.Add(row = new DbaRoutingRule());
        row.Name = b.Name.Trim(); row.Enabled = b.Enabled; row.Priority = b.Priority; row.MinSeverity = b.MinSeverity; row.Environment = Clean(b.Environment); row.TargetId = b.TargetId; row.DatabasePattern = Clean(b.DatabasePattern);
        row.RuleIdPattern = Clean(b.RuleIdPattern); row.ChannelId = b.ChannelId; row.Recipients = b.Recipients.Trim(); row.SendRecovery = b.SendRecovery; row.ReminderMinutes = b.ReminderMinutes; row.EscalateAfterMinutes = b.EscalateAfterMinutes; row.EscalationRecipients = Clean(b.EscalationRecipients);
        db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = User(http), Action = id is null ? "RoutingCreated" : "RoutingChanged", Entity = "routing", EntityId = id?.ToString(CultureInfo.InvariantCulture), Detail = $"{row.Name}; min {row.MinSeverity}; channel {channel.Name}" });
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { id = row.Id });
    }
}

/// <summary>One-line help for every policy setting, shown next to the field in the editor.</summary>
public static class DbaPolicyDocs
{
    private static readonly Dictionary<string, string> Help_ = new()
    {
        ["backup.Enabled"] = "Check backups for this scope.",
        ["backup.FullEnabled"] = "Expect a full backup on the schedule.", ["backup.FullDay"] = "Day of the week the full backup runs.", ["backup.FullTime"] = "Local time (HH:mm) in the schedule zone. Unconfirmed default until you confirm it.",
        ["backup.FullTimeConfirmed"] = "Tick once the full-backup time matches the real job. Removes the warning banner.", ["backup.FullMaxDurationMinutes"] = "How long a full backup may take.", ["backup.FullGraceMinutes"] = "Extra time after the maximum duration before an alert is raised.",
        ["backup.DiffEnabled"] = "Expect differential backups.", ["backup.DiffIntervalMinutes"] = "Minutes between differential backups.", ["backup.DiffAnchorTime"] = "Time of the first differential each day (HH:mm).",
        ["backup.DiffMaxDurationMinutes"] = "How long a differential may take.", ["backup.DiffGraceMinutes"] = "Extra time before a missing differential alerts.",
        ["backup.LogEnabled"] = "Expect transaction log backups (never for SIMPLE recovery).", ["backup.LogIntervalMinutes"] = "Minutes between log backups.", ["backup.LogAnchorTime"] = "Time of the first log backup each day (HH:mm).",
        ["backup.LogMaxDurationMinutes"] = "How long a log backup may take.", ["backup.LogGraceMinutes"] = "Extra time before a missing log backup alerts. Freshness is still shown immediately.",
        ["backup.ScheduleTimeZoneId"] = "Time zone the schedule is written in. Empty = the connection's setting.", ["backup.EarlyToleranceMinutes"] = "A backup finishing this early still counts for its occurrence.",
        ["backup.OnboardingGraceHours"] = "New or restored databases are not checked for this long.", ["backup.CopyOnlyFullCountsAsFull"] = "Let a copy-only full backup satisfy the full-backup requirement (it never resets the differential base).",
        ["backup.ExpectedRecoveryModel"] = "Any, Full (user databases must use FULL) or Inferred (a database that had log backups must keep them).", ["backup.InferenceLookbackDays"] = "How far back to look for log backups when inferring.",
        ["backup.GapLookbackDays"] = "How far back missed occurrences are examined and kept visible.", ["backup.JobNamePatterns"] = "SQL Agent jobs whose outcome counts as evidence (wildcards *).", ["backup.IncludeSystemDatabases"] = "Check full backups of master, model and msdb.",
        ["disk.Enabled"] = "Check disk space.", ["disk.WarningUsedPct"] = "Warning when used space is above this percent (default 70).", ["disk.CriticalUsedPct"] = "Critical above this percent.", ["disk.EmergencyUsedPct"] = "Emergency above this percent.",
        ["disk.WarningFreeGb"] = "Also warn when free space is below this many GB (0 = off).", ["disk.CriticalFreeGb"] = "Critical below this many GB free.", ["disk.EmergencyFreeGb"] = "Emergency below this many GB free.",
        ["disk.ClearMarginPct"] = "A level clears only when usage falls this many points below its threshold (prevents flapping).", ["disk.SustainedSamples"] = "Consecutive samples a level must hold before it is reported (Emergency is immediate).",
        ["disk.ForecastEnabled"] = "Estimate when a volume fills from its growth trend.", ["disk.ForecastMinHistoryHours"] = "History needed before a forecast is made.", ["disk.ForecastWarningDays"] = "Warn when the volume is forecast to fill within this many days.",
        ["disk.ForecastCriticalDays"] = "Critical when forecast to fill within this many days.", ["disk.ExcludeVolumes"] = "Volumes to ignore (wildcards, e.g. C:*).",
        ["alerting.UnreachableAfterFailures"] = "Consecutive failed availability checks before a server is Unreachable.", ["alerting.StaleAfterIntervals"] = "A collector is Stale after this many missed intervals.",
        ["alerting.SustainedEvaluations"] = "Evaluations a finding must hold before an incident opens.", ["alerting.ClearEvaluations"] = "Clean evaluations before an incident resolves.",
        ["alerting.ReminderMinutesCritical"] = "Reminder interval for unacknowledged Critical incidents.", ["alerting.ReminderMinutesWarning"] = "Reminder interval for unacknowledged Warning incidents.",
        ["alerting.EscalateAfterMinutes"] = "Escalate an unacknowledged incident after this long (a routing rule can override).", ["alerting.CooldownMinutes"] = "A problem returning within this time reopens the same incident quietly.",
        ["alerting.DowngradeNonProduction"] = "Route Critical findings on non-production connections as Warning.", ["alerting.MaxMessagesPerChannelPerMinute"] = "Storm protection: extra messages are grouped into a digest.",
        ["alerting.MaxDeliveryAttempts"] = "Attempts before a message becomes a dead letter.",
        ["performance.BaselineEnabled"] = "Compare readings with what is usual for the same time of day or week.",
        ["performance.BaselineMinHistoryDays"] = "Days of history needed before a baseline is used.",
        ["performance.BaselineFactor"] = "Unusual when at least this many times the 95th percentile of past readings for the same slot.",
        ["performance.BaselineSustainedSamples"] = "Readings in a row before it is reported.",
        ["performance.BaselineMinCpuPct"] = "CPU below this is never called unusual.",
        ["performance.BaselineSeverity"] = "Info: visible only. Warning: opens an incident.",
        ["azure.Enabled"] = "Check Azure resource use.",
        ["azure.CpuWarnPct"] = "Warn at this percent of the CPU limit.",
        ["azure.CpuCritPct"] = "Critical at this percent.",
        ["azure.IoWarnPct"] = "Warn at this percent of the data I/O and log write limits.",
        ["azure.IoCritPct"] = "Critical at this percent.",
        ["azure.WorkersWarnPct"] = "Warn at this percent of the worker thread limit.",
        ["azure.WorkersCritPct"] = "Critical at this percent.",
        ["azure.SessionsWarnPct"] = "Warn at this percent of the session limit.",
        ["azure.SessionsCritPct"] = "Critical at this percent.",
        ["azure.StorageWarnPct"] = "Warn at this percent of the maximum size.",
        ["azure.StorageCritPct"] = "Critical at this percent.",
        ["azure.SustainedSamples"] = "Five-minute readings in a row before it is reported (3 = 15 minutes).",
        ["performance.Enabled"] = "Check performance for this scope.",
        ["performance.CpuWarnPct"] = "Warn when SQL Server CPU stays at or above this percent.",
        ["performance.CpuCritPct"] = "Critical at or above this percent.",
        ["performance.CpuSustainedSamples"] = "Samples in a row (one per minute) before CPU is reported.",
        ["performance.GrantsPendingSamples"] = "Samples in a row with queries waiting for memory before it is reported.",
        ["performance.GrantsPendingCritical"] = "Critical at this many queries waiting.",
        ["performance.PleEnabled"] = "Judge page life expectancy against a guideline from the buffer pool size (weak signal).",
        ["performance.PleSustainedSamples"] = "Samples in a row below the guideline.",
        ["performance.IoMinOperations"] = "Disk latency is only judged in intervals with at least this many operations.",
        ["performance.DataReadWarnMs"] = "Warn when average data read latency is at or above this many ms.",
        ["performance.DataReadCritMs"] = "Critical at this latency.",
        ["performance.LogWriteWarnMs"] = "Warn when average log write latency is at or above this many ms.",
        ["performance.LogWriteCritMs"] = "Critical at this latency.",
        ["performance.IoSustainedSamples"] = "Samples in a row before latency is reported.",
        ["performance.LogUsedWarnPct"] = "Warn when a transaction log is this percent full.",
        ["performance.LogUsedCritPct"] = "Critical at this percent.",
        ["performance.TempDbWarnPct"] = "Warn when tempdb is this percent of its size limit.",
        ["performance.TempDbCritPct"] = "Critical at this percent.",
        ["performance.ThreadPoolSamples"] = "Samples in a row with THREADPOOL waits before it is reported.",
        ["performance.BlockingWarnSeconds"] = "Warn when a head blocker has kept someone waiting this long.",
        ["performance.BlockingCritSeconds"] = "Critical at this wait.",
        ["performance.LongTranWarnSeconds"] = "Warn when a transaction has been open this long.",
        ["performance.LongTranCritSeconds"] = "Critical at this age.",
        ["performance.DeadlockWindowMinutes"] = "Window used to count deadlocks.",
        ["performance.DeadlockWarnPerHour"] = "Warn at this many deadlocks per hour.",
        ["performance.DeadlockCritPerHour"] = "Critical at this many per hour.",
        ["performance.QueryWindowMinutes"] = "Window used to measure query activity.",
        ["performance.QueryDominantSharePct"] = "Report one query using at least this share of the CPU.",
        ["performance.QueryMinCpuSeconds"] = "...and at least this many CPU seconds in the window.",
        ["performance.QueryHighReadsPerExecution"] = "Advise on queries averaging at least this many logical reads per run.",
        ["performance.QueryMinExecutions"] = "Only for queries that ran at least this often.",
        ["performance.QuerySlowAvgSeconds"] = "Advise on queries averaging at least this many seconds per run.",
        ["performance.AdviceEnabled"] = "Gather index and statistics advice (once a day).",
        ["performance.MissingIndexMinScore"] = "Smallest missing-index score (cost x improvement x uses) worth advising.",
        ["performance.MissingIndexMinUses"] = "Smallest number of times the index was wanted.",
        ["performance.UnusedIndexMinUptimeDays"] = "Unused-index advice needs this many days of statistics since the last restart.",
        ["performance.UnusedIndexMinUpdates"] = "An unused index must have been written to at least this often.",
        ["performance.UnusedIndexMinSizeMb"] = "Ignore unused indexes smaller than this.",
        ["performance.FragmentationEnabled"] = "Measure index fragmentation (reads index pages: off unless you want it).",
        ["performance.FragmentationMinPages"] = "Only indexes of at least this many pages.",
        ["performance.FragmentationRebuildPct"] = "Advise REBUILD above this fragmentation.",
        ["performance.FragmentationReorganizePct"] = "Advise REORGANIZE above this fragmentation.",
        ["performance.StatsEnabled"] = "Advise on out-of-date statistics.",
        ["performance.StatsModificationPct"] = "Statistics are out of date when this percent of rows changed...",
        ["performance.StatsMinRows"] = "...on tables of at least this many rows...",
        ["performance.StatsStaleDays"] = "...and statistics are older than this many days.",
        ["performance.ConfigAdviceEnabled"] = "Advise on server and database configuration."
    };
    public static string Help(string policyKey, string property) => Help_.GetValueOrDefault($"{policyKey}.{property}", "");
}
