using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>What kind of place a client address is. Decides how it is grouped and where it is drawn.</summary>
public enum PlaceKind
{
    /// <summary>Same machine as SQL Server (shared memory, named pipe, loopback).</summary>
    Local,
    /// <summary>A private or link-local address no named network covers.</summary>
    Private,
    /// <summary>Covered by a network an administrator named (wins over everything else).</summary>
    Network,
    /// <summary>A public address the GeoIP table placed in a country.</summary>
    Geo,
    /// <summary>A public address the GeoIP table could not place (or no table is loaded).</summary>
    Unknown,
}

/// <summary>Where one client address comes from.</summary>
public sealed record GeoPlace(PlaceKind Kind, string Key, string Label, string? Iso2, string? City, double? Lat, double? Lon, string? NetworkKind = null);

/// <summary>A named network, parsed.</summary>
public sealed record NamedNetwork(int Id, UInt128 First, UInt128 Last, int PrefixBits, string Cidr, string Label, string Kind, string? Iso2, string? City, double? Lat, double? Lon);

/// <summary>Address arithmetic: every address becomes a 128-bit number (IPv4 as ::ffff:a.b.c.d) so one code path serves both families.</summary>
public static class IpMath
{
    public static bool TryParse(string? text, out UInt128 value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        var pct = t.IndexOf('%');              // fe80::1%12: the zone does not matter here
        if (pct > 0) t = t[..pct];
        if (!IPAddress.TryParse(t, out var ip)) return false;
        value = ToNumber(ip);
        return true;
    }

    public static UInt128 ToNumber(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork) ip = ip.MapToIPv6();
        var b = ip.GetAddressBytes();
        UInt128 v = 0;
        foreach (var x in b) v = (v << 8) | x;
        return v;
    }

    public static bool IsV4(UInt128 v) => v >> 32 == 0xFFFF;

    /// <summary>Parses "10.0.0.0/8", "2001:db8::/32" or a single address. The base is masked, so "10.1.2.3/8" means 10.0.0.0/8.</summary>
    public static bool TryParseCidr(string? text, out UInt128 first, out UInt128 last, out int bits, out string normalized)
    {
        first = last = 0; bits = 0; normalized = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0].Trim(), out var ip)) return false;
        var v4 = ip.AddressFamily == AddressFamily.InterNetwork;
        var max = v4 ? 32 : 128;
        var prefix = max;
        if (parts.Length == 2 && (!int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix < 0 || prefix > max)) return false;
        bits = v4 ? prefix + 96 : prefix;
        var mask = bits == 0 ? UInt128.Zero : UInt128.MaxValue << (128 - bits);
        first = ToNumber(ip) & mask;
        last = first | ~mask;
        normalized = Format(first, v4) + "/" + prefix.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    public static string Format(UInt128 v, bool v4)
    {
        if (v4) return string.Join('.', new[] { (int)(v >> 24 & 0xFF), (int)(v >> 16 & 0xFF), (int)(v >> 8 & 0xFF), (int)(v & 0xFF) });
        var bytes = new byte[16];
        for (var i = 15; i >= 0; i--) { bytes[i] = (byte)(v & 0xFF); v >>= 8; }
        return new IPAddress(bytes).ToString();
    }

    private static readonly (UInt128 First, UInt128 Last)[] PrivateRanges = new[]
    {
        "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "169.254.0.0/16",   // RFC 1918, carrier-grade NAT, link-local
        "fc00::/7", "fe80::/10",                                                                // unique local, link-local
    }.Select(c => { TryParseCidr(c, out var f, out var l, out _, out _); return (f, l); }).ToArray();

    private static readonly (UInt128 First, UInt128 Last)[] LoopbackRanges = new[] { "127.0.0.0/8", "::1/128" }
        .Select(c => { TryParseCidr(c, out var f, out var l, out _, out _); return (f, l); }).ToArray();

    public static bool IsPrivate(UInt128 v) => PrivateRanges.Any(r => v >= r.First && v <= r.Last);
    public static bool IsLoopback(UInt128 v) => LoopbackRanges.Any(r => v >= r.First && v <= r.Last);
}

