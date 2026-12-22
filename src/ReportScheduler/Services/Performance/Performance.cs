using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.StaticFiles;

namespace ReportScheduler.Services.Performance;

/// <summary>
/// Application-wide speed settings:
///  - compression (Brotli, then gzip) of scripts, styles and API JSON. HTML pages are never compressed: they carry the anti-forgery
///    token, and a compressed secret next to reflected input is what the BREACH attack measures. The vault reveal answer is not compressed either.
///  - static files: a URL with ?v= (asp-append-version) changes with the file's content, so the browser keeps it a year without asking again;
///    any other static file is revalidated (ETag) so a change is seen at once.
///  - timing: every request gets a Server-Timing header (DevTools › Network › Timing), and a request slower than <see cref="SlowRequestLog.ThresholdMs"/>
///    is logged and kept for administrators at GET /api/admin/slow-requests.
/// </summary>
public static class Performance
{
    public static IServiceCollection AddVishAiPerformance(this IServiceCollection services)
    {
        services.AddSingleton<SlowRequestLog>();
        services.AddResponseCompression(o =>
        {
            o.EnableForHttps = true;   // limited to the paths below by UseVishAiCompression
            o.Providers.Add<BrotliCompressionProvider>();
            o.Providers.Add<GzipCompressionProvider>();
            o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[] { "image/svg+xml", "application/manifest+json", "text/csv", "application/problem+json" });
        });
        services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
        services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
        return services;
    }

    /// <summary>Which responses may be compressed: static assets and JSON APIs, never pages (see the class summary).</summary>
    public static bool Compressible(PathString path)
    {
        if (path.StartsWithSegments("/js") || path.StartsWithSegments("/css") || path.StartsWithSegments("/img")
            || path.StartsWithSegments("/hangfire/js") || path.StartsWithSegments("/hangfire/css")) return true;
        var p = path.Value ?? "";
        if (p.EndsWith(".webmanifest", StringComparison.OrdinalIgnoreCase)) return true;
        return path.StartsWithSegments("/api") && !p.EndsWith("/reveal", StringComparison.OrdinalIgnoreCase);
    }

    public static IApplicationBuilder UseVishAiCompression(this IApplicationBuilder app) =>
        app.UseWhen(ctx => Compressible(ctx.Request.Path), b => b.UseResponseCompression());

    /// <summary>Times every request: Server-Timing header, and slow requests into the log.</summary>
    public static IApplicationBuilder UseVishAiTiming(this IApplicationBuilder app)
    {
        var log = app.ApplicationServices.GetRequiredService<SlowRequestLog>();
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("VishAi.Performance");
        return app.Use(async (ctx, next) =>
        {
            var sw = Stopwatch.StartNew();
            ctx.Response.OnStarting(() =>
            {
                ctx.Response.Headers["Server-Timing"] = $"app;dur={sw.Elapsed.TotalMilliseconds:0.0}";
                return Task.CompletedTask;
            });
            await next();
            sw.Stop();
            var ms = (long)sw.Elapsed.TotalMilliseconds;
            if (ms < SlowRequestLog.ThresholdMs || !SlowRequestLog.Worth(ctx)) return;
            var entry = log.Add(ctx, ms);
            logger.LogWarning("Slow request {Method} {Path} {Status} {Ms} ms ({User})", entry.Method, entry.Path, entry.Status, ms, entry.User);
        });
    }

    /// <summary>Cache headers for wwwroot files.</summary>
    public static StaticFileOptions StaticFiles()
    {
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".webmanifest"] = "application/manifest+json";
        types.Mappings[".mjs"] = "text/javascript";   // ES modules (the map library of the Database traffic globe)
        return new StaticFileOptions
        {
            ContentTypeProvider = types,
            OnPrepareResponse = c =>
            {
                var h = c.Context.Response.Headers;
                var path = c.Context.Request.Path.Value ?? "";
                // the service worker and the manifests must be checked on every load, or an update would never reach the browser
                if (path.Equals("/sw.js", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".webmanifest", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                    h.CacheControl = "no-cache";
                else if (c.Context.Request.Query.ContainsKey("v"))
                    h.CacheControl = "public, max-age=31536000, immutable";   // the URL changes when the file does
                else if (path.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase))
                    h.CacheControl = "public, max-age=31536000, immutable";   // third-party libraries live in folders named with their version
                else if (path.StartsWith("/data/globe/", StringComparison.OrdinalIgnoreCase))
                    h.CacheControl = "public, max-age=2592000";   // the built-in NASA globe tiles
                else if (path.StartsWith("/img/", StringComparison.OrdinalIgnoreCase))
                    h.CacheControl = "public, max-age=86400";
                else
                    h.CacheControl = "no-cache";   // revalidate with the ETag: cheap, and a new version shows at once
            }
        };
    }
}

/// <summary>The last slow requests, for administrators (memory only, cleared on restart).</summary>
public sealed class SlowRequestLog
{
    public const int ThresholdMs = 800;
    private const int Keep = 300;
    private readonly ConcurrentQueue<SlowRequest> _items = new();

    public sealed record SlowRequest(DateTime Utc, string Method, string Path, string? Query, int Status, long Ms, string? User);

    /// <summary>Long-running by design: streams, downloads and the assistant's answers would only bury the real problems.</summary>
    public static bool Worth(HttpContext ctx)
    {
        var ct = ctx.Response.ContentType ?? "";
        if (ct.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) || ct.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            || ct.StartsWith("application/zip", StringComparison.OrdinalIgnoreCase)) return false;
        if (ctx.WebSockets.IsWebSocketRequest) return false;
        var p = ctx.Request.Path;
        return !(p.StartsWithSegments("/api/vishai/chat") || p.StartsWithSegments("/hangfire"));
    }

    public SlowRequest Add(HttpContext ctx, long ms)
    {
        var q = ctx.Request.QueryString.Value;
        var e = new SlowRequest(DateTime.UtcNow, ctx.Request.Method, ctx.Request.Path.Value ?? "", string.IsNullOrEmpty(q) ? null : q.Length > 300 ? q[..300] : q,
            ctx.Response.StatusCode, ms, ctx.User.Identity?.Name);
        _items.Enqueue(e);
        while (_items.Count > Keep && _items.TryDequeue(out _)) { }
        return e;
    }

    public IReadOnlyList<SlowRequest> Recent() => _items.Reverse().ToList();

    /// <summary>Per endpoint (numbers in the path folded to {id}): how often it was slow, typical and worst time.</summary>
    public IEnumerable<object> Summary() => _items
        .GroupBy(i => i.Method + " " + System.Text.RegularExpressions.Regex.Replace(i.Path, @"/\d+(?=/|$)", "/{id}"))
        .Select(g => { var ms = g.Select(x => x.Ms).OrderBy(x => x).ToList(); return new { endpoint = g.Key, count = ms.Count, medianMs = ms[ms.Count / 2], maxMs = ms[^1], lastUtc = g.Max(x => x.Utc) }; })
        .OrderByDescending(x => x.count * x.medianMs);

    public void Clear() { while (_items.TryDequeue(out _)) { } }
}
