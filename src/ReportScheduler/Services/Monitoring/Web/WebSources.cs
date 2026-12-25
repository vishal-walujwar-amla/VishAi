using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;

namespace ReportScheduler.Services.Monitoring.Web;

/// <summary>The kinds of hit source.</summary>
public static class WebSourceKinds
{
    public const string Cloudflare = "cf";
    public const string Logs = "logs";
    public const string Beacon = "beacon";
    public const string Analytics = "ga";
    public static readonly string[] All = { Cloudflare, Logs, Beacon, Analytics };
    public static string Name(string k) => k switch { Cloudflare => "Cloudflare", Logs => "Web server logs", Beacon => "Tracking script", Analytics => "Google Analytics", _ => k };
}

/// <summary>Non-secret settings of a source (stored as JSON).</summary>
public sealed class WebSourceConfig
{
    /// <summary>Cloudflare: zone names to read (empty = every zone the token can see that holds a webstore).</summary>
    public List<string>? Zones { get; set; }
    /// <summary>Logs: https://account.blob.core.windows.net/container (or Azurite on this machine).</summary>
    public string? ContainerUrl { get; set; }
    public string? Prefix { get; set; }
    /// <summary>Logs: the webstore of log lines without a host name; Google Analytics: of rows whose host is not a webstore.</summary>
    public int? SiteId { get; set; }
    /// <summary>Google Analytics 4 property ids (digits).</summary>
    public List<string>? Properties { get; set; }

    public static WebSourceConfig Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new WebSourceConfig();
        try { return JsonSerializer.Deserialize<WebSourceConfig>(json, Json) ?? new WebSourceConfig(); } catch (JsonException) { return new WebSourceConfig(); }
    }
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

/// <summary>Validation of what an administrator types for a source. Pure, unit-tested.</summary>
public static class WebSourceRules
{
    public static string? Validate(string kind, string? name, WebSourceConfig c, string? secret, bool secretRequired)
    {
        if (!WebSourceKinds.All.Contains(kind)) return "Unknown source kind.";
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100) return "Give the source a name of at most 100 characters.";
        if (secret is { Length: > 20000 }) return "The secret is too long.";
        if (secret is not null && secret.Any(char.IsControl) && kind != WebSourceKinds.Analytics) return "The secret contains control characters.";
        switch (kind)
        {
            case WebSourceKinds.Cloudflare:
                if (secretRequired && string.IsNullOrWhiteSpace(secret)) return "Paste a Cloudflare API token (read-only: Zone Analytics Read, Zone Read, Firewall Services Read).";
                if (c.Zones is { Count: > 200 } || c.Zones?.Any(z => WebDomains.Normalize(z) is null) == true) return "Zones must be domain names (at most 200).";
                break;
            case WebSourceKinds.Logs:
                if (ContainerError(c.ContainerUrl) is { } e) return e;
                if (c.Prefix is { Length: > 300 } || c.Prefix?.Any(char.IsControl) == true) return "The folder prefix is too long or has control characters.";
                if (secretRequired && string.IsNullOrWhiteSpace(secret)) return "Paste a SAS token with Read and List rights on the container (or a storage connection string).";
                break;
            case WebSourceKinds.Analytics:
                if (c.Properties is null || c.Properties.Count is 0 or > 50 || c.Properties.Any(p => p.Length is 0 or > 20 || !p.All(char.IsAsciiDigit)))
                    return "List the Google Analytics 4 property ids (digits only, at most 50).";
                if (secretRequired && ServiceAccount(secret) is { Error: { } se }) return se;
                if (!secretRequired && !string.IsNullOrWhiteSpace(secret) && ServiceAccount(secret) is { Error: { } se2 }) return se2;
                break;
        }
        return null;
    }

    /// <summary>Only an Azure Blob container address (any Azure cloud) over https, or the storage emulator on this machine.</summary>
    public static string? ContainerError(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 500) return "Give the container address, e.g. https://account.blob.core.windows.net/logs.";
        if (url.Contains('?')) return "Give the container address without a SAS: paste the SAS in the secret box.";
        if (!SecureUrl.IsAllowed(url, out var u) || u is null || u.UserInfo.Length > 0) return "The container address must be https (http only to this machine).";
        var host = u.Host.ToLowerInvariant();
        var azure = host.EndsWith(".blob.core.windows.net", StringComparison.Ordinal) || host.EndsWith(".blob.core.usgovcloudapi.net", StringComparison.Ordinal) || host.EndsWith(".blob.core.chinacloudapi.cn", StringComparison.Ordinal);
        if (!azure && !u.IsLoopback) return "Only Azure Blob Storage containers (*.blob.core.windows.net) can be read.";
        if (u.AbsolutePath.Trim('/').Length == 0) return "Add the container name to the address.";
        return null;
    }

    public sealed record ServiceAccountKey(string? ClientEmail, string? PrivateKeyPem, string? Error);

    /// <summary>A Google service-account key file (JSON) with its e-mail and private key.</summary>
    public static ServiceAccountKey ServiceAccount(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(null, null, "Paste the service account's JSON key file (it needs the Viewer role on the properties).");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var email = r.TryGetProperty("client_email", out var e) ? e.GetString() : null;
            var key = r.TryGetProperty("private_key", out var k) ? k.GetString() : null;
            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || string.IsNullOrWhiteSpace(key) || !key.Contains("PRIVATE KEY", StringComparison.Ordinal))
                return new(null, null, "That is not a service account key file (client_email and private_key are missing).");
            using var rsa = RSA.Create();
            rsa.ImportFromPem(key);
            return new(email, key, null);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or CryptographicException or InvalidOperationException)
        { return new(null, null, "The service account key could not be read."); }
    }

    /// <summary>Last four characters, shown instead of the secret.</summary>
    public static string Hint(string secret)
    {
        var s = secret.Trim();
        return s.Length <= 8 ? "…" : "…" + s[^4..];
    }
}

