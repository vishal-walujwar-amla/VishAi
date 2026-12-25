using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Guardrails;
using ReportScheduler.Services.Monitoring.Traffic;
using ReportScheduler.Services.Monitoring.Web;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Website traffic (Services/Monitoring/Web): pure rules, parsers, batch aggregation, findings and the beacon.</summary>
public sealed class WebTrafficTests
{
    private static WebSiteIndex Sites() => new(new[] { (1, "www.acme-shop.com", "aaaa1111bbbb2222"), (2, "store.globex.com", "cccc3333dddd4444") });
    private static GeoPlace Geo(string ip) => ip.StartsWith("203.0.113.", StringComparison.Ordinal)
        ? new GeoPlace(PlaceKind.Geo, "city:NL:NH:Amsterdam", "Amsterdam, NL", "NL", "Amsterdam", 52.37, 4.9)
        : new GeoPlace(PlaceKind.Geo, "cc:US", "United States", "US", null, null, null);

    [Theory]
    [InlineData("wbst_acme_pr", true)]
    [InlineData("WBST_Acme_Shop_PR", true)]
    [InlineData("wbst_acme_qa", false)]
    [InlineData("wbst_acme_pr_old", false)]
    [InlineData("znode_acme_pr", false)]
    [InlineData(null, false)]
    public void Only_production_webstore_databases_are_read(string? name, bool expected) => Assert.Equal(expected, WebDomains.IsProductionDatabase(name));

    [Fact]
    public void Client_name_comes_from_the_database_name() => Assert.Equal("acme_shop", WebDomains.ClientOf("wbst_acme_shop_pr"));

    [Theory]
    [InlineData("https://WWW.Acme-Shop.com:443/path?x=1", "www.acme-shop.com")]
    [InlineData("acme-shop.com/", "acme-shop.com")]
    [InlineData("localhost", null)]
    [InlineData("shop.local", null)]
    [InlineData("bad host.com", null)]
    [InlineData("", null)]
    [InlineData("<script>.com", null)]
    public void Domains_are_normalised(string raw, string? expected) => Assert.Equal(expected, WebDomains.Normalize(raw));

    [Fact]
    public void Domain_query_reads_only_active_webstore_domains()
    {
        Assert.Contains("ApplicationType = N'WebStore'", WebDomains.DomainQuery);
        Assert.Contains("IsActive = 1", WebDomains.DomainQuery);
        Assert.Contains("NOT LIKE N'%localhost%'", WebDomains.DomainQuery);
        Assert.StartsWith("SELECT", WebDomains.DomainQuery.TrimStart());
    }

