using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;

namespace ReportScheduler.Services.Monitoring.Web;

/// <summary>One request (or, from an aggregated source, <see cref="Count"/> identical requests) to a webstore.</summary>
public sealed record WebRequest(
    DateTime Utc, string Source, string Host, string Ip, string Method, string Path, string Query, int Status, long Bytes,
    string UserAgent, string Referrer, long Count = 1, string? Country = null, string? City = null, bool Blocked = false, string? WafDetail = null,
    long Visitors = 0, string? AgentFamily = null, bool EventOnly = false, int? CloneOf = null);
// AgentFamily: the browser name when the source already gives it (Google Analytics), instead of a user-agent string.
// CloneOf: the tracking script of this webstore ran on a page of another host (a copied site): recorded as a phishing sign only.
// EventOnly: a firewall event whose request the source's totals already count (Cloudflare): it adds a "blocked" count and an event, not a request.

/// <summary>Web server log lines to requests: IIS / Azure App Service W3C, JSON lines (Azure Front Door, Application Gateway, App Service export, Cloudflare Logpush) and the combined log format (Apache, nginx). Pure.</summary>
public sealed class WebLogParser
{
    public const int MaxLine = 16 * 1024;
    private string[]? _fields;
    private Dictionary<string, int> _ix = new(StringComparer.OrdinalIgnoreCase);
    public int Lines { get; private set; }
    public int Bad { get; private set; }

