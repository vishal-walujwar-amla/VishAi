using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>Collection state of one server, shown on the dashboard so "no traffic" and "could not read" never look the same.</summary>
public sealed record TrafficTargetStatus(int TargetId, string Name, string? Platform, DateTime? LastOkUtc, DateTime? LastTryUtc, string? Error, int Connections, int DatabasesRead, string? Logins = null);

/// <summary>
/// Reads who is connected to every monitored server (sys.dm_exec_connections + sys.dm_exec_sessions) every <see cref="TrafficOptions.PollSeconds"/>
/// and stores per-client traffic in 5-minute buckets. Read-only DMV queries on the targets; this app's own monitoring sessions
/// (application name "VishAi ...") are left out. Only one app instance collects (an application lock in the scheduler database),
/// so several instances never count the same traffic twice.
/// </summary>
public sealed class TrafficCollector : BackgroundService
{
    /// <summary>
    /// One row per user connection. Counters are cumulative for the session; the accumulator takes the differences.
    /// login_time identifies the session across polls (a session id is reused after a disconnect). The age uses the server's own clock.
    /// </summary>
    public const string ConnectionsSql = """
        SELECT c.session_id,
               DATEDIFF_BIG(MILLISECOND, '20000101', s.login_time) AS login_key,
               DATEDIFF(SECOND, c.connect_time, GETDATE()) AS age_sec,
               c.client_net_address, s.host_name, s.program_name, s.login_name, DB_NAME(s.database_id) AS database_name,
               c.num_reads, c.num_writes, c.net_packet_size, s.cpu_time, s.logical_reads, s.writes,
               CASE WHEN EXISTS (SELECT 1 FROM sys.dm_exec_requests r WHERE r.session_id = s.session_id) THEN 1 ELSE 0 END AS running,
               CASE WHEN s.status = N'sleeping' AND s.last_request_end_time IS NOT NULL THEN DATEDIFF(SECOND, s.last_request_end_time, GETDATE()) ELSE 0 END AS idle_sec,
               s.open_transaction_count
        FROM sys.dm_exec_connections AS c
        JOIN sys.dm_exec_sessions AS s ON s.session_id = c.session_id
        WHERE c.parent_connection_id IS NULL
          AND s.is_user_process = 1
          AND s.session_id <> @@SPID
          AND ISNULL(s.program_name, N'') NOT LIKE N'VishAi%'
          AND ISNULL(s.program_name, N'') NOT LIKE N'ReportScheduler%';
        """;

    // Not filtered by host name: a client chooses its own HOST_NAME, so an attacker could hide by copying this machine's name.
    // Every connection the app opens carries an application name starting with "VishAi" (reports: "ReportScheduler") instead.

    /// <summary>Azure SQL connected to master: the user databases to read (connections are visible per database there).</summary>
    public const string AzureDatabasesSql = "SELECT TOP (@n) name FROM sys.databases WHERE name <> N'master' AND state_desc = N'ONLINE' ORDER BY name;";

    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly TrafficOptions _opt;
    private readonly MonitorOptions _monOpt;
    private readonly ILogger<TrafficCollector> _log;
    private readonly ConcurrentDictionary<int, TrafficTargetStatus> _status = new();
    private SqlConnection? _leader;
    private DateTime _lastCleanupUtc = DateTime.MinValue;
    /// <summary>Per server: the newest failed sign-in already stored, when the sign-ins were last read, and where they come from.</summary>
    private readonly ConcurrentDictionary<int, LoginWatchState> _logins = new();

    private sealed class LoginWatchState
    {
        public DateTime? WatermarkUtc;
        public DateTime LastReadUtc = DateTime.MinValue;
        /// <summary>The error log could not be read; it is tried again after <see cref="ErrorLogRetry"/>.</summary>
        public DateTime? ErrorLogDeniedUtc;
        public string Note = "waiting";
    }

