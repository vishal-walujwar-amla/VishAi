namespace ReportScheduler.Services.Dba;

/// <summary>
/// The states a target, database or check can be in. Unknown, Unsupported, PermissionMissing, Stale and Unreachable are never reported as Healthy:
/// "no problem seen" only counts when the data that would show a problem was actually collected.
/// </summary>
public static class DbaStatus
{
    public const string Healthy = "Healthy";
    public const string Warning = "Warning";
    public const string Critical = "Critical";
    public const string Unknown = "Unknown";
    public const string Unsupported = "Unsupported";
    public const string PermissionMissing = "PermissionMissing";
    public const string Stale = "Stale";
    public const string Unreachable = "Unreachable";
    public const string MaintenanceSuppressed = "MaintenanceSuppressed";

    public static readonly string[] All = { Healthy, Warning, Critical, Unknown, Unsupported, PermissionMissing, Stale, Unreachable, MaintenanceSuppressed };

    /// <summary>Higher = needs more attention. Healthy is the lowest; Unsupported is informational and ranks below Unknown.</summary>
    public static int Rank(string status) => status switch
    {
        Critical => 8, Unreachable => 7, Stale => 6, PermissionMissing => 5, Warning => 4, Unknown => 3, MaintenanceSuppressed => 2, Unsupported => 1, _ => 0
    };

    public static string Worst(IEnumerable<string> statuses) => statuses.DefaultIfEmpty(Unknown).MaxBy(Rank)!;
}

public static class DbaSeverity
{
    public const string Info = "Info";
    public const string Warning = "Warning";
    public const string Critical = "Critical";
    public const string Emergency = "Emergency";
    public static readonly string[] All = { Info, Warning, Critical, Emergency };
    public static int Rank(string? s) => s switch { Emergency => 3, Critical => 2, Warning => 1, _ => 0 };
    public static bool AtLeast(string? s, string min) => Rank(s) >= Rank(min);
    public static string Max(string a, string b) => Rank(a) >= Rank(b) ? a : b;
    /// <summary>The status a severity shows as on a dashboard.</summary>
    public static string ToStatus(string severity) => severity switch { Emergency or Critical => DbaStatus.Critical, Warning => DbaStatus.Warning, _ => DbaStatus.Healthy };
}

public static class IncidentStatus
{
    public const string Open = "Open";
    public const string Acknowledged = "Acknowledged";
    public const string Suppressed = "Suppressed";
    public const string Escalated = "Escalated";
    public const string Resolved = "Resolved";
    public static bool IsActive(string s) => s != Resolved;
}

/// <summary>What kind of deployment a connection is. Decides which collectors and recommendations apply.</summary>
public static class PlatformClass
{
    public const string OnPrem = "OnPremSqlServer";
    public const string AzureVm = "AzureVm";
    public const string ManagedInstance = "ManagedInstance";
    public const string AzureSqlDatabase = "AzureSqlDatabase";
    public const string ElasticPool = "ElasticPool";
    public const string Hyperscale = "Hyperscale";
    public const string Unknown = "Unknown";

    /// <summary>Platform-as-a-service Azure SQL: no host disk, no SQL Agent (Managed Instance has one), no conventional backup schedule.</summary>
    public static bool IsAzurePaaS(string p) => p is ManagedInstance or AzureSqlDatabase or ElasticPool or Hyperscale;
    public static bool IsAzureSqlDatabaseFamily(string p) => p is AzureSqlDatabase or ElasticPool or Hyperscale;
    /// <summary>SQL Server you own the host of: conventional backup schedules, host volumes, error log.</summary>
    public static bool IsInstanceHosted(string p) => p is OnPrem or AzureVm;
    public static string Label(string p) => p switch
    {
        OnPrem => "SQL Server (on-premises)", AzureVm => "SQL Server on an Azure VM", ManagedInstance => "Azure SQL Managed Instance", AzureSqlDatabase => "Azure SQL Database",
        ElasticPool => "Azure SQL Database (elastic pool)", Hyperscale => "Azure SQL Database (Hyperscale)", _ => "Unknown platform"
    };
}

/// <summary>The capabilities discovery checks. Each collector declares which ones it needs.</summary>
public static class Cap
{
    public const string Connect = "connect";
    public const string ServerState = "server_state";          // VIEW SERVER STATE / VIEW DATABASE PERFORMANCE STATE: DMVs
    public const string BackupHistory = "backup_history";      // msdb.dbo.backupset readable
    public const string AgentJobs = "agent_jobs";              // msdb.dbo.sysjobs / sysjobhistory readable
    public const string VolumeStats = "volume_stats";          // sys.dm_os_volume_stats works
    public const string RunningRequests = "running_requests";  // sys.dm_exec_requests
    public const string AvailabilityGroups = "availability_groups";
    public const string QueryStore = "query_store";
    public const string ExtendedEvents = "extended_events";
    public const string AzureResourceStats = "azure_resource_stats"; // sys.resource_stats in master (server admin / dbmanager)
    public const string PerfCounters = "perf_counters";        // sys.dm_os_performance_counters returns rows
    public const string AzureApi = "azure_api";                // Azure management API credentials (not configured by default)

