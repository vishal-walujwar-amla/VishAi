using System.Globalization;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.Monitoring.Traffic;

public sealed record TrafficSiteBody(int TargetId, string? Label, string? AzureRegion, string? Iso, double? Lat, double? Lon);
public sealed record TrafficNetworkBody(int? Id, string? Cidr, string? Label, string? Kind, string? Iso, string? City, double? Lat, double? Lon);
public sealed record TrafficIdBody(int Id);
public sealed record TrafficAutoBody(string? Tz, bool Apply, string[]? Ids);

/// <summary>Who may change the traffic settings (server places, named networks, the IP-to-country table).</summary>
public static class TrafficRights
{
    public const string Permission = "monitor.settings";

    public static bool CanEdit(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(Roles.Admin)) return true;
        return user.FindFirst("kind")?.Value == "custom" && Permissions.Split(user.FindFirst("perm")?.Value).Contains(Permission, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// /api/monitor/traffic: the Database traffic dashboard. Reading is open to everyone who may open Monitoring; settings need
/// <see cref="TrafficRights"/> (checked here and by the role middleware), and non-GET calls need the CSRF header.
/// </summary>
public static class TrafficApi
{
    public static void MapTrafficApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/monitor/traffic").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            if (HttpMethods.IsGet(http.Request.Method)) return await next(ctx);
            if (!http.Request.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            if (!TrafficRights.CanEdit(http.User)) return Results.Json(new { error = "Changing the traffic settings needs the \"Alert and AI settings\" permission." }, statusCode: 403);
            return await next(ctx);
        });

        api.MapGet("", async (string? range, int? targetId, string? database, bool? external, bool? fresh, string[]? hide, IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            var r = TrafficRange.Of(range);
            if (database is { Length: > 128 }) return Results.BadRequest(new { error = "A database name has at most 128 characters." });
            var hidden = TrafficHide.Parse(hide);
            var key = $"{r.Key}|{targetId}|{NullIfEmpty(database)}|{external == true}|{hidden.Key}";
            try
            {
                // One calculation per view, shared by every viewer and kept for a minute: the page refreshes itself, and several people
                // (or several tabs) asking for the same view used to start the same heavy query side by side until the server ran out of workers.
                var (report, at) = await ReportCache.GetAsync(key, fresh == true, () => BuildReportAsync(scopes, r, targetId, NullIfEmpty(database), external == true, hidden), ct);
                return Results.Ok(new { report, generatedUtc = at });
            }
            catch (Exception ex) when (ex is TimeoutException || (ex is Microsoft.Data.SqlClient.SqlException se && se.Number == -2))
            {
                return Results.Json(new { error = "The application database is too busy to add up the traffic right now (it did not answer in time). Try a shorter period or one server, or try again in a minute." }, statusCode: 503);
            }
        });

        // Detailed analysis of one finding (what moved, which statements and tables, who is connected, what the login may read).
        // It shows statement text (literals redacted), so like the Security investigation it is for administrators only, and every run is audited.
        api.MapGet("/analysis", async (HttpContext http, int targetId, string addr, string? database, string? login, DateTime from, DateTime to, string? format, TrafficAnalyzer analyzer, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!http.User.IsInRole(Roles.Admin)) return Results.Json(new { error = "The threat analysis shows statement text, so it is for administrators." }, statusCode: 403);
            var req = new TrafficAnalysisRequest(targetId, addr ?? "", NullIfEmpty(database), NullIfEmpty(login), DateTime.SpecifyKind(from.ToUniversalTime(), DateTimeKind.Utc), DateTime.SpecifyKind(to.ToUniversalTime(), DateTimeKind.Utc));
            if (TrafficAnalyzer.Validate(req) is { } bad) return Results.BadRequest(new { error = bad });
            var a = await analyzer.AnalyseAsync(req, ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, a.AnalysedDatabase, "TrafficAnalysis", null, true, 0, $"Analysed {a.Addr} on server #{a.TargetId}: {a.Level}, {TrafficAnalyzer.Bytes(a.BytesOut)} out, {a.Statements.Count} statement(s)");
            if (format == "txt")
                return Results.File(Encoding.UTF8.GetBytes(TrafficAnalyzer.Report(a)), "text/plain; charset=utf-8", $"traffic-analysis-{a.Addr.Replace(':', '-')}-{DateTime.UtcNow:yyyyMMdd-HHmm}.txt");
            return Results.Ok(new { analysis = a, report = TrafficAnalyzer.Report(a) });
        });