/// <summary>What the IP table knows about one address: its country, and with a city table also the city, region and coordinates.</summary>
public sealed record GeoHit(string Iso2, string? City, string? Region, double? Lat, double? Lon);

/// <summary>
/// An IP-range-to-place table read from a CSV: "first,last,country" (DB-IP country Lite; IP2Location LITE DB1 with integer
/// addresses) or the DB-IP city Lite layout "first,last,continent,country,region,city,latitude,longitude". A header line is
/// skipped and gzip is detected. Kept compact because the city file has millions of ranges: per address family a sorted array
/// of start addresses with a place index (-1 = a gap between ranges); IPv6 is kept per /64, finer than any IP-to-place table.
/// <see cref="ToBinary"/> stores that form, so the application database holds a few MB instead of the raw file and loading is
/// a copy, not a CSV parse.
/// </summary>
public sealed class GeoIpTable
{
    private static ReadOnlySpan<byte> Magic => "VAGEO2"u8;
    private readonly uint[] _v4;
    private readonly int[] _p4;
    private readonly ulong[] _v6;
    private readonly int[] _p6;
    // Places as parallel arrays (the city table has over half a million): country, city and region as indexes into shared name
    // lists, coordinates as float (NaN = none). A GeoHit is built only when asked for.
    private readonly PlaceSet _pl;

    private sealed class PlaceSet
    {
        public string[] Codes = Array.Empty<string>();
        public string[] Names = Array.Empty<string>();
        public ushort[] Iso = Array.Empty<ushort>();
        public int[] City = Array.Empty<int>();
        public int[] Region = Array.Empty<int>();
        public float[] Lat = Array.Empty<float>();
        public float[] Lon = Array.Empty<float>();

        public GeoHit Hit(int i) => new(Codes[Iso[i]], City[i] < 0 ? null : Names[City[i]], Region[i] < 0 ? null : Names[Region[i]],
            float.IsNaN(Lat[i]) ? null : Math.Round((double)Lat[i], 4), float.IsNaN(Lon[i]) ? null : Math.Round((double)Lon[i], 4));
    }

    private GeoIpTable(uint[] v4, int[] p4, ulong[] v6, int[] p6, PlaceSet places, int count, bool cities)
    {
        _v4 = v4; _p4 = p4; _v6 = v6; _p6 = p6; _pl = places; Count = count; HasCities = cities;
    }

    /// <summary>Ranges read from the file.</summary>
    public int Count { get; }
    /// <summary>The table places addresses in cities with coordinates, not only in countries.</summary>
    public bool HasCities { get; }
    /// <summary>Distinct places (countries, or cities) the table knows.</summary>
    public int Places => _pl.Iso.Length;
    /// <summary>Start points kept per family (for the size check in the tests).</summary>
    internal (int V4, int V6) Entries => (_v4.Length, _v6.Length);

    public static GeoIpTable Empty { get; } = new(Array.Empty<uint>(), Array.Empty<int>(), Array.Empty<ulong>(), Array.Empty<int>(), new PlaceSet(), 0, false);

    public static bool IsGzip(ReadOnlySpan<byte> b) => b.Length > 2 && b[0] == 0x1F && b[1] == 0x8B;

    /// <summary>Most bytes a compressed table may expand to (the DB-IP city table is well under 1 GB): a gzip bomb stops here, not at the server's memory.</summary>
    internal const long MaxExpandedBytes = 1_500_000_000;
    /// <summary>Longest CSV line accepted, and most ranges in a table (the city table has about 7.5 million).</summary>
    internal const int MaxLineChars = 4096, MaxRanges = 20_000_000;

    private static Stream Open(byte[] content)
    {
        var raw = new MemoryStream(content, writable: false);
        return IsGzip(content) ? new CappedStream(new GZipStream(raw, CompressionMode.Decompress), MaxExpandedBytes) : raw;
    }