    private static readonly Regex Combined = new(
        // Unbounded repeats on purpose: the non-backtracking engine is linear anyway, and large counted repeats make it build a huge automaton.
        "^(\\S+) \\S+ \\S+ \\[([^\\]]+)\\] \"(\\S+) (\\S+)( [^\"]*)?\" ([0-9]{3}) ([0-9]+|-)( \"([^\"]*)\" \"([^\"]*)\")?",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));

    public WebLogParser(string? fieldsLine = null) { if (fieldsLine is not null) SetFields(fieldsLine); }

    /// <summary>The W3C "#Fields:" line in use (saved with the read position so a later read can resume mid-file).</summary>
    public string? FieldsLine => _fields is null ? null : "#Fields: " + string.Join(' ', _fields);

    private void SetFields(string line)
    {
        _fields = line["#Fields:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _ix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _fields.Length; i++) _ix.TryAdd(_fields[i], i);
    }

    /// <summary>Null for header, empty or unreadable lines.</summary>
    public WebRequest? Parse(string? line, string source = "logs")
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        if (line.Length > MaxLine) { Bad++; return null; }
        if (line.StartsWith("#Fields:", StringComparison.OrdinalIgnoreCase)) { SetFields(line); return null; }
        if (line[0] == '#') return null;
        Lines++;
        try
        {
            var t = line.TrimStart();
            var r = t.Length > 0 && t[0] == '{' ? FromJson(t, source) : _fields is not null ? FromW3c(line, source) : FromCombined(line, source);
            if (r is null) Bad++;
            return r;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or RegexMatchTimeoutException or OverflowException or InvalidOperationException) { Bad++; return null; }
    }

    /// <summary>A JSON line can hold one record or {"records":[...]} (Azure diagnostic settings).</summary>
    public IEnumerable<WebRequest> ParseMany(string? line, string source = "logs")
    {
        if (line is not null && line.Length <= MaxLine * 64 && line.TrimStart().StartsWith("{\"records\"", StringComparison.Ordinal))
        {
            Lines++;
            List<WebRequest> list = new();
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("records", out var recs) && recs.ValueKind == JsonValueKind.Array)
                    foreach (var rec in recs.EnumerateArray())
                        if (FromJsonElement(rec, source) is { } r) list.Add(r);
            }
            catch (JsonException) { Bad++; }
            foreach (var r in list) yield return r;
            yield break;
        }
        if (Parse(line, source) is { } one) yield return one;
    }

    private string F(string[] parts, params string[] names)
    {
        foreach (var n in names)
            if (_ix.TryGetValue(n, out var i) && i < parts.Length) { var v = parts[i]; return v == "-" ? "" : v; }
        return "";
    }

    private WebRequest? FromW3c(string line, string source)
    {
        var p = line.Split(' ');
        if (_fields is null || p.Length < _fields.Length) return null;
        var date = F(p, "date"); var time = F(p, "time");
        if (!DateTime.TryParseExact(date + " " + time, new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff" }, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)) return null;
        var ip = WebAddresses.Pick(F(p, "c-ip"), F(p, "x-forwarded-for", "cs(x-forwarded-for)", "x-client-ip", "cs(x-client-ip)"));
        int.TryParse(F(p, "sc-status"), NumberStyles.None, CultureInfo.InvariantCulture, out var status);
        long.TryParse(F(p, "sc-bytes"), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes);
        return new WebRequest(utc, source, F(p, "cs-host", "cs(host)", "s-computername-host"), ip, F(p, "cs-method"), F(p, "cs-uri-stem"), F(p, "cs-uri-query"),
            status, bytes, F(p, "cs(user-agent)", "cs-user-agent").Replace('+', ' '), F(p, "cs(referer)", "cs-referer"));
    }

    private static WebRequest? FromCombined(string line, string source)
    {
        var m = Combined.Match(line);
        if (!m.Success) return null;
        if (!DateTime.TryParseExact(m.Groups[2].Value, "dd/MMM/yyyy:HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var utc)) return null;
        var target = m.Groups[4].Value;
        string host = "", path = target, query = "";
        if (Uri.TryCreate(target, UriKind.Absolute, out var abs) && (abs.Scheme == "http" || abs.Scheme == "https")) { host = abs.Host; path = abs.AbsolutePath; query = abs.Query.TrimStart('?'); }
        else { var q = target.IndexOf('?'); if (q >= 0) { path = target[..q]; query = target[(q + 1)..]; } }
        long.TryParse(m.Groups[7].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes);
        return new WebRequest(utc, source, host, WebAddresses.Clean(m.Groups[1].Value), m.Groups[3].Value, path, query,
            int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture), bytes, m.Groups[10].Value, m.Groups[9].Value == "-" ? "" : m.Groups[9].Value);
    }

    private static WebRequest? FromJson(string line, string source)
    {
        using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 16 });
        return FromJsonElement(doc.RootElement, source);
    }

    private static string S(JsonElement o, params string[] names)
    {
        foreach (var n in names)
            if (o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v))
                return v.ValueKind switch { JsonValueKind.String => v.GetString() ?? "", JsonValueKind.Number => v.GetRawText(), JsonValueKind.True => "true", JsonValueKind.False => "false", _ => "" };
        return "";
    }

    /// <summary>Front Door / Application Gateway put the request under "properties" and the time at the top.</summary>
    private static WebRequest? FromJsonElement(JsonElement rec, string source)
    {
        if (rec.ValueKind != JsonValueKind.Object) return null;
        var p = rec.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object ? props : rec;
        var timeText = S(rec, "time", "timeGenerated", "TimeGenerated", "timestamp", "@timestamp", "datetime", "EdgeStartTimestamp");
        if (timeText.Length == 0) timeText = S(p, "time", "timeStamp", "timestamp", "TimeGenerated", "EdgeStartTimestamp");
        DateTime utc;
        if (long.TryParse(timeText, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch))
            utc = epoch > 100_000_000_000_000 ? DateTime.UnixEpoch.AddTicks(epoch / 100) : epoch > 100_000_000_000 ? DateTime.UnixEpoch.AddMilliseconds(epoch) : DateTime.UnixEpoch.AddSeconds(epoch);
        else if (!DateTime.TryParse(timeText, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc)) return null;

        var host = S(p, "hostName", "host", "Host", "requestHost", "originalHost", "ClientRequestHost", "CsHost", "cs_host");
        var uri = S(p, "requestUri", "ClientRequestURI", "url", "requestUrl", "originalRequestUriWithArgs");
        var path = S(p, "CsUriStem", "path", "uriStem", "requestPath");
        var query = S(p, "CsUriQuery", "query", "uriQuery", "requestQuery");
        if (uri.Length > 0 && path.Length == 0)
        {
            if (Uri.TryCreate(uri, UriKind.Absolute, out var abs) && (abs.Scheme == "http" || abs.Scheme == "https"))
            { if (host.Length == 0) host = abs.Host; path = abs.AbsolutePath; query = abs.Query.TrimStart('?'); }
            else { var q = uri.IndexOf('?'); path = q >= 0 ? uri[..q] : uri; query = q >= 0 ? uri[(q + 1)..] : ""; }
        }
        if (path.Length == 0) return null;
        var ip = WebAddresses.Pick(S(p, "clientIp", "clientIP", "ClientIP", "client_ip", "ClientIp", "CIp", "c_ip", "remoteAddr", "clientAddress", "ClientRequestIP", "ip"),
            S(p, "xForwardedFor", "XForwardedFor", "x_forwarded_for", "X-Forwarded-For"));
        int.TryParse(S(p, "httpStatusCode", "httpStatus", "ScStatus", "status", "EdgeResponseStatus", "statusCode"), NumberStyles.None, CultureInfo.InvariantCulture, out var status);
        long.TryParse(S(p, "responseBytes", "sentBytes", "ScBytes", "bytes", "EdgeResponseBytes", "bytesSent"), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes);
        var action = S(p, "action", "WAFAction", "SecurityAction", "wafAction").ToLowerInvariant();
        var blocked = action is "block" or "blocked" or "deny" or "challenge" or "managed_challenge" or "jschallenge" or "drop";
        var rule = S(p, "ruleName", "ruleId", "WAFRuleID", "SecurityRuleID", "policy");
        var country = S(p, "clientCountry", "ClientCountry", "country");
        return new WebRequest(utc, source, host, ip, S(p, "httpMethod", "method", "CsMethod", "ClientRequestMethod", "requestMethod"), path, query, status, bytes,
            S(p, "userAgent", "UserAgent", "CsUserAgent", "ClientRequestUserAgent", "user_agent"), S(p, "referer", "referrer", "Referer", "CsReferer", "ClientRequestReferer"),
            1, country.Length == 2 ? country.ToUpperInvariant() : null, null, blocked, blocked ? ("Firewall " + action + (rule.Length > 0 ? " (rule " + rule + ")" : "")).Trim() : null);
    }
}

