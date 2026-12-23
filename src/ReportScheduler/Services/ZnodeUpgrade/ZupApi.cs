using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Toolkit;

namespace ReportScheduler.Services.ZnodeUpgrade;

/// <summary>/api/znode-upgrade: rights per request from <see cref="ZupRights"/> (library writes administrators only, runs need znode.run). Credentials never leave the server.</summary>
public static class ZupApi
{
    /// <summary>The instances a person may pick (registered servers, their Server Vault sheets, saved connections), as references only.</summary>
    public static async Task<List<object>> InstancesAsync(ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct)
    {
        var list = new List<object>();
        // Guardrails: the application's own connection (m:0) is never offered as a place to run scripts; register the server to use its other databases.
        foreach (var t in await db.TargetDatabases.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync(ct))
            if (await targets.GetAsync(t.Id, ct) is { } tt) list.Add(new { @ref = "m:" + t.Id, name = tt.Name, group = "Registered servers", host = tt.Server });
        var rights = await vault.RightsAsync(http.User.Identity?.Name, http.User.IsInRole("Admin"), ct);
        foreach (var s in await vault.ListAsync(rights, ct)) list.Add(new { @ref = "v:" + s.Id, name = s.Name, group = "Server Vault · " + s.Sheet, host = s.Host });
        foreach (var c in await saved.ListAsync(ct)) { var o = JsonSerializer.SerializeToElement(c, ZupText.Json); list.Add(new { @ref = o.GetProperty("ref").GetString(), name = o.GetProperty("name").GetString(), group = "Saved connections", host = o.GetProperty("summary").GetString() }); }
        return list;
    }

