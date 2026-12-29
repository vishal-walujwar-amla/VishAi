using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.Monitoring.Web;

/// <summary>
/// /api/monitor/web: the Website traffic page. Reading is open to everyone who may open Monitoring (query values of suspicious requests are
/// shown to administrators only); sources, webstores and uploads need <see cref="TrafficRights"/> ("Alert and AI settings"), the CSRF header,
/// and are audited. Secrets are write-only.
/// </summary>
public static class WebApi
{
    public const string PagePath = "/Monitor/WebTraffic";

    /// <summary>Findings whose address a DBA marked as trusted (Database traffic › Trusted addresses) are left out.</summary>
    private static async Task<(List<WebFindingDto> Kept, int Trusted)> TrustedAsync(HttpContext http, List<WebFindingDto> findings, CancellationToken ct)
    {
        var ranges = await TrafficTrust.GetAsync(http.RequestServices.GetRequiredService<AppDbContext>(), ct);
        if (ranges.Count == 0) return (findings, 0);
        var kept = findings.Where(x => TrafficTrust.Covering(ranges, x.Ip) is null).ToList();
        return (kept, findings.Count - kept.Count);
    }

    private static readonly SharedResultCache<WebReportDto> Cache = new(TimeSpan.FromSeconds(60));
    private static readonly SemaphoreSlim ReportGate = new(3, 3);
    private static readonly SharedResultCache<WebstoreHealthReport> HealthCache = new(TimeSpan.FromSeconds(60));
    private static readonly SharedResultCache<BriefDto> BriefCache = new(TimeSpan.FromMinutes(10));
    public sealed record BriefDto(string Text, bool Ai, string? Model, string? Note, DateTime Utc);

    public static void MapWebApi(this WebApplication app)
    {
        WebBeacon.Map(app);
        var api = app.MapGroup("/api/monitor/web").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            if (HttpMethods.IsGet(http.Request.Method)) return await next(ctx);
            if (!http.Request.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            if (!TrafficRights.CanEdit(http.User)) return Results.Json(new { error = "Changing Website traffic needs the \"Alert and AI settings\" permission." }, statusCode: 403);
            return await next(ctx);
        });

        api.MapGet("", async (HttpContext http, string? range, string? sites, string? sources, bool? bots, bool? fresh, IServiceScopeFactory scopes, IOptions<WebOptions> o, CancellationToken ct) =>
        {
            var f = WebFilter.Of(range, sites, sources, bots, http.User.IsInRole(Roles.Admin));
            try
            {
                var (report, at) = await Cache.GetAsync(f.Key, fresh == true, async () =>
                {
                    await ReportGate.WaitAsync(CancellationToken.None);
                    try
                    {
                        using var scope = scopes.CreateScope();
                        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                        return await WebReport.ReadAsync(db, f, o.Value, DateTime.UtcNow, CancellationToken.None);
                    }
                    finally { ReportGate.Release(); }
                }, ct);
                // Trusted addresses are applied after the shared result, so vouching for one takes effect at once.
                var (kept, trusted) = await TrustedAsync(http, report.Findings, ct);
                return Results.Ok(new { report = trusted == 0 ? report : report with { Findings = kept }, trustedFindings = trusted, generatedUtc = at });
            }
            catch (Exception ex) when (ex is TimeoutException || (ex is Microsoft.Data.SqlClient.SqlException se && se.Number == -2))
            {
                return Results.Json(new { error = "The application database did not answer in time. Try a shorter period or fewer webstores, or try again in a minute." }, statusCode: 503);
            }
        });

