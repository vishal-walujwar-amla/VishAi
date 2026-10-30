using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Users;

public sealed record PrefBody(System.Text.Json.JsonElement Value);

/// <summary>Per-user UI settings (tile order and size...). Small JSON documents keyed by a short name, stored in the application database.</summary>
public static class PrefsApi
{
    private static readonly Regex KeyRule = new(@"^[a-z0-9][a-z0-9._-]{0,99}$", RegexOptions.Compiled);
    public const int MaxJsonChars = 20_000;

    public static void MapPrefsApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/prefs").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader))
                return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        api.MapGet("/{key}", async (string key, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            if (!KeyRule.IsMatch(key)) return Results.BadRequest(new { error = "Invalid key." });
            var user = http.User.Identity?.Name ?? "";
            var p = await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(x => x.UserName == user && x.Key == key, ct);
            return p is null ? Results.Ok(new { value = (object?)null }) : Results.Text("{\"value\":" + p.Json + "}", "application/json");
        });

        api.MapPut("/{key}", async (string key, PrefBody body, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            if (!KeyRule.IsMatch(key)) return Results.BadRequest(new { error = "Invalid key." });
            var json = body.Value.GetRawText();
            if (json.Length > MaxJsonChars) return Results.BadRequest(new { error = "That setting is too large." });
            var user = http.User.Identity?.Name ?? "";
            var p = await db.UserPreferences.FirstOrDefaultAsync(x => x.UserName == user && x.Key == key, ct);
            if (p is null) db.UserPreferences.Add(p = new UserPreference { UserName = user, Key = key });
            p.Json = json; p.UpdatedUtc = DateTime.UtcNow;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { /* two tabs saved the same new key at once: the other write wins, the next save updates it */ }
            return Results.Ok(new { ok = true });
        });

        api.MapDelete("/{key}", async (string key, HttpContext http, AppDbContext db, CancellationToken ct) =>
        {
            if (!KeyRule.IsMatch(key)) return Results.BadRequest(new { error = "Invalid key." });
            var user = http.User.Identity?.Name ?? "";
            await db.UserPreferences.Where(x => x.UserName == user && x.Key == key).ExecuteDeleteAsync(ct);
            return Results.Ok(new { ok = true });
        });
    }
}
