using System.Collections.Concurrent;
using System.Text;
using Azure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;

namespace ReportScheduler.Services.Monitoring.Web;

/// <summary>The registered webstores in memory (refreshed every minute and after every change), so the tracking endpoint never queries the database per hit.</summary>
public sealed class WebSiteCache
{
    private readonly IServiceScopeFactory _scopes;
    private volatile WebSiteIndex _index = WebSiteIndex.Empty;
    private volatile bool _beacon;
    private DateTime _loadedUtc = DateTime.MinValue;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WebSiteCache(IServiceScopeFactory scopes) { _scopes = scopes; }

    /// <summary>True when an administrator switched the tracking script on.</summary>
    public bool BeaconEnabled => _beacon;
    public WebSiteIndex Current => _index;

    public void Invalidate() => _loadedUtc = DateTime.MinValue;

    public async Task<WebSiteIndex> GetAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _loadedUtc < TimeSpan.FromSeconds(60)) return _index;
        await _gate.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - _loadedUtc < TimeSpan.FromSeconds(60)) return _index;
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sites = await db.WebSites.AsNoTracking().Where(s => s.IsActive).Select(s => new { s.Id, s.Domain, s.BeaconKey }).ToListAsync(ct);
            _index = new WebSiteIndex(sites.Select(s => (s.Id, s.Domain, s.BeaconKey)));
            _beacon = await db.WebSources.AsNoTracking().AnyAsync(s => s.Kind == WebSourceKinds.Beacon && s.Enabled, ct);
            _loadedUtc = DateTime.UtcNow;
            return _index;
        }
        finally { _gate.Release(); }
    }
}

/// <summary>Tracking-script hits waiting to be written (bounded: a flood drops hits instead of filling memory).</summary>
public sealed class WebBeaconBuffer
{
    private readonly ConcurrentQueue<WebRequest> _q = new();
    private int _count;
    private long _dropped;
    private readonly int _max;

    public WebBeaconBuffer(IOptions<WebOptions> o) { _max = Math.Clamp(o.Value.MaxPendingBeacons, 1000, 2_000_000); }

    public long Dropped => Interlocked.Read(ref _dropped);
    public int Pending => Volatile.Read(ref _count);

    public bool TryAdd(WebRequest r)
    {
        if (Interlocked.Increment(ref _count) > _max) { Interlocked.Decrement(ref _count); Interlocked.Increment(ref _dropped); return false; }
        _q.Enqueue(r);
        return true;
    }

    public List<WebRequest> Drain(int max = 500_000)
    {
        var list = new List<WebRequest>();
        while (list.Count < max && _q.TryDequeue(out var r)) { list.Add(r); Interlocked.Decrement(ref _count); }
        return list;
    }
}

/// <summary>Result of reading the webstore list from the client databases.</summary>
public sealed record WebDiscoveryResult(DateTime AtUtc, int Servers, int Databases, int Found, int Added, int Deactivated, List<string> Errors);

/// <summary>Turns requests into rows and writes them (places from the offline IP table, same as Database traffic).</summary>
public sealed class WebIngestor
{
    private readonly TrafficGeo _geo;
    private readonly WebSiteCache _sites;
    private readonly IConfiguration _config;

    public WebIngestor(TrafficGeo geo, WebSiteCache sites, IConfiguration config) { _geo = geo; _sites = sites; _config = config; }

    public string ConnectionString => _config.GetConnectionString("SchedulerDb") ?? throw new InvalidOperationException("No application database connection string.");

    public async Task<WebBatch> NewBatchAsync(CancellationToken ct)
    {
        var (table, nets, _) = await _geo.GetAsync(ct);
        return new WebBatch(await _sites.GetAsync(ct), a => PlaceResolver.Resolve(a, nets, table));
    }

    public async Task<WebBatch> IngestAsync(IEnumerable<WebRequest> requests, int? defaultSite, CancellationToken ct)
    {
        var batch = await NewBatchAsync(ct);
        foreach (var r in requests) batch.Add(r, defaultSite);
        await WebStore.WriteAsync(ConnectionString, batch, ct);
        return batch;
    }
}