    [Fact]
    public void Site_index_matches_www_and_bare_names_and_spots_lookalikes()
    {
        var s = Sites();
        Assert.Equal(1, s.Match("acme-shop.com"));
        Assert.Equal(1, s.Match("www.acme-shop.com"));
        Assert.Null(s.Match("evil.com"));
        Assert.Equal(2, s.ByBeaconKey("cccc3333dddd4444"));
        Assert.NotNull(s.LookalikeOf("acme-sh0p.com"));
        Assert.Null(s.LookalikeOf("contoso.com"));
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36", WebAgents.Kind.Browser, false)]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)", WebAgents.Kind.GoodBot, true)]
    [InlineData("sqlmap/1.7.2#stable (https://sqlmap.org)", WebAgents.Kind.AttackTool, true)]
    [InlineData("python-requests/2.31", WebAgents.Kind.Tool, true)]
    public void User_agents_are_classified(string ua, WebAgents.Kind kind, bool bot)
    {
        var c = WebAgents.Classify(ua);
        Assert.Equal(kind, c.Kind); Assert.Equal(bot, c.IsBot);
    }

    [Theory]
    [InlineData("/product/1", "id=1' OR '1'='1", "sqli")]
    [InlineData("/search", "q=%3Cscript%3Ealert(1)%3C%2Fscript%3E", "xss")]
    [InlineData("/download", "file=../../../../etc/passwd", "traversal")]
    [InlineData("/.env", "", "probe")]
    [InlineData("/wp-login.php", "", "probe")]
    public void Attack_requests_are_recognised(string path, string query, string kind) =>
        Assert.Contains(WebSignatures.Check(path, query, "Mozilla/5.0", "", Sites()), s => s.Kind == kind);

    [Theory]
    [InlineData("/select-a-store", "")]
    [InlineData("/category/union-jack-flags", "")]
    [InlineData("/drop-down-menus", "sort=name")]
    [InlineData("/product/delete-me-not", "color=red&size=10")]
    [InlineData("/search", "q=rock+and+roll+t-shirt")]
    [InlineData("/checkout/payment", "")]
    public void Ordinary_shop_urls_are_not_attacks(string path, string query) =>
        Assert.DoesNotContain(WebSignatures.Check(path, query, "Mozilla/5.0 (Windows NT 10.0) Chrome/126.0", "https://www.google.com/", Sites()), s => s.Severity >= 2);

    [Fact]
    public void Open_redirect_and_lookalike_referrer_are_flagged()
    {
        var s = WebSignatures.Check("/login", "returnUrl=https%3A%2F%2Fevil.example%2F", "Mozilla/5.0", "https://acme-sh0p.com/cart", Sites());
        Assert.Contains(s, x => x.Kind == "redirect");
        Assert.Contains(s, x => x.Kind == "lookalike");
    }

    [Theory]
    [InlineData("203.0.113.5", null, "203.0.113.5")]
    [InlineData("10.0.0.4", "198.51.100.7, 10.0.0.4", "198.51.100.7")]
    [InlineData("123", null, "")]
    [InlineData("::1", null, "::1")]
    public void Visitor_address_is_picked(string client, string? xff, string expected) => Assert.Equal(expected, WebAddresses.Pick(client, xff));

    [Fact]
    public void W3c_iis_lines_are_parsed()
    {
        var p = new WebLogParser();
        Assert.Null(p.Parse("#Software: Microsoft Internet Information Services 10.0"));
        Assert.Null(p.Parse("#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) cs-host sc-status sc-substatus sc-win32-status sc-bytes time-taken"));
        var r = p.Parse("2026-12-24 10:15:00 10.0.0.1 GET /product/42 color=red 443 - 203.0.113.9 Mozilla/5.0+(Windows+NT+10.0) https://www.google.com/ www.acme-shop.com 200 0 0 5120 31");
        Assert.NotNull(r);
        Assert.Equal(new DateTime(2026, 12, 24, 10, 15, 0, DateTimeKind.Utc), r!.Utc);
        Assert.Equal("203.0.113.9", r.Ip); Assert.Equal("/product/42", r.Path); Assert.Equal("color=red", r.Query);
        Assert.Equal(200, r.Status); Assert.Equal(5120, r.Bytes); Assert.Equal("www.acme-shop.com", r.Host);
        Assert.Equal("Mozilla/5.0 (Windows NT 10.0)", r.UserAgent);
        Assert.NotNull(p.FieldsLine);
    }

    [Fact]
    public void Front_door_json_and_combined_lines_are_parsed()
    {
        var p = new WebLogParser();
        var fd = p.Parse("{\"time\":\"2026-12-24T10:00:00Z\",\"properties\":{\"clientIp\":\"198.51.100.4\",\"httpMethod\":\"POST\",\"requestUri\":\"https://store.globex.com/account/login?x=1\",\"httpStatusCode\":\"401\",\"responseBytes\":\"300\",\"userAgent\":\"curl/8.0\",\"hostName\":\"store.globex.com\"}}");
        Assert.NotNull(fd);
        Assert.Equal("POST", fd!.Method); Assert.Equal("/account/login", fd.Path); Assert.Equal(401, fd.Status); Assert.Equal("store.globex.com", fd.Host);
        var cl = p.Parse("203.0.113.9 - - [24/Dec/2026:10:00:00 +0000] \"GET /cart HTTP/1.1\" 200 1234 \"-\" \"Mozilla/5.0\"");
        Assert.NotNull(cl);
        Assert.Equal("/cart", cl!.Path); Assert.Equal(1234, cl.Bytes);
        Assert.Null(p.Parse("garbage that is no log line at all"));
        Assert.Null(p.Parse(new string('x', WebLogParser.MaxLine + 1)));
    }

    [Fact]
    public void Parser_is_fast_on_hostile_lines()
    {
        var p = new WebLogParser();
        var evil = "1.1.1.1 - - [" + new string('[', 15000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) p.Parse(evil);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Batch_aggregates_hits_visits_and_events()
    {
        var b = new WebBatch(Sites(), Geo);
        var t = new DateTime(2026, 12, 24, 10, 1, 0, DateTimeKind.Utc);
        for (var i = 0; i < 3; i++) b.Add(new WebRequest(t.AddSeconds(i), "logs", "www.acme-shop.com", "203.0.113.9", "GET", "/p/" + i, "", 200, 100, "Mozilla/5.0 Chrome/126.0", ""), null);
        b.Add(new WebRequest(t, "logs", "www.acme-shop.com", "198.51.100.1", "GET", "/item", "id=1' OR '1'='1", 500, 50, "sqlmap/1.7", ""), null);
        b.Add(new WebRequest(t, "logs", "unknown-host.com", "198.51.100.1", "GET", "/", "", 200, 1, "Mozilla/5.0", ""), null);
        b.Add(new WebRequest(t, "logs", "acme-sh0p.com", "198.51.100.2", "GET", "/", "", 200, 1, "Mozilla/5.0", ""), null);

        Assert.Equal(6, b.Read); Assert.Equal(2, b.Skipped);
        var hit = Assert.Single(b.Hits, h => h.Ip == "203.0.113.9");
        Assert.Equal(3, hit.Requests); Assert.Equal(300, hit.Bytes); Assert.Equal(new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc), hit.BucketUtc);
        Assert.Equal("NL", hit.Country);
        var bad = Assert.Single(b.Hits, h => h.Ip == "198.51.100.1");
        Assert.Equal(1, bad.Attacks); Assert.Equal(1, bad.Errors5xx); Assert.True(bad.IsBot);
        Assert.Contains(b.Events, e => e.Kind == "sqli" && e.Ip == "198.51.100.1");
        Assert.Contains(b.Events, e => e.Kind == "host" && e.SiteId == 1);   // the lookalike host
        Assert.Contains(b.Unmatched, u => u.Host == "unknown-host.com");
        Assert.Equal(4, b.Visits.Count);
    }

    [Fact]
    public void A_visitor_keeps_at_most_fifty_pages_per_hour()
    {
        var b = new WebBatch(Sites(), Geo);
        var t = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 120; i++) b.Add(new WebRequest(t, "logs", "www.acme-shop.com", "203.0.113.9", "GET", "/p/" + i, "", 200, 1, "Mozilla/5.0", ""), null);
        Assert.Equal(WebBatch.MaxPathsPerVisitorHour + 1, b.Visits.Count);
        Assert.Equal(70, Assert.Single(b.Visits, v => v.Path == WebBatch.OtherPages).Requests);
    }

    [Fact]
    public void Firewall_events_add_blocked_counts_but_no_requests()
    {
        var b = new WebBatch(Sites(), Geo);
        var t = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
        b.Add(new WebRequest(t, "cf", "www.acme-shop.com", "198.51.100.1", "GET", "/admin", "", 403, 0, "Mozilla/5.0", "", Blocked: true, WafDetail: "managed rule", EventOnly: true), null);
        var h = Assert.Single(b.Hits);
        Assert.Equal(0, h.Requests); Assert.Equal(1, h.Blocked);
        Assert.Contains(b.Events, e => e.Ip == "198.51.100.1");
    }

    [Fact]
    public void Beacon_messages_are_checked()
    {
        Assert.NotNull(WebBeacon.Parse(Encoding.UTF8.GetBytes("{\"k\":\"aaaa1111bbbb2222\",\"p\":\"/cart\",\"r\":\"\"}")));
        Assert.Null(WebBeacon.Parse(Encoding.UTF8.GetBytes("{\"k\":\"AAAA\",\"p\":\"/cart\"}")));          // upper case is not one of our keys
        Assert.Null(WebBeacon.Parse(Encoding.UTF8.GetBytes("{\"k\":\"aaaa\",\"p\":\"cart\"}")));           // a path starts with /
        Assert.Null(WebBeacon.Parse(Encoding.UTF8.GetBytes("[1,2]")));
        Assert.Null(WebBeacon.Parse(Encoding.UTF8.GetBytes("{\"k\":\"aaaa\",\"p\":\"/" + new string('a', 5000) + "\"}")));
        Assert.Null(WebBeacon.Parse(Encoding.UTF8.GetBytes("not json")));
    }

    [Fact]
    public void Beacon_from_another_site_is_a_copied_store()
    {
        var s = Sites();
        Assert.Equal((true, false, "www.acme-shop.com"), WebBeacon.Judge(s, 1, "https://www.acme-shop.com", null));
        Assert.True(WebBeacon.Judge(s, 1, null, "https://m.acme-shop.com/p").Count);
        var clone = WebBeacon.Judge(s, 1, "https://acme-shop-sale.xyz", null);
        Assert.False(clone.Count); Assert.True(clone.Clone);
        Assert.False(WebBeacon.Judge(s, 1, null, null).Count);
        Assert.Contains("data-site=\"aaaa1111bbbb2222\"", WebBeacon.Snippet("https://vishai.example.com/", "aaaa1111bbbb2222"));
    }

    private static WebSignal Signal(string ip, long req = 10, long err4 = 0, long logins = 0, long checkouts = 0, long attacks = 0, string agent = "Chrome", bool bot = false, long peak = 5) =>
        new(ip, 1, "NL", "Amsterdam", 52.4, 4.9, agent, bot, req, err4, logins + checkouts, logins, checkouts, attacks, 0, peak, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddMinutes(5));

    [Fact]
    public void Findings_cover_attacks_brute_force_card_testing_and_floods()
    {
        var o = new WebOptions();
        var now = DateTime.UtcNow;
        var signals = new List<WebSignal>
        {
            Signal("198.51.100.1", req: 500, err4: 400, logins: 200),
            Signal("198.51.100.2", req: 100, checkouts: 60, err4: 50),
            Signal("198.51.100.3", req: 20000, peak: 6000),
            Signal("203.0.113.9", req: 30),
        };
        var events = new List<WebEventGroup> { new(1, "198.51.100.9", "RU", "sqli", 3, 12, 0, now.AddMinutes(-30), now, "/item", "id=1' OR 1=1--", "SQL injection", "sqlmap") };
        var f = WebThreats.Detect(signals, events, Array.Empty<(int, int, long)>(), id => "www.acme-shop.com", o, admin: false, now);
        Assert.Contains(f, x => x.Kind == "sqli" && x.Ip == "198.51.100.9");
        Assert.Contains(f, x => x.Kind == "bruteforce" && x.Ip == "198.51.100.1");
        Assert.Contains(f, x => x.Kind == "cardtesting" && x.Ip == "198.51.100.2");
        Assert.Contains(f, x => x.Kind == "flood" && x.Ip == "198.51.100.3");
        Assert.DoesNotContain(f, x => x.Ip == "203.0.113.9");
        Assert.All(f, x => Assert.True(x.LastUtc <= now));
        Assert.DoesNotContain(f.SelectMany(x => x.Evidence), e => e.Contains("1=1"));   // values hidden from non-administrators
    }

    [Fact]
    public void Query_values_are_redacted() => Assert.Equal("id=?&q=?", WebThreats.RedactQuery("id=1' OR 1=1&q=secret"));

    [Fact]
    public void Google_analytics_rows_become_requests()
    {
        using var doc = JsonDocument.Parse("{\"rows\":[{\"dimensionValues\":[{\"value\":\"2026122410\"},{\"value\":\"www.acme-shop.com\"},{\"value\":\"NL\"},{\"value\":\"Amsterdam\"},{\"value\":\"/cart\"},{\"value\":\"Chrome\"},{\"value\":\"mobile\"}],\"metricValues\":[{\"value\":\"12\"},{\"value\":\"3\"}]}]}");
        var r = Assert.Single(GoogleAnalyticsClient.Rows(doc.RootElement, TimeZoneInfo.Utc));
        Assert.Equal(12, r.Count); Assert.Equal(3, r.Visitors); Assert.Equal("NL", r.Country); Assert.Equal("Chrome (mobile)", r.AgentFamily); Assert.Equal("", r.Ip);
        Assert.Equal(new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc), r.Utc);
    }

    [Fact]
    public void Google_service_account_assertion_is_signed()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var jwt = GoogleAnalyticsClient.Assertion("svc@proj.iam.gserviceaccount.com", pem, "https://oauth2.googleapis.com/token", DateTime.UtcNow);
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        var data = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        var sig = Convert.FromBase64String(parts[2].Replace('-', '+').Replace('_', '/').PadRight((parts[2].Length + 3) / 4 * 4, '='));
        Assert.True(rsa.VerifyData(data, sig, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1));
        var key = WebSourceRules.ServiceAccount("{\"type\":\"service_account\",\"client_email\":\"svc@proj.iam.gserviceaccount.com\",\"private_key\":" + JsonSerializer.Serialize(pem) + "}");
        Assert.Null(key.Error);
        Assert.NotNull(WebSourceRules.ServiceAccount("{\"type\":\"user\"}").Error);
    }

    [Theory]
    [InlineData("https://acct.blob.core.windows.net/logs", true)]
    [InlineData("http://127.0.0.1:10000/devstoreaccount1/logs", true)]
    [InlineData("http://acct.blob.core.windows.net/logs", false)]
    [InlineData("https://evil.example.com/logs", false)]
    [InlineData("https://acct.blob.core.windows.net/logs?sig=abc", false)]
    [InlineData("https://169.254.169.254/metadata", false)]
    public void Log_container_address_is_checked(string url, bool ok) => Assert.Equal(ok, WebSourceRules.ContainerError(url) is null);

    [Fact]
    public void Secret_hint_never_shows_the_secret()
    {
        var h = WebSourceRules.Hint("super-secret-token-abcd");
        Assert.DoesNotContain("super", h);
        Assert.True(h.Length <= 8);
    }

    [Fact]
    public void Beacon_endpoint_is_rate_limited_and_web_writes_are_settings_rights()
    {
        Assert.Same(AbuseLimits.Beacon, AbuseLimits.RuleFor("POST", "/collect/hit"));
        Assert.False(ViewerAccess.IsAllowed("POST", "/api/monitor/web/sources"));
        Assert.False(ViewerAccess.IsAllowed("POST", "/api/monitor/web/logs/upload"));
        Assert.True(ViewerAccess.IsAllowed("GET", "/api/monitor/web"));
        Assert.True(RoleAccess.IsAllowed(new[] { "monitor.settings" }, "POST", "/api/monitor/web/sources"));
    }

    [Fact]
    public void Gzip_is_detected_and_capped()
    {
        Assert.True(WebLogReader.IsGzip(new byte[] { 0x1F, 0x8B, 8 }));
        Assert.False(WebLogReader.IsGzip(Encoding.ASCII.GetBytes("#Fields")));
    }
}

