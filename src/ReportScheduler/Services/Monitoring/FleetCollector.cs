using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Alerts;

namespace ReportScheduler.Services.Monitoring;

/// <summary>Latest health of one monitored server, as shown on the tiles and in the fleet table.</summary>
public sealed class InstanceStatus
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string Server { get; set; } = "";
    public string? Database { get; set; }
    /// <summary>SQL Server | Azure SQL Database | Azure SQL Managed Instance (null until the first successful poll).</summary>
    public string? Platform { get; set; }
    public bool IsAzure { get; set; }
    public bool IsBuiltIn { get; set; }
    public bool AllowChanges { get; set; }
    /// <summary>pending | ok | warn | crit | offline | vpn (its network zone, e.g. the EST VPN, is not connected)</summary>
    public string State { get; set; } = "pending";
    /// <summary>Network zone (EST / CST VPN, Azure) or null when unknown.</summary>
    public string? Zone { get; set; }
    public List<string> Alerts { get; set; } = new();
    /// <summary>The conditions found on the last poll, with their severity (1 warning, 2 critical), for the tile chips.</summary>
    public List<Finding> Findings { get; set; } = new();
    public Dictionary<string, object?> Metrics { get; set; } = new();
    public List<DiskVolume> Volumes { get; set; } = new();
    public List<double> CpuHistory { get; set; } = new();
    public string? Error { get; set; }
    public DateTime? LastPolledUtc { get; set; }
    public long PollMs { get; set; }
}

/// <summary>One condition on a server right now (a chip on its tile).</summary>
public sealed record Finding(string Kind, string Title, int Severity);

/// <summary>Holds the latest status of every monitored server (in memory; it is rebuilt after a restart within one poll).</summary>
public sealed class FleetState
{
    private readonly ConcurrentDictionary<int, InstanceStatus> _items = new();
    public IReadOnlyCollection<InstanceStatus> All => _items.Values.OrderBy(s => s.IsBuiltIn).ThenBy(s => s.Group, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    public void Set(InstanceStatus s) => _items[s.Id] = s;
    public InstanceStatus? Get(int id) => _items.TryGetValue(id, out var s) ? s : null;
    public void RetainOnly(ISet<int> ids)
    {
        foreach (var k in _items.Keys) if (!ids.Contains(k)) _items.TryRemove(k, out _);
    }
}

/// <summary>Turns raw metrics into a state + the reasons, using the same rules as the alerts. Pure, so it is unit-tested.</summary>
public static class HealthEvaluator
{
    public static (string State, List<string> Alerts) Evaluate(IReadOnlyDictionary<string, object?> m, MonitorOptions o, bool isAzureDb)
        => Evaluate(m, null, AlertThresholds.FromOptions(o), isAzureDb);

    public static (string State, List<string> Alerts) Evaluate(IReadOnlyDictionary<string, object?> m, IReadOnlyList<DiskVolume>? volumes, AlertThresholds t, bool isAzureDb)
    {
        var found = AlertRules.Evaluate(m, volumes, t, isAzureDb);
        return (StateOf(found), found.Select(c => c.Title).ToList());
    }

    public static string StateOf(IReadOnlyCollection<AlertCandidate> found)
    {
        var worst = found.Count == 0 ? 0 : found.Max(c => c.Severity);
        return worst >= 2 ? "crit" : worst == 1 ? "warn" : "ok";
    }
}

/// <summary>Polls every monitored server on a timer. Light DMV reads only; a failing server never stops the loop.</summary>
public sealed class FleetCollector : BackgroundService
{
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly FleetState _state;
    private readonly MonitorOptions _opt;
    private readonly MonitorSettingsService _settings;
    private readonly AlertEngine _alerts;
    private readonly MetricsStore _store;
    private readonly ILogger<FleetCollector> _log;
    private readonly ConcurrentDictionary<int, List<double>> _cpu = new();
    private readonly RateTracker _rates = new();
    private readonly SemaphoreSlim _refreshNow = new(0, 1);
    private readonly NetworkZones _zones;
    private readonly ConcurrentDictionary<int, bool> _zoneRead = new();

