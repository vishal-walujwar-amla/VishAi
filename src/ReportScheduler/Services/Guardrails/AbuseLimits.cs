using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Guardrails;

/// <summary>One rate limit: how many requests per window, per person (or per address when signed out).</summary>
public sealed record RateRule(string Name, int Limit, TimeSpan Window, string Message);

/// <summary>
/// Abuse limits (guardrails): per-person rate limits for sign-in, AI, the query console, heavy reports and e-mail, plus a backstop for any
/// API call; and the anti-forgery header for every changing API call, checked in one place so a new API cannot forget it.
/// </summary>
public static class AbuseLimits
{
    public static readonly RateRule SignIn = new("signin", 10, TimeSpan.FromMinutes(1), "Too many sign-in attempts from this address. Wait a minute and try again.");
    public static readonly RateRule Ai = new("ai", 20, TimeSpan.FromMinutes(1), "Too many AI requests. Wait a minute: each one is sent to the AI service.");
    public static readonly RateRule Console = new("console", 30, TimeSpan.FromMinutes(1), "Too many statements in a short time. Wait a minute and run it again.");
    public static readonly RateRule Heavy = new("heavy", 30, TimeSpan.FromMinutes(1), "Too many heavy reports in a short time. Wait a minute.");
    public static readonly RateRule Mail = new("mail", 5, TimeSpan.FromMinutes(1), "Too many test e-mails. Wait a minute.");
    public static readonly RateRule Api = new("api", 600, TimeSpan.FromMinutes(1), "Too many requests. Wait a minute.");
    /// <summary>The anonymous tracking endpoint of Website traffic: per visitor address, about two page views a second at most.</summary>
    public static readonly RateRule Beacon = new("beacon", 120, TimeSpan.FromMinutes(1), "Too many requests.");

    private static readonly string[] AiPosts = { "/api/vishai/chat", "/api/vishai/knowledge/url", "/api/insights/assistant", "/api/monitor/tuning/analyze", "/api/monitor/ai/test", "/api/monitor/web/health/ai" };
    private static readonly string[] ConsolePosts = { "/api/monitor/console", "/api/toolkit/run", "/api/toolkit/run-many" };
    private static readonly string[] HeavyPaths = { "/api/monitor/traffic", "/api/monitor/traffic/threats.csv", "/api/monitor/traffic/clients.csv", "/api/monitor/traffic/analysis", "/api/monitor/changes/investigate", "/api/monitor/web", "/api/monitor/web/findings.csv", "/api/monitor/web/visitors.csv", "/api/monitor/web/pages.csv", "/api/monitor/web/logs/upload", "/api/monitor/web/discover", "/api/monitor/web/health" };
    private static readonly string[] MailPosts = { "/api/monitor/settings/alerts/test-email", "/api/monitor/site24x7/email" };
    private static readonly string[] SignInPosts = { "/login", "/account/forgot", "/account/setpassword" };

    /// <summary>Which limit applies to a request (pure, unit-tested). Null: none (static files, pages).</summary>
    public static RateRule? RuleFor(string method, string? path)
    {
        var p = (path ?? "/").TrimEnd('/').ToLowerInvariant();
        if (p.Length == 0) p = "/";
        var post = HttpMethods.IsPost(method);
        if (post && SignInPosts.Contains(p)) return SignIn;
        if (p == "/collect/hit") return Beacon;
        if (!p.StartsWith("/api/") && p != "/api") return null;
        if (post && AiPosts.Contains(p)) return Ai;
        if (post && ConsolePosts.Contains(p)) return Console;
        if (post && MailPosts.Contains(p)) return Mail;
        if (HeavyPaths.Contains(p)) return Heavy;
        return Api;
    }

    /// <summary>True when a changing API call lacks the app's request header (a cross-site form or script cannot set it).</summary>
    public static bool MissingRequestHeader(string method, string? path, bool hasHeader) =>
        !hasHeader && !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)) &&
        (path ?? "").StartsWith("/api/", StringComparison.OrdinalIgnoreCase);

    public static IServiceCollection AddAbuseLimits(this IServiceCollection services)
    {
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            {
                var rule = RuleFor(ctx.Request.Method, ctx.Request.Path.Value);
                if (rule is null) return RateLimitPartition.GetNoLimiter("none");
                // signed in: per person; sign-in pages and anonymous calls: per address
                var who = rule == SignIn || ctx.User.Identity?.IsAuthenticated != true
                    ? "ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "?")
                    : "u:" + (ctx.User.FindFirst("uid")?.Value ?? ctx.User.Identity?.Name ?? "?");
                return RateLimitPartition.GetFixedWindowLimiter(rule.Name + "|" + who, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rule.Limit, Window = rule.Window, QueueLimit = 0, AutoReplenishment = true
                });
            });
            o.OnRejected = async (ctx, ct) =>
            {
                var rule = RuleFor(ctx.HttpContext.Request.Method, ctx.HttpContext.Request.Path.Value) ?? Api;
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)) ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var log = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("ReportScheduler.Guardrails.RateLimit");
                log.LogWarning("Rate limit {Rule} reached by {User} ({Ip}) on {Method} {Path}.", rule.Name, ctx.HttpContext.User.Identity?.Name ?? "anonymous", ctx.HttpContext.Connection.RemoteIpAddress, ctx.HttpContext.Request.Method, ctx.HttpContext.Request.Path.Value);
                var api = ctx.HttpContext.Request.Path.StartsWithSegments("/api");
                if (api) await ctx.HttpContext.Response.WriteAsJsonAsync(new { error = rule.Message, guard = "rate_limit" }, ct);
                else { ctx.HttpContext.Response.ContentType = "text/plain; charset=utf-8"; await ctx.HttpContext.Response.WriteAsync(rule.Message, ct); }
            };
        });
        return services;
    }

    /// <summary>Refuses a changing API call without the request header, for every API at once (the per-group filters stay as a second line).</summary>
    public static IApplicationBuilder UseRequestHeaderCheck(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (MissingRequestHeader(ctx.Request.Method, ctx.Request.Path.Value, ctx.Request.Headers.ContainsKey(MonitorApi.CsrfHeader)))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { error = "Missing request header. Reload the page and try again.", guard = "csrf" });
            return;
        }
        await next();
    });
}
