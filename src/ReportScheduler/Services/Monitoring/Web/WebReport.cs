using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;

namespace ReportScheduler.Services.Monitoring.Web;

/// <summary>What the page asks for: a period, the webstores (empty = all), the sources (empty = all), bots or not.</summary>
public sealed record WebFilter(TrafficRange Range, IReadOnlyList<int> Sites, IReadOnlyList<string> Sources, bool Bots, bool Admin)
{
    public string Key => $"{Range.Key}|{string.Join(',', Sites.OrderBy(x => x))}|{string.Join(',', Sources.OrderBy(x => x, StringComparer.Ordinal))}|{Bots}|{Admin}";

    public static WebFilter Of(string? range, string? sites, string? sources, bool? bots, bool admin)
    {
        var s = (sites ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1).Where(i => i > 0).Distinct().Take(2000).ToList();
        var k = (sources ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(WebSourceKinds.All.Contains).Distinct().ToList();
        return new WebFilter(TrafficRange.Of(range), s, k, bots ?? true, admin);
    }
}

public sealed record WebTotalsDto(long Req, long Visitors, long Bytes, long Err4, long Err5, long Blocked, long Posts, long Logins, long Checkouts, long Attacks, long BotReq);
public sealed record WebSiteDto(int Id, string Domain, string Client, int? TargetId, string? Database, bool Active, bool Manual, double? Lat, double? Lon, string? PlaceLabel,
    DateTime LastSeenUtc, WebTotalsDto Totals, Dictionary<string, DateTime> LastHit);
public sealed record WebPointDto(DateTime T, long Req, long Visitors, long Err, long Blocked, long Attacks);
public sealed record WebPlaceDto(string Key, string Label, string Iso, string City, double? Lat, double? Lon, int SiteId, WebTotalsDto Totals);
public sealed record WebVisitorDto(string Ip, string PlaceKey, string PlaceLabel, string Iso, string City, double? Lat, double? Lon, string Agent, int Agents, bool Bot,
    int Sites, int SiteId, DateTime FirstUtc, DateTime LastUtc, WebTotalsDto Totals);
public sealed record WebPageDto(int SiteId, string Path, long Req, long Visitors, long Errors, long Bytes, long Attacks);
public sealed record WebNamedDto(string Name, bool Bot, long Req, long Visitors);
public sealed record WebEventDto(DateTime Utc, DateTime LastUtc, int? SiteId, string Source, string Ip, string Iso, string Kind, string Severity, string Method, string Host,
    string Path, string Query, int Status, string Agent, string Detail, int Count);
public sealed record WebFindingDto(string Id, string Severity, int Rank, string Category, string Kind, string Title, string Detail, string Advice, string Tag,
    string? Ip, int? SiteId, string? Domain, string? Iso, string? PlaceLabel, double? Lat, double? Lon, DateTime FirstUtc, DateTime LastUtc, long Count, List<string> Evidence);
public sealed record WebReportDto(DateTime FromUtc, DateTime ToUtc, string Range, int StepMinutes, WebTotalsDto Totals, List<WebSiteDto> Sites, List<WebPointDto> Timeline,
    List<WebPlaceDto> Places, List<WebVisitorDto> Visitors, List<WebPageDto> Pages, List<WebNamedDto> Agents, List<WebNamedDto> Countries, List<WebNamedDto> Sources,
    List<WebFindingDto> Findings, List<WebEventDto> Events, bool HasData);

/// <summary>Per address and webstore: the counters the threat rules look at.</summary>
public sealed record WebSignal(string Ip, int SiteId, string Iso, string PlaceLabel, double? Lat, double? Lon, string Agent, bool Bot, long Req, long Err4, long Posts,
    long Logins, long Checkouts, long Attacks, long Blocked, long Peak, DateTime FirstUtc, DateTime LastUtc);
/// <summary>Suspicious requests grouped per webstore, address and kind.</summary>
public sealed record WebEventGroup(int? SiteId, string Ip, string Iso, string Kind, int Severity, long Count, long Ok, DateTime FirstUtc, DateTime LastUtc, string SamplePath,
    string SampleQuery, string SampleDetail, string SampleAgent);

/// <summary>
/// Website security findings from the stored counters and suspicious requests. Pure, unit-tested. Each finding says what was seen, why it
/// matters, what to do, and carries an OWASP / MITRE ATT&amp;CK reference.
/// </summary>
public static class WebThreats
{
    private static readonly HashSet<string> GoodBots = new(StringComparer.Ordinal)
    {
        "Googlebot", "Google Ads bot", "Google AdSense", "Google inspection", "Google Store bot", "Bingbot", "Bing Ads bot", "Applebot", "DuckDuckBot", "YandexBot",
        "Baiduspider", "Yahoo Slurp", "Facebook preview", "Twitterbot", "LinkedInBot", "Pinterestbot", "UptimeRobot", "Pingdom", "Site24x7", "StatusCake", "Datadog",
        "New Relic", "Cloudflare Always Online", "Cloudflare health check", "Azure Always On", "IIS warm-up",
    };