/// <summary>
/// Reads Cloudflare's analytics (GraphQL API) for the zones holding the webstores: requests per 5 minutes with the visitor address, country,
/// host, path, status and browser, plus the firewall events (blocked and challenged requests). Read-only token; outbound calls only.
/// </summary>
public sealed class CloudflareClient
{
    public const int Limit = 10_000;
    private readonly HttpClient _http;
    private readonly string _api;
    private readonly string _token;

    public CloudflareClient(HttpClient http, string apiBase, string token)
    {
        if (!SecureUrl.IsAllowed(apiBase, out _)) throw new InvalidOperationException("WebTraffic:CloudflareApi must be https.");
        _http = http; _api = apiBase.TrimEnd('/'); _token = token.Trim();
    }

    private HttpRequestMessage Req(HttpMethod m, string url)
    {
        var r = new HttpRequestMessage(m, url);
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return r;
    }

    /// <summary>Every zone the token can read (id, name).</summary>
    public async Task<List<(string Id, string Name)>> ZonesAsync(CancellationToken ct)
    {
        var list = new List<(string, string)>();
        for (var page = 1; page <= 40; page++)
        {
            using var res = await _http.SendAsync(Req(HttpMethod.Get, $"{_api}/zones?per_page=50&page={page}"), ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) throw new WebSourceException($"Cloudflare refused the zone list (HTTP {(int)res.StatusCode}): {Error(body)}");
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("result", out var rs) && rs.ValueKind == JsonValueKind.Array)
                foreach (var z in rs.EnumerateArray())
                    if (z.TryGetProperty("id", out var id) && z.TryGetProperty("name", out var n) && id.GetString() is { } i && n.GetString() is { } nm) list.Add((i, nm.ToLowerInvariant()));
            var pages = doc.RootElement.TryGetProperty("result_info", out var info) && info.TryGetProperty("total_pages", out var tp) && tp.TryGetInt32(out var t) ? t : 1;
            if (page >= pages) break;
        }
        return list;
    }

    private const string FullQuery = """
        query ($zone: String!, $from: Time!, $to: Time!) { viewer { zones(filter: { zoneTag: $zone }) {
          httpRequestsAdaptiveGroups(limit: 10000, filter: { datetime_geq: $from, datetime_lt: $to }, orderBy: [count_DESC]) {
            count sum { edgeResponseBytes }
            dimensions { datetimeFiveMinutes clientIP clientCountryName clientRequestHTTPHost clientRequestPath clientRequestQuery clientRequestHTTPMethodName edgeResponseStatus userAgent clientRefererHost } }
          firewallEventsAdaptive(limit: 1000, filter: { datetime_geq: $from, datetime_lt: $to }, orderBy: [datetime_DESC]) {
            action clientIP clientCountryName clientRequestHTTPHost clientRequestPath clientRequestQuery clientRequestHTTPMethodName userAgent datetime source ruleId edgeResponseStatus } } } }
        """;
    // Some plans and older zones do not offer every dimension: the same question with the dimensions every plan has.
    private const string ShortQuery = """
        query ($zone: String!, $from: Time!, $to: Time!) { viewer { zones(filter: { zoneTag: $zone }) {
          httpRequestsAdaptiveGroups(limit: 10000, filter: { datetime_geq: $from, datetime_lt: $to }, orderBy: [count_DESC]) {
            count sum { edgeResponseBytes }
            dimensions { datetimeFiveMinutes clientIP clientCountryName clientRequestHTTPHost clientRequestPath clientRequestHTTPMethodName edgeResponseStatus userAgent } } } } }
        """;
    // Free plans: hourly totals per country only (no addresses or pages).
    private const string HourlyQuery = """
        query ($zone: String!, $from: Time!, $to: Time!) { viewer { zones(filter: { zoneTag: $zone }) {
          httpRequests1hGroups(limit: 200, filter: { datetime_geq: $from, datetime_lt: $to }) {
            dimensions { datetime } sum { countryMap { clientCountryName requests bytes } } } } } }
        """;

    public sealed record ReadResult(List<WebRequest> Requests, bool Truncated, string Detail);

    /// <summary>One zone, one window (at most an hour; Cloudflare limits the span of a query).</summary>
    public async Task<ReadResult> ReadAsync(string zoneId, string zoneName, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        string? lastError = null;
        foreach (var (q, kind) in new[] { (FullQuery, "full"), (ShortQuery, "short"), (HourlyQuery, "hourly") })
        {
            var (data, err) = await QueryAsync(q, zoneId, fromUtc, toUtc, ct);
            if (data is null) { lastError = err; continue; }
            var zone = data["viewer"]?["zones"]?[0];
            if (zone is null) return new ReadResult(new List<WebRequest>(), false, "no data for " + zoneName);
            var list = new List<WebRequest>();
            var truncated = false;
            if (kind == "hourly")
            {
                foreach (var g in zone["httpRequests1hGroups"]?.AsArray() ?? new JsonArray())
                {
                    if (!DateTime.TryParse(g?["dimensions"]?["datetime"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var t)) continue;
                    foreach (var c in g?["sum"]?["countryMap"]?.AsArray() ?? new JsonArray())
                    {
                        var iso = c?["clientCountryName"]?.GetValue<string>() ?? "";
                        var n = c?["requests"]?.GetValue<long>() ?? 0;
                        if (n <= 0) continue;
                        list.Add(new WebRequest(t, WebSourceKinds.Cloudflare, zoneName, "", "GET", "/", "", 200, c?["bytes"]?.GetValue<long>() ?? 0, "", "", n,
                            iso.Length == 2 ? iso.ToUpperInvariant() : null, AgentFamily: "(not given by Cloudflare)"));
                    }
                }
                return new ReadResult(list, false, "hourly country totals only (the plan of " + zoneName + " gives no addresses)");
            }
            var groups = zone["httpRequestsAdaptiveGroups"]?.AsArray() ?? new JsonArray();
            truncated = groups.Count >= Limit;
            foreach (var g in groups)
            {
                var d = g?["dimensions"];
                if (d is null || !DateTime.TryParse(d["datetimeFiveMinutes"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var t)) continue;
                var iso = d["clientCountryName"]?.GetValue<string>() ?? "";
                var referrer = d["clientRefererHost"]?.GetValue<string>() ?? "";
                list.Add(new WebRequest(t, WebSourceKinds.Cloudflare, d["clientRequestHTTPHost"]?.GetValue<string>() ?? "", WebAddresses.Clean(d["clientIP"]?.GetValue<string>()),
                    d["clientRequestHTTPMethodName"]?.GetValue<string>() ?? "GET", d["clientRequestPath"]?.GetValue<string>() ?? "/", (d["clientRequestQuery"]?.GetValue<string>() ?? "").TrimStart('?'),
                    d["edgeResponseStatus"]?.GetValue<int>() ?? 0, g?["sum"]?["edgeResponseBytes"]?.GetValue<long>() ?? 0, d["userAgent"]?.GetValue<string>() ?? "",
                    referrer.Length > 0 ? "https://" + referrer + "/" : "", Math.Max(1, g?["count"]?.GetValue<long>() ?? 1), iso.Length == 2 ? iso.ToUpperInvariant() : null));
            }
            foreach (var f in zone["firewallEventsAdaptive"]?.AsArray() ?? new JsonArray())
            {
                if (f is null) continue;
                var action = (f["action"]?.GetValue<string>() ?? "").ToLowerInvariant();
                if (action is not ("block" or "challenge" or "jschallenge" or "managed_challenge" or "drop" or "connectionclose")) continue;
                if (!DateTime.TryParse(f["datetime"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var t)) continue;
                var iso = f["clientCountryName"]?.GetValue<string>() ?? "";
                var src = f["source"]?.GetValue<string>() ?? ""; var rule = f["ruleId"]?.GetValue<string>() ?? "";
                list.Add(new WebRequest(t, WebSourceKinds.Cloudflare, f["clientRequestHTTPHost"]?.GetValue<string>() ?? "", WebAddresses.Clean(f["clientIP"]?.GetValue<string>()),
                    f["clientRequestHTTPMethodName"]?.GetValue<string>() ?? "GET", f["clientRequestPath"]?.GetValue<string>() ?? "/", (f["clientRequestQuery"]?.GetValue<string>() ?? "").TrimStart('?'),
                    f["edgeResponseStatus"]?.GetValue<int>() ?? 403, 0, f["userAgent"]?.GetValue<string>() ?? "", "", 1, iso.Length == 2 ? iso.ToUpperInvariant() : null,
                    Blocked: true, WafDetail: $"Cloudflare {action}" + (src.Length > 0 ? " by " + src : "") + (rule.Length > 0 ? " (rule " + rule + ")" : ""), EventOnly: true));
            }
            return new ReadResult(list, truncated, kind == "full" ? "" : "fewer details (the plan of " + zoneName + " does not offer all of them)");
        }
        throw new WebSourceException("Cloudflare analytics could not be read for " + zoneName + ": " + (lastError ?? "no answer"));
    }

    private async Task<(JsonNode? Data, string? Error)> QueryAsync(string query, string zoneId, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { query, variables = new { zone = zoneId, from = fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), to = toUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) } });
        using var req = Req(HttpMethod.Post, _api + "/graphql");
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var res = await _http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if ((int)res.StatusCode is 401 or 403) throw new WebSourceException($"Cloudflare refused the token (HTTP {(int)res.StatusCode}). It needs Zone Analytics Read and Firewall Services Read.");
        if (!res.IsSuccessStatusCode) return (null, $"HTTP {(int)res.StatusCode}");
        var node = JsonNode.Parse(text);
        if (node?["errors"] is JsonArray errs && errs.Count > 0) return (null, string.Join("; ", errs.Take(3).Select(e => e?["message"]?.GetValue<string>() ?? "error")));
        return (node?["data"], null);
    }

    private static string Error(string body)
    {
        try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0 && e[0].TryGetProperty("message", out var m)) return m.GetString() ?? ""; }
        catch (JsonException) { }
        return body.Length > 200 ? body[..200] : body;
    }
}

