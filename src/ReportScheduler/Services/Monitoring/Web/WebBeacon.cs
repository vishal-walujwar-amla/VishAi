using System.Text.Json;

namespace ReportScheduler.Services.Monitoring.Web;

/// <summary>
/// The tracking script (like Google Analytics, without cookies): /collect/vishai.js on the webstore pages sends one small text message per
/// page view to /collect/hit. These two are the only anonymous endpoints of Website traffic, so they accept as little as possible:
/// at most <see cref="MaxBody"/> bytes, a known site key, a page on that site's own host (anything else is recorded as a copied site,
/// never as a visit), a rate limit per address (AbuseLimits), a bounded buffer, no cookies, no answer body.
/// </summary>
public static class WebBeacon
{
    public const int MaxBody = 4096;
    public const string ScriptPath = "/collect/vishai.js";
    public const string HitPath = "/collect/hit";

    /// <summary>Kept small and dependency-free. Honours Do Not Track; follows single-page navigation.</summary>
    public const string Script = """
        (function () {
          var s = document.currentScript, k = s && s.getAttribute('data-site');
          if (!k || navigator.doNotTrack === '1' || window.doNotTrack === '1') return;
          var u = new URL('/collect/hit', s.src).href, last = '';
          function send() {
            var p = location.pathname + location.search;
            if (p === last) return; last = p;
            try {
              var b = JSON.stringify({ k: k, p: p.slice(0, 1500), r: (document.referrer || '').slice(0, 1000) });
              if (navigator.sendBeacon) navigator.sendBeacon(u, new Blob([b], { type: 'text/plain' }));
              else fetch(u, { method: 'POST', body: b, keepalive: true, mode: 'no-cors', credentials: 'omit' });
            } catch (e) { }
          }
          send();
          ['pushState', 'replaceState'].forEach(function (m) {
            var o = history[m]; if (!o) return;
            history[m] = function () { var r = o.apply(this, arguments); setTimeout(send, 0); return r; };
          });
          window.addEventListener('popstate', function () { setTimeout(send, 0); });
        })();
        """;

    /// <summary>The tag to paste into the webstore's pages.</summary>
    public static string Snippet(string publicBase, string beaconKey) =>
        $"<script async src=\"{publicBase.TrimEnd('/')}{ScriptPath}\" data-site=\"{beaconKey}\"></script>";

    public sealed record Hit(string Key, string Path, string Referrer);

    /// <summary>The message, or null when it is not one of ours. Pure.</summary>
    public static Hit? Parse(ReadOnlySpan<byte> body)
    {
        if (body.Length is 0 or > MaxBody) return null;
        try
        {
            var r = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 2 });
            using var doc = JsonDocument.ParseValue(ref r);
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object) return null;
            var k = o.TryGetProperty("k", out var kv) && kv.ValueKind == JsonValueKind.String ? kv.GetString() ?? "" : "";
            var p = o.TryGetProperty("p", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() ?? "" : "";
            var rf = o.TryGetProperty("r", out var rv) && rv.ValueKind == JsonValueKind.String ? rv.GetString() ?? "" : "";
            if (k.Length is 0 or > 32 || !k.All(char.IsAsciiHexDigitLower) || p.Length is 0 or > 2000 || p[0] != '/' || rf.Length > 2000) return null;
            return new Hit(k, p, rf);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>What to do with a hit whose site key is known: count it, record a copied site, or ignore it. Pure.</summary>
    public static (bool Count, bool Clone, string? Host) Judge(WebSiteIndex sites, int siteId, string? origin, string? referer)
    {
        var host = WebDomains.Normalize(string.IsNullOrWhiteSpace(origin) || origin == "null" ? referer : origin);
        if (host is null) return (false, false, null);   // no page address: not sent by a browser on a page
        if (sites.Match(host) == siteId) return (true, false, host);
        var d = sites.DomainOf(siteId);
        if (d is not null && host.EndsWith("." + WebDomains.Bare(d), StringComparison.Ordinal)) return (true, false, host);   // the store's own subdomain
        return (false, true, host);
    }

    public static void Map(WebApplication app)
    {
        app.MapGet(ScriptPath, (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "public, max-age=3600";
            http.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
            return Results.Text(Script, "application/javascript; charset=utf-8");
        }).AllowAnonymous();

        app.MapPost(HitPath, async (HttpContext http, WebSiteCache cache, WebBeaconBuffer buffer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (http.Request.ContentLength is > MaxBody) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var buf = new byte[MaxBody + 1];
            var n = 0;
            while (n < buf.Length)
            {
                var r = await http.Request.Body.ReadAsync(buf.AsMemory(n), ct);
                if (r == 0) break;
                n += r;
            }
            if (n > MaxBody) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var hit = Parse(buf.AsSpan(0, n));
            if (hit is null) return Results.NoContent();
            var sites = await cache.GetAsync(ct);
            if (!cache.BeaconEnabled || sites.ByBeaconKey(hit.Key) is not { } siteId) return Results.NoContent();
            var (count, clone, host) = Judge(sites, siteId, http.Request.Headers.Origin.ToString(), http.Request.Headers.Referer.ToString());
            if (!count && !clone) return Results.NoContent();
            var q = hit.Path.IndexOf('?');
            var ua = http.Request.Headers.UserAgent.ToString();
            buffer.TryAdd(new WebRequest(DateTime.UtcNow, WebSourceKinds.Beacon, host ?? "", WebAddresses.Clean(http.Connection.RemoteIpAddress?.ToString()),
                "GET", q >= 0 ? hit.Path[..q] : hit.Path, q >= 0 ? hit.Path[(q + 1)..] : "", 200, 0, ua.Length > 500 ? ua[..500] : ua, hit.Referrer,
                CloneOf: clone ? siteId : null));
            return Results.NoContent();
        }).AllowAnonymous().DisableAntiforgery();
    }
}
