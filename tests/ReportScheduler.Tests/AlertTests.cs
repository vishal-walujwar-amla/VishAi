using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Alerts;

namespace ReportScheduler.Tests;

public class AlertRulesTests
{
    private static readonly AlertThresholds T = new();
    private static Dictionary<string, object?> M(params (string, object?)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);
    private static List<AlertCandidate> Eval(Dictionary<string, object?> m, IReadOnlyList<DiskVolume>? v = null, bool azure = false, AlertThresholds? t = null) => AlertRules.Evaluate(m, v, t ?? T, azure);

    [Fact]
    public void A_quiet_server_raises_nothing() =>
        Assert.Empty(Eval(M(("cpu_pct", 10), ("os_mem_used_pct", 50), ("ple_sec", 9000), ("blocked_requests", 0), ("longest_request_sec", 2), ("log_used_pct", 5), ("deadlocks_recent", 0))));

    [Theory]
    [InlineData(74, 0)] [InlineData(75, 1)] [InlineData(89.9, 1)] [InlineData(90, 2)] [InlineData(100, 2)]
    public void Cpu_thresholds(double cpu, int severity)
    {
        var c = Eval(M(("cpu_pct", cpu))).SingleOrDefault(x => x.Kind == "cpu");
        Assert.Equal(severity, c?.Severity ?? 0);
    }

    [Fact]
    public void Memory_rules_cover_os_memory_page_life_and_pending_grants()
    {
        Assert.Equal(1, Eval(M(("os_mem_used_pct", 91))).Single(x => x.Key == "os_memory").Severity);
        Assert.Equal(2, Eval(M(("os_mem_used_pct", 96))).Single(x => x.Key == "os_memory").Severity);
        Assert.Contains(Eval(M(("ple_sec", 120))), x => x.Key == "ple");
        Assert.DoesNotContain(Eval(M(("ple_sec", 120)), azure: true), x => x.Key == "ple");              // not meaningful on Azure SQL Database
        Assert.DoesNotContain(Eval(M(("os_mem_used_pct", 99)), azure: true), x => x.Key == "os_memory");
        Assert.Contains(Eval(M(("memory_grants_pending", 3))), x => x.Key == "memory_grants");
    }

    [Fact]
    public void Each_disk_volume_is_judged_on_percent_and_on_gigabytes()
    {
        var vols = new[]
        {
            new DiskVolume("C:\\", 100, 60, 60), new DiskVolume("D:\\", 1000, 90, 9),      // 9% free: critical by percent
            new DiskVolume("E:\\", 50, 6, 12),                                              // 12% free but only 6 GB: warning by size
            new DiskVolume("F:\\", 20, 2, 10),                                              // 2 GB: critical by size
        };
        var found = Eval(M(), vols).Where(x => x.Kind == "disk").ToDictionary(x => x.Key);
        Assert.False(found.ContainsKey("disk:C:\\"));
        Assert.Equal(2, found["disk:D:\\"].Severity);
        Assert.Equal(1, found["disk:E:\\"].Severity);
        Assert.Equal(2, found["disk:F:\\"].Severity);
        Assert.Contains("D:\\", found["disk:D:\\"].Title);
    }

    [Fact]
    public void A_volume_listed_twice_gives_one_alert_judged_by_its_worst_row()
    {
        // seen on a real server: the same C:\ came back twice, which made the alert engine throw for the whole poll
        var vols = new[] { new DiskVolume("C:\\", 100, 20, 20), new DiskVolume("c:\\", 100, 3, 3), new DiskVolume("C:\\", 100, 3, 3) };
        var disk = Assert.Single(Eval(M(), vols), x => x.Kind == "disk");
        Assert.Equal(2, disk.Severity); Assert.Contains("3", disk.Title);
    }

    [Fact]
    public void Without_a_volume_list_the_single_smallest_figure_is_used()
    {
        Assert.Equal(2, Eval(M(("min_disk_free_pct", 4))).Single(x => x.Kind == "disk").Severity);
        Assert.Empty(Eval(M(("min_disk_free_pct", 60))));
    }

    [Fact]
    public void Log_fullness_names_the_database()
    {
        var c = Eval(M(("log_used_pct", 93), ("log_used_db", "ZnodeDb"))).Single(x => x.Kind == "log");
        Assert.Equal(2, c.Severity); Assert.Equal("log:ZnodeDb", c.Key); Assert.Contains("ZnodeDb", c.Title);
        Assert.Equal(1, Eval(M(("log_used_pct", 82), ("log_used_db", "X"))).Single(x => x.Kind == "log").Severity);
    }

