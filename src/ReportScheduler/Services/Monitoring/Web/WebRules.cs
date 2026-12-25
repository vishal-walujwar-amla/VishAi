using System.Globalization;
using System.Text.RegularExpressions;
using ReportScheduler.Services.Monitoring.Traffic;

namespace ReportScheduler.Services.Monitoring.Web;

/// <summary>Settings of Website traffic (section "WebTraffic").</summary>
public sealed class WebOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>How often the webstore list is read again from the client databases.</summary>
    public int DiscoverHours { get; set; } = 6;
    /// <summary>How often each hit source is read.</summary>
    public int PollSeconds { get; set; } = 300;
    public int KeepDays { get; set; } = 30;
    public int EventKeepDays { get; set; } = 90;
    /// <summary>Largest log file accepted by the upload (MB, before unpacking).</summary>
    public int MaxUploadMb { get; set; } = 200;
    /// <summary>Most data read from one log blob per poll (MB).</summary>
    public int MaxBlobReadMb { get; set; } = 100;
    /// <summary>Tracking-script hits kept in memory between two writes; more are dropped (a flood never fills the server's memory).</summary>
    public int MaxPendingBeacons { get; set; } = 200_000;
    /// <summary>Requests of one address to one webstore in 5 minutes that count as a flood.</summary>
    public int FloodPer5Min { get; set; } = 1500;
    /// <summary>Sign-in POSTs of one address in the period that count as password guessing.</summary>
    public int LoginAttempts { get; set; } = 30;
    /// <summary>Checkout or payment POSTs of one address in the period that look like card testing.</summary>
    public int CheckoutAttempts { get; set; } = 15;
    /// <summary>
    /// The public https address of this app that webstore pages load the tracking script from (for example https://vishai.example.com).
    /// Empty: App:PublicBaseUrl, else the address the page was opened with.
    /// </summary>
    public string PublicBaseUrl { get; set; } = "";
    /// <summary>The API addresses. Only change them for a test server (https, or http to this machine).</summary>
    public string CloudflareApi { get; set; } = "https://api.cloudflare.com/client/v4";
    public string GoogleTokenUrl { get; set; } = "https://oauth2.googleapis.com/token";
    public string GoogleDataApi { get; set; } = "https://analyticsdata.googleapis.com/v1beta";
    public string GoogleAdminApi { get; set; } = "https://analyticsadmin.googleapis.com/v1beta";
}

/// <summary>Webstore addresses: the database naming rule, the client name and a clean host name. Pure.</summary>
public static class WebDomains
{
    /// <summary>The query that lists a client's webstore addresses (asked for by the owner, 2026-12-24).</summary>
    public const string DomainQuery = "SELECT TOP (500) DomainName FROM dbo.ZnodeDomain WHERE ApplicationType = N'WebStore' AND IsActive = 1 AND DomainName NOT LIKE N'%localhost%';";

    /// <summary>Production webstore databases of every client: wbst_&lt;client&gt;_pr.</summary>
    public const string DatabasesSql = "SELECT name FROM sys.databases WHERE name LIKE N'wbst[_]%[_]pr' AND state_desc = N'ONLINE' AND HAS_DBACCESS(name) = 1 ORDER BY name;";

