namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>
/// The map tiles of the Database traffic globe: which tile addresses the page may use and the hosts its Content-Security-Policy
/// must allow. Only https addresses (http to this machine) with {z}, {x} and {y} are accepted; anything else is left out, so a
/// mistyped setting can never open the page to another host. Pure, so the rules are unit-tested.
/// </summary>
public static class TrafficMap
{
    /// <summary>The page this applies to: only it gets the extra tile hosts and the referrer the street tiles need.</summary>
    public const string PagePath = "/Monitor/Traffic";

    /// <summary>The template when it is a usable tile address, else null.</summary>
    public static string? Tiles(string? template)
    {
        var t = (template ?? "").Trim();
        if (t.Length == 0 || t.Length > 600 || !t.Contains("{z}", StringComparison.Ordinal) || !t.Contains("{x}", StringComparison.Ordinal) || !t.Contains("{y}", StringComparison.Ordinal)) return null;
        var probe = t.Replace("{z}", "0", StringComparison.Ordinal).Replace("{x}", "0", StringComparison.Ordinal).Replace("{y}", "0", StringComparison.Ordinal);
        if (probe.IndexOfAny(new[] { '{', '}', '"', '\'', ' ', ';', '<', '>', '\\' }) >= 0) return null;
        return SecureUrl.IsAllowed(probe, out var uri) && uri is not null && uri.UserInfo.Length == 0 ? t : null;
    }

    /// <summary>"https://host[:port]" of every usable tile address, for img-src and connect-src.</summary>
    public static IReadOnlyList<string> Hosts(TrafficOptions o) =>
        new[] { o.MapDayTiles, o.MapNightTiles, o.MapStreetTiles }
            .Select(Tiles).Where(t => t is not null)
            .Select(t => new Uri(t!.Replace("{z}", "0", StringComparison.Ordinal).Replace("{x}", "0", StringComparison.Ordinal).Replace("{y}", "0", StringComparison.Ordinal)))
            .Select(u => u.GetLeftPart(UriPartial.Authority).ToLowerInvariant())
            .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>What the page needs to build the map.</summary>
    public static object PageConfig(TrafficOptions o) => new
    {
        day = Tiles(o.MapDayTiles),
        night = Tiles(o.MapNightTiles),
        street = Tiles(o.MapStreetTiles),
        streetMaxZoom = Math.Clamp(o.MapStreetMaxZoom, 10, 22),
    };

    /// <summary>The page's policy: the site-wide one with the tile hosts added to img-src and connect-src (MapLibre fetches tiles).</summary>
    public static string Csp(string basePolicy, IReadOnlyList<string> hosts)
    {
        var extra = string.Join(' ', hosts.Prepend("blob:"));
        return basePolicy.Replace("img-src 'self' data:;", "img-src 'self' data: " + extra + ";", StringComparison.Ordinal)
                         .Replace("connect-src 'self';", "connect-src 'self' " + string.Join(' ', hosts) + ";", StringComparison.Ordinal)
                         .Replace("connect-src 'self' ;", "connect-src 'self';", StringComparison.Ordinal);
    }
}