/// <summary>
/// Website traffic work that needs the databases: reading the webstore list from every wbst_&lt;client&gt;_pr database, managing the
/// sources and reading them. Singleton (state of the last discovery and the Google tokens live here).
/// </summary>
public sealed class WebTrafficService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly MonitorTargets _targets;
    private readonly WebSiteCache _cache;
    private readonly WebIngestor _ingest;
    private readonly ConnectionProtector _protector;
    private readonly IHttpClientFactory _http;
    private readonly WebOptions _o;
    private readonly ILogger<WebTrafficService> _log;
    private readonly SemaphoreSlim _discovering = new(1, 1);
    private readonly ConcurrentDictionary<int, GoogleAnalyticsClient> _ga = new();
    private readonly ConcurrentDictionary<int, string> _notes = new();

    public WebDiscoveryResult? LastDiscovery { get; private set; }
    public bool Discovering => _discovering.CurrentCount == 0;
    /// <summary>A short note per source about its last read (truncated data, fewer details on a plan).</summary>
    public IReadOnlyDictionary<int, string> Notes => _notes;

    public WebTrafficService(IServiceScopeFactory scopes, MonitorTargets targets, WebSiteCache cache, WebIngestor ingest, ConnectionProtector protector,
        IHttpClientFactory http, IOptions<WebOptions> o, ILogger<WebTrafficService> log)
    {
        _scopes = scopes; _targets = targets; _cache = cache; _ingest = ingest; _protector = protector; _http = http; _o = o.Value; _log = log;
    }

    // ------------------------------------------------------------------ discovery

    /// <summary>Reads every production webstore database (wbst_&lt;client&gt;_pr) of every monitored server. Read-only queries.</summary>
    public async Task<WebDiscoveryResult> DiscoverAsync(CancellationToken ct)
    {
        if (!await _discovering.WaitAsync(0, ct)) return LastDiscovery ?? new WebDiscoveryResult(DateTime.UtcNow, 0, 0, 0, 0, 0, new List<string> { "A refresh is already running." });
        try
        {
            var targets = (await _targets.ListMonitoredAsync(ct)).Where(t => t.Id != MonitorTargets.SchedulerDbId).ToList();
            var found = new ConcurrentBag<(int TargetId, string Database, string Client, string Domain)>();
            var readDbs = new ConcurrentBag<(int TargetId, string Database)>();
            var errors = new ConcurrentBag<string>();
            var dbCount = 0;
            using var gate = new SemaphoreSlim(4);
            await Task.WhenAll(targets.Select(async t =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    List<string> names;
                    await using (var conn = await _targets.OpenAsync(t, null, ct, 15))
                    await using (var cmd = new SqlCommand(WebDomains.DatabasesSql, conn) { CommandTimeout = 30 })
                    await using (var rd = await cmd.ExecuteReaderAsync(ct))
                    {
                        names = new List<string>();
                        while (await rd.ReadAsync(ct)) names.Add(rd.GetString(0));
                    }
                    foreach (var name in names.Where(WebDomains.IsProductionDatabase).Take(500))
                    {
                        Interlocked.Increment(ref dbCount);
                        try
                        {
                            await using var c = await _targets.OpenAsync(t, name, ct, 15);
                            await using var cmd = new SqlCommand("IF OBJECT_ID(N'dbo.ZnodeDomain', N'U') IS NULL SELECT CAST(NULL AS nvarchar(400)) AS DomainName WHERE 1 = 0; ELSE " + WebDomains.DomainQuery, c) { CommandTimeout = 30 };
                            await using var rd = await cmd.ExecuteReaderAsync(ct);
                            var client = WebDomains.ClientOf(name) ?? name;
                            while (await rd.ReadAsync(ct))
                                if (!rd.IsDBNull(0) && WebDomains.Normalize(rd.GetString(0)) is { } d) found.Add((t.Id, name, client, d));
                            readDbs.Add((t.Id, name));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add($"{t.Name} / {name}: {MonitorService.FriendlyError(ex)}"); }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add($"{t.Name}: {MonitorService.FriendlyError(ex)}"); }
                finally { gate.Release(); }
            }));

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            var existing = await db.WebSites.ToListAsync(ct);
            var byDomain = existing.ToDictionary(s => s.Domain, StringComparer.Ordinal);
            int added = 0, deactivated = 0;
            foreach (var g in found.GroupBy(f => f.Domain))
            {
                var f = g.OrderBy(x => x.TargetId).First();
                if (byDomain.TryGetValue(f.Domain, out var s))
                {
                    s.TargetId = f.TargetId; s.DatabaseName = f.Database; s.Client = WebBatch.Cut(f.Client, 128); s.LastSeenUtc = now;
                    if (!s.IsActive) { s.IsActive = true; }
                }
                else
                {
                    var site = new WebSite { Domain = f.Domain, Client = WebBatch.Cut(f.Client, 128), TargetId = f.TargetId, DatabaseName = f.Database, IsActive = true, FirstSeenUtc = now, LastSeenUtc = now, BeaconKey = WebDomains.NewBeaconKey() };
                    db.WebSites.Add(site); byDomain[f.Domain] = site; added++;
                }
            }
            // A domain is only switched off when its own database was read and no longer lists it (an unreachable server changes nothing).
            var read = readDbs.Select(x => (x.TargetId, x.Database.ToLowerInvariant())).ToHashSet();
            var foundSet = found.Select(f => f.Domain).ToHashSet(StringComparer.Ordinal);
            foreach (var s in existing.Where(s => s.IsActive && !s.Manual && s.TargetId is not null && s.DatabaseName is not null))
                if (read.Contains((s.TargetId!.Value, s.DatabaseName!.ToLowerInvariant())) && !foundSet.Contains(s.Domain)) { s.IsActive = false; deactivated++; }
            await db.SaveChangesAsync(ct);
            _cache.Invalidate();
            LastDiscovery = new WebDiscoveryResult(now, targets.Count, dbCount, foundSet.Count, added, deactivated, errors.OrderBy(e => e).Take(50).ToList());
            _log.LogInformation("Website traffic: {Found} webstore address(es) in {Dbs} production database(s) on {Servers} server(s); {Added} new, {Off} switched off, {Errors} error(s).",
                foundSet.Count, dbCount, targets.Count, added, deactivated, errors.Count);
            return LastDiscovery;
        }
        finally { _discovering.Release(); }
    }

    // ------------------------------------------------------------------ reading sources

    private HttpClient Http() => _http.CreateClient("web-traffic");

    /// <summary>Reads one source once (Cloudflare and logs from their watermark, Google Analytics today and yesterday). Errors are stored on the source.</summary>
    public async Task PollAsync(int sourceId, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var src = await db.WebSources.FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (src is null || !src.Enabled || src.Kind == WebSourceKinds.Beacon) return;
        src.LastPollUtc = DateTime.UtcNow;
        try
        {
            var cfg = WebSourceConfig.Parse(src.ConfigJson);
            var secret = src.SecretProtected is null ? "" : _protector.Unprotect(src.SecretProtected);
            long n = src.Kind switch
            {
                WebSourceKinds.Cloudflare => await PollCloudflareAsync(src, cfg, secret, ct),
                WebSourceKinds.Logs => await PollLogsAsync(db, src, cfg, secret, ct),
                WebSourceKinds.Analytics => await PollAnalyticsAsync(src, cfg, secret, ct),
                _ => 0,
            };
            src.Ingested += n;
            src.LastOkUtc = DateTime.UtcNow;
            src.LastError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            src.LastError = WebBatch.Cut(ex is WebSourceException or RequestFailedException ? ex.Message : MonitorService.FriendlyError(ex), 1000);
            _log.LogWarning("Website traffic source {Id} ({Kind}) could not be read: {Error}", src.Id, src.Kind, src.LastError);
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<long> PollCloudflareAsync(WebFeed src, WebSourceConfig cfg, string token, CancellationToken ct)
    {
        var cf = new CloudflareClient(Http(), _o.CloudflareApi, token);
        var sites = await _cache.GetAsync(ct);
        var zones = (await cf.ZonesAsync(ct))
            .Where(z => cfg.Zones is { Count: > 0 } ? cfg.Zones.Any(n => WebDomains.Normalize(n) == z.Name) : sites.Ids.Any(id => sites.DomainOf(id) is { } d && (d == z.Name || d.EndsWith("." + z.Name, StringComparison.Ordinal))))
            .ToList();
        if (zones.Count == 0) throw new WebSourceException("The token sees no Cloudflare zone that holds a registered webstore.");
        var to = WebBatch.Floor(DateTime.UtcNow.AddMinutes(-5), 5);
        var from = src.WatermarkUtc is { } w && w > to.AddHours(-24) ? w : to.AddHours(-1);
        if (from >= to) return 0;
        if (to - from > TimeSpan.FromHours(6)) to = from.AddHours(6);
        long total = 0;
        var notes = new List<string>();
        for (var start = from; start < to; start = start.AddHours(1))
        {
            var end = start.AddHours(1) < to ? start.AddHours(1) : to;
            foreach (var (id, name) in zones)
            {
                var r = await cf.ReadAsync(id, name, start, end, ct);
                var batch = await _ingest.IngestAsync(r.Requests, null, ct);
                total += batch.Stored;
                if (r.Truncated) notes.Add($"{name}: only the {CloudflareClient.Limit:N0} busiest combinations of an hour are kept");
                if (r.Detail.Length > 0) notes.Add(r.Detail);
            }
        }
        src.WatermarkUtc = to;
        _notes[src.Id] = string.Join("; ", notes.Distinct().Take(5));
        return total;
    }

    private async Task<long> PollAnalyticsAsync(WebFeed src, WebSourceConfig cfg, string json, CancellationToken ct)
    {
        var ga = _ga.GetOrAdd(src.Id, _ => new GoogleAnalyticsClient(Http(), _o, json));
        var sites = await _cache.GetAsync(ct);
        long total = 0;
        foreach (var prop in cfg.Properties ?? new List<string>())
        {
            var tz = await ga.TimeZoneAsync(prop, ct);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz));
            var from = today.AddDays(-1);
            var rows = await ga.ReportAsync(prop, from, today, tz, ct);
            var batch = await _ingest.NewBatchAsync(ct);
            foreach (var r in rows) batch.Add(r, cfg.SiteId);
            var fromUtc = TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue), tz);
            var siteIds = batch.Hits.Select(h => h.SiteId).Distinct().ToList();
            await WebStore.ReplaceAsync(_ingest.ConnectionString, WebSourceKinds.Analytics, siteIds, WebBatch.Floor(fromUtc, 60), DateTime.UtcNow.AddHours(1), batch, ct);
            total += batch.Stored;
            if (batch.Stored == 0 && rows.Count > 0) _notes[src.Id] = $"Property {prop}: no row has the host name of a registered webstore (hosts seen: {string.Join(", ", batch.Unmatched.Take(5).Select(u => u.Host))}).";
        }
        return total;
    }

    /// <summary>Reads what was appended to each log file since the last read (at most <see cref="WebOptions.MaxBlobReadMb"/> per file and poll).</summary>
    private async Task<long> PollLogsAsync(AppDbContext db, WebFeed src, WebSourceConfig cfg, string secret, CancellationToken ct)
    {
        var logs = new WebBlobLogs(cfg.ContainerUrl ?? "", secret);
        var since = (src.WatermarkUtc ?? DateTime.UtcNow.AddHours(-24)).AddHours(-3);
        var blobs = await logs.ListAsync(cfg.Prefix, new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc)), 500, ct);
        var cursors = await db.WebLogCursors.Where(c => c.SourceId == src.Id && c.UpdatedUtc >= since.AddDays(-2)).ToDictionaryAsync(c => c.Name, StringComparer.Ordinal, ct);
        var maxRead = Math.Clamp(_o.MaxBlobReadMb, 1, 1024) * 1024L * 1024L;
        long total = 0;
        DateTime newest = src.WatermarkUtc ?? DateTime.MinValue;
        foreach (var b in blobs)
        {
            cursors.TryGetValue(b.Name, out var cur);
            if (cur is not null && cur.Offset >= b.Length) continue;
            var gz = b.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
            if (gz && cur is not null) continue;          // a packed file is read once, whole
            var offset = cur?.Offset ?? 0;
            var count = gz ? Math.Min(b.Length, maxRead * 4) : Math.Min(b.Length - offset, maxRead);
            var bytes = await logs.ReadAsync(b.Name, offset, count, ct);
            long consumed;
            string text;
            if (gz)
            {
                await using var s = WebLogReader.Open(new MemoryStream(bytes), true);
                using var rd = new StreamReader(s, Encoding.UTF8);
                text = await rd.ReadToEndAsync(ct);
                consumed = b.Length;
            }
            else
            {
                // Only whole lines: the web server may be writing the last one. A file left alone for two hours is read to its end.
                var last = Array.LastIndexOf(bytes, (byte)'\n');
                var settled = DateTimeOffset.UtcNow - b.Modified > TimeSpan.FromHours(2) && offset + bytes.Length >= b.Length;
                var take = last >= 0 ? last + 1 : settled ? bytes.Length : 0;
                if (take == 0) continue;
                text = Encoding.UTF8.GetString(bytes, 0, take);
                consumed = offset + take;
            }
            var parser = new WebLogParser(cur?.Fields);
            var batch = await _ingest.NewBatchAsync(ct);
            foreach (var line in text.Split('\n'))
                foreach (var r in parser.ParseMany(line.TrimEnd('\r'))) batch.Add(r, cfg.SiteId);
            await WebStore.WriteAsync(_ingest.ConnectionString, batch, ct);
            total += batch.Stored;
            if (cur is null) { cur = new WebLogCursor { SourceId = src.Id, Name = WebBatch.Cut(b.Name, 800) }; db.WebLogCursors.Add(cur); cursors[b.Name] = cur; }
            cur.Offset = consumed; cur.ETag = WebBatch.Cut(b.ETag, 100); cur.Fields = parser.FieldsLine is { } f ? WebBatch.Cut(f, 2000) : cur.Fields; cur.UpdatedUtc = DateTime.UtcNow;
            if (b.Modified.UtcDateTime > newest) newest = b.Modified.UtcDateTime;
            await db.SaveChangesAsync(ct);
            if (batch.Stored == 0 && batch.Read > 0)
                _notes[src.Id] = batch.Unmatched.Count > 0 ? "Lines read, but no host is a registered webstore (seen: " + string.Join(", ", batch.Unmatched.Take(5).Select(u => u.Host)) + "). Pick the webstore of this log."
                    : "Lines read, but none could be stored: pick the webstore of this log (it has no host names).";
        }
        if (newest > DateTime.MinValue) src.WatermarkUtc = newest;
        return total;
    }

    /// <summary>A quick read-only check of a source's settings (lists zones, a property, or a few log files). Returns a sentence.</summary>
    public async Task<string> TestAsync(WebFeed src, CancellationToken ct)
    {
        var cfg = WebSourceConfig.Parse(src.ConfigJson);
        var secret = src.SecretProtected is null ? "" : _protector.Unprotect(src.SecretProtected);
        switch (src.Kind)
        {
            case WebSourceKinds.Cloudflare:
            {
                var zones = await new CloudflareClient(Http(), _o.CloudflareApi, secret).ZonesAsync(ct);
                var sites = await _cache.GetAsync(ct);
                var ours = zones.Where(z => sites.Ids.Any(id => sites.DomainOf(id) is { } d && (d == z.Name || d.EndsWith("." + z.Name, StringComparison.Ordinal)))).Select(z => z.Name).ToList();
                return $"The token sees {zones.Count} zone(s); {ours.Count} hold a registered webstore" + (ours.Count > 0 ? ": " + string.Join(", ", ours.Take(10)) : ".");
            }
            case WebSourceKinds.Analytics:
            {
                var ga = new GoogleAnalyticsClient(Http(), _o, secret);
                var names = new List<string>();
                foreach (var p in cfg.Properties ?? new List<string>()) { var tz = await ga.TimeZoneAsync(p, ct); names.Add(p + " (" + tz.Id + ")"); }
                return "Google Analytics answered for " + string.Join(", ", names) + ".";
            }
            case WebSourceKinds.Logs:
            {
                var blobs = await new WebBlobLogs(cfg.ContainerUrl ?? "", secret).ListAsync(cfg.Prefix, DateTimeOffset.UtcNow.AddDays(-7), 5000, ct);
                return blobs.Count == 0 ? "The container answered, but has no log file changed in the last 7 days under that folder." : $"{blobs.Count} log file(s) changed in the last 7 days; newest: {blobs[^1].Name}.";
            }
            default: return _cache.BeaconEnabled ? "The tracking script is on." : "The tracking script is off.";
        }
    }

    public void Forget(int sourceId) { _ga.TryRemove(sourceId, out _); _notes.TryRemove(sourceId, out _); }
}