/// <summary>
/// Reads Google Analytics 4 (Data API) with a service account: page views and users per hour, host, country, city, page and browser.
/// GA has no visitor addresses, so these rows show where shoppers are and what they open, not who attacks.
/// </summary>
public sealed class GoogleAnalyticsClient
{
    public const string Scope = "https://www.googleapis.com/auth/analytics.readonly";
    private readonly HttpClient _http;
    private readonly WebOptions _o;
    private readonly string _email;
    private readonly string _keyPem;
    private string? _token;
    private DateTime _tokenUntil;

    public GoogleAnalyticsClient(HttpClient http, WebOptions o, string serviceAccountJson)
    {
        foreach (var u in new[] { o.GoogleTokenUrl, o.GoogleDataApi, o.GoogleAdminApi })
            if (!SecureUrl.IsAllowed(u, out _)) throw new InvalidOperationException("The Google API addresses must be https.");
        var sa = WebSourceRules.ServiceAccount(serviceAccountJson);
        if (sa.Error is not null) throw new WebSourceException(sa.Error);
        _http = http; _o = o; _email = sa.ClientEmail!; _keyPem = sa.PrivateKeyPem!;
    }

    /// <summary>The signed request for an access token (RS256 JWT). Public for the unit test.</summary>
    public static string Assertion(string email, string keyPem, string audience, DateTime nowUtc)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var iat = new DateTimeOffset(nowUtc).ToUnixTimeSeconds();
        var head = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var claims = B64(JsonSerializer.SerializeToUtf8Bytes(new { iss = email, scope = Scope, aud = audience, iat, exp = iat + 3600 }));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(keyPem);
        var sig = rsa.SignData(Encoding.ASCII.GetBytes(head + "." + claims), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return head + "." + claims + "." + B64(sig);
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token is not null && DateTime.UtcNow < _tokenUntil) return _token;
        using var res = await _http.PostAsync(_o.GoogleTokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["assertion"] = Assertion(_email, _keyPem, _o.GoogleTokenUrl, DateTime.UtcNow),
        }), ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new WebSourceException($"Google refused the service account (HTTP {(int)res.StatusCode}).");
        using var doc = JsonDocument.Parse(body);
        _token = doc.RootElement.GetProperty("access_token").GetString();
        var secs = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600;
        _tokenUntil = DateTime.UtcNow.AddSeconds(Math.Max(60, secs - 300));
        return _token ?? throw new WebSourceException("Google returned no access token.");
    }

    private async Task<JsonDocument> SendAsync(HttpMethod m, string url, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(m, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var res = await _http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if ((int)res.StatusCode is 401 or 403) throw new WebSourceException("Google Analytics refused access: give the service account the Viewer role on the property.");
        if (!res.IsSuccessStatusCode) throw new WebSourceException($"Google Analytics answered HTTP {(int)res.StatusCode}.");
        return JsonDocument.Parse(text);
    }

    /// <summary>The property's time zone (GA reports hours in it).</summary>
    public async Task<TimeZoneInfo> TimeZoneAsync(string property, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Get, $"{_o.GoogleAdminApi.TrimEnd('/')}/properties/{property}", null, ct);
        var tz = doc.RootElement.TryGetProperty("timeZone", out var t) ? t.GetString() : null;
        try { return tz is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(tz); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    /// <summary>Hourly rows of the given days (property time zone) as requests.</summary>
    public async Task<List<WebRequest>> ReportAsync(string property, DateOnly fromDay, DateOnly toDay, TimeZoneInfo tz, CancellationToken ct)
    {
        var body = new
        {
            dateRanges = new[] { new { startDate = fromDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), endDate = toDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) } },
            dimensions = new[] { "dateHour", "hostName", "countryId", "city", "pagePath", "browser", "deviceCategory" }.Select(n => new { name = n }),
            metrics = new[] { "screenPageViews", "activeUsers" }.Select(n => new { name = n }),
            limit = 100000,
        };
        using var doc = await SendAsync(HttpMethod.Post, $"{_o.GoogleDataApi.TrimEnd('/')}/properties/{property}:runReport", body, ct);
        return Rows(doc.RootElement, tz);
    }

    /// <summary>runReport rows to requests. Pure, unit-tested.</summary>
    public static List<WebRequest> Rows(JsonElement report, TimeZoneInfo tz)
    {
        var list = new List<WebRequest>();
        if (!report.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in rows.EnumerateArray())
        {
            var d = r.GetProperty("dimensionValues").EnumerateArray().Select(x => x.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "").ToArray();
            var m = r.GetProperty("metricValues").EnumerateArray().Select(x => x.TryGetProperty("value", out var v) && long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
            if (d.Length < 7 || m.Length < 2 || m[0] <= 0) continue;
            if (!DateTime.TryParseExact(d[0], "yyyyMMddHH", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) continue;
            DateTime utc;
            try { utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz); }
            catch (ArgumentException) { utc = DateTime.SpecifyKind(local, DateTimeKind.Utc); }   // an hour skipped by a clock change
            var iso = d[2].Length == 2 ? d[2].ToUpperInvariant() : null;
            var browser = d[5] is { Length: > 0 } b && b != "(not set)" ? b + (d[6] == "mobile" ? " (mobile)" : "") : "(not set)";
            list.Add(new WebRequest(utc, WebSourceKinds.Analytics, d[1], "", "GET", d[4], "", 200, 0, "", "", m[0], iso, d[3] == "(not set)" ? null : d[3], Visitors: m[1], AgentFamily: browser));
        }
        return list;
    }
}