    public static readonly string[] All = { Connect, ServerState, BackupHistory, AgentJobs, VolumeStats, RunningRequests, AvailabilityGroups, QueryStore, ExtendedEvents, AzureResourceStats, PerfCounters, AzureApi };

    public static string Label(string key) => key switch
    {
        Connect => "Connect and run a query", ServerState => "Performance DMVs (VIEW SERVER STATE)", BackupHistory => "Backup history (msdb.backupset)", AgentJobs => "SQL Agent job history (msdb)",
        VolumeStats => "Disk volume statistics", RunningRequests => "Running requests (backups in progress)", AvailabilityGroups => "Availability group state", QueryStore => "Query Store",
        ExtendedEvents => "Extended Events (deadlocks)", AzureResourceStats => "Azure resource statistics (master)", PerfCounters => "Performance counters", AzureApi => "Azure management API", _ => key
    };
}

public static class CapStatus
{
    public const string Supported = "Supported";
    public const string Unsupported = "Unsupported";
    public const string PermissionMissing = "PermissionMissing";
    public const string Unknown = "Unknown";
}

/// <summary>Collector identifiers.</summary>
public static class Collectors
{
    public const string Availability = "availability";
    public const string Inventory = "inventory";          // capability discovery + databases
    public const string BackupHistory = "backup_history";
    public const string Disk = "disk";
    public const string Perf = "perf";
    public const string Blocking = "blocking";
    public const string Deadlocks = "deadlocks";
    public const string Queries = "queries";
    public const string Indexes = "indexes";
    public const string Config = "config";
    public const string AzureResources = "azure_resources";
    public const string Baseline = "baseline";

    public static readonly string[] Phase1 = { Availability, Inventory, BackupHistory, Disk };
    public static readonly string[] Phase2 = { Perf, Blocking, Deadlocks, Queries, Indexes, Config };
    public static readonly string[] Phase3 = { AzureResources, Baseline };
    public static readonly string[] All = Phase1.Concat(Phase2).Concat(Phase3).ToArray();
}

/// <summary>Rule identifiers (stable) and their current versions. The version changes whenever a rule's logic does.</summary>
public static class RuleIds
{
    public const string Availability = "AVAIL-001";
    public const string CollectorFailed = "COLL-001";
    public const string NoWorker = "COLL-002";
    public const string PermissionMissing = "PERM-001";
    public const string BackupFull = "BKP-FULL-001";
    public const string BackupDiff = "BKP-DIFF-001";
    public const string BackupLog = "BKP-LOG-001";
    public const string BackupFreshness = "BKP-FRESH-001";
    public const string BackupNever = "BKP-NEVER-001";
    public const string BackupRecoveryModel = "BKP-RECOV-001";
    public const string BackupUnexpectedFull = "BKP-BASE-001";
    public const string BackupDiffBase = "BKP-DIFFBASE-001";
    public const string BackupLogChain = "BKP-CHAIN-001";
    public const string BackupHistoryIncomplete = "BKP-HIST-001";
    public const string BackupRunningOverrun = "BKP-RUN-001";
    public const string BackupGap = "BKP-GAP-001";
    public const string DiskUtilization = "DISK-001";
    public const string DiskFreeSpace = "DISK-002";
    public const string DiskForecast = "DISK-003";
    public const string DiskCoverage = "DISK-004";

    // Phase 2: alert-grade performance rules
    public const string PerfCpu = "PERF-CPU-001";
    public const string PerfMemoryGrants = "PERF-MEM-001";
    public const string PerfPle = "PERF-PLE-001";
    public const string PerfIo = "PERF-IO-001";
    public const string PerfLogFull = "PERF-LOG-001";
    public const string PerfTempDb = "PERF-TEMPDB-001";
    public const string PerfThreadPool = "PERF-THREAD-001";
    public const string Blocking = "BLK-001";
    public const string LongTransaction = "BLK-002";
    public const string Deadlocks = "DLK-001";
    public const string QueryDominant = "QRY-001";
    // Phase 2: advisories (recommendations, never alerts)
    public const string QueryReads = "QRY-002";
    public const string QuerySlow = "QRY-003";
    public const string IndexMissing = "IDX-MISS-001";
    public const string IndexUnused = "IDX-UNUSED-001";
    public const string IndexDuplicate = "IDX-DUP-001";
    public const string IndexFragmentation = "IDX-FRAG-001";
    public const string StatsStale = "STAT-001";
    public const string ConfigMemory = "CFG-MEM-001";
    public const string ConfigMaxDop = "CFG-MAXDOP-001";
    public const string ConfigCostThreshold = "CFG-CTFP-001";
    public const string ConfigDatabase = "CFG-DB-001";

    // Phase 3
    public const string AzureCpu = "AZ-CPU-001";
    public const string AzureIo = "AZ-IO-001";
    public const string AzureLog = "AZ-LOG-001";
    public const string AzureWorkers = "AZ-WORKERS-001";
    public const string AzureSessions = "AZ-SESSIONS-001";
    public const string AzureStorage = "AZ-STORAGE-001";
    public const string BaselineDeviation = "BASE-001";

    public const int Version = 1;
}
