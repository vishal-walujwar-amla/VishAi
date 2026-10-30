namespace ReportScheduler.Services.Dba;

/// <summary>Configuration section "Dba". Every value has a safe default; nothing here holds a secret.</summary>
public sealed class DbaOptions
{
    public const string Section = "Dba";

    /// <summary>Master switch for the background collectors and notification dispatcher. Per-connection collection is additionally off until an admin enables it.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Identity of this worker in leases. Empty = machine name + process id. Several workers can run against the same database; a lease guarantees one collector run at a time.</summary>
    public string WorkerId { get; set; } = "";
    /// <summary>Comma-separated collector pools this worker serves (connections carry a pool; default "default"). Run workers close to servers behind a firewall with their own pool.</summary>
    public string Pools { get; set; } = "default";
    /// <summary>Run the collectors, evaluation and incident sweep in this process.</summary>
    public bool RunCollectors { get; set; } = true;
    /// <summary>Run the notification dispatcher in this process.</summary>
    public bool RunDispatcher { get; set; } = true;
    /// <summary>A worker that has not reported for this long is considered gone.</summary>
    public int WorkerDeadAfterSeconds { get; set; } = 120;
    public int AvailabilityIntervalSeconds { get; set; } = 60;
    public int InventoryIntervalSeconds { get; set; } = 3600;
    public int BackupIntervalSeconds { get; set; } = 180;
    public int DiskIntervalSeconds { get; set; } = 600;
    public int PerfIntervalSeconds { get; set; } = 60;
    public int AzureIntervalSeconds { get; set; } = 300;
    public int BaselineIntervalSeconds { get; set; } = 21600;
    public int BlockingIntervalSeconds { get; set; } = 30;
    public int DeadlockIntervalSeconds { get; set; } = 300;
    public int QueryIntervalSeconds { get; set; } = 300;
    public int IndexIntervalSeconds { get; set; } = 86400;
    public int ConfigIntervalSeconds { get; set; } = 21600;
    /// <summary>Most databases the index/statistics advisor reads in one run (it connects to each one).</summary>
    public int MaxAdvisorDatabases { get; set; } = 30;
    /// <summary>How long a worker owns a (connection, collector) before another may take it over (crash recovery).</summary>
    public int LeaseSeconds { get; set; } = 300;
    public int CollectorTimeoutSeconds { get; set; } = 60;
    public int MaxParallelCollectors { get; set; } = 4;
    /// <summary>How often the scheduler looks for due work.</summary>
    public int PollSeconds { get; set; } = 10;
    public int OutboxPollSeconds { get; set; } = 10;
    /// <summary>History kept in the application database.</summary>
    public int MetricRetentionDays { get; set; } = 35;
    public int BackupObservationRetentionDays { get; set; } = 60;
    public int CollectorRunRetentionDays { get; set; } = 14;
    /// <summary>Public URL of this site, used for links in notifications. Empty = no links.</summary>
    public string PublicBaseUrl { get; set; } = "";

    public int IntervalFor(string collector) => collector switch
    {
        Collectors.Availability => AvailabilityIntervalSeconds,
        Collectors.Inventory => InventoryIntervalSeconds,
        Collectors.BackupHistory => BackupIntervalSeconds,
        Collectors.Disk => DiskIntervalSeconds,
        Collectors.Perf => PerfIntervalSeconds,
        Collectors.Blocking => BlockingIntervalSeconds,
        Collectors.Deadlocks => DeadlockIntervalSeconds,
        Collectors.Queries => QueryIntervalSeconds,
        Collectors.Indexes => IndexIntervalSeconds,
        Collectors.Config => ConfigIntervalSeconds,
        Collectors.AzureResources => AzureIntervalSeconds,
        Collectors.Baseline => BaselineIntervalSeconds,
        _ => 600
    };
}
