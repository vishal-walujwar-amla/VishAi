using Hangfire;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Ai;
using ReportScheduler.Services.Monitoring.Audit;
using ReportScheduler.Services.Monitoring.Alerts;
using ReportScheduler.Services.Monitoring.Actions;
using ReportScheduler.Services.Site24x7;

namespace ReportScheduler.Services.Monitoring;

public sealed record ConsoleBody(int TargetId, string? Database, string? Sql, bool AllowChanges, string? ConfirmText = null);
public sealed record ConnectionCheckBody(int[]? Ids);
public sealed record KillBody(int TargetId, int SessionId, string? Database = null);
public sealed record AnalyzeBody(int? TargetId, string? Database, bool All);
public sealed record ApplyBody(long RunId, string? RecId, bool Confirm);
public sealed record DeleteRunBody(long RunId);
/// <summary>ScanData (default on) also samples text columns for stored attack text; counts only.</summary>
public sealed record InvestigateBody(int TargetId, string? Database, DateTime From, DateTime To, string[]? Keywords, bool IncludeDataAudit, bool? ScanData = null);
public sealed record ChangeRunBody(int TargetId, string? Database, DateTime From, DateTime To, string? TableLike, string? UserLike, bool IncludeInserts, bool IncludeUpdates,
    bool DecodeValues, bool SchemaChanges, bool Statements, bool RowActivity, string? AuditFilePath);

/// <summary>JSON endpoints behind the Monitoring pages. All require sign-in; changes also require the custom header (CSRF guard).</summary>
public static class MonitorApi
{
    /// <summary>Cap per server when "all databases" is requested, to bound cost and time.</summary>
    public const int MaxDatabasesPerServer = 20;
    public const string CsrfHeader = "X-VishAi-Request";

    public static void MapMonitorApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/monitor").RequireAuthorization();

