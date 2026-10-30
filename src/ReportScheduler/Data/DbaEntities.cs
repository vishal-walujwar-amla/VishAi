namespace ReportScheduler.Data;

// =====================================================================================================================================
// VishAI DBA Intelligence & Performance: entities. The monitoring history lives in the application database (schema [rpt], tables Dba*),
// never in the monitored business databases. Raw observations, calculated metrics, findings, incidents, recommendations and the
// notification outbox are kept apart on purpose.
// =====================================================================================================================================

/// <summary>Per-connection DBA settings. Key = <c>TargetDatabases.Id</c>, so existing connection identities are preserved.</summary>
public class DbaTargetProfile
{
    public int TargetId { get; set; }
    /// <summary>Collection on/off, independent from whether people may run queries on the connection.</summary>
    public bool MonitoringEnabled { get; set; }
    /// <summary>Production | Staging | Test | Development | DR</summary>
    public string Environment { get; set; } = "Production";
    public string? Customer { get; set; }
    public string? Region { get; set; }
    public string? Application { get; set; }
    /// <summary>Time zone the backup schedules are written in (Windows or IANA id). Empty = the SQL Server's own zone.</summary>
    public string? ScheduleTimeZoneId { get; set; }
    /// <summary>Time zone of the SQL Server clock. msdb stores backup times in this zone's local time. Empty = discovered, else the fixed offset seen at collection.</summary>
    public string? ServerTimeZoneId { get; set; }
    /// <summary>OnPremSqlServer | AzureVm: overrides the guess when SQL Server runs in an Azure VM.</summary>
    public string? DeploymentOverride { get; set; }
    /// <summary>Database name patterns (* wildcard, comma or new line separated). Empty = all databases.</summary>
    public string? IncludeDatabases { get; set; }
    public string? ExcludeDatabases { get; set; }
    public string? Notes { get; set; }
    /// <summary>Which collector workers serve this connection. A worker only claims connections in the pools it was started with, so collectors can sit next to servers behind a firewall.</summary>
    public string CollectorPool { get; set; } = "default";
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
}

/// <summary>What discovery learned about a connection (latest snapshot).</summary>
public class DbaTargetInfo
{
    public int TargetId { get; set; }
    /// <summary>OnPremSqlServer | AzureVm | ManagedInstance | AzureSqlDatabase | ElasticPool | Hyperscale | Unknown</summary>
    public string PlatformClass { get; set; } = "Unknown";
    public int? EngineEdition { get; set; }
    public string? Edition { get; set; }
    public string? ProductVersion { get; set; }
    public int? ProductMajor { get; set; }
    public int? CompatibilityLevel { get; set; }
    public string? ServiceTier { get; set; }
    public string? ServiceObjective { get; set; }
    public string? ElasticPool { get; set; }
    public int? CpuCount { get; set; }
    public int? SchedulerCount { get; set; }
    public int? NumaNodes { get; set; }
    public long? MemoryMb { get; set; }
    public string? MachineName { get; set; }
    public string? ServerName { get; set; }
    /// <summary>The database the connection opens by default. On Azure SQL a connection to master sees the whole logical server; a connection to a user database sees only that database.</summary>
    public string? ConnectedDatabase { get; set; }
    public bool? IsHadrEnabled { get; set; }
    /// <summary>The SQL Server clock (local) and its UTC offset when it was read, so server time can be shown next to UTC and your own time.</summary>
    public DateTime? ServerLocalTime { get; set; }
    public int? ServerUtcOffsetMinutes { get; set; }
    public string? ServerTimeZoneDiscovered { get; set; }
    public DateTime? SqlStartTimeUtc { get; set; }
    public DateTime DiscoveredUtc { get; set; } = DateTime.UtcNow;
    public string? Error { get; set; }
}

