using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Actions;

/// <summary>Endpoints behind the DBA toolbox (Actions tab) and the Health check tab.</summary>
public static class DbaApi
{
    public static void MapDbaApi(this RouteGroupBuilder api)
    {
        api.MapGet("/actions", async (int targetId, DbaActionService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.ListAsync(targetId, ct)); }
            catch (InvalidOperationException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Results.Ok(new { error = MonitorService.FriendlyError(ex) }); }
        });

        api.MapPost("/actions/preview", async (ActionRequest body, DbaActionService svc, CancellationToken ct) => Results.Ok(await svc.PreviewAsync(body, ct)));

        api.MapPost("/actions/run", async (HttpContext http, ActionRequest body, DbaActionService svc, CancellationToken ct) =>
        {
            var (runId, error, blocked) = await svc.EnqueueAsync(http.User.Identity?.Name, body, ct);
            return Results.Ok(new { runId, error, blocked });
        });

        api.MapGet("/actions/runs", async (int? targetId, int? take, DbaActionService svc, CancellationToken ct) =>
            Results.Ok((await svc.RunsAsync(targetId, take ?? 30, ct)).Select(r => new
            {
                r.Id, r.TargetId, r.TargetName, r.ActionKey, r.Summary, r.DatabaseName, r.Status, r.CreatedUtc, r.StartedUtc, r.FinishedUtc, r.DurationMs, r.Error, r.TriggeredBy
            })));

        api.MapGet("/actions/run/{id:long}", async (long id, AppDbContext db, CancellationToken ct) =>
        {
            var r = await db.DbaActionRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return r is null ? Results.NotFound(new { error = "That run no longer exists." }) : Results.Ok(new
            {
                r.Id, r.TargetId, r.TargetName, r.ActionKey, r.Summary, r.DatabaseName, r.Sql, r.Status, r.CreatedUtc, r.StartedUtc, r.FinishedUtc, r.DurationMs, r.Messages, r.Error, r.TriggeredBy,
                sets = string.IsNullOrEmpty(r.ResultJson) ? (System.Text.Json.JsonElement?)null : System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(r.ResultJson)
            });
        });

        api.MapGet("/health", async (int targetId, string? database, MonitorTargets targets, HealthCheckService health, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            try { return Results.Ok(await health.RunAsync(t, database, ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Results.Ok(new { error = MonitorService.FriendlyError(ex) }); }
        });
    }
}
