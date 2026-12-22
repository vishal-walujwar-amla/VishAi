using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Dba;

public sealed class DbaCollectContext
{
    public required MonitorTarget Target { get; init; }
    public required DbaTargetProfile Profile { get; init; }
    public DbaTargetInfo? Info { get; set; }
    public DateTime NowUtc { get; init; } = DateTime.UtcNow;
    public string PlatformClass => Info?.PlatformClass ?? Services.Dba.PlatformClass.Unknown;

    /// <summary>The zone msdb's local datetimes are written in: the configured one, or null (then the fixed offset seen at collection is used).</summary>
    public TimeZoneInfo? ServerZone => DbaTime.FindZone(Profile.ServerTimeZoneId);
    public int ServerOffsetMinutes => Info?.ServerUtcOffsetMinutes ?? 0;
    public DateTime ServerToUtc(DateTime local) => DbaTime.LocalToUtc(local, ServerZone, ServerOffsetMinutes);
}

public sealed record CollectorOutcome(string Status, int Rows, string Completeness, string? Error = null, DateTime? SourceTimeUtc = null)
{
    public static CollectorOutcome Ok(int rows, DateTime? source = null) => new("Ok", rows, "Full", null, source);
    public static CollectorOutcome Unsupported(string why) => new("Unsupported", 0, "None", why);
    public static CollectorOutcome Permission(string why) => new("PermissionMissing", 0, "None", why);
    public static CollectorOutcome Failed(string why) => new("Failed", 0, "None", why);
}

/// <summary>What each collector needs, per platform. Collectors that do not apply are never run: an Azure logical server is not treated as an on-premises instance.</summary>
public static class DbaCapabilityMatrix
{
    public static bool Applies(string collector, string platformClass) => collector switch
    {
        Collectors.Availability or Collectors.Inventory => true,
        // Azure SQL Database: backups are the service's automated ones (sys.dm_database_backups), "disk" is database space against the maximum size.
        Collectors.BackupHistory or Collectors.Disk => PlatformClass.IsInstanceHosted(platformClass) || PlatformClass.IsAzureSqlDatabaseFamily(platformClass),
        // Azure SQL Database: the same checks from the database-scoped views (dm_db_resource_stats, dm_db_wait_stats, database-scoped XE, ...), per database.
        Collectors.Perf or Collectors.Blocking or Collectors.Deadlocks or Collectors.Queries or Collectors.Indexes or Collectors.Config =>
            PlatformClass.IsInstanceHosted(platformClass) || platformClass == PlatformClass.ManagedInstance || PlatformClass.IsAzureSqlDatabaseFamily(platformClass),
        Collectors.AzureResources => PlatformClass.IsAzureSqlDatabaseFamily(platformClass) || platformClass == PlatformClass.ManagedInstance,
        Collectors.Baseline => platformClass != PlatformClass.Unknown,
        _ => false
    };

    public static string? NotApplicableReason(string collector, string platformClass) => Applies(collector, platformClass) ? null : collector switch
    {
        Collectors.BackupHistory when platformClass == PlatformClass.ManagedInstance =>
            "Managed Instance backups are automated and managed by the service (point-in-time restore); the conventional full/differential/log schedule does not apply. Use the Azure retention checks (Phase 3).",
        Collectors.Disk when platformClass == PlatformClass.ManagedInstance =>
            "There is no host disk to monitor on Managed Instance; instance storage (used against reserved) is checked by the Azure resources collector.",
        Collectors.AzureResources => "Azure resource statistics apply to Azure SQL Database, elastic pools, Hyperscale and Managed Instance. SQL Server on a host uses the performance collector instead.",
        Collectors.Baseline => "Baselines need a recognised platform.",
        _ => "Not supported on this platform."
    };

    public static string[] Required(string collector) => collector switch
    {
        Collectors.BackupHistory => new[] { Cap.BackupHistory },
        Collectors.Disk => new[] { Cap.VolumeStats },
        Collectors.Perf or Collectors.Blocking or Collectors.Queries => new[] { Cap.ServerState },
        Collectors.Deadlocks => new[] { Cap.ExtendedEvents },
        _ => Array.Empty<string>()
    };
}

/// <summary>Runs the collectors. Read-only against the monitored servers; writes only to the application database.</summary>
public sealed partial class DbaCollectionService
{
    private readonly AppDbContext _db;
    private readonly MonitorTargets _targets;
    private readonly DbaPolicyService _policies;
    private readonly DbaOptions _opt;
    public DbaCollectionService(AppDbContext db, MonitorTargets targets, DbaPolicyService policies, Microsoft.Extensions.Options.IOptions<DbaOptions> opt)
    { _db = db; _targets = targets; _policies = policies; _opt = opt.Value; }

    // ---------------------------------------------------------------- entry point

