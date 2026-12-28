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
using ReportScheduler.Services.Monitoring.Alerts;
using Xunit;

namespace ReportScheduler.Tests;

public sealed class NetworkZonesTests
{
    private static readonly DateTime Winter = new(2026, 12, 28, 15, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Summer = new(2026, 7, 1, 15, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(-300, "(UTC-05:00) Eastern Time (US & Canada)", "EST")]
    [InlineData(-360, "(UTC-06:00) Central Time (US & Canada)", "CST")]
    [InlineData(-360, "Central Standard Time", "CST")]
    [InlineData(-300, null, "EST")]          // winter: Eastern is UTC-5
    [InlineData(-360, null, "CST")]
    [InlineData(0, null, "UTC")]
    [InlineData(330, null, "IST")]
    [InlineData(60, null, "UTC+01:00")]
    public void Zone_from_the_server_time_zone_in_winter(int offset, string? name, string expected) =>
        Assert.Equal(expected, ZoneRules.FromServer(offset, name, SqlPlatform.OnPrem, Winter));

    [Fact]
    public void Summer_time_shifts_the_offsets()
    {
        Assert.Equal("EST", ZoneRules.FromServer(-240, null, SqlPlatform.OnPrem, Summer));   // EDT
        Assert.Equal("CST", ZoneRules.FromServer(-300, null, SqlPlatform.OnPrem, Summer));   // CDT: the same offset as EST in winter
    }

    [Fact]
    public void Azure_sql_database_is_the_azure_zone_whatever_the_offset() =>
        Assert.Equal("Azure", ZoneRules.FromServer(0, "UTC", SqlPlatform.AzureDb, Winter));

    [Fact]
    public void Two_silent_servers_take_a_zone_down_one_does_not()
    {
        var j = ZoneRules.Judge(new (string?, bool, bool, bool)[]
        {
            ("EST", true, false, true), ("EST", true, false, true),
            ("CST", true, false, true), ("CST", true, true, false),
            ("MST", true, false, true),
            ("Azure", true, false, false), ("Azure", true, false, false),   // answered with an error (e.g. login failed): not the network
            (null, true, false, true),
        });
        Assert.True(j.Single(x => x.Zone == "EST").Down);
        Assert.False(j.Single(x => x.Zone == "CST").Down);
        Assert.False(j.Single(x => x.Zone == "MST").Down);
        Assert.False(j.Single(x => x.Zone == "Azure").Down);
        Assert.DoesNotContain(j, x => x.Zone is null or "");
    }

    [Fact]
    public void A_down_zone_stays_down_on_one_silent_probe_and_comes_back_when_it_answers()
    {
        var was = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EST" };
        Assert.True(ZoneRules.Judge(new (string?, bool, bool, bool)[] { ("EST", true, false, true), ("EST", false, false, false) }, was).Single().Down);
        Assert.False(ZoneRules.Judge(new (string?, bool, bool, bool)[] { ("EST", true, true, false), ("EST", false, false, false) }, was).Single().Down);
    }

    [Fact]
    public void Connection_down_exception_is_thrown_only_outside_the_bypass()
    {
        var zones = new NetworkZones();
        zones.Set(new ZoneStatus("EST", true, Winter, Winter, 3, null));
        var t = new MonitorTarget(9, "Boston", "Prod", new SqlConnectionStringBuilder("Server=x"), false, false, "EST");
        var ex = Assert.Throws<NetworkZoneDownException>(() => zones.ThrowIfDown(t));
        Assert.Contains("EST network is not connected", ex.Message);
        Assert.Contains("Connect the EST VPN", ex.Message);
        using (NetworkZones.Bypass()) zones.ThrowIfDown(t);
        zones.ThrowIfDown(t with { Zone = "CST" });
        zones.ThrowIfDown(t with { Zone = null });
        Assert.True(ZoneRules.IsNetworkFailure(ex));
        Assert.False(ZoneRules.IsNetworkFailure(new InvalidOperationException("x")));
    }
}

/// <summary>A real poll: two servers of the EST zone that refuse connections, and a LocalDB server whose time zone is detected.</summary>
[Collection("LocalDb")]
public sealed class NetworkZonesLocalDbTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly FleetCollector _collector;
    private readonly MonitorTargets _targets;
    private readonly MonitorSettingsService _settings;
    private readonly FleetState _state = new();