/// <summary>
/// Turns requests into stored rows: visitors per 5 minutes, pages per hour (at most <see cref="MaxPathsPerVisitorHour"/> per visitor and hour),
/// and suspicious requests. Requests for hosts that are not a registered production webstore are counted but not stored. Pure apart from the
/// place lookup, which is passed in.
/// </summary>
public sealed class WebBatch
{
    public const int MaxPathsPerVisitorHour = 50;
    public const int MaxEvents = 20_000;
    public const string OtherPages = "(other pages)";
    private static readonly HashSet<string> AttackKinds = new(StringComparer.Ordinal) { "sqli", "xss", "traversal", "rce", "probe", "scanner" };

    private readonly WebSiteIndex _sites;
    private readonly Func<string, GeoPlace> _resolve;
    private readonly Dictionary<string, GeoPlace> _places = new(StringComparer.Ordinal);
    private readonly Dictionary<(DateTime, int, string, string, string, string, bool), WebHit> _hits = new();
    private readonly Dictionary<(DateTime, int, string, string, string), WebVisit> _visits = new();
    private readonly Dictionary<(DateTime, int, string, string), int> _pathsPerVisitor = new();
    private readonly Dictionary<(DateTime, int?, string, string, string), WebEvent> _events = new();
    private readonly Dictionary<string, long> _unmatched = new(StringComparer.Ordinal);

    public long Read { get; private set; }
    public long Stored { get; private set; }
    public long Skipped { get; private set; }
    public DateTime? NewestUtc { get; private set; }

    public WebBatch(WebSiteIndex sites, Func<string, GeoPlace> resolve) { _sites = sites; _resolve = resolve; }

    public IReadOnlyCollection<WebHit> Hits => _hits.Values;
    public IReadOnlyCollection<WebVisit> Visits => _visits.Values;
    public IReadOnlyCollection<WebEvent> Events => _events.Values;
    /// <summary>Hosts seen in the requests that are not a registered webstore, busiest first.</summary>
    public IReadOnlyList<(string Host, long Requests)> Unmatched => _unmatched.OrderByDescending(x => x.Value).Take(20).Select(x => (x.Key, x.Value)).ToList();

    public static DateTime Floor(DateTime utc, int minutes) => new(utc.Ticks - utc.Ticks % TimeSpan.FromMinutes(minutes).Ticks, DateTimeKind.Utc);

    private GeoPlace Place(WebRequest r)
    {
        if (r.Ip.Length > 0)
        {
            if (!_places.TryGetValue(r.Ip, out var p)) { p = _resolve(r.Ip); if (_places.Count < 200_000) _places[r.Ip] = p; }
            if (p.Kind == PlaceKind.Unknown && r.Country is { Length: 2 } c) return Country(c, r.City);
            return p;
        }
        return r.Country is { Length: 2 } cc ? Country(cc, r.City) : new GeoPlace(PlaceKind.Unknown, PlaceResolver.UnknownKey, "Unknown location", null, null, null, null);
    }