/// <summary>
/// Where each webstore is hosted: its domain resolved by DNS and placed with the offline IP table (or a named network), refreshed every
/// 6 hours in the background so a page load never waits for DNS. A store behind a CDN (Cloudflare, Front Door) resolves to the CDN's
/// edge, which the label says. Private or unresolvable names get no place (never the viewer's own location).
/// </summary>
public sealed class WebHostPlaces
{
    public sealed record Place(string Ip, string Label, string? Iso, double? Lat, double? Lon);
    private readonly ConcurrentDictionary<string, Place?> _map = new(StringComparer.OrdinalIgnoreCase);
    public DateTime? LastRunUtc { get; private set; }
    public int Running;

    public Place? Get(string domain) => _map.TryGetValue(domain, out var p) ? p : null;
    public bool Due => LastRunUtc is null || DateTime.UtcNow - LastRunUtc > TimeSpan.FromHours(6);

    public async Task RefreshAsync(IReadOnlyCollection<string> domains, TrafficGeo geo, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref Running, 1) == 1) return;
        try
        {
            var (table, nets, _) = await geo.GetAsync(ct);
            using var gate = new SemaphoreSlim(16);
            await Task.WhenAll(domains.Distinct(StringComparer.OrdinalIgnoreCase).Select(async d =>
            {
                await gate.WaitAsync(ct);
                try { _map[d] = await ResolveAsync(d, table, nets, ct); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { _map[d] = null; }
                catch (System.Net.Sockets.SocketException) { _map[d] = null; }
                finally { gate.Release(); }
            }));
            LastRunUtc = DateTime.UtcNow;
        }
        finally { Interlocked.Exchange(ref Running, 0); }
    }

    private static async Task<Place?> ResolveAsync(string domain, GeoIpTable table, IReadOnlyList<NamedNetwork> nets, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        var addrs = await System.Net.Dns.GetHostAddressesAsync(domain, cts.Token);
        foreach (var a in addrs.OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1))
        {
            var ip = a.ToString();
            var p = PlaceResolver.Resolve(ip, nets, table);
            if (p.Kind is not (PlaceKind.Geo or PlaceKind.Network) || (p.Lat is null && p.Iso2 is null)) continue;
            return new Place(ip, "Hosted at " + p.Label + " (" + ip + ")", p.Iso2, p.Lat, p.Lon);
        }
        return null;
    }
}