    /// <summary>Read-only stream that refuses to give more than a fixed number of bytes.</summary>
    private sealed class CappedStream(Stream inner, long max) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            _read += n;
            if (_read > max) throw new InvalidDataException("The IP table expands to more than " + (max / 1_000_000) + " MB when unpacked, which is not a real IP table.");
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>ReadLine that refuses a line longer than <see cref="MaxLineChars"/> (one huge line would otherwise be built in memory first).</summary>
    internal static string? ReadLineCapped(TextReader r)
    {
        var sb = new StringBuilder(128);
        int c;
        while ((c = r.Read()) >= 0)
        {
            if (c == '\n') return sb.ToString();
            if (c == '\r') { if (r.Peek() == '\n') r.Read(); return sb.ToString(); }
            if (sb.Length >= MaxLineChars) throw new InvalidDataException("A line of the IP table is longer than " + MaxLineChars + " characters, which is not a real IP table.");
            sb.Append((char)c);
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    /// <summary>Reads a stored table (<see cref="ToBinary"/>) or a CSV, plain or gzip-compressed.</summary>
    public static GeoIpTable Load(byte[] content)
    {
        var head = new byte[Magic.Length];
        using (var peek = Open(content))
        {
            var n = 0;
            while (n < head.Length && peek.Read(head, n, head.Length - n) is var r and > 0) n += r;
            if (n == head.Length && head.AsSpan().SequenceEqual(Magic))
            {
                using var reader = new BinaryReader(peek, Encoding.UTF8);
                return ReadBinary(reader);
            }
        }
        using var s = Open(content);
        using var text = new StreamReader(s, Encoding.UTF8);
        return Load(text);
    }

    public static GeoIpTable Load(TextReader reader)
    {
        var v4 = new List<(uint S, uint E, int P)>(1 << 16);
        var v6 = new List<(ulong S, ulong E, int P)>(1 << 14);
        var codes = new List<string>(); var codeIx = new Dictionary<string, ushort>(StringComparer.Ordinal);
        var names = new List<string>(); var nameIx = new Dictionary<string, int>(StringComparer.Ordinal);
        var pIso = new List<ushort>(); var pCity = new List<int>(); var pRegion = new List<int>(); var pLat = new List<float>(); var pLon = new List<float>();
        var index = new Dictionary<(ushort, int, int, int, int), int>();
        int Name(string? n)
        {
            if (n is null) return -1;
            if (!nameIx.TryGetValue(n, out var i)) { i = names.Count; names.Add(n); nameIx[n] = i; }
            return i;
        }
        var cities = false;
        var count = 0;
        string? line;
        while ((line = ReadLineCapped(reader)) is not null)
        {
            if (line.Length == 0) continue;
            if (v4.Count + v6.Count >= MaxRanges) throw new InvalidDataException("The IP table has more than " + MaxRanges + " ranges, which is not a real IP table.");
            var cols = SplitCsv(line, 8);
            if (cols.Count < 3 || !TryAddress(cols[0], out var f) || !TryAddress(cols[1], out var l) || l < f) continue;   // header or junk
            string cc; string? city = null, region = null; double? lat = null, lon = null;
            if (cols.Count >= 8 && IsCountry(cols[3].Trim()) && TryCoord(cols[6], out var la) && TryCoord(cols[7], out var lo))
            {
                cc = cols[3].Trim().ToUpperInvariant();
                city = NullIfBlank(cols[5]); region = NullIfBlank(cols[4]);
                if (city is not null || la != 0 || lo != 0) { lat = Math.Round(la, 4); lon = Math.Round(lo, 4); cities = true; }   // 4 decimals = about 11 m, what is stored
            }
            else if (IsCountry(cols[2].Trim())) cc = cols[2].Trim().ToUpperInvariant();
            else continue;
            if (cc == "ZZ") continue;   // ZZ = reserved / unknown
            if (!codeIx.TryGetValue(cc, out var ci)) { ci = (ushort)codes.Count; codes.Add(cc); codeIx[cc] = ci; }
            var ni = Name(city); var ri = Name(region);
            var key = (ci, ni, ri, lat is { } a ? (int)Math.Round(a * 1e4) : int.MinValue, lon is { } b ? (int)Math.Round(b * 1e4) : int.MinValue);
            if (!index.TryGetValue(key, out var pi))
            {
                pi = pIso.Count; index[key] = pi;
                pIso.Add(ci); pCity.Add(ni); pRegion.Add(ri); pLat.Add(lat is { } x ? (float)x : float.NaN); pLon.Add(lon is { } y ? (float)y : float.NaN);
            }
            count++;
            if (IpMath.IsV4(f) && IpMath.IsV4(l)) v4.Add(((uint)(f & uint.MaxValue), (uint)(l & uint.MaxValue), pi));
            else v6.Add(((ulong)(f >> 64), (ulong)(l >> 64), pi));
        }
        var (s4, p4) = Compact(v4);
        var (s6, p6) = Compact(v6);
        var pl = new PlaceSet { Codes = codes.ToArray(), Names = names.ToArray(), Iso = pIso.ToArray(), City = pCity.ToArray(), Region = pRegion.ToArray(), Lat = pLat.ToArray(), Lon = pLon.ToArray() };
        return new GeoIpTable(s4, p4, s6, p6, pl, count, cities);
    }

    /// <summary>Sorted, non-overlapping start points: a later row wins from its own start, gaps become -1, neighbours with the same place merge.</summary>
    private static (T[] Starts, int[] Places) Compact<T>(List<(T S, T E, int P)> rows) where T : struct, IBinaryInteger<T>, IMinMaxValue<T>
    {
        for (var i = 1; i < rows.Count; i++)
            if (rows[i].S < rows[i - 1].S) { rows.Sort((a, b) => a.S.CompareTo(b.S)); break; }
        var starts = new List<T>(rows.Count);
        var places = new List<int>(rows.Count);
        void Push(T s, int p)
        {
            if (starts.Count > 0 && starts[^1] == s) { places[^1] = p; return; }
            if (places.Count > 0 && places[^1] == p) return;
            starts.Add(s); places.Add(p);
        }
        var open = false;
        var end = T.Zero;
        foreach (var (s, e, p) in rows)
        {
            if (open && end != T.MaxValue && s > end + T.One) Push(end + T.One, -1);
            Push(s, p);
            end = open && end > e ? end : e;
            open = true;
        }
        if (open && end != T.MaxValue) Push(end + T.One, -1);
        return (starts.ToArray(), places.ToArray());
    }

    private static bool IsCountry(string cc) => cc.Length == 2 && char.IsAsciiLetter(cc[0]) && char.IsAsciiLetter(cc[1]);
    private static string? NullIfBlank(string s) { s = s.Trim(); return s.Length == 0 ? null : s; }
    private static bool TryCoord(string s, out double v) => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v) && Math.Abs(v) <= 180;

    /// <summary>"1.2.3.4", "2001:db8::", or an IPv4 integer ("16777216").</summary>
    private static bool TryAddress(string s, out UInt128 v)
    {
        s = s.Trim();
        if (s.Length > 0 && s.All(char.IsAsciiDigit) && ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= uint.MaxValue)
        {
            v = ((UInt128)0xFFFF << 32) | n;
            return true;
        }
        return IpMath.TryParse(s, out v);
    }

    private static List<string> SplitCsv(string line, int max)
    {
        var cols = new List<string>(max);
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (ch == ',' && !quoted)
            {
                cols.Add(sb.ToString()); sb.Clear();
                if (cols.Count == max) return cols;
                continue;
            }
            sb.Append(ch);
        }
        cols.Add(sb.ToString());
        return cols;
    }