    [Fact]
    public void Blocking_long_requests_open_transactions_deadlocks_backups_and_jobs()
    {
        Assert.Equal(1, Eval(M(("blocked_requests", 1))).Single(x => x.Kind == "blocking").Severity);
        Assert.Equal(2, Eval(M(("blocked_requests", 7))).Single(x => x.Kind == "blocking").Severity);
        Assert.Equal(2, Eval(M(("longest_request_sec", 4000))).Single(x => x.Kind == "longrunning").Severity);
        Assert.Contains(Eval(M(("oldest_open_tran_sec", 900))), x => x.Kind == "opentran");
        Assert.Contains(Eval(M(("deadlocks_recent", 4))), x => x.Kind == "deadlock");
        Assert.DoesNotContain(Eval(M(("deadlocks_recent", 2))), x => x.Kind == "deadlock");
        Assert.Contains(Eval(M(("dbs_missing_backup", 2))), x => x.Kind == "backup");
        Assert.Contains(Eval(M(("failed_jobs_24h", 1))), x => x.Kind == "jobs");
        Assert.DoesNotContain(Eval(M(("dbs_missing_backup", 2), ("failed_jobs_24h", 1)), t: new AlertThresholds { BackupAlerts = false }), x => x.Kind is "backup" or "jobs");
        Assert.Equal(2, Eval(M(("db_not_online", 1))).Single(x => x.Kind == "database").Severity);
    }

    [Fact]
    public void Azure_resource_limits_are_alerted_per_resource()
    {
        var f = Eval(M(("data_io_pct", 95), ("log_write_pct", 80), ("worker_pct", 10)), azure: true).Where(x => x.Kind == "io").ToDictionary(x => x.Key);
        Assert.Equal(2, f["data_io_pct"].Severity); Assert.Equal(1, f["log_write_pct"].Severity); Assert.False(f.ContainsKey("worker_pct"));
    }

    [Fact]
    public void Missing_or_null_metrics_never_raise_anything() =>
        Assert.Empty(Eval(M(("cpu_pct", null), ("blocked_requests", null), ("log_used_pct", null), ("os_mem_used_pct", "not a number"))));

    [Fact]
    public void Saved_thresholds_are_kept_sane()
    {
        var t = new AlertThresholds { CpuWarn = 95, CpuCrit = 50, DiskWarnPct = 5, DiskCritPct = 30, SustainPolls = 0, ResolvePolls = 999, LogUsedWarn = -5, BlockedWarn = 0 };
        t.Normalize();
        Assert.True(t.CpuCrit >= t.CpuWarn); Assert.True(t.DiskCritPct <= t.DiskWarnPct);
        Assert.Equal(1, t.SustainPolls); Assert.Equal(20, t.ResolvePolls); Assert.True(t.LogUsedWarn >= 1); Assert.Equal(1, t.BlockedWarn);
    }
}

public class AlertEngineTests : IDisposable
{
    private sealed class FakeNotifier : AlertNotifier
    {
        public List<string> Sent { get; } = new();
        public FakeNotifier() : base(null!) { }
        public override Task SendAsync(AlertThresholds t, string server, IReadOnlyList<MonitorAlert> opened, IReadOnlyList<MonitorAlert> resolved, CancellationToken ct)
        {
            Sent.Add($"{server}: +{opened.Count} -{resolved.Count} [{string.Join("|", opened.Select(a => a.Severity + ":" + a.Title))}]");
            return Task.CompletedTask;
        }
    }

    private readonly ServiceProvider _sp;
    private readonly FakeNotifier _mail = new();
    private readonly MonitorSettingsService _settings;

