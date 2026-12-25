using System.Text.Json;
using Microsoft.Data.SqlClient;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Failed sign-ins (error log and connectivity ring buffer) for the security view of Database traffic.</summary>
public class TrafficLoginWatchTests
{
    [Theory]
    [InlineData(18456, 8, "Wrong password")]
    [InlineData(18456, 5, "Login does not exist")]
    [InlineData(18456, 58, "SQL authentication is not allowed")]
    [InlineData(18486, 1, "Account locked out (too many failed attempts)")]
    [InlineData(18456, 999, "Failed sign-in (state 999)")]
    public void Ring_buffer_states_become_reasons(int error, int state, string reason) => Assert.Equal(reason, TrafficLoginWatch.Reason(error, state));

    [Fact]
    public void Error_log_lines_become_events_in_utc_and_other_lines_are_skipped()
    {
        var local = new DateTime(2026, 12, 21, 10, 30, 0);
        var events = TrafficLoginWatch.FromErrorLog(new[]
        {
            (local, "Login failed for user 'sa'. Reason: Password did not match that for the login provided. [CLIENT: 203.0.113.9]"),
            (local.AddSeconds(5), "Login failed for user 'ghost'. Reason: Could not find a login matching the name provided. [CLIENT: 203.0.113.9]"),
            (local.AddSeconds(9), "Error: 18456, Severity: 14, State: 8."),
        }, offsetMinutes: 330);
        Assert.Equal(2, events.Count);
        Assert.Equal(new DateTime(2026, 12, 21, 5, 0, 0, DateTimeKind.Utc), events[0].Utc);
        Assert.Equal(("sa", "203.0.113.9", "Wrong password"), (events[0].Login, events[0].ClientAddr, events[0].Reason));
        Assert.Equal("Login does not exist", events[1].Reason);
    }

    [Fact]
    public void Ring_buffer_keeps_only_sign_in_errors_without_a_login_name()
    {
        var t = new DateTime(2026, 12, 21, 4, 39, 8, DateTimeKind.Utc);
        var events = TrafficLoginWatch.FromRingBuffer(new (DateTime, int, int, string?)[] { (t, 18456, 8, "10.1.2.3"), (t, 10054, 0, "10.1.2.3"), (t, 18486, 1, "10.1.2.4") });
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("", e.Login));
    }

    [Fact]
    public void Events_are_summed_per_bucket_address_login_and_reason_after_the_watermark()
    {
        var t0 = new DateTime(2026, 12, 21, 4, 1, 0, DateTimeKind.Utc);
        var events = new[]
        {
            new LoginFailureEvent(t0, "1.2.3.4", "sa", "Wrong password"),
            new LoginFailureEvent(t0.AddMinutes(1), "1.2.3.4", "sa", "Wrong password"),
            new LoginFailureEvent(t0.AddMinutes(6), "1.2.3.4", "sa", "Wrong password"),       // next 5-minute bucket
            new LoginFailureEvent(t0.AddMinutes(-10), "1.2.3.4", "sa", "Wrong password"),     // before the watermark: already stored
        };
        var rows = TrafficLoginWatch.Aggregate(7, events, t0.AddMinutes(-1), TimeSpan.FromMinutes(5), "errorlog");
        Assert.Equal(2, rows.Count);
        var first = rows.Single(r => r.BucketUtc == new DateTime(2026, 12, 21, 4, 0, 0, DateTimeKind.Utc));
        Assert.Equal((2, t0, t0.AddMinutes(1), 7, "errorlog"), (first.Failures, first.FirstUtc, first.LastUtc, first.TargetId, first.Source));
    }

    [Fact]
    public void Error_log_reasons_use_the_same_words_as_the_ring_buffer()
    {
        Assert.Equal("Wrong password", TrafficLoginWatch.NormalizeReason("Password did not match that for the login provided."));
        Assert.Equal("Login does not exist", TrafficLoginWatch.NormalizeReason("Could not find a login matching the name provided."));
        Assert.Equal("Database not found or no access to it", TrafficLoginWatch.NormalizeReason("Failed to open the explicitly specified database 'x'."));
    }
}

/// <summary>The rules that turn traffic and failed sign-ins into findings.</summary>
public class TrafficThreatTests
{
    private static readonly DateTime T = new(2026, 12, 21, 4, 0, 0, DateTimeKind.Utc);