        api.MapGet("/config", async (HttpContext http, AppDbContext db, WebTrafficService svc, WebSiteCache cache, WebBeaconBuffer beacons, WebHostPlaces hostPlaces, MonitorTargets targets, IOptions<WebOptions> o, IConfiguration config, CancellationToken ct) =>
        {
            var canEdit = TrafficRights.CanEdit(http.User);
            var sites = await db.WebSites.AsNoTracking().OrderBy(s => s.Client).ThenBy(s => s.Domain).ToListAsync(ct);
            var names = (await targets.ListMonitoredAsync(ct)).ToDictionary(t => t.Id, t => t.Name);
            var sources = await db.WebSources.AsNoTracking().OrderBy(s => s.Kind).ThenBy(s => s.Name).ToListAsync(ct);
            var baseUrl = PublicBase(http, o.Value, config);
            await cache.GetAsync(ct);
            return Results.Ok(new
            {
                canEdit,
                admin = http.User.IsInRole(Roles.Admin),
                publicBase = baseUrl,
                beaconOn = cache.BeaconEnabled,
                beaconPending = beacons.Pending,
                beaconDropped = beacons.Dropped,
                keepDays = o.Value.KeepDays,
                discovering = svc.Discovering,
                discovery = svc.LastDiscovery,
                hostsLookedUpUtc = hostPlaces.LastRunUtc,
                sites = sites.Select(s => new
                {
                    s.Id, s.Domain, s.Client, s.TargetId, server = s.TargetId is { } t ? names.GetValueOrDefault(t, "#" + t) : null, s.DatabaseName, s.IsActive, s.Manual,
                    s.Lat, s.Lon, s.PlaceLabel, firstSeenUtc = Utc(s.FirstSeenUtc), lastSeenUtc = Utc(s.LastSeenUtc),
                    snippet = canEdit && baseUrl is not null ? WebBeacon.Snippet(baseUrl, s.BeaconKey) : null,
                    hosted = hostPlaces.Get(s.Domain),
                }),
                sources = sources.Select(s => new
                {
                    s.Id, s.Kind, kindName = WebSourceKinds.Name(s.Kind), s.Name, s.Enabled, config = WebSourceConfig.Parse(s.ConfigJson), hasSecret = s.SecretProtected is not null,
                    s.SecretHint, lastPollUtc = Utc(s.LastPollUtc), lastOkUtc = Utc(s.LastOkUtc), s.LastError, watermarkUtc = Utc(s.WatermarkUtc), s.Ingested,
                    note = svc.Notes.GetValueOrDefault(s.Id),
                }),
            });
        });

        // Webstore health: what each webstore does to its database (Database traffic collector), no web source needed.
        api.MapGet("/health", async (bool? fresh, IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            try
            {
                var (report, at) = await HealthCache.GetAsync("all", fresh == true, () => ReadHealthAsync(scopes), ct);
                return Results.Ok(new { report, generatedUtc = at });
            }
            catch (Exception ex) when (ex is TimeoutException || (ex is Microsoft.Data.SqlClient.SqlException se && se.Number == -2))
            {
                return Results.Json(new { error = "The application database did not answer in time. Try again in a minute." }, statusCode: 503);
            }
        });
        // The VishAI brief (administrators and "Alert and AI settings", like every write here: it spends API credit). Aggregates only.
        api.MapPost("/health/ai", async (HttpContext http, bool? fresh, IServiceScopeFactory scopes, Ai.AiConfig ai, Ai.IClaudeClient claude, MonitorAuditor audit, CancellationToken ct) =>
        {
            var (brief, _) = await BriefCache.GetAsync("all", fresh == true, async () =>
            {
                var (report, _) = await HealthCache.GetAsync("all", false, () => ReadHealthAsync(scopes), CancellationToken.None);
                var (text, isAi, model, note) = await WebstoreBrief.WriteAsync(report, ai, claude, CancellationToken.None);
                await audit.WriteAsync(http.User.Identity?.Name ?? "?", null, null, "WebstoreBrief", null, true, 0, isAi ? "VishAI brief of " + report.Stores + " webstores (" + model + ")" : "rule-based brief: " + note);
                return new BriefDto(text, isAi, model, note, DateTime.UtcNow);
            }, ct);
            return Results.Ok(brief);
        });
        api.MapGet("/visitor", async (HttpContext http, string ip, string? range, string? sites, AppDbContext db, CancellationToken ct) =>
        {
            var a = WebAddresses.Clean(ip);
            if (a.Length == 0) return Results.BadRequest(new { error = "Give an IP address." });
            var f = WebFilter.Of(range, sites, null, true, http.User.IsInRole(Roles.Admin));
            return Results.Ok(await WebReport.VisitorAsync(db, a, f, DateTime.UtcNow, ct));
        });