    private static GeoPlace Country(string iso, string? city) =>
        string.IsNullOrWhiteSpace(city) || city == "(not set)"
            ? new GeoPlace(PlaceKind.Geo, "cc:" + iso, iso, iso, null, null, null)
            : new GeoPlace(PlaceKind.Geo, "gcity:" + iso + ":" + city, city, iso, city, null, null);

    /// <param name="defaultSite">The webstore of a log that has no host field (one log per site), else null.</param>
    public void Add(WebRequest r, int? defaultSite)
    {
        Read += r.Count;
        var host = WebDomains.Normalize(r.Host);
        if (r.CloneOf is { } copied)
        {
            AddEvent(r, copied, new WebSign("clone", 3, $"The tracking script of {_sites.DomainOf(copied)} ran on {host ?? "another site"}: a copy of the store (phishing), or a test site you should list"), host ?? "");
            Skipped += r.Count;
            return;
        }
        var site = host is null ? defaultSite : _sites.Match(host);
        var signs = WebSignatures.Check(r.Path, r.Query, r.UserAgent, r.Referrer, _sites);
        if (site is null && host is not null && defaultSite is not null && !_sites.IsOwn(host)) site = defaultSite;   // another name pointed at the store's server
        if (site is null)
        {
            if (host is not null && _sites.LookalikeOf(host) is { } look) { AddEvent(r, look.Id, new WebSign("host", 3, $"Requests for {host}, which imitates {look.Domain}, reached a webstore server"), host); }
            if (host is not null && _unmatched.Count < 5000) _unmatched[host] = _unmatched.GetValueOrDefault(host) + r.Count;
            Skipped += r.Count;
            return;
        }
        Stored += r.Count;
        if (NewestUtc is null || r.Utc > NewestUtc) NewestUtc = r.Utc;
        if (host is not null && _sites.Match(host) is null && !_sites.IsOwn(host))
            signs.Add(new WebSign("host", 2, $"Request for another host name ({host}) reached this webstore"));

        var (agent, _, isBot) = r.AgentFamily is { Length: > 0 } fam ? (fam, WebAgents.Kind.Browser, false) : WebAgents.Classify(r.UserAgent);
        var place = Place(r);
        var bucket = Floor(r.Utc, 5);
        var attack = signs.Any(s => AttackKinds.Contains(s.Kind));
        var post = string.Equals(r.Method, "POST", StringComparison.OrdinalIgnoreCase);
        var key = (bucket, site.Value, r.Source, r.Ip, r.Ip.Length > 0 ? "" : place.Key, agent, isBot);
        if (!_hits.TryGetValue(key, out var h))
        {
            h = new WebHit
            {
                BucketUtc = bucket, SiteId = site.Value, Source = r.Source, Ip = r.Ip, PlaceKey = Cut(place.Key, 200), PlaceLabel = Cut(place.Label, 200),
                Country = place.Iso2 ?? "", City = Cut(place.City ?? "", 100), Lat = place.Lat, Lon = place.Lon, Agent = Cut(agent, 60), IsBot = isBot,
            };
            _hits[key] = h;
        }
        if (r.EventOnly)
        {
            if (r.Blocked) h.Blocked += r.Count;
            if (attack) h.Attacks += r.Count;
            foreach (var s in signs) AddEvent(r, site, s, host ?? "");
            if (r.Blocked) AddEvent(r, site, new WebSign("waf", 1, r.WafDetail ?? "Blocked by the firewall"), host ?? "");
            return;
        }
        h.Requests += r.Count;
        h.Visitors += r.Visitors;
        h.Bytes += r.Bytes;
        if (r.Status is >= 400 and < 500) h.Errors4xx += r.Count;
        if (r.Status >= 500) h.Errors5xx += r.Count;
        if (r.Blocked) h.Blocked += r.Count;
        if (post) h.Posts += r.Count;
        if (WebSignatures.IsLogin(r.Method, r.Path)) h.Logins += r.Count;
        if (WebSignatures.IsCheckout(r.Method, r.Path)) h.Checkouts += r.Count;
        if (attack) h.Attacks += r.Count;

        var hour = Floor(r.Utc, 60);
        var path = WebSignatures.CleanPath(r.Path);
        var pv = (hour, site.Value, r.Source, r.Ip);
        if (!_visits.ContainsKey((hour, site.Value, r.Source, r.Ip, path)))
        {
            var n = _pathsPerVisitor.GetValueOrDefault(pv);
            if (n >= MaxPathsPerVisitorHour) path = OtherPages; else _pathsPerVisitor[pv] = n + 1;
        }
        var vk = (hour, site.Value, r.Source, r.Ip, path);
        if (!_visits.TryGetValue(vk, out var v)) _visits[vk] = v = new WebVisit { HourUtc = hour, SiteId = site.Value, Source = r.Source, Ip = r.Ip, Path = path };
        v.Requests += r.Count;
        v.Bytes += r.Bytes;
        if (r.Status >= 400) v.Errors += r.Count;
        if (attack) v.Attacks += r.Count;

        foreach (var s in signs) AddEvent(r, site, s, host ?? "");
        if (r.Blocked) AddEvent(r, site, new WebSign("waf", 1, r.WafDetail ?? "Blocked by the firewall"), host ?? "");
    }