        // Browsers cannot add a custom header to a cross-site form post, so a forged request from another site is rejected here.
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(CsrfHeader))
                return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        api.MapGet("/fleet", async (FleetState state, NetworkZones zones, Microsoft.Extensions.Options.IOptions<MonitorOptions> opt, AppDbContext db, MonitorSettingsService settings, CancellationToken ct) =>
        {
            var counts = await db.MonitorAlerts.AsNoTracking().Where(a => a.ClosedUtc == null && a.ClearedUtc == null)
                .GroupBy(a => new { a.TargetId, a.Severity }).Select(g => new { g.Key.TargetId, g.Key.Severity, N = g.Count() }).ToListAsync(ct);
            var alerts = counts.GroupBy(c => c.TargetId).ToDictionary(g => g.Key.ToString(),
                g => new { warn = g.Where(c => c.Severity == "warn").Sum(c => c.N), crit = g.Where(c => c.Severity == "crit").Sum(c => c.N) });
            var zoneList = zones.All.Select(z => new { z.Zone, label = ZoneRules.Label(z.Zone), z.Down, z.SinceUtc, z.CheckedUtc, z.Servers, message = z.Down ? ZoneRules.DownMessage(z) : null });
            return Results.Ok(new { enabled = opt.Value.Enabled, pollSeconds = opt.Value.PollSeconds, items = state.All, alerts, zones = zoneList, thresholds = await settings.GetAsync(ct) });
        });

        api.MapPost("/fleet/refresh", (FleetCollector collector) => { collector.RequestRefresh(); return Results.Ok(new { ok = true }); });

        api.MapGet("/panels", async (int targetId, MonitorTargets targets, MonitorService monitor, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            string? platform = null, error = null;
            SqlPlatform? detected = null;
            try { detected = await monitor.DetectPlatformAsync(t, ct); platform = detected.Value.Label(); } catch (Exception ex) { error = MonitorService.FriendlyError(ex); }
            // Panels that do not exist on this platform (Azure views on SQL Server, Agent on Azure SQL Database...) are left out, not shown as "N/A".
            var panels = MonitorQueries.Panels.Where(p => detected is null || MonitorQueries.Get(p.Key, detected.Value) is not null);
            return Results.Ok(new
            {
                name = t.Name, server = t.Server, group = t.Group, allowChanges = t.AllowChanges, isBuiltIn = t.IsBuiltIn,
                database = t.Connection.InitialCatalog, platform, error,
                panels = panels.Select(p => new { p.Key, p.Label, p.Group, p.DatabaseScoped })
            });
        });

        // What is using one database's CPU: running requests, CPU history, top queries, waits and a verdict. Read-only.
        // Statement text keeps its literal values only for administrators (values in a WHERE clause are customer data).
        api.MapGet("/dbcpu", async (HttpContext http, int targetId, string database, MonitorTargets targets, DatabaseCpuService cpu, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(database) || !MonitorTargets.IsValidDatabaseName(database)) return Results.BadRequest(new { error = "Choose a database." });
            var t = await targets.GetAsync(targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            var rep = await cpu.AnalyzeAsync(t, database.Trim(), redact: !http.User.IsInRole("Admin"), ct);
            rep.CanKill = ReportScheduler.Pages.NavCatalog.CanCall(http.User, "POST", "/api/monitor/kill");
            return Results.Ok(rep);
        });

        // Every database of a server with its size and a health verdict (Azure SQL: read from master, so the whole logical server is listed).
        api.MapGet("/dbhealth", async (int targetId, bool? refresh, MonitorTargets targets, DatabaseHealthService health, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(targetId, ct);
            return t is null ? Results.NotFound(new { error = "Server not found." }) : Results.Ok(await health.GetAsync(t, refresh == true, ct));
        });

        api.MapGet("/dbhealth/all", async (bool? refresh, MonitorTargets targets, DatabaseHealthService health, CancellationToken ct) =>
        {
            var list = await targets.ListMonitoredAsync(ct);
            using var gate = new SemaphoreSlim(3);
            var results = await Task.WhenAll(list.Select(async t =>
            {
                await gate.WaitAsync(ct);
                try { return await health.GetAsync(t, refresh == true, ct); } finally { gate.Release(); }
            }));
            return Results.Ok(results);
        });

        api.MapGet("/databases", async (int targetId, MonitorTargets targets, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            var (list, warning) = await BackupEstimator.ListDatabasesAsync(t.Connection, ct);
            return Results.Ok(new { databases = list, current = t.Connection.InitialCatalog, warning });
        });

        api.MapGet("/panel", async (HttpContext http, int targetId, string panel, string? database, MonitorTargets targets, MonitorService monitor, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            var args = http.Request.Query.ToDictionary(q => q.Key, q => (string?)q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            return Results.Ok(await monitor.RunPanelAsync(t, panel, database, args, ct));
        });

        api.MapPost("/console", async (HttpContext http, ConsoleBody body, QueryConsole console, CancellationToken ct) =>
            Results.Ok(await console.RunAsync(http.User.Identity?.Name, body.TargetId, body.Database, body.Sql ?? "", body.AllowChanges, ct, http.User, body.ConfirmText)));

        api.MapPost("/kill", async (HttpContext http, KillBody body, QueryConsole console, CancellationToken ct) =>
            Results.Ok(await console.KillSessionAsync(http.User.Identity?.Name, body.TargetId, body.SessionId, ct, body.Database, http.User)));

        api.MapGet("/audit", async (int? take, AppDbContext db, CancellationToken ct) =>
            Results.Ok(await db.MonitorAudit.AsNoTracking().OrderByDescending(a => a.Id).Take(Math.Clamp(take ?? 200, 1, 1000)).ToListAsync(ct)));

        // ---------- connection check: every registered SQL connection at once ----------
        api.MapGet("/connections", async (AppDbContext db, FleetState state, MonitorTargets targets, CancellationToken ct) =>
        {
            var rows = await db.TargetDatabases.AsNoTracking().OrderBy(d => d.Name).ToListAsync(ct);
            var list = rows.Select(d =>
            {
                var live = state.Get(d.Id);
                string server = ""; try { server = targets.Describe(d.Id, d.ConnectionStringProtected); } catch { server = "(unreadable)"; }
                return new { d.Id, d.Name, server, d.IsActive, d.MonitorEnabled, d.LastCheckUtc, d.LastCheckOk, d.LastCheckMs, d.LastCheckMessage, liveState = live?.State, liveError = live?.Error, livePolledUtc = live?.LastPolledUtc };
            });
            return Results.Ok(list);
        });

        api.MapPost("/connections/check", async (ConnectionCheckBody body, ConnectionChecker checker, CancellationToken ct) =>
            Results.Ok(await checker.CheckAsync(body.Ids is { Length: > 0 } ? body.Ids : null, ct)));

        api.MapAlertsApi();
        api.MapSite24x7Api();
        api.MapDbaApi();
        api.MapSecurityApi();

        // ---------------- AI tuning ----------------
        api.MapGet("/ai/status", async (AiConfig ai, CancellationToken ct) =>
        {
            var c = await ai.GetAsync(ct);
            return Results.Ok(new { configured = !string.IsNullOrWhiteSpace(c.ApiKey), provider = c.Provider, providerLabel = c.ProviderLabel, model = c.Model, redactLiterals = c.RedactLiterals, keySource = c.KeySource });
        });

        // Tests the service ticked on the page (saved key), or the chosen one when none is given.
        api.MapPost("/ai/test", async (AiTestBody? body, AiConfig ai, IClaudeClient claude, CancellationToken ct) =>
        {
            var c = string.IsNullOrWhiteSpace(body?.Provider) ? await ai.GetAsync(ct) : await ai.ForAsync(AiProviders.Normalize(body!.Provider!.Trim().ToLowerInvariant()), ct);
            if (string.IsNullOrWhiteSpace(c.ApiKey)) return Results.Ok(new { ok = false, message = $"No {AiProviders.Short(c.Provider)} API key is saved yet. Paste it and press Save first." });
            try
            {
                var reply = await claude.CompleteAsync(c.ApiKey!, c.Model, "Reply with the single word OK.", "ping", 16, ct);
                return Results.Ok(new { ok = true, message = $"Connected to {c.ProviderLabel}. Model {c.Model} replied: {Clip(reply.Trim(), 80)}" });
            }
            catch (ClaudeApiException ex) { return Results.Ok(new { ok = false, message = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Ok(new { ok = false, message = ex.Message }); }
            catch (HttpRequestException ex) { return Results.Ok(new { ok = false, message = $"Could not reach {AiProviders.Short(c.Provider)}: " + ex.Message }); }
        });

        // The model ids the saved Gemini / OpenAI key may use (fills the page's model list).
        api.MapGet("/ai/models", async (string? provider, AiConfig ai, OtherAiClient other, CancellationToken ct) =>
        {
            var p = AiProviders.Normalize(provider?.Trim().ToLowerInvariant());
            if (p == AiProviders.Anthropic) return Results.Ok(new { ok = true, models = new[] { "claude-sonnet-5-5", "claude-opus-5-5", "claude-haiku-5-5", "claude-fable-5-2" } });
            var c = await ai.ForAsync(p, ct);
            if (string.IsNullOrWhiteSpace(c.ApiKey)) return Results.Ok(new { ok = false, message = $"Save the {AiProviders.Short(p)} API key first." });
            try { return Results.Ok(new { ok = true, models = (await other.ModelsAsync(p, c.ApiKey!, ct)).ToArray() }); }
            catch (ClaudeApiException ex) { return Results.Ok(new { ok = false, message = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Ok(new { ok = false, message = ex.Message }); }
            catch (HttpRequestException ex) { return Results.Ok(new { ok = false, message = $"Could not reach {AiProviders.Short(p)}: " + ex.Message }); }
        });

        api.MapGet("/tuning/runs", async (int? targetId, int? take, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.TuningRuns.AsNoTracking().AsQueryable();
            if (targetId is { } id) q = q.Where(r => r.TargetId == id);
            var runs = await q.OrderByDescending(r => r.Id).Take(Math.Clamp(take ?? 30, 1, 200)).ToListAsync(ct);
            return Results.Ok(runs.Select(r => new
            {
                r.Id, r.TargetId, r.TargetName, r.DatabaseName, r.CreatedUtc, r.Status, r.Summary, r.Error, r.Model, r.TriggeredBy,
                recommendations = TuningAdvisor.ReadRecommendations(r)
            }));
        });

        api.MapPost("/tuning/analyze", async (HttpContext http, AnalyzeBody body, MonitorTargets targets, TuningAdvisor advisor, AiConfig ai,
            IBackgroundJobClient jobs, CancellationToken ct) =>
        {
            var cfg = await ai.GetAsync(ct);
            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
                return Results.BadRequest(new { error = "Set the API key of your AI service first (Monitoring → Monitor & AI settings)." });

            var user = http.User.Identity?.Name;
            var queued = new List<object>();
            async Task Queue(MonitorTarget t, string? db)
            {
                var run = await advisor.CreateRunAsync(user, t, db, ct);
                jobs.Enqueue<TuningJob>(j => j.RunAsync(run.Id, CancellationToken.None));
                queued.Add(new { run.Id, run.TargetName, run.DatabaseName });
            }

            if (body.All)
            {
                foreach (var t in await targets.ListMonitoredAsync(ct))
                {
                    var (dbs, _) = await BackupEstimator.ListDatabasesAsync(t.Connection, ct);
                    foreach (var d in dbs.Take(MaxDatabasesPerServer)) await Queue(t, d);
                }
            }
            else
            {
                var t = await targets.GetAsync(body.TargetId ?? -1, ct);
                if (t is null) return Results.NotFound(new { error = "Server not found." });
                await Queue(t, body.Database);
            }
            return Results.Ok(new { queued });
        });

        // ---------------- change audit: who deleted / changed what ----------------
        api.MapGet("/changes/probe", async (int targetId, string? database, MonitorTargets targets, ChangeAuditService audit, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            try { return Results.Ok(await audit.ProbeAsync(t, database, ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Results.Ok(new { error = MonitorService.FriendlyError(ex) }); }
        });

        api.MapPost("/changes/run", async (HttpContext http, ChangeRunBody body, MonitorTargets targets, ChangeAuditRunner runner, IBackgroundJobClient jobs, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(body.TargetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            var database = string.IsNullOrWhiteSpace(body.Database) ? t.Connection.InitialCatalog : body.Database.Trim();
            if (!MonitorTargets.IsValidDatabaseName(database)) return Results.BadRequest(new { error = "Choose a database." });
            var options = new AuditOptions
            {
                From = body.From, To = body.To, TableLike = body.TableLike, UserLike = body.UserLike, IncludeInserts = body.IncludeInserts, IncludeUpdates = body.IncludeUpdates,
                DecodeValues = body.DecodeValues, SchemaChanges = body.SchemaChanges, Statements = body.Statements, RowActivity = body.RowActivity, AuditFilePath = body.AuditFilePath
            };
            try
            {
                var run = await runner.CreateAsync(http.User.Identity?.Name, t, database, options, ct);
                jobs.Enqueue<ChangeAuditJob>(j => j.RunAsync(run.Id, CancellationToken.None));
                return Results.Ok(new { run.Id });
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        // One click: everything suspicious in a database during a time frame, as a report. Read-only; optionally also queues the transaction-log audit for deleted/inserted rows.
        api.MapPost("/changes/investigate", async (HttpContext http, InvestigateBody body, MonitorTargets targets, SecurityInvestigator investigator, ChangeAuditRunner runner, IBackgroundJobClient jobs, MonitorAuditor auditor, ReportScheduler.Services.Operations.OperationTracker tracker, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(body.TargetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            var database = string.IsNullOrWhiteSpace(body.Database) ? t.Connection.InitialCatalog : body.Database.Trim();
            if (!MonitorTargets.IsValidDatabaseName(database)) return Results.BadRequest(new { error = "Choose a database." });
            var keywords = SecurityInvestigator.CleanKeywords(body.Keywords);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var op = tracker.BeginFor(http, "investigate", $"Security investigation of {t.Name} / {database}", "investigate");
            try
            {
                SecurityInvestigator.Validate(body.From, body.To, keywords);
                var report = await investigator.RunAsync(t, database, body.From, body.To, keywords, ct, (i, n, msg) => op.Report(step: i, total: n, message: msg), body.ScanData ?? true);
                if (body.IncludeDataAudit)
                {
                    var run = await runner.CreateAsync(http.User.Identity?.Name, t, database, new AuditOptions { From = body.From, To = body.To, IncludeInserts = true, IncludeUpdates = true, DecodeValues = true, SchemaChanges = false, Statements = false }, ct);
                    jobs.Enqueue<ChangeAuditJob>(j => j.RunAsync(run.Id, CancellationToken.None));
                    report.DataAuditRunId = run.Id;
                }
                await auditor.WriteAsync(http.User.Identity?.Name, t, report.Database, "SecurityScan", null, true, (int)sw.ElapsedMilliseconds,
                    $"Investigated {body.From:yyyy-MM-dd HH:mm} to {body.To:yyyy-MM-dd HH:mm}: verdict {report.Verdict}, {report.Counts.GetValueOrDefault("Critical")} critical, {report.Counts.GetValueOrDefault("High")} high" + (keywords.Count > 0 ? $", {keywords.Count} search term(s)" : ""));
                return Results.Ok(report);
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                op.Fail(MonitorService.FriendlyError(ex));
                await auditor.WriteAsync(http.User.Identity?.Name, t, database, "SecurityScan", null, false, (int)sw.ElapsedMilliseconds, MonitorService.FriendlyError(ex));
                return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) });
            }
        });

        api.MapInvestigationRuns();
        api.MapServerGroups();

        api.MapGet("/changes/runs", async (int? targetId, int? take, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.ChangeAuditRuns.AsNoTracking().AsQueryable();
            if (targetId is { } id) q = q.Where(r => r.TargetId == id);
            return Results.Ok(await q.OrderByDescending(r => r.Id).Take(Math.Clamp(take ?? 30, 1, 200))
                .Select(r => new { r.Id, r.TargetId, r.TargetName, r.DatabaseName, r.FromTime, r.ToTime, r.Status, r.Summary, r.Error, r.CreatedUtc, r.FinishedUtc, r.TriggeredBy })
                .ToListAsync(ct));
        });

        api.MapGet("/changes/run/{id:long}", async (long id, AppDbContext db, ChangeAuditRunner runner, CancellationToken ct) =>
        {
            var run = await db.ChangeAuditRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (run is null) return Results.NotFound(new { error = "That audit no longer exists." });
            var report = runner.ReadReport(run);
            return Results.Ok(new
            {
                run = new { run.Id, run.TargetId, run.TargetName, run.DatabaseName, run.FromTime, run.ToTime, run.Status, run.Summary, run.Error, run.CreatedUtc, run.FinishedUtc, run.TriggeredBy },
                report,
                unreadable = run.Status == "Completed" && report is null
            });
        });

        api.MapGet("/changes/run/{id:long}/export", async (long id, HttpContext http, AppDbContext db, ChangeAuditRunner runner, MonitorTargets targets, MonitorAuditor auditor, CancellationToken ct) =>
        {
            var run = await db.ChangeAuditRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            var report = run is null ? null : runner.ReadReport(run);
            if (run is null || report is null) return Results.NotFound(new { error = "That audit has no report to export." });
            var bytes = ChangeAuditExporter.Build(report);
            await auditor.WriteAsync(http.User.Identity?.Name, await targets.GetAsync(run.TargetId, ct), run.DatabaseName, "ChangeAuditExport", null, true, 0, $"Exported audit #{run.Id} to Excel ({bytes.Length / 1024:N0} KB)");
            var name = $"change-audit-{new string((run.DatabaseName ?? "db").Where(char.IsLetterOrDigit).ToArray())}-{run.FromTime:yyyyMMdd-HHmm}.xlsx";
            return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name);
        });

        api.MapPost("/changes/delete", async (DeleteRunBody body, AppDbContext db, CancellationToken ct) =>
        {
            var run = await db.ChangeAuditRuns.FirstOrDefaultAsync(r => r.Id == body.RunId, ct);
            if (run is null) return Results.NotFound(new { error = "That audit no longer exists." });
            if (run.Status is "Queued" or "Running" && run.CreatedUtc > DateTime.UtcNow.AddMinutes(-45))
                return Results.BadRequest(new { error = "This audit is still running." });
            db.ChangeAuditRuns.Remove(run);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });
        // Analyses pile up; let people tidy them. (The audit log is never deletable from the app.)
        api.MapPost("/tuning/delete", async (DeleteRunBody body, AppDbContext db, CancellationToken ct) =>
        {
            var run = await db.TuningRuns.FirstOrDefaultAsync(r => r.Id == body.RunId, ct);
            if (run is null) return Results.NotFound(new { error = "That analysis no longer exists." });
            if (run.Status is "Queued" or "Running" && run.CreatedUtc > DateTime.UtcNow.AddMinutes(-15))
                return Results.BadRequest(new { error = "This analysis is still running." });
            db.TuningRuns.Remove(run);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/tuning/apply", async (HttpContext http, ApplyBody body, TuningAdvisor advisor, CancellationToken ct) =>
        {
            var (ok, message) = await advisor.ApplyAsync(http.User.Identity?.Name, body.RunId, body.RecId ?? "", body.Confirm, ct);
            return Results.Ok(new { ok, message });
        });
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}

public sealed record AiTestBody(string? Provider);
