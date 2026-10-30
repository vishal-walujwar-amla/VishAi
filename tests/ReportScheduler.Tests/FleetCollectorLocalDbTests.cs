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

namespace ReportScheduler.Tests;

/// <summary>Polls a real SQL Server (LocalDB) with the real collector queries.</summary>
[Collection("LocalDb")]   // one at a time: they share one SQL Server and starve each other when parallel
public class FleetCollectorLocalDbTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly FleetCollector _collector;
    private readonly MonitorTarget _target;
    private readonly MonitorSettingsService _settings;

    public FleetCollectorLocalDbTests()
    {
        var name = Guid.NewGuid().ToString();
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var opt = Options.Create(new MonitorOptions());
        var scopes = _sp.GetRequiredService<IServiceScopeFactory>();
        var targets = new MonitorTargets(scopes, new ConnectionProtector(new EphemeralDataProtectionProvider()), cfg, opt);
        _settings = new MonitorSettingsService(scopes, opt);
        var alerts = new AlertEngine(scopes, _settings, NullLogger<AlertEngine>.Instance);
        var store = new MetricsStore(scopes, opt, NullLogger<MetricsStore>.Instance);
        _collector = new FleetCollector(targets, new MonitorService(targets, opt), new FleetState(), opt, _settings, alerts, store, NullLogger<FleetCollector>.Instance);
        _target = new MonitorTarget(1, "LocalDB", "Test", new SqlConnectionStringBuilder(LocalDbAudit.Master + ";Initial Catalog=master"), false, false);
    }

    public void Dispose() => _sp.Dispose();

    [LocalDbFact]
    public async Task A_real_poll_collects_sessions_memory_volumes_and_state()
    {
        var s = await _collector.PollOneAsync(_target, default);
        Assert.NotEqual("offline", s.State);
        Assert.Equal("SQL Server", s.Platform);
        var errors = s.Metrics.Where(kv => kv.Key.EndsWith("_error")).ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.True(s.Metrics.ContainsKey("user_sessions"), "sessions: " + string.Join("; ", errors.Select(e => e.Key + "=" + e.Value)));
        Assert.True(s.Metrics.TryGetValue("os_mem_used_pct", out var mem) && mem is not null, "os memory missing: " + string.Join("; ", errors.Select(e => e.Key + "=" + e.Value)));
        Assert.InRange(Convert.ToDouble(mem), 0.1, 100);
        Assert.True(s.Metrics.ContainsKey("mem_used_pct") && s.Metrics["mem_used_pct"] is not null);
        Assert.NotEmpty(s.Volumes);
        Assert.All(s.Volumes, v => { Assert.False(string.IsNullOrEmpty(v.Mount)); Assert.InRange(v.FreePct ?? 0, 0, 100); });
        Assert.True(s.Metrics.ContainsKey("min_disk_free_pct"));
        Assert.Empty(errors.Where(e => e.Key is "fleetCore_error" or "fleetSessions_error" or "fleetPerf_error" or "fleetVolumes_error"));
    }

    [LocalDbFact]
    public async Task Tightened_thresholds_turn_into_findings_chips_and_a_worse_state()
    {
        // "Quiet" must be quiet whatever shape this machine is in (a nearly full disk or busy memory would otherwise make it noisy already).
        await _settings.SaveAsync(new AlertThresholds { OsMemWarn = 100, OsMemCrit = 100, DiskWarnPct = 0, DiskCritPct = 0, DiskWarnGb = 0, DiskCritGb = 0, LogUsedWarn = 100, LogUsedCrit = 100, BackupAlerts = false, AgentAlerts = false, PleWarn = 0 }, default);
        var quiet = await _collector.PollOneAsync(_target, default);
        await _settings.SaveAsync(new AlertThresholds { OsMemWarn = 1, OsMemCrit = 2, DiskWarnGb = 100000, DiskCritGb = 99999 }, default);
        var loud = await _collector.PollOneAsync(_target, default);
        Assert.Equal("crit", loud.State);
        Assert.Contains(loud.Findings, f => f.Kind == "memory" && f.Severity == 2);
        Assert.Contains(loud.Findings, f => f.Kind == "disk" && f.Severity == 2);
        Assert.Contains(loud.Alerts, a => a.Contains("Memory"));
        Assert.DoesNotContain(quiet.Findings, f => f.Kind is "memory" or "disk");
        Assert.True(quiet.Findings.Count < loud.Findings.Count);
    }

    [LocalDbFact]
    public async Task Cpu_history_grows_with_each_poll()
    {
        var a = await _collector.PollOneAsync(_target, default);
        var b = await _collector.PollOneAsync(_target, default);
        Assert.True(b.CpuHistory.Count >= a.CpuHistory.Count);
    }

    [Fact]
    public async Task An_unreachable_server_is_offline_with_a_readable_reason()
    {
        var down = new MonitorTarget(2, "Down", "Test", new SqlConnectionStringBuilder("Server=tcp:127.0.0.1,1;Database=x;User ID=u;Password=p;Encrypt=False;Connect Timeout=2"), false, false);
        var s = await _collector.PollOneAsync(down, default);
        Assert.Equal("offline", s.State);
        Assert.Contains("reach the server", s.Error);
        Assert.Contains(s.Findings, f => f.Kind == "offline" && f.Severity == 2);
    }
}