/// <summary>
/// Background work of Website traffic: writes tracking-script hits every 30 seconds, reads every source on its interval, refreshes the
/// webstore list every <see cref="WebOptions.DiscoverHours"/>, and removes old rows daily. Only the instance holding the application lock
/// "vishai-web-collector" does this, so several instances never read a source twice.
/// </summary>
public sealed class WebCollector : BackgroundService
{
    private readonly WebTrafficService _svc;
    private readonly WebBeaconBuffer _beacons;
    private readonly WebIngestor _ingest;
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly WebOptions _o;
    private readonly ILogger<WebCollector> _log;
    private SqlConnection? _leader;
    private DateTime _lastCleanup = DateTime.MinValue;
    private readonly ConcurrentDictionary<int, DateTime> _nextPoll = new();

    private readonly WebHostPlaces _hostPlaces;
    private readonly TrafficGeo _geo;

    public WebCollector(WebTrafficService svc, WebBeaconBuffer beacons, WebIngestor ingest, IServiceScopeFactory scopes, IConfiguration config, IOptions<WebOptions> o, ILogger<WebCollector> log, WebHostPlaces hostPlaces, TrafficGeo geo)
    { _svc = svc; _beacons = beacons; _ingest = ingest; _scopes = scopes; _config = config; _o = o.Value; _log = log; _hostPlaces = hostPlaces; _geo = geo; }

