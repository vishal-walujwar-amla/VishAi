using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>
/// Addresses a DBA vouched for. Their security findings are left out of Database traffic and Website traffic (traffic is still counted).
/// The rules are pure and unit-tested: a trusted range may be wide only on internal networks, so one click can never hide the internet.
/// </summary>
public static class TrafficTrust
{
    /// <summary>Widest range allowed on public addresses (IPv4 /24, IPv6 /48): one data centre network, never a provider.</summary>
    public const int MinPublicV4 = 24, MinPublicV6 = 48;
    /// <summary>Widest range allowed inside private networks (10/8 is fine: it is all yours).</summary>
    public const int MinPrivateV4 = 8, MinPrivateV6 = 7;
    public const int MaxEntries = 500, MinNote = 3, MaxNote = 300;

    public sealed record Range(UInt128 First, UInt128 Last, string Cidr);

    /// <summary>Normalises <paramref name="text"/> (an address or CIDR) and says why it cannot be trusted, or null when it can.</summary>
    public static string? Check(string? text, string? note, out string cidr)
    {
        cidr = "";
        var t = (text ?? "").Trim();
        if (t.Length == 0) return "Enter an address or a range, for example 10.20.4.15 or 10.20.0.0/16.";
        if (t.Length > 64 || !IpMath.TryParseCidr(t, out var first, out var last, out var bits, out var norm)) return "That is not an IP address or range.";
        var v4 = IpMath.IsV4(first);
        var prefix = v4 ? bits - 96 : bits;
        var internalRange = IpMath.IsPrivate(first) && IpMath.IsPrivate(last) || IpMath.IsLoopback(first) && IpMath.IsLoopback(last);
        if (prefix == 0) return "Trusting every address would switch the security checks off.";
        if (internalRange)
        {
            if (prefix < (v4 ? MinPrivateV4 : MinPrivateV6)) return "That range is wider than any internal network.";
        }
        else if (prefix < (v4 ? MinPublicV4 : MinPublicV6))
            return $"A public range can be trusted up to /{(v4 ? MinPublicV4 : MinPublicV6)} (one data-centre network). Wider ranges belong to whole providers, where attackers can rent machines too.";
        var n = (note ?? "").Trim();
        if (n.Length < MinNote) return "Say why this address is trusted (for example \"backup server in the Pune office\"). It is kept in the audit trail.";
        if (n.Length > MaxNote) return $"Keep the reason under {MaxNote} characters.";
        if (n.Any(char.IsControl)) return "The reason may not contain control characters.";
        cidr = norm;
        return null;
    }

    public static List<Range> Ranges(IEnumerable<TrafficTrusted> rows) =>
        rows.Select(r => IpMath.TryParseCidr(r.Cidr, out var f, out var l, out _, out var n) ? new Range(f, l, n) : null).OfType<Range>().ToList();

    /// <summary>The trusted range covering <paramref name="addr"/>, or null.</summary>
    public static string? Covering(IReadOnlyList<Range> ranges, string? addr)
    {
        if (ranges.Count == 0 || !IpMath.TryParse(addr, out var v)) return null;
        foreach (var r in ranges) if (v >= r.First && v <= r.Last) return r.Cidr;
        return null;
    }

    /// <summary>Database traffic: drops findings whose address is trusted and recounts the summary.</summary>
    public static (List<ThreatDto> Threats, SecuritySummaryDto Summary) Apply(List<ThreatDto> threats, SecuritySummaryDto summary, IReadOnlyList<Range> ranges)
    {
        if (ranges.Count == 0) return (threats, summary);
        var kept = threats.Where(t => Covering(ranges, t.Addr) is null).ToList();
        if (kept.Count == threats.Count) return (threats, summary);
        var s = TrafficThreats.Summarize(kept, summary.FailedSignIns, summary.BaselineAvailable);
        s.Trusted = threats.Count - kept.Count;
        return (kept, s);
    }

    // ------------------------------------------------------------------ cache (read on every report; changes invalidate it)
    private static volatile List<Range>? _cache;
    private static DateTime _cacheAt;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<List<Range>> GetAsync(AppDbContext db, CancellationToken ct)
    {
        var c = _cache;
        if (c is not null && DateTime.UtcNow - _cacheAt < TimeSpan.FromSeconds(60)) return c;
        await Gate.WaitAsync(ct);
        try
        {
            c = _cache;
            if (c is not null && DateTime.UtcNow - _cacheAt < TimeSpan.FromSeconds(60)) return c;
            try { c = Ranges(await db.TrafficTrusted.AsNoTracking().ToListAsync(ct)); }
            catch (Microsoft.Data.SqlClient.SqlException) { c = new List<Range>(); }   // table not there yet (migration pending): trust nothing
            _cache = c; _cacheAt = DateTime.UtcNow;
            return c;
        }
        finally { Gate.Release(); }
    }

    public static void Invalidate() => _cache = null;
}