    /// <summary>Runs one collector for one target and records the run. Never throws for a target problem; it is recorded as the run's outcome.</summary>
    public async Task<DbaCollectorRun> RunAsync(int targetId, string collector, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var run = new DbaCollectorRun { TargetId = targetId, Collector = collector, StartedUtc = DateTime.UtcNow };
        CollectorOutcome outcome;
        try
        {
            var profile = await _db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == targetId, ct);
            var target = await _targets.GetAsync(targetId, ct);
            if (target is null) outcome = new CollectorOutcome("Skipped", 0, "None", "The connection no longer exists.");
            else if (profile is not { MonitoringEnabled: true }) outcome = new CollectorOutcome("Skipped", 0, "None", "Monitoring is not enabled for this connection.");
            else
            {
                var ctx = new DbaCollectContext { Target = target, Profile = profile, Info = await _db.DbaTargetInfos.AsNoTracking().FirstOrDefaultAsync(i => i.TargetId == targetId, ct) };
                outcome = await DispatchAsync(ctx, collector, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { outcome = Classify(ex); }

        run.DurationMs = (int)sw.ElapsedMilliseconds; run.Status = outcome.Status; run.Rows = outcome.Rows; run.Completeness = outcome.Completeness;
        run.Error = outcome.Error is null ? null : Truncate(outcome.Error, 1000); run.SourceTimeUtc = outcome.SourceTimeUtc;
        _db.DbaCollectorRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        return run;
    }

    private async Task<CollectorOutcome> DispatchAsync(DbaCollectContext ctx, string collector, CancellationToken ct)
    {
        if (collector == Collectors.Inventory) return await DiscoverAsync(ctx, ct);
        if (collector == Collectors.Availability) return await AvailabilityAsync(ctx, ct);

        // Everything else needs discovery first: it decides what the connection is and what it may do.
        if (ctx.Info is null || ctx.Info.Error is not null)
        {
            var d = await DiscoverAsync(ctx, ct);
            ctx.Info = await _db.DbaTargetInfos.AsNoTracking().FirstOrDefaultAsync(i => i.TargetId == ctx.Target.Id, ct);
            if (d.Status != "Ok") return d;
        }
        if (DbaCapabilityMatrix.NotApplicableReason(collector, ctx.PlatformClass) is { } why) return CollectorOutcome.Unsupported(why);
        foreach (var cap in DbaCapabilityMatrix.Required(collector))
        {
            var c = await _db.DbaCapabilities.AsNoTracking().FirstOrDefaultAsync(x => x.TargetId == ctx.Target.Id && x.Key == cap, ct);
            if (c is { Status: CapStatus.PermissionMissing }) return CollectorOutcome.Permission($"{Cap.Label(cap)}: {c.Detail} {c.Remediation}".Trim());
            if (c is { Status: CapStatus.Unsupported }) return CollectorOutcome.Unsupported($"{Cap.Label(cap)}: {c.Detail}");
        }
        return collector switch
        {
            Collectors.BackupHistory => IsAzureDb(ctx) ? await AzureBackupsAsync(ctx, ct) : await BackupAsync(ctx, ct),
            Collectors.Disk => IsAzureDb(ctx) ? await AzureSpaceAsync(ctx, ct) : await DiskAsync(ctx, ct),
            Collectors.Perf => await PerfAsync(ctx, ct),
            Collectors.Blocking => await BlockingAsync(ctx, ct),
            Collectors.Deadlocks => await DeadlocksAsync(ctx, ct),
            Collectors.Queries => await QueriesAsync(ctx, ct),
            Collectors.Indexes => await IndexesAsync(ctx, ct),
            Collectors.Config => await ConfigAsync(ctx, ct),
            Collectors.AzureResources => await AzureAsync(ctx, ct),
            Collectors.Baseline => await BaselineAsync(ctx, ct),
            _ => CollectorOutcome.Unsupported("Unknown collector.")
        };
    }

    public static CollectorOutcome Classify(Exception ex)
    {
        if (MonitorService.IsPermissionError(ex)) return CollectorOutcome.Permission(MonitorService.FriendlyError(ex));
        return CollectorOutcome.Failed(MonitorService.FriendlyError(ex));
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    private async Task<SqlConnection> OpenAsync(DbaCollectContext ctx, string? database, CancellationToken ct, int timeout = 15) =>
        await _targets.OpenAsync(ctx.Target, database, ct, timeout);

    private async Task<T?> ScalarAsync<T>(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = _opt.CollectorTimeoutSeconds };
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? default : (T)Convert.ChangeType(v, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
    }

    // ---------------------------------------------------------------- availability

    private async Task<CollectorOutcome> AvailabilityAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using var conn = await OpenAsync(ctx, null, ct, 10);
            var one = await ScalarAsync<int>(conn, "SELECT 1", ct);
            var ms = sw.Elapsed.TotalMilliseconds;
            if (one != 1) return CollectorOutcome.Failed("The server answered but returned an unexpected result.");
            _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = ctx.Target.Id, Metric = "availability.latency_ms", Scope = "", Value = Math.Round(ms, 1), CollectedUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync(ct);
            return CollectorOutcome.Ok(1);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // A refused login proves the server is up; anything else (timeout, DNS, network) means we could not reach it.
            return Classify(ex);
        }
    }

    // ---------------------------------------------------------------- discovery + inventory

    private async Task<CollectorOutcome> DiscoverAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        DbaTargetInfo info = await _db.DbaTargetInfos.FirstOrDefaultAsync(i => i.TargetId == ctx.Target.Id, ct) ?? new DbaTargetInfo { TargetId = ctx.Target.Id };
        var isNew = _db.Entry(info).State == EntityState.Detached;
        if (isNew) _db.DbaTargetInfos.Add(info);
        try
        {
            await using var conn = await OpenAsync(ctx, null, ct);
            await using (var cmd = new SqlCommand(@"SELECT CAST(SERVERPROPERTY('EngineEdition') AS int), CAST(SERVERPROPERTY('Edition') AS nvarchar(128)), CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)),
                CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)), CAST(SERVERPROPERTY('MachineName') AS nvarchar(256)), CAST(ISNULL(SERVERPROPERTY('IsHadrEnabled'),0) AS int),
                SYSDATETIME(), DATEPART(TZoffset, SYSDATETIMEOFFSET()), DB_NAME(), CAST(DATABASEPROPERTYEX(DB_NAME(),'Edition') AS nvarchar(64))", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                if (!await r.ReadAsync(ct)) return CollectorOutcome.Failed("The server returned no properties.");
                info.EngineEdition = r.GetInt32(0); info.Edition = r.IsDBNull(1) ? null : r.GetString(1); info.ProductVersion = r.IsDBNull(2) ? null : r.GetString(2);
                info.ServerName = r.IsDBNull(3) ? null : r.GetString(3); info.MachineName = r.IsDBNull(4) ? null : r.GetString(4); info.IsHadrEnabled = r.GetInt32(5) == 1;
                info.ServerLocalTime = r.GetDateTime(6); info.ServerUtcOffsetMinutes = r.GetInt32(7);
                var currentDb = r.IsDBNull(8) ? "" : r.GetString(8); var dbEdition = r.IsDBNull(9) ? "" : r.GetString(9);
                info.ProductMajor = int.TryParse(info.ProductVersion?.Split('.')[0], out var mj) ? mj : null;
                info.ConnectedDatabase = currentDb;
                info.PlatformClass = await ClassifyPlatformAsync(ctx, conn, info, currentDb, dbEdition, ct);
            }
            info.ServerTimeZoneDiscovered = info.ServerUtcOffsetMinutes is { } o ? "UTC" + (o < 0 ? "-" : "+") + TimeSpan.FromMinutes(Math.Abs(o)).ToString(@"hh\:mm") : null;
            info.DiscoveredUtc = DateTime.UtcNow; info.Error = null;
            ctx.Info = info;
            await ReadHostFactsAsync(conn, info, ct);
            await _db.SaveChangesAsync(ct);

            await ProbeCapabilitiesAsync(ctx, conn, info, ct);
            var rows = await InventoryAsync(ctx, conn, info, ct);
            await _db.SaveChangesAsync(ct);
            return CollectorOutcome.Ok(rows, DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var o = Classify(ex);
            info.Error = Truncate(o.Error ?? "Discovery failed.", 500);
            try { await _db.SaveChangesAsync(ct); } catch { /* the run record still carries the failure */ }
            return o;
        }
    }

