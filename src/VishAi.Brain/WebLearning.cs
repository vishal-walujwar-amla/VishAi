using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace VishAi.Brain;

/// <summary>What a fetched page turned into.</summary>
public sealed record WebPage(string Url, string Title, string Text);

public sealed class WebLearningException(string message) : Exception(message);

/// <summary>Decides whether an address is somewhere VishAI may fetch from: public internet only, never the organisation's own network.</summary>
public static class UrlGuard
{
    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal) return false;
            return true;
        }
        var b = ip.GetAddressBytes();
        return !(b[0] == 10 || b[0] == 127 || b[0] == 0 || b[0] >= 224
                 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254)
                 || (b[0] == 100 && b[1] is >= 64 and <= 127) || (b[0] == 192 && b[1] == 0 && b[2] == 0) || (b[0] == 198 && b[1] is 18 or 19));
    }

    /// <summary>Syntax check only (no network): http(s), no credentials in the address, a real host name, not an internal name.</summary>
    public static Uri Parse(string? url, bool allowPrivate = false)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2000 || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) throw new WebLearningException("That is not a web address (it must start with https://).");
        if (u.Scheme != Uri.UriSchemeHttps && !(allowPrivate && u.Scheme == Uri.UriSchemeHttp)) throw new WebLearningException("Only https:// addresses can be learned from (plain http can be altered on the way).");
        if (!string.IsNullOrEmpty(u.UserInfo)) throw new WebLearningException("Addresses with a user name or password are not allowed.");
        var host = u.IdnHost.ToLowerInvariant();
        if (allowPrivate) return u;   // tests only: a local test server
        if (host == "localhost" || host.EndsWith(".local") || host.EndsWith(".internal") || host.EndsWith(".lan") || host.EndsWith(".corp") || host.EndsWith(".home") || !host.Contains('.') && !IPAddress.TryParse(host, out _))
            throw new WebLearningException("That is an internal address. VishAI only learns from the public internet.");
        if (IPAddress.TryParse(host, out var ip) && !IsPublic(ip)) throw new WebLearningException("That is a private or internal IP address. VishAI only learns from the public internet.");
        if (u.Port is not (443 or 8443)) throw new WebLearningException("Only the standard https ports (443, 8443) are allowed.");
        return u;
    }
}

/// <summary>Pulls readable text and the title out of an HTML page.</summary>
public static class HtmlText
{
    public static (string Title, string Text) Extract(string html)
    {
        var title = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase) is { Success: true } m ? Clean(m.Groups[1].Value) : "";
        var s = Regex.Replace(html, @"<!--.*?-->", " ", RegexOptions.Singleline);
        s = Regex.Replace(s, @"<(script|style|noscript|svg|nav|footer|header|form|iframe|template|aside)\b.*?</\1\s*>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<\s*(br|/p|/div|/li|/tr|/h[1-6]|/section|/article|/table|/ul|/ol|/pre|/blockquote)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<\s*(p|div|li|tr|h[1-6]|section|article|pre|blockquote)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", " ");
        s = WebUtility.HtmlDecode(s);
        var lines = s.Split('\n').Select(l => Regex.Replace(l, @"\s+", " ").Trim()).Where(l => l.Length > 0).ToList();
        // menus and cookie banners: very short fragments with no sentence in them add noise, keep only lines that read like content or headings
        var kept = lines.Where(l => l.Length >= 25 || l.EndsWith('.') || l.EndsWith(':')).ToList();
        var text = string.Join("\n\n", kept.Count >= 3 ? kept : lines);
        return (title, text);
    }

    private static string Clean(string s) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(s, @"<[^>]+>", " ")), @"\s+", " ").Trim();
}

/// <summary>
/// Fetches a page for VishAI to learn from. The connection itself refuses non-public addresses (checked when the socket is opened, after DNS, so a name that
/// points at the internal network or rebinds cannot get through), redirects are followed by hand and every hop is checked, and size and time are capped.
/// </summary>
public sealed class WebFetcher : IDisposable
{
    public const int MaxBytes = 2_000_000;
    private readonly HttpClient _http;

    private readonly bool _allowPrivate;

    /// <param name="allowPrivateHosts">Tests only: lets the fetcher talk to a local test server. Never set in the app.</param>
    public WebFetcher(TimeSpan? timeout = null, bool allowPrivateHosts = false)
    {
        _allowPrivate = allowPrivateHosts;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (ctx, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                var allowed = allowPrivateHosts ? addresses : addresses.Where(UrlGuard.IsPublic).ToArray();
                if (allowed.Length == 0) throw new WebLearningException("That address points into a private or internal network. VishAI only learns from the public internet.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
            }
        };
        _http = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(25) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("VishAI/1.0 (+organisation knowledge learner)");
        _http.DefaultRequestHeaders.Accept.ParseAdd("text/html,text/plain;q=0.9,*/*;q=0.1");
    }

    public async Task<WebPage> FetchAsync(string url, CancellationToken ct)
    {
        var uri = UrlGuard.Parse(url, _allowPrivate);
        for (var hop = 0; hop <= 3; hop++)
        {
            HttpResponseMessage resp;
            try { resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (HttpRequestException ex) when (ex.InnerException is WebLearningException w) { throw w; }
            catch (HttpRequestException ex) { throw new WebLearningException("Could not open that page: " + (ex.InnerException?.Message ?? ex.Message)); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new WebLearningException("The page took too long to answer."); }
            using (resp)
            {
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
                {
                    uri = UrlGuard.Parse(new Uri(uri, loc).ToString(), _allowPrivate);   // every hop is checked again
                    continue;
                }
                if (!resp.IsSuccessStatusCode) throw new WebLearningException($"The page answered {(int)resp.StatusCode} {resp.ReasonPhrase}.");
                var type = resp.Content.Headers.ContentType?.MediaType ?? "text/html";
                if (!(type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || type is "application/xhtml+xml" or "application/xml" or "application/json"))
                    throw new WebLearningException($"VishAI can learn from web pages and text, not from '{type}' files. Download it and add its text as a note.");
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                var buf = new MemoryStream();
                var chunk = new byte[16384]; int n;
                while ((n = await stream.ReadAsync(chunk, ct)) > 0)
                {
                    buf.Write(chunk, 0, n);
                    if (buf.Length > MaxBytes) throw new WebLearningException("That page is too large (over 2 MB).");
                }
                var charset = resp.Content.Headers.ContentType?.CharSet;
                Encoding enc; try { enc = charset is null ? Encoding.UTF8 : Encoding.GetEncoding(charset); } catch (ArgumentException) { enc = Encoding.UTF8; }
                var body = enc.GetString(buf.ToArray());
                if (type.Contains("html", StringComparison.OrdinalIgnoreCase) || body.AsSpan(0, Math.Min(400, body.Length)).Contains("<html", StringComparison.OrdinalIgnoreCase))
                {
                    var (title, text) = HtmlText.Extract(body);
                    if (text.Length < 80) throw new WebLearningException("No readable text was found on that page (it may need JavaScript to show its content).");
                    return new WebPage(uri.ToString(), string.IsNullOrWhiteSpace(title) ? uri.Host : title, text);
                }
                return new WebPage(uri.ToString(), uri.Host + uri.AbsolutePath, body.Trim());
            }
        }
        throw new WebLearningException("Too many redirects.");
    }

    public void Dispose() => _http.Dispose();
}