    private sealed record KindInfo(string Category, string Title, string Tag, string Advice);
    private static readonly Dictionary<string, KindInfo> Kinds = new(StringComparer.Ordinal)
    {
        ["sqli"] = new("attack", "SQL injection attempts", "OWASP A03 Injection · ATT&CK T1190",
            "Block the address at Cloudflare or the web firewall. Check that the store answered these requests with an error (4xx), not 200, and look in the web server's error log and the database for unexpected changes at those times. Znode's own queries are parameterised; custom code or procedures that build SQL from text are at risk."),
        ["xss"] = new("attack", "Cross-site scripting attempts", "OWASP A03 Injection · ATT&CK T1189",
            "Block the address. Check that the store never echoes these parameters back into a page unencoded (search, error and 'returnUrl' pages first) and that a Content-Security-Policy is set."),
        ["traversal"] = new("attack", "Path traversal attempts", "OWASP A01 Broken access control · ATT&CK T1083",
            "Block the address and confirm every answer was 4xx. Make sure no file download or image handler takes a path from the address."),
        ["rce"] = new("attack", "Command or code injection attempts", "OWASP A03 Injection · ATT&CK T1190, T1059",
            "Treat as urgent: block the address, check that every answer was 4xx, and that the server's components (Log4j, template engines, image libraries) are patched. Look for new files or processes on the web servers."),
        ["probe"] = new("attack", "Probing for files and admin pages", "ATT&CK T1595.003 Wordlist scanning",
            "Usually an automated scan. Block the address if it keeps going, and make sure none of the files it looked for (.env, .git, backups, web.config) can be downloaded."),
        ["scanner"] = new("attack", "Attack tool in use", "ATT&CK T1595.002 Vulnerability scanning",
            "An attack tool named itself. Unless it is your own penetration test, block the address at Cloudflare or the firewall."),
        ["redirect"] = new("phishing", "Open-redirect attempts (phishing links)", "OWASP A01 · ATT&CK T1566.002 Spearphishing link",
            "Someone is building links on your store's address that send shoppers to another site. Make sure the store only redirects to its own pages (return URLs must be relative), and block the address."),
        ["clone"] = new("phishing", "Copy of the store on another site", "ATT&CK T1583.001 Acquire domains · T1566",
            "The store's tracking script ran on a page of another host: someone copied the store's pages (a phishing site) or a test site uses production code. Check the host; if it is not yours, report it to its hosting provider and registrar and warn shoppers."),
        ["host"] = new("phishing", "Foreign host name pointed at the store", "ATT&CK T1583.001 Acquire domains",
            "Requests for another domain reached the store's server: someone may proxy or frame the store under a look-alike name. Make the web server answer only its own host names."),
        ["lookalike"] = new("phishing", "Visitors arriving from a look-alike site", "ATT&CK T1566.002 · T1583.001",
            "Shoppers came from a site whose name imitates the store. It may be a phishing site that sends them on after taking their details. Check it and report it."),
        ["waf"] = new("firewall", "Requests blocked by the firewall", "Defence in place",
            "The firewall stopped these requests. Nothing to do unless they continue at a high rate; then block the address or the country at the edge."),
    };