    private async Task<string> ClassifyPlatformAsync(DbaCollectContext ctx, SqlConnection conn, DbaTargetInfo info, string currentDb, string dbEdition, CancellationToken ct)
    {
        switch (info.EngineEdition)
        {
            case 5:
                if (string.Equals(currentDb, "master", StringComparison.OrdinalIgnoreCase)) return PlatformClass.AzureSqlDatabase;   // the logical server
                if (string.Equals(dbEdition, "Hyperscale", StringComparison.OrdinalIgnoreCase)) { info.ServiceTier = "Hyperscale"; return PlatformClass.Hyperscale; }
                try
                {
                    await using var cmd = new SqlCommand("SELECT edition, service_objective, elastic_pool_name FROM sys.database_service_objectives WHERE database_id = DB_ID()", conn) { CommandTimeout = 15 };
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (await r.ReadAsync(ct))
                    {
                        info.ServiceTier = r.IsDBNull(0) ? null : r.GetString(0); info.ServiceObjective = r.IsDBNull(1) ? null : r.GetString(1); info.ElasticPool = r.IsDBNull(2) ? null : r.GetString(2);
                        if (!string.IsNullOrEmpty(info.ElasticPool)) return PlatformClass.ElasticPool;
                    }
                }
                catch (SqlException) { /* tier details are optional */ }
                return PlatformClass.AzureSqlDatabase;
            case 8: return PlatformClass.ManagedInstance;
            case 1 or 2 or 3 or 4:
                return string.Equals(ctx.Profile.DeploymentOverride, PlatformClass.AzureVm, StringComparison.OrdinalIgnoreCase) ? PlatformClass.AzureVm : PlatformClass.OnPrem;
            default: return PlatformClass.Unknown;   // Azure SQL Edge, Synapse: not supported by this module
        }
    }

    private async Task ReadHostFactsAsync(SqlConnection conn, DbaTargetInfo info, CancellationToken ct)
    {
        if (!PlatformClass.IsInstanceHosted(info.PlatformClass) && info.PlatformClass != PlatformClass.ManagedInstance) return;
        try
        {
            await using var cmd = new SqlCommand("SELECT cpu_count, scheduler_count, (SELECT COUNT(*) FROM sys.dm_os_nodes WHERE node_state_desc NOT LIKE '%DAC%'), physical_memory_kb / 1024 FROM sys.dm_os_sys_info", conn) { CommandTimeout = 15 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) { info.CpuCount = r.GetInt32(0); info.SchedulerCount = r.GetInt32(1); info.NumaNodes = r.GetInt32(2); info.MemoryMb = r.GetInt64(3); }
        }
        catch (SqlException) { /* needs VIEW SERVER STATE: reported by the capability matrix */ }
        try { info.SqlStartTimeUtc = await ScalarAsync<DateTime?>(conn, "SELECT sqlserver_start_time FROM sys.dm_os_sys_info", ct) is { } st ? DbaTime.LocalToUtc(st, null, info.ServerUtcOffsetMinutes ?? 0) : null; }
        catch (SqlException) { }
    }