        api.MapGet("/threats.csv", async (string? range, int? targetId, string? database, string[]? hide, AppDbContext db, TrafficCollector collector, TrafficGeo geo, MonitorTargets targets, IOptions<TrafficOptions> opt, CancellationToken ct) =>
        {
            var r = TrafficRange.Of(range);
            var (from, _) = Window(r);
            var rows = TrafficReport.Without(await TrafficReport.ReadAsync(db, collector.Accumulator.Snapshot(), from, r.StepMinutes, targetId, NullIfEmpty(database), ct), TrafficHide.Parse(hide));
            var (table, nets, _) = await geo.GetAsync(ct);
            var (threats, _) = await SecurityAsync(db, rows, a => PlaceResolver.Resolve(a, nets, table), from, r, targetId, TrafficHide.Parse(hide), opt.Value, ct);
            var names = (await targets.ListMonitoredAsync(ct)).ToDictionary(t => t.Id, t => t.Name);
            var sb = new StringBuilder("Id,Severity,Technique,Technique name,Tactic,Finding,Detail,What to do,Address,Country,Server,Database,Login,Application,First (UTC),Last (UTC),Count,Evidence\r\n");
            foreach (var t in threats)
                sb.AppendJoin(',', new[] { t.Id, t.Severity, t.Technique, t.TechniqueName, t.Tactic, t.Title, t.Detail, t.Advice, t.Addr ?? "", t.Iso ?? "",
                    t.TargetId is { } id ? names.GetValueOrDefault(id, "#" + id) : "", t.Database ?? "", t.Login ?? "", t.Program ?? "",
                    t.FirstUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), t.LastUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), N(t.Count), string.Join(" | ", t.Evidence) }.Select(Csv)).Append("\r\n");
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv", $"database-traffic-threats-{r.Key}-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
        });

        // The connections open right now (last successful poll of each server, at most 3 polls old), per server, database and client.
        api.MapGet("/live", async (string[]? hide, TrafficCollector collector, TrafficGeo geo, MonitorTargets targets, IOptions<TrafficOptions> opt, CancellationToken ct) =>
        {
            var hidden = TrafficHide.Parse(hide);
            var now = DateTime.UtcNow;
            var rows = collector.Accumulator.Live(now, TimeSpan.FromSeconds(Math.Max(10, opt.Value.PollSeconds) * 3 + 15)).Where(r => !hidden.Hides(r.Key.TargetId, r.Key.Database)).ToList();
            var (table, nets, _) = await geo.GetAsync(ct);
            var names = (await targets.ListMonitoredAsync(ct)).ToDictionary(t => t.Id, t => t.Name);
            var list = rows.OrderByDescending(r => r.Sessions).ThenBy(r => r.Key.TargetId).Take(2000).Select(r =>
            {
                var p = PlaceResolver.Resolve(r.Key.ClientAddr, nets, table);
                return new { targetId = r.Key.TargetId, server = names.GetValueOrDefault(r.Key.TargetId, "#" + r.Key.TargetId), database = r.Key.Database, addr = r.Key.ClientAddr, host = r.Key.Host,
                    program = r.Key.Program, login = r.Key.Login, sessions = r.Sessions, active = r.Active, seenUtc = r.SeenUtc, place = p.Label, iso = p.Iso2, kind = p.Kind.ToString().ToLowerInvariant() };
            }).ToList();
            return Results.Ok(new { collecting = collector.IsLeader, atUtc = now, total = rows.Sum(r => r.Sessions), running = rows.Sum(r => r.Active), rows = list, truncated = Math.Max(0, rows.Count - list.Count) });
        });

        // Pain points: what to fix first, from the open connections and the last hour (root-cause view at the top of both traffic pages).
        api.MapGet("/rca", async (string[]? hide, string? scope, TrafficCollector collector, AppDbContext db, MonitorTargets targets, IOptions<TrafficOptions> opt, CancellationToken ct) =>
        {
            var hidden = TrafficHide.Parse(hide);
            var now = DateTime.UtcNow;
            var webOnly = string.Equals(scope, "webstores", StringComparison.OrdinalIgnoreCase);
            bool Keep(int tid, string dbName) => !hidden.Hides(tid, dbName) && (!webOnly || Web.WebDomains.IsProductionDatabase(dbName));
            var live = collector.Accumulator.Live(now, TimeSpan.FromSeconds(Math.Max(10, opt.Value.PollSeconds) * 3 + 15)).Where(r => Keep(r.Key.TargetId, r.Key.Database)).ToList();
            var hour = (await TrafficRca.LastHourAsync(db, now, ct)).Where(u => Keep(u.TargetId, u.Database)).ToList();
            var names = (await targets.ListMonitoredAsync(ct)).ToDictionary(t => t.Id, t => t.Name);
            var items = TrafficRca.Find(live, hour, id => names.GetValueOrDefault(id, "#" + id));
            return Results.Ok(new { atUtc = now, collecting = collector.IsLeader, liveServers = live.Select(r => r.Key.TargetId).Distinct().Count(),
                checkedDatabases = live.Select(r => (r.Key.TargetId, r.Key.Database)).Concat(hour.Select(u => (u.TargetId, u.Database))).Distinct().Count(), items });
        });

        // Trusted addresses: a DBA vouches for an internal machine ("our backup server"), and its security findings leave both traffic pages.
        api.MapGet("/trusted", async (AppDbContext db, CancellationToken ct) =>
            Results.Ok((await db.TrafficTrusted.AsNoTracking().OrderBy(t => t.Cidr).ToListAsync(ct))
                .Select(t => new { t.Id, t.Cidr, t.Note, t.CreatedBy, createdUtc = DateTime.SpecifyKind(t.CreatedUtc, DateTimeKind.Utc) })));

        api.MapPost("/trusted", async (TrustBody body, HttpContext http, AppDbContext db, MonitorAuditor audit, CancellationToken ct) =>
        {
            var why = TrafficTrust.Check(body.Address, body.Note, out var cidr);
            if (why is not null) return Results.BadRequest(new { error = why });
            if (await db.TrafficTrusted.CountAsync(ct) >= TrafficTrust.MaxEntries) return Results.BadRequest(new { error = $"At most {TrafficTrust.MaxEntries} trusted addresses; remove old ones first." });
            var note = body.Note!.Trim();
            var row = await db.TrafficTrusted.FirstOrDefaultAsync(t => t.Cidr == cidr, ct);
            if (row is null) db.TrafficTrusted.Add(row = new TrafficTrusted { Cidr = cidr });
            row.Note = note; row.CreatedBy = http.User.Identity?.Name; row.CreatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            TrafficTrust.Invalidate(); ReportCache.Clear();
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficAddressTrusted", null, true, 0, cidr + ": " + note);
            return Results.Ok(new { ok = true, row.Id, cidr });
        });

        api.MapPost("/trusted/remove", async (TrustRemoveBody body, HttpContext http, AppDbContext db, MonitorAuditor audit, CancellationToken ct) =>
        {
            var row = await db.TrafficTrusted.FirstOrDefaultAsync(t => t.Id == body.Id, ct);
            if (row is null) return Results.NotFound(new { error = "That address is no longer on the trusted list." });
            db.TrafficTrusted.Remove(row);
            await db.SaveChangesAsync(ct);
            TrafficTrust.Invalidate(); ReportCache.Clear();
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficAddressUntrusted", null, true, 0, row.Cidr + " (was: " + row.Note + ")");
            return Results.Ok(new { ok = true });
        });

        // Clears the places an earlier Auto-configure guessed from the browser's time zone (servers drawn at the viewer's home): networks
        // move to where the IP table puts them and stay internal; the guessed default place is removed.
        api.MapPost("/places/fix", async (HttpContext http, AppDbContext db, TrafficGeo geo, MonitorAuditor audit, CancellationToken ct) =>
        {
            var (table, _, _) = await geo.GetAsync(ct);
            var networks = await db.TrafficNetworks.ToListAsync(ct);
            var fallback = await db.TrafficSites.FirstOrDefaultAsync(x => x.TargetId == -1, ct);
            var (fix, def) = Guesses(networks, fallback, table);
            var done = new List<string>();
            foreach (var n in fix)
            {
                var hit = table.Find(First(n.Cidr))!;
                done.Add($"{n.Cidr} {TrafficReport.CountryName(n.CountryIso2)} -> {TrafficReport.CountryName(hit.Iso2)}");
                n.Label = "Server network " + n.Cidr; n.Kind = "app"; n.CountryIso2 = hit.Iso2; n.City = hit.City; n.Lat = hit.Lat; n.Lon = hit.Lon;
                n.UpdatedBy = http.User.Identity?.Name; n.UpdatedUtc = DateTime.UtcNow;
            }
            if (def is not null) { db.TrafficSites.Remove(def); done.Add("default place " + def.Label + " removed"); }
            await db.SaveChangesAsync(ct);
            geo.InvalidateNetworks();
            ReportCache.Clear();
            if (done.Count > 0) await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficPlacesFixed", null, true, done.Count, string.Join("; ", done));
            return Results.Ok(new { ok = true, fixedCount = done.Count, done });
        });

        api.MapGet("/clients.csv", async (string? range, int? targetId, string? database, bool? external, string[]? hide, AppDbContext db, TrafficCollector collector, TrafficGeo geo, MonitorTargets targets, CancellationToken ct) =>
        {
            var r = TrafficRange.Of(range);
            var (from, to) = Window(r);
            var rows = TrafficReport.Without(await TrafficReport.ReadAsync(db, collector.Accumulator.Snapshot(), from, r.StepMinutes, targetId, NullIfEmpty(database), ct), TrafficHide.Parse(hide));
            var (table, nets, _) = await geo.GetAsync(ct);
            var report = TrafficReport.Build(rows, a => PlaceResolver.Resolve(a, nets, table), r, from, to, external == true);
            var names = (await targets.ListMonitoredAsync(ct)).ToDictionary(t => t.Id, t => t.Name);
            var sources = report.Sources.ToDictionary(s => s.Key, s => s.Label);
            var sb = new StringBuilder("Server,Database,Client address,Host,Application,Login,Source,Country,Requests (packets in),Responses (packets out),Bytes in (approx),Bytes out (approx),CPU ms,Logical reads,Writes,Connects,Peak sessions\r\n");
            foreach (var c in report.TopClients)
                sb.AppendJoin(',', new[] { names.GetValueOrDefault(c.TargetId, "#" + c.TargetId), c.Database, c.Addr, c.Host, c.Program, c.Login, sources.GetValueOrDefault(c.Source, c.Source), c.Iso ?? "",
                    N(c.Totals.Req), N(c.Totals.Resp), N(c.Totals.BytesIn), N(c.Totals.BytesOut), N(c.Totals.CpuMs), N(c.Totals.Reads), N(c.Totals.Writes), N(c.Totals.Connects), N(c.Totals.Sessions) }.Select(Csv)).Append("\r\n");
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv", $"database-traffic-{r.Key}-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
        });

        // Servers with their place, named networks, the IP table in use and the collector state: everything the page needs besides the numbers.
        // tz = the browser's time zone: servers nobody placed that are on the person's own network (localhost, LAN names,
        // private addresses) are drawn there automatically, without saving anything.
        api.MapGet("/config", async (string? tz, HttpContext http, AppDbContext db, MonitorTargets targets, TrafficCollector collector, TrafficGeo geo, FleetState fleet, IOptions<TrafficOptions> opt, CancellationToken ct) =>
        {
            var list = await targets.ListMonitoredAsync(ct);
            var sites = await db.TrafficSites.AsNoTracking().ToDictionaryAsync(s => s.TargetId, ct);
            var fallback = sites.GetValueOrDefault(-1);
            var (table, nets, meta) = await geo.GetAsync(ct);
            var home = TrafficPlaces.HomeOf(tz);
            var near = await NearClientsAsync(db, a => PlaceResolver.Resolve(a, nets, table), ct);
            var servers = new List<object>();
            // Name lookups run side by side (each one may wait up to 3 s for DNS); one after the other they made this page wait 20 s and more.
            var lookups = await Task.WhenAll(list.Select(t => geo.ServerLookupAsync(t.Server, ct)));
            foreach (var (t, addr) in list.Zip(lookups))
            {
                servers.Add(new { id = t.Id, t.Name, t.Group, t.Server, platform = fleet.Get(t.Id)?.Platform, place = PlaceOfServer(t.Id, addr, sites, nets, near.GetValueOrDefault(t.Id)),
                    address = new { addr.Ip, addr.Local, addr.Private, addr.Cloud } });
            }
            var networks = await db.TrafficNetworks.AsNoTracking().OrderBy(n => n.Label).ToListAsync(ct);
            var guesses = Guesses(networks, fallback, table);
            return Results.Ok(new
            {
                guesses = new { networks = guesses.Networks.Select(n => new { n.Cidr, n.Label, from = TrafficReport.CountryName(n.CountryIso2), to = TrafficReport.CountryName(table.Find(First(n.Cidr))?.Iso2) }), defaultPlace = guesses.Default?.Label },
                canEdit = TrafficRights.CanEdit(http.User),
                enabled = opt.Value.Enabled, pollSeconds = Math.Max(10, opt.Value.PollSeconds), bucketMinutes = opt.Value.BucketMinutes, keepDays = opt.Value.KeepDays,
                collecting = collector.IsLeader,
                status = collector.Status,
                servers,
                defaultSite = fallback is null ? null : new { fallback.Label, fallback.AzureRegion, iso = fallback.CountryIso2, fallback.Lat, fallback.Lon },
                home = home is null ? null : new { tz = home.TimeZone, home.City, iso = home.Iso2, home.Lat, home.Lon },
                loginFailureMinutes = Math.Clamp(opt.Value.LoginFailureMinutes, 1, 60),
                networks = networks.Select(n => new { n.Id, n.Cidr, n.Label, n.Kind, iso = n.CountryIso2, n.City, n.Lat, n.Lon, n.UpdatedBy, n.UpdatedUtc }),
                geo = meta is null ? null : new { meta.FileName, meta.Source, meta.Ranges, meta.UpdatedUtc, meta.UpdatedBy, meta.Cities, meta.Places },
                azureRegions = TrafficPlaces.AzureRegions,
                networkKinds = TrafficPlaces.NetworkKinds,
                ranges = TrafficRange.All.Select(r => r.Key),
            });
        });

        api.MapPost("/sites", async (HttpContext http, TrafficSiteBody body, AppDbContext db, MonitorTargets targets, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (body.TargetId != -1 && await targets.GetAsync(body.TargetId, ct) is null) return Results.NotFound(new { error = "Server not found." });
            double lat, lon; string? iso; string label;
            if (TrafficPlaces.FindRegion(body.AzureRegion) is { } region) { lat = region.Lat; lon = region.Lon; iso = region.Iso2; label = string.IsNullOrWhiteSpace(body.Label) ? "Azure " + region.Display : body.Label!.Trim(); }
            else
            {
                if (body.Lat is null || body.Lon is null || !TrafficPlaces.ValidLatLon(body.Lat, body.Lon)) return Results.BadRequest(new { error = "Pick an Azure region, or give a latitude (-90 to 90) and a longitude (-180 to 180)." });
                if (body.Iso is { Length: > 0 } && !TrafficPlaces.IsIso2(body.Iso)) return Results.BadRequest(new { error = "The country must be a two-letter code (for example US, IN, DE)." });
                lat = body.Lat.Value; lon = body.Lon.Value; iso = string.IsNullOrWhiteSpace(body.Iso) ? null : body.Iso.ToUpperInvariant();
                label = string.IsNullOrWhiteSpace(body.Label) ? $"{lat:0.##}, {lon:0.##}" : body.Label!.Trim();
            }
            if (label.Length > 100) label = label[..100];
            var row = await db.TrafficSites.FirstOrDefaultAsync(s => s.TargetId == body.TargetId, ct);
            if (row is null) db.TrafficSites.Add(row = new TrafficSite { TargetId = body.TargetId });
            row.Label = label; row.AzureRegion = TrafficPlaces.FindRegion(body.AzureRegion)?.Name; row.CountryIso2 = iso; row.Lat = lat; row.Lon = lon;
            row.UpdatedBy = http.User.Identity?.Name; row.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficSiteSet", null, true, 0, $"Server {(body.TargetId == -1 ? "default" : "#" + body.TargetId)} placed at {label}");
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/sites/clear", async (HttpContext http, TrafficIdBody body, AppDbContext db, MonitorAuditor audit, CancellationToken ct) =>
        {
            var n = await db.TrafficSites.Where(s => s.TargetId == body.Id).ExecuteDeleteAsync(ct);
            if (n > 0) await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficSiteCleared", null, true, 0, $"Server {(body.Id == -1 ? "default" : "#" + body.Id)} place removed");
            return Results.Ok(new { ok = true });
        });

        // One click: proposes (Apply = false) or saves (Apply = true, the ids ticked) the places this module can work out by itself.
        // The plan is always rebuilt on the server; the browser only says which items to keep.
        api.MapPost("/autoconfigure", async (HttpContext http, TrafficAutoBody body, AppDbContext db, MonitorTargets targets, TrafficGeo geo, MonitorAuditor audit, CancellationToken ct) =>
        {
            var plan = await AutoPlanAsync(body.Tz, db, targets, geo, ct);
            if (!body.Apply)
                return Results.Ok(new { home = plan.Home is null ? null : new { tz = plan.Home.TimeZone, plan.Home.City, iso = plan.Home.Iso2, country = TrafficReport.CountryName(plan.Home.Iso2) },
                    message = plan.Message, items = plan.Items.Select(i => new { i.Id, i.Kind, i.Title, i.Detail, i.Checked }) });
            var chosen = (body.Ids ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
            var done = new List<string>();
            foreach (var item in plan.Items.Where(i => chosen.Contains(i.Id)))
            {
                if (item.Site is { } site)
                {
                    var row = await db.TrafficSites.FirstOrDefaultAsync(x => x.TargetId == site.TargetId, ct);
                    if (row is null) db.TrafficSites.Add(row = new TrafficSite { TargetId = site.TargetId });
                    row.Label = site.Label; row.AzureRegion = null; row.CountryIso2 = site.CountryIso2; row.Lat = site.Lat; row.Lon = site.Lon;
                    row.UpdatedBy = http.User.Identity?.Name; row.UpdatedUtc = DateTime.UtcNow;
                }
                if (item.Kind == "fixnet" && item.Network is { } fix && await db.TrafficNetworks.FirstOrDefaultAsync(x => x.Cidr == fix.Cidr, ct) is { } old)
                {
                    old.Label = fix.Label; old.Kind = fix.Kind; old.CountryIso2 = fix.CountryIso2; old.City = fix.City; old.Lat = fix.Lat; old.Lon = fix.Lon;
                    old.UpdatedBy = http.User.Identity?.Name; old.UpdatedUtc = DateTime.UtcNow;
                }
                else if (item.Network is { } net && !await db.TrafficNetworks.AnyAsync(x => x.Cidr == net.Cidr, ct))
                {
                    net.UpdatedBy = http.User.Identity?.Name; net.UpdatedUtc = DateTime.UtcNow;
                    db.TrafficNetworks.Add(net);
                }
                done.Add(item.Title);
            }
            await db.SaveChangesAsync(ct);
            geo.InvalidateNetworks();
            if (done.Count > 0) await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficAutoConfigured", null, true, done.Count, string.Join("; ", done));
            return Results.Ok(new { ok = true, applied = done.Count });
        });

        api.MapPost("/networks", async (HttpContext http, TrafficNetworkBody body, AppDbContext db, TrafficGeo geo, MonitorAuditor audit, CancellationToken ct) =>
        {
            if (!IpMath.TryParseCidr(body.Cidr, out _, out _, out _, out var cidr)) return Results.BadRequest(new { error = "Enter a network as an address or a CIDR range, for example 10.20.0.0/16, 203.0.113.7 or 2001:db8::/32." });
            var label = (body.Label ?? "").Trim();
            if (label.Length is 0 or > 100) return Results.BadRequest(new { error = "Give the network a name (up to 100 characters)." });
            var kind = TrafficPlaces.NetworkKinds.FirstOrDefault(k => k.Equals(body.Kind ?? "", StringComparison.OrdinalIgnoreCase)) ?? "other";
            if (body.Iso is { Length: > 0 } && !TrafficPlaces.IsIso2(body.Iso)) return Results.BadRequest(new { error = "The country must be a two-letter code (for example US, IN, DE)." });
            if (!TrafficPlaces.ValidLatLon(body.Lat, body.Lon)) return Results.BadRequest(new { error = "Give both latitude (-90 to 90) and longitude (-180 to 180), or neither." });
            if (await db.TrafficNetworks.AnyAsync(n => n.Cidr == cidr && n.Id != (body.Id ?? 0), ct)) return Results.Conflict(new { error = $"{cidr} is already named." });
            TrafficNetwork? row = null;
            if (body.Id is > 0 && (row = await db.TrafficNetworks.FirstOrDefaultAsync(n => n.Id == body.Id, ct)) is null) return Results.NotFound(new { error = "Network not found." });
            if (row is null) db.TrafficNetworks.Add(row = new TrafficNetwork());
            row.Cidr = cidr; row.Label = label; row.Kind = kind; row.CountryIso2 = string.IsNullOrWhiteSpace(body.Iso) ? null : body.Iso.ToUpperInvariant();
            row.City = string.IsNullOrWhiteSpace(body.City) ? null : body.City.Trim()[..Math.Min(100, body.City.Trim().Length)];
            row.Lat = body.Lat; row.Lon = body.Lon; row.UpdatedBy = http.User.Identity?.Name; row.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            geo.InvalidateNetworks();
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficNetworkSaved", null, true, 0, $"{cidr} named \"{label}\" ({kind})");
            return Results.Ok(new { ok = true, id = row.Id, cidr });
        });

        api.MapPost("/networks/delete", async (HttpContext http, TrafficIdBody body, AppDbContext db, TrafficGeo geo, MonitorAuditor audit, CancellationToken ct) =>
        {
            var row = await db.TrafficNetworks.FirstOrDefaultAsync(n => n.Id == body.Id, ct);
            if (row is null) return Results.NotFound(new { error = "Network not found." });
            db.TrafficNetworks.Remove(row);
            await db.SaveChangesAsync(ct);
            geo.InvalidateNetworks();
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficNetworkDeleted", null, true, 0, $"{row.Cidr} \"{row.Label}\" removed");
            return Results.Ok(new { ok = true });
        });

        // Fetches the free DB-IP country table, or with kind=city the city table (this month's, else last month's). Only the file is
        // downloaded; no address is sent anywhere.
        api.MapPost("/geoip/download", async (HttpContext http, string? kind, IHttpClientFactory factory, TrafficGeo geo, IOptions<TrafficOptions> opt, MonitorAuditor audit, CancellationToken ct) =>
        {
            var client = factory.CreateClient("traffic-geoip");
            var limit = Math.Max(8, opt.Value.MaxGeoIpMb) * 1024L * 1024L;
            var errors = new List<string>();
            foreach (var month in new[] { DateTime.UtcNow, DateTime.UtcNow.AddMonths(-1) })
            {
                var city = string.Equals(kind, "city", StringComparison.OrdinalIgnoreCase);
                var url = string.Format(CultureInfo.InvariantCulture, city ? opt.Value.GeoIpCityUrl : opt.Value.GeoIpUrl, month.ToString("yyyy-MM", CultureInfo.InvariantCulture));
                if (!SecureUrl.IsAllowed(url, out var uri)) return Results.BadRequest(new { error = (city ? "Traffic:GeoIpCityUrl" : "Traffic:GeoIpUrl") + " must be an https address." });
                try
                {
                    using var resp = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode) { errors.Add($"{uri!.AbsolutePath}: HTTP {(int)resp.StatusCode}"); continue; }
                    var bytes = await ReadLimitedAsync(await resp.Content.ReadAsStreamAsync(ct), limit, ct);
                    var meta = await geo.SaveTableAsync(bytes, Path.GetFileName(uri!.AbsolutePath), "IP Geolocation by DB-IP (db-ip.com), CC BY 4.0 — " + uri.Host, http.User.Identity?.Name, ct);
                    await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficGeoIpLoaded", null, true, 0, $"{meta.FileName}: {meta.Ranges} ranges, {meta.Places} places (download)");
                    return Results.Ok(new { ok = true, meta.FileName, meta.Ranges, meta.Cities, meta.Places });
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { errors.Add(ex.GetBaseException().Message); }
            }
            return Results.Json(new { error = "Download failed: " + string.Join("; ", errors) + ". Download the \"IP to Country Lite\" or \"IP to City Lite\" CSV from db-ip.com yourself and upload it." }, statusCode: 502);
        });

        // Upload of an IP-to-country CSV (.csv or .csv.gz) as the raw request body.
        api.MapPost("/geoip/upload", async (HttpContext http, string? name, TrafficGeo geo, IOptions<TrafficOptions> opt, MonitorAuditor audit, CancellationToken ct) =>
        {
            var limit = Math.Max(8, opt.Value.MaxGeoIpMb) * 1024L * 1024L;
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f) f.MaxRequestBodySize = limit;
            byte[] bytes;
            try { bytes = await ReadLimitedAsync(http.Request.Body, limit, ct); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            if (bytes.Length == 0) return Results.BadRequest(new { error = "The file is empty." });
            try
            {
                var file = Path.GetFileName(string.IsNullOrWhiteSpace(name) ? "upload.csv" : name);
                var meta = await geo.SaveTableAsync(bytes, file, "Uploaded file " + file, http.User.Identity?.Name, ct);
                await audit.WriteAsync(http.User.Identity?.Name, null, null, "TrafficGeoIpLoaded", null, true, 0, $"{meta.FileName}: {meta.Ranges} ranges, {meta.Places} places (upload)");
                return Results.Ok(new { ok = true, meta.FileName, meta.Ranges, meta.Cities, meta.Places });
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { return Results.BadRequest(new { error = ex.Message }); }
        });
    }

    /// <summary>Where a server is drawn: its own place, a named network that covers its address, the country of its public address, the default place, your time zone.</summary>
    /// <summary>
    /// Where a server is drawn. Only evidence counts: its own setting, a named network covering its address, the country of its public
    /// address, beside its own application servers (where most of its clients' traffic comes from), the default place. Never the
    /// browser's time zone: that drew worldwide servers at the viewer's home (everything "from India").
    /// </summary>
    internal static object PlaceOfServer(int id, TrafficGeo.ServerAddress addr, IReadOnlyDictionary<int, TrafficSite> sites, IReadOnlyList<NamedNetwork> nets, GeoPlace? nearClients)
    {
        if (sites.TryGetValue(id, out var s)) return new { source = "set", s.Label, s.AzureRegion, iso = s.CountryIso2, Lat = (double?)s.Lat, Lon = (double?)s.Lon };
        if (addr.Ip is not null && PlaceResolver.Resolve(addr.Ip, nets, GeoIpTable.Empty) is { Kind: PlaceKind.Network } n && (n.Lat is not null || n.Iso2 is not null))
            return new { source = "network", Label = n.Label + (n.City is null ? "" : " (" + n.City + ")"), AzureRegion = (string?)null, iso = n.Iso2, n.Lat, n.Lon };
        if (!addr.Local && !addr.Private && addr.Iso is { } cc)
            return new { source = "ip", Label = (addr.Cloud ? "Cloud endpoint in " : "Address in ") + TrafficReport.CountryName(cc), AzureRegion = (string?)null, iso = (string?)cc, Lat = (double?)null, Lon = (double?)null };
        var d = sites.GetValueOrDefault(-1);
        var onOwnNetwork = addr.Local || addr.Private;
        if (d is not null && onOwnNetwork) return new { source = "default", d.Label, d.AzureRegion, iso = d.CountryIso2, Lat = (double?)d.Lat, Lon = (double?)d.Lon };
        if (nearClients is { } c)
            return new { source = "clients", Label = "Beside its application servers: " + c.Label, AzureRegion = (string?)null, iso = c.Iso2, c.Lat, c.Lon };
        if (d is not null) return new { source = "default", d.Label, d.AzureRegion, iso = d.CountryIso2, Lat = (double?)d.Lat, Lon = (double?)d.Lon };
        return new { source = "none", Label = "Not placed", AzureRegion = (string?)null, iso = (string?)null, Lat = (double?)null, Lon = (double?)null };
    }

    /// <summary>
    /// Per server, the place most of its client traffic came from in the last 24 hours (applications run next to their database), counting
    /// only clients with a real place (a named network or the IP table; never this machine, private ranges or unknown addresses).
    /// </summary>
    internal static async Task<Dictionary<int, GeoPlace>> NearClientsAsync(AppDbContext db, Func<string, GeoPlace> resolve, CancellationToken ct)
    {
        var rows = new List<(int TargetId, string ClientAddr, long N)>();
        try
        {
            await using var conn = new SqlConnection(db.Database.GetConnectionString());
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("""
                SELECT TOP (5000) TargetId, ClientAddr, SUM(PacketsIn + PacketsOut) AS N FROM rpt.TrafficHourly
                WHERE HourUtc >= DATEADD(HOUR, -24, SYSUTCDATETIME()) GROUP BY TargetId, ClientAddr ORDER BY N DESC OPTION (MAXDOP 1);
                """, conn) { CommandTimeout = 15 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetInt32(0), r.GetString(1), r.GetInt64(2)));
        }
        catch (SqlException) { return new(); }   // only a placement hint: the page still opens
        var result = new Dictionary<int, GeoPlace>();
        foreach (var g in rows.GroupBy(r => r.TargetId))
        {
            var byPlace = new Dictionary<string, (GeoPlace P, long N)>(StringComparer.Ordinal);
            foreach (var r in g)
            {
                var p = resolve(r.ClientAddr);
                if (p.Kind is not (PlaceKind.Geo or PlaceKind.Network) || (p.Lat is null && p.Iso2 is null)) continue;
                var cur = byPlace.GetValueOrDefault(p.Key);
                byPlace[p.Key] = (p, cur.N + r.N);
            }
            if (byPlace.Count > 0) result[g.Key] = byPlace.Values.OrderByDescending(x => x.N).First().P;
        }
        return result;
    }

    private static UInt128 First(string cidr) => IpMath.TryParseCidr(cidr, out var f, out _, out _, out _) ? f : default;

    /// <summary>Places an earlier Auto-configure guessed from the browser's time zone that the IP table contradicts, and the default place it set.</summary>
    internal static (List<TrafficNetwork> Networks, TrafficSite? Default) Guesses(IEnumerable<TrafficNetwork> networks, TrafficSite? fallback, GeoIpTable table)
    {
        var list = networks.Where(n => n.Label.StartsWith("Your network ", StringComparison.Ordinal) && n.Kind == "office"
                                       && IpMath.TryParseCidr(n.Cidr, out var f, out _, out _, out _) && table.Find(f) is { } hit
                                       && !hit.Iso2.Equals(n.CountryIso2 ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
        var d = fallback is not null && fallback.Label.StartsWith("Your network", StringComparison.Ordinal) ? fallback : null;
        return (list, d);
    }

    internal sealed record AutoItem(string Id, string Kind, string Title, string Detail, bool Checked, TrafficSite? Site, TrafficNetwork? Network);
    internal sealed record AutoPlan(TrafficPlaces.Home? Home, string? Message, List<AutoItem> Items);

    /// <summary>
    /// What auto-configuration would save: the default place (your time zone) for servers on your own network, and named networks for
    /// public address ranges your servers and their clients share (a range used like a LAN: the IP table would put it in another country).
    /// </summary>
    internal static async Task<AutoPlan> AutoPlanAsync(string? tz, AppDbContext db, MonitorTargets targets, TrafficGeo geo, CancellationToken ct)
    {
        var home = TrafficPlaces.HomeOf(tz);
        if (home is null)
            return new AutoPlan(null, $"Your browser's time zone ({(string.IsNullOrWhiteSpace(tz) ? "none" : tz)}) does not say where you are. Set the default place under Places & networks.", new());
        var items = new List<AutoItem>();
        var country = TrafficReport.CountryName(home.Iso2);
        var list = await targets.ListMonitoredAsync(ct);
        var sites = await db.TrafficSites.AsNoTracking().ToDictionaryAsync(s => s.TargetId, ct);
        var (table, nets, _) = await geo.GetAsync(ct);
        var lookups = new List<(MonitorTarget T, TrafficGeo.ServerAddress A)>();
        foreach (var t in list) lookups.Add((t, await geo.ServerLookupAsync(t.Server, ct)));

        var own = lookups.Where(x => !sites.ContainsKey(x.T.Id) && (x.A.Local || x.A.Private)).Select(x => x.T.Name).ToList();
        if (!sites.ContainsKey(-1))
            items.Add(new AutoItem("default", "site", $"Place servers on your own network in {home.City}, {country}",
                own.Count > 0 ? $"{own.Count} server(s) run on this machine, a private address or a LAN name, which no IP table can place: {string.Join(", ", own.Take(6))}{(own.Count > 6 ? "…" : "")}. They (and any server added later like them) are drawn here."
                              : "Servers on this machine, private addresses and LAN names will be drawn here.",
                true, new TrafficSite { TargetId = -1, Label = "Your network – " + home.City, CountryIso2 = home.Iso2, Lat = home.Lat, Lon = home.Lon }, null));

        // Public ranges used like a private network: a server's own address range that its clients come from too.
        var since = DateTime.UtcNow.AddDays(-7);
        var clients = (await db.TrafficBuckets.AsNoTracking().Where(b => b.BucketUtc >= since).Select(b => b.ClientAddr).Distinct().ToListAsync(ct))
            .Where(a => IpMath.TryParse(a, out var v) && IpMath.IsV4(v)).ToList();
        foreach (var g in lookups.Where(x => !sites.ContainsKey(x.T.Id) && x.A.Ip is not null && !x.A.Local && !x.A.Private && !x.A.Cloud && IPv4Range16(x.A.Ip!) is not null)
                     .GroupBy(x => IPv4Range16(x.A.Ip!)!))
        {
            if (!IpMath.TryParseCidr(g.Key, out var first, out var last, out _, out var cidr)) continue;
            if (nets.Any(n => n.First <= first && n.Last >= last)) continue;   // already named
            var inside = clients.Where(a => IpMath.TryParse(a, out var v) && v >= first && v <= last).ToList();
            if (inside.Count == 0 && g.Count() < 2) continue;
            var hit = table.Find(first);
            var iso = hit?.Iso2;
            var foreign = iso is not null && !iso.Equals(home.Iso2, StringComparison.OrdinalIgnoreCase);
            var who = $"{g.Count()} server(s) ({string.Join(", ", g.Take(4).Select(x => x.T.Name))}{(g.Count() > 4 ? "…" : "")}) and {inside.Count} client address(es) use this range. ";
            // Servers and their clients in one public-looking range is either a data-centre network (an Azure or hosting VNet, which runs where
            // the IP table says) or an office LAN on a public range (which the IP table places wrongly). Only you know which: both are offered,
            // neither is ticked, and whichever is applied first names the range.
            if (foreign)
                items.Add(new AutoItem("dc:" + cidr, "network", $"Treat {cidr} as the servers' data-centre network in {TrafficReport.CountryName(iso)}",
                    who + $"Choose this if these servers run in a data centre or cloud (an Azure VNet): the IP table puts the range in {TrafficReport.CountryName(iso)}. Its clients are drawn beside their database servers there and their traffic counts as internal.",
                    false, null, new TrafficNetwork { Cidr = cidr, Label = "Server network " + cidr, Kind = "app", CountryIso2 = iso, City = hit!.City, Lat = hit.Lat, Lon = hit.Lon }));
            items.Add(new AutoItem("net:" + cidr, "network", $"Treat {cidr} as your own network in {home.City}",
                who + (foreign ? $"Choose this only if the range is your office or VPN network (the IP table's {TrafficReport.CountryName(iso)} is then wrong). " : "") +
                "Named, it is drawn at your place and its traffic counts as internal.",
                false, null, new TrafficNetwork { Cidr = cidr, Label = "Your network " + cidr, Kind = "office", CountryIso2 = home.Iso2, City = home.City, Lat = home.Lat, Lon = home.Lon }));
        }

        // An earlier Auto-configure placed such a range at your time zone although the IP table puts it elsewhere (database servers drawn in
        // India while they run in a US data centre): offer to move it back.
        foreach (var n in await db.TrafficNetworks.AsNoTracking().Where(n => n.Label.StartsWith("Your network ") && n.Kind == "office").ToListAsync(ct))
        {
            if (!IpMath.TryParseCidr(n.Cidr, out var first, out _, out _, out _) || table.Find(first) is not { } hit) continue;
            if (hit.Iso2.Equals(n.CountryIso2 ?? "", StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(new AutoItem("fix:" + n.Cidr, "fixnet", $"Move {n.Cidr} back to {TrafficReport.CountryName(hit.Iso2)}",
                $"It is named \"{n.Label}\" and drawn in {TrafficReport.CountryName(n.CountryIso2)}, but the IP table puts it in {TrafficReport.CountryName(hit.Iso2)}. " +
                "Choose this if the servers in it run in a data centre or cloud (not in your office): moved, they are drawn where they run and their traffic still counts as internal.",
                false, null, new TrafficNetwork { Cidr = n.Cidr, Label = "Server network " + n.Cidr, Kind = "app", CountryIso2 = hit.Iso2, City = hit.City, Lat = hit.Lat, Lon = hit.Lon }));
        }
        return new AutoPlan(home, items.Count == 0 ? "Nothing to configure: every server already has a place." : null, items);
    }

    /// <summary>"190.190.0.93" → "190.190.0.0/16" (IPv4 only).</summary>
    internal static string? IPv4Range16(string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var a) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
        var b = a.GetAddressBytes();
        return $"{b[0]}.{b[1]}.0.0/16";
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int?, DateTime), (HashSet<string>? Set, DateTime At)> KnownCache = new();
    internal static readonly SharedResultCache<object> ReportCache = new(TimeSpan.FromSeconds(60));

    /// <summary>Builds one report on its own scope, so it finishes (and is shared) even when the browser that asked first goes away.</summary>
    private static async Task<object> BuildReportAsync(IServiceScopeFactory scopes, TrafficRange r, int? targetId, string? database, bool external, TrafficHide hidden)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = cts.Token;
        // At most a few reports at once, whatever the callers vary (period, filters): each one is a large read of the application database.
        await ReportGate.WaitAsync(ct);
        try { return await BuildReportCoreAsync(sp, r, targetId, database, external, hidden, ct); }
        finally { ReportGate.Release(); }
    }

    private static readonly SemaphoreSlim ReportGate = new(3, 3);

    private static async Task<object> BuildReportCoreAsync(IServiceProvider sp, TrafficRange r, int? targetId, string? database, bool external, TrafficHide hidden, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>(); var collector = sp.GetRequiredService<TrafficCollector>(); var geo = sp.GetRequiredService<TrafficGeo>(); var opt = sp.GetRequiredService<IOptions<TrafficOptions>>();
        var (from, to) = Window(r);
        var info = new TrafficReport.ReadInfo();
        var all = await TrafficReport.ReadAsync(db, collector.Accumulator.Snapshot(), from, r.StepMinutes, targetId, database, ct, info);
        // Unticked servers and databases are left out after reading, so the checklist still sees every database of the period.
        var rows = TrafficReport.Without(all, hidden);
        var (table, nets, _) = await geo.GetAsync(ct);
        GeoPlace Place(string a) => PlaceResolver.Resolve(a, nets, table);
        var report = TrafficReport.Build(rows, Place, r, from, to, external);
        report.AllDatabases = TrafficReport.DatabasesOf(all);
        report.Hidden = hidden.Items;
        report.PartialFromUtc = info.PartialFromUtc;
        (report.Threats, report.Security) = await SecurityAsync(db, rows, Place, from, r, targetId, hidden, opt.Value, ct);
        return report;
    }

    /// <summary>Threats of the period for the chosen server (all its databases' failed sign-ins, the rows as filtered).</summary>
    private static async Task<(List<ThreatDto>, SecuritySummaryDto)> SecurityAsync(AppDbContext db, List<TrafficRow> rows, Func<string, GeoPlace> place, DateTime from, TrafficRange r, int? targetId, TrafficHide hidden, TrafficOptions opt, CancellationToken ct)
    {
        // Failed sign-ins belong to a server, not a database: only a whole unticked server leaves them out.
        var failures = (await TrafficReport.ReadFailuresAsync(db, from, targetId, ct)).Where(f => !hidden.HidesServer(f.TargetId)).ToList();
        // The addresses known before the period change slowly: read them at most every 10 minutes per server and hour.
        var key = (targetId, new DateTime(from.Year, from.Month, from.Day, from.Hour, 0, 0, DateTimeKind.Utc));
        HashSet<string>? known;
        if (KnownCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(10)) known = hit.Set;
        else
        {
            known = await TrafficReport.ReadKnownBeforeAsync(db, from, opt.KeepDays, targetId, ct);
            if (KnownCache.Count > 200) KnownCache.Clear();
            KnownCache[key] = (known, DateTime.UtcNow);
        }
        var (threats, summary) = TrafficThreats.Detect(rows, failures, place, known, r.StepMinutes, TrafficReport.CountryName, DateTime.UtcNow);
        return TrafficTrust.Apply(threats, summary, await TrafficTrust.GetAsync(db, ct));
    }

    private static (DateTime From, DateTime To) Window(TrafficRange r)
    {
        var to = DateTime.UtcNow;
        // Steps start on whole minutes so the buckets of one step never move between refreshes.
        var from = to - r.Span;
        from = new DateTime(from.Ticks - from.Ticks % TimeSpan.FromMinutes(Math.Min(r.StepMinutes, 60)).Ticks, DateTimeKind.Utc);
        return (from, to);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static string N(long v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>CSV cell; a leading = + - @ is prefixed with ' so a spreadsheet never runs it as a formula.</summary>
    internal static string Csv(string? s)
    {
        s ??= "";
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0]) && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) s = "'" + s;
        return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream s, long limit, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > limit) throw new InvalidDataException($"The file is larger than {limit / 1024 / 1024} MB.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}

public sealed record TrustBody(string? Address, string? Note);
public sealed record TrustRemoveBody(int Id);