    private void AddEvent(WebRequest r, int? site, WebSign s, string host)
    {
        var bucket = Floor(r.Utc, 5);
        var path = WebSignatures.CleanPath(r.Path);
        var k = (bucket, site, r.Ip, s.Kind, path);
        if (_events.TryGetValue(k, out var e))
        {
            e.Count = (int)Math.Min(int.MaxValue, e.Count + r.Count);
            if (r.Utc > e.LastUtc) e.LastUtc = r.Utc;
            if (r.Utc < e.Utc) e.Utc = r.Utc;
            if (s.Severity > e.Severity) e.Severity = s.Severity;
            return;
        }
        if (_events.Count >= MaxEvents) return;
        var place = Place(r);
        _events[k] = new WebEvent
        {
            Utc = r.Utc, LastUtc = r.Utc, SiteId = site, Source = r.Source, Ip = r.Ip, Country = place.Iso2 ?? "", Kind = s.Kind, Severity = s.Severity,
            Method = Cut(r.Method.ToUpperInvariant(), 10), Host = Cut(host, 253), Path = path, Query = Cut(Clean(r.Query), 400), Status = r.Status,
            Agent = Cut(Clean(r.UserAgent), 300), Detail = Cut(s.Detail, 300), Count = (int)Math.Min(int.MaxValue, r.Count),
        };
    }

    public static string Cut(string s, int n) => s.Length <= n ? s : s[..n];
    private static string Clean(string s) => new(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
}

/// <summary>Writes a batch with bulk copy (thousands of rows a second) and removes old rows.</summary>
public static class WebStore
{
    public static async Task WriteAsync(string connectionString, WebBatch batch, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await BulkAsync(conn, "rpt.WebHits", HitsTable(batch.Hits), ct);
        await BulkAsync(conn, "rpt.WebVisits", VisitsTable(batch.Visits), ct);
        await BulkAsync(conn, "rpt.WebEvents", EventsTable(batch.Events), ct);
    }

    /// <summary>Google Analytics figures of an hour change while the hour is young: its rows are replaced, never added twice.</summary>
    public static async Task ReplaceAsync(string connectionString, string source, IReadOnlyCollection<int> siteIds, DateTime fromUtc, DateTime toUtc, WebBatch batch, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        var ids = string.Join(',', siteIds);
        foreach (var (table, col) in new[] { ("rpt.WebHits", "BucketUtc"), ("rpt.WebVisits", "HourUtc") })
        {
            await using var del = new SqlCommand($"DELETE FROM {table} WHERE Source = @s AND {col} >= @f AND {col} < @t AND SiteId IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@ids, ','));", conn, tx) { CommandTimeout = 120 };
            del.Parameters.Add("@s", SqlDbType.NVarChar, 10).Value = source;
            del.Parameters.Add("@f", SqlDbType.DateTime2).Value = fromUtc;
            del.Parameters.Add("@t", SqlDbType.DateTime2).Value = toUtc;
            del.Parameters.Add("@ids", SqlDbType.NVarChar, 4000).Value = ids.Length == 0 ? "0" : ids;
            await del.ExecuteNonQueryAsync(ct);
        }
        await BulkAsync(conn, "rpt.WebHits", HitsTable(batch.Hits), ct, tx);
        await BulkAsync(conn, "rpt.WebVisits", VisitsTable(batch.Visits), ct, tx);
        await tx.CommitAsync(ct);
    }