    /// <summary>203.0.113.x is "the internet" (placed in AR), 198.51.100.x is a blocked network, 10.x is private, 127.0.0.1 is the server.</summary>
    private static GeoPlace Place(string a)
    {
        if (a.StartsWith("203.0.113.", StringComparison.Ordinal)) return new GeoPlace(PlaceKind.Geo, "cc:AR", "AR", "AR", null, null, null);
        if (a.StartsWith("198.51.100.", StringComparison.Ordinal)) return new GeoPlace(PlaceKind.Network, "net:9", "Blocked: test", "RU", null, null, null, TrafficPlaces.BlockedKind);
        if (a.StartsWith("192.0.2.", StringComparison.Ordinal)) return new GeoPlace(PlaceKind.Geo, "cc:US", "US", "US", null, null, null);
        if (a.StartsWith("10.", StringComparison.Ordinal)) return new GeoPlace(PlaceKind.Private, "private", "Private network", null, null, null, null);
        return new GeoPlace(PlaceKind.Local, "local", "Same machine as the server", null, null, null, null);
    }

    private static TrafficRow Row(string addr, string program = "Core Microsoft SqlClient Data Provider", string login = "app", long req = 100, long connects = 1,
        string db = "shop", string host = "web01", long bytesOut = 0, int target = 1, int minutes = 0) =>
        new(target, T.AddMinutes(minutes), addr, host, program, login, db, req, req, req * 4096, bytesOut, 10, 10, 0, connects, 1, 0);

    private static LoginFailureRow Fail(string addr, string login, int n, string reason = "Wrong password", int target = 1, int minutes = 0) =>
        new(target, addr, login, reason, n, T.AddMinutes(minutes), T.AddMinutes(minutes + 4));

    private static (List<ThreatDto> T, SecuritySummaryDto S) Detect(IEnumerable<TrafficRow> rows, IEnumerable<LoginFailureRow>? fails = null, ISet<string>? known = null) =>
        TrafficThreats.Detect(rows.ToList(), (fails ?? Array.Empty<LoginFailureRow>()).ToList(), Place, known, 5, iso => iso == "AR" ? "Argentina" : iso ?? "");

    [Fact]
    public void Normal_internal_application_traffic_is_clear()
    {
        var (t, s) = Detect(new[] { Row("10.0.0.5"), Row("10.0.0.6", req: 5000, connects: 20), Row("127.0.0.1", program: "SQLAgent - TSQL JobStep") });
        Assert.Empty(t);
        Assert.Equal("clear", s.Level);
    }

    [Theory]
    [InlineData("sqlmap/1.8", "critical", "T1190")]
    [InlineData("Nmap NSE", "high", "T1046")]
    [InlineData("Nessus Scanner", "medium", "T1595.002")]
    public void Attack_tools_and_scanners_are_recognised_by_application_name(string program, string severity, string technique)
    {
        var (t, _) = Detect(new[] { Row("203.0.113.7", program: program) });
        var f = Assert.Single(t);
        Assert.Equal((severity, technique), (f.Severity, f.Technique));
        Assert.Equal("cc:AR", f.SourceKey);
        Assert.True(f.CanBlock);
    }

    [Fact]
    public void Password_guessing_from_the_internet_on_sa_is_high()
    {
        var (t, s) = Detect(Array.Empty<TrafficRow>(), new[] { Fail("203.0.113.9", "sa", 12) });
        var f = Assert.Single(t);
        Assert.Equal(("high", "T1110.001"), (f.Severity, f.Technique));
        Assert.Contains("sa", f.Title);
        Assert.Equal(12, s.FailedSignIns);
    }

    [Fact]
    public void Many_logins_from_one_address_is_password_spraying()
    {
        var fails = new[] { "anna", "bob", "carl", "dora", "emil", "fred" }.Select(l => Fail("10.9.9.9", l, 2)).ToList();
        var f = Assert.Single(Detect(Array.Empty<TrafficRow>(), fails).T);
        Assert.Equal(("high", "T1110.003"), (f.Severity, f.Technique));
    }

    [Fact]
    public void Guessing_followed_by_a_successful_connection_is_critical()
    {
        var (t, s) = Detect(new[] { Row("203.0.113.9", login: "sales", minutes: 10) }, new[] { Fail("203.0.113.9", "sales", 40) });
        var f = t.First();
        Assert.Equal(("critical", "T1078"), (f.Severity, f.Technique));
        Assert.Equal("attack", s.Level);
    }

    [Fact]
    public void A_working_connection_as_another_login_is_not_taken_for_a_guessed_password()
    {
        // The address guessed "sa" but its working connection is the application's own login: spraying/guessing, not a breach.
        var t = Detect(new[] { Row("203.0.113.9", login: "sales", minutes: 10) }, new[] { Fail("203.0.113.9", "sa", 40) }).T;
        Assert.DoesNotContain(t, x => x.Severity == "critical" && x.Technique == "T1078");
        Assert.Contains(t, x => x.Technique == "T1110.001");
    }