    private static readonly Regex ProdDb = new(@"^wbst_(.+)_pr$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex HostName = new(@"^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$", RegexOptions.CultureInvariant);
    private static readonly IdnMapping Idn = new();

    public static bool IsProductionDatabase(string? name) => name is { Length: > 8 and <= 128 } && ProdDb.IsMatch(name);

    /// <summary>The client part of wbst_&lt;client&gt;_pr, or null.</summary>
    public static string? ClientOf(string? databaseName)
    {
        if (databaseName is null) return null;
        var m = ProdDb.Match(databaseName);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// "https://WWW.Shop.com:443/store/" → "www.shop.com". Null when it is not a usable public host name
    /// (an address, localhost, a name without a dot, characters a host cannot have).
    /// </summary>
    public static string? Normalize(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0 || s.Length > 600) return null;
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        var cut = s.IndexOfAny(new[] { '/', '?', '#', '\\' });
        if (cut >= 0) s = s[..cut];
        var at = s.LastIndexOf('@');
        if (at >= 0) s = s[(at + 1)..];
        if (s.StartsWith('[')) return null;   // an IPv6 address
        var colon = s.LastIndexOf(':');
        if (colon >= 0) s = s[..colon];
        s = s.Trim().TrimEnd('.').ToLowerInvariant();
        if (s.StartsWith("*.", StringComparison.Ordinal)) s = s[2..];
        if (s.Length == 0) return null;
        try { if (s.Any(c => c > 127)) s = Idn.GetAscii(s); } catch (ArgumentException) { return null; }
        if (!HostName.IsMatch(s)) return null;
        if (s == "localhost" || s.EndsWith(".localhost", StringComparison.Ordinal) || s.EndsWith(".local", StringComparison.Ordinal)) return null;
        return s;
    }

    /// <summary>"www.shop.com" and "shop.com" are the same webstore.</summary>
    public static string Bare(string host) => host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;

    /// <summary>The name part people recognise: "www.my-shop.co.uk" → "my-shop".</summary>
    public static string Core(string host)
    {
        var labels = Bare(host).Split('.');
        if (labels.Length <= 1) return labels[0];
        // two-part endings such as co.uk, com.au
        var n = labels.Length >= 3 && labels[^2].Length <= 3 && labels[^1].Length == 2 ? 2 : 1;
        return labels[labels.Length - n - 1];
    }

    public static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 3) return 99;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>A new random public id for the tracking script (16 hex characters).</summary>
    public static string NewBeaconKey() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
}

