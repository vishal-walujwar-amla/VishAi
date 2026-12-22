using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Traffic;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

public class TrafficIpTests
{
    [Theory]
    [InlineData("10.1.2.3/8", "10.0.0.0/8")]
    [InlineData("192.168.10.7", "192.168.10.7/32")]
    [InlineData(" 172.16.0.0/12 ", "172.16.0.0/12")]
    [InlineData("2001:db8::1/32", "2001:db8::/32")]
    public void Cidr_is_normalised(string input, string expected)
    {
        Assert.True(IpMath.TryParseCidr(input, out _, out _, out _, out var norm));
        Assert.Equal(expected, norm);
    }

    [Theory]
    [InlineData("")]
    [InlineData("10.0.0.0/33")]
    [InlineData("not an address")]
    [InlineData("10.0.0.0/8/1")]
    [InlineData("2001:db8::/129")]
    public void Bad_cidr_is_refused(string input) => Assert.False(IpMath.TryParseCidr(input, out _, out _, out _, out _));

    private static GeoIpTable Table(string csv) => GeoIpTable.Load(new StringReader(csv));

    [Fact]
    public void Geo_table_reads_text_and_integer_ranges_skips_headers_and_reserved()
    {
        var t = Table("ip_start,ip_end,country\n0.0.0.0,0.255.255.255,ZZ\n1.0.0.0,1.0.0.255,AU\n\"16777472\",\"16778239\",\"CN\",\"China\"\n2001:200::,2001:200:ffff:ffff:ffff:ffff:ffff:ffff,jp\n");
        Assert.Equal(3, t.Count);
        IpMath.TryParse("1.0.0.7", out var au); Assert.Equal("AU", t.Lookup(au));
        IpMath.TryParse("1.0.1.9", out var cn); Assert.Equal("CN", t.Lookup(cn));           // 16777472 = 1.0.1.0
        IpMath.TryParse("2001:200::5", out var jp); Assert.Equal("JP", t.Lookup(jp));
        IpMath.TryParse("0.1.2.3", out var zz); Assert.Null(t.Lookup(zz));                     // reserved range dropped
        IpMath.TryParse("1.0.4.1", out var gap); Assert.Null(t.Lookup(gap));                   // between ranges
    }

    [Fact]
    public void Geo_table_reads_gzip()
    {
        var csv = "1.0.0.0,1.0.0.255,AU\n8.8.8.0,8.8.8.255,US\n";
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(Encoding.UTF8.GetBytes(csv));
        var t = GeoIpTable.Load(ms.ToArray());
        IpMath.TryParse("8.8.8.8", out var v);
        Assert.Equal("US", t.Lookup(v));
    }

    private const string CityCsv =
        "0.0.0.0,0.255.255.255,ZZ,ZZ,,,0,0\n" +
        "1.0.0.0,1.0.0.255,OC,AU,Queensland,\"South Brisbane\",-27.4767,153.017\n" +
        "1.0.1.0,1.0.3.255,AS,CN,Fujian,Wenquan,26.0998,119.297\n" +
        "1.0.4.0,1.0.7.255,AS,CN,Fujian,Wenquan,26.0998,119.297\n" +       // same place as the row before: merged
        "8.8.8.0,8.8.8.255,NA,US,California,\"Mountain View\",37.4223,-122.085\n" +
        "2001:200::,2001:200:ffff:ffff:ffff:ffff:ffff:ffff,AS,JP,Tokyo,Tokyo,35.6895,139.692\n";

