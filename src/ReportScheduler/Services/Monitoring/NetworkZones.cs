using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring;

/// <summary>A network zone (for example the EST or CST VPN) whose servers all stopped answering at once.</summary>
public sealed record ZoneStatus(string Zone, bool Down, DateTime? SinceUtc, DateTime CheckedUtc, int Servers, string? Reason);

/// <summary>Thrown instead of trying a connection that cannot succeed because the server's VPN is not connected. Its message is shown as is.</summary>
public sealed class NetworkZoneDownException : Exception
{
    public string Zone { get; }
    public NetworkZoneDownException(string zone, string message) : base(message) { Zone = zone; }
}

/// <summary>
/// Network zones of the monitored servers. Servers reached through a VPN (EST, CST) all disappear when that VPN is not connected; instead of
/// dozens of "offline" servers, slow timeouts on every page and a flood of alerts, the zone is marked down once, its servers are shown together,
/// and every connection to them fails at once with a clear message. The fleet poller is the only judge: each poll it tries one server of a down
/// zone and brings the zone back as soon as that answers.
/// </summary>
public sealed class NetworkZones
{
    private readonly ConcurrentDictionary<string, ZoneStatus> _zones = new(StringComparer.OrdinalIgnoreCase);
    private readonly IServiceScopeFactory? _scopes;
    private static readonly AsyncLocal<bool> _bypass = new();

    public NetworkZones(IServiceScopeFactory? scopes = null) { _scopes = scopes; }

    public IReadOnlyCollection<ZoneStatus> All => _zones.Values.OrderBy(z => z.Zone, StringComparer.OrdinalIgnoreCase).ToList();

    public ZoneStatus? Get(string? zone) => zone is not null && _zones.TryGetValue(zone, out var z) ? z : null;

    public bool IsDown(string? zone) => Get(zone) is { Down: true };

    public void Set(ZoneStatus s) => _zones[s.Zone] = s;

    public void RetainOnly(ISet<string> zones)
    {
        foreach (var k in _zones.Keys) if (!zones.Contains(k)) _zones.TryRemove(k, out _);
    }

    /// <summary>Within this scope connections are tried even to a down zone (the poller's probe).</summary>
    public static IDisposable Bypass() { var old = _bypass.Value; _bypass.Value = true; return new Restore(old); }
    private sealed class Restore(bool old) : IDisposable { public void Dispose() => _bypass.Value = old; }

    /// <summary>Throws <see cref="NetworkZoneDownException"/> when the server's zone is down (unless inside <see cref="Bypass"/>).</summary>
    public void ThrowIfDown(MonitorTarget t)
    {
        if (_bypass.Value || t.Zone is null || Get(t.Zone) is not { Down: true } z) return;
        throw new NetworkZoneDownException(z.Zone, ZoneRules.DownMessage(z));
    }

    /// <summary>Stores a detected zone and time zone on the server row. Never overrides a zone set by hand.</summary>
    public async Task RecordDetectedAsync(int targetId, string zone, string? timeZone, CancellationToken ct)
    {
        if (_scopes is null || targetId <= 0) return;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.TargetDatabases.FirstOrDefaultAsync(x => x.Id == targetId, ct);
        if (row is null) return;
        var tz = timeZone is { Length: > 100 } ? timeZone[..100] : timeZone;
        var changed = false;
        if (row.ServerTimeZone != tz) { row.ServerTimeZone = tz; changed = true; }
        if ((row.NetworkZoneAuto || string.IsNullOrWhiteSpace(row.NetworkZone)) && row.NetworkZone != zone) { row.NetworkZone = zone; row.NetworkZoneAuto = true; changed = true; }
        if (changed) await db.SaveChangesAsync(ct);
    }
}

