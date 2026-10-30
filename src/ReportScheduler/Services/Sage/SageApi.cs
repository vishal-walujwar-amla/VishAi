using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Sage;

public sealed record SageAskBody(string? Text);

/// <summary>Endpoints behind the Sage chatbot (the floating guide on every page). Same sign-in and anti-forgery rules as the other APIs; the answer only ever lists screens this person may open.</summary>
public static class SageApi
{
    public static void MapSageApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/sage").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        api.MapPost("/ask", async (HttpContext http, SageAskBody body, SageCatalog catalog, CancellationToken ct) =>
        {
            var text = (body.Text ?? "").Trim();
            if (text.Length > 300) text = text[..300];
            return Results.Ok(SageMatcher.Ask(await catalog.BuildAsync(http.User, ct), text));
        });

        // the whole index for "Browse everything" (live per-server panels are left out: asking for them by name finds them)
        api.MapGet("/index", async (HttpContext http, SageCatalog catalog, CancellationToken ct) =>
        {
            var all = await catalog.BuildAsync(http.User, ct);
            return Results.Ok(all.Where(d => d.Kind is "page" or "report" or "backup" or "server").Select(d => new { d.Title, d.Url, d.Group, d.Icon, d.Description, d.Kind }));
        });
    }
}