    [Fact]
    public void A_city_table_places_addresses_in_cities_with_coordinates_and_never_uses_the_continent_as_country()
    {
        var t = Table(CityCsv);
        Assert.True(t.HasCities);
        Assert.Equal(5, t.Count);
        Assert.Equal(4, t.Places);
        IpMath.TryParse("1.0.0.9", out var au);
        var hit = t.Find(au)!;
        Assert.Equal(("AU", "South Brisbane", "Queensland"), (hit.Iso2, hit.City, hit.Region));
        Assert.Equal(-27.4767, hit.Lat!.Value, 4);
        IpMath.TryParse("1.0.6.1", out var cn); Assert.Equal("Wenquan", t.Find(cn)!.City);
        IpMath.TryParse("2001:200:1::9", out var jp); Assert.Equal("JP", t.Lookup(jp));
        IpMath.TryParse("1.0.8.0", out var gap); Assert.Null(t.Find(gap));
        IpMath.TryParse("8.8.9.0", out var after); Assert.Null(t.Find(after));

        var p = PlaceResolver.Resolve("8.8.8.8", new List<NamedNetwork>(), t);
        Assert.Equal(PlaceKind.Geo, p.Kind);
        Assert.Equal("Mountain View, California", p.Label);
        Assert.Equal("US", p.Iso2);
        Assert.Equal(-122.085, p.Lon!.Value, 3);
        Assert.StartsWith("city:US:", p.Key);
    }

    [Fact]
    public void The_stored_form_reads_back_the_same_and_is_gzip()
    {
        foreach (var csv in new[] { CityCsv, "1.0.0.0,1.0.0.255,AU\n8.8.8.0,8.8.8.255,US\n2001:200::,2001:200:ffff:ffff:ffff:ffff:ffff:ffff,JP\n" })
        {
            var t = Table(csv);
            var bin = t.ToBinary();
            Assert.True(GeoIpTable.IsGzip(bin));
            var back = GeoIpTable.Load(bin);
            Assert.Equal((t.Count, t.Places, t.HasCities), (back.Count, back.Places, back.HasCities));
            foreach (var a in new[] { "1.0.0.1", "8.8.8.8", "2001:200::1", "9.9.9.9", "1.0.2.5" })
            {
                IpMath.TryParse(a, out var v);
                Assert.Equal(t.Find(v), back.Find(v));
            }
        }
    }

    [Fact]
    public void A_damaged_stored_table_is_refused()
    {
        var bin = Table(CityCsv).ToBinary();
        using var raw = new MemoryStream();
        using (var gz = new GZipStream(new MemoryStream(bin), CompressionMode.Decompress)) gz.CopyTo(raw);
        var cut = raw.ToArray()[..(int)(raw.Length - 9)];
        Assert.Throws<InvalidDataException>(() => GeoIpTable.Load(cut));
    }

