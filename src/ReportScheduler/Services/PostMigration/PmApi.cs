using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Toolkit;
using ReportScheduler.Services.ZnodeUpgrade;

namespace ReportScheduler.Services.PostMigration;

/// <summary>/api/post-migration: rights per request from <see cref="PmRights"/> (menus and scripts administrators only, runs need postmig.run). Credentials never leave the server.</summary>
public static class PmApi
{
    public static void MapPostMigrationApi(this WebApplication app)
    {
        // scripts can be large: only uploads get a body limit of one file of MaxFileBytes in base64
        app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Path.StartsWithSegments("/api/post-migration/menus") && ctx.Request.Path.Value!.EndsWith("/scripts/upload", StringComparison.OrdinalIgnoreCase)
                && ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f)
            {
                var max = ctx.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<ZupOptions>>().Value.MaxFileBytes;
                f.MaxRequestBodySize = (long)max * 4 / 3 + 1024 * 1024;
            }
            await next();
        });

        var api = app.MapGroup("/api/post-migration").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            var need = PmRights.Required(req.Method, req.Path.Value ?? "");
            if (!PmRights.Has(ctx.HttpContext.User, need))
                return Results.Json(new { error = need == PmRights.Manage ? "Only administrators can add menus and upload or change their scripts."
                    : need == PmRights.Run ? "Your role may not run Post 10x Migration scripts (permission \"Post 10x Migration: run scripts\")." : "Your role may not open Post 10x Migration." }, statusCode: 403);
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (ZupException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (SqlException ex) { return Results.BadRequest(new { error = ZupText.Sanitize(MonitorService.FriendlyError(ex)) }); }
        });

        // ---- connections (the same instance list as ZnodeUpgrade)
        api.MapGet("/instances", async (ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
            Results.Ok(await ZupApi.InstancesAsync(vault, targets, saved, db, http, ct)));
        api.MapGet("/databases", async (string? @ref, ZupService zup, CancellationToken ct) => Results.Ok(await zup.DatabasesAsync(@ref, ct)));
        api.MapPost("/connections/test", async (PmConnBody b, PmService svc, CancellationToken ct) => Results.Ok(await svc.TestAsync(b, ct)));

        // ---- menus
        api.MapGet("/menus", async (PmService svc, CancellationToken ct) => Results.Ok(await svc.MenusAsync(ct)));
        api.MapPost("/menus", async (PmMenuBody b, PmService svc, HttpContext http, CancellationToken ct) => Results.Ok(new { id = await svc.CreateMenuAsync(b, http.User.Identity?.Name, ct) }));
        api.MapPost("/menus/order", async (PmOrderBody b, PmService svc, CancellationToken ct) => { await svc.OrderMenusAsync(b.Ids ?? Array.Empty<int>(), ct); return Results.Ok(new { ok = true }); });
        api.MapGet("/menus/{id:int}", async (int id, PmService svc, CancellationToken ct) => Results.Ok(await svc.MenuDetailAsync(id, ct)));
        api.MapPut("/menus/{id:int}", async (int id, PmMenuBody b, PmService svc, HttpContext http, CancellationToken ct) => { await svc.UpdateMenuAsync(id, b, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapDelete("/menus/{id:int}", async (int id, PmService svc, HttpContext http, CancellationToken ct) => { await svc.ArchiveMenuAsync(id, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapPut("/menus/{id:int}/connections", async (int id, PmConnBody b, PmService svc, CancellationToken ct) => { await svc.SaveConnectionsAsync(id, b, ct); return Results.Ok(new { ok = true }); });

        // ---- scripts of a menu
        api.MapPost("/menus/{id:int}/scripts/upload", async (int id, ZupUpload[] files, PmService svc, HttpContext http, CancellationToken ct) => Results.Ok(await svc.UploadAsync(id, files, http.User.Identity?.Name, ct)));
        api.MapPost("/menus/{id:int}/scripts/order", async (int id, PmOrderBody b, PmService svc, CancellationToken ct) => { await svc.OrderScriptsAsync(id, b.Ids ?? Array.Empty<int>(), ct); return Results.Ok(new { ok = true }); });
        api.MapGet("/scripts/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
            await db.PmScripts.AsNoTracking().Where(s => s.Id == id).Select(s => new { s.Id, s.FileName, s.Content, s.Revision, s.RunsOn }).FirstOrDefaultAsync(ct) is { } s ? Results.Ok(s) : Results.NotFound(new { error = "That script does not exist." }));
        api.MapGet("/scripts/{id:int}/download", async (int id, AppDbContext db, CancellationToken ct) =>
            await db.PmScripts.AsNoTracking().Where(s => s.Id == id).Select(s => new { s.FileName, s.Content }).FirstOrDefaultAsync(ct) is { } s
                ? Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(s.Content)).ToArray(), "application/sql", s.FileName) : Results.NotFound());
        api.MapPut("/scripts/{id:int}", async (int id, PmScriptSettings b, PmService svc, CancellationToken ct) => { await svc.UpdateScriptAsync(id, b, ct); return Results.Ok(new { ok = true }); });
        api.MapDelete("/scripts/{id:int}", async (int id, PmService svc, HttpContext http, CancellationToken ct) => { await svc.DeleteScriptAsync(id, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });

        // ---- runs
        api.MapPost("/runs/validate", async (PmRunBody b, PmService svc, CancellationToken ct) => Results.Ok(await svc.ValidateAsync(b, ct)));
        api.MapPost("/runs", async (PmRunBody b, PmService svc, HttpContext http, CancellationToken ct) => Results.Ok(new { id = await svc.StartAsync(b, http.User.Identity?.Name, ct) }));
        api.MapGet("/runs", async (int? menuId, PmService svc, CancellationToken ct) => Results.Ok(await svc.RunsAsync(menuId, ct)));
        api.MapGet("/runs/{id:long}", async (long id, long? afterLog, PmService svc, CancellationToken ct) => Results.Ok(await svc.RunDetailAsync(id, afterLog ?? 0, ct)));
        api.MapGet("/runs/steps/{stepId:long}/script", async (long stepId, PmService svc, CancellationToken ct) =>
        {
            var (name, content) = await svc.StepScriptAsync(stepId, ct);
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(content)).ToArray(), "application/sql", name);
        });
        api.MapPost("/runs/{id:long}/stop", async (long id, PmService svc, HttpContext http, CancellationToken ct) => { await svc.StopAsync(id, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/runs/{id:long}/continue", async (long id, PmService svc, HttpContext http, CancellationToken ct) => { await svc.ContinueAsync(id, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/runs/{id:long}/skip", async (long id, PmSkipBody b, PmService svc, HttpContext http, CancellationToken ct) => { await svc.SkipAsync(id, b.Reason, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
    }
}
