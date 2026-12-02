using System.Security.Claims;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Operations;

/// <summary>/api/admin/jobs: background job maintenance (Admin › Background jobs). Administrators only, every write needs the app's request header.</summary>
public static class JobMaintenanceApi
{
    public static void MapJobMaintenanceApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/admin/jobs").RequireAuthorization("Admin");
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (JobMaintenanceException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (ReportScheduler.Services.AzureStorage.AzsException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        api.MapGet("", (JobMaintenance m) => Results.Ok(m.Status()));
        api.MapPost("/queue/reset", async (JobQueueResetBody b, JobMaintenance m, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (deleted, stopped) = await m.ResetQueueAsync(b, user, ct);
            return Results.Ok(new { deleted, storageRunsStopped = stopped });
        });
        api.MapPost("/counters/reset", async (JobMaintenance m, ClaimsPrincipal user, CancellationToken ct) => { await m.ResetCountersAsync(user, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/history/clear", async (JobHistoryClearBody b, JobMaintenance m, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(new { deleted = await m.ClearHistoryAsync(b, user, ct) }));
    }
}