    /// <summary>
    /// The real DB-IP files (set VISHAI_GEO_DIR to a folder holding dbip-city-lite.csv.gz / dbip-country-lite.csv.gz): parse time,
    /// memory, stored size and a few known addresses. Skipped otherwise; the numbers go to the test output.
    /// </summary>
    [Fact]
    public void The_real_db_ip_files_load_in_reasonable_time_and_memory()
    {
        var dir = Environment.GetEnvironmentVariable("VISHAI_GEO_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        foreach (var name in new[] { "dbip-country-lite.csv.gz", "dbip-city-lite.csv.gz" })
        {
            var file = Path.Combine(dir, name);
            if (!File.Exists(file)) continue;
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var before = GC.GetTotalMemory(true);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var t = GeoIpTable.Load(File.ReadAllBytes(file));
            var parse = sw.ElapsedMilliseconds;
            var held = GC.GetTotalMemory(true) - before;
            sw.Restart();
            var bin = t.ToBinary();
            var write = sw.ElapsedMilliseconds;
            sw.Restart();
            var back = GeoIpTable.Load(bin);
            var load = sw.ElapsedMilliseconds;
            IpMath.TryParse("8.8.8.8", out var g); IpMath.TryParse("81.2.69.160", out var gb); IpMath.TryParse("2a00:1450:4001::1", out var g6);
            Assert.Equal("US", back.Lookup(g)); Assert.Equal("GB", back.Lookup(gb)); Assert.NotNull(back.Lookup(g6));
            Assert.Equal(t.Find(gb), back.Find(gb));
            File.WriteAllText(Path.Combine(dir, name + ".stats.txt"),
                $"{name}: {t.Count:N0} ranges, entries v4 {t.Entries.V4:N0} v6 {t.Entries.V6:N0}, {t.Places:N0} places, cities {t.HasCities}; parse {parse} ms, held {held / 1048576.0:N1} MB; stored {bin.Length / 1048576.0:N1} MB (write {write} ms, load {load} ms); 8.8.8.8 = {back.Find(g)}; 81.2.69.160 = {back.Find(gb)}");
        }
    }

    private static readonly GeoIpTable Geo = Table("8.8.8.0,8.8.8.255,US\n81.2.69.0,81.2.69.255,GB\n");

    [Theory]
    [InlineData("<local machine>", PlaceKind.Local)]
    [InlineData("<named pipe>", PlaceKind.Local)]
    [InlineData("", PlaceKind.Local)]
    [InlineData("127.0.0.1", PlaceKind.Local)]
    [InlineData("::1", PlaceKind.Local)]
    [InlineData("10.4.5.6", PlaceKind.Private)]
    [InlineData("172.20.1.1", PlaceKind.Private)]
    [InlineData("192.168.1.10", PlaceKind.Private)]
    [InlineData("100.64.0.9", PlaceKind.Private)]
    [InlineData("fd00::1", PlaceKind.Private)]
    [InlineData("8.8.8.8", PlaceKind.Geo)]
    [InlineData("::ffff:8.8.8.8", PlaceKind.Geo)]
    [InlineData("9.9.9.9", PlaceKind.Unknown)]
    public void Addresses_are_classified(string addr, PlaceKind kind) => Assert.Equal(kind, PlaceResolver.Resolve(addr, new List<NamedNetwork>(), Geo).Kind);

    [Fact]
    public void Most_specific_named_network_wins_over_geo_and_private()
    {
        var nets = PlaceResolver.Parse(new[]
        {
            new TrafficNetwork { Id = 1, Cidr = "10.0.0.0/8", Label = "Corporate", Kind = "office" },
            new TrafficNetwork { Id = 2, Cidr = "10.20.0.0/16", Label = "Web tier", Kind = "app", CountryIso2 = "US", Lat = 37.4, Lon = -79.8 },
            new TrafficNetwork { Id = 3, Cidr = "8.8.8.0/24", Label = "Partner", Kind = "partner" },
            new TrafficNetwork { Id = 4, Cidr = "garbage", Label = "ignored", Kind = "other" },
        });
        Assert.Equal(3, nets.Count);
        var web = PlaceResolver.Resolve("10.20.3.4", nets, Geo);
        Assert.Equal(PlaceKind.Network, web.Kind); Assert.Equal("net:2", web.Key); Assert.Equal("US", web.Iso2); Assert.Equal(37.4, web.Lat);
        Assert.Equal("net:1", PlaceResolver.Resolve("10.9.9.9", nets, Geo).Key);
        Assert.Equal("Partner", PlaceResolver.Resolve("8.8.8.8", nets, Geo).Label);
        Assert.Equal("cc:GB", PlaceResolver.Resolve("81.2.69.160", nets, Geo).Key);
    }

    [Theory]
    [InlineData("tcp:myserver.database.windows.net,1433", "myserver.database.windows.net")]
    [InlineData(@"BOX01\SQL2019", "BOX01")]
    [InlineData("10.0.0.5,14330", "10.0.0.5")]
    [InlineData("[2001:db8::1],1433", "2001:db8::1")]
    [InlineData("(localdb)\\MSSQLLocalDB", "(localdb)")]
    public void Host_of_a_data_source(string ds, string host) => Assert.Equal(host, TrafficPlaces.HostOf(ds));
}

public class TrafficAccumulatorTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 10, 0, 10, DateTimeKind.Utc);

    private static TrafficConn C(int sid, long login, int age, long pin, long pout, long cpu = 0, string addr = "10.0.0.1", string prog = "App", string db = "Shop", bool running = false) =>
        new(sid, login, age, addr, "web01", prog, "app_user", db, pin, pout, 4096, cpu, 0, 0, running);

    [Fact]
    public void First_poll_is_a_baseline_then_differences_count()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        Assert.Empty(acc.Apply(1, new[] { C(51, 1, 3600, 1000, 2000, 500) }, T0));
        acc.Apply(1, new[] { C(51, 1, 3630, 1010, 2030, 520) }, T0.AddSeconds(30));
        var row = Assert.Single(acc.Snapshot());
        Assert.Equal(10, row.PacketsIn); Assert.Equal(30, row.PacketsOut); Assert.Equal(20, row.CpuMs);
        Assert.Equal(10 * 4096, row.BytesIn);
        Assert.Equal(0, row.Connects);
        Assert.Equal(2, row.Samples);
    }

    [Fact]
    public void A_new_session_counts_in_full_and_as_a_connect_an_old_unknown_one_does_not()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        acc.Apply(1, Array.Empty<TrafficConn>(), T0);
        acc.Apply(1, new[] { C(60, 7, 12, 5, 9, 40), C(61, 8, 9000, 777, 888, 999, addr: "10.0.0.2") }, T0.AddSeconds(30));
        var rows = acc.Snapshot().ToDictionary(r => r.ClientAddr);
        Assert.Equal(5, rows["10.0.0.1"].PacketsIn); Assert.Equal(1, rows["10.0.0.1"].Connects); Assert.Equal(40, rows["10.0.0.1"].CpuMs);
        Assert.Equal(0, rows["10.0.0.2"].PacketsIn); Assert.Equal(0, rows["10.0.0.2"].Connects);
    }

    [Fact]
    public void A_reused_session_id_with_a_new_login_time_is_a_new_session()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        acc.Apply(1, new[] { C(70, 1, 100, 500, 500) }, T0);
        acc.Apply(1, new[] { C(70, 2, 5, 3, 4) }, T0.AddSeconds(30));
        var row = Assert.Single(acc.Snapshot());
        Assert.Equal(3, row.PacketsIn); Assert.Equal(1, row.Connects);
    }

    [Fact]
    public void A_counter_going_down_counts_zero()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        acc.Apply(1, new[] { C(51, 1, 100, 100, 100, 100) }, T0);
        acc.Apply(1, new[] { C(51, 1, 130, 90, 150, 50) }, T0.AddSeconds(30));
        var row = Assert.Single(acc.Snapshot());
        Assert.Equal(0, row.PacketsIn); Assert.Equal(50, row.PacketsOut); Assert.Equal(0, row.CpuMs);
    }

    [Fact]
    public void Buckets_close_when_a_poll_falls_into_the_next_one()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        acc.Apply(1, new[] { C(51, 1, 100, 0, 0) }, T0);
        acc.Apply(1, new[] { C(51, 1, 130, 10, 10) }, T0.AddMinutes(2));
        var closed = acc.Apply(1, new[] { C(51, 1, 400, 25, 25) }, T0.AddMinutes(5));
        var row = Assert.Single(closed);
        Assert.Equal(new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc), row.BucketUtc);
        Assert.Equal(10, row.PacketsIn);
        var open = Assert.Single(acc.Snapshot());
        Assert.Equal(new DateTime(2026, 12, 10, 10, 5, 0, DateTimeKind.Utc), open.BucketUtc);
        Assert.Equal(15, open.PacketsIn);
        Assert.Single(acc.FlushAll());
        Assert.Empty(acc.Snapshot());
    }

    [Fact]
    public void Peak_sessions_and_active_are_maxima_per_poll()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        acc.Apply(1, new[] { C(51, 1, 100, 0, 0), C(52, 2, 100, 0, 0, running: true), C(53, 3, 100, 0, 0, running: true) }, T0);
        acc.Apply(1, new[] { C(51, 1, 130, 0, 0) }, T0.AddSeconds(30));
        var row = Assert.Single(acc.Snapshot());
        Assert.Equal(3, row.Sessions); Assert.Equal(2, row.Active);
    }

    [Fact]
    public void A_failed_poll_takes_a_new_baseline()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        acc.Apply(1, new[] { C(51, 1, 100, 100, 100) }, T0);
        acc.MarkFailed(1);
        acc.Apply(1, new[] { C(51, 1, 400, 900, 900) }, T0.AddSeconds(60));
        Assert.Equal(0, Assert.Single(acc.Snapshot()).PacketsIn);
    }

    [Fact]
    public void Servers_no_longer_monitored_are_handed_out_and_dropped()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        acc.Apply(1, new[] { C(51, 1, 100, 0, 0) }, T0);
        acc.Apply(2, new[] { C(51, 1, 100, 0, 0) }, T0);
        var out1 = acc.RetainOnly(new HashSet<int> { 2 });
        Assert.All(out1, r => Assert.Equal(1, r.TargetId));
        Assert.All(acc.Snapshot(), r => Assert.Equal(2, r.TargetId));
    }
}