    private static readonly TimeSpan ErrorLogRetry = TimeSpan.FromHours(6);

    public TrafficAccumulator Accumulator { get; }
    public bool IsLeader => _leader is { State: System.Data.ConnectionState.Open };
    public IReadOnlyCollection<TrafficTargetStatus> Status => _status.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public TrafficCollector(MonitorTargets targets, MonitorService monitor, IServiceScopeFactory scopes, IConfiguration config,
        IOptions<TrafficOptions> opt, IOptions<MonitorOptions> monOpt, ILogger<TrafficCollector> log)
    {
        _targets = targets; _monitor = monitor; _scopes = scopes; _config = config; _opt = opt.Value; _monOpt = monOpt.Value; _log = log;
        Accumulator = new TrafficAccumulator(TimeSpan.FromMinutes(Math.Clamp(_opt.BucketMinutes, 1, 60)));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_opt.Enabled || !_monOpt.Enabled) { _log.LogInformation("Database traffic collection is off (Traffic:Enabled / Monitor:Enabled)."); return; }
        await Task.Delay(TimeSpan.FromSeconds(8), stoppingToken).ConfigureAwait(false);   // after start-up and the first health poll
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await TakeLeadAsync(stoppingToken)) await PollAllAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Traffic poll failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(10, _opt.PollSeconds)), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await WriteAsync(Accumulator.FlushAll(), cancellationToken); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not save the open traffic buckets at shutdown."); }
        if (_leader is not null) await _leader.DisposeAsync();
    }

    /// <summary>Holds a session-owned application lock on a dedicated connection; whoever holds it collects.</summary>
    private async Task<bool> TakeLeadAsync(CancellationToken ct)
    {
        if (IsLeader) return true;
        if (_leader is not null) { await _leader.DisposeAsync(); _leader = null; }
        var cs = _config.GetConnectionString("SchedulerDb");
        if (string.IsNullOrWhiteSpace(cs)) return false;
        var b = new SqlConnectionStringBuilder(cs) { ApplicationName = "VishAi Traffic", Pooling = false };
        var conn = new SqlConnection(b.ConnectionString);
        try
        {
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'vishai-traffic-collector', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0; SELECT @r;", conn);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) >= 0) { _leader = conn; return true; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogDebug(ex, "Traffic collector lock not taken."); }
        await conn.DisposeAsync();
        return false;
    }

    public async Task PollAllAsync(CancellationToken ct)
    {
        var targets = await _targets.ListMonitoredAsync(ct);
        var ids = targets.Select(t => t.Id).ToHashSet();
        foreach (var gone in _status.Keys.Where(k => !ids.Contains(k)).ToList()) _status.TryRemove(gone, out _);
        var closed = new ConcurrentBag<TrafficBucket>(Accumulator.RetainOnly(ids));
        using var gate = new SemaphoreSlim(Math.Max(1, _monOpt.MaxConcurrentPolls));
        await Task.WhenAll(targets.Select(async t =>
        {
            await gate.WaitAsync(ct);
            try { foreach (var r in await PollOneAsync(t, ct)) closed.Add(r); }
            finally { gate.Release(); }
        }));
        await WriteAsync(closed.ToList(), ct);
        if (DateTime.UtcNow - _lastCleanupUtc > TimeSpan.FromHours(1)) await CleanupAsync(ct);
        await RollupAsync(ct);
    }

    private async Task<List<TrafficBucket>> PollOneAsync(MonitorTarget t, CancellationToken ct)
    {
        var tried = DateTime.UtcNow;
        var prev = _status.GetValueOrDefault(t.Id);
        string? platformLabel = prev?.Platform;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(15, _monOpt.PanelTimeoutSeconds)));
            var platform = await _monitor.DetectPlatformAsync(t, timeout.Token);
            platformLabel = platform.Label();
            var conns = new List<TrafficConn>();
            var dbsRead = 1;
            if (platform == SqlPlatform.AzureDb && string.Equals(t.Connection.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase))
            {
                // A logical server: SQL Database shows each database's connections only from inside that database.
                List<string> names;
                await using (var m = await _targets.OpenAsync(t, null, timeout.Token))
                {
                    var sets = await SqlRunner.RunAsync(m, AzureDatabasesSql, new[] { new SqlParameter("@n", Math.Clamp(_opt.MaxAzureDatabases, 1, 100)) }, 20, 100, timeout.Token);
                    names = sets.FirstOrDefault()?.Rows.Select(r => r[0]?.ToString() ?? "").Where(n => n.Length > 0).ToList() ?? new();
                }
                dbsRead = 0;
                string? firstError = null;
                foreach (var name in names)
                {
                    try
                    {
                        await using var c = await _targets.OpenAsync(t, name, timeout.Token);
                        // Each database of a logical server has its own session ids: mix the database into the session identity.
                        var salt = (long)StringComparer.OrdinalIgnoreCase.GetHashCode(name) << 42;
                        conns.AddRange((await ReadAsync(c, timeout.Token)).Select(x => x with { LoginKey = x.LoginKey ^ salt }));
                        dbsRead++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { firstError ??= name + ": " + MonitorService.FriendlyError(ex); }
                }
                if (dbsRead == 0 && firstError is not null) throw new InvalidOperationException(firstError);
            }
            else
            {
                await using var c = await _targets.OpenAsync(t, null, timeout.Token);
                conns.AddRange(await ReadAsync(c, timeout.Token));
            }
            var rows = Accumulator.Apply(t.Id, conns, DateTime.UtcNow);
            var logins = await WatchLoginsAsync(t, platform, timeout.Token);
            _status[t.Id] = new TrafficTargetStatus(t.Id, t.Name, platformLabel, DateTime.UtcNow, tried, null, conns.Count, dbsRead, logins);
            return rows;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Accumulator.MarkFailed(t.Id);
            var msg = MonitorService.IsPermissionError(ex)
                ? "The monitoring login needs VIEW SERVER STATE (Azure SQL Database: VIEW DATABASE STATE) to see connections. " + MonitorService.FriendlyError(ex)
                : MonitorService.FriendlyError(ex);
            _status[t.Id] = new TrafficTargetStatus(t.Id, t.Name, platformLabel, prev?.LastOkUtc, tried, msg, 0, 0, prev?.Logins);
            _log.LogDebug(ex, "Traffic poll of {Target} failed.", t.Name);
            return new List<TrafficBucket>();
        }
    }

    /// <summary>
    /// Every <see cref="TrafficOptions.LoginFailureMinutes"/>: reads the failed sign-ins since the last ones stored (error log when the
    /// login may read it, else the connectivity ring buffer) and stores them per bucket. Never fails the traffic poll; returns the note shown
    /// in Collection status.
    /// </summary>
    private async Task<string?> WatchLoginsAsync(MonitorTarget t, SqlPlatform platform, CancellationToken ct)
    {
        var st = _logins.GetOrAdd(t.Id, _ => new LoginWatchState());
        if (platform == SqlPlatform.AzureDb) return st.Note = "Failed sign-ins: not readable on Azure SQL Database (use Azure SQL Auditing).";
        if (DateTime.UtcNow - st.LastReadUtc < TimeSpan.FromMinutes(Math.Clamp(_opt.LoginFailureMinutes, 1, 60))) return st.Note;
        st.LastReadUtc = DateTime.UtcNow;
        try
        {
            if (st.WatermarkUtc is null)
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var last = await db.TrafficLoginFailures.Where(f => f.TargetId == t.Id).MaxAsync(f => (DateTime?)f.LastUtc, ct);
                // First read: up to a day of history, so an attack that is already under way shows at once.
                st.WatermarkUtc = last is { } l ? DateTime.SpecifyKind(l, DateTimeKind.Utc) : DateTime.UtcNow.AddDays(-1);
            }
            var after = st.WatermarkUtc.Value;
            List<LoginFailureEvent> events; string source;
            await using var c = await _targets.OpenAsync(t, "master", ct);
            var useLog = st.ErrorLogDeniedUtc is null || DateTime.UtcNow - st.ErrorLogDeniedUtc > ErrorLogRetry;
            try
            {
                if (!useLog) throw new InvalidOperationException("error log not readable");
                events = await TrafficLoginWatch.ReadErrorLogAsync(c, after, ct);
                source = "errorlog";
                st.ErrorLogDeniedUtc = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && (ex is InvalidOperationException || ex is SqlException))
            {
                if (useLog) st.ErrorLogDeniedUtc = DateTime.UtcNow;
                events = await TrafficLoginWatch.ReadRingBufferAsync(c, ct);
                source = "ringbuffer";
            }
            var rows = TrafficLoginWatch.Aggregate(t.Id, events, after, Accumulator.BucketSize, source);
            if (rows.Count > 0)
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.TrafficLoginFailures.AddRange(rows);
                await db.SaveChangesAsync(ct);
                st.WatermarkUtc = rows.Max(r => r.LastUtc);
            }
            return st.Note = source == "errorlog"
                ? "Failed sign-ins: read from the error log (with login names)."
                : "Failed sign-ins: read from the connectivity ring buffer (no login names; grant securityadmin to read the error log).";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogDebug(ex, "Failed sign-ins of {Target} could not be read.", t.Name);
            return st.Note = "Failed sign-ins: not readable (" + MonitorService.FriendlyError(ex) + ")";
        }
    }

    internal static async Task<List<TrafficConn>> ReadAsync(SqlConnection conn, CancellationToken ct)
    {
        var list = new List<TrafficConn>();
        await using var cmd = new SqlCommand(ConnectionsSql, conn) { CommandTimeout = 20 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        static string? S(System.Data.Common.DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i));
        static long L(System.Data.Common.DbDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i));
        while (await r.ReadAsync(ct))
            list.Add(new TrafficConn((int)L(r, 0), L(r, 1), (int)Math.Clamp(L(r, 2), 0, int.MaxValue), S(r, 3), S(r, 4), S(r, 5), S(r, 6), S(r, 7),
                L(r, 8), L(r, 9), (int)L(r, 10), L(r, 11), L(r, 12), L(r, 13), L(r, 14) == 1, (int)Math.Clamp(L(r, 15), 0, int.MaxValue), (int)Math.Clamp(L(r, 16), 0, 1000)));
        return list;
    }

    private async Task WriteAsync(List<TrafficBucket> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.TrafficBuckets.AddRange(rows);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Keeps the hourly sums current (<see cref="TrafficRollup"/>); a failure only means the views read the 5-minute rows for longer.</summary>
    private async Task RollupAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await TrafficRollup.StepAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), DateTime.UtcNow, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "The hourly traffic sums could not be updated."); }
    }

    private async Task CleanupAsync(CancellationToken ct)
    {
        _lastCleanupUtc = DateTime.UtcNow;
        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _opt.KeepDays));
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            int n;
            do
            {
                // Small batches keep the log and the locks small on a busy application database.
                n = await db.Database.ExecuteSqlInterpolatedAsync($"DELETE TOP (5000) FROM rpt.TrafficBuckets WHERE BucketUtc < {cutoff}", ct);
            } while (n == 5000 && !ct.IsCancellationRequested);
            do
            {
                n = await db.Database.ExecuteSqlInterpolatedAsync($"DELETE TOP (5000) FROM rpt.TrafficLoginFailures WHERE BucketUtc < {cutoff}", ct);
            } while (n == 5000 && !ct.IsCancellationRequested);
            await TrafficRollup.PruneAsync(db, cutoff, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Old traffic buckets could not be deleted."); }
    }
}
