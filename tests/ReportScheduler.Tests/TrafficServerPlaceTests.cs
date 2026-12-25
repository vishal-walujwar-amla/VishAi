using System.Text.Json;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>
/// Where a database server is drawn, and the "open connections now" list. The map once drew every server in India because the viewer's
/// time zone was the last fallback; a server is now only placed from evidence (its own setting, a named network, its address, its clients).
/// </summary>
public sealed class TrafficServerPlaceTests
{
    private static string SourceOf(object place) => JsonDocument.Parse(JsonSerializer.Serialize(place)).RootElement.GetProperty("source").GetString()!;
    private static TrafficGeo.ServerAddress Addr(string? ip, bool local = false, bool priv = false, string? iso = null) => new("db01", ip, local, priv, false, iso);
    private static readonly Dictionary<int, TrafficSite> NoSites = new();
    private static readonly GeoPlace Virginia = new(PlaceKind.Geo, "city:US:VA:Ashburn", "Ashburn, United States", "US", "Ashburn", 39.04, -77.49);

    [Fact]
    public void A_set_place_wins_over_everything()
    {
        var sites = new Dictionary<int, TrafficSite> { [7] = new() { TargetId = 7, Label = "London DC", CountryIso2 = "GB", Lat = 51.5, Lon = -0.1 } };
        Assert.Equal("set", SourceOf(TrafficApi.PlaceOfServer(7, Addr("20.1.2.3", iso: "US"), sites, Array.Empty<NamedNetwork>(), Virginia)));
    }

    [Fact]
    public void A_public_address_is_placed_by_its_country()
        => Assert.Equal("ip", SourceOf(TrafficApi.PlaceOfServer(7, Addr("20.1.2.3", iso: "US"), NoSites, Array.Empty<NamedNetwork>(), Virginia)));

    [Fact]
    public void A_private_server_with_no_setting_goes_beside_its_application_servers_not_to_the_viewer()
    {
        var p = TrafficApi.PlaceOfServer(7, Addr("10.0.0.5", priv: true), NoSites, Array.Empty<NamedNetwork>(), Virginia);
        Assert.Equal("clients", SourceOf(p));
        Assert.Contains("Ashburn", JsonSerializer.Serialize(p));
    }

    [Fact]
    public void A_private_server_uses_the_default_place_when_one_was_set()
    {
        var sites = new Dictionary<int, TrafficSite> { [-1] = new() { TargetId = -1, Label = "Head office", CountryIso2 = "DE", Lat = 50, Lon = 8 } };
        Assert.Equal("default", SourceOf(TrafficApi.PlaceOfServer(7, Addr("10.0.0.5", priv: true), sites, Array.Empty<NamedNetwork>(), Virginia)));
    }

    [Fact]
    public void Without_any_evidence_a_server_is_not_placed()
        => Assert.Equal("none", SourceOf(TrafficApi.PlaceOfServer(7, Addr(null), NoSites, Array.Empty<NamedNetwork>(), null)));

    private static TrafficConn C(int sid, string addr, string db = "Shop", bool running = false) =>
        new(sid, 1, 60, addr, "web01", "App", "app_user", db, 10, 10, 4096, 0, 0, 0, running);

    [Fact]
    public void Live_lists_the_connections_open_at_the_last_poll_per_client()
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        var t0 = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        acc.Apply(1, new[] { C(51, "10.0.0.1"), C(52, "10.0.0.1", running: true), C(53, "10.0.0.2", db: "Crm") }, t0);
        var rows = acc.Live(t0.AddSeconds(10), TimeSpan.FromMinutes(2));
        Assert.Equal(2, rows.Count);
        var web = rows.Single(r => r.Key.ClientAddr == "10.0.0.1");
        Assert.Equal(2, web.Sessions); Assert.Equal(1, web.Active);
        Assert.Equal("Crm", rows.Single(r => r.Key.ClientAddr == "10.0.0.2").Key.Database);

        // A later poll replaces the list: closed connections disappear at once.
        acc.Apply(1, new[] { C(53, "10.0.0.2", db: "Crm") }, t0.AddSeconds(30));
        Assert.Equal("10.0.0.2", Assert.Single(acc.Live(t0.AddSeconds(31), TimeSpan.FromMinutes(2))).Key.ClientAddr);

        // A server not polled for a while is not "open now".
        Assert.Empty(acc.Live(t0.AddMinutes(10), TimeSpan.FromMinutes(2)));
    }
}
