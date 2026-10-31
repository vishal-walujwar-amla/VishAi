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
    public static void MapZnodeUpgradeApi(this WebApplication app)
    {
        // Upgrade scripts can be large: the browser sends one file per request, so only these requests get a higher body limit
        // (a file of MaxFileBytes in base64 inside JSON) instead of the server-wide 30 MB.
        app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Path.StartsWithSegments("/api/znode-upgrade/scripts")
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
        {
            var list = new List<object>();
            if (await targets.GetAsync(MonitorTargets.SchedulerDbId, ct) is { } own) list.Add(new { @ref = "m:0", name = own.Name, group = "Registered servers", host = own.Server });
            foreach (var t in await db.TargetDatabases.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync(ct))
                if (await targets.GetAsync(t.Id, ct) is { } tt) list.Add(new { @ref = "m:" + t.Id, name = tt.Name, group = "Registered servers", host = tt.Server });
            var rights = await vault.RightsAsync(http.User.Identity?.Name, http.User.IsInRole("Admin"), ct);
            foreach (var s in await vault.ListAsync(rights, ct)) list.Add(new { @ref = "v:" + s.Id, name = s.Name, group = "Server Vault · " + s.Sheet, host = s.Host });
            foreach (var c in await saved.ListAsync(ct)) { var o = JsonSerializer.SerializeToElement(c, ZupText.Json); list.Add(new { @ref = o.GetProperty("ref").GetString(), name = o.GetProperty("name").GetString(), group = "Saved connections", host = o.GetProperty("summary").GetString() }); }
            return Results.Ok(list);
        });

        api.MapGet("/databases", async (string? @ref, ZupService svc, CancellationToken ct) => Results.Ok(await svc.DatabasesAsync(@ref, ct)));

        api.MapGet("/check", async (string? @ref, string? db, ZupService svc, HttpContext http, CancellationToken ct) => Results.Ok(await svc.CheckAsync(@ref, db, ct, ZupRights.Has(http.User, ZupRights.Manage))));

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

        api.MapPost("/runs", async (ZupRunBody b, ZupService svc, HttpContext http, CancellationToken ct) =>
        {
            var (id, errors, warnings) = await svc.CreateRunAsync(b, http.User.Identity?.Name, ct);
            return id is not null ? Results.Ok(new { id, warnings }) : Results.BadRequest(new { error = errors.FirstOrDefault(), errors, warnings });
        });

        api.MapGet("/runs", async (string? @ref, string? db, AppDbContext ctx, ZupService svc, CancellationToken ct) =>
        {
            await svc.SweepAsync(ct);
            var q = ctx.ZupRuns.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(@ref)) q = q.Where(r => r.ConnRef == @ref);
            if (!string.IsNullOrWhiteSpace(db)) q = q.Where(r => r.DatabaseName == db);
            return Results.Ok(await q.OrderByDescending(r => r.Id).Take(200).Select(r => new
            {
                r.Id, r.InstanceName, r.DatabaseName, r.Status, r.StartVersion, r.FinalVersion, r.FinalError, r.TotalSteps, r.CompletedSteps, r.HoldsLock,
                r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc, r.Notification
            }).ToListAsync(ct));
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
            var left = ZupEstimate.Remaining(steps.Select(x => (x.Status, est[x.ScriptId].Ms, x.Status == "Running" && x.StartedUtc is DateTime st ? (long)(now - st).TotalMilliseconds : 0L)));
            return Results.Ok(new
            {
                run = new
                {
                    r.Id, r.ConnRef, r.InstanceName, r.DatabaseName, r.Status, r.StartVersion, r.StartDescription, r.FinalVersion, r.FinalDescription, r.FinalError, r.FinalReadUtc,
                    r.TotalSteps, r.CompletedSteps, r.ActiveSeq, r.ActiveFile, r.CancelRequested, r.HoldsLock, r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc,
                    r.Notification, r.Error, server = r.TargetFingerprint.Split('|')[0],
                    progress = r.Status == "Running" && r.ActiveSeq is int a ? ZupNotify.Progress(a, r.TotalSteps, r.ActiveFile ?? "") : null,
                    remainingMs = r.Status is "Queued" or "Running" or "Paused" ? left.Ms : null, remainingComplete = left.Complete
                },
                steps = steps.Select(s => new
                {
                    s.Id, s.Seq, s.ScriptId, s.RevisionId, s.RevisionNo, latestRevisionId = latest.GetValueOrDefault(s.ScriptId), s.FileName, s.Sha256, s.FromVersion, s.ToVersion,
                    status = s.Status == "Skipped" ? "Skipped by User" : s.Status, s.Note, s.ExcludedBatches, s.ExclusionReason, s.StartBatch, s.BatchesDone, s.BatchesTotal,
                    s.FailedBatch, s.FailureKind, s.Error, s.ErrorNumber, s.ErrorLine, s.TranOpenAtFailure, s.TranStartBatch, s.VersionAfter, s.Attempts, s.DurationMs, s.StartedUtc, s.FinishedUtc,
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

    private static byte[] Bom(string text) => new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();
}