    /// <summary>Deletes rows past the keep period, a batch at a time so the log never grows much.</summary>
    public static async Task CleanupAsync(string connectionString, int keepDays, int eventKeepDays, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        foreach (var (table, col, days) in new[] { ("rpt.WebHits", "BucketUtc", keepDays), ("rpt.WebVisits", "HourUtc", keepDays), ("rpt.WebEvents", "Utc", eventKeepDays) })
            for (var i = 0; i < 200; i++)
            {
                await using var cmd = new SqlCommand($"DELETE TOP (20000) FROM {table} WHERE {col} < DATEADD(DAY, -@d, SYSUTCDATETIME());", conn) { CommandTimeout = 120 };
                cmd.Parameters.AddWithValue("@d", Math.Clamp(days, 1, 3650));
                if (await cmd.ExecuteNonQueryAsync(ct) < 20000) break;
            }
    }

    private static async Task BulkAsync(SqlConnection conn, string table, DataTable data, CancellationToken ct, SqlTransaction? tx = null)
    {
        if (data.Rows.Count == 0) return;
        using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = table, BatchSize = 5000, BulkCopyTimeout = 300 };
        foreach (DataColumn c in data.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(data, ct);
    }

    private static DataTable HitsTable(IEnumerable<WebHit> rows)
    {
        var t = new DataTable();
        foreach (var (n, ty) in new[] { ("BucketUtc", typeof(DateTime)), ("SiteId", typeof(int)), ("Source", typeof(string)), ("Ip", typeof(string)), ("PlaceKey", typeof(string)),
                     ("PlaceLabel", typeof(string)), ("Country", typeof(string)), ("City", typeof(string)), ("Lat", typeof(double)), ("Lon", typeof(double)), ("Agent", typeof(string)),
                     ("IsBot", typeof(bool)), ("Requests", typeof(long)), ("Visitors", typeof(long)), ("Bytes", typeof(long)), ("Errors4xx", typeof(long)), ("Errors5xx", typeof(long)),
                     ("Blocked", typeof(long)), ("Posts", typeof(long)), ("Logins", typeof(long)), ("Checkouts", typeof(long)), ("Attacks", typeof(long)) })
            t.Columns.Add(n, ty);
        foreach (var h in rows)
            t.Rows.Add(h.BucketUtc, h.SiteId, h.Source, h.Ip, h.PlaceKey, h.PlaceLabel, h.Country, h.City, (object?)h.Lat ?? DBNull.Value, (object?)h.Lon ?? DBNull.Value,
                h.Agent, h.IsBot, h.Requests, h.Visitors, h.Bytes, h.Errors4xx, h.Errors5xx, h.Blocked, h.Posts, h.Logins, h.Checkouts, h.Attacks);
        return t;
    }

    private static DataTable VisitsTable(IEnumerable<WebVisit> rows)
    {
        var t = new DataTable();
        foreach (var (n, ty) in new[] { ("HourUtc", typeof(DateTime)), ("SiteId", typeof(int)), ("Source", typeof(string)), ("Ip", typeof(string)), ("Path", typeof(string)),
                     ("Requests", typeof(long)), ("Errors", typeof(long)), ("Bytes", typeof(long)), ("Attacks", typeof(long)) })
            t.Columns.Add(n, ty);
        foreach (var v in rows) t.Rows.Add(v.HourUtc, v.SiteId, v.Source, v.Ip, v.Path, v.Requests, v.Errors, v.Bytes, v.Attacks);
        return t;
    }

    private static DataTable EventsTable(IEnumerable<WebEvent> rows)
    {
        var t = new DataTable();
        foreach (var (n, ty) in new[] { ("Utc", typeof(DateTime)), ("LastUtc", typeof(DateTime)), ("SiteId", typeof(int)), ("Source", typeof(string)), ("Ip", typeof(string)),
                     ("Country", typeof(string)), ("Kind", typeof(string)), ("Severity", typeof(int)), ("Method", typeof(string)), ("Host", typeof(string)), ("Path", typeof(string)),
                     ("Query", typeof(string)), ("Status", typeof(int)), ("Agent", typeof(string)), ("Detail", typeof(string)), ("Count", typeof(int)) })
            t.Columns.Add(n, ty);
        foreach (var e in rows)
            t.Rows.Add(e.Utc, e.LastUtc, (object?)e.SiteId ?? DBNull.Value, e.Source, e.Ip, e.Country, e.Kind, e.Severity, e.Method, e.Host, e.Path, e.Query, e.Status, e.Agent, e.Detail, e.Count);
        return t;
    }
}