    private async Task ProbeCapabilitiesAsync(DbaCollectContext ctx, SqlConnection conn, DbaTargetInfo info, CancellationToken ct)
    {
        var cls = info.PlatformClass;
        var results = new List<(string Key, string Status, string? Detail, string? Fix)>
        {
            (Cap.Connect, CapStatus.Supported, "Connected and ran a query.", null)
        };

        async Task Probe(string key, string sql, string okDetail, string fix, bool zeroMeansMissing = false)
        {
            try
            {
                var v = await ScalarAsync<long?>(conn, sql, ct);
                if (zeroMeansMissing && (v ?? 0) == 0) results.Add((key, CapStatus.PermissionMissing, "The login does not have the required permission.", fix));
                else results.Add((key, CapStatus.Supported, okDetail, null));
            }
            catch (SqlException ex) when (MonitorService.IsPermissionError(ex)) { results.Add((key, CapStatus.PermissionMissing, "Permission denied.", fix)); }
            catch (SqlException ex) { results.Add((key, CapStatus.Unsupported, MonitorService.FriendlyError(ex), null)); }
        }

        var hosted = PlatformClass.IsInstanceHosted(cls);
        var mi = cls == PlatformClass.ManagedInstance;
        var azureDb = PlatformClass.IsAzureSqlDatabaseFamily(cls);

        // Performance DMVs
        if (azureDb) await Probe(Cap.ServerState, "SELECT CAST(ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE STATE'),0) AS bigint)", "Can read database performance DMVs.", "GRANT VIEW DATABASE STATE TO [monitor_user];  -- SQL 2022 / Azure: VIEW DATABASE PERFORMANCE STATE", true);
        else if (cls != PlatformClass.Unknown) await Probe(Cap.ServerState, "SELECT CAST(ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE'),0) AS bigint)", "Can read server performance DMVs.", "GRANT VIEW SERVER STATE TO [monitor_login];  -- SQL Server 2022: VIEW SERVER PERFORMANCE STATE", true);
        else results.Add((Cap.ServerState, CapStatus.Unsupported, "Platform is not supported by this module.", null));

        // On a logical server (connected to master) the database-scoped views are read in each database at collection time, so only the connection is checked here.
        var logicalServer = azureDb && string.Equals(info.ConnectedDatabase, "master", StringComparison.OrdinalIgnoreCase);

        // Backup history + agent jobs (msdb): instance-hosted SQL Server; Azure SQL Database lists its automated backups in sys.dm_database_backups
        if (azureDb && logicalServer) results.Add((Cap.BackupHistory, CapStatus.Supported, "Azure's automated backups are read from sys.dm_database_backups in each database at collection time.", null));
        else if (azureDb) await Probe(Cap.BackupHistory, AzureSql.BackupsProbe, "Can read the automated backups Azure keeps for this database (sys.dm_database_backups).", "GRANT VIEW DATABASE STATE TO [monitor_user];");
        else if (hosted) await Probe(Cap.BackupHistory, "SELECT COUNT_BIG(*) FROM (SELECT TOP 1 backup_set_id FROM msdb.dbo.backupset) x", "Can read msdb backup history.",
            "USE msdb; CREATE USER [monitor_user] FOR LOGIN [monitor_login]; GRANT SELECT ON dbo.backupset, dbo.backupmediafamily, dbo.restorehistory TO [monitor_user];");
        else results.Add((Cap.BackupHistory, CapStatus.Unsupported, DbaCapabilityMatrix.NotApplicableReason(Collectors.BackupHistory, cls) ?? "Not supported.", null));

        if (hosted || mi) await Probe(Cap.AgentJobs, "SELECT COUNT_BIG(*) FROM (SELECT TOP 1 job_id FROM msdb.dbo.sysjobs) x", "Can read SQL Agent job history.",
            "USE msdb; GRANT SELECT ON dbo.sysjobs, dbo.sysjobhistory TO [monitor_user];   -- or add the user to SQLAgentReaderRole");
        else results.Add((Cap.AgentJobs, CapStatus.Unsupported, "Azure SQL Database has no SQL Server Agent (use elastic jobs or automation).", null));

        if (azureDb) results.Add((Cap.VolumeStats, CapStatus.Supported, "Azure SQL Database has no host disk: database space (used and allocated) is measured against the database's maximum size.", null));
        else if (hosted) await Probe(Cap.VolumeStats, "SELECT COUNT_BIG(*) FROM (SELECT TOP 1 vs.volume_mount_point FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id, f.file_id) vs) x", "Can read disk volume statistics.",
            "GRANT VIEW SERVER STATE TO [monitor_login];  -- SQL Server 2022: VIEW SERVER PERFORMANCE STATE");
        else results.Add((Cap.VolumeStats, CapStatus.Unsupported, DbaCapabilityMatrix.NotApplicableReason(Collectors.Disk, cls) ?? "Not supported.", null));

        if (hosted || mi) await Probe(Cap.RunningRequests, "SELECT CAST(ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE'),0) AS bigint)", "Can see requests from all sessions.", "GRANT VIEW SERVER STATE TO [monitor_login];", true);
        else results.Add((Cap.RunningRequests, CapStatus.Supported, "Database-scoped request view (Azure SQL Database).", null));

        if (info.IsHadrEnabled == true) await Probe(Cap.AvailabilityGroups, "SELECT COUNT_BIG(*) FROM sys.availability_groups", "Availability groups are enabled and readable.", "GRANT VIEW ANY DEFINITION TO [monitor_login]; GRANT VIEW SERVER STATE TO [monitor_login];", false);
        else results.Add((Cap.AvailabilityGroups, CapStatus.Unsupported, "Availability groups are not enabled on this instance.", null));

        results.Add((Cap.QueryStore, info.ProductMajor >= 13 || azureDb || mi ? CapStatus.Supported : CapStatus.Unsupported, info.ProductMajor >= 13 || azureDb || mi ? "Query Store is available on this version (per-database setting; used in Phase 2)." : "Query Store requires SQL Server 2016 or later.", null));
        if (hosted || mi)
        {
            try
            {
                var n = await ScalarAsync<long?>(conn, "SELECT COUNT_BIG(*) FROM sys.dm_xe_session_targets st JOIN sys.dm_xe_sessions s ON s.address = st.event_session_address WHERE s.name = N'system_health' AND st.target_name = N'ring_buffer'", ct);
                results.Add((Cap.ExtendedEvents, (n ?? 0) > 0 ? CapStatus.Supported : CapStatus.Unsupported, (n ?? 0) > 0 ? "The system_health session is running and its ring buffer is readable (used to find deadlocks)." : "The system_health Extended Events session is not running on this instance, so deadlocks cannot be read. It is on by default: someone stopped it.", null));
            }
            catch (SqlException ex) when (MonitorService.IsPermissionError(ex)) { results.Add((Cap.ExtendedEvents, CapStatus.PermissionMissing, "Permission denied.", "GRANT VIEW SERVER STATE TO [monitor_login];  -- SQL Server 2022: VIEW SERVER PERFORMANCE STATE")); }
            catch (SqlException ex) { results.Add((Cap.ExtendedEvents, CapStatus.Unsupported, MonitorService.FriendlyError(ex), null)); }
            try
            {
                var n = await ScalarAsync<long?>(conn, "SELECT COUNT_BIG(*) FROM sys.dm_os_performance_counters WHERE counter_name LIKE N'Batch Requests/sec%'", ct);
                results.Add((Cap.PerfCounters, (n ?? 0) > 0 ? CapStatus.Supported : CapStatus.Unsupported, (n ?? 0) > 0 ? "SQL Server performance counters are available." : "This instance does not expose SQL Server performance counters (LocalDB, for example): batch requests, page life expectancy and memory grants cannot be measured here.", null));
            }
            catch (SqlException ex) when (MonitorService.IsPermissionError(ex)) { results.Add((Cap.PerfCounters, CapStatus.PermissionMissing, "Permission denied.", "GRANT VIEW SERVER STATE TO [monitor_login];")); }
            catch (SqlException ex) { results.Add((Cap.PerfCounters, CapStatus.Unsupported, MonitorService.FriendlyError(ex), null)); }
        }
        else if (azureDb)
        {
            // Which deadlock source works (Azure's built-in capture in master, or a database-scoped session) is decided by the collector on every run, and it says which one it used.
            results.Add((Cap.ExtendedEvents, CapStatus.Supported, "Deadlocks are read from Azure's built-in deadlock capture (master) or from a database-scoped Extended Events session with a ring buffer.", AzureSqlAdvice.DeadlockSetup));
            try
            {
                var n = await ScalarAsync<long?>(conn, "SELECT COUNT_BIG(*) FROM sys.dm_os_performance_counters WHERE counter_name LIKE N'Batch Requests/sec%'", ct);
                results.Add((Cap.PerfCounters, (n ?? 0) > 0 ? CapStatus.Supported : CapStatus.Unsupported, (n ?? 0) > 0 ? "Performance counters are available (Azure reports those of the database's host or pool)." : "This database exposes no performance counters; CPU, I/O and waits still come from the database's resource statistics.", null));
            }
            catch (SqlException ex) when (MonitorService.IsPermissionError(ex)) { results.Add((Cap.PerfCounters, CapStatus.PermissionMissing, "Permission denied.", "GRANT VIEW DATABASE STATE TO [monitor_user];")); }
            catch (SqlException ex) { results.Add((Cap.PerfCounters, CapStatus.Unsupported, MonitorService.FriendlyError(ex), null)); }
        }
        else
        {
            results.Add((Cap.ExtendedEvents, CapStatus.Unsupported, "Not available on this platform.", null));
            results.Add((Cap.PerfCounters, CapStatus.Unsupported, "Not available on this platform.", null));
        }

        if (azureDb) await Probe(Cap.AzureResourceStats, "SELECT COUNT_BIG(*) FROM (SELECT TOP 1 start_time FROM sys.resource_stats) x", "Can read sys.resource_stats (needs master and a server admin or dbmanager login).",
            "Connect to the master database with a login that is server admin or in the dbmanager role.");
        else results.Add((Cap.AzureResourceStats, CapStatus.Unsupported, "Only applies to Azure SQL Database.", null));

        results.Add((Cap.AzureApi, CapStatus.Unknown, "No Azure management API credentials are configured (optional; used for Azure resource metrics in Phase 3).", null));

        var existing = await _db.DbaCapabilities.Where(c => c.TargetId == ctx.Target.Id).ToListAsync(ct);
        foreach (var (key, status, detail, fix) in results)
        {
            var row = existing.FirstOrDefault(e => e.Key == key);
            if (row is null) _db.DbaCapabilities.Add(row = new DbaCapability { TargetId = ctx.Target.Id, Key = key });
            row.Status = status; row.Detail = detail; row.Remediation = fix; row.CheckedUtc = DateTime.UtcNow;
        }
    }

