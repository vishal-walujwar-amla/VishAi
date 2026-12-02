namespace ReportScheduler.Services;

/// <summary>
/// One rule for every address this app sends data to or puts in front of people: https only. Plain http is accepted only for this machine
/// (localhost, 127.0.0.1, ::1), which is how the test fakes and local emulators run; it never leaves the host.
/// </summary>
public static class SecureUrl
{
    public static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "[::1]" || host == "::1" ||
        (System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip));

    /// <summary>True for an absolute https URL, or http to this machine only.</summary>
    public static bool IsAllowed(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
        if (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(u.Host))) { uri = u; return true; }
        return false;
    }

    /// <summary>The address when it is allowed, else "" (callers then leave the link out instead of e-mailing an http one).</summary>
    public static string OrEmpty(string? url) => IsAllowed(url, out _) ? url!.Trim() : "";

    /// <summary>Returns the URL or throws with a message that names the setting.</summary>
    public static Uri Require(string? url, string setting)
        => IsAllowed(url, out var u) ? u! : throw new InvalidOperationException($"{setting} must be an https:// address (plain http is only allowed to localhost). Got: {Describe(url)}");

    private static string Describe(string? url)
        => Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.Host}" : "(not a URL)";
}