    [Fact]
    public void The_servers_own_machine_is_shared_by_every_local_program_so_its_success_needs_a_guessed_login()
    {
        var fails = new[] { "admin", "root", "test", "guest", "oracle" }.Select(l => Fail("<named pipe>", l, 3)).ToArray();
        var t = Detect(new[] { Row("<named pipe>", program: "SQLCMD", login: "dbo", minutes: 10) }, fails).T;
        Assert.DoesNotContain(t, x => x.Technique == "T1078" && x.Severity == "critical");
        Assert.Contains(t, x => x.Technique == "T1110.003");
        // Login names unknown (ring buffer): a shared address never counts as success, a single client's address does.
        Assert.DoesNotContain(Detect(new[] { Row("<named pipe>", minutes: 10) }, new[] { Fail("<named pipe>", "", 40) }).T, x => x.Severity == "critical");
        Assert.Contains(Detect(new[] { Row("203.0.113.9", minutes: 10) }, new[] { Fail("203.0.113.9", "", 40) }).T, x => x.Severity == "critical" && x.Technique == "T1078");
    }

    [Fact]
    public void An_internal_application_with_an_old_password_is_at_most_medium()
    {
        var f = Assert.Single(Detect(new[] { Row("10.0.0.5", login: "app") }, new[] { Fail("10.0.0.5", "app", 500) }).T);
        Assert.Equal("medium", f.Severity);
        Assert.Contains("old password", f.Detail);
    }

    [Fact]
    public void A_few_typos_are_not_reported()
    {
        Assert.Empty(Detect(Array.Empty<TrafficRow>(), new[] { Fail("10.0.0.5", "anna", 2) }).T);
    }

    [Fact]
    public void Anything_from_a_blocked_network_is_critical()
    {
        var (t, _) = Detect(new[] { Row("198.51.100.4") }, new[] { Fail("198.51.100.4", "sa", 1) });
        Assert.Equal(2, t.Count(x => x.Severity == "critical" && x.Technique == "Policy"));
    }

    [Fact]
    public void Default_accounts_and_hands_on_tools_from_the_internet()
    {
        var (t, _) = Detect(new[] { Row("192.0.2.10", login: "sa"), Row("192.0.2.11", program: "Microsoft SQL Server Management Studio - Query", login: "anna") });
        Assert.Contains(t, x => x.Technique == "T1078.001" && x.Severity == "high" && x.Addr == "192.0.2.10");
        Assert.Contains(t, x => x.Technique == "T1133" && x.Severity == "medium" && x.Addr == "192.0.2.11");
    }

    [Fact]
    public void An_application_login_used_from_a_hands_on_tool_is_flagged()
    {
        var (t, _) = Detect(new[] { Row("10.0.0.5", login: "shop_app", req: 10000), Row("10.0.0.77", program: "Microsoft SQL Server Management Studio", login: "shop_app", req: 50, host: "LAPTOP-7") });
        var f = Assert.Single(t);
        Assert.Equal(("low", "T1078"), (f.Severity, f.Technique));
        Assert.Contains("LAPTOP-7", f.Detail);
    }

    [Fact]
    public void A_new_country_is_reported_only_when_there_is_history()
    {
        var rows = new[] { Row("203.0.113.50") };
        Assert.DoesNotContain(Detect(rows, known: null).T, x => x.Title.StartsWith("First traffic", StringComparison.Ordinal));
        var withHistory = Detect(rows, known: new HashSet<string> { "192.0.2.1" }).T;
        Assert.Contains(withHistory, x => x.Title == "First traffic from Argentina" && x.Severity == "medium");
        Assert.Empty(Detect(rows, known: new HashSet<string> { "203.0.113.50" }).T);
    }

    [Fact]
    public void Connections_without_work_from_the_internet_look_like_a_scan()
    {
        var f = Assert.Single(Detect(new[] { Row("203.0.113.8", req: 10, connects: 40) }).T);
        Assert.Equal(("medium", "T1046"), (f.Severity, f.Technique));
    }

    [Fact]
    public void Large_transfers_to_the_internet_are_flagged()
    {
        var f = Assert.Single(Detect(new[] { Row("192.0.2.30", bytesOut: 6L * 1024 * 1024 * 1024) }).T);
        Assert.Equal(("high", "T1048"), (f.Severity, f.Technique));
    }

    [Fact]
    public void Ids_are_stable_and_findings_are_ordered_by_severity()
    {
        var rows = new[] { Row("203.0.113.7", program: "sqlmap"), Row("192.0.2.10", login: "sa") };
        var a = Detect(rows).T; var b = Detect(rows).T;
        Assert.Equal(a.Select(x => x.Id), b.Select(x => x.Id));
        Assert.Equal("critical", a[0].Severity);
        Assert.All(a, x => Assert.Matches("^TRF-[0-9A-F]{8}$", x.Id));
    }
}