    private static int Search<T>(T[] starts, T key) where T : IComparable<T>
    {
        int lo = 0, hi = starts.Length - 1, found = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (starts[mid].CompareTo(key) <= 0) { found = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return found;
    }

    /// <summary>The place of an address, or null when no range holds it.</summary>
    public GeoHit? Find(UInt128 v)
    {
        int p;
        if (IpMath.IsV4(v)) { var i = Search(_v4, (uint)(v & uint.MaxValue)); p = i < 0 ? -1 : _p4[i]; }
        else { var i = Search(_v6, (ulong)(v >> 64)); p = i < 0 ? -1 : _p6[i]; }
        return p < 0 ? null : _pl.Hit(p);
    }

    /// <summary>The country code of an address, or null when no range holds it.</summary>
    public string? Lookup(UInt128 v) => Find(v)?.Iso2;

    /// <summary>The table in its stored form (gzip-compressed).</summary>
    public byte[] ToBinary()
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var w = new BinaryWriter(gz, Encoding.UTF8))
        {
            w.Write(Magic);
            w.Write(HasCities); w.Write(Count);
            w.Write(_pl.Codes.Length); foreach (var c in _pl.Codes) w.Write(c);
            w.Write(_pl.Names.Length); foreach (var n in _pl.Names) w.Write(n);
            w.Write(_pl.Iso.Length);
            w.Write(MemoryMarshal.AsBytes(_pl.Iso.AsSpan())); w.Write(MemoryMarshal.AsBytes(_pl.City.AsSpan())); w.Write(MemoryMarshal.AsBytes(_pl.Region.AsSpan()));
            w.Write(MemoryMarshal.AsBytes(_pl.Lat.AsSpan())); w.Write(MemoryMarshal.AsBytes(_pl.Lon.AsSpan()));
            w.Write(_v4.Length); w.Write(MemoryMarshal.AsBytes(_v4.AsSpan())); w.Write(MemoryMarshal.AsBytes(_p4.AsSpan()));
            w.Write(_v6.Length); w.Write(MemoryMarshal.AsBytes(_v6.AsSpan())); w.Write(MemoryMarshal.AsBytes(_p6.AsSpan()));
        }
        return ms.ToArray();
    }

    private static GeoIpTable ReadBinary(BinaryReader r)
    {
        var cities = r.ReadBoolean(); var count = r.ReadInt32();
        var codes = new string[Len(r)]; for (var i = 0; i < codes.Length; i++) codes[i] = r.ReadString();
        var names = new string[Len(r)]; for (var i = 0; i < names.Length; i++) names[i] = r.ReadString();
        var n = Len(r);
        var pl = new PlaceSet { Codes = codes, Names = names, Iso = new ushort[n], City = new int[n], Region = new int[n], Lat = new float[n], Lon = new float[n] };
        Fill(r, MemoryMarshal.AsBytes(pl.Iso.AsSpan())); Fill(r, MemoryMarshal.AsBytes(pl.City.AsSpan())); Fill(r, MemoryMarshal.AsBytes(pl.Region.AsSpan()));
        Fill(r, MemoryMarshal.AsBytes(pl.Lat.AsSpan())); Fill(r, MemoryMarshal.AsBytes(pl.Lon.AsSpan()));
        for (var i = 0; i < n; i++)
            if (pl.Iso[i] >= codes.Length || pl.City[i] >= names.Length || pl.Region[i] >= names.Length || pl.City[i] < -1 || pl.Region[i] < -1)
                throw new InvalidDataException("The stored IP table is damaged.");
        var v4 = new uint[Len(r)]; var p4 = new int[v4.Length]; Fill(r, MemoryMarshal.AsBytes(v4.AsSpan())); Fill(r, MemoryMarshal.AsBytes(p4.AsSpan()));
        var v6 = new ulong[Len(r)]; var p6 = new int[v6.Length]; Fill(r, MemoryMarshal.AsBytes(v6.AsSpan())); Fill(r, MemoryMarshal.AsBytes(p6.AsSpan()));
        foreach (var p in p4) if (p >= n) throw new InvalidDataException("The stored IP table is damaged.");
        foreach (var p in p6) if (p >= n) throw new InvalidDataException("The stored IP table is damaged.");
        return new GeoIpTable(v4, p4, v6, p6, pl, count, cities);
    }

    private static int Len(BinaryReader r) { var n = r.ReadInt32(); return n is < 0 or > MaxRanges ? throw new InvalidDataException("The stored IP table is damaged.") : n; }

    private static void Fill(BinaryReader r, Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            var got = r.Read(buffer);
            if (got <= 0) throw new InvalidDataException("The stored IP table is cut short.");
            buffer = buffer[got..];
        }
    }
}