[Collection("LocalDb")]   // one at a time: they share one SQL Server and starve each other when parallel
public class MonitoringPipelineLocalDbTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly FleetCollector _collector;
    private readonly MonitorSettingsService _settings;
    private readonly FleetState _state = new();

    public MonitoringPipelineLocalDbTests()
    {
        var name = Guid.NewGuid().ToString();
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var opt = Options.Create(new MonitorOptions { IncludeSchedulerDatabase = false });
        var scopes = _sp.GetRequiredService<IServiceScopeFactory>();
        var protector = new ConnectionProtector(new EphemeralDataProtectionProvider());
        var targets = new MonitorTargets(scopes, protector, cfg, opt);
        _settings = new MonitorSettingsService(scopes, opt);
        using (var s = _sp.CreateScope())
        {
            var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
            db.TargetDatabases.Add(new TargetDatabase { Id = 5, Name = "Pipeline SQL", MonitorEnabled = true, MonitorGroup = "QA", ConnectionStringProtected = protector.Protect(LocalDbAudit.Master + ";Initial Catalog=master") });
            db.SaveChanges();
        }
        _collector = new FleetCollector(targets, new MonitorService(targets, opt), _state, opt, _settings,
            new AlertEngine(scopes, _settings, NullLogger<AlertEngine>.Instance), new MetricsStore(scopes, opt, NullLogger<MetricsStore>.Instance), NullLogger<FleetCollector>.Instance);
    }

    public void Dispose() => _sp.Dispose();

    private async Task<List<MonitorAlert>> Alerts() { using var s = _sp.CreateScope(); return await s.ServiceProvider.GetRequiredService<AppDbContext>().MonitorAlerts.AsNoTracking().ToListAsync(); }

    [LocalDbFact]
    public async Task Polling_stores_samples_opens_alerts_after_they_are_sustained_and_resolves_them_when_thresholds_are_relaxed()
    {
        await _settings.SaveAsync(new AlertThresholds { OsMemWarn = 1, OsMemCrit = 2, DiskWarnGb = 100000, DiskCritGb = 99999, SustainPolls = 2, ResolvePolls = 2 }, default);

        await _collector.PollAllAsync(default);
        Assert.Empty(await Alerts());                                                  // one poll is not sustained yet
        await _collector.PollAllAsync(default);
        var open = await Alerts();
        Assert.Contains(open, a => a.TargetId == 5 && a.Kind == "memory" && a.Severity == "crit" && a.ClosedUtc == null);
        Assert.Contains(open, a => a.TargetId == 5 && a.Kind == "disk" && a.AlertKey.StartsWith("disk:") && a.Severity == "crit");

        using (var s = _sp.CreateScope())
        {
            var samples = await s.ServiceProvider.GetRequiredService<AppDbContext>().MonitorSamples.Where(x => x.TargetId == 5).ToListAsync();
            Assert.Equal(2, samples.Count);
            Assert.All(samples, x => { Assert.Equal(2, x.State); Assert.NotNull(x.OsMemUsed); Assert.NotNull(x.MinDiskFree); Assert.NotNull(x.Sessions); });
        }
        var status = _state.Get(5)!;
        Assert.Equal("crit", status.State); Assert.Equal("Pipeline SQL", status.Name); Assert.Equal("QA", status.Group);

        await _settings.SaveAsync(new AlertThresholds { SustainPolls = 2, ResolvePolls = 2, OsMemWarn = 100, OsMemCrit = 100, DiskWarnGb = 0, DiskCritGb = 0, DiskWarnPct = 0, DiskCritPct = 0, BackupAlerts = false }, default);
        await _collector.PollAllAsync(default);
        Assert.Contains(await Alerts(), a => a.Kind == "memory" && a.ClosedUtc == null);   // one clear poll: still open (no flapping)
        await _collector.PollAllAsync(default);
        Assert.All((await Alerts()).Where(a => a.Kind is "memory" or "disk"), a => Assert.NotNull(a.ClosedUtc));
        Assert.Equal("ok", _state.Get(5)!.State);
    }
}