/// <summary>A source could not be read; the message is shown to administrators (never contains the secret).</summary>
public sealed class WebSourceException : Exception { public WebSourceException(string m) : base(m) { } }

/// <summary>Log files in an Azure Blob container (IIS / App Service, Front Door, Application Gateway diagnostic logs).</summary>
public sealed class WebBlobLogs
{
    private readonly BlobContainerClient _c;

    public WebBlobLogs(string containerUrl, string secret)
    {
        if (WebSourceRules.ContainerError(containerUrl) is { } e) throw new WebSourceException(e);
        var s = secret.Trim();
        var opt = new BlobClientOptions();
        opt.Retry.MaxRetries = 3;
        if (s.Contains("AccountName=", StringComparison.OrdinalIgnoreCase) || s.Contains("SharedAccessSignature=", StringComparison.OrdinalIgnoreCase) || s.Contains("BlobEndpoint=", StringComparison.OrdinalIgnoreCase))
        {
            var u = new Uri(containerUrl);
            var container = u.IsLoopback ? u.AbsolutePath.Trim('/').Split('/').Last() : u.AbsolutePath.Trim('/').Split('/')[0];
            _c = new BlobServiceClient(s, opt).GetBlobContainerClient(container);
        }
        else _c = new BlobContainerClient(new Uri(containerUrl.TrimEnd('/') + "?" + s.TrimStart('?')), opt);
    }