    public static string Id(params object?[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)))))).ToLowerInvariant()[..12];

    private static int Rank(string sev) => sev switch { "critical" => 4, "high" => 3, "medium" => 2, _ => 1 };

    public static List<WebFindingDto> Detect(IReadOnlyList<WebSignal> signals, IReadOnlyList<WebEventGroup> events, IReadOnlyList<(int SiteId, int Ips, long Logins)> spread,
        Func<int?, string?> domain, WebOptions o, bool admin, DateTime nowUtc)
    {
        var list = new List<WebFindingDto>();
        var place = signals.GroupBy(s => s.Ip).ToDictionary(g => g.Key, g => g.First());
        DateTime Clamp(DateTime t) => t > nowUtc ? nowUtc : t;

        foreach (var e in events)
        {
            if (!Kinds.TryGetValue(e.Kind, out var k)) continue;
            var sev = e.Severity;
            if (e.Kind is "sqli" or "rce" or "traversal" && e.Ok > 0 && e.Count >= 20) sev = Math.Min(4, sev + 1);
            if (e.Kind == "waf") sev = e.Count >= 1000 ? 2 : 1;
            var p = place.GetValueOrDefault(e.Ip);
            var sample = e.SamplePath + (admin && e.SampleQuery.Length > 0 ? "?" + e.SampleQuery : e.SampleQuery.Length > 0 ? "?" + RedactQuery(e.SampleQuery) : "");
            var detail = $"{e.Count:N0} request(s)" + (e.Ip.Length > 0 ? " from " + e.Ip : "") + (e.Iso.Length > 0 ? " (" + e.Iso + ")" : "") + (domain(e.SiteId) is { } d ? " to " + d : "") + ". " + e.SampleDetail + "."
                + (e.Ok > 0 && e.Kind is "sqli" or "xss" or "traversal" or "rce" ? $" The store answered {e.Ok:N0} of them with a success status: check they were harmless." : "");
            var evidence = new List<string> { "Example: " + e.SampleDetail + " — " + Cut(sample, 300) };
            if (e.SampleAgent.Length > 0) evidence.Add("Browser name: " + Cut(e.SampleAgent, 160));
            list.Add(new WebFindingDto(Id(e.Kind, e.Ip, e.SiteId), WebSignatures.SeverityName(sev), sev, k.Category, e.Kind, k.Title, detail, k.Advice, k.Tag,
                e.Ip.Length > 0 ? e.Ip : null, e.SiteId, domain(e.SiteId), e.Iso.Length > 0 ? e.Iso : p?.Iso, p?.PlaceLabel, p?.Lat, p?.Lon, e.FirstUtc, Clamp(e.LastUtc), e.Count, evidence));
        }

        foreach (var s in signals)
        {
            var where = (s.PlaceLabel.Length > 0 ? s.PlaceLabel : s.Iso);
            WebFindingDto F(string kind, string category, int sev, string title, string detail, string advice, string tag, long count) =>
                new(Id(kind, s.Ip, s.SiteId), WebSignatures.SeverityName(sev), sev, category, kind, title, detail, advice, tag, s.Ip, s.SiteId, domain(s.SiteId), s.Iso, s.PlaceLabel,
                    s.Lat, s.Lon, s.FirstUtc, Clamp(s.LastUtc), count, new List<string> { $"{s.Req:N0} request(s), {s.Posts:N0} POST, {s.Err4:N0} client errors · browser name {s.Agent}" });
            if (s.Logins >= o.LoginAttempts)
                list.Add(F("bruteforce", "abuse", s.Logins >= o.LoginAttempts * 10 ? 4 : 3, "Password guessing on the sign-in page",
                    $"{s.Logins:N0} sign-in attempts from {s.Ip} ({where}) to {domain(s.SiteId)}.",
                    "Lock or slow down sign-ins from this address (Cloudflare rate limiting or a WAF rule on the login page), and check whether any of the tried accounts signed in successfully. Enable CAPTCHA or MFA on the store's sign-in.",
                    "OWASP A07 Authentication failures · ATT&CK T1110", s.Logins));
            if (s.Checkouts >= o.CheckoutAttempts)
                list.Add(F("cardtesting", "abuse", s.Checkouts >= o.CheckoutAttempts * 6 ? 4 : 3, "Card testing at checkout",
                    $"{s.Checkouts:N0} checkout or payment submissions from {s.Ip} ({where}) to {domain(s.SiteId)}.",
                    "Someone may be testing stolen card numbers. Rate-limit the payment step, turn on the payment provider's fraud rules (velocity, AVS/CVV), add CAPTCHA at checkout, and review the orders and payment attempts from this address.",
                    "OWASP OAT-001 Carding · ATT&CK T1110", s.Checkouts));
            if (s.Peak >= o.FloodPer5Min)
                list.Add(F("flood", "abuse", s.Peak >= o.FloodPer5Min * 4 ? 3 : 2, "Request flood",
                    $"Up to {s.Peak:N0} requests in 5 minutes from {s.Ip} ({where}) to {domain(s.SiteId)}" + (s.Bot ? $" ({s.Agent})." : "."),
                    "A denial-of-service attempt or an aggressive scraper. Rate-limit the address at Cloudflare or the load balancer; if it is a known partner or monitoring tool, raise its limit instead.",
                    "OWASP OAT-015 Denial of service · ATT&CK T1499", s.Peak));
            if (s.Req >= 100 && s.Err4 * 10 >= s.Req * 6)
                list.Add(F("errors", "attack", 2, "Mostly failing requests (probing)",
                    $"{s.Err4:N0} of {s.Req:N0} requests from {s.Ip} ({where}) to {domain(s.SiteId)} failed with a client error.",
                    "Asking for pages that do not exist, again and again, is how scanners map a site. Block the address if it keeps going.",
                    "ATT&CK T1595 Active scanning", s.Err4));
            if (s.Bot && !GoodBots.Contains(s.Agent) && s.Req >= 3000)
                list.Add(F("scraper", "bot", 1, "Heavy automated client (scraping)",
                    $"{s.Req:N0} requests from {s.Ip} ({where}) to {domain(s.SiteId)} by {s.Agent}.",
                    "Prices and product data may be being copied. If it is not a partner, rate-limit or block it, or use Cloudflare Bot Fight Mode.",
                    "OWASP OAT-011 Scraping", s.Req));
        }

        foreach (var (siteId, ips, logins) in spread)
            if (ips >= 10 && logins >= o.LoginAttempts * 3)
                list.Add(new WebFindingDto(Id("stuffing", siteId), WebSignatures.SeverityName(logins >= o.LoginAttempts * 20 ? 3 : 2), logins >= o.LoginAttempts * 20 ? 3 : 2, "abuse", "stuffing",
                    "Sign-in attempts from many addresses", $"{logins:N0} sign-in attempts from {ips:N0} addresses to {domain(siteId)}.",
                    "Spread over many addresses, this is how stolen passwords from other sites are tried (credential stuffing). Turn on bot protection for the sign-in page, require MFA or CAPTCHA after failures, and watch for successful sign-ins followed by address or order changes.",
                    "OWASP OAT-008 Credential stuffing · ATT&CK T1110.004", null, siteId, domain(siteId), null, null, null, null, nowUtc, nowUtc, logins,
                    new List<string> { $"{ips:N0} different addresses sent sign-in requests" }));

        return list.OrderByDescending(f => f.Rank).ThenByDescending(f => f.Count).Take(300).ToList();
    }

    /// <summary>"a=1&amp;email=x" → "a=?&amp;email=?" (values can hold personal data).</summary>
    public static string RedactQuery(string query) =>
        string.Join('&', WebSignatures.QueryPairs(query).Take(30).Select(p => p.Key + "=?"));

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}