    public FleetCollector(MonitorTargets targets, MonitorService monitor, FleetState state, IOptions<MonitorOptions> opt, MonitorSettingsService settings,
        AlertEngine alerts, MetricsStore store, ILogger<FleetCollector> log, NetworkZones? zones = null)
    {
        _targets = targets; _monitor = monitor; _state = state; _opt = opt.Value; _settings = settings; _alerts = alerts; _store = store; _log = log;
        _zones = zones ?? targets.Zones;
    }

    /// <summary>Ask the loop to poll now instead of waiting for the next tick.</summary>
    public void RequestRefresh()
    {
        try { _refreshNow.Release(); } catch (SemaphoreFullException) { /* already queued */ }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_opt.Enabled) { _log.LogInformation("Monitoring is disabled (Monitor:Enabled = false)."); return; }
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ConfigureAwait(false);   // let start-up finish first
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PollAllAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Monitoring poll failed."); }

            try
            {
                await _refreshNow.WaitAsync(TimeSpan.FromSeconds(Math.Max(10, _opt.PollSeconds)), stoppingToken);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task PollAllAsync(CancellationToken ct)
    {
        var targets = await _targets.ListMonitoredAsync(ct);
        var ids = targets.Select(t => t.Id).ToHashSet();
        _state.RetainOnly(ids);
        var thresholds = await _settings.GetAsync(ct);
        var samples = new ConcurrentBag<MonitorSample>();
        using var gate = new SemaphoreSlim(Math.Max(1, _opt.MaxConcurrentPolls));
        var results = new ConcurrentDictionary<int, (InstanceStatus Status, List<AlertCandidate> Found, bool NetworkFailure)>();

        // A zone that was down (its VPN not connected): try only one of its servers, the one tried longest ago, with a short connect timeout.
        var wasDown = _zones.All.Where(z => z.Down).Select(z => z.Zone).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var waiting = new Dictionary<string, List<MonitorTarget>>(StringComparer.OrdinalIgnoreCase);
        var probes = new HashSet<int>();
        foreach (var g in targets.Where(t => t.Zone is not null && wasDown.Contains(t.Zone)).GroupBy(t => t.Zone!, StringComparer.OrdinalIgnoreCase))
        {
            var probe = g.OrderBy(t => _state.Get(t.Id)?.LastPolledUtc ?? DateTime.MinValue).First();
            probes.Add(probe.Id);
            waiting[g.Key] = g.Where(t => t.Id != probe.Id).ToList();
        }
        var skipped = waiting.Values.SelectMany(l => l).Select(t => t.Id).ToHashSet();

        async Task PollMany(IEnumerable<MonitorTarget> list) => await Task.WhenAll(list.Select(async t =>
        {
            await gate.WaitAsync(ct);
            try { results[t.Id] = await PollOneCoreAsync(t, thresholds, ct, probe: probes.Contains(t.Id)); }
            finally { gate.Release(); }
        }));

        await PollMany(targets.Where(t => !skipped.Contains(t.Id)));
        // A probe answered: that VPN is back, so its other servers are polled now rather than a poll later.
        var back = targets.Where(t => probes.Contains(t.Id) && results.TryGetValue(t.Id, out var r) && r.Status.State != "offline").Select(t => t.Zone!).ToList();
        if (back.Count > 0) await PollMany(back.SelectMany(z => waiting[z]));

        // Judge the zones on this poll's outcomes, before any alert: a whole VPN going away is one fact, not one outage per server.
        var now = DateTime.UtcNow;
        var judged = ZoneRules.Judge(targets.Select(t => (t.Zone, results.ContainsKey(t.Id),
            results.TryGetValue(t.Id, out var r) && r.Status.State != "offline", results.TryGetValue(t.Id, out var r2) && r2.NetworkFailure)), wasDown);
        foreach (var (zone, down, _, servers) in judged)
        {
            var prev = _zones.Get(zone);
            _zones.Set(new ZoneStatus(zone, down, down ? (prev is { Down: true } ? prev.SinceUtc : now) : null, now, servers,
                down ? "No server of this zone answered." : null));
            if (down && prev is not { Down: true }) _log.LogWarning("Network zone {Zone} is not connected: none of its {Count} servers answer.", zone, servers);
            else if (!down && prev is { Down: true }) _log.LogInformation("Network zone {Zone} is connected again.", zone);
        }
        _zones.RetainOnly(judged.Select(j => j.Zone).ToHashSet(StringComparer.OrdinalIgnoreCase));

        foreach (var t in targets)
        {
            if (t.Zone is not null && _zones.Get(t.Zone) is { Down: true } z)
            {
                // Behind a disconnected VPN: no sample, no alert (neither raised nor cleared), one clear reason on the tile.
                var prev = _state.Get(t.Id);
                _state.Set(new InstanceStatus
                {
                    Id = t.Id, Name = t.Name, Group = t.Group, Server = t.Server, Database = t.Connection.InitialCatalog, Zone = t.Zone,
                    IsBuiltIn = t.IsBuiltIn, AllowChanges = t.AllowChanges, Platform = prev?.Platform, IsAzure = prev?.IsAzure ?? false,
                    State = "vpn", Error = ZoneRules.DownMessage(z), LastPolledUtc = results.ContainsKey(t.Id) ? now : prev?.LastPolledUtc,
                    Findings = new List<Finding> { new("vpn", ZoneRules.Label(z.Zone) + " not connected", 1) }, CpuHistory = prev?.CpuHistory ?? new List<double>()
                });
                continue;
            }
            if (!results.TryGetValue(t.Id, out var res)) continue;
            _state.Set(res.Status);
            samples.Add(ToSample(res.Status));
            try { await _alerts.ProcessAsync(t.Id, t.Name, res.Found, reachable: res.Status.State != "offline", ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Alert processing failed for {Target}.", t.Name); }
        }
        await _store.WriteAsync(samples, ct);
    }

    public async Task<InstanceStatus> PollOneAsync(MonitorTarget t, CancellationToken ct)
    {
        var thresholds = await _settings.GetAsync(ct);
        return (await PollOneCoreAsync(t, thresholds, ct)).Status;
    }

    /// <param name="probe">The one server tried in a zone that was down: a short connect timeout, so a still-missing VPN costs seconds.</param>
    private async Task<(InstanceStatus Status, List<AlertCandidate> Found, bool NetworkFailure)> PollOneCoreAsync(MonitorTarget t, AlertThresholds thresholds, CancellationToken ct, bool probe = false)
    {
        using var _bypass = NetworkZones.Bypass();   // the poller is the judge of the zones, so it always tries
        var opened = false; var networkFailure = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var s = new InstanceStatus
        {
            Id = t.Id, Name = t.Name, Group = t.Group, Server = t.Server, Database = t.Connection.InitialCatalog, Zone = t.Zone,
            IsBuiltIn = t.IsBuiltIn, AllowChanges = t.AllowChanges, LastPolledUtc = DateTime.UtcNow
        };
        var found = new List<AlertCandidate>();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(20, _opt.PanelTimeoutSeconds)));

            var platform = await _monitor.DetectPlatformAsync(t, timeout.Token);
            s.Platform = platform.Label();
            s.IsAzure = platform != SqlPlatform.OnPrem;
            var args = new Dictionary<string, string?> { ["fullHours"] = thresholds.BackupMaxHours.ToString(CultureInfo.InvariantCulture), ["graceHours"] = thresholds.BackupMaxHours.ToString(CultureInfo.InvariantCulture) };
            var limited = new List<string>();
            // A connection to an Azure logical server's master database watches the whole server (every database), not one database.
            var serverScope = platform == SqlPlatform.AzureDb && string.Equals(t.Connection.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase);
            if (serverScope) s.Metrics["azure_scope"] = "server";

            // A network blip must not read as an outage: one more try after a short pause when the connection itself fails.
            SqlConnection conn;
            if (probe) conn = await _targets.OpenAsync(t, null, timeout.Token, connectTimeout: 8);
            else
            {
                try { conn = await _targets.OpenAsync(t, null, timeout.Token); }
                catch (Exception first) when (first is not OperationCanceledException && ConnectionChecker.IsTransient(first))
                {
                    await Task.Delay(2000, timeout.Token);
                    conn = await _targets.OpenAsync(t, null, timeout.Token);
                }
            }
            await using var _conn = conn;
            opened = true;
            await DetectZoneAsync(t, conn, platform, s, timeout.Token);

            // One small query at a time. A missing permission means "reachable but limited", never "offline": the server answered.
            async Task Step(string key, bool optional)
            {
                var sql = MonitorQueries.Get(MonitorQueries.FleetKey(key, platform, t.Connection.InitialCatalog), platform, thresholds.IgnoredDatabases);
                if (sql is null) return;
                try
                {
                    var sets = await SqlRunner.RunAsync(conn, sql, MonitorQueries.BuildParameters(args), 25, 1, timeout.Token);
                    Merge(s.Metrics, sets.FirstOrDefault());
                }
                catch (Exception ex) when (optional && ex is not OperationCanceledException)
                {
                    s.Metrics[key + "_error"] = MonitorService.FriendlyError(ex);   // e.g. msdb not readable: a note, not an outage
                }
                catch (Exception ex) when (ex is not OperationCanceledException && MonitorService.IsPermissionError(ex))
                {
                    limited.Add(key);
                    s.Metrics[key + "_error"] = MonitorService.FriendlyError(ex);
                }
            }
            await Step("fleetSessions", optional: false);
            await Step("fleetCore", optional: false);
            await Step("fleetTran", optional: true);
            await Step("fleetExtras", optional: true);
            await Step("fleetPerf", optional: true);
            await Step("fleetDbs", optional: true);
            await Step("fleetAgent", optional: true);

            // Azure SQL connected to master cannot read performance counters there: read the request counter from the busiest database
            // (it is an instance-level counter, so it describes the host or elastic pool that database lives on).
            if (serverScope && s.Metrics.GetValueOrDefault("busiest_db")?.ToString() is { Length: > 0 } busiest)
            {
                try
                {
                    await using var dbConn = await _targets.OpenAsync(t, busiest, timeout.Token);
                    var rpmSql = MonitorQueries.Get("fleetRpm", platform);
                    var sets = rpmSql is null ? null : await SqlRunner.RunAsync(dbConn, rpmSql, null, 15, 1, timeout.Token);
                    Merge(s.Metrics, sets?.FirstOrDefault());
                    s.Metrics["rpm_source"] = busiest;
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { s.Metrics["rpm_error"] = MonitorService.FriendlyError(ex); }
            }

            try
            {
                var vsql = MonitorQueries.Get(MonitorQueries.FleetKey("fleetVolumes", platform, t.Connection.InitialCatalog), platform, thresholds.IgnoredDatabases);
                if (vsql is not null)
                {
                    var vs = await SqlRunner.RunAsync(conn, vsql, null, 25, 64, timeout.Token);
                    foreach (var r in vs.FirstOrDefault()?.Rows ?? new())
                        s.Volumes.Add(new DiskVolume(r[0]?.ToString() ?? "?", D(r[1]), D(r[2]), D(r[3])));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { s.Metrics["fleetVolumes_error"] = MonitorService.FriendlyError(ex); }

            _rates.Apply(t.Id, s.Metrics, DateTime.UtcNow);
            // The fullest volume is the headline disk figure (the per-volume list is what the alerts and the dashboard use).
            if (s.Volumes.Any(v => v.FreePct.HasValue)) s.Metrics["min_disk_free_pct"] = s.Volumes.Where(v => v.FreePct.HasValue).Min(v => v.FreePct!.Value);
            s.Metrics["mem_used_pct"] = s.IsAzure && platform == SqlPlatform.AzureDb ? s.Metrics.GetValueOrDefault("memory_pct") : s.Metrics.GetValueOrDefault("os_mem_used_pct") ?? s.Metrics.GetValueOrDefault("memory_pct");

            // Names, sizes and sessions behind the three vague counters (databases without a backup, a full log, an open transaction):
            // read only when the cheap number says something may be wrong, so a healthy server costs nothing extra.
            var ctx = new AlertContext { BackupMaxHours = thresholds.BackupMaxHours };
            if (platform == SqlPlatform.OnPrem)
            {
                async Task<ResultSetDto?> Rows(string key)
                {
                    var sql = MonitorQueries.Get(key, platform, thresholds.IgnoredDatabases);
                    if (sql is null) return null;
                    try { return (await SqlRunner.RunAsync(conn, sql, MonitorQueries.BuildParameters(args), 25, 200, timeout.Token)).FirstOrDefault(); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { s.Metrics[key + "_error"] = MonitorService.FriendlyError(ex); return null; }   // the summary rules still apply
                }
                if (thresholds.BackupAlerts && D(s.Metrics.GetValueOrDefault("dbs_missing_backup")) is > 0 && await Rows("fleetBackupGaps") is { } gaps) ctx.BackupGaps = AlertContextReader.BackupGaps(gaps);
                if (D(s.Metrics.GetValueOrDefault("log_used_pct")) is >= 50 && await Rows("fleetLogs") is { } logs) ctx.Logs = AlertContextReader.Logs(logs);
                if (D(s.Metrics.GetValueOrDefault("oldest_open_tran_sec")) is { } oldest && oldest >= thresholds.OpenTranWarnSec && await Rows("fleetTranDetail") is { } trans) ctx.OpenTrans = AlertContextReader.OpenTrans(trans);
            }
            found = AlertRules.Evaluate(s.Metrics, s.Volumes, thresholds, platform == SqlPlatform.AzureDb, ctx);
            if (limited.Count > 0)
            {
                var perm = platform == SqlPlatform.AzureDb ? "VIEW DATABASE PERFORMANCE STATE" : "VIEW SERVER STATE";
                s.Alerts.Add($"Limited visibility: the monitoring login needs {perm} (see sql/create-monitoring-login.sql)");
            }
            s.State = HealthEvaluator.StateOf(found);
            if (limited.Count > 0 && s.State == "ok") s.State = "warn";
            s.Alerts.AddRange(found.Select(c => c.Title));
            s.Findings = found.Select(c => new Finding(c.Kind, c.Title, c.Severity)).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Before the connection opened, silence (no route, refused, timed out) points at the network; an error the server sent back does not.
            networkFailure = !opened && (ZoneRules.IsNetworkFailure(ex) || ex is OperationCanceledException);
            s.State = "offline";
            s.Error = MonitorService.FriendlyError(ex);
            s.Alerts = new List<string> { "Unreachable: " + s.Error };
            found = new List<AlertCandidate> { new("offline", "offline", 2, "Server unreachable", s.Error) };
            s.Findings = new List<Finding> { new("offline", "Server unreachable", 2) };
            // Warning once when it goes down (the real reason, not the friendly text), debug while it stays down.
            if (_state.Get(t.Id)?.State != "offline") _log.LogWarning("Monitoring poll of {Target} failed: {Reason} [{Type}]", t.Name, ex.GetBaseException().Message, ex.GetBaseException().GetType().Name);
            else _log.LogDebug(ex, "Monitoring poll of {Target} failed.", t.Name);
        }
        sw.Stop();
        s.PollMs = sw.ElapsedMilliseconds;

        var hist = _cpu.GetOrAdd(t.Id, _ => new List<double>());
        lock (hist)
        {
            if (D(s.Metrics.GetValueOrDefault("cpu_pct")) is { } cpu) hist.Add(cpu);
            while (hist.Count > Math.Max(10, _opt.HistoryPoints)) hist.RemoveAt(0);
            s.CpuHistory = hist.ToList();
        }
        return (s, found, networkFailure);
    }

    /// <summary>
    /// Reads the time zone the server runs in, once per server per start (or while it has no zone), and stores the zone it implies
    /// (Eastern = EST, Central = CST, Azure SQL Database = Azure). A zone set by hand is never replaced. Never fails the poll.
    /// </summary>
    private async Task DetectZoneAsync(MonitorTarget t, SqlConnection conn, SqlPlatform platform, InstanceStatus s, CancellationToken ct)
    {
        if (t.IsBuiltIn || (t.Zone is not null && _zoneRead.ContainsKey(t.Id))) return;
        try
        {
            var offset = Convert.ToInt32(await SqlRunner.ScalarAsync(conn, "SELECT DATEPART(TZOFFSET, SYSDATETIMEOFFSET())", 10, ct) ?? 0, CultureInfo.InvariantCulture);
            string? name = null;
            try { name = await SqlRunner.ScalarAsync(conn, "SELECT CURRENT_TIMEZONE()", 10, ct) as string; }   // SQL Server 2019+ and Azure only
            catch (SqlException) { }
            var zone = ZoneRules.FromServer(offset, name, platform, DateTime.UtcNow);
            var tz = name ?? $"UTC{(offset < 0 ? "-" : "+")}{Math.Abs(offset) / 60:00}:{Math.Abs(offset) % 60:00}";
            _zoneRead[t.Id] = true;
            s.Metrics["server_time_zone"] = tz;
            if (t.Zone is null) s.Zone = zone;
            await _zones.RecordDetectedAsync(t.Id, zone, tz, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogDebug(ex, "Time zone of {Target} could not be read.", t.Name); }
    }


    private static MonitorSample ToSample(InstanceStatus s)
    {
        double? D2(string k) => D(s.Metrics.GetValueOrDefault(k));
        int? I(string k) => D2(k) is { } v ? (int)Math.Round(v) : null;
        return new MonitorSample
        {
            TargetId = s.Id, SampledUtc = s.LastPolledUtc ?? DateTime.UtcNow, PollMs = (int)Math.Min(int.MaxValue, s.PollMs),
            State = (byte)(s.State switch { "ok" => 0, "warn" => 1, "crit" => 2, "offline" => 3, _ => 0 }),
            Cpu = D2("cpu_pct"), Memory = D2("memory_pct"), OsMemUsed = D2("os_mem_used_pct"), DataIo = D2("data_io_pct"), LogWrite = D2("log_write_pct"), Worker = D2("worker_pct"),
            MinDiskFree = D2("min_disk_free_pct"), LogUsed = D2("log_used_pct"), BatchReqSec = D2("batch_req_sec"),
            Ple = I("ple_sec"), Sessions = I("user_sessions"), Active = I("active_requests"), Blocked = I("blocked_requests"), LongestSec = I("longest_request_sec"),
            Connections = I("connections"), Deadlocks = I("deadlocks_delta")
        };
    }

    internal static double? D(object? v) =>
        v is null ? null : double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static void Merge(Dictionary<string, object?> into, ResultSetDto? set)
    {
        if (set is null || set.Rows.Count == 0) return;
        for (var i = 0; i < set.Columns.Count; i++) into[set.Columns[i]] = set.Rows[0][i];
    }
}