    public NetworkZonesLocalDbTests()
    {
        var name = Guid.NewGuid().ToString();
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var opt = Options.Create(new MonitorOptions { IncludeSchedulerDatabase = false });
        var scopes = _sp.GetRequiredService<IServiceScopeFactory>();
        var protector = new ConnectionProtector(new EphemeralDataProtectionProvider());
        _targets = new MonitorTargets(scopes, protector, cfg, opt);
        _settings = new MonitorSettingsService(scopes, opt);
        const string refused = "Server=tcp:127.0.0.1,1;Initial Catalog=master;Integrated Security=true;Encrypt=false;Connect Timeout=3";
        using (var s = _sp.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
            db.TargetDatabases.Add(new TargetDatabase { Id = 5, Name = "Local", MonitorEnabled = true, ConnectionStringProtected = protector.Protect(LocalDbAudit.Master + ";Initial Catalog=master") });
            db.TargetDatabases.Add(new TargetDatabase { Id = 8, Name = "Local pinned", MonitorEnabled = true, NetworkZone = "Home", NetworkZoneAuto = false, ConnectionStringProtected = protector.Protect(LocalDbAudit.Master + ";Initial Catalog=master") });
            db.TargetDatabases.Add(new TargetDatabase { Id = 6, Name = "Boston A", MonitorEnabled = true, NetworkZone = "EST", ConnectionStringProtected = protector.Protect(refused) });
            db.TargetDatabases.Add(new TargetDatabase { Id = 7, Name = "Boston B", MonitorEnabled = true, NetworkZone = "EST", ConnectionStringProtected = protector.Protect(refused) });
            db.SaveChanges();
        }
        _collector = new FleetCollector(_targets, new MonitorService(_targets, opt), _state, opt, _settings,
            new AlertEngine(scopes, _settings, NullLogger<AlertEngine>.Instance), new MetricsStore(scopes, opt, NullLogger<MetricsStore>.Instance), NullLogger<FleetCollector>.Instance);
    }

    public void Dispose() => _sp.Dispose();

    [LocalDbFact]
    public async Task A_silent_zone_is_one_fact_not_two_outages()
    {
        await _settings.SaveAsync(new AlertThresholds { OfflinePolls = 1 }, default);
        await _collector.PollAllAsync(default);

        Assert.True(_targets.Zones.IsDown("EST"));
        Assert.Equal("vpn", _state.Get(6)!.State);
        Assert.Equal("vpn", _state.Get(7)!.State);
        Assert.Contains("EST network is not connected", _state.Get(6)!.Error);
        Assert.NotEqual("vpn", _state.Get(5)!.State);
        using (var s = _sp.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.DoesNotContain(await db.MonitorAlerts.ToListAsync(), a => a.TargetId is 6 or 7);                 // no "server unreachable" alerts
            Assert.DoesNotContain(await db.MonitorSamples.ToListAsync(), x => x.TargetId is 6 or 7);                // no samples for an unknown state
            var local = await db.TargetDatabases.AsNoTracking().SingleAsync(x => x.Id == 5);
            Assert.False(string.IsNullOrEmpty(local.NetworkZone));                                                  // detected from the server's time zone
            Assert.True(local.NetworkZoneAuto);
            Assert.False(string.IsNullOrEmpty(local.ServerTimeZone));
            var pinned = await db.TargetDatabases.AsNoTracking().SingleAsync(x => x.Id == 8);
            Assert.Equal("Home", pinned.NetworkZone);                                                               // set by hand: never replaced
            Assert.False(pinned.NetworkZoneAuto);
        }

        // Everyone else gets the clear message at once instead of a timeout.
        var t6 = (await _targets.GetAsync(6, default))!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<NetworkZoneDownException>(() => _targets.OpenAsync(t6, null, default));
        Assert.True(sw.ElapsedMilliseconds < 1000);

        // Next poll: still down (one probe), still no alerts.
        await _collector.PollAllAsync(default);
        Assert.True(_targets.Zones.IsDown("EST"));
        using (var s = _sp.CreateScope())
            Assert.DoesNotContain(await s.ServiceProvider.GetRequiredService<AppDbContext>().MonitorAlerts.ToListAsync(), a => a.TargetId is 6 or 7);
    }
}