    public AlertEngineTests()
    {
        var name = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name));
        services.AddSingleton<AlertNotifier>(_mail);
        _sp = services.BuildServiceProvider();
        _settings = new MonitorSettingsService(_sp.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MonitorOptions()));
    }

    public void Dispose() => _sp.Dispose();

    private AlertEngine NewEngine() => new(_sp.GetRequiredService<IServiceScopeFactory>(), _settings, NullLogger<AlertEngine>.Instance);
    private static AlertCandidate Cpu(double v) => new("cpu", "cpu", v >= 90 ? 2 : 1, $"CPU {v:0}%", null, v);
    private async Task<List<MonitorAlert>> All() { using var s = _sp.CreateScope(); return await s.ServiceProvider.GetRequiredService<AppDbContext>().MonitorAlerts.AsNoTracking().OrderBy(a => a.Id).ToListAsync(); }

    [Fact]
    public async Task A_short_spike_does_not_alert_but_a_sustained_condition_does_and_does_not_duplicate()
    {
        var e = NewEngine();
        await e.ProcessAsync(1, "Prod1", new[] { Cpu(95) }, true, default);
        await e.ProcessAsync(1, "Prod1", new[] { Cpu(95) }, true, default);
        Assert.Empty(await All());                                         // 2 polls < the 3 needed for CPU
        await e.ProcessAsync(1, "Prod1", new[] { Cpu(96) }, true, default);
        var a = Assert.Single(await All());
        Assert.Equal("crit", a.Severity); Assert.Equal("Prod1", a.TargetName); Assert.Null(a.ClosedUtc);

        await e.ProcessAsync(1, "Prod1", new[] { Cpu(97) }, true, default);
        await e.ProcessAsync(1, "Prod1", new[] { Cpu(98) }, true, default);
        var again = Assert.Single(await All());
        Assert.True(again.Occurrences >= 3); Assert.Equal("CPU 98%", again.Title);
    }

    [Fact]
    public async Task A_spike_that_clears_before_it_is_sustained_never_opens()
    {
        var e = NewEngine();
        await e.ProcessAsync(1, "P", new[] { Cpu(95) }, true, default);
        await e.ProcessAsync(1, "P", new[] { Cpu(95) }, true, default);
        await e.ProcessAsync(1, "P", Array.Empty<AlertCandidate>(), true, default);
        await e.ProcessAsync(1, "P", new[] { Cpu(95) }, true, default);
        await e.ProcessAsync(1, "P", new[] { Cpu(95) }, true, default);
        Assert.Empty(await All());                                         // the counter restarted when it cleared
    }

    [Fact]
    public async Task An_alert_resolves_only_after_it_stays_clear_and_a_later_problem_is_a_new_alert()
    {
        var e = NewEngine();
        var disk = new AlertCandidate("disk", "disk:D:\\", 2, "D:\\ 4% free", null, 4);
        await e.ProcessAsync(1, "P", new[] { disk }, true, default);
        await e.ProcessAsync(1, "P", new[] { disk }, true, default);
        Assert.Null(Assert.Single(await All()).ClosedUtc);

        await e.ProcessAsync(1, "P", Array.Empty<AlertCandidate>(), true, default);
        Assert.Null((await All()).Single().ClosedUtc);                     // one clear poll is not enough (flapping)
        await e.ProcessAsync(1, "P", Array.Empty<AlertCandidate>(), true, default);
        Assert.NotNull((await All()).Single().ClosedUtc);

        await e.ProcessAsync(1, "P", new[] { disk }, true, default);
        await e.ProcessAsync(1, "P", new[] { disk }, true, default);
        var all = await All();
        Assert.Equal(2, all.Count); Assert.Null(all[1].ClosedUtc);
    }

    [Fact]
    public async Task A_warning_that_gets_worse_is_escalated_and_each_volume_is_its_own_alert()
    {
        var e = NewEngine();
        AlertCandidate Vol(string v, int sev) => new("disk", "disk:" + v, sev, $"{v} low", null, 5);
        await e.ProcessAsync(1, "P", new[] { Vol("C:", 1), Vol("D:", 1) }, true, default);
        await e.ProcessAsync(1, "P", new[] { Vol("C:", 1), Vol("D:", 1) }, true, default);
        Assert.Equal(2, (await All()).Count);
        await e.ProcessAsync(1, "P", new[] { Vol("C:", 1), Vol("D:", 2) }, true, default);
        var d = (await All()).Single(a => a.AlertKey == "disk:D:");
        Assert.Equal("crit", d.Severity);
        Assert.Equal("warn", (await All()).Single(a => a.AlertKey == "disk:C:").Severity);
    }

    [Fact]
    public async Task An_unreachable_server_alerts_and_silence_does_not_resolve_other_alerts()
    {
        var e = NewEngine();
        var blocking = new AlertCandidate("blocking", "blocking", 1, "2 blocked", null, 2);
        await e.ProcessAsync(1, "P", new[] { blocking }, true, default);
        await e.ProcessAsync(1, "P", new[] { blocking }, true, default);

        var down = new AlertCandidate("offline", "offline", 2, "Server unreachable");
        await e.ProcessAsync(1, "P", new[] { down }, false, default);
        await e.ProcessAsync(1, "P", new[] { down }, false, default);
        await e.ProcessAsync(1, "P", new[] { down }, false, default);
        var all = await All();
        Assert.Contains(all, a => a.Kind == "offline" && a.ClosedUtc == null);
        Assert.Null(all.Single(a => a.Kind == "blocking").ClosedUtc);      // we could not look, so nothing was cleared

        await e.ProcessAsync(1, "P", Array.Empty<AlertCandidate>(), true, default);
        await e.ProcessAsync(1, "P", Array.Empty<AlertCandidate>(), true, default);
        Assert.All(await All(), a => Assert.NotNull(a.ClosedUtc));          // back up and healthy: both resolve
    }

    [Fact]
    public async Task After_a_restart_an_open_alert_is_continued_not_duplicated_and_a_stale_one_still_resolves()
    {
        var first = NewEngine();
        var b = new AlertCandidate("blocking", "blocking", 1, "1 blocked", null, 1);
        await first.ProcessAsync(1, "P", new[] { b }, true, default);
        await first.ProcessAsync(1, "P", new[] { b }, true, default);

        var restarted = NewEngine();                                        // new process: no in-memory counters
        await restarted.ProcessAsync(1, "P", new[] { b }, true, default);
        await restarted.ProcessAsync(1, "P", new[] { b }, true, default);
        Assert.Single(await All());

        var other = NewEngine();
        await other.ProcessAsync(1, "P", Array.Empty<AlertCandidate>(), true, default);
        await other.ProcessAsync(1, "P", Array.Empty<AlertCandidate>(), true, default);
        Assert.NotNull((await All()).Single().ClosedUtc);
    }

    [Fact]
    public async Task Servers_are_independent_and_alerts_can_be_switched_off()
    {
        var e = NewEngine();
        var b = new AlertCandidate("blocking", "blocking", 1, "1 blocked", null, 1);
        await e.ProcessAsync(1, "A", new[] { b }, true, default); await e.ProcessAsync(1, "A", new[] { b }, true, default);
        await e.ProcessAsync(2, "B", new[] { b }, true, default);
        Assert.Single(await All());                                         // B has only had one poll
        await _settings.SaveAsync(new AlertThresholds { AlertsEnabled = false }, default);
        await e.ProcessAsync(2, "B", new[] { b }, true, default); await e.ProcessAsync(2, "B", new[] { b }, true, default);
        Assert.Single(await All());
    }

    [Fact]
    public async Task Emails_go_out_for_critical_alerts_once_and_again_on_resolution_when_enabled()
    {
        await _settings.SaveAsync(new AlertThresholds { EmailEnabled = true, Emails = "dba@corp.test; ops@corp.test" }, default);
        var e = NewEngine();
        var warn = new AlertCandidate("blocking", "blocking", 1, "1 blocked", null, 1);
        var crit = new AlertCandidate("disk", "disk:D:", 2, "D: 3% free", null, 3);
        await e.ProcessAsync(1, "P", new[] { warn, crit }, true, default);
        await e.ProcessAsync(1, "P", new[] { warn, crit }, true, default);
        Assert.Single(_mail.Sent);                                          // only the critical one; warnings are quiet by default
        Assert.Contains("crit:D: 3% free", _mail.Sent[0]); Assert.DoesNotContain("blocked", _mail.Sent[0]);

        await e.ProcessAsync(1, "P", new[] { warn, crit }, true, default);  // still firing: no repeat
        Assert.Single(_mail.Sent);

        await e.ProcessAsync(1, "P", new[] { warn }, true, default);
        await e.ProcessAsync(1, "P", new[] { warn }, true, default);        // disk cleared
        Assert.Equal(2, _mail.Sent.Count); Assert.Contains("-1", _mail.Sent[1]);
    }

    [Fact]
    public async Task Warnings_are_emailed_only_when_asked_for()
    {
        await _settings.SaveAsync(new AlertThresholds { EmailEnabled = true, Emails = "dba@corp.test", EmailOnWarning = true }, default);
        var e = NewEngine();
        var warn = new AlertCandidate("blocking", "blocking", 1, "1 blocked", null, 1);
        await e.ProcessAsync(1, "P", new[] { warn }, true, default); await e.ProcessAsync(1, "P", new[] { warn }, true, default);
        Assert.Single(_mail.Sent); Assert.Contains("warn:", _mail.Sent[0]);
    }

    [Fact]
    public void Recipient_lists_are_parsed_leniently() =>
        Assert.Equal(new[] { "a@x.test", "b@x.test", "c@x.test" }, AlertNotifier.Recipients(" a@x.test; b@x.test,\nc@x.test ;; A@X.TEST "));
}