[Collection("LocalDb")]
public sealed class WebTrafficLocalDbTests
{
    private static async Task Exec(string cs, string sql) { await using var c = new SqlConnection(cs); await c.OpenAsync(); await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 }; await cmd.ExecuteNonQueryAsync(); }

    [LocalDbFact]
    public async Task Domain_query_reads_a_znode_domain_table()
    {
        var db = "wbst_qa" + Guid.NewGuid().ToString("N")[..6] + "_pr";
        var cs = LocalDbAudit.Master + ";Initial Catalog=" + db;
        try
        {
            await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}]");
            await Exec(cs, "CREATE TABLE dbo.ZnodeDomain (DomainId int IDENTITY PRIMARY KEY, DomainName nvarchar(300), ApplicationType nvarchar(50), IsActive bit); " +
                           "INSERT dbo.ZnodeDomain (DomainName, ApplicationType, IsActive) VALUES (N'www.acme-shop.com', N'WebStore', 1), (N'localhost:44300', N'WebStore', 1), " +
                           "(N'admin.acme-shop.com', N'Admin', 1), (N'old.acme-shop.com', N'WebStore', 0);");
            Assert.True(WebDomains.IsProductionDatabase(db));
            await using var c = new SqlConnection(cs); await c.OpenAsync();
            var found = new List<string>();
            await using (var cmd = new SqlCommand(WebDomains.DomainQuery, c))
            await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) found.Add(r.GetString(0));
            Assert.Equal(new[] { "www.acme-shop.com" }, found);

            var names = new List<string>();
            await using (var cmd = new SqlCommand(WebDomains.DatabasesSql, c))
            await using (var r = await cmd.ExecuteReaderAsync()) while (await r.ReadAsync()) names.Add(r.GetString(0));
            Assert.Contains(db, names);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            try { await Exec(LocalDbAudit.Master, $"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END"); } catch { /* best effort */ }
        }
    }
}