public class TrafficReportTests
{
    private static readonly DateTime From = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly GeoIpTable Geo = GeoIpTable.Load(new StringReader("8.8.8.0,8.8.8.255,US\n81.2.69.0,81.2.69.255,GB\n"));

    private static TrafficRow R(int target, int minute, string addr, long req, string db = "Shop", string prog = "App", int sessions = 1) =>
        new(target, From.AddMinutes(minute), addr, "h-" + addr, prog, "u", db, req, req * 2, req * 4096, req * 8192, req, req * 10, 0, 1, sessions, 0);

    private static TrafficReportDto Build(IEnumerable<TrafficRow> rows, bool external = false) =>
        TrafficReport.Build(rows.ToList(), a => PlaceResolver.Resolve(a, new List<NamedNetwork>(), Geo), TrafficRange.Of("24h"), From, From.AddHours(24), external);

    [Fact]
    public void Groups_by_country_source_server_and_database()
    {
        var d = Build(new[]
        {
            R(1, 0, "8.8.8.8", 100), R(1, 60, "8.8.8.9", 50), R(2, 0, "81.2.69.1", 30, db: "Hr"), R(1, 0, "10.0.0.5", 20), R(1, 0, "<local machine>", 5), R(1, 0, "9.9.9.9", 1),
        });
        Assert.Equal(206, d.Totals.Req);
        Assert.Equal(412, d.Totals.Resp);
        var countries = d.Countries.ToDictionary(c => c.Key, c => c.Totals.Req);
        Assert.Equal(150, countries["US"]); Assert.Equal(30, countries["GB"]); Assert.Equal(25, countries[TrafficReport.InternalGroup]); Assert.Equal(1, countries[TrafficReport.UnknownGroup]);
        Assert.Equal("US", d.Countries[0].Key);
        Assert.Equal(2, d.Sources.Single(s => s.Key == "cc:US").Clients);
        Assert.Equal(new[] { "1", "2" }, d.Servers.Select(s => s.Key).OrderBy(x => x));
        Assert.Contains(d.Flows, f => f.Source == "cc:GB" && f.TargetId == 2 && f.Database == "Hr" && f.Totals.Req == 30);
        Assert.Equal(6, d.Clients);
    }