/// <summary>The registered webstores, for matching a request's host, a referrer or a redirect target. Immutable.</summary>
public sealed class WebSiteIndex
{
    private readonly Dictionary<string, int> _byHost = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);
    private readonly List<(int Id, string Domain, string Core)> _sites = new();

    public WebSiteIndex(IEnumerable<(int Id, string Domain, string BeaconKey)> sites)
    {
        foreach (var (id, domain, key) in sites)
        {
            var bare = WebDomains.Bare(domain);
            _byHost.TryAdd(domain, id);
            _byHost.TryAdd(bare, id);
            _byHost.TryAdd("www." + bare, id);
            if (!string.IsNullOrEmpty(key)) _byKey.TryAdd(key, id);
            _sites.Add((id, domain, WebDomains.Core(domain)));
        }
    }

    public static WebSiteIndex Empty { get; } = new(Array.Empty<(int, string, string)>());
    public int Count => _sites.Count;
    public IEnumerable<int> Ids => _sites.Select(s => s.Id);
    public string? DomainOf(int id) => _sites.FirstOrDefault(s => s.Id == id).Domain;

    /// <summary>The webstore a host name belongs to (www and the bare name are the same), or null.</summary>
    public int? Match(string? host)
    {
        var h = WebDomains.Normalize(host);
        return h is not null && _byHost.TryGetValue(h, out var id) ? id : null;
    }

    public int? ByBeaconKey(string? key) => key is { Length: > 0 and <= 32 } && _byKey.TryGetValue(key, out var id) ? id : null;

    /// <summary>True when the host is one of ours or a subdomain of one of ours (a CDN or image host of the client).</summary>
    public bool IsOwn(string host)
    {
        if (_byHost.ContainsKey(host)) return true;
        foreach (var (_, d, _) in _sites)
            if (host.EndsWith("." + WebDomains.Bare(d), StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// The webstore a foreign host imitates: it carries the store's name (my-shop-login.com) or is one or two letters away from it
    /// (my-sh0p.com). Null when the host is ours or looks like nothing of ours.
    /// </summary>
    public (int Id, string Domain)? LookalikeOf(string? host)
    {
        var h = WebDomains.Normalize(host);
        if (h is null || IsOwn(h)) return null;
        var core = WebDomains.Core(h);
        foreach (var (id, d, c) in _sites)
        {
            if (c.Length < 4) continue;
            if (core != c && (core.Contains(c, StringComparison.Ordinal) || c.Length >= 6 && WebDomains.Distance(core, c) <= 2)) return (id, d);
            if (core == c && WebDomains.Bare(h) != WebDomains.Bare(d)) return (id, d);   // same name under another ending (shop.net for shop.com)
        }
        return null;
    }
}

/// <summary>What a user agent is: a browser, a known search or monitoring bot, a script or an attack tool. Pure.</summary>
public static class WebAgents
{
    public enum Kind { Browser, GoodBot, Bot, Tool, Scanner, AttackTool }

    private static readonly (string Needle, string Name)[] GoodBots =
    {
        ("googlebot", "Googlebot"), ("adsbot-google", "Google Ads bot"), ("mediapartners-google", "Google AdSense"), ("google-inspectiontool", "Google inspection"),
        ("storebot-google", "Google Store bot"), ("bingbot", "Bingbot"), ("adidxbot", "Bing Ads bot"), ("applebot", "Applebot"), ("duckduckbot", "DuckDuckBot"),
        ("yandexbot", "YandexBot"), ("baiduspider", "Baiduspider"), ("slurp", "Yahoo Slurp"), ("facebookexternalhit", "Facebook preview"),
        ("twitterbot", "Twitterbot"), ("linkedinbot", "LinkedInBot"), ("pinterestbot", "Pinterestbot"), ("ahrefsbot", "AhrefsBot"), ("semrushbot", "SemrushBot"),
        ("mj12bot", "MJ12bot"), ("dotbot", "DotBot"), ("petalbot", "PetalBot"), ("gptbot", "GPTBot"), ("chatgpt-user", "ChatGPT"), ("oai-searchbot", "OpenAI search"),
        ("claudebot", "ClaudeBot"), ("claude-web", "Claude"), ("perplexitybot", "PerplexityBot"), ("bytespider", "Bytespider"), ("amazonbot", "Amazonbot"),
        ("uptimerobot", "UptimeRobot"), ("pingdom", "Pingdom"), ("site24x7", "Site24x7"), ("statuscake", "StatusCake"), ("datadog", "Datadog"), ("newrelic", "New Relic"),
        ("alwaysonline", "Cloudflare Always Online"), ("cloudflare-healthchecks", "Cloudflare health check"), ("alwayson", "Azure Always On"), ("readyforrequest", "IIS warm-up"),
    };
    private static readonly (string Needle, string Name)[] AttackTools =
    {
        ("sqlmap", "sqlmap"), ("nikto", "Nikto"), ("nmap", "Nmap"), ("masscan", "masscan"), ("nuclei", "Nuclei"), ("wpscan", "WPScan"), ("acunetix", "Acunetix"),
        ("netsparker", "Netsparker"), ("nessus", "Nessus"), ("openvas", "OpenVAS"), ("dirbuster", "DirBuster"), ("gobuster", "Gobuster"), ("feroxbuster", "feroxbuster"),
        ("ffuf", "ffuf"), ("wfuzz", "Wfuzz"), ("burpsuite", "Burp Suite"), ("burp collaborator", "Burp Suite"), ("havij", "Havij"), ("arachni", "Arachni"), ("w3af", "w3af"),
        ("jaeles", "Jaeles"), ("commix", "commix"), ("hydra", "Hydra"), ("metasploit", "Metasploit"), ("zmeu", "ZmEu"), ("morfeus", "Morfeus"), ("whatweb", "WhatWeb"),
        ("xray", "xray"), ("zgrab", "ZGrab"), ("dirb/", "dirb"), ("owasp zap", "OWASP ZAP"), ("zaproxy", "OWASP ZAP"),
    };
    private static readonly (string Needle, string Name)[] SurveyScanners =
    {
        ("censysinspect", "Censys"), ("shodan", "Shodan"), ("expanse", "Palo Alto Expanse"), ("internet-measurement", "Internet measurement"), ("l9explore", "LeakIX"),
        ("leakix", "LeakIX"), ("netcraft", "Netcraft"), ("qualys", "Qualys"), ("tenable", "Tenable"), ("project25499", "Project 25499"), ("odin", "ODIN scanner"),
    };
    private static readonly (string Needle, string Name)[] Tools =
    {
        ("python-requests", "python-requests"), ("python-urllib", "Python urllib"), ("aiohttp", "Python aiohttp"), ("httpx", "Python httpx"), ("scrapy", "Scrapy"),
        ("go-http-client", "Go HTTP client"), ("okhttp", "OkHttp"), ("java/", "Java"), ("apache-httpclient", "Apache HttpClient"), ("libwww-perl", "Perl LWP"),
        ("curl/", "curl"), ("wget", "Wget"), ("postmanruntime", "Postman"), ("insomnia", "Insomnia"), ("axios", "axios"), ("node-fetch", "node-fetch"), ("undici", "Node.js"),
        ("headlesschrome", "Headless Chrome"), ("phantomjs", "PhantomJS"), ("selenium", "Selenium"), ("puppeteer", "Puppeteer"), ("playwright", "Playwright"),
        ("powershell", "PowerShell"), ("winhttp", "WinHTTP"), ("ruby", "Ruby"), ("php/", "PHP"), ("guzzlehttp", "Guzzle"),
    };

    /// <summary>Family name, kind and whether it is automated.</summary>
    public static (string Family, Kind Kind, bool IsBot) Classify(string? userAgent)
    {
        var ua = (userAgent ?? "").Trim();
        if (ua.Length == 0 || ua == "-") return ("(no browser name)", Kind.Tool, true);
        var u = ua.ToLowerInvariant();
        foreach (var (n, name) in AttackTools) if (u.Contains(n, StringComparison.Ordinal)) return (name, Kind.AttackTool, true);
        foreach (var (n, name) in SurveyScanners) if (u.Contains(n, StringComparison.Ordinal)) return (name, Kind.Scanner, true);
        foreach (var (n, name) in GoodBots) if (u.Contains(n, StringComparison.Ordinal)) return (name, Kind.GoodBot, true);
        foreach (var (n, name) in Tools) if (u.Contains(n, StringComparison.Ordinal)) return (name, Kind.Tool, true);
        if (u.Contains("bot", StringComparison.Ordinal) || u.Contains("spider", StringComparison.Ordinal) || u.Contains("crawl", StringComparison.Ordinal))
            return ("Other bot", Kind.Bot, true);
        var mobile = u.Contains("mobi", StringComparison.Ordinal) || u.Contains("android", StringComparison.Ordinal) || u.Contains("iphone", StringComparison.Ordinal);
        string family =
            u.Contains("edg/", StringComparison.Ordinal) || u.Contains("edga/", StringComparison.Ordinal) || u.Contains("edgios/", StringComparison.Ordinal) ? "Edge" :
            u.Contains("opr/", StringComparison.Ordinal) || u.Contains("opera", StringComparison.Ordinal) ? "Opera" :
            u.Contains("samsungbrowser", StringComparison.Ordinal) ? "Samsung Internet" :
            u.Contains("firefox/", StringComparison.Ordinal) || u.Contains("fxios/", StringComparison.Ordinal) ? "Firefox" :
            u.Contains("crios/", StringComparison.Ordinal) || u.Contains("chrome/", StringComparison.Ordinal) ? "Chrome" :
            u.Contains("safari/", StringComparison.Ordinal) && u.Contains("version/", StringComparison.Ordinal) ? "Safari" :
            u.Contains("msie", StringComparison.Ordinal) || u.Contains("trident/", StringComparison.Ordinal) ? "Internet Explorer" :
            u.StartsWith("mozilla/", StringComparison.Ordinal) ? "Other browser" : "Other";
        if (family == "Other") return ("Other", Kind.Tool, true);
        return (mobile ? family + " (mobile)" : family, Kind.Browser, false);
    }
}

/// <summary>One suspicious sign in a request.</summary>
public sealed record WebSign(string Kind, int Severity, string Detail);

/// <summary>
/// Attack, probe and phishing signatures of one request (path, query, user agent, referrer). Pure and unit-tested; every pattern is
/// non-backtracking, so a hostile URL cannot make it slow. Ordinary shop URLs (product names with "select", "union jack", "drop-down")
/// must never match: the patterns need SQL, script or shell syntax around the word.
/// </summary>
public static class WebSignatures
{
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static Regex R(string p) => new(p, O, TimeSpan.FromMilliseconds(200));

    private static readonly (Regex Re, string Kind, int Sev, string Detail)[] Payloads =
    {
        (R(@"union[\s/*+(]+(all[\s/*+(]+)?select[\s/*+(]"), "sqli", 3, "SQL injection: UNION SELECT"),
        (R(@"'[\s+)]*(or|and)[\s+(]+'?[0-9a-z_]{1,10}'?[\s+]*(=|>|<|like\b)"), "sqli", 3, "SQL injection: quote followed by a condition (' OR '1'='1)"),
        (R(@"\b(or|and)[\s+]+1[\s+]*=[\s+]*1\b"), "sqli", 3, "SQL injection: always-true condition (OR 1=1)"),
        (R(@"waitfor[\s+]+delay|pg_sleep[\s+]*\(|\bsleep[\s+]*\([\s+]*[0-9]|benchmark[\s+]*\(|dbms_pipe\.receive_message"), "sqli", 3, "SQL injection: time delay probe"),
        (R(@"xp_cmdshell|sp_oacreate|sp_executesql|information_schema\.|\bsysobjects\b|\bsys\.objects\b|@@version|extractvalue[\s+]*\(|updatexml[\s+]*\(|load_file[\s+]*\(|into[\s+]+(out|dump)file"), "sqli", 3, "SQL injection: database internals"),
        (R(@";[\s+]*(drop|exec|execute|declare|shutdown|truncate|insert[\s+]+into|delete[\s+]+from|update[\s+]+[a-z_\[]+[\s+]+set)[\s+(]"), "sqli", 3, "SQL injection: second statement"),
        (R(@"'[\s+)]*(--|#|/\*)|cast[\s+]*\([^)]{0,60}[\s+]as[\s+]+n?(var)?char|convert[\s+]*\([\s+]*int[\s+]*,"), "sqli", 2, "SQL injection: comment or type-conversion probe"),
        (R(@"<[\s/]*script|javascript[\s]*:|vbscript[\s]*:|\bon(error|load|mouseover|focus|click|animationstart|toggle|pageshow)[\s+]*=|srcdoc[\s+]*="), "xss", 3, "Cross-site scripting: script in the address"),
        (R(@"<[\s]*(svg|img|iframe|body|details|object|embed|math|video|audio|marquee)[\s/+>]|document\.(cookie|domain|location)|\b(alert|prompt|confirm)[\s+]*\(|string\.fromcharcode|expression[\s+]*\("), "xss", 2, "Cross-site scripting: HTML or script fragment"),
        (R(@"\.\.[/\\]|/etc/(passwd|shadow|hosts|group)\b|[a-z]:[/\\]windows[/\\]|\bwin\.ini\b|\bboot\.ini\b|/proc/self/|\x00"), "traversal", 3, "Path traversal: reaching files outside the site"),
        (R(@"(file|php|expect|zip|phar|data|glob|gopher|dict)://"), "traversal", 2, "File or wrapper address in a parameter"),
        (R(@"\$\{[\s]*(jndi|env|sys|lower|upper|date)[\s]*:"), "rce", 4, "Log4Shell / expression injection (${jndi:...})"),
        (R(@"[;|`][\s+]*(cat|id|whoami|uname|wget|curl|nc|ncat|bash|sh|ping|nslookup|powershell)\b[\s+;|&]|\$\([\s+]*(id|whoami|uname|cat|curl|wget)\b|\bcmd(\.exe)?[\s+]*/c\b|/bin/(ba)?sh\b"), "rce", 4, "Command injection: shell command in the address"),
        (R(@"base64_decode[\s+]*\(|\beval[\s+]*\(|\bsystem[\s+]*\(|phpinfo[\s+]*\(|__proto__|constructor\.prototype|\{\{[\s+]*[0-9]+[\s+]*\*[\s+]*[0-9]+[\s+]*\}\}|<%=|<!entity|<!doctype[\s+]+[a-z]+[\s+]+\["), "rce", 3, "Code or template injection"),
        (R(@"169\.254\.169\.254|metadata\.google\.internal|/latest/meta-data|/metadata/instance"), "rce", 3, "Server-side request forgery: cloud metadata address"),
    };

    private static readonly string[] ProbeContains =
    {
        "/.env", "/.git", "/.svn/", "/.hg/", "/.aws/", "/.ssh/", "/.docker", "/.vscode/", "/.idea/", "/.ds_store", "/.htaccess", "/.htpasswd",
        "/wp-admin", "/wp-login", "/wp-content", "/wp-includes", "/xmlrpc.php", "/phpmyadmin", "/pma/", "/myadmin", "/adminer", "/vendor/phpunit",
        "/cgi-bin/", "/actuator", "/server-status", "/server-info", "/jmx-console", "/manager/html", "/solr/admin", "/boaform", "/hnap1", "/telescope",
        "/_ignition", "/config.json", "/appsettings", "/web.config", "/global.asa", "/elmah.axd", "/trace.axd", "/db.sql", "/dump.sql", "/database.sql",
        "/backup.sql", "/backup.zip", "/backup.tar", "/id_rsa", "/etc/passwd", "/.bash_history", "/sftp-config.json", "/credentials", "/docker-compose",
    };
    private static readonly string[] ProbeEnds = { ".php", ".jsp", ".cgi", ".pl", ".bak", ".old", ".swp", ".sql", ".env", ".ini", ".mdb", ".git" };

    private static readonly string[] LoginParts = { "/login", "/signin", "/sign-in", "/logon", "/connect/token", "/oauth/token", "/auth/token", "/api/token", "/authenticate" };
    private static readonly string[] CheckoutParts = { "/checkout", "/payment", "/placeorder", "/place-order", "/submitorder", "/submit-order", "/order/submit", "/braintree", "/stripe", "/cybersource", "/authorizenet", "/giftcard", "/gift-card", "/paypal" };
    private static readonly string[] RedirectKeys = { "returnurl", "return_url", "returnto", "return_to", "redirect", "redirecturl", "redirect_url", "redirect_uri", "url", "next", "continue", "goto", "dest", "destination", "target", "return", "forward", "out", "link", "to" };

    public static bool IsLogin(string method, string path) => string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && Contains(path, LoginParts);
    public static bool IsCheckout(string method, string path) => string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) && Contains(path, CheckoutParts);

    private static bool Contains(string path, string[] parts)
    {
        var p = path.ToLowerInvariant();
        foreach (var x in parts) if (p.Contains(x, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Percent-decoded twice (attackers encode twice), '+' as a space, at most 4000 characters.</summary>
    public static string Decode(string? s)
    {
        var t = s ?? "";
        if (t.Length > 4000) t = t[..4000];
        for (var i = 0; i < 2 && t.Contains('%'); i++)
        {
            try { t = Uri.UnescapeDataString(t); } catch (UriFormatException) { break; }
        }
        return t.Replace('+', ' ');
    }

    /// <summary>Every sign in one request; empty for an ordinary one.</summary>
    public static List<WebSign> Check(string? path, string? query, string? userAgent, string? referrer, WebSiteIndex sites)
    {
        var signs = new List<WebSign>();
        var p = path ?? "";
        var q = query ?? "";
        var text = Decode(p) + (q.Length > 0 ? "?" + Decode(q) : "");
        foreach (var (re, kind, sev, detail) in Payloads)
        {
            if (signs.Any(s => s.Kind == kind)) continue;
            try { if (re.IsMatch(text)) signs.Add(new WebSign(kind, sev, detail)); }
            catch (RegexMatchTimeoutException) { signs.Add(new WebSign(kind, 2, "Address too complex to check (possible evasion)")); }
        }
        var lp = Decode(p).ToLowerInvariant();
        if (Contains(lp, ProbeContains) || ProbeEnds.Any(e => lp.EndsWith(e, StringComparison.Ordinal)))
            signs.Add(new WebSign("probe", 2, "Looking for a file or admin page a Znode webstore does not have"));
        var (family, kind2, _) = WebAgents.Classify(userAgent);
        if (kind2 == WebAgents.Kind.AttackTool) signs.Add(new WebSign("scanner", 3, "Attack tool: " + family));

        // Phishing signs: a link on our store that sends shoppers elsewhere, or arrivals from a site imitating ours.
        if (q.Length > 0)
            foreach (var (key, value) in QueryPairs(q))
            {
                if (!RedirectKeys.Contains(key)) continue;
                var v = Decode(value).Trim();
                if (!(v.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || v.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || v.StartsWith("//", StringComparison.Ordinal) || v.StartsWith("\\\\", StringComparison.Ordinal) || v.StartsWith("/\\", StringComparison.Ordinal))) continue;
                var host = WebDomains.Normalize(v.TrimStart('/', '\\'));
                if (host is null || sites.IsOwn(host)) continue;
                var look = sites.LookalikeOf(host);
                signs.Add(new WebSign("redirect", look is null ? 2 : 3, look is null ? $"Open redirect attempt: {key} sends shoppers to {host}" : $"Open redirect to {host}, which imitates {look.Value.Domain}"));
                break;
            }
        if (!string.IsNullOrWhiteSpace(referrer) && WebDomains.Normalize(referrer) is { } rh && sites.LookalikeOf(rh) is { } la)
            signs.Add(new WebSign("lookalike", 3, $"Visitor came from {rh}, which imitates {la.Domain} (possible phishing site)"));
        return signs;
    }

    /// <summary>Query keys (lower case) and raw values.</summary>
    public static IEnumerable<(string Key, string Value)> QueryPairs(string query)
    {
        var q = query.StartsWith('?') ? query[1..] : query;
        var n = 0;
        foreach (var part in q.Split('&'))
        {
            if (++n > 100) yield break;
            var eq = part.IndexOf('=');
            var key = (eq < 0 ? part : part[..eq]);
            string k;
            try { k = Uri.UnescapeDataString(key).Trim().ToLowerInvariant(); } catch (UriFormatException) { k = key.ToLowerInvariant(); }
            yield return (k, eq < 0 ? "" : part[(eq + 1)..]);
        }
    }

    /// <summary>A path as stored: no query or fragment, at most 400 characters, never empty.</summary>
    public static string CleanPath(string? path)
    {
        var p = path ?? "";
        var cut = p.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) p = p[..cut];
        p = p.Trim();
        if (p.Length == 0) p = "/";
        if (p[0] != '/') p = "/" + p;
        if (p.Length > 400) p = p[..400];
        return new string(p.Select(c => char.IsControl(c) ? '?' : c).ToArray());
    }

    /// <summary>Severity words for the page.</summary>
    public static string SeverityName(int s) => s switch { >= 4 => "critical", 3 => "high", 2 => "medium", _ => "low" };
}

/// <summary>Picks the visitor's address: the first public one of X-Forwarded-For when a log has it, else the logged client address.</summary>
public static class WebAddresses
{
    public static string Pick(string? clientIp, string? forwardedFor)
    {
        if (!string.IsNullOrWhiteSpace(forwardedFor))
            foreach (var part in forwardedFor.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var a = Clean(part);
                if (a.Length > 0 && IpMath.TryParse(a, out var v) && !IpMath.IsPrivate(v) && !IpMath.IsLoopback(v)) return a;
            }
        return Clean(clientIp);
    }

    /// <summary>An address without port or brackets, or "" when it is not one.</summary>
    public static string Clean(string? addr)
    {
        var a = (addr ?? "").Trim().Trim('"');
        if (a.Length == 0 || a == "-" || a.Length > 64) return "";
        if (a.StartsWith('[')) { var e = a.IndexOf(']'); a = e > 0 ? a[1..e] : a; }
        else if (a.Count(c => c == ':') == 1) a = a[..a.IndexOf(':')];   // IPv4 with a port
        // IPAddress.TryParse also takes "123" (0.0.0.123): a real address always has dots or colons
        return (a.Contains('.') || a.Contains(':')) && IpMath.TryParse(a, out _) ? a : "";
    }
}