/// <summary>One cell of the capability matrix: can this target be checked this way, and if not, exactly why.</summary>
public class DbaCapability
{
    public int Id { get; set; }
    public int TargetId { get; set; }
    public string Key { get; set; } = "";
    /// <summary>Supported | Unsupported | PermissionMissing | Unknown</summary>
    public string Status { get; set; } = "Unknown";
    public string? Detail { get; set; }
    public string? Remediation { get; set; }
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Database inventory of a target.</summary>
public class DbaDatabase
{
    public int Id { get; set; }
    public int TargetId { get; set; }
    public string Name { get; set; } = "";
    public string State { get; set; } = "ONLINE";
    public string? RecoveryModel { get; set; }
    public string? PreviousRecoveryModel { get; set; }
    public DateTime? RecoveryChangedUtc { get; set; }
    public int? CompatibilityLevel { get; set; }
    /// <summary>Creation time on the SQL Server clock (local).</summary>
    public DateTime? CreateDateServer { get; set; }
    public DateTime? LastRestoreServer { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsSystem { get; set; }
    public bool IsStandby { get; set; }
    public bool InAvailabilityGroup { get; set; }
    /// <summary>For availability group databases: whether this replica is where backups are preferred. Null when not in a group or unknown.</summary>
    public bool? IsPreferredBackupReplica { get; set; }
    public bool Included { get; set; } = true;
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One run of one collector against one target: when, how long, with what outcome and completeness.</summary>
public class DbaCollectorRun
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string Collector { get; set; } = "";
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public int DurationMs { get; set; }
    /// <summary>Ok | Partial | Failed | PermissionMissing | Unsupported | Skipped</summary>
    public string Status { get; set; } = "Ok";
    public int Rows { get; set; }
    /// <summary>Full | Partial | None: whether the data covers everything it should (a partial result is never "healthy").</summary>
    public string Completeness { get; set; } = "Full";
    public string? Error { get; set; }
    /// <summary>The target's own clock at collection time, where it exposes one.</summary>
    public DateTime? SourceTimeUtc { get; set; }
}

/// <summary>Durable schedule + lease per (target, collector). A worker owns an entry only while its lease is valid, so several workers never repeat work.</summary>
public class DbaCollectorSchedule
{
    public int TargetId { get; set; }
    public string Collector { get; set; } = "";
    public DateTime NextDueUtc { get; set; } = DateTime.UtcNow;
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    public DateTime? LastStartedUtc { get; set; }
    public DateTime? LastFinishedUtc { get; set; }
    public string? LastStatus { get; set; }
    public int ConsecutiveFailures { get; set; }
}

/// <summary>A calculated metric sample (for example the used percent of one volume).</summary>
public class DbaMetricSample
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string Metric { get; set; } = "";
    /// <summary>What the sample is about: a volume mount point, a database, a file.</summary>
    public string Scope { get; set; } = "";
    public double Value { get; set; }
    public double? Value2 { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    public string? Extra { get; set; }
}

/// <summary>One backup set as recorded in msdb, with times converted to UTC using the server's time zone.</summary>
public class DbaBackupObservation
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string DatabaseName { get; set; } = "";
    public int BackupSetId { get; set; }
    /// <summary>D full, I differential, L log, others (file, partial...) kept for completeness.</summary>
    public string Type { get; set; } = "D";
    public DateTime StartLocal { get; set; }
    public DateTime FinishLocal { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime FinishUtc { get; set; }
    public long? SizeBytes { get; set; }
    public long? CompressedBytes { get; set; }
    public bool IsCopyOnly { get; set; }
    public bool HasChecksum { get; set; }
    public bool IsCompressed { get; set; }
    public bool IsEncrypted { get; set; }
    public bool IsDamaged { get; set; }
    public bool IsSnapshot { get; set; }
    public string? DeviceType { get; set; }
    public string? PhysicalDevice { get; set; }
    public decimal? FirstLsn { get; set; }
    public decimal? LastLsn { get; set; }
    public decimal? CheckpointLsn { get; set; }
    public decimal? DatabaseBackupLsn { get; set; }
    public decimal? DifferentialBaseLsn { get; set; }
    public Guid? FirstRecoveryForkGuid { get; set; }
    public Guid? LastRecoveryForkGuid { get; set; }
    public string? RecoveryModel { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A backup that is running right now (from the live request list). A running backup is never "completed".</summary>
public class DbaRunningBackup
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string DatabaseName { get; set; } = "";
    public string Command { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public double PercentComplete { get; set; }
    public DateTime ObservedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Outcome of a backup-related SQL Agent job. Evidence only: a successful job does not prove every database was backed up.</summary>
public class DbaJobOutcome
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string JobName { get; set; } = "";
    public DateTime RunUtc { get; set; }
    /// <summary>Failed | Succeeded | Retry | Canceled</summary>
    public string Outcome { get; set; } = "";
    public int DurationSec { get; set; }
    public string? Message { get; set; }
}

/// <summary>A policy document (JSON) at a scope. Resolution: Global, then Environment, Instance, Database: the most specific value wins.</summary>
public class DbaPolicy
{
    public int Id { get; set; }
    /// <summary>Global | Environment | Instance | Database</summary>
    public string Scope { get; set; } = "Global";
    /// <summary>"" for Global, the environment name, the target id, or "targetId|database".</summary>
    public string ScopeKey { get; set; } = "";
    /// <summary>backup | disk | alerting</summary>
    public string Key { get; set; } = "";
    public string Json { get; set; } = "{}";
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
}

/// <summary>The result of checking one expected backup occurrence. Kept after a later backup succeeds, so historical gaps stay visible.</summary>
public class DbaBackupGap
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string DatabaseName { get; set; } = "";
    /// <summary>Full | Differential | Log</summary>
    public string Kind { get; set; } = "Full";
    public DateTime ScheduledUtc { get; set; }
    public DateTime ExpectedByUtc { get; set; }
    public DateTime DeadlineUtc { get; set; }
    public DateTime WindowEndUtc { get; set; }
    /// <summary>Completed | CompletedLate | Pending | Running | Overdue | Missed | Failed | Unknown | NotApplicable</summary>
    public string Status { get; set; } = "Pending";
    public DateTime? CompletedUtc { get; set; }
    public int? DelayMinutes { get; set; }
    public string? Evidence { get; set; }
    public DateTime EvaluatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>The current verdict of one rule for one scope. Written by the rule engine; incidents are opened from findings.</summary>
public class DbaFinding
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string? DatabaseName { get; set; }
    public string? ObjectName { get; set; }
    public string RuleId { get; set; } = "";
    public int RuleVersion { get; set; } = 1;
    public string DedupeKey { get; set; } = "";
    /// <summary>Info | Warning | Critical | Emergency</summary>
    public string Severity { get; set; } = "Warning";
    /// <summary>Healthy | Warning | Critical | Unknown | Unsupported | PermissionMissing | Stale | Unreachable | MaintenanceSuppressed</summary>
    public string Status { get; set; } = "Warning";
    /// <summary>High | Medium | Low</summary>
    public string Confidence { get; set; } = "High";
    public string Title { get; set; } = "";
    public string? Summary { get; set; }
    /// <summary>The full recommendation contract as JSON (observed values, window, source, impact, evidence vs inference, action, risks, validation, rollback, reference).</summary>
    public string? DetailJson { get; set; }
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public int ConsecutiveHits { get; set; }
    public int ConsecutiveClears { get; set; }
    /// <summary>Consecutive evaluations the finding must hold before an incident opens (disk rules use the policy's sustained samples).</summary>
    public int SustainedRequired { get; set; } = 1;
    public bool Active { get; set; } = true;
    public long? IncidentId { get; set; }
}

public class DbaIncident
{
    public long Id { get; set; }
    public string DedupeKey { get; set; } = "";
    public int TargetId { get; set; }
    public string? DatabaseName { get; set; }
    public string RuleId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Severity { get; set; } = "Warning";
    /// <summary>Open | Acknowledged | Suppressed | Escalated | Resolved</summary>
    public string Status { get; set; } = "Open";
    public DateTime OpenedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedUtc { get; set; }
    public string? AckedBy { get; set; }
    public DateTime? AckedUtc { get; set; }
    public int EscalationLevel { get; set; }
    public DateTime? LastNotifiedUtc { get; set; }
    public DateTime? NextReminderUtc { get; set; }
    public int Occurrences { get; set; } = 1;
    public int GapCount { get; set; }
    public DateTime? SuppressedUntilUtc { get; set; }
    public string? SuppressionReason { get; set; }
    public string? DetailJson { get; set; }
}

public class DbaIncidentEvent
{
    public long Id { get; set; }
    public long IncidentId { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Opened | SeverityChanged | Acknowledged | Comment | Escalated | Suppressed | Reminder | Resolved | Queued | Reopened</summary>
    public string Kind { get; set; } = "";
    public string? By { get; set; }
    public string? Text { get; set; }
}

public class DbaNotificationChannel
{
    public int Id { get; set; }
    /// <summary>Email | WhatsApp | Sms</summary>
    public string Kind { get; set; } = "Email";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Non-secret settings as JSON (host, port, sender...).</summary>
    public string ConfigJson { get; set; } = "{}";
    /// <summary>The password / token, encrypted with Data Protection. Never returned to the browser.</summary>
    public string? SecretProtected { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
    public DateTime? LastTestUtc { get; set; }
    public string? LastTestResult { get; set; }
}

public class DbaRoutingRule
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 100;
    /// <summary>Info | Warning | Critical | Emergency: the lowest severity this rule routes.</summary>
    public string MinSeverity { get; set; } = "Warning";
    public string? Environment { get; set; }
    public int? TargetId { get; set; }
    public string? DatabasePattern { get; set; }
    public string? RuleIdPattern { get; set; }
    public int ChannelId { get; set; }
    /// <summary>Recipients, comma or semicolon separated (addresses, or E.164 numbers for phone channels).</summary>
    public string Recipients { get; set; } = "";
    public bool SendRecovery { get; set; } = true;
    public int ReminderMinutes { get; set; }
    public int EscalateAfterMinutes { get; set; }
    public string? EscalationRecipients { get; set; }
}

/// <summary>Transactional outbox: a message is written in the same step that opens or changes an incident, and sent afterwards, so nothing is lost or sent twice.</summary>
public class DbaOutbox
{
    public long Id { get; set; }
    public long? IncidentId { get; set; }
    public int ChannelId { get; set; }
    /// <summary>Opened | Escalated | Reminder | Recovered | Digest | Test</summary>
    public string Kind { get; set; } = "Opened";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    /// <summary>Short plain-text version for phone channels (WhatsApp, SMS): no markup, no query text, no credentials.</summary>
    public string? TextBody { get; set; }
    public string Recipients { get; set; } = "";
    /// <summary>Pending | Sending | Sent | Failed | DeadLetter</summary>
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public DateTime NextAttemptUtc { get; set; } = DateTime.UtcNow;
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SentUtc { get; set; }
    public string? ProviderMessageId { get; set; }
    public string? LastError { get; set; }
    public string? DedupeKey { get; set; }
}

public class DbaDeliveryAttempt
{
    public long Id { get; set; }
    public long OutboxId { get; set; }
    public DateTime AttemptedUtc { get; set; } = DateTime.UtcNow;
    public bool Success { get; set; }
    public int DurationMs { get; set; }
    public string? Error { get; set; }
    public string? ProviderMessageId { get; set; }
}

public class DbaMaintenanceWindow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>All | Environment | Instance | Database</summary>
    public string Scope { get; set; } = "Instance";
    public string? ScopeKey { get; set; }
    /// <summary>OneOff | Weekly</summary>
    public string Kind { get; set; } = "OneOff";
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    /// <summary>Weekly: days (Mon,Tue...), local start time (HH:mm), length and the time zone they are written in.</summary>
    public string? WeeklyDays { get; set; }
    public string? WeeklyStartLocal { get; set; }
    public int? DurationMinutes { get; set; }
    public string? TimeZoneId { get; set; }
    public string? Reason { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>An agreed exception: a finding that is known and accepted until a date.</summary>
public class DbaSuppression
{
    public int Id { get; set; }
    public int? TargetId { get; set; }
    public string? DatabaseName { get; set; }
    public string? RuleId { get; set; }
    public DateTime UntilUtc { get; set; }
    public string Reason { get; set; } = "";
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public class DbaAuditEvent
{
    public long Id { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public string? UserName { get; set; }
    public string Action { get; set; } = "";
    public string? Entity { get; set; }
    public string? EntityId { get; set; }
    /// <summary>What changed. Never contains passwords, tokens or connection strings.</summary>
    public string? Detail { get; set; }
}


// ---------------------------------------------------------------------------------------------------------------- Phase 2

/// <summary>One moment of blocking: a head blocker and everyone waiting behind it. Statement text is normalized (literals masked) and truncated.</summary>
public class DbaBlockingSnapshot
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    public int HeadSessionId { get; set; }
    public string? HeadLogin { get; set; }
    public string? HeadHost { get; set; }
    public string? HeadProgram { get; set; }
    public string? HeadDatabase { get; set; }
    public string? HeadStatus { get; set; }
    public int? HeadOpenTranSeconds { get; set; }
    public string? HeadStatement { get; set; }
    public int BlockedCount { get; set; }
    public int MaxWaitSeconds { get; set; }
    public long TotalWaitSeconds { get; set; }
    public string? WaitTypes { get; set; }
    public string? WaitResources { get; set; }
    public string? ChainJson { get; set; }
}

public class DbaDeadlockEvent
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    /// <summary>Stable hash of the deadlock graph, so reading the same event again never stores it twice.</summary>
    public string DeadlockKey { get; set; } = "";
    public DateTime OccurredUtc { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    public int VictimCount { get; set; }
    public int ProcessCount { get; set; }
    public string? Databases { get; set; }
    public string? Objects { get; set; }
    public string? Summary { get; set; }
    public string? GraphJson { get; set; }
}

/// <summary>Cumulative statistics of one query (grouped by query hash) at one moment. Deltas between samples give what happened in between; counters that go down mean a reset.</summary>
public class DbaQuerySample
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    public string QueryHash { get; set; } = "";
    public string? DatabaseName { get; set; }
    public long ExecutionCount { get; set; }
    public long TotalCpuMs { get; set; }
    public long TotalElapsedMs { get; set; }
    public long TotalLogicalReads { get; set; }
    public long TotalLogicalWrites { get; set; }
    public long TotalRows { get; set; }
    public DateTime? PlanCreatedUtc { get; set; }
    public DateTime? SqlStartUtc { get; set; }
    public string? StatementText { get; set; }
    public bool HasQueryStore { get; set; }
}

/// <summary>An advisory (index, statistics, configuration, query tuning). Not an alert: it does not page anyone, and it can be dismissed with a reason.</summary>
public class DbaRecommendation
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string? DatabaseName { get; set; }
    public string? ObjectName { get; set; }
    public string RuleId { get; set; } = "";
    public int RuleVersion { get; set; } = 1;
    public string DedupeKey { get; set; } = "";
    public string Severity { get; set; } = "Info";
    public string Confidence { get; set; } = "Medium";
    public string Title { get; set; } = "";
    public string? Summary { get; set; }
    public string? DetailJson { get; set; }
    /// <summary>Ranking inside a rule family (for example the missing-index impact score).</summary>
    public double Score { get; set; }
    /// <summary>Open | Dismissed | Resolved</summary>
    public string Status { get; set; } = "Open";
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedUtc { get; set; }
    public string? DismissedBy { get; set; }
    public DateTime? DismissedUtc { get; set; }
    public string? DismissReason { get; set; }
    public DateTime? DismissedUntilUtc { get; set; }
}

/// <summary>A snapshot of server or database configuration. Only stored when it changed, so the table is a change history.</summary>
public class DbaConfigSnapshot
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Server | Database</summary>
    public string Kind { get; set; } = "Server";
    public string ScopeName { get; set; } = "";
    public string Hash { get; set; } = "";
    public string Json { get; set; } = "{}";
}

/// <summary>The latest raw cumulative counters read from one connection (JSON dictionary). The next reading is turned into a rate against it.</summary>
public class DbaCounterState
{
    public int TargetId { get; set; }
    public DateTime CollectedUtc { get; set; }
    public DateTime? SqlStartUtc { get; set; }
    public string Json { get; set; } = "{}";
}


/// <summary>A running collector worker, seen through its heartbeat. A pool with connections and no live worker is reported.</summary>
public class DbaWorker
{
    public string WorkerId { get; set; } = "";
    /// <summary>All | Collector</summary>
    public string Role { get; set; } = "All";
    public string Pools { get; set; } = "default";
    public string? HostName { get; set; }
    public int? ProcessId { get; set; }
    public string? Version { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public long RunsCompleted { get; set; }
    public string? LastError { get; set; }
}

/// <summary>What is normal for a metric at this time: percentiles of past samples per hour of day (or hour of week once there are weeks of history).</summary>
public class DbaBaseline
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string Metric { get; set; } = "";
    public string Scope { get; set; } = "";
    /// <summary>HourOfDay | HourOfWeek</summary>
    public string Kind { get; set; } = "HourOfDay";
    public int Bucket { get; set; }
    public int N { get; set; }
    public double P50 { get; set; }
    public double P90 { get; set; }
    public double P95 { get; set; }
    /// <summary>Median absolute deviation: a robust measure of spread.</summary>
    public double Mad { get; set; }
    public DateTime ComputedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A scheduled summary (daily or weekly) sent through a notification channel.</summary>
public class DbaDigest
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Daily | Weekly</summary>
    public string Frequency { get; set; } = "Daily";
    public string LocalTime { get; set; } = "08:00";
    public string? DayOfWeek { get; set; }
    public string? TimeZoneId { get; set; }
    public int ChannelId { get; set; }
    public string Recipients { get; set; } = "";
    public string? Environment { get; set; }
    public DateTime? LastSentUtc { get; set; }
    public DateTime? LastDueUtc { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