    [Fact]
    public void External_only_drops_same_machine_and_private_addresses()
    {
        var d = Build(new[] { R(1, 0, "8.8.8.8", 100), R(1, 0, "10.0.0.5", 20), R(1, 0, "<local machine>", 5), R(1, 0, "9.9.9.9", 1) }, external: true);
        Assert.Equal(101, d.Totals.Req);
        Assert.DoesNotContain(d.Countries, c => c.Key == TrafficReport.InternalGroup);
    }

    [Fact]
    public void Timeline_has_one_point_per_step_and_country_and_peak_sessions_sum_within_a_step()
    {
        var d = Build(new[] { R(1, 0, "8.8.8.8", 10, sessions: 3), R(1, 0, "8.8.8.9", 5, sessions: 2), R(1, 60, "8.8.8.8", 7, sessions: 1) });
        Assert.Equal(2, d.Timeline.Count);
        Assert.Equal(15, d.Timeline[0].Req);
        Assert.Equal(5, d.Totals.Sessions);
    }

    [Fact]
    public void Open_buckets_merge_with_stored_rows_of_the_same_step()
    {
        var stored = R(1, 0, "8.8.8.8", 10);
        var open = TrafficReport.FromBuckets(new[] { new TrafficBucket { TargetId = 1, BucketUtc = From.AddMinutes(25), ClientAddr = "8.8.8.8", HostName = "h-8.8.8.8", ProgramName = "App", LoginName = "u", DatabaseName = "Shop", PacketsIn = 4, Sessions = 2 } }, From, 60);
        var merged = TrafficReport.Merge(open.Prepend(stored));
        var row = Assert.Single(merged);
        Assert.Equal(14, row.PacketsIn); Assert.Equal(2, row.Sessions);
    }