    public sealed record LogBlob(string Name, long Length, string ETag, DateTimeOffset Modified);

    public async Task<List<LogBlob>> ListAsync(string? prefix, DateTimeOffset since, int max, CancellationToken ct)
    {
        var list = new List<LogBlob>();
        var seen = 0;
        await foreach (var b in _c.GetBlobsAsync(BlobTraits.None, BlobStates.None, string.IsNullOrWhiteSpace(prefix) ? null : prefix, ct))
        {
            if (++seen > 100_000) break;
            if (b.Properties.LastModified is not { } m || m < since || (b.Properties.ContentLength ?? 0) == 0) continue;
            list.Add(new LogBlob(b.Name, b.Properties.ContentLength ?? 0, b.Properties.ETag?.ToString() ?? "", m));
        }
        return list.OrderBy(x => x.Modified).Take(max).ToList();
    }

    public async Task<byte[]> ReadAsync(string name, long offset, long count, CancellationToken ct)
    {
        var res = await _c.GetBlobClient(name).DownloadContentAsync(new BlobDownloadOptions { Range = new HttpRange(offset, count) }, ct);
        return res.Value.Content.ToArray();
    }
}

/// <summary>Reads a stream of log lines into batches, with a cap on what an unpacked file may grow to (a gzip bomb stops at the cap).</summary>
public static class WebLogReader
{
    public const long MaxUnpacked = 2L * 1024 * 1024 * 1024;

    public static Stream Open(Stream raw, bool gzip) => gzip ? new CappedStream(new GZipStream(raw, CompressionMode.Decompress), MaxUnpacked) : raw;

    public static bool IsGzip(ReadOnlySpan<byte> head) => head.Length >= 2 && head[0] == 0x1F && head[1] == 0x8B;

    private sealed class CappedStream : Stream
    {
        private readonly Stream _s; private readonly long _cap; private long _read;
        public CappedStream(Stream s, long cap) { _s = s; _cap = cap; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _s.Read(buffer, offset, count);
            if ((_read += n) > _cap) throw new InvalidDataException("The unpacked log is larger than 2 GB.");
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await _s.ReadAsync(buffer, ct);
            if ((_read += n) > _cap) throw new InvalidDataException("The unpacked log is larger than 2 GB.");
            return n;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _s.Dispose(); base.Dispose(disposing); }
    }
}