public class MetricsStoreTests
{
    private static MonitorSample S(DateTime t, double? cpu, int? blocked = 0, byte state = 0) => new() { SampledUtc = t, Cpu = cpu, Blocked = blocked, State = state, Sessions = 10, Deadlocks = 1 };

    [Fact]
    public void Samples_are_bucketed_averaged_and_keep_the_peak_and_worst_state()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = new List<MonitorSample>();
        for (var i = 0; i < 600; i++) rows.Add(S(from.AddSeconds(i * 30), i % 100, i == 7 ? 4 : 0, (byte)(i == 7 ? 2 : 0)));      // 5 hours of 30 s samples
        var pts = MetricsStore.Bucket(rows, from, from.AddHours(5), maxPoints: 60);
        Assert.InRange(pts.Count, 55, 60);
        Assert.All(pts, p => { Assert.NotNull(p.Cpu); Assert.True(p.CpuMax >= p.Cpu); });
        Assert.Equal(2, pts[0].State); Assert.Equal(4, pts[0].Blocked);       // the one bad sample is not averaged away
        Assert.Equal(0, pts[^1].State);
        Assert.Equal(pts.OrderBy(p => p.T).Select(p => p.T), pts.Select(p => p.T));
    }

    [Fact]
    public void Gaps_and_missing_metrics_do_not_crash_or_invent_data()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = new[] { S(from.AddMinutes(1), null), S(from.AddMinutes(2), null), S(from.AddHours(3), 50) };
        var pts = MetricsStore.Bucket(rows, from, from.AddHours(4), 40);
        Assert.Equal(2, pts.Count);
        Assert.Null(pts[0].Cpu); Assert.Null(pts[0].CpuMax); Assert.Equal(50, pts[1].Cpu);
        Assert.Empty(MetricsStore.Bucket(Array.Empty<MonitorSample>(), from, from.AddHours(1), 50));
        Assert.Equal(2, pts[0].Deadlocks);                                    // deadlocks are summed, not averaged
    }

    [Fact]
    public async Task Samples_are_stored_and_a_failing_store_never_throws()
    {
        var name = Guid.NewGuid().ToString();
        var sc = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
        var store = new MetricsStore(sc.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MonitorOptions()), NullLogger<MetricsStore>.Instance);
        await store.WriteAsync(new[] { S(DateTime.UtcNow, 12), S(DateTime.UtcNow, 14) }, default);
        using (var scope = sc.CreateScope()) Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<AppDbContext>().MonitorSamples.CountAsync());
        Assert.Single(await store.HistoryAsync(0, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1), 50, default));
        Assert.Empty(await store.HistoryAsync(99, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1), 50, default));      // another server
        await store.WriteAsync(Array.Empty<MonitorSample>(), default);
    }
}

public class MonitorSettingsServiceTests
{
    [Fact]
    public async Task Settings_default_to_appsettings_and_saved_values_win_and_are_normalized()
    {
        var name = Guid.NewGuid().ToString();
        var sc = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
        var svc = new MonitorSettingsService(sc.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MonitorOptions { CpuWarn = 60, CpuCrit = 85 }));
        var d = await svc.GetAsync(default);
        Assert.Equal(60, d.CpuWarn); Assert.Equal(85, d.CpuCrit);

        await svc.SaveAsync(new AlertThresholds { CpuWarn = 95, CpuCrit = 40, Emails = "x@y.test", Popups = false }, default);
        var saved = await svc.GetAsync(default, force: true);
        Assert.Equal(95, saved.CpuWarn); Assert.Equal(95, saved.CpuCrit);      // crit can never be below warn
        Assert.False(saved.Popups); Assert.Equal("x@y.test", saved.Emails);

        var other = new MonitorSettingsService(sc.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MonitorOptions()));
        Assert.Equal(95, (await other.GetAsync(default)).CpuWarn);              // persisted, not just cached
    }
}