    private async Task<int> InventoryAsync(DbaCollectContext ctx, SqlConnection conn, DbaTargetInfo info, CancellationToken ct)
    {
        var azureDb = PlatformClass.IsAzureSqlDatabaseFamily(info.PlatformClass);
        var sql = azureDb
            ? "SELECT name, state_desc, CAST('FULL' AS nvarchar(60)), compatibility_level, create_date, is_read_only, CASE WHEN name = N'master' THEN 1 ELSE 0 END, CAST(0 AS int), CAST(0 AS int), CAST(NULL AS int) FROM sys.databases"
            : @"SELECT d.name, d.state_desc, d.recovery_model_desc, d.compatibility_level, d.create_date, d.is_read_only,
                   CASE WHEN d.database_id <= 4 THEN 1 ELSE 0 END,
                   ISNULL(CAST(DATABASEPROPERTYEX(d.name,'IsInStandBy') AS int),0),
                   CASE WHEN d.replica_id IS NOT NULL THEN 1 ELSE 0 END,
                   CASE WHEN d.replica_id IS NOT NULL THEN CAST(sys.fn_hadr_backup_is_preferred_replica(d.name) AS int) END
                FROM sys.databases d WHERE d.database_id <> 32767";
        var seen = new List<DbaDatabase>();
        await using (var cmd = new SqlCommand(sql, conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                seen.Add(new DbaDatabase
                {
                    TargetId = ctx.Target.Id, Name = r.GetString(0), State = r.IsDBNull(1) ? "UNKNOWN" : r.GetString(1), RecoveryModel = r.IsDBNull(2) ? null : r.GetString(2),
                    CompatibilityLevel = r.IsDBNull(3) ? null : Convert.ToInt32(r.GetValue(3), CultureInfo.InvariantCulture), CreateDateServer = r.IsDBNull(4) ? null : r.GetDateTime(4),
                    IsReadOnly = !r.IsDBNull(5) && Convert.ToBoolean(r.GetValue(5), CultureInfo.InvariantCulture), IsSystem = r.GetInt32(6) == 1, IsStandby = r.GetInt32(7) == 1,
                    InAvailabilityGroup = r.GetInt32(8) == 1, IsPreferredBackupReplica = r.IsDBNull(9) ? null : r.GetInt32(9) == 1
                });

        // Last restore per database (restore history can be unreadable without msdb access: optional).
        var restores = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        if (PlatformClass.IsInstanceHosted(info.PlatformClass))
            try
            {
                await using var cmd = new SqlCommand("SELECT destination_database_name, MAX(restore_date) FROM msdb.dbo.restorehistory GROUP BY destination_database_name", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) if (!r.IsDBNull(0) && !r.IsDBNull(1)) restores[r.GetString(0)] = r.GetDateTime(1);
            }
            catch (SqlException) { }

        var existing = await _db.DbaDatabases.Where(d => d.TargetId == ctx.Target.Id).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var s in seen)
        {
            var row = existing.FirstOrDefault(e => string.Equals(e.Name, s.Name, StringComparison.OrdinalIgnoreCase));
            if (row is null) { row = s; row.FirstSeenUtc = now; _db.DbaDatabases.Add(row); }
            else
            {
                if (!string.Equals(row.RecoveryModel, s.RecoveryModel, StringComparison.OrdinalIgnoreCase) && row.RecoveryModel is not null)
                { row.PreviousRecoveryModel = row.RecoveryModel; row.RecoveryChangedUtc = now; }   // detected at discovery time: the exact change time is not recorded by SQL Server
                row.State = s.State; row.RecoveryModel = s.RecoveryModel; row.CompatibilityLevel = s.CompatibilityLevel; row.CreateDateServer = s.CreateDateServer;
                row.IsReadOnly = s.IsReadOnly; row.IsSystem = s.IsSystem; row.IsStandby = s.IsStandby; row.InAvailabilityGroup = s.InAvailabilityGroup; row.IsPreferredBackupReplica = s.IsPreferredBackupReplica;
            }
            row.LastRestoreServer = restores.TryGetValue(s.Name, out var lr) ? lr : row.LastRestoreServer;
            row.Included = IsIncluded(ctx.Profile, s.Name);
            row.LastSeenUtc = now;
        }
        // A database that is no longer returned was dropped: keep the row for history but mark it not included and OFFLINE-like.
        foreach (var gone in existing.Where(e => !seen.Any(s => string.Equals(s.Name, e.Name, StringComparison.OrdinalIgnoreCase))))
        { gone.State = "DROPPED"; gone.Included = false; }
        return seen.Count;
    }

    public static bool IsIncluded(DbaTargetProfile p, string name)
    {
        if (Wildcard.AnyMatch(name, p.ExcludeDatabases)) return false;
        return string.IsNullOrWhiteSpace(p.IncludeDatabases) || Wildcard.AnyMatch(name, p.IncludeDatabases);
    }

    // ---------------------------------------------------------------- backup history

    private async Task<CollectorOutcome> BackupAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var policy = await _policies.EffectiveAsync<BackupPolicy>(PolicyKeys.Backup, ctx.Target.Id, ctx.Profile.Environment, null, ct);
        var lookbackDays = Math.Max(policy.GapLookbackDays, 8) + 1;
        var tid = ctx.Target.Id;
        await using var conn = await OpenAsync(ctx, "msdb", ct);

        // Only fetch what is new: from a day before the newest stored backup, de-duplicated by backup set id.
        var lastStoredUtc = await _db.DbaBackupObservations.Where(o => o.TargetId == tid).MaxAsync(o => (DateTime?)o.FinishUtc, ct);
        var sinceUtc = lastStoredUtc is { } l ? l.AddDays(-1) : ctx.NowUtc.AddDays(-(lookbackDays + 2));
        var sinceLocal = DbaTime.UtcToLocal(sinceUtc, ctx.ServerZone, ctx.ServerOffsetMinutes);
        var known = (await _db.DbaBackupObservations.Where(o => o.TargetId == tid && o.FinishUtc >= sinceUtc.AddHours(-2)).Select(o => o.BackupSetId).ToListAsync(ct)).ToHashSet();

        var added = 0; var partial = false;
        await using (var cmd = new SqlCommand(@"SELECT bs.backup_set_id, bs.database_name, bs.type, bs.backup_start_date, bs.backup_finish_date, bs.backup_size, bs.compressed_backup_size,
                bs.is_copy_only, bs.has_backup_checksums, bs.is_damaged, bs.key_algorithm, bs.first_lsn, bs.last_lsn, bs.checkpoint_lsn, bs.database_backup_lsn, bs.differential_base_lsn,
                bs.first_recovery_fork_guid, bs.last_recovery_fork_guid, bs.recovery_model, mf.device_type, mf.physical_device_name, bs.is_snapshot
            FROM dbo.backupset bs LEFT JOIN dbo.backupmediafamily mf ON mf.media_set_id = bs.media_set_id AND mf.family_sequence_number = 1
            WHERE bs.backup_finish_date >= @since ORDER BY bs.backup_set_id", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        {
            cmd.Parameters.Add(new SqlParameter("@since", System.Data.SqlDbType.DateTime) { Value = sinceLocal });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.GetInt32(0);
                if (known.Contains(id)) continue;
                var startLocal = r.GetDateTime(3); var finishLocal = r.GetDateTime(4);
                _db.DbaBackupObservations.Add(new DbaBackupObservation
                {
                    TargetId = tid, BackupSetId = id, DatabaseName = r.GetString(1), Type = r.IsDBNull(2) ? "?" : r.GetString(2),
                    StartLocal = startLocal, FinishLocal = finishLocal, StartUtc = ctx.ServerToUtc(startLocal), FinishUtc = ctx.ServerToUtc(finishLocal),
                    SizeBytes = r.IsDBNull(5) ? null : Convert.ToInt64(r.GetValue(5), CultureInfo.InvariantCulture), CompressedBytes = r.IsDBNull(6) ? null : Convert.ToInt64(r.GetValue(6), CultureInfo.InvariantCulture),
                    IsCopyOnly = !r.IsDBNull(7) && r.GetBoolean(7), HasChecksum = !r.IsDBNull(8) && r.GetBoolean(8), IsDamaged = !r.IsDBNull(9) && r.GetBoolean(9), IsEncrypted = !r.IsDBNull(10),
                    FirstLsn = Dec(r, 11), LastLsn = Dec(r, 12), CheckpointLsn = Dec(r, 13), DatabaseBackupLsn = Dec(r, 14), DifferentialBaseLsn = Dec(r, 15),
                    FirstRecoveryForkGuid = r.IsDBNull(16) ? null : r.GetGuid(16), LastRecoveryForkGuid = r.IsDBNull(17) ? null : r.GetGuid(17), RecoveryModel = r.IsDBNull(18) ? null : r.GetString(18),
                    DeviceType = r.IsDBNull(19) ? null : DeviceName(Convert.ToInt32(r.GetValue(19), CultureInfo.InvariantCulture)),
                    IsSnapshot = !r.IsDBNull(21) && r.GetBoolean(21),
                    PhysicalDevice = r.IsDBNull(20) ? null : Truncate(r.GetString(20), 400), CollectedUtc = ctx.NowUtc
                });
                added++;
            }
        }

        // History horizon: how far back msdb remembers. Occurrences before it are Unknown, never Missed.
        DateTime? horizonLocal = null;
        try { horizonLocal = await ScalarAsync<DateTime?>(conn, "SELECT MIN(backup_start_date) FROM dbo.backupset", ct); } catch (SqlException) { partial = true; }
        if (horizonLocal is { } hl)
            await SetMetricAsync(tid, "backup.history_horizon", "", new DateTimeOffset(ctx.ServerToUtc(hl), TimeSpan.Zero).ToUnixTimeSeconds(), ctx.NowUtc, ct);

        // Running backups (live), then recent outcomes of backup jobs.
        var runningRows = 0;
        // Without VIEW SERVER STATE the request DMV silently shows only our own session, so "no backup running" would be a false statement. Say it is unknown instead.
        var runCap = await _db.DbaCapabilities.AsNoTracking().FirstOrDefaultAsync(c => c.TargetId == tid && c.Key == Cap.RunningRequests, ct);
        if (runCap is not { Status: CapStatus.Supported }) partial = true;
        else try
        {
            var oldRunning = await _db.DbaRunningBackups.Where(x => x.TargetId == tid).ToListAsync(ct); _db.DbaRunningBackups.RemoveRange(oldRunning);
            await using var cmd = new SqlCommand(@"SELECT DB_NAME(r.database_id), r.command, r.start_time, r.percent_complete FROM sys.dm_exec_requests r WHERE r.command LIKE 'BACKUP%'", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                _db.DbaRunningBackups.Add(new DbaRunningBackup { TargetId = tid, DatabaseName = r.IsDBNull(0) ? "" : r.GetString(0), Command = r.GetString(1), StartUtc = ctx.ServerToUtc(r.GetDateTime(2)), PercentComplete = Convert.ToDouble(r.GetValue(3), CultureInfo.InvariantCulture), ObservedUtc = ctx.NowUtc });
                runningRows++;
            }
        }
        catch (SqlException) { partial = true; }

        var jobRows = 0;
        var agentCap = await _db.DbaCapabilities.AsNoTracking().FirstOrDefaultAsync(c => c.TargetId == tid && c.Key == Cap.AgentJobs, ct);
        if (agentCap is { Status: CapStatus.Supported })
            try
            {
                var patterns = (policy.JobNamePatterns ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(p => p.Length > 0).ToList();
                if (patterns.Count > 0)
                {
                    var likes = string.Join(" OR ", patterns.Select((_, i) => $"j.name LIKE @p{i} ESCAPE '\\'"));
                    await using var cmd = new SqlCommand($@"SELECT j.name, DATETIMEFROMPARTS(h.run_date / 10000, h.run_date / 100 % 100, h.run_date % 100, h.run_time / 10000, h.run_time / 100 % 100, h.run_time % 100, 0), h.run_status, h.run_duration
                        FROM dbo.sysjobhistory h JOIN dbo.sysjobs j ON j.job_id = h.job_id WHERE h.step_id = 0 AND h.run_date >= @ymd AND ({likes})", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds };
                    cmd.Parameters.Add(new SqlParameter("@ymd", System.Data.SqlDbType.Int) { Value = int.Parse(sinceLocal.ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) });
                    for (var i = 0; i < patterns.Count; i++)
                        cmd.Parameters.Add(new SqlParameter($"@p{i}", System.Data.SqlDbType.NVarChar, 256) { Value = patterns[i].Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("*", "%") });
                    var jobs = new List<DbaJobOutcome>();
                    await using (var r = await cmd.ExecuteReaderAsync(ct))
                        while (await r.ReadAsync(ct))
                        {
                            var dur = r.IsDBNull(3) ? 0 : r.GetInt32(3);
                            jobs.Add(new DbaJobOutcome
                            {
                                TargetId = tid, JobName = Truncate(r.GetString(0), 250), RunUtc = ctx.ServerToUtc(r.GetDateTime(1)),
                                Outcome = r.GetInt32(2) switch { 0 => "Failed", 1 => "Succeeded", 2 => "Retry", 3 => "Canceled", _ => "Unknown" },
                                DurationSec = dur / 10000 * 3600 + dur / 100 % 100 * 60 + dur % 100
                            });
                        }
                    var stale = await _db.DbaJobOutcomes.Where(j => j.TargetId == tid && j.RunUtc >= sinceUtc).ToListAsync(ct);
                    _db.DbaJobOutcomes.RemoveRange(stale);
                    _db.DbaJobOutcomes.AddRange(jobs); jobRows = jobs.Count;
                }
            }
            catch (SqlException) { partial = true; }

        await _db.SaveChangesAsync(ct);
        return partial ? new CollectorOutcome("Partial", added + runningRows + jobRows, "Partial", "Some backup evidence could not be read: running backups need VIEW SERVER STATE and job outcomes need access to msdb job history. Backup history itself was read.", DateTime.UtcNow)
                       : CollectorOutcome.Ok(added + runningRows + jobRows, DateTime.UtcNow);
    }

    private static decimal? Dec(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDecimal(i);

    private static string DeviceName(int t) => t switch { 2 => "Disk", 5 => "Tape", 7 => "Virtual device", 9 => "Azure storage", 105 => "Backup device", _ => "Type " + t.ToString(CultureInfo.InvariantCulture) };

    private async Task SetMetricAsync(int targetId, string metric, string scope, double value, DateTime at, CancellationToken ct)
    {
        var row = await _db.DbaMetricSamples.Where(m => m.TargetId == targetId && m.Metric == metric && m.Scope == scope).OrderByDescending(m => m.CollectedUtc).FirstOrDefaultAsync(ct);
        if (row is null) _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = targetId, Metric = metric, Scope = scope, Value = value, CollectedUtc = at });
        else { row.Value = value; row.CollectedUtc = at; }
    }

    // ---------------------------------------------------------------- disk

    private async Task<CollectorOutcome> DiskAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ctx, null, ct);
        var rows = new List<(string Mount, string? Label, double TotalGb, double FreeGb, string RoleJson)>();
        await using (var cmd = new SqlCommand(@"SELECT vs.volume_mount_point, MAX(vs.logical_volume_name), MAX(vs.total_bytes), MAX(vs.available_bytes),
                SUM(CASE WHEN f.database_id = 2 THEN CAST(f.size AS bigint) ELSE 0 END),
                SUM(CASE WHEN f.database_id <> 2 AND f.type = 0 THEN CAST(f.size AS bigint) ELSE 0 END),
                SUM(CASE WHEN f.database_id <> 2 AND f.type = 1 THEN CAST(f.size AS bigint) ELSE 0 END),
                COUNT(*), COUNT(DISTINCT f.database_id)
            FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id, f.file_id) vs GROUP BY vs.volume_mount_point", conn) { CommandTimeout = _opt.CollectorTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                static double Gb(long pages) => Math.Round(pages * 8.0 / 1024 / 1024, 2);
                var role = JsonSerializer.Serialize(new { tempdbGb = Gb(r.GetInt64(4)), dataGb = Gb(r.GetInt64(5)), logGb = Gb(r.GetInt64(6)), files = r.GetInt32(7), databases = r.GetInt32(8), label = r.IsDBNull(1) ? null : r.GetString(1) });
                rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), Math.Round(r.GetInt64(2) / 1073741824.0, 2), Math.Round(r.GetInt64(3) / 1073741824.0, 2), role));
            }
        var policy = await _policies.EffectiveAsync<DiskPolicy>(PolicyKeys.Disk, ctx.Target.Id, ctx.Profile.Environment, null, ct);
        var now = DateTime.UtcNow; var count = 0;
        foreach (var v in rows.Where(v => !DiskEvaluator.IsExcluded(v.Mount, policy.ExcludeVolumes)))
        {
            _db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = ctx.Target.Id, Metric = "disk.volume", Scope = v.Mount, Value = v.TotalGb, Value2 = v.FreeGb, Extra = v.RoleJson, CollectedUtc = now });
            count++;
        }
        await _db.SaveChangesAsync(ct);
        return rows.Count == 0 ? new CollectorOutcome("Partial", 0, "Partial", "SQL Server returned no volume statistics.", now) : CollectorOutcome.Ok(count, now);
    }
}