    [Theory]
    [InlineData("1h", 5)]
    [InlineData("24h", 60)]
    [InlineData("30d", 1440)]
    [InlineData("nonsense", 60)]
    public void Ranges_have_fixed_steps(string key, int step) => Assert.Equal(step, TrafficRange.Of(key).StepMinutes);

    [Fact]
    public void Csv_cells_never_start_a_formula()
    {
        Assert.Equal("'=cmd()", TrafficApi.Csv("=cmd()"));
        Assert.Equal("\"a,b\"", TrafficApi.Csv("a,b"));
        Assert.Equal("-5", TrafficApi.Csv("-5"));
    }
}

public class TrafficMapTests
{
    private const string Base = "default-src 'self'; script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; img-src 'self' data:; font-src 'self' https://cdn.jsdelivr.net data:; " +
        "connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; worker-src 'self'; manifest-src 'self'";

    [Theory]
    [InlineData("https://tile.openstreetmap.org/{z}/{x}/{y}.png", true)]
    [InlineData("https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/X/default/2016-01-01/GoogleMapsCompatible_Level8/{z}/{y}/{x}.png", true)]
    [InlineData("http://localhost:8081/{z}/{x}/{y}.png", true)]                 // a local tile server
    [InlineData("http://tiles.example.com/{z}/{x}/{y}.png", false)]            // plain http to another host
    [InlineData("https://tiles.example.com/{z}/{x}.png", false)]              // no {y}
    [InlineData("https://tiles.example.com/{z}/{x}/{y}.png'; script-src *", false)]
    [InlineData("https://user:pw@tiles.example.com/{z}/{x}/{y}.png", false)]   // credentials in the address
    [InlineData("javascript:alert(1)//{z}{x}{y}", false)]
    [InlineData("", false)]
    public void Only_safe_tile_addresses_are_used(string template, bool ok) => Assert.Equal(ok, TrafficMap.Tiles(template) is not null);

    [Fact]
    public void The_traffic_page_allows_exactly_the_tile_hosts_and_nothing_else_changes()
    {
        var o = new TrafficOptions();
        var hosts = TrafficMap.Hosts(o);
        Assert.Equal(new[] { "https://gibs.earthdata.nasa.gov", "https://tile.openstreetmap.org" }, hosts);
        var csp = TrafficMap.Csp(Base, hosts);
        Assert.Contains("img-src 'self' data: blob: https://gibs.earthdata.nasa.gov https://tile.openstreetmap.org;", csp);
        Assert.Contains("connect-src 'self' https://gibs.earthdata.nasa.gov https://tile.openstreetmap.org;", csp);
        Assert.Contains("script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net;", csp);   // scripts unchanged: the map library is served by the app
        Assert.Contains("worker-src 'self';", csp);
        Assert.Equal(Base.Length + " blob: https://gibs.earthdata.nasa.gov https://tile.openstreetmap.org".Length + " https://gibs.earthdata.nasa.gov https://tile.openstreetmap.org".Length, csp.Length);

        var off = new TrafficOptions { MapDayTiles = "", MapNightTiles = "", MapStreetTiles = "" };
        Assert.Empty(TrafficMap.Hosts(off));
        Assert.Contains("connect-src 'self';", TrafficMap.Csp(Base, TrafficMap.Hosts(off)));
    }
}

public class TrafficAccessTests
{
    [Fact]
    public void Viewers_read_the_dashboard_but_cannot_change_settings()
    {
        Assert.True(ViewerAccess.IsAllowed("GET", "/Monitor/Traffic"));
        Assert.True(ViewerAccess.IsAllowed("GET", "/api/monitor/traffic"));
        Assert.False(ViewerAccess.IsAllowed("POST", "/api/monitor/traffic/networks"));
        Assert.False(ViewerAccess.IsAllowedForOperator("POST", "/api/monitor/traffic/geoip/download"));
    }