        api.MapGet("/findings.csv", async (HttpContext http, string? range, string? sites, string? sources, bool? bots, AppDbContext db, IOptions<WebOptions> o, CancellationToken ct) =>
        {
            var f = WebFilter.Of(range, sites, sources, bots, http.User.IsInRole(Roles.Admin));
            var rep = await WebReport.ReadAsync(db, f, o.Value, DateTime.UtcNow, ct);
            var sb = new StringBuilder("Severity,Category,Finding,Detail,What to do,Reference,Address,Country,Place,Webstore,First (UTC),Last (UTC),Count,Evidence\r\n");
            foreach (var x in (await TrustedAsync(http, rep.Findings, ct)).Kept)
                sb.AppendJoin(',', new[] { x.Severity, x.Category, x.Title, x.Detail, x.Advice, x.Tag, x.Ip ?? "", x.Iso ?? "", x.PlaceLabel ?? "", x.Domain ?? "",
                    x.FirstUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), x.LastUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), N(x.Count), string.Join(" | ", x.Evidence) }.Select(Csv)).Append("\r\n");
            return File(sb, $"website-findings-{f.Range.Key}");
        });

        api.MapGet("/visitors.csv", async (HttpContext http, string? range, string? sites, string? sources, bool? bots, AppDbContext db, IOptions<WebOptions> o, CancellationToken ct) =>
        {
            var f = WebFilter.Of(range, sites, sources, bots, http.User.IsInRole(Roles.Admin));
            var rep = await WebReport.ReadAsync(db, f, o.Value, DateTime.UtcNow, ct);
            var dom = rep.Sites.ToDictionary(s => s.Id, s => s.Domain);
            var sb = new StringBuilder("Address,Place,Country,Browser,Bot,Webstores,Webstore,Requests,Data (bytes),Client errors,Server errors,Blocked,POST,Sign-ins,Checkouts,Attacks,First (UTC),Last (UTC)\r\n");
            foreach (var v in rep.Visitors)
                sb.AppendJoin(',', new[] { v.Ip, v.PlaceLabel, v.Iso, v.Agent, v.Bot ? "yes" : "no", N(v.Sites), dom.GetValueOrDefault(v.SiteId, ""), N(v.Totals.Req), N(v.Totals.Bytes),
                    N(v.Totals.Err4), N(v.Totals.Err5), N(v.Totals.Blocked), N(v.Totals.Posts), N(v.Totals.Logins), N(v.Totals.Checkouts), N(v.Totals.Attacks),
                    v.FirstUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), v.LastUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) }.Select(Csv)).Append("\r\n");
            return File(sb, $"website-visitors-{f.Range.Key}");
        });

        api.MapGet("/pages.csv", async (HttpContext http, string? range, string? sites, string? sources, bool? bots, AppDbContext db, IOptions<WebOptions> o, CancellationToken ct) =>
        {
            var f = WebFilter.Of(range, sites, sources, bots, http.User.IsInRole(Roles.Admin));
            var rep = await WebReport.ReadAsync(db, f, o.Value, DateTime.UtcNow, ct);
            var dom = rep.Sites.ToDictionary(s => s.Id, s => s.Domain);
            var sb = new StringBuilder("Webstore,Page,Requests,Visitors,Errors,Data (bytes),Attacks\r\n");
            foreach (var p in rep.Pages)
                sb.AppendJoin(',', new[] { dom.GetValueOrDefault(p.SiteId, ""), p.Path, N(p.Req), N(p.Visitors), N(p.Errors), N(p.Bytes), N(p.Attacks) }.Select(Csv)).Append("\r\n");
            return File(sb, $"website-pages-{f.Range.Key}");
        });

        // ------------------------------------------------------------------ changes (edit right, CSRF header, audited)

        api.MapPost("/discover", async (HttpContext http, WebTrafficService svc, MonitorAuditor audit, CancellationToken ct) =>
        {
            var r = await svc.DiscoverAsync(ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "WebSitesRefreshed", null, r.Errors.Count == 0, 0, $"{r.Found} webstore address(es) in {r.Databases} database(s), {r.Added} new, {r.Deactivated} switched off, {r.Errors.Count} error(s)");
            return Results.Ok(r);
        });

        api.MapPost("/sources", async (HttpContext http, SourceBody b, AppDbContext db, ConnectionProtector protector, WebSiteCache cache, WebCollector collector, MonitorAuditor audit, CancellationToken ct) =>
        {
            var kind = (b.Kind ?? "").Trim();
            var cfg = Clean(b.Config);
            if (WebSourceRules.Validate(kind, b.Name, cfg, b.Secret, kind != WebSourceKinds.Beacon) is { } err) return Results.BadRequest(new { error = err });
            if (kind == WebSourceKinds.Beacon && await db.WebSources.AnyAsync(s => s.Kind == WebSourceKinds.Beacon, ct)) return Results.BadRequest(new { error = "The tracking script is already set up: switch it on or off there." });
            var s = new WebFeed
            {
                Kind = kind, Name = b.Name!.Trim(), Enabled = b.Enabled ?? true, ConfigJson = cfg.ToJson(), CreatedUtc = DateTime.UtcNow, CreatedBy = http.User.Identity?.Name,
                SecretProtected = string.IsNullOrWhiteSpace(b.Secret) ? null : protector.Protect(b.Secret.Trim()),
                SecretHint = string.IsNullOrWhiteSpace(b.Secret) ? null : WebSourceRules.Hint(b.Secret),
            };
            db.WebSources.Add(s);
            await db.SaveChangesAsync(ct);
            cache.Invalidate(); collector.PollSoon(s.Id);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "WebSourceSaved", null, true, 0, $"Added {WebSourceKinds.Name(kind)} source \"{s.Name}\" (#{s.Id})");
            return Results.Ok(new { s.Id });
        });

        api.MapPut("/sources/{id:int}", async (HttpContext http, int id, SourceBody b, AppDbContext db, ConnectionProtector protector, WebSiteCache cache, WebCollector collector, WebTrafficService svc, MonitorAuditor audit, CancellationToken ct) =>
        {
            var s = await db.WebSources.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Results.NotFound();
            var cfg = b.Config is null ? WebSourceConfig.Parse(s.ConfigJson) : Clean(b.Config);
            if (WebSourceRules.Validate(s.Kind, b.Name ?? s.Name, cfg, string.IsNullOrWhiteSpace(b.Secret) ? null : b.Secret, s.Kind != WebSourceKinds.Beacon && s.SecretProtected is null) is { } err)
                return Results.BadRequest(new { error = err });
            s.Name = (b.Name ?? s.Name).Trim(); s.Enabled = b.Enabled ?? s.Enabled; s.ConfigJson = cfg.ToJson();
            if (!string.IsNullOrWhiteSpace(b.Secret)) { s.SecretProtected = protector.Protect(b.Secret.Trim()); s.SecretHint = WebSourceRules.Hint(b.Secret); s.WatermarkUtc = s.Kind == WebSourceKinds.Cloudflare ? s.WatermarkUtc : null; }
            s.LastError = null;
            await db.SaveChangesAsync(ct);
            cache.Invalidate(); svc.Forget(id); collector.PollSoon(id);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "WebSourceSaved", null, true, 0, $"Changed {WebSourceKinds.Name(s.Kind)} source \"{s.Name}\" (#{s.Id}){(string.IsNullOrWhiteSpace(b.Secret) ? "" : ", new secret")}{(s.Enabled ? "" : ", switched off")}");
            return Results.Ok(new { s.Id });
        });

        api.MapDelete("/sources/{id:int}", async (HttpContext http, int id, AppDbContext db, WebSiteCache cache, WebTrafficService svc, MonitorAuditor audit, CancellationToken ct) =>
        {
            var s = await db.WebSources.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Results.NotFound();
            db.WebSources.Remove(s);
            await db.WebLogCursors.Where(c => c.SourceId == id).ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(ct);
            cache.Invalidate(); svc.Forget(id);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "WebSourceDeleted", null, true, 0, $"Removed {WebSourceKinds.Name(s.Kind)} source \"{s.Name}\" (#{id}); the traffic already read is kept");
            return Results.Ok();
        });

        api.MapPost("/sources/{id:int}/test", async (int id, AppDbContext db, WebTrafficService svc, CancellationToken ct) =>
        {
            var s = await db.WebSources.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Results.NotFound();
            try { return Results.Ok(new { ok = true, message = await svc.TestAsync(s, ct) }); }
            catch (Exception ex) when (ex is WebSourceException or Azure.RequestFailedException or HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
            {
                return Results.Ok(new { ok = false, message = ex is WebSourceException ? ex.Message : ex is Azure.RequestFailedException rf ? $"Azure Storage answered {rf.Status}: {rf.ErrorCode}" : "The service could not be reached: " + ex.Message });
            }
        });

        api.MapPost("/sources/{id:int}/poll", async (int id, WebTrafficService svc, AppDbContext db, CancellationToken ct) =>
        {
            await svc.PollAsync(id, ct);
            var s = await db.WebSources.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return s is null ? Results.NotFound() : Results.Ok(new { ok = s.LastError is null, error = s.LastError, s.Ingested, note = svc.Notes.GetValueOrDefault(id) });
        });

        api.MapPost("/sites", async (HttpContext http, SiteBody b, AppDbContext db, WebSiteCache cache, MonitorAuditor audit, CancellationToken ct) =>
        {
            var d = WebDomains.Normalize(b.Domain);
            if (d is null) return Results.BadRequest(new { error = "Type a public host name such as www.example.com." });
            if (await db.WebSites.AnyAsync(s => s.Domain == d, ct)) return Results.BadRequest(new { error = d + " is already listed." });
            var client = (b.Client ?? "").Trim();
            if (client.Length is 0 or > 128 || client.Any(char.IsControl)) return Results.BadRequest(new { error = "Give the client name (at most 128 characters)." });
            var site = new WebSite { Domain = d, Client = client, IsActive = true, Manual = true, FirstSeenUtc = DateTime.UtcNow, LastSeenUtc = DateTime.UtcNow, BeaconKey = WebDomains.NewBeaconKey() };
            db.WebSites.Add(site);
            await db.SaveChangesAsync(ct);
            cache.Invalidate();
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "WebSiteSaved", null, true, 0, $"Added webstore {d} ({client}) by hand");
            return Results.Ok(new { site.Id });
        });

        api.MapPut("/sites/{id:int}", async (HttpContext http, int id, SiteBody b, AppDbContext db, WebSiteCache cache, MonitorAuditor audit, CancellationToken ct) =>
        {
            var s = await db.WebSites.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Results.NotFound();
            if (b.ClearPlace == true) { s.Lat = null; s.Lon = null; s.PlaceLabel = null; }
            else if (b.Lat is not null || b.Lon is not null)
            {
                if (!TrafficPlaces.ValidLatLon(b.Lat, b.Lon)) return Results.BadRequest(new { error = "Latitude -90..90 and longitude -180..180." });
                var label = (b.PlaceLabel ?? "").Trim();
                if (label.Length > 100 || label.Any(char.IsControl)) return Results.BadRequest(new { error = "The place name has at most 100 characters." });
                s.Lat = b.Lat; s.Lon = b.Lon; s.PlaceLabel = label.Length == 0 ? null : label;
            }
            if (b.Active is { } act && s.Manual) s.IsActive = act;
            if (b.NewKey == true) s.BeaconKey = WebDomains.NewBeaconKey();
            await db.SaveChangesAsync(ct);
            cache.Invalidate();
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "WebSiteSaved", null, true, 0, $"Changed webstore {s.Domain}{(b.NewKey == true ? ": new tracking key" : "")}");
            return Results.Ok();
        });

        api.MapDelete("/sites/{id:int}", async (HttpContext http, int id, AppDbContext db, WebSiteCache cache, MonitorAuditor audit, CancellationToken ct) =>
        {
            var s = await db.WebSites.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (s is null) return Results.NotFound();
            if (!s.Manual) return Results.BadRequest(new { error = "This webstore comes from its Znode database: switch it off there (ZnodeDomain.IsActive) and refresh the list." });
            db.WebSites.Remove(s);
            await db.SaveChangesAsync(ct);
            cache.Invalidate();
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "WebSiteSaved", null, true, 0, $"Removed hand-added webstore {s.Domain}; its traffic is kept until it ages out");
            return Results.Ok();
        });

        // A log file posted as the raw body (IIS/App Service W3C, Front Door/App Gateway JSON, Apache/nginx combined; .gz accepted).
        api.MapPost("/logs/upload", async (HttpContext http, int? siteId, string? name, WebIngestor ingest, AppDbContext db, IOptions<WebOptions> o, MonitorAuditor audit, CancellationToken ct) =>
        {
            var max = Math.Clamp(o.Value.MaxUploadMb, 1, 2048) * 1024L * 1024L;
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } lim) lim.MaxRequestBodySize = max + 1;
            if (http.Request.ContentLength is { } len && len > max) return Results.BadRequest(new { error = $"The file is larger than {o.Value.MaxUploadMb} MB. Upload it in parts, or read it from a Blob container." });
            if (siteId is { } sid && !await db.WebSites.AnyAsync(s => s.Id == sid, ct)) return Results.BadRequest(new { error = "Unknown webstore." });
            var body = new BufferedStream(http.Request.Body, 1 << 16);
            var stream = new PeekStream(body);
            var gz = WebLogReader.IsGzip(await stream.PeekAsync(2, ct));
            await using var input = WebLogReader.Open(stream, gz);
            using var reader = new StreamReader(input, Encoding.UTF8, true, 1 << 16);
            var parser = new WebLogParser();
            long stored = 0, read = 0, skipped = 0;
            var unmatched = new Dictionary<string, long>(StringComparer.Ordinal);
            var batch = await ingest.NewBatchAsync(ct);
            var inBatch = 0;
            try
            {
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) is not null)
                {
                    foreach (var r in parser.ParseMany(line)) { batch.Add(r, siteId); inBatch++; }
                    if (inBatch >= 200_000)
                    {
                        await WebStore.WriteAsync(ingest.ConnectionString, batch, ct);
                        stored += batch.Stored; read += batch.Read; skipped += batch.Skipped;
                        foreach (var (h, n) in batch.Unmatched) unmatched[h] = unmatched.GetValueOrDefault(h) + n;
                        batch = await ingest.NewBatchAsync(ct); inBatch = 0;
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
            {
                return Results.BadRequest(new { error = ex is BadHttpRequestException ? $"The file is larger than {o.Value.MaxUploadMb} MB." : ex.Message });
            }
            await WebStore.WriteAsync(ingest.ConnectionString, batch, ct);
            stored += batch.Stored; read += batch.Read; skipped += batch.Skipped;
            foreach (var (h, n) in batch.Unmatched) unmatched[h] = unmatched.GetValueOrDefault(h) + n;
            var label = string.IsNullOrWhiteSpace(name) ? "log file" : WebBatch.Cut(new string(name.Where(c => !char.IsControl(c)).ToArray()), 100);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "WebLogsUploaded", null, true, 0, $"Read {label}: {parser.Lines:N0} line(s), {stored:N0} request(s) stored, {skipped:N0} for other hosts");
            Cache.Clear();
            return Results.Ok(new
            {
                lines = parser.Lines, unreadable = parser.Bad, requests = read, stored, skipped,
                unmatched = unmatched.OrderByDescending(x => x.Value).Take(10).Select(x => new { host = x.Key, requests = x.Value }),
                hint = stored == 0 && read > 0 ? (siteId is null ? "No line names a registered webstore host. If this log has no host field (IIS logs often do not), choose its webstore and upload again." : "Nothing could be stored.") : null,
            });
        });
    }

    public sealed record SourceBody(string? Kind, string? Name, bool? Enabled, WebSourceConfig? Config, string? Secret);
    public sealed record SiteBody(string? Domain, string? Client, bool? Active, double? Lat, double? Lon, string? PlaceLabel, bool? ClearPlace, bool? NewKey);

    private static WebSourceConfig Clean(WebSourceConfig? c) => new()
    {
        Zones = c?.Zones?.Select(z => WebDomains.Normalize(z) ?? z).Distinct().ToList(),
        ContainerUrl = c?.ContainerUrl?.Trim(),
        Prefix = string.IsNullOrWhiteSpace(c?.Prefix) ? null : c!.Prefix!.Trim(),
        SiteId = c?.SiteId is > 0 ? c.SiteId : null,
        Properties = c?.Properties?.Select(p => p.Trim().Replace("properties/", "", StringComparison.OrdinalIgnoreCase)).Where(p => p.Length > 0).Distinct().ToList(),
    };

    /// <summary>The address webstore pages load the script from: WebTraffic:PublicBaseUrl, App:PublicBaseUrl, else this request's own https address.</summary>
    public static string? PublicBase(HttpContext http, WebOptions o, IConfiguration config)
    {
        foreach (var c in new[] { o.PublicBaseUrl, config["App:PublicBaseUrl"] })
            if (!string.IsNullOrWhiteSpace(c) && SecureUrl.IsAllowed(c, out var u) && u is not null) return u.GetLeftPart(UriPartial.Authority);
        return http.Request.IsHttps ? "https://" + http.Request.Host.Value : null;
    }

    private static DateTime? Utc(DateTime? t) => t is null ? null : DateTime.SpecifyKind(t.Value, DateTimeKind.Utc);
    private static string N(long v) => v.ToString(CultureInfo.InvariantCulture);
    private static string Csv(string? s) => TrafficApi.Csv(s);
    private static IResult File(StringBuilder sb, string name) =>
        Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv", $"{name}-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");

    /// <summary>A stream whose first bytes can be looked at (gzip or text) without losing them.</summary>
    private sealed class PeekStream : Stream
    {
        private readonly Stream _s; private byte[] _head = Array.Empty<byte>(); private int _pos;
        public PeekStream(Stream s) { _s = s; }
        public async Task<byte[]> PeekAsync(int n, CancellationToken ct)
        {
            var buf = new byte[n]; var got = 0;
            while (got < n) { var r = await _s.ReadAsync(buf.AsMemory(got), ct); if (r == 0) break; got += r; }
            _head = buf[..got]; _pos = 0;
            return _head;
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < _head.Length) { var n = Math.Min(count, _head.Length - _pos); Array.Copy(_head, _pos, buffer, offset, n); _pos += n; return n; }
            return _s.Read(buffer, offset, count);
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < _head.Length) { var n = Math.Min(buffer.Length, _head.Length - _pos); _head.AsMemory(_pos, n).CopyTo(buffer); _pos += n; return n; }
            return await _s.ReadAsync(buffer, ct);
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private static async Task<WebstoreHealthReport> ReadHealthAsync(IServiceScopeFactory scopes)
    {
        await ReportGate.WaitAsync(CancellationToken.None);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await WebstoreHealth.ReadAsync(db, scope.ServiceProvider.GetRequiredService<FleetState>(), DateTime.UtcNow, CancellationToken.None);
        }
        finally { ReportGate.Release(); }
    }
}