/// <summary>Reads the stored website traffic for a period. Every query is MAXDOP 1 with a 60 s timeout; nothing here touches a client database.</summary>
public static class WebReport
{
    private const string Hw = """
        h.BucketUtc >= @from AND h.BucketUtc < @to
        AND (@sites = N'' OR h.SiteId IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@sites, N',')))
        AND (@sources = N'' OR h.Source IN (SELECT value FROM STRING_SPLIT(@sources, N',')))
        AND (@bots = 1 OR h.IsBot = 0)
        """;
    private const string Sums = """
        SUM(h.Requests) AS req, COUNT(DISTINCT CASE WHEN h.Ip <> N'' THEN h.Ip END) + SUM(h.Visitors) AS vis, SUM(h.Bytes) AS bytes,
        SUM(h.Errors4xx) AS e4, SUM(h.Errors5xx) AS e5, SUM(h.Blocked) AS blk, SUM(h.Posts) AS posts, SUM(h.Logins) AS logins, SUM(h.Checkouts) AS co,
        SUM(h.Attacks) AS att, SUM(CASE WHEN h.IsBot = 1 THEN h.Requests ELSE 0 END) AS botreq
        """;

    public static (DateTime From, DateTime To) Window(TrafficRange r, DateTime nowUtc)
    {
        var from = nowUtc - r.Span;
        from = new DateTime(from.Ticks - from.Ticks % TimeSpan.FromMinutes(Math.Min(r.StepMinutes, 60)).Ticks, DateTimeKind.Utc);
        return (from, nowUtc.AddMinutes(5));
    }

    private static int Step(TrafficRange r) => r.Key switch { "1h" => 5, "6h" => 15, "24h" => 30, "7d" => 180, _ => 720 };

    private static WebTotalsDto T(SqlDataReader r, int o) => new(L(r, o), L(r, o + 1), L(r, o + 2), L(r, o + 3), L(r, o + 4), L(r, o + 5), L(r, o + 6), L(r, o + 7), L(r, o + 8), L(r, o + 9), L(r, o + 10));
    private static long L(SqlDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
    private static string Sv(SqlDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);
    private static double? D(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);
    private static DateTime Dt(SqlDataReader r, int i) => DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);

