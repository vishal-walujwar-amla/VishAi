using Microsoft.EntityFrameworkCore;
using ReportScheduler.Services.Monitoring.Maintenance;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Actions;

/// <summary>Endpoints behind the DBA toolbox (Actions tab) and the Health check tab.</summary>
public static class DbaApi
{
    /// <summary>
    /// Users &amp; roles actions need <c>dba.security</c>; every other action needs <c>monitor.actions</c>. Administrators may use all. (Built-in Viewers and
    /// Operators never reach this endpoint: the access middleware refuses them.)
    /// </summary>
    public static bool MayUse(System.Security.Claims.ClaimsPrincipal user, string? key)
    {
        if (user.IsInRole(ReportScheduler.Services.Users.Roles.Admin)) return true;
        if (user.FindFirst("kind")?.Value != "custom") return DbaActions.Find(key ?? "")?.Category != DbaActions.UsersCategory;
        var perms = ReportScheduler.Services.Users.Permissions.Split(user.FindFirst("perm")?.Value);
        bool Has(string p) => perms.Contains(p, StringComparer.OrdinalIgnoreCase);
        if (DbaActions.Find(key ?? "")?.Category == DbaActions.UsersCategory) return Has(SecurityPermission);
        // Enabling/disabling a login and re-linking an orphaned user belong to user management too (and stay available with monitor.actions).
        if (key is "login_state" or "fix_orphan") return Has(SecurityPermission) || Has("monitor.actions");
        return Has("monitor.actions");
    }
    public const string SecurityPermission = "dba.security";
    private static string Refusal(string? key) => DbaActions.Find(key ?? "")?.Category == DbaActions.UsersCategory
        ? "Managing logins, users and roles needs the permission \"Database users and roles\". Ask an administrator."
        : "Running DBA actions needs the permission \"Run DBA actions and one-click fixes\". Ask an administrator.";

    public static void MapDbaApi(this RouteGroupBuilder api)
    {
        api.MapGet("/actions", async (int targetId, DbaActionService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.ListAsync(targetId, ct)); }
            catch (InvalidOperationException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Results.Ok(new { error = MonitorService.FriendlyError(ex) }); }
        });

        api.MapPost("/actions/preview", async (HttpContext http, ActionRequest body, DbaActionService svc, CancellationToken ct) =>
            MayUse(http.User, body.Key) ? Results.Ok(await svc.PreviewAsync(body, ct)) : Results.Json(new { error = Refusal(body.Key) }, statusCode: 403));

        api.MapPost("/actions/run", async (HttpContext http, ActionRequest body, DbaActionService svc, CancellationToken ct) =>
        {
            if (!MayUse(http.User, body.Key)) return Results.Json(new { error = Refusal(body.Key) }, statusCode: 403);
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

        api.MapBulkActions();
        api.MapMaintenanceScan();

        api.MapGet("/health", async (int targetId, string? database, MonitorTargets targets, HealthCheckService health, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            try { return Results.Ok(await health.RunAsync(t, database, ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Results.Ok(new { error = MonitorService.FriendlyError(ex) }); }
        });
    }
}