    [Fact]
    public void Custom_roles_change_settings_only_with_monitor_settings()
    {
        Assert.True(RoleAccess.IsAllowed(new[] { "view.monitor" }, "GET", "/api/monitor/traffic"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.monitor" }, "POST", "/api/monitor/traffic/sites"));
        Assert.True(RoleAccess.IsAllowed(new[] { "monitor.settings" }, "POST", "/api/monitor/traffic/sites"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.reports" }, "GET", "/Monitor/Traffic"));
    }

    [Fact]
    public void Edit_right_is_admin_or_monitor_settings()
    {
        static System.Security.Claims.ClaimsPrincipal U(string role, string? kind = null, string? perms = null)
        {
            var claims = new List<System.Security.Claims.Claim> { new(System.Security.Claims.ClaimTypes.Name, "u"), new(System.Security.Claims.ClaimTypes.Role, role) };
            if (kind is not null) claims.Add(new("kind", kind));
            if (perms is not null) claims.Add(new("perm", perms));
            return new(new System.Security.Claims.ClaimsIdentity(claims, "test"));
        }
        Assert.True(TrafficRights.CanEdit(U(Roles.Admin)));
        Assert.False(TrafficRights.CanEdit(U(Roles.Viewer)));
        Assert.True(TrafficRights.CanEdit(U("Custom", "custom", "view.monitor,monitor.settings")));
        Assert.False(TrafficRights.CanEdit(U("Custom", "custom", "view.monitor,monitor.alerts")));
    }
}

/// <summary>The real DMV query, the collector and the stored-bucket report on LocalDB (a scratch application database).</summary>
[Collection("LocalDb")]
public class TrafficLocalDbTests : IAsyncLifetime
{
    private readonly string _db = "VishAiTraffic_" + Guid.NewGuid().ToString("N")[..8];
    private string Cs => LocalDbAudit.Master + ";Initial Catalog=" + _db;
    private ServiceProvider? _sp;

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{_db}]");
        await DbBootstrapper.EnsureSchemaAsync(Cs, NullLogger.Instance);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = Cs }).Build();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<IConfiguration>(cfg);
        s.AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs));
        s.Configure<MonitorOptions>(o => o.IncludeSchedulerDatabase = true);
        s.Configure<TrafficOptions>(_ => { });
        s.AddSingleton(new ConnectionProtector(new EphemeralDataProtectionProvider()));
        s.AddSingleton<MonitorTargets>();
        s.AddSingleton<MonitorService>();
        s.AddSingleton<TrafficGeo>();
        s.AddSingleton<TrafficCollector>();
        _sp = s.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        _sp?.Dispose();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}];"); } catch { }
    }

    [Fact]
    public async Task Collector_sees_a_client_counts_its_requests_and_leaves_its_own_sessions_out()
    {
        if (!LocalDbAudit.Available) return;
        var collector = _sp!.GetRequiredService<TrafficCollector>();

        // A client that is not this app: its own application name, its own connection.
        var cb = new SqlConnectionStringBuilder(Cs) { ApplicationName = "TrafficTestClient", Pooling = false };
        await using var client = new SqlConnection(cb.ConnectionString);
        await client.OpenAsync();

        await collector.PollAllAsync(CancellationToken.None);   // baseline
        for (var i = 0; i < 25; i++)
            await using (var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.objects", client)) await cmd.ExecuteScalarAsync();
        await collector.PollAllAsync(CancellationToken.None);

        var status = Assert.Single(collector.Status);
        Assert.Null(status.Error);
        var rows = collector.Accumulator.Snapshot();
        var mine = Assert.Single(rows, r => r.ProgramName == "TrafficTestClient");
        Assert.InRange(mine.PacketsIn, 25, 200);        // one packet per request, plus little else
        Assert.True(mine.PacketsOut >= 25);
        Assert.Equal(_db, mine.DatabaseName);
        Assert.DoesNotContain(rows, r => r.ProgramName.StartsWith("VishAi", StringComparison.Ordinal));

        // Stored buckets and the open bucket are read back as one row per step.
        using (var scope = _sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.TrafficBuckets.Add(new TrafficBucket
            {
                TargetId = mine.TargetId, BucketUtc = new DateTime(mine.BucketUtc.Ticks, DateTimeKind.Utc), ClientAddr = mine.ClientAddr, HostName = mine.HostName, ProgramName = mine.ProgramName,
                LoginName = mine.LoginName, DatabaseName = mine.DatabaseName, PacketsIn = 1000, PacketsOut = 1, BytesIn = 1, BytesOut = 1, Sessions = 1, Samples = 1,
            });
            await db.SaveChangesAsync();
            var from = DateTime.UtcNow.AddHours(-1);
            var read = await TrafficReport.ReadAsync(db, collector.Accumulator.Snapshot(), from, 5, null, null, CancellationToken.None);
            var combined = read.Where(r => r.Program == "TrafficTestClient").Sum(r => r.PacketsIn);
            Assert.Equal(1000 + mine.PacketsIn, combined);
            var report = TrafficReport.Build(read, a => PlaceResolver.Resolve(a, new List<NamedNetwork>(), GeoIpTable.Empty), TrafficRange.Of("1h"), from, DateTime.UtcNow, false);
            Assert.Contains(report.Sources, s => s.Kind == "local" || s.Kind == "private");
        }
    }

    [Fact]
    public async Task Failed_sign_ins_are_read_from_the_error_log_and_the_ring_buffer_and_stored_by_the_collector()
    {
        if (!LocalDbAudit.Available) return;
        var user = "trf_probe_" + Guid.NewGuid().ToString("N")[..6];
        var since = DateTime.UtcNow.AddSeconds(-5);
        var bad = new SqlConnectionStringBuilder(LocalDbAudit.Master) { IntegratedSecurity = false, UserID = user, Password = "Wrong-Password-1", Pooling = false, ConnectTimeout = 10 };
        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<SqlException>(async () => { await using var c = new SqlConnection(bad.ConnectionString); await c.OpenAsync(); });

        await using (var conn = new SqlConnection(LocalDbAudit.Master))
        {
            await conn.OpenAsync();
            var log = await TrafficLoginWatch.ReadErrorLogAsync(conn, since, CancellationToken.None);
            Assert.True(log.Count(e => e.Login == user) >= 3, "the error log names the login");
            var ring = await TrafficLoginWatch.ReadRingBufferAsync(conn, CancellationToken.None);
            Assert.Contains(ring, e => e.Utc >= since.AddMinutes(-2));
        }

        // The collector stores them (first read takes up to a day of history) and says where they came from.
        var collector = _sp!.GetRequiredService<TrafficCollector>();
        await collector.PollAllAsync(CancellationToken.None);
        Assert.StartsWith("Failed sign-ins: read from the error log", Assert.Single(collector.Status).Logins);
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await TrafficReport.ReadFailuresAsync(db, since.AddMinutes(-10), null, CancellationToken.None);
        Assert.True(stored.Where(f => f.Login == user).Sum(f => f.Failures) >= 3);
        // A poll within the read interval neither reads nor stores them again.
        await collector.PollAllAsync(CancellationToken.None);
        var again = await TrafficReport.ReadFailuresAsync(db, since.AddMinutes(-10), null, CancellationToken.None);
        Assert.Equal(stored.Where(f => f.Login == user).Sum(f => f.Failures), again.Where(f => f.Login == user).Sum(f => f.Failures));
    }

    [Fact]
    public async Task Ip_table_is_stored_compressed_and_reloaded()
    {
        if (!LocalDbAudit.Available) return;
        var geo = _sp!.GetRequiredService<TrafficGeo>();
        var sb = new StringBuilder();
        for (var i = 0; i < 1500; i++) sb.Append($"11.{i / 250}.{i % 250}.0,11.{i / 250}.{i % 250}.255,{(i % 2 == 0 ? "DE" : "FR")}\n");
        var meta = await geo.SaveTableAsync(Encoding.UTF8.GetBytes(sb.ToString()), "test.csv", "unit test", "tester", CancellationToken.None);
        Assert.Equal(1500, meta.Ranges);
        geo.InvalidateTable();
        Assert.Equal("DE", (await geo.ResolveAsync("11.0.0.9", CancellationToken.None)).Iso2);
        using var scope = _sp.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().TrafficGeoDbs.SingleAsync();
        Assert.True(GeoIpTable.IsGzip(row.Content));
        await Assert.ThrowsAsync<InvalidOperationException>(() => geo.SaveTableAsync(Encoding.UTF8.GetBytes("hello,world\n"), "bad.csv", "x", "t", CancellationToken.None));
    }
}
