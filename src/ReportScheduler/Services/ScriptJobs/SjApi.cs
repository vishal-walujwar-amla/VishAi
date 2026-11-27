using System.Text;
using Microsoft.Data.SqlClient;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Toolkit;
using ReportScheduler.Services.ZnodeUpgrade;

namespace ReportScheduler.Services.ScriptJobs;

/// <summary>/api/script-jobs: scheduled script jobs. Rights per request from <see cref="SjRights"/> (view, edit, run; approval administrators only); credentials never leave the server.</summary>
public static class SjApi
{
    public static void MapScriptJobsApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/script-jobs").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            var need = SjRights.Required(req.Method, req.Path.Value ?? "");
            if (!SjRights.Has(ctx.HttpContext.User, need))
                return Results.Json(new { error = need switch
                {
                    SjRights.Approve => "Only administrators can approve a script job.",
                    SjRights.Run => "Your role may not run script jobs (permission \"Scheduled script jobs: run\").",
                    SjRights.Edit => "Your role may not create or change script jobs (permission \"Scheduled script jobs: create and edit\").",
                    _ => "Your role may not open scheduled script jobs."
                } }, statusCode: 403);
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (ZupException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (SqlException ex) { return Results.BadRequest(new { error = ZupText.Sanitize(MonitorService.FriendlyError(ex)) }); }
        });

        // ---- instances and databases (the same list as ZnodeUpgrade / Post 10x Migration, without the application database).
        // A reference outside this person's list (a vault sheet they were not granted, the application database) is refused everywhere.
        api.MapGet("/instances", async (ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
            Results.Ok((await ZupApi.InstancesAsync(vault, targets, saved, db, http, ct)).Where(i => RefOf(i) != "m:0")));
        api.MapGet("/databases", async (string? @ref, ZupService zup, ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!(await AllowedRefsAsync(vault, targets, saved, db, http, ct)).Contains(@ref ?? "")) return Results.Json(new { error = "You may not use that instance." }, statusCode: 403);
            return Results.Ok(await zup.DatabasesAsync(@ref, ct));
        });
        api.MapPost("/test", async (SjTestBody b, SjService svc, ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!(await AllowedRefsAsync(vault, targets, saved, db, http, ct)).Contains(b.TargetRef ?? "")) return Results.Json(new { error = "You may not use that instance." }, statusCode: 403);
            return Results.Ok(await svc.TestAsync(b, ct));
        });

        // ---- overview and jobs
        api.MapGet("/overview", async (SjService svc, CancellationToken ct) => Results.Ok(await svc.OverviewAsync(ct)));
        api.MapPost("/validate", async (SjJobBody b, SjService svc, CancellationToken ct) => Results.Ok(await svc.ValidateAsync(b, ct)));
        api.MapPost("", async (SjJobBody b, SjService svc, ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var (id, approved, issues) = await svc.SaveAsync(null, b, http.User.Identity?.Name, ct, await AllowedRefsAsync(vault, targets, saved, db, http, ct));
            return Results.Ok(new { id, approved, issues });
        });
        api.MapGet("/{id:int}", async (int id, SjService svc, CancellationToken ct) => Results.Ok(await svc.JobDetailAsync(id, ct)));
        api.MapPut("/{id:int}", async (int id, SjJobBody b, SjService svc, ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var (_, approved, issues) = await svc.SaveAsync(id, b, http.User.Identity?.Name, ct, await AllowedRefsAsync(vault, targets, saved, db, http, ct));
            return Results.Ok(new { id, approved, issues });
        });
        api.MapDelete("/{id:int}", async (int id, SjService svc, HttpContext http, CancellationToken ct) => { await svc.ArchiveAsync(id, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/{id:int}/approve", async (int id, SjConfirmBody b, SjService svc, HttpContext http, CancellationToken ct) => { await svc.ApproveAsync(id, b.Confirm, b.Hash, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/{id:int}/enabled", async (int id, SjEnabledBody b, SjService svc, HttpContext http, CancellationToken ct) => { await svc.SetEnabledAsync(id, b.Enabled, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/{id:int}/run", async (int id, SjService svc, HttpContext http, CancellationToken ct) => Results.Ok(new { runId = await svc.RunNowAsync(id, http.User.Identity?.Name, ct) }));

        // ---- runs
        api.MapGet("/runs", async (int? jobId, int? take, SjService svc, CancellationToken ct) => Results.Ok(await svc.RunsAsync(jobId, take ?? 100, ct)));
        api.MapGet("/runs/{id:long}", async (long id, long? afterLog, SjService svc, CancellationToken ct) => Results.Ok(await svc.RunDetailAsync(id, afterLog ?? 0, ct)));
        api.MapPost("/runs/{id:long}/stop", async (long id, SjService svc, HttpContext http, CancellationToken ct) => { await svc.StopAsync(id, http.User.Identity?.Name, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/runs/{id:long}/retry", async (long id, SjService svc, HttpContext http, CancellationToken ct) => Results.Ok(new { runId = await svc.RetryAsync(id, http.User.Identity?.Name, ct) }));
        api.MapGet("/runs/steps/{stepId:long}/script", async (long stepId, SjService svc, CancellationToken ct) =>
        {
            var (name, content) = await svc.StepScriptAsync(stepId, ct);
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(content)).ToArray(), "application/sql", name);
        });
    }

    private static string? RefOf(object instance) => instance.GetType().GetProperty("ref")?.GetValue(instance) as string;

    /// <summary>The instance references this person may use (their own /instances list, never the application database).</summary>
    private static async Task<HashSet<string>> AllowedRefsAsync(ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
        (await ZupApi.InstancesAsync(vault, targets, saved, db, http, ct)).Select(RefOf).Where(r => r is not null && r != "m:0").Select(r => r!).ToHashSet(StringComparer.Ordinal);
}