/// <summary>The zone rules. Pure; unit-tested.</summary>
public static class ZoneRules
{
    /// <summary>The zone a server belongs to, from the time zone it reports. Azure SQL Database always runs on UTC and is reached over the internet.</summary>
    public static string FromServer(int offsetMinutes, string? timeZoneName, SqlPlatform platform, DateTime utcNow)
    {
        if (platform == SqlPlatform.AzureDb) return "Azure";
        var n = (timeZoneName ?? "").ToLowerInvariant();
        if (n.Contains("eastern")) return "EST";
        if (n.Contains("central standard time") || n.Contains("central time")) return "CST";
        if (n.Contains("mountain")) return "MST";
        if (n.Contains("pacific")) return "PST";
        if (n.Contains("india")) return "IST";
        var eastern = UsOffset("Eastern Standard Time", "America/New_York", utcNow, -300);
        if (offsetMinutes == eastern) return "EST";
        if (offsetMinutes == eastern - 60) return "CST";
        if (offsetMinutes == eastern - 120) return "MST";
        if (offsetMinutes == eastern - 180) return "PST";
        if (offsetMinutes == 330) return "IST";
        if (offsetMinutes == 0) return "UTC";
        var sign = offsetMinutes < 0 ? "-" : "+";
        var a = Math.Abs(offsetMinutes);
        return $"UTC{sign}{a / 60:00}:{a % 60:00}";
    }

    private static int UsOffset(string windowsId, string ianaId, DateTime utcNow, int fallback)
    {
        foreach (var id in new[] { windowsId, ianaId })
        {
            try { return (int)TimeZoneInfo.FindSystemTimeZoneById(id).GetUtcOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).TotalMinutes; }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return fallback;
    }

    /// <summary>True when the server did not answer at all (no route, refused, timed out), as opposed to answering with an error such as a failed login.</summary>
    public static bool IsNetworkFailure(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is NetworkZoneDownException) return true;
            if (e is SqlException s) return s.Number is -2 or -1 or 2 or 40 or 53 or 64 or 121 or 258 or 1231 or 10053 or 10054 or 10060 or 10061 or 10065 or 11001 or 11004;
            if (e is SocketException or TimeoutException) return true;
        }
        return false;
    }

    /// <summary>
    /// One poll's outcome per zone: a zone is down when at least two of its servers were tried and none answered (one silent server is just
    /// that server). A zone with any answering server is up.
    /// </summary>
    public static List<(string Zone, bool Down, int Tried, int Servers)> Judge(IEnumerable<(string? Zone, bool Tried, bool Answered, bool NetworkFailure)> results, ISet<string>? wasDown = null)
    {
        var list = new List<(string, bool, int, int)>();
        foreach (var g in results.Where(r => !string.IsNullOrWhiteSpace(r.Zone)).GroupBy(r => r.Zone!.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var tried = g.Where(r => r.Tried).ToList();
            var anyAnswer = tried.Any(r => r.Answered);
            var allSilent = tried.Count > 0 && tried.All(r => !r.Answered && r.NetworkFailure);
            // Already down: one silent probe keeps it down. Newly: at least two servers must be silent.
            var down = !anyAnswer && allSilent && (tried.Count >= 2 || wasDown?.Contains(g.Key) == true);
            list.Add((g.Key, down, tried.Count, g.Count()));
        }
        return list;
    }

    public static string DownMessage(ZoneStatus z) =>
        $"{Label(z.Zone)} is not connected (VPN): none of its {z.Servers} server(s) answer" + (z.SinceUtc is { } s ? $" since {s:HH:mm} UTC" : "") +
        (z.Zone.Equals("Azure", StringComparison.OrdinalIgnoreCase)
            ? ". Check the internet access and firewall of the machine running VishAi; it checks again on every poll."
            : $". Connect the {z.Zone} VPN on the machine running VishAi; it checks again on every poll.");

    public static string Label(string zone) => zone.Equals("Azure", StringComparison.OrdinalIgnoreCase) ? "Azure (internet)" : zone + " network";
}