/// <summary>Automatic placement: browser time zone, cloud hosts, the app's own sessions, hidden addresses.</summary>
public class TrafficPlacementTests
{
    [Fact]
    public void Time_zones_give_a_place_and_utc_does_not()
    {
        var home = TrafficPlaces.HomeOf("Asia/Kolkata");
        Assert.NotNull(home);
        Assert.Equal("IN", home!.Iso2);
        Assert.Equal("IN", TrafficPlaces.HomeOf("Asia/Calcutta")!.Iso2);
        Assert.Equal("US", TrafficPlaces.HomeOf("America/Chicago")!.Iso2);
        Assert.Null(TrafficPlaces.HomeOf("UTC"));
        Assert.Null(TrafficPlaces.HomeOf("Etc/GMT+3"));
        Assert.Null(TrafficPlaces.HomeOf(null));
    }

    [Theory]
    [InlineData("myserver.database.windows.net", true)]
    [InlineData("db.abc.us-east-1.rds.amazonaws.com", true)]
    [InlineData("NW-SQL-PR-20", false)]
    [InlineData("190.190.0.93", false)]
    public void Cloud_hosts_are_recognised(string host, bool cloud) => Assert.Equal(cloud, TrafficPlaces.IsCloudHost(host));

    [Fact]
    public void The_app_names_its_own_sessions_unless_a_name_is_configured()
    {
        Assert.Equal("VishAi", new SqlConnectionStringBuilder(TrafficPlaces.WithAppName("Server=x;Database=y;Integrated Security=true", "VishAi")).ApplicationName);
        Assert.Equal("Mine", new SqlConnectionStringBuilder(TrafficPlaces.WithAppName("Server=x;Database=y;Application Name=Mine", "VishAi")).ApplicationName);
    }

    [Fact]
    public void Address_zero_is_hidden_not_internet()
    {
        var p = PlaceResolver.Resolve("0.0.0.0", new List<NamedNetwork>(), GeoIpTable.Empty);
        Assert.Equal(PlaceResolver.HiddenKey, p.Key);
        Assert.False(PlaceResolver.IsInternet(p));
        Assert.True(PlaceResolver.IsInternet(PlaceResolver.Resolve("8.8.8.8", new List<NamedNetwork>(), GeoIpTable.Empty)));
    }

    [Fact]
    public void Blocked_is_a_network_kind() => Assert.Contains(TrafficPlaces.BlockedKind, TrafficPlaces.NetworkKinds);

    private static string Source(object place) => JsonDocument.Parse(JsonSerializer.Serialize(place)).RootElement.GetProperty("source").GetString()!;

    [Fact]
    public void Server_place_order_is_own_place_network_public_address_default_then_its_clients_never_the_time_zone()
    {
        var near = new GeoPlace(PlaceKind.Geo, "city:US:VA:Ashburn", "Ashburn, United States", "US", "Ashburn", 39.0, -77.5);
        var nets = PlaceResolver.Parse(new[] { new TrafficNetwork { Id = 1, Cidr = "190.190.0.0/16", Label = "Office", Kind = "office", CountryIso2 = "IN", Lat = 18.5, Lon = 73.8 } });
        var sites = new Dictionary<int, TrafficSite> { [5] = new TrafficSite { TargetId = 5, Label = "Pune", Lat = 18.5, Lon = 73.8 } };
        var lan = new TrafficGeo.ServerAddress("NW-SQL", "190.190.0.93", false, false, false, "AR");
        var azure = new TrafficGeo.ServerAddress("x.database.windows.net", "20.1.2.3", false, false, true, "US");
        var local = new TrafficGeo.ServerAddress(".", null, true, false, false, null);
        Assert.Equal("set", Source(TrafficApi.PlaceOfServer(5, local, sites, nets, near)));
        Assert.Equal("network", Source(TrafficApi.PlaceOfServer(1, lan, sites, nets, near)));
        Assert.Equal("ip", Source(TrafficApi.PlaceOfServer(1, azure, sites, nets, near)));
        Assert.Equal("clients", Source(TrafficApi.PlaceOfServer(1, local, sites, nets, near)));
        sites[-1] = new TrafficSite { TargetId = -1, Label = "Default", Lat = 1, Lon = 2 };
        Assert.Equal("default", Source(TrafficApi.PlaceOfServer(1, local, sites, nets, near)));
        Assert.Equal("none", Source(TrafficApi.PlaceOfServer(1, local, new Dictionary<int, TrafficSite>(), nets, null)));
    }

    [Theory]
    [InlineData("190.190.0.93", "190.190.0.0/16")]
    [InlineData("2001:db8::1", null)]
    [InlineData("not an ip", null)]
    public void Ipv4_ranges_of_a_server(string ip, string? range) => Assert.Equal(range, TrafficApi.IPv4Range16(ip));
}