    public static void MapZnodeUpgradeApi(this WebApplication app)
    {
        // Upgrade scripts can be large: the browser sends one file per request, so only these requests get a higher body limit
        // (a file of MaxFileBytes in base64 inside JSON) instead of the server-wide 30 MB.
        app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method) && (ctx.Request.Path.StartsWithSegments("/api/znode-upgrade/scripts") || ctx.Request.Path.StartsWithSegments("/api/znode-upgrade/projects"))
                && ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f)
            {
                var max = ctx.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<ZupOptions>>().Value.MaxFileBytes;
                f.MaxRequestBodySize = (long)max * 4 / 3 + 1024 * 1024;
            }
            await next();
        });

        var api = app.MapGroup("/api/znode-upgrade").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            var need = ZupRights.Required(req.Method, req.Path.Value ?? "");
            if (!ZupRights.Has(ctx.HttpContext.User, need))
                return Results.Json(new { error = need == ZupRights.Manage ? "Only administrators can upload, edit or arrange the shared upgrade scripts."
                    : need == ZupRights.Run ? "Your role may not run upgrades (permission \"ZnodeUpgrade: run upgrades\")." : "Your role may not open ZnodeUpgrade." }, statusCode: 403);
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (ZupException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (SqlException ex) { return Results.BadRequest(new { error = ZupText.Sanitize(MonitorService.FriendlyError(ex)) }); }
        });

        api.MapGet("/instances", async (ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
            Results.Ok(await InstancesAsync(vault, targets, saved, db, http, ct)));

        api.MapGet("/databases", async (string? @ref, ZupService svc, CancellationToken ct) => Results.Ok(await svc.DatabasesAsync(@ref, ct)));

        api.MapGet("/check", async (string? @ref, string? db, int? projectId, ZupService svc, HttpContext http, CancellationToken ct) => Results.Ok(await svc.CheckAsync(@ref, db, ct, ZupRights.Has(http.User, ZupRights.Manage), projectId)));

        // ---- client projects: stages, saved plan, post-migration scripts
        api.MapGet("/projects", async (ZupProjects pr, CancellationToken ct) => Results.Ok(await pr.ListAsync(ct)));
        api.MapPost("/projects", async (ZupProjectBody b, ZupProjects pr, HttpContext http, CancellationToken ct) => Results.Ok(new { id = await pr.CreateAsync(b, http.User.Identity?.Name, ct) }));
        api.MapPut("/projects/{id:int}", async (int id, ZupProjectBody b, ZupProjects pr, HttpContext http, CancellationToken ct) => { await pr.UpdateAsync(id, b, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapDelete("/projects/{id:int}", async (int id, ZupProjects pr, HttpContext http, CancellationToken ct) => { await pr.ArchiveAsync(id, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapPut("/projects/{id:int}/envs", async (int id, ZupEnvBody b, ZupProjects pr, HttpContext http, CancellationToken ct) => { await pr.SaveEnvAsync(id, b, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapDelete("/projects/{id:int}/envs/{envId:int}", async (int id, int envId, ZupProjects pr, CancellationToken ct) => { await pr.DeleteEnvAsync(id, envId, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/projects/save", async (ZupSaveProjectBody b, ZupProjects pr, HttpContext http, CancellationToken ct) => Results.Ok(new { id = await pr.SaveAllAsync(b, http.User.Identity?.Name, ct) }));
        api.MapPut("/projects/{id:int}/plan", async (int id, ZupPlanBody b, ZupProjects pr, HttpContext http, CancellationToken ct) => { await pr.SavePlanAsync(id, b, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapGet("/projects/{id:int}/scripts", async (int id, ZupService svc, CancellationToken ct) => Results.Ok(await svc.ProjectScriptListAsync(id, ct)));
        api.MapPost("/projects/{id:int}/scripts/upload", async (int id, ZupUpload[] files, ZupService svc, AppDbContext ctx, HttpContext http, CancellationToken ct) =>
        {
            if (!await ctx.ZupProjects.AnyAsync(p => p.Id == id && !p.IsArchived, ct)) return Results.NotFound(new { error = "Project not found." });
            if (files is null || files.Length == 0) return Results.BadRequest(new { error = "Choose one or more .sql files." });
            return Results.Ok(await svc.UploadAsync(files, http.User.Identity?.Name, ct, id));
        });
        api.MapPost("/projects/{id:int}/scripts/order", async (int id, ZupOrderBody b, ZupService svc, HttpContext http, CancellationToken ct) => { await svc.OrderAsync(b.Ids ?? Array.Empty<int>(), http.User.Identity?.Name, ct, id); return Results.Ok(new { ok = true }); });
        api.MapPost("/projects/{id:int}/scripts/{sid:int}/revisions", async (int id, int sid, ZupRevisionBody b, ZupService svc, HttpContext http, CancellationToken ct) =>
        { await svc.EnsureProjectScriptAsync(id, sid, ct); return Results.Ok(await svc.SaveRevisionAsync(sid, b, http.User.Identity?.Name, ct)); });
        api.MapPut("/projects/{id:int}/scripts/{sid:int}", async (int id, int sid, ZupScriptSettings b, ZupService svc, HttpContext http, CancellationToken ct) =>
        { await svc.EnsureProjectScriptAsync(id, sid, ct); await svc.UpdateSettingsAsync(sid, b with { FromVersion = null, ToVersion = null, UseDetected = null }, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapDelete("/projects/{id:int}/scripts/{sid:int}", async (int id, int sid, ZupService svc, HttpContext http, CancellationToken ct) =>
        { await svc.EnsureProjectScriptAsync(id, sid, ct); await svc.ArchiveAsync(sid, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });

        // ---- Azure SQL Database readiness: read-only scan; a cleanup script becomes a post-migration script of the project (never run here)
        api.MapPost("/azure/scan", async (ZupAzureBody b, ZupService svc, AppDbContext ctx, HttpContext http, CancellationToken ct) =>
        {
            await using var c = await svc.OpenAsync(b.Ref, b.Database, ct);
            var findings = await ZupAzureReadiness.ScanAsync(c, ct);
            var scan = new ZupCompatScan { ProjectId = b.ProjectId, Stage = b.Stage, ConnRef = b.Ref!, DatabaseName = b.Database!.Trim(), FindingsJson = ZupAzureReadiness.Json(findings),
                Blockers = findings.Count(f => f.Severity == "Blocker"), Warnings = findings.Count(f => f.Severity != "Blocker"), CreatedBy = http.User.Identity?.Name };
            ctx.ZupCompatScans.Add(scan); await ctx.SaveChangesAsync(ct);
            return Results.Ok(new { scan.Id, scan.Blockers, scan.Warnings, scan.CreatedUtc, findings });
        });
        api.MapGet("/azure/scans/{id:long}", async (long id, AppDbContext ctx, CancellationToken ct) =>
            await ctx.ZupCompatScans.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is { } s
                ? Results.Ok(new { s.Id, s.ProjectId, s.Stage, s.DatabaseName, s.Blockers, s.Warnings, s.CreatedBy, s.CreatedUtc, findings = ZupAzureReadiness.Parse(s.FindingsJson) })
                : Results.NotFound(new { error = "Scan not found." }));
        api.MapGet("/azure/scans/{id:long}/cleanup.sql", async (long id, string? pick, AppDbContext ctx, HttpContext http, CancellationToken ct) =>
        {
            var s = await ctx.ZupCompatScans.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Results.NotFound(new { error = "Scan not found." });
            var sql = AzureRules.CleanupScript(Pick(ZupAzureReadiness.Parse(s.FindingsJson), pick), s.DatabaseName, http.User.Identity?.Name ?? "", DateTime.UtcNow);
            return Results.File(Bom(sql), "application/sql", $"AzureSqlCleanup_{s.DatabaseName}_{DateTime.UtcNow:yyyyMMdd}.sql");
        });
        api.MapPost("/projects/{id:int}/cleanup", async (int id, ZupCleanupBody b, ZupService svc, AppDbContext ctx, HttpContext http, CancellationToken ct) =>
        {
            var s = await ctx.ZupCompatScans.AsNoTracking().FirstOrDefaultAsync(x => x.Id == b.ScanId, ct);
            if (s is null) return Results.NotFound(new { error = "Scan not found." });
            if (!await ctx.ZupProjects.AnyAsync(p => p.Id == id && !p.IsArchived, ct)) return Results.NotFound(new { error = "Project not found." });
            var chosen = Pick(ZupAzureReadiness.Parse(s.FindingsJson), b.Pick);
            if (chosen.Count == 0) return Results.BadRequest(new { error = "Tick the objects to remove." });
            var sql = AzureRules.CleanupScript(chosen, s.DatabaseName, http.User.Identity?.Name ?? "", DateTime.UtcNow);
            var name = $"AzureSqlCleanup_{s.DatabaseName}_{DateTime.UtcNow:yyyyMMdd_HHmm}.sql";
            return Results.Ok(await svc.UploadAsync(new[] { new ZupUpload(name, Convert.ToBase64String(Encoding.UTF8.GetBytes(sql))) }, http.User.Identity?.Name, ct, id));
        });

        // ---- shared script library
        api.MapGet("/scripts", async (ZupService svc, CancellationToken ct) => Results.Ok(await svc.ScriptListAsync(ct)));

        api.MapGet("/scripts/{id:int}", async (int id, AppDbContext db, ZupService svc, CancellationToken ct) =>
        {
            var rev = await db.ZupScripts.AsNoTracking().Where(s => s.Id == id).Select(s => (int?)s.CurrentRevisionId).FirstOrDefaultAsync(ct);
            return rev is null ? Results.NotFound(new { error = "Script not found." }) : Results.Ok(await svc.RevisionDtoAsync(rev.Value, ct));
        });

        api.MapGet("/revisions/{id:int}", async (int id, ZupService svc, CancellationToken ct) =>
            await svc.RevisionDtoAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound(new { error = "Revision not found." }));

        api.MapGet("/revisions/{id:int}/download", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var r = await db.ZupRevisions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Results.NotFound(new { error = "Revision not found." });
            var name = await db.ZupScripts.AsNoTracking().Where(s => s.Id == r.ScriptId).Select(s => s.FileName).FirstAsync(ct);
            return Results.File(Bom(r.Content), "application/sql", $"{Path.GetFileNameWithoutExtension(name)}_r{r.RevisionNo}.sql");
        });

        // the current text of a library script under its own file name, ready to share (uploading it elsewhere keeps the name)
        api.MapGet("/scripts/{id:int}/download", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var s = await db.ZupScripts.AsNoTracking().Where(x => x.Id == id && !x.IsArchived).Select(x => new { x.FileName, x.CurrentRevisionId }).FirstOrDefaultAsync(ct);
            var text = s is null ? null : await db.ZupRevisions.AsNoTracking().Where(r => r.Id == s.CurrentRevisionId).Select(r => r.Content).FirstOrDefaultAsync(ct);
            return s is null || text is null ? Results.NotFound(new { error = "Script not found." }) : Results.File(Bom(text), "application/sql", s.FileName);
        });

        // the whole library (or ?ids=1,2,3) as a zip, numbered in run order, with a README
        api.MapGet("/scripts/download.zip", async (string? ids, ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            var pick = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => int.TryParse(x, out var n) ? n : 0).Where(n => n > 0).ToHashSet();
            var (zip, _) = await svc.LibraryZipAsync(pick, http.User.Identity?.Name, ct);
            return Results.File(zip, "application/zip", $"ZnodeUpgradeScripts_{DateTime.UtcNow:yyyyMMdd_HHmm}.zip");
        });

        api.MapPost("/scripts/upload", async (ZupUpload[] files, ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            if (files is null || files.Length == 0) return Results.BadRequest(new { error = "Choose one or more .sql files." });
            return Results.Ok(await svc.UploadAsync(files, http.User.Identity?.Name, ct));
        });

        api.MapPost("/scripts/{id:int}/revisions", async (int id, ZupRevisionBody body, ZupService svc, HttpContext http, CancellationToken ct) =>
            Results.Ok(await svc.SaveRevisionAsync(id, body, http.User.Identity?.Name, ct)));

        api.MapPut("/scripts/{id:int}", async (int id, ZupScriptSettings body, ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.UpdateSettingsAsync(id, body, http.User.Identity?.Name, ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/scripts/order", async (ZupOrderBody body, ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.OrderAsync(body.Ids ?? Array.Empty<int>(), http.User.Identity?.Name, ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/scripts/arrange", async (ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.ArrangeByVersionAsync(http.User.Identity?.Name, ct);
            return Results.Ok(new { ok = true });
        });

        api.MapDelete("/scripts/{id:int}", async (int id, ZupService svc, HttpContext http, CancellationToken ct) =>
            await svc.ArchiveAsync(id, http.User.Identity?.Name, ct) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Script not found." }));

        // ---- optional backup and restore
        api.MapGet("/dbops", async (string? @ref, string? db, ZupDbOps ops, CancellationToken ct) => Results.Ok(await ops.StateAsync(@ref, db, ct)));
        api.MapGet("/dbops/{id:long}", async (long id, AppDbContext ctx, ZupDbOps ops, CancellationToken ct) =>
            await ctx.ZupDbOps.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct) is { } o ? Results.Ok(ops.Dto(o)) : Results.NotFound(new { error = "Not found." }));
        api.MapPost("/dbops/backup", async (ZupBackupBody b, ZupDbOps ops, HttpContext http, CancellationToken ct) => Results.Ok(new { id = await ops.StartBackupAsync(b, http.User.Identity?.Name, ct) }));
        api.MapPost("/dbops/restore/read", async (ZupReadBody b, ZupDbOps ops, CancellationToken ct) => Results.Ok(await ops.ReadAsync(b, ct)));
        api.MapPost("/dbops/restore", async (ZupRestoreBody b, ZupDbOps ops, HttpContext http, CancellationToken ct) => Results.Ok(new { id = await ops.StartRestoreAsync(b, http.User.Identity?.Name, ct) }));

        // ---- runs
        api.MapPost("/runs/validate", async (ZupRunBody b, ZupService svc, CancellationToken ct) => Results.Ok(await svc.ValidateAsync(b, ct)));

        api.MapPost("/runs", async (ZupRunBody b, ZupService svc, ReportScheduler.Services.Guardrails.WriteGate gate, HttpContext http, CancellationToken ct) =>
        {
            // Guardrails: lock switch, application database, vault grant, Allow changes, and the database name typed for a production server.
            var g = await gate.CheckAsync(new("ZnodeUpgrade", b.Ref ?? "", b.Database, null, http.User, null, b.ConfirmText, Summary: "start run"), ct);
            if (!g.Allowed) return Results.Json(g.ToJson(), statusCode: StatusCodes.Status409Conflict);
            var (id, errors, warnings) = await svc.CreateRunAsync(b, http.User.Identity?.Name, ct);
            return id is not null ? Results.Ok(new { id, warnings }) : Results.BadRequest(new { error = errors.FirstOrDefault(), errors, warnings });
        });

        api.MapGet("/runs", async (string? @ref, string? db, AppDbContext ctx, ZupService svc, CancellationToken ct) =>
        {
            await svc.SweepAsync(ct);
            var q = ctx.ZupRuns.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(@ref)) q = q.Where(r => r.ConnRef == @ref);
            if (!string.IsNullOrWhiteSpace(db)) q = q.Where(r => r.DatabaseName == db);
            var now = DateTime.UtcNow;
            return Results.Ok((await q.OrderByDescending(r => r.Id).Take(200).ToListAsync(ct)).Select(r =>
            {
                var t = ZupTiming.Of(r.ExecMs, r.Status == "Running", r.StartedUtc, r.FirstStartedUtc, r.FinishedUtc, now);
                return new
                {
                    r.Id, r.InstanceName, r.DatabaseName, r.Status, r.StartVersion, r.FinalVersion, r.FinalError, r.TotalSteps, r.CompletedSteps, r.HoldsLock,
                    r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc, r.Notification, execMs = t.ExecMs, elapsedMs = t.ElapsedMs, waitingMs = t.WaitingMs
                };
            }));
        });

        // Clear history (administrators): finished runs and their logs; open runs are always kept
        api.MapPost("/history/clear", async (ZupClearBody b, ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            var (deleted, kept) = await svc.ClearHistoryAsync(b.RunIds ?? Array.Empty<long>(), http.User.Identity?.Name, ct);
            return Results.Ok(new { deleted, kept });
        });

        // every run that still holds its database (queued, running or waiting for a decision): the page reopens them after any navigation
        api.MapGet("/runs/open", async (bool? light, AppDbContext ctx, ZupService svc, CancellationToken ct) =>
        {
            await svc.SweepAsync(ct);
            var runs = await ctx.ZupRuns.AsNoTracking().Where(r => r.HoldsLock).OrderByDescending(r => r.Id).Take(50).ToListAsync(ct);
            var since = DateTime.UtcNow.AddDays(-14);
            // light: only the runs that hold a database (the app-wide pop-up asks on every page); the resumable stopped runs cost a check each
            var stopped = light == true ? new List<ZupRun>() : await ctx.ZupRuns.AsNoTracking()
                .Where(r => r.Status == "Stopped" && r.FinishedUtc > since && !ctx.ZupRuns.Any(n => n.TargetKey == r.TargetKey && n.Id > r.Id))
                .OrderByDescending(r => r.Id).Take(20).ToListAsync(ct);
            var resumable = new List<(ZupRun Run, ResumeCheck Check)>();
            foreach (var r in stopped) { var c = await svc.ResumeInfoAsync(r, ct); if (c.Can) resumable.Add((r, c)); }
            // the client project of each run, for the app-wide "Znode is upgrading" notifier
            var pids = runs.Concat(resumable.Select(x => x.Run)).Where(r => r.ProjectId != null).Select(r => r.ProjectId!.Value).Distinct().ToList();
            var projects = await ctx.ZupProjects.AsNoTracking().Where(p => pids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.ClientName, ct);
            return Results.Ok(runs.Select(r => (r, (ResumeCheck?)null)).Concat(resumable.Select(x => (x.Run, (ResumeCheck?)x.Check))).Select(x => new
            {
                x.Item1.Id, x.Item1.ConnRef, x.Item1.InstanceName, x.Item1.DatabaseName, x.Item1.Status, x.Item1.ProjectId, projectName = x.Item1.ProjectId is int pid ? projects.GetValueOrDefault(pid) : null, x.Item1.Stage, x.Item1.TotalSteps, x.Item1.CompletedSteps,
                x.Item1.ActiveFile, x.Item1.CreatedBy, x.Item1.CreatedUtc, x.Item1.StartedUtc, x.Item1.FinishedUtc,
                progress = x.Item1.Status == "Running" && x.Item1.ActiveSeq is int a ? ZupNotify.Progress(a, x.Item1.TotalSteps, x.Item1.ActiveFile ?? "")
                    : x.Item2 is { } rc ? $"Stopped at Step {rc.NextSeq} of {x.Item1.TotalSteps}: can be resumed" : null,
                resume = x.Item2 is { } c2 ? new { nextSeq = c2.NextSeq, left = c2.Left } : null
            }));
        });

        api.MapGet("/runs/{id:long}", async (long id, long? afterLog, AppDbContext ctx, ZupService svc, CancellationToken ct) =>
        {
            await svc.SweepAsync(ct);
            var r = await ctx.ZupRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Results.NotFound(new { error = "Run not found." });
            var steps = await ctx.ZupRunSteps.AsNoTracking().Where(s => s.RunId == id).OrderBy(s => s.Seq).ToListAsync(ct);
            var issues = await ctx.ZupIssues.AsNoTracking().Where(i => i.RunId == id).OrderBy(i => i.Id).ToListAsync(ct);
            var logs = await ctx.ZupRunLogs.AsNoTracking().Where(l => l.RunId == id && l.Id > (afterLog ?? 0)).OrderBy(l => l.Id).Take(1000).ToListAsync(ct);
            var scriptIds = steps.Select(x => x.ScriptId).ToList();
            var latest = await ctx.ZupScripts.AsNoTracking().Where(s => scriptIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.CurrentRevisionId, ct);
            var revIds = steps.Select(x => x.RevisionId).ToList();
            var sizes = await ctx.ZupRevisions.AsNoTracking().Where(x => revIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.SizeBytes, ct);
            var est = ZupEstimate.For(steps.Select(x => (x.ScriptId, sizes.GetValueOrDefault(x.RevisionId))).DistinctBy(x => x.ScriptId), await svc.HistoryAsync(ct));
            var now = DateTime.UtcNow;
            var times = ZupTiming.Of(r.ExecMs, r.Status == "Running", r.StartedUtc, r.FirstStartedUtc, r.FinishedUtc, now);
            var left = ZupEstimate.Remaining(steps.Select(x => (x.Status, est[x.ScriptId].Ms, x.Status == "Running" && x.StartedUtc is DateTime st ? (long)(now - st).TotalMilliseconds : 0L)));
            var resume = r.Status == "Stopped" ? await svc.ResumeInfoAsync(r, ct) : null;
            return Results.Ok(new
            {
                run = new
                {
                    r.Id, r.ConnRef, r.InstanceName, r.DatabaseName, r.Status, r.StartVersion, r.StartDescription, r.FinalVersion, r.FinalDescription, r.FinalError, r.FinalReadUtc,
                    r.TotalSteps, r.CompletedSteps, r.ActiveSeq, r.ActiveFile, r.CancelRequested, r.HoldsLock, r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc,
                    r.Notification, r.Error, server = r.TargetFingerprint.Split('|')[0], r.FirstStartedUtc,
                    execMs = times.ExecMs, elapsedMs = times.ElapsedMs, waitingMs = times.WaitingMs,
                    progress = r.Status == "Running" && r.ActiveSeq is int a ? ZupNotify.Progress(a, r.TotalSteps, r.ActiveFile ?? "") : null,
                    remainingMs = r.Status is "Queued" or "Running" or "Paused" ? left.Ms : null, remainingComplete = left.Complete,
                    queuedMs = r.Status == "Queued" ? (long?)(now - (r.HeartbeatUtc ?? r.CreatedUtc)).TotalMilliseconds : null,
                    resume = resume is null ? null : new { can = resume.Can, why = resume.Why, nextSeq = resume.NextSeq, left = resume.Left, needsDecision = resume.NeedsDecision }
                },
                steps = steps.Select(s => new
                {
                    s.Id, s.Seq, s.ScriptId, s.RevisionId, s.RevisionNo, latestRevisionId = latest.GetValueOrDefault(s.ScriptId), s.FileName, s.Sha256, s.FromVersion, s.ToVersion,
                    status = s.Status == "Skipped" ? "Skipped by User" : s.Status, s.Note, s.ExcludedBatches, s.ExclusionReason, s.StartBatch, s.BatchesDone, s.BatchesTotal,
                    s.FailedBatch, s.FailureKind, s.Error, s.ErrorNumber, s.ErrorLine, s.TranOpenAtFailure, s.TranStartBatch, s.Atomic, s.NoTransaction, s.TotalMs, s.VersionAfter, s.Attempts, s.DurationMs, s.StartedUtc, s.FinishedUtc,
                    estimateMs = est[s.ScriptId].Ms, estimateSource = est[s.ScriptId].Source
                }),
                issues = issues.Select(i => new
                {
                    i.Id, i.Seq, i.ScriptId, i.FileName, i.RevisionId, i.RevisionNo, i.Kind, i.Batch, i.Line, sql = i.SqlText, i.Error, i.ErrorNumber, i.Reason, i.UserName, i.Utc,
                    i.Resolution, i.ResolvedBy, i.ResolvedUtc, status = ZupService.StatusOf(i), notApplied = ZupService.NotApplied(i)
                }),
                logs = logs.Select(l => new { l.Id, l.Seq, l.Utc, l.Level, l.Batch, l.Line, l.DurationMs, l.Text })
            });
        });

        api.MapGet("/runs/{id:long}/retry-plan", async (long id, int? revisionId, ZupService svc, CancellationToken ct) => Results.Ok(await svc.RetryPlanAsync(id, revisionId, ct)));

        api.MapPost("/runs/{id:long}/retry", async (long id, ZupRetryBody b, ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            var (ok, errors, warnings) = await svc.RetryAsync(id, b, http.User.Identity?.Name, ct);
            return ok ? Results.Ok(new { ok, warnings }) : Results.BadRequest(new { error = errors.FirstOrDefault(), errors, warnings });
        });

        api.MapGet("/runs/{id:long}/ignore-check", async (long id, ZupService svc, CancellationToken ct) => Results.Ok(await svc.IgnoreCheckAsync(id, ct)));

        api.MapPost("/runs/{id:long}/ignore", async (long id, ZupIgnoreBody b, ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            await svc.IgnoreAsync(id, b, http.User.Identity?.Name, ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/runs/{id:long}/stop", async (long id, ZupService svc, HttpContext http, CancellationToken ct) =>
            Results.Ok(new { message = await svc.StopAsync(id, http.User.Identity?.Name, ct) }));

        // a stopped run continues as the same run (same counter, attempts, execution time and history); refused with the reason when it cannot
        api.MapPost("/runs/{id:long}/resume", async (long id, ZupService svc, HttpContext http, CancellationToken ct) =>
            Results.Ok(new { message = await svc.ResumeAsync(id, http.User.Identity?.Name, ct) }));

        api.MapGet("/runs/{id:long}/report.csv", async (long id, ZupService svc, CancellationToken ct) =>
        {
            var (_, _, issues) = await svc.ReportDataAsync(id, ct);
            return Results.File(Bom(ZupService.ReportCsv(issues)), "text/csv", $"znode-upgrade-{id}-changes-not-applied.csv");
        });

        api.MapGet("/runs/{id:long}/report.html", async (long id, ZupService svc, CancellationToken ct) =>
        {
            var (run, steps, issues) = await svc.ReportDataAsync(id, ct);
            return Results.File(Encoding.UTF8.GetBytes(ZupService.ReportHtml(run, steps, issues)), "text/html", $"znode-upgrade-{id}-report.html");
        });

        api.MapGet("/runs/{id:long}/files.zip", async (long id, ZupService svc, CancellationToken ct) =>
            Results.File(await svc.ReportZipAsync(id, ct), "application/zip", $"znode-upgrade-{id}-changes-and-scripts.zip"));
    }

    /// <summary>The findings at the given positions ("0,3,7"); the client never sends SQL, only which rows of the stored scan it means.</summary>
    private static List<AzureFinding> Pick(List<AzureFinding> all, string? pick)
    {
        var idx = (pick ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => int.TryParse(x, out var n) ? n : -1).Where(n => n >= 0 && n < all.Count).ToHashSet();
        return all.Where((_, i) => idx.Contains(i)).ToList();
    }

    private static byte[] Bom(string text) => new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();
}