    public bool IsLeader => _leader is { State: System.Data.ConnectionState.Open };

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_o.Enabled) { _log.LogInformation("Website traffic is off (WebTraffic:Enabled)."); return; }
        await Task.Delay(TimeSpan.FromSeconds(20), stop).ConfigureAwait(false);
        while (!stop.IsCancellationRequested)
        {
            try { await FlushBeaconsAsync(stop); if (await TakeLeadAsync(stop)) await TickAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Website traffic tick failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stop); } catch (OperationCanceledException) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        try { await FlushBeaconsAsync(ct); } catch (Exception ex) { _log.LogWarning(ex, "Tracking-script hits could not be saved at shutdown."); }
        if (_leader is not null) await _leader.DisposeAsync();
    }

    private async Task<bool> TakeLeadAsync(CancellationToken ct)
    {
        if (IsLeader) return true;
        if (_leader is not null) { await _leader.DisposeAsync(); _leader = null; }
        var cs = _config.GetConnectionString("SchedulerDb");
        if (string.IsNullOrWhiteSpace(cs)) return false;
        var conn = new SqlConnection(new SqlConnectionStringBuilder(cs) { ApplicationName = "VishAi Web", Pooling = false }.ConnectionString);
        try
        {
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'vishai-web-collector', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0; SELECT @r;", conn);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) >= 0) { _leader = conn; return true; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogDebug(ex, "Website traffic lock not taken."); }
        await conn.DisposeAsync();
        return false;
    }

    /// <summary>Beacon hits are written by whichever instance received them (each instance has its own buffer).</summary>
    public async Task FlushBeaconsAsync(CancellationToken ct)
    {
        var list = _beacons.Drain();
        if (list.Count > 0) await _ingest.IngestAsync(list, null, ct);
    }

    public async Task TickAsync(CancellationToken ct)
    {
        await FlushBeaconsAsync(ct);
        var last = _svc.LastDiscovery?.AtUtc;
        if (last is null || DateTime.UtcNow - last > TimeSpan.FromHours(Math.Clamp(_o.DiscoverHours, 1, 168)))
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var newest = await db.WebSites.AsNoTracking().Where(s => !s.Manual).MaxAsync(s => (DateTime?)s.LastSeenUtc, ct);
            if (last is not null || newest is null || DateTime.UtcNow - newest > TimeSpan.FromHours(Math.Clamp(_o.DiscoverHours, 1, 168)))
                await _svc.DiscoverAsync(ct);
        }
        if (_hostPlaces.Due && _hostPlaces.Running == 0)
        {
            List<string> domains;
            using (var scope = _scopes.CreateScope())
                domains = await scope.ServiceProvider.GetRequiredService<AppDbContext>().WebSites.AsNoTracking().Where(s => s.IsActive).Select(s => s.Domain).ToListAsync(ct);
            // In the background: a few thousand DNS look-ups must not hold up reading the hit sources.
            _ = Task.Run(async () =>
            {
                try { await _hostPlaces.RefreshAsync(domains, _geo, ct); _log.LogInformation("Website traffic: hosting places looked up for {Count} webstore address(es).", domains.Count); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Website traffic: looking up where the webstores are hosted failed."); }
            }, ct);
        }
        List<(int Id, string Kind)> sources;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            sources = (await db.WebSources.AsNoTracking().Where(s => s.Enabled && s.Kind != WebSourceKinds.Beacon).Select(s => new { s.Id, s.Kind }).ToListAsync(ct)).Select(s => (s.Id, s.Kind)).ToList();
        }
        foreach (var (id, kind) in sources)
        {
            if (_nextPoll.TryGetValue(id, out var next) && DateTime.UtcNow < next) continue;
            var every = kind == WebSourceKinds.Analytics ? TimeSpan.FromMinutes(30) : TimeSpan.FromSeconds(Math.Clamp(_o.PollSeconds, 60, 3600));
            _nextPoll[id] = DateTime.UtcNow + every;
            await _svc.PollAsync(id, ct);
        }
        if (DateTime.UtcNow - _lastCleanup > TimeSpan.FromHours(6))
        {
            _lastCleanup = DateTime.UtcNow;
            await WebStore.CleanupAsync(_ingest.ConnectionString, _o.KeepDays, _o.EventKeepDays, ct);
        }
    }

    /// <summary>Reads a source on the next tick (after its settings changed or "Read now").</summary>
    public void PollSoon(int sourceId) => _nextPoll.TryRemove(sourceId, out _);
}
