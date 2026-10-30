namespace ReportScheduler.Services;

public sealed class SmtpOptions
{
    /// <summary>Smtp | SendGridApi</summary>
    public string Provider { get; set; } = "Smtp";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    /// <summary>Auto | StartTls | SslOnConnect | None</summary>
    public string Security { get; set; } = "StartTls";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string FromAddress { get; set; } = "";
    public string FromName { get; set; } = "Report Scheduler";
}

public sealed class ReportingOptions
{
    public string DefaultTimeZone { get; set; } = "India Standard Time";
    public int WorkerCount { get; set; } = 5;
    /// <summary>Hard cap on rows read per result set (protects memory / mailbox limits).</summary>
    public int MaxRowsPerResult { get; set; } = 100_000;
    /// <summary>Rows rendered inside the email body; the full data goes in attachments.</summary>
    public int MaxHtmlRows { get; set; } = 500;
    /// <summary>Run every report inside a transaction that is always rolled back (extra write protection).</summary>
    public bool WrapInRollbackTransaction { get; set; } = true;
    /// <summary>Set ApplicationIntent=ReadOnly so Premium/Business Critical/Hyperscale route to a readable replica.</summary>
    public bool UseReadOnlyIntent { get; set; }
    /// <summary>Optional address that receives an email when any report fails.</summary>
    public string? FailureNotificationEmail { get; set; }
    /// <summary>Whole-word keywords that are rejected in report queries. Defaults are used when empty.</summary>
    public string[]? BlockedKeywords { get; set; }
}

/// <summary>Backup tuning. The endpoints can be overridden for sovereign clouds (e.g. Azure China / US Gov) and for tests.</summary>
public sealed class BackupOptions
{
    public string ArmEndpoint { get; set; } = "https://management.azure.com";
    public string LoginEndpoint { get; set; } = "https://login.microsoftonline.com";
    /// <summary>How often a running BACPAC export is polled.</summary>
    public double PollSeconds { get; set; } = 20;
    /// <summary>Read the source database size before a backup so a time estimate can be shown.</summary>
    public bool ProbeDatabaseSize { get; set; } = true;
    /// <summary>Folder for temporary .bacpac files during direct export / staging. Default: the OS temp folder. Point it at a large disk or mounted share for big databases.</summary>
    public string? TempPath { get; set; }
}

/// <summary>Server monitoring (the Monitoring tab): polling, limits for the query console, health thresholds.</summary>
public sealed class MonitorOptions
{
    /// <summary>Master switch. When false nothing is polled and the Monitoring pages explain why.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Seconds between health polls of every monitored server.</summary>
    public int PollSeconds { get; set; } = 30;
    /// <summary>Servers polled in parallel.</summary>
    public int MaxConcurrentPolls { get; set; } = 4;
    /// <summary>Samples kept in memory per server for the sparklines.</summary>
    public int HistoryPoints { get; set; } = 120;
    /// <summary>Also monitor the scheduler's own database as a built-in tile.</summary>
    public bool IncludeSchedulerDatabase { get; set; } = true;
    /// <summary>Rows returned by one console run (the rest is cut off and flagged).</summary>
    public int ConsoleMaxRows { get; set; } = 2000;
    public int ConsoleTimeoutSeconds { get; set; } = 60;
    public int PanelTimeoutSeconds { get; set; } = 45;
    /// <summary>Send the SQL Server problem text (not data) to Claude with literals replaced. See AI settings.</summary>
    public int AiMaxEvidenceChars { get; set; } = 60_000;

    /// <summary>How long health samples (the chart history) are kept.</summary>
    public int RetentionDays { get; set; } = 14;

    // ---- Change audit (who deleted / changed what) ----
    /// <summary>Longest a transaction-log or audit-file read may run.</summary>
    public int AuditTimeoutMinutes { get; set; } = 20;
    /// <summary>Deleted rows whose values are decoded and kept in one report (the count of deleted rows is always exact).</summary>
    public int AuditMaxDeletedRows { get; set; } = 5000;
    /// <summary>Transactions listed in detail in one report (the consolidated summary always covers all of them).</summary>
    public int AuditMaxTransactions { get; set; } = 2000;
    /// <summary>Tables the Znode-style Created/Modified activity check will look at.</summary>
    public int AuditMaxActivityTables { get; set; } = 400;
    /// <summary>A table without an index on its date column is only scanned when it has at most this many rows.</summary>
    public long AuditActivityScanRowLimit { get; set; } = 200_000;

    // ---- Data quality monitor ----
    /// <summary>Rows read per table when profiling columns (the first rows of the table; metadata checks always cover everything).</summary>
    public int QualitySampleRows { get; set; } = 50_000;
    /// <summary>Duplicate checks read whole tables up to this many rows; a bigger table is checked on its first rows and the report says so.</summary>
    public int QualityDuplicateRows { get; set; } = 2_000_000;
    /// <summary>Largest tables profiled in one scan.</summary>
    public int QualityMaxTables { get; set; } = 40;
    /// <summary>Relationship (orphan) and freshness checks only read tables with at most this many rows.</summary>
    public long QualityScanRowLimit { get; set; } = 5_000_000;
    /// <summary>Relationship checks per scan (declared untrusted keys plus implied keys).</summary>
    public int QualityMaxRelationChecks { get; set; } = 60;
    public int QualityQueryTimeoutSeconds { get; set; } = 60;
    /// <summary>A scan stops (and says so) after this many minutes.</summary>
    public int QualityMaxMinutes { get; set; } = 10;

    public double CpuWarn { get; set; } = 75;
    public double CpuCrit { get; set; } = 90;
    public int BlockedWarn { get; set; } = 1;
    public int BlockedCrit { get; set; } = 5;
    public int LongRunningWarnSec { get; set; } = 300;
    public int LongRunningCritSec { get; set; } = 1800;
    public int PleWarn { get; set; } = 300;
    public double DiskWarnPct { get; set; } = 20;
    public double DiskCritPct { get; set; } = 10;
}