/// <summary>Turns a client address into a place. Pure (the tables are passed in), so the rules are unit-tested.</summary>
public static class PlaceResolver
{
    public const string LocalKey = "local";
    public const string PrivateKey = "private";
    public const string UnknownKey = "unknown";
    public const string HiddenKey = "hidden";

    /// <summary>A public address on the internet (placed by the IP table or not), as opposed to this machine, private and named networks.</summary>
    public static bool IsInternet(GeoPlace p) => p.Kind == PlaceKind.Geo || p.Kind == PlaceKind.Unknown && p.Key == UnknownKey;

    public static GeoPlace Resolve(string? clientAddr, IReadOnlyList<NamedNetwork> networks, GeoIpTable geo)
    {
        var a = (clientAddr ?? "").Trim();
        if (a.Length == 0 || a.StartsWith('<'))   // <local machine> (shared memory), <named pipe>
            return new GeoPlace(PlaceKind.Local, LocalKey, "Same machine as the server", null, null, null, null);
        if (!IpMath.TryParse(a, out var v))
            return new GeoPlace(PlaceKind.Unknown, UnknownKey, "Unknown location", null, null, null, null);
        // 0.0.0.0 / :: is what some platforms report when the address is hidden (proxied connections, some Azure paths).
        if (v == 0 || v == ((UInt128)0xFFFF << 32))
            return new GeoPlace(PlaceKind.Unknown, HiddenKey, "Address not reported (0.0.0.0)", null, null, null, null);

        // The most specific named network wins, also over loopback and private ranges (people name their own subnets).
        NamedNetwork? best = null;
        foreach (var n in networks)
            if (v >= n.First && v <= n.Last && (best is null || n.PrefixBits > best.PrefixBits)) best = n;
        if (best is not null)
            return new GeoPlace(PlaceKind.Network, "net:" + best.Id.ToString(CultureInfo.InvariantCulture), best.Label, best.Iso2, best.City, best.Lat, best.Lon, best.Kind);

        if (IpMath.IsLoopback(v)) return new GeoPlace(PlaceKind.Local, LocalKey, "Same machine as the server", null, null, null, null);
        if (IpMath.IsPrivate(v)) return new GeoPlace(PlaceKind.Private, PrivateKey, "Private network (name it under Networks)", null, null, null, null);
        var hit = geo.Find(v);
        if (hit is null) return new GeoPlace(PlaceKind.Unknown, UnknownKey, "Unknown location", null, null, null, null);
        // A city table gives the city and its coordinates (where the provider puts the address block, not a street address).
        if (hit.City is { } city && hit.Lat is not null && hit.Lon is not null)
            return new GeoPlace(PlaceKind.Geo, "city:" + hit.Iso2 + ":" + (hit.Region ?? "") + ":" + city, hit.Region is { } r && r != city ? city + ", " + r : city, hit.Iso2, city, hit.Lat, hit.Lon);
        return new GeoPlace(PlaceKind.Geo, "cc:" + hit.Iso2, hit.Iso2, hit.Iso2, null, hit.Lat, hit.Lon);
    }

    public static List<NamedNetwork> Parse(IEnumerable<Data.TrafficNetwork> rows)
    {
        var list = new List<NamedNetwork>();
        foreach (var r in rows)
            if (IpMath.TryParseCidr(r.Cidr, out var f, out var l, out var bits, out var norm))
                list.Add(new NamedNetwork(r.Id, f, l, bits, norm, r.Label, r.Kind, r.CountryIso2, r.City, r.Lat, r.Lon));
        return list;
    }
}