    public static async Task<WebReportDto> ReadAsync(AppDbContext db, WebFilter f, WebOptions o, DateTime nowUtc, CancellationToken ct)
    {
        var (from, to) = Window(f.Range, nowUtc);
        var step = Step(f.Range);
        var sites = await db.WebSites.AsNoTracking().OrderBy(s => s.Client).ThenBy(s => s.Domain).ToListAsync(ct);
        var domains = sites.ToDictionary(s => s.Id, s => s.Domain);

        var sql = $"""
            SELECT h.SiteId, {Sums} FROM rpt.WebHits h WHERE {Hw} GROUP BY h.SiteId OPTION (MAXDOP 1);
            SELECT {Sums} FROM rpt.WebHits h WHERE {Hw} OPTION (MAXDOP 1);
            SELECT DATEADD(MINUTE, DATEDIFF(MINUTE, @from, h.BucketUtc) / @step * @step, @from) AS t, SUM(h.Requests),
                   COUNT(DISTINCT CASE WHEN h.Ip <> N'' THEN h.Ip END) + SUM(h.Visitors), SUM(h.Errors4xx + h.Errors5xx), SUM(h.Blocked), SUM(h.Attacks)
            FROM rpt.WebHits h WHERE {Hw} GROUP BY DATEADD(MINUTE, DATEDIFF(MINUTE, @from, h.BucketUtc) / @step * @step, @from) ORDER BY t OPTION (MAXDOP 1);
            SELECT TOP (800) h.PlaceKey, MAX(h.PlaceLabel), MAX(h.Country), MAX(h.City), AVG(h.Lat), AVG(h.Lon), h.SiteId, {Sums}
            FROM rpt.WebHits h WHERE {Hw} GROUP BY h.PlaceKey, h.SiteId ORDER BY SUM(h.Requests) DESC OPTION (MAXDOP 1);
            SELECT TOP (300) h.Ip, MAX(h.PlaceKey), MAX(h.PlaceLabel), MAX(h.Country), MAX(h.City), AVG(h.Lat), AVG(h.Lon), MAX(h.Agent), COUNT(DISTINCT h.Agent),
                   MAX(CAST(h.IsBot AS int)), COUNT(DISTINCT h.SiteId), MIN(h.SiteId), MIN(h.BucketUtc), MAX(h.BucketUtc), {Sums}
            FROM rpt.WebHits h WHERE {Hw} AND h.Ip <> N'' GROUP BY h.Ip
            ORDER BY CASE WHEN SUM(h.Attacks) + SUM(h.Blocked) + SUM(h.Logins) + SUM(h.Checkouts) > 0 THEN 0 ELSE 1 END, SUM(h.Requests) DESC OPTION (MAXDOP 1);
            SELECT TOP (300) v.SiteId, v.Path, SUM(v.Requests), COUNT(DISTINCT CASE WHEN v.Ip <> N'' THEN v.Ip END), SUM(v.Errors), SUM(v.Bytes), SUM(v.Attacks)
            FROM rpt.WebVisits v WHERE v.HourUtc >= @fromHour AND v.HourUtc < @to
              AND (@sites = N'' OR v.SiteId IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@sites, N',')))
              AND (@sources = N'' OR v.Source IN (SELECT value FROM STRING_SPLIT(@sources, N',')))
            GROUP BY v.SiteId, v.Path ORDER BY SUM(v.Requests) DESC OPTION (MAXDOP 1);
            SELECT TOP (60) h.Agent, MAX(CAST(h.IsBot AS int)), SUM(h.Requests), COUNT(DISTINCT CASE WHEN h.Ip <> N'' THEN h.Ip END) + SUM(h.Visitors)
            FROM rpt.WebHits h WHERE {Hw} GROUP BY h.Agent ORDER BY SUM(h.Requests) DESC OPTION (MAXDOP 1);
            SELECT h.Country, 0, SUM(h.Requests), COUNT(DISTINCT CASE WHEN h.Ip <> N'' THEN h.Ip END) + SUM(h.Visitors)
            FROM rpt.WebHits h WHERE {Hw} GROUP BY h.Country ORDER BY SUM(h.Requests) DESC OPTION (MAXDOP 1);
            SELECT h.Source, 0, SUM(h.Requests), COUNT(DISTINCT CASE WHEN h.Ip <> N'' THEN h.Ip END) + SUM(h.Visitors)
            FROM rpt.WebHits h WHERE {Hw} GROUP BY h.Source OPTION (MAXDOP 1);
            ;WITH b AS (SELECT h.Ip, h.SiteId, SUM(h.Requests) AS r FROM rpt.WebHits h WHERE {Hw} AND h.Ip <> N'' GROUP BY h.Ip, h.SiteId, h.BucketUtc),
                  pk AS (SELECT Ip, SiteId, MAX(r) AS peak FROM b GROUP BY Ip, SiteId),
                  s AS (SELECT h.Ip, h.SiteId, MAX(h.Country) AS iso, MAX(h.PlaceLabel) AS lbl, AVG(h.Lat) AS lat, AVG(h.Lon) AS lon, MAX(h.Agent) AS agent,
                               MAX(CAST(h.IsBot AS int)) AS bot, SUM(h.Requests) AS req, SUM(h.Errors4xx) AS e4, SUM(h.Posts) AS posts, SUM(h.Logins) AS logins,
                               SUM(h.Checkouts) AS co, SUM(h.Attacks) AS att, SUM(h.Blocked) AS blk, MIN(h.BucketUtc) AS f, MAX(h.BucketUtc) AS l
                        FROM rpt.WebHits h WHERE {Hw} AND h.Ip <> N'' GROUP BY h.Ip, h.SiteId)
            SELECT TOP (3000) s.Ip, s.SiteId, s.iso, s.lbl, s.lat, s.lon, s.agent, s.bot, s.req, s.e4, s.posts, s.logins, s.co, s.att, s.blk, pk.peak, s.f, s.l
            FROM s JOIN pk ON pk.Ip = s.Ip AND pk.SiteId = s.SiteId
            WHERE s.logins * 3 >= @logins OR s.co * 3 >= @checkouts OR s.att > 0 OR s.blk > 0 OR pk.peak * 2 >= @flood OR (s.req >= 100 AND s.e4 * 10 >= s.req * 6) OR (s.bot = 1 AND s.req >= 3000)
            ORDER BY s.att + s.logins + s.co DESC, s.req DESC OPTION (MAXDOP 1);
            SELECT h.SiteId, COUNT(DISTINCT h.Ip), SUM(h.Logins) FROM rpt.WebHits h WHERE {Hw} AND h.Logins > 0 AND h.Ip <> N'' GROUP BY h.SiteId OPTION (MAXDOP 1);
            SELECT TOP (2000) e.SiteId, e.Ip, MAX(e.Country), e.Kind, MAX(e.Severity), SUM(CAST(e.Count AS bigint)),
                   SUM(CASE WHEN e.Status BETWEEN 200 AND 299 THEN CAST(e.Count AS bigint) ELSE 0 END), MIN(e.Utc), MAX(e.LastUtc), MAX(e.Path), MAX(e.Query), MAX(e.Detail), MAX(e.Agent)
            FROM rpt.WebEvents e WHERE e.Utc >= @from AND e.Utc < @to
              AND (@sites = N'' OR e.SiteId IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@sites, N',')))
              AND (@sources = N'' OR e.Source IN (SELECT value FROM STRING_SPLIT(@sources, N',')))
            GROUP BY e.SiteId, e.Ip, e.Kind ORDER BY MAX(e.Severity) DESC, SUM(CAST(e.Count AS bigint)) DESC OPTION (MAXDOP 1);
            SELECT TOP (300) e.Utc, e.LastUtc, e.SiteId, e.Source, e.Ip, e.Country, e.Kind, e.Severity, e.Method, e.Host, e.Path, e.Query, e.Status, e.Agent, e.Detail, e.Count
            FROM rpt.WebEvents e WHERE e.Utc >= @from AND e.Utc < @to
              AND (@sites = N'' OR e.SiteId IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@sites, N',')))
              AND (@sources = N'' OR e.Source IN (SELECT value FROM STRING_SPLIT(@sources, N',')))
            ORDER BY e.Severity DESC, e.Utc DESC OPTION (MAXDOP 1);
            SELECT h.SiteId, h.Source, MAX(h.BucketUtc) FROM rpt.WebHits h WHERE h.BucketUtc >= @cover GROUP BY h.SiteId, h.Source OPTION (MAXDOP 1);
            """;

        await using var conn = new SqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@from", SqlDbType.DateTime2).Value = from;
        cmd.Parameters.Add("@fromHour", SqlDbType.DateTime2).Value = WebBatch.Floor(from, 60);
        cmd.Parameters.Add("@to", SqlDbType.DateTime2).Value = to;
        cmd.Parameters.Add("@cover", SqlDbType.DateTime2).Value = nowUtc.AddDays(-7);
        cmd.Parameters.Add("@step", SqlDbType.Int).Value = step;
        cmd.Parameters.Add("@sites", SqlDbType.NVarChar, 4000).Value = string.Join(',', f.Sites.Take(400));
        cmd.Parameters.Add("@sources", SqlDbType.NVarChar, 100).Value = string.Join(',', f.Sources);
        cmd.Parameters.Add("@bots", SqlDbType.Bit).Value = f.Bots;
        cmd.Parameters.Add("@logins", SqlDbType.Int).Value = Math.Max(1, o.LoginAttempts);
        cmd.Parameters.Add("@checkouts", SqlDbType.Int).Value = Math.Max(1, o.CheckoutAttempts);
        cmd.Parameters.Add("@flood", SqlDbType.Int).Value = Math.Max(1, o.FloodPer5Min);
        await using var r = await cmd.ExecuteReaderAsync(ct);

        var perSite = new Dictionary<int, WebTotalsDto>();
        while (await r.ReadAsync(ct)) perSite[r.GetInt32(0)] = T(r, 1);
        await r.NextResultAsync(ct);
        var totals = await r.ReadAsync(ct) ? T(r, 0) : new WebTotalsDto(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        await r.NextResultAsync(ct);
        var timeline = new List<WebPointDto>();
        while (await r.ReadAsync(ct)) timeline.Add(new WebPointDto(Dt(r, 0), L(r, 1), L(r, 2), L(r, 3), L(r, 4), L(r, 5)));
        await r.NextResultAsync(ct);
        var places = new List<WebPlaceDto>();
        while (await r.ReadAsync(ct)) places.Add(new WebPlaceDto(Sv(r, 0), Sv(r, 1), Sv(r, 2), Sv(r, 3), D(r, 4), D(r, 5), r.GetInt32(6), T(r, 7)));
        await r.NextResultAsync(ct);
        var visitors = new List<WebVisitorDto>();
        while (await r.ReadAsync(ct))
            visitors.Add(new WebVisitorDto(Sv(r, 0), Sv(r, 1), Sv(r, 2), Sv(r, 3), Sv(r, 4), D(r, 5), D(r, 6), Sv(r, 7), r.GetInt32(8), r.GetInt32(9) == 1, r.GetInt32(10), r.GetInt32(11), Dt(r, 12), Dt(r, 13), T(r, 14)));
        await r.NextResultAsync(ct);
        var pages = new List<WebPageDto>();
        while (await r.ReadAsync(ct)) pages.Add(new WebPageDto(r.GetInt32(0), Sv(r, 1), L(r, 2), L(r, 3), L(r, 4), L(r, 5), L(r, 6)));
        async Task<List<WebNamedDto>> Named()
        {
            await r.NextResultAsync(ct);
            var l = new List<WebNamedDto>();
            while (await r.ReadAsync(ct)) l.Add(new WebNamedDto(Sv(r, 0), L(r, 1) == 1, L(r, 2), L(r, 3)));
            return l;
        }
        var agents = await Named();
        var countries = await Named();
        var sources = await Named();
        await r.NextResultAsync(ct);
        var signals = new List<WebSignal>();
        while (await r.ReadAsync(ct))
            signals.Add(new WebSignal(Sv(r, 0), r.GetInt32(1), Sv(r, 2), Sv(r, 3), D(r, 4), D(r, 5), Sv(r, 6), r.GetInt32(7) == 1, L(r, 8), L(r, 9), L(r, 10), L(r, 11), L(r, 12), L(r, 13), L(r, 14), L(r, 15), Dt(r, 16), Dt(r, 17).AddMinutes(5)));
        await r.NextResultAsync(ct);
        var spread = new List<(int, int, long)>();
        while (await r.ReadAsync(ct)) spread.Add((r.GetInt32(0), r.GetInt32(1), L(r, 2)));
        await r.NextResultAsync(ct);
        var groups = new List<WebEventGroup>();
        while (await r.ReadAsync(ct))
            groups.Add(new WebEventGroup(r.IsDBNull(0) ? null : r.GetInt32(0), Sv(r, 1), Sv(r, 2), Sv(r, 3), r.GetInt32(4), L(r, 5), L(r, 6), Dt(r, 7), Dt(r, 8), Sv(r, 9), Sv(r, 10), Sv(r, 11), Sv(r, 12)));
        await r.NextResultAsync(ct);
        var events = new List<WebEventDto>();
        while (await r.ReadAsync(ct))
        {
            var q = Sv(r, 11);
            events.Add(new WebEventDto(Dt(r, 0), Dt(r, 1), r.IsDBNull(2) ? null : r.GetInt32(2), Sv(r, 3), Sv(r, 4), Sv(r, 5), Sv(r, 6), WebSignatures.SeverityName(r.GetInt32(7)),
                Sv(r, 8), Sv(r, 9), Sv(r, 10), f.Admin ? q : WebThreats.RedactQuery(q), r.GetInt32(12), Sv(r, 13), Sv(r, 14), r.GetInt32(15)));
        }
        await r.NextResultAsync(ct);
        var cover = new Dictionary<int, Dictionary<string, DateTime>>();
        while (await r.ReadAsync(ct))
        {
            var id = r.GetInt32(0);
            if (!cover.TryGetValue(id, out var d)) cover[id] = d = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            d[Sv(r, 1)] = Dt(r, 2);
        }

        var zero = new WebTotalsDto(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var siteDtos = sites.Select(s => new WebSiteDto(s.Id, s.Domain, s.Client, s.TargetId, s.DatabaseName, s.IsActive, s.Manual, s.Lat, s.Lon, s.PlaceLabel,
            DateTime.SpecifyKind(s.LastSeenUtc, DateTimeKind.Utc), perSite.GetValueOrDefault(s.Id, zero), cover.GetValueOrDefault(s.Id) ?? new Dictionary<string, DateTime>())).ToList();
        var findings = WebThreats.Detect(signals, groups, spread, id => id is { } i ? domains.GetValueOrDefault(i) : null, o, f.Admin, nowUtc);
        return new WebReportDto(from, nowUtc, f.Range.Key, step, totals, siteDtos, timeline, places, visitors, pages, agents, countries, sources, findings, events,
            totals.Req > 0 || groups.Count > 0);
    }

    public sealed record VisitorDto(string Ip, List<WebVisitorDto> Summary, List<VisitPageDto> Pages, List<WebEventDto> Events);
    public sealed record VisitPageDto(DateTime HourUtc, int SiteId, string Source, string Path, long Req, long Errors, long Bytes, long Attacks);

    /// <summary>One visitor's journey: the pages it opened per hour and its suspicious requests in the period.</summary>
    public static async Task<VisitorDto> VisitorAsync(AppDbContext db, string ip, WebFilter f, DateTime nowUtc, CancellationToken ct)
    {
        var (from, to) = Window(f.Range, nowUtc);
        var sql = """
            SELECT TOP (1000) v.HourUtc, v.SiteId, v.Source, v.Path, SUM(v.Requests), SUM(v.Errors), SUM(v.Bytes), SUM(v.Attacks)
            FROM rpt.WebVisits v WHERE v.Ip = @ip AND v.HourUtc >= @fromHour AND v.HourUtc < @to
              AND (@sites = N'' OR v.SiteId IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@sites, N',')))
            GROUP BY v.HourUtc, v.SiteId, v.Source, v.Path ORDER BY v.HourUtc DESC, SUM(v.Requests) DESC OPTION (MAXDOP 1);
            SELECT TOP (300) e.Utc, e.LastUtc, e.SiteId, e.Source, e.Ip, e.Country, e.Kind, e.Severity, e.Method, e.Host, e.Path, e.Query, e.Status, e.Agent, e.Detail, e.Count
            FROM rpt.WebEvents e WHERE e.Ip = @ip AND e.Utc >= @from AND e.Utc < @to ORDER BY e.Utc DESC OPTION (MAXDOP 1);
            """;
        await using var conn = new SqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@ip", SqlDbType.NVarChar, 64).Value = ip;
        cmd.Parameters.Add("@from", SqlDbType.DateTime2).Value = from;
        cmd.Parameters.Add("@fromHour", SqlDbType.DateTime2).Value = WebBatch.Floor(from, 60);
        cmd.Parameters.Add("@to", SqlDbType.DateTime2).Value = to;
        cmd.Parameters.Add("@sites", SqlDbType.NVarChar, 4000).Value = string.Join(',', f.Sites.Take(400));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var pages = new List<VisitPageDto>();
        while (await r.ReadAsync(ct)) pages.Add(new VisitPageDto(Dt(r, 0), r.GetInt32(1), Sv(r, 2), Sv(r, 3), L(r, 4), L(r, 5), L(r, 6), L(r, 7)));
        await r.NextResultAsync(ct);
        var events = new List<WebEventDto>();
        while (await r.ReadAsync(ct))
        {
            var q = Sv(r, 11);
            events.Add(new WebEventDto(Dt(r, 0), Dt(r, 1), r.IsDBNull(2) ? null : r.GetInt32(2), Sv(r, 3), Sv(r, 4), Sv(r, 5), Sv(r, 6), WebSignatures.SeverityName(r.GetInt32(7)),
                Sv(r, 8), Sv(r, 9), Sv(r, 10), f.Admin ? q : WebThreats.RedactQuery(q), r.GetInt32(12), Sv(r, 13), Sv(r, 14), r.GetInt32(15)));
        }
        return new VisitorDto(ip, new List<WebVisitorDto>(), pages, events);
    }
}
