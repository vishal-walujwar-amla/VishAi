using Microsoft.Data.SqlClient;

namespace ReportScheduler.Data;

/// <summary>
/// Versioned, idempotent schema migrations for the DBA Intelligence module. Each migration runs once, in one transaction, and is recorded in
/// <c>[rpt].[SchemaMigrations]</c>. Add a new <see cref="Migration"/> at the end for every later schema change; never edit one that has shipped.
/// </summary>
public static class DbaMigrations
{
    public sealed record Migration(string Id, string Description, string[] Statements);

    public static readonly Migration[] All =
    {
        new("dba-001-core", "DBA Intelligence core tables (inventory, capabilities, collectors, backup evidence, findings, incidents, notification outbox)", new[]
        {
            """
            CREATE TABLE rpt.DbaTargetProfile (
                TargetId INT NOT NULL CONSTRAINT PK_DbaTargetProfile PRIMARY KEY,
                MonitoringEnabled BIT NOT NULL CONSTRAINT DF_DbaTargetProfile_En DEFAULT (0),
                Environment NVARCHAR(30) NOT NULL CONSTRAINT DF_DbaTargetProfile_Env DEFAULT (N'Production'),
                Customer NVARCHAR(150) NULL, Region NVARCHAR(100) NULL, Application NVARCHAR(150) NULL,
                ScheduleTimeZoneId NVARCHAR(100) NULL, ServerTimeZoneId NVARCHAR(100) NULL, DeploymentOverride NVARCHAR(30) NULL,
                IncludeDatabases NVARCHAR(2000) NULL, ExcludeDatabases NVARCHAR(2000) NULL, Notes NVARCHAR(1000) NULL,
                UpdatedUtc DATETIME2 NOT NULL, UpdatedBy NVARCHAR(100) NULL);
            """,
            """
            CREATE TABLE rpt.DbaTargetInfo (
                TargetId INT NOT NULL CONSTRAINT PK_DbaTargetInfo PRIMARY KEY,
                PlatformClass NVARCHAR(30) NOT NULL, EngineEdition INT NULL, Edition NVARCHAR(200) NULL, ProductVersion NVARCHAR(64) NULL, ProductMajor INT NULL,
                CompatibilityLevel INT NULL, ServiceTier NVARCHAR(100) NULL, ServiceObjective NVARCHAR(100) NULL, ElasticPool NVARCHAR(200) NULL,
                CpuCount INT NULL, SchedulerCount INT NULL, NumaNodes INT NULL, MemoryMb BIGINT NULL, MachineName NVARCHAR(256) NULL, ServerName NVARCHAR(256) NULL,
                IsHadrEnabled BIT NULL, ServerLocalTime DATETIME2 NULL, ServerUtcOffsetMinutes INT NULL, ServerTimeZoneDiscovered NVARCHAR(100) NULL,
                SqlStartTimeUtc DATETIME2 NULL, DiscoveredUtc DATETIME2 NOT NULL, Error NVARCHAR(1000) NULL);
            """,
            """
            CREATE TABLE rpt.DbaCapability (
                Id INT IDENTITY(1,1) CONSTRAINT PK_DbaCapability PRIMARY KEY, TargetId INT NOT NULL, [Key] NVARCHAR(60) NOT NULL, Status NVARCHAR(20) NOT NULL,
                Detail NVARCHAR(1000) NULL, Remediation NVARCHAR(1000) NULL, CheckedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_DbaCapability ON rpt.DbaCapability (TargetId, [Key]);
            """,
            """
            CREATE TABLE rpt.DbaDatabase (
                Id INT IDENTITY(1,1) CONSTRAINT PK_DbaDatabase PRIMARY KEY, TargetId INT NOT NULL, Name NVARCHAR(128) NOT NULL, State NVARCHAR(60) NOT NULL,
                RecoveryModel NVARCHAR(20) NULL, PreviousRecoveryModel NVARCHAR(20) NULL, RecoveryChangedUtc DATETIME2 NULL, CompatibilityLevel INT NULL,
                CreateDateServer DATETIME2 NULL, LastRestoreServer DATETIME2 NULL, IsReadOnly BIT NOT NULL, IsSystem BIT NOT NULL, IsStandby BIT NOT NULL,
                InAvailabilityGroup BIT NOT NULL, IsPreferredBackupReplica BIT NULL, Included BIT NOT NULL, FirstSeenUtc DATETIME2 NOT NULL, LastSeenUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_DbaDatabase ON rpt.DbaDatabase (TargetId, Name);
            """,
            """
            CREATE TABLE rpt.DbaCollectorRun (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaCollectorRun PRIMARY KEY, TargetId INT NOT NULL, Collector NVARCHAR(60) NOT NULL, StartedUtc DATETIME2 NOT NULL,
                DurationMs INT NOT NULL, Status NVARCHAR(20) NOT NULL, Rows INT NOT NULL, Completeness NVARCHAR(10) NOT NULL, Error NVARCHAR(1500) NULL, SourceTimeUtc DATETIME2 NULL);
            CREATE INDEX IX_DbaCollectorRun ON rpt.DbaCollectorRun (TargetId, Collector, StartedUtc DESC);
            """,
            """
            CREATE TABLE rpt.DbaCollectorSchedule (
                TargetId INT NOT NULL, Collector NVARCHAR(60) NOT NULL, NextDueUtc DATETIME2 NOT NULL, LeaseOwner NVARCHAR(100) NULL, LeaseUntilUtc DATETIME2 NULL,
                LastStartedUtc DATETIME2 NULL, LastFinishedUtc DATETIME2 NULL, LastStatus NVARCHAR(20) NULL, ConsecutiveFailures INT NOT NULL CONSTRAINT DF_DbaSched_F DEFAULT (0),
                CONSTRAINT PK_DbaCollectorSchedule PRIMARY KEY (TargetId, Collector));
            CREATE INDEX IX_DbaCollectorSchedule_Due ON rpt.DbaCollectorSchedule (NextDueUtc) INCLUDE (LeaseUntilUtc);
            """,
            """
            CREATE TABLE rpt.DbaMetricSample (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaMetricSample PRIMARY KEY, TargetId INT NOT NULL, Metric NVARCHAR(80) NOT NULL, Scope NVARCHAR(260) NOT NULL,
                Value FLOAT NOT NULL, Value2 FLOAT NULL, CollectedUtc DATETIME2 NOT NULL, Extra NVARCHAR(500) NULL);
            CREATE INDEX IX_DbaMetricSample ON rpt.DbaMetricSample (TargetId, Metric, Scope, CollectedUtc DESC);
            """,
            """
            CREATE TABLE rpt.DbaBackupObservation (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaBackupObservation PRIMARY KEY, TargetId INT NOT NULL, DatabaseName NVARCHAR(128) NOT NULL, BackupSetId INT NOT NULL,
                Type NVARCHAR(4) NOT NULL, StartLocal DATETIME2 NOT NULL, FinishLocal DATETIME2 NOT NULL, StartUtc DATETIME2 NOT NULL, FinishUtc DATETIME2 NOT NULL,
                SizeBytes BIGINT NULL, CompressedBytes BIGINT NULL, IsCopyOnly BIT NOT NULL, HasChecksum BIT NOT NULL, IsCompressed BIT NOT NULL, IsEncrypted BIT NOT NULL,
                IsDamaged BIT NOT NULL, IsSnapshot BIT NOT NULL, DeviceType NVARCHAR(40) NULL, PhysicalDevice NVARCHAR(300) NULL,
                FirstLsn DECIMAL(25,0) NULL, LastLsn DECIMAL(25,0) NULL, CheckpointLsn DECIMAL(25,0) NULL, DatabaseBackupLsn DECIMAL(25,0) NULL, DifferentialBaseLsn DECIMAL(25,0) NULL,
                FirstRecoveryForkGuid UNIQUEIDENTIFIER NULL, LastRecoveryForkGuid UNIQUEIDENTIFIER NULL, RecoveryModel NVARCHAR(20) NULL, CollectedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_DbaBackupObservation ON rpt.DbaBackupObservation (TargetId, BackupSetId);
            CREATE INDEX IX_DbaBackupObservation_Db ON rpt.DbaBackupObservation (TargetId, DatabaseName, Type, FinishUtc DESC);
            """,
            """
            CREATE TABLE rpt.DbaRunningBackup (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaRunningBackup PRIMARY KEY, TargetId INT NOT NULL, DatabaseName NVARCHAR(128) NOT NULL, Command NVARCHAR(60) NOT NULL,
                StartUtc DATETIME2 NOT NULL, PercentComplete FLOAT NOT NULL, ObservedUtc DATETIME2 NOT NULL);
            CREATE INDEX IX_DbaRunningBackup ON rpt.DbaRunningBackup (TargetId);
            """,
            """
            CREATE TABLE rpt.DbaJobOutcome (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaJobOutcome PRIMARY KEY, TargetId INT NOT NULL, JobName NVARCHAR(200) NOT NULL, RunUtc DATETIME2 NOT NULL,
                Outcome NVARCHAR(20) NOT NULL, DurationSec INT NOT NULL, Message NVARCHAR(400) NULL);
            CREATE INDEX IX_DbaJobOutcome ON rpt.DbaJobOutcome (TargetId, RunUtc DESC);
            """,
            """
            CREATE TABLE rpt.DbaPolicy (
                Id INT IDENTITY(1,1) CONSTRAINT PK_DbaPolicy PRIMARY KEY, Scope NVARCHAR(20) NOT NULL, ScopeKey NVARCHAR(200) NOT NULL, [Key] NVARCHAR(40) NOT NULL,
                Json NVARCHAR(MAX) NOT NULL, UpdatedUtc DATETIME2 NOT NULL, UpdatedBy NVARCHAR(100) NULL);
            CREATE UNIQUE INDEX UX_DbaPolicy ON rpt.DbaPolicy (Scope, ScopeKey, [Key]);
            """,
            """
            CREATE TABLE rpt.DbaBackupGap (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaBackupGap PRIMARY KEY, TargetId INT NOT NULL, DatabaseName NVARCHAR(128) NOT NULL, Kind NVARCHAR(20) NOT NULL,
                ScheduledUtc DATETIME2 NOT NULL, ExpectedByUtc DATETIME2 NOT NULL, DeadlineUtc DATETIME2 NOT NULL, WindowEndUtc DATETIME2 NOT NULL, Status NVARCHAR(20) NOT NULL,
                CompletedUtc DATETIME2 NULL, DelayMinutes INT NULL, Evidence NVARCHAR(800) NULL, EvaluatedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_DbaBackupGap ON rpt.DbaBackupGap (TargetId, DatabaseName, Kind, ScheduledUtc);
            """,
            """
            CREATE TABLE rpt.DbaFinding (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaFinding PRIMARY KEY, TargetId INT NOT NULL, DatabaseName NVARCHAR(128) NULL, ObjectName NVARCHAR(260) NULL,
                RuleId NVARCHAR(60) NOT NULL, RuleVersion INT NOT NULL, DedupeKey NVARCHAR(300) NOT NULL, Severity NVARCHAR(12) NOT NULL, Status NVARCHAR(30) NOT NULL,
                Confidence NVARCHAR(10) NOT NULL, Title NVARCHAR(300) NOT NULL, Summary NVARCHAR(1500) NULL, DetailJson NVARCHAR(MAX) NULL, FirstSeenUtc DATETIME2 NOT NULL,
                LastSeenUtc DATETIME2 NOT NULL, ConsecutiveHits INT NOT NULL, ConsecutiveClears INT NOT NULL, Active BIT NOT NULL, IncidentId BIGINT NULL);
            CREATE UNIQUE INDEX UX_DbaFinding_Key ON rpt.DbaFinding (DedupeKey);
            CREATE INDEX IX_DbaFinding_Target ON rpt.DbaFinding (TargetId, Active);
            """,
            """
            CREATE TABLE rpt.DbaIncident (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaIncident PRIMARY KEY, DedupeKey NVARCHAR(300) NOT NULL, TargetId INT NOT NULL, DatabaseName NVARCHAR(128) NULL,
                RuleId NVARCHAR(60) NOT NULL, Title NVARCHAR(300) NOT NULL, Severity NVARCHAR(12) NOT NULL, Status NVARCHAR(20) NOT NULL, OpenedUtc DATETIME2 NOT NULL,
                LastSeenUtc DATETIME2 NOT NULL, ResolvedUtc DATETIME2 NULL, AckedBy NVARCHAR(100) NULL, AckedUtc DATETIME2 NULL, EscalationLevel INT NOT NULL,
                LastNotifiedUtc DATETIME2 NULL, NextReminderUtc DATETIME2 NULL, Occurrences INT NOT NULL, GapCount INT NOT NULL, SuppressedUntilUtc DATETIME2 NULL,
                SuppressionReason NVARCHAR(300) NULL, DetailJson NVARCHAR(MAX) NULL);
            CREATE INDEX IX_DbaIncident_Key ON rpt.DbaIncident (DedupeKey, Status);
            CREATE INDEX IX_DbaIncident_Status ON rpt.DbaIncident (Status, Severity, OpenedUtc DESC);
            """,
            """
            CREATE TABLE rpt.DbaIncidentEvent (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaIncidentEvent PRIMARY KEY, IncidentId BIGINT NOT NULL, AtUtc DATETIME2 NOT NULL, Kind NVARCHAR(30) NOT NULL,
                [By] NVARCHAR(100) NULL, Text NVARCHAR(1500) NULL);
            CREATE INDEX IX_DbaIncidentEvent ON rpt.DbaIncidentEvent (IncidentId, AtUtc);
            """,
            """
            CREATE TABLE rpt.DbaNotificationChannel (
                Id INT IDENTITY(1,1) CONSTRAINT PK_DbaNotificationChannel PRIMARY KEY, Kind NVARCHAR(20) NOT NULL, Name NVARCHAR(120) NOT NULL, Enabled BIT NOT NULL,
                ConfigJson NVARCHAR(MAX) NOT NULL, SecretProtected NVARCHAR(MAX) NULL, UpdatedUtc DATETIME2 NOT NULL, UpdatedBy NVARCHAR(100) NULL,
                LastTestUtc DATETIME2 NULL, LastTestResult NVARCHAR(500) NULL);
            """,
            """
            CREATE TABLE rpt.DbaRoutingRule (
                Id INT IDENTITY(1,1) CONSTRAINT PK_DbaRoutingRule PRIMARY KEY, Name NVARCHAR(120) NOT NULL, Enabled BIT NOT NULL, Priority INT NOT NULL, MinSeverity NVARCHAR(12) NOT NULL,
                Environment NVARCHAR(30) NULL, TargetId INT NULL, DatabasePattern NVARCHAR(200) NULL, RuleIdPattern NVARCHAR(100) NULL, ChannelId INT NOT NULL,
                Recipients NVARCHAR(1000) NOT NULL, SendRecovery BIT NOT NULL, ReminderMinutes INT NOT NULL, EscalateAfterMinutes INT NOT NULL, EscalationRecipients NVARCHAR(1000) NULL);
            """,
            """
            CREATE TABLE rpt.DbaOutbox (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaOutbox PRIMARY KEY, IncidentId BIGINT NULL, ChannelId INT NOT NULL, Kind NVARCHAR(20) NOT NULL, Subject NVARCHAR(400) NOT NULL,
                Body NVARCHAR(MAX) NOT NULL, Recipients NVARCHAR(1000) NOT NULL, Status NVARCHAR(12) NOT NULL, Attempts INT NOT NULL, NextAttemptUtc DATETIME2 NOT NULL,
                LeaseOwner NVARCHAR(100) NULL, LeaseUntilUtc DATETIME2 NULL, CreatedUtc DATETIME2 NOT NULL, SentUtc DATETIME2 NULL, ProviderMessageId NVARCHAR(200) NULL,
                LastError NVARCHAR(1500) NULL, DedupeKey NVARCHAR(300) NULL);
            CREATE INDEX IX_DbaOutbox_Due ON rpt.DbaOutbox (Status, NextAttemptUtc);
            CREATE INDEX IX_DbaOutbox_Incident ON rpt.DbaOutbox (IncidentId);
            """,
            """
            CREATE TABLE rpt.DbaDeliveryAttempt (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaDeliveryAttempt PRIMARY KEY, OutboxId BIGINT NOT NULL, AttemptedUtc DATETIME2 NOT NULL, Success BIT NOT NULL,
                DurationMs INT NOT NULL, Error NVARCHAR(1500) NULL, ProviderMessageId NVARCHAR(200) NULL);
            CREATE INDEX IX_DbaDeliveryAttempt ON rpt.DbaDeliveryAttempt (OutboxId);
            """,
            """
            CREATE TABLE rpt.DbaMaintenanceWindow (
                Id INT IDENTITY(1,1) CONSTRAINT PK_DbaMaintenanceWindow PRIMARY KEY, Name NVARCHAR(150) NOT NULL, Enabled BIT NOT NULL, Scope NVARCHAR(20) NOT NULL, ScopeKey NVARCHAR(200) NULL,
                Kind NVARCHAR(10) NOT NULL, StartUtc DATETIME2 NULL, EndUtc DATETIME2 NULL, WeeklyDays NVARCHAR(40) NULL, WeeklyStartLocal NVARCHAR(10) NULL, DurationMinutes INT NULL,
                TimeZoneId NVARCHAR(100) NULL, Reason NVARCHAR(500) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            """,
            """
            CREATE TABLE rpt.DbaSuppression (
                Id INT IDENTITY(1,1) CONSTRAINT PK_DbaSuppression PRIMARY KEY, TargetId INT NULL, DatabaseName NVARCHAR(128) NULL, RuleId NVARCHAR(60) NULL, UntilUtc DATETIME2 NOT NULL,
                Reason NVARCHAR(500) NOT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            """,
            """
            CREATE TABLE rpt.DbaAuditEvent (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaAuditEvent PRIMARY KEY, AtUtc DATETIME2 NOT NULL, UserName NVARCHAR(100) NULL, Action NVARCHAR(80) NOT NULL,
                Entity NVARCHAR(60) NULL, EntityId NVARCHAR(100) NULL, Detail NVARCHAR(2000) NULL);
            CREATE INDEX IX_DbaAuditEvent ON rpt.DbaAuditEvent (AtUtc DESC);
            """,
        }),
        new("dba-002-dedupe-guards", "Sustained-hit requirement on findings; database-level guards against duplicate incidents and duplicate notifications", new[]
        {
            "ALTER TABLE rpt.DbaFinding ADD SustainedRequired INT NOT NULL CONSTRAINT DF_DbaFinding_Sustained DEFAULT 1;",
            // One active incident per dedupe key, even if two workers evaluate at the same moment.
            "CREATE UNIQUE INDEX UX_DbaIncident_Active ON rpt.DbaIncident (DedupeKey) WHERE Status <> 'Resolved';",
            // One outbox message per logical notification.
            "CREATE UNIQUE INDEX UX_DbaOutbox_Dedupe ON rpt.DbaOutbox (DedupeKey) WHERE DedupeKey IS NOT NULL;",
        }),
        new("dba-003-performance", "Phase 2: blocking snapshots, deadlock events, query statistics, recommendations, configuration snapshots", new[]
        {
            "ALTER TABLE rpt.DbaTargetInfo ADD ConnectedDatabase NVARCHAR(128) NULL;",
            """
            CREATE TABLE rpt.DbaBlockingSnapshot (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaBlockingSnapshot PRIMARY KEY, TargetId INT NOT NULL, CollectedUtc DATETIME2 NOT NULL,
                HeadSessionId INT NOT NULL, HeadLogin NVARCHAR(128) NULL, HeadHost NVARCHAR(128) NULL, HeadProgram NVARCHAR(256) NULL, HeadDatabase NVARCHAR(128) NULL,
                HeadStatus NVARCHAR(30) NULL, HeadOpenTranSeconds INT NULL, HeadStatement NVARCHAR(600) NULL,
                BlockedCount INT NOT NULL, MaxWaitSeconds INT NOT NULL, TotalWaitSeconds BIGINT NOT NULL, WaitTypes NVARCHAR(300) NULL, WaitResources NVARCHAR(600) NULL, ChainJson NVARCHAR(MAX) NULL);
            CREATE INDEX IX_DbaBlockingSnapshot ON rpt.DbaBlockingSnapshot (TargetId, CollectedUtc DESC);
            """,
            """
            CREATE TABLE rpt.DbaDeadlockEvent (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaDeadlockEvent PRIMARY KEY, TargetId INT NOT NULL, DeadlockKey NVARCHAR(64) NOT NULL, OccurredUtc DATETIME2 NOT NULL, CollectedUtc DATETIME2 NOT NULL,
                VictimCount INT NOT NULL, ProcessCount INT NOT NULL, Databases NVARCHAR(300) NULL, Objects NVARCHAR(600) NULL, Summary NVARCHAR(1000) NULL, GraphJson NVARCHAR(MAX) NULL);
            CREATE UNIQUE INDEX UX_DbaDeadlockEvent ON rpt.DbaDeadlockEvent (TargetId, DeadlockKey);
            CREATE INDEX IX_DbaDeadlockEvent_Time ON rpt.DbaDeadlockEvent (TargetId, OccurredUtc DESC);
            """,
            """
            CREATE TABLE rpt.DbaQuerySample (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaQuerySample PRIMARY KEY, TargetId INT NOT NULL, CollectedUtc DATETIME2 NOT NULL, QueryHash NVARCHAR(40) NOT NULL, DatabaseName NVARCHAR(128) NULL,
                ExecutionCount BIGINT NOT NULL, TotalCpuMs BIGINT NOT NULL, TotalElapsedMs BIGINT NOT NULL, TotalLogicalReads BIGINT NOT NULL, TotalLogicalWrites BIGINT NOT NULL, TotalRows BIGINT NOT NULL,
                PlanCreatedUtc DATETIME2 NULL, SqlStartUtc DATETIME2 NULL, StatementText NVARCHAR(600) NULL, HasQueryStore BIT NOT NULL CONSTRAINT DF_DbaQuerySample_Qs DEFAULT 0);
            CREATE INDEX IX_DbaQuerySample ON rpt.DbaQuerySample (TargetId, QueryHash, CollectedUtc DESC);
            CREATE INDEX IX_DbaQuerySample_Time ON rpt.DbaQuerySample (TargetId, CollectedUtc DESC);
            """,
            """
            CREATE TABLE rpt.DbaRecommendation (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaRecommendation PRIMARY KEY, TargetId INT NOT NULL, DatabaseName NVARCHAR(128) NULL, ObjectName NVARCHAR(300) NULL, RuleId NVARCHAR(60) NOT NULL, RuleVersion INT NOT NULL,
                DedupeKey NVARCHAR(450) NOT NULL, Severity NVARCHAR(12) NOT NULL, Confidence NVARCHAR(10) NOT NULL, Title NVARCHAR(300) NOT NULL, Summary NVARCHAR(1500) NULL, DetailJson NVARCHAR(MAX) NULL, Score FLOAT NOT NULL,
                Status NVARCHAR(12) NOT NULL, FirstSeenUtc DATETIME2 NOT NULL, LastSeenUtc DATETIME2 NOT NULL, ResolvedUtc DATETIME2 NULL, DismissedBy NVARCHAR(100) NULL, DismissedUtc DATETIME2 NULL, DismissReason NVARCHAR(500) NULL, DismissedUntilUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_DbaRecommendation ON rpt.DbaRecommendation (TargetId, DedupeKey);
            CREATE INDEX IX_DbaRecommendation_Status ON rpt.DbaRecommendation (Status, Score DESC);
            """,
            """
            CREATE TABLE rpt.DbaConfigSnapshot (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaConfigSnapshot PRIMARY KEY, TargetId INT NOT NULL, CollectedUtc DATETIME2 NOT NULL, Kind NVARCHAR(20) NOT NULL, ScopeName NVARCHAR(128) NOT NULL, Hash NVARCHAR(64) NOT NULL, Json NVARCHAR(MAX) NOT NULL);
            CREATE INDEX IX_DbaConfigSnapshot ON rpt.DbaConfigSnapshot (TargetId, Kind, ScopeName, CollectedUtc DESC);
            """,
        }),
        new("dba-004-counter-state", "Phase 2: latest raw cumulative counters per connection (one row updated in place)", new[]
        {
            """
            CREATE TABLE rpt.DbaCounterState (
                TargetId INT NOT NULL CONSTRAINT PK_DbaCounterState PRIMARY KEY, CollectedUtc DATETIME2 NOT NULL, SqlStartUtc DATETIME2 NULL, Json NVARCHAR(MAX) NOT NULL);
            """,
        }),
        new("dba-005-phase3", "Phase 3: collector pools and worker heartbeats, baselines, digests, plain-text notification body", new[]
        {
            "ALTER TABLE rpt.DbaTargetProfile ADD CollectorPool NVARCHAR(60) NOT NULL CONSTRAINT DF_DbaTargetProfile_Pool DEFAULT N'default';",
            "ALTER TABLE rpt.DbaOutbox ADD TextBody NVARCHAR(1200) NULL;",
            """
            CREATE TABLE rpt.DbaWorker (
                WorkerId NVARCHAR(150) NOT NULL CONSTRAINT PK_DbaWorker PRIMARY KEY, Role NVARCHAR(20) NOT NULL, Pools NVARCHAR(300) NOT NULL, HostName NVARCHAR(150) NULL, ProcessId INT NULL,
                Version NVARCHAR(40) NULL, StartedUtc DATETIME2 NOT NULL, LastSeenUtc DATETIME2 NOT NULL, RunsCompleted BIGINT NOT NULL CONSTRAINT DF_DbaWorker_Runs DEFAULT 0, LastError NVARCHAR(500) NULL);
            """,
            """
            CREATE TABLE rpt.DbaBaseline (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_DbaBaseline PRIMARY KEY, TargetId INT NOT NULL, Metric NVARCHAR(60) NOT NULL, Scope NVARCHAR(200) NOT NULL, Kind NVARCHAR(12) NOT NULL, Bucket INT NOT NULL,
                N INT NOT NULL, P50 FLOAT NOT NULL, P90 FLOAT NOT NULL, P95 FLOAT NOT NULL, Mad FLOAT NOT NULL, ComputedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_DbaBaseline ON rpt.DbaBaseline (TargetId, Metric, Scope, Bucket);
            """,
            """
            CREATE TABLE rpt.DbaDigest (
                Id INT IDENTITY(1,1) CONSTRAINT PK_DbaDigest PRIMARY KEY, Name NVARCHAR(100) NOT NULL, Enabled BIT NOT NULL, Frequency NVARCHAR(10) NOT NULL, LocalTime NVARCHAR(5) NOT NULL, DayOfWeek NVARCHAR(10) NULL,
                TimeZoneId NVARCHAR(100) NULL, ChannelId INT NOT NULL, Recipients NVARCHAR(1000) NOT NULL, Environment NVARCHAR(30) NULL, LastSentUtc DATETIME2 NULL, LastDueUtc DATETIME2 NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            """,
        }),
        new("prof-001-profiler", "SQL Profiler, SP Diagnostics and reviewed fixes: targets, capture sessions, events, calls, entity mappings, analyses, findings, fixes, candidates, tests, history, deployments", new[]
        {
            """
            CREATE TABLE rpt.ProfilerTargets (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ProfilerTargets PRIMARY KEY, ConnRef NVARCHAR(20) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL, Environment NVARCHAR(20) NOT NULL,
                Notes NVARCHAR(500) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_ProfilerTargets ON rpt.ProfilerTargets (ConnRef, DatabaseName);
            """,
            """
            CREATE TABLE rpt.ProfilerSessions (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerSessions PRIMARY KEY, TargetId INT NOT NULL, Name NVARCHAR(150) NOT NULL, XeName NVARCHAR(128) NOT NULL, Mode NVARCHAR(20) NOT NULL,
                Scope NVARCHAR(MAX) NOT NULL, Platform NVARCHAR(40) NULL, XeScope NVARCHAR(10) NULL, State NVARCHAR(20) NOT NULL, CreatedUtc DATETIME2 NOT NULL, StartedUtc DATETIME2 NULL,
                EndsUtc DATETIME2 NULL, StoppedUtc DATETIME2 NULL, LastPollUtc DATETIME2 NULL, LastSeq BIGINT NOT NULL, EventsRead INT NOT NULL, EventsKept INT NOT NULL, EventsExcluded INT NOT NULL,
                Dropped BIGINT NOT NULL, Lost BIGINT NOT NULL, Truncated BIT NOT NULL, MaxEvents INT NOT NULL, Saved BIT NOT NULL, Error NVARCHAR(2000) NULL, CreatedBy NVARCHAR(100) NULL,
                StoppedBy NVARCHAR(100) NULL, StopReason NVARCHAR(300) NULL, LeaseOwner NVARCHAR(150) NULL, LeaseUntilUtc DATETIME2 NULL, DdlText NVARCHAR(MAX) NULL);
            CREATE UNIQUE INDEX UX_ProfilerSessions_Xe ON rpt.ProfilerSessions (XeName);
            CREATE INDEX IX_ProfilerSessions_State ON rpt.ProfilerSessions (State);
            """,
            """
            CREATE TABLE rpt.ProfilerEvents (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerEvents PRIMARY KEY, SessionId BIGINT NOT NULL, Seq BIGINT NOT NULL, Utc DATETIME2 NOT NULL, Kind NVARCHAR(40) NOT NULL,
                Activity NVARCHAR(40) NULL, ActivitySeq INT NOT NULL, Spid INT NOT NULL, ObjectId INT NULL, ObjectName NVARCHAR(260) NULL, DurationUs BIGINT NULL, CpuUs BIGINT NULL,
                Reads BIGINT NULL, Writes BIGINT NULL, Rows BIGINT NULL, Result NVARCHAR(20) NULL, ErrorNumber INT NULL, Severity INT NULL, Message NVARCHAR(2000) NULL,
                Statement NVARCHAR(4000) NULL, StatementProtected NVARCHAR(MAX) NULL, Line INT NULL, OffsetStart INT NULL, OffsetEnd INT NULL, App NVARCHAR(256) NULL, Login NVARCHAR(256) NULL,
                Host NVARCHAR(256) NULL, QueryHash NVARCHAR(40) NULL, PlanHandle NVARCHAR(140) NULL, Tag NVARCHAR(400) NULL);
            CREATE UNIQUE INDEX UX_ProfilerEvents ON rpt.ProfilerEvents (SessionId, Seq);
            CREATE INDEX IX_ProfilerEvents_Activity ON rpt.ProfilerEvents (SessionId, Activity);
            """,
            """
            CREATE TABLE rpt.ProfilerCalls (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerCalls PRIMARY KEY, SessionId BIGINT NOT NULL, Utc DATETIME2 NOT NULL, Source NVARCHAR(20) NOT NULL, SchemaName NVARCHAR(128) NULL,
                ProcName NVARCHAR(128) NULL, ObjectId INT NULL, Entity NVARCHAR(128) NULL, Operation NVARCHAR(128) NULL, EntityBasis NVARCHAR(100) NULL, Correlation NVARCHAR(100) NULL,
                DurationUs BIGINT NULL, CpuUs BIGINT NULL, Reads BIGINT NULL, Writes BIGINT NULL, Rows BIGINT NULL, MetricBasis NVARCHAR(150) NOT NULL, Status NVARCHAR(20) NOT NULL,
                ErrorSummary NVARCHAR(1000) NULL, App NVARCHAR(256) NULL, Login NVARCHAR(256) NULL, Spid INT NOT NULL, Activity NVARCHAR(40) NULL, NestedCalls INT NOT NULL, Statements INT NOT NULL,
                Fingerprint NVARCHAR(40) NULL, ParamsRedacted NVARCHAR(4000) NULL, DetailJson NVARCHAR(MAX) NULL);
            CREATE INDEX IX_ProfilerCalls_Session ON rpt.ProfilerCalls (SessionId, Utc);
            CREATE INDEX IX_ProfilerCalls_Activity ON rpt.ProfilerCalls (SessionId, Activity);
            """,
            """
            CREATE TABLE rpt.ProfilerEntityMaps (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ProfilerEntityMaps PRIMARY KEY, TargetId INT NOT NULL, Entity NVARCHAR(128) NOT NULL, Operation NVARCHAR(128) NOT NULL, Kind NVARCHAR(20) NOT NULL,
                Pattern NVARCHAR(400) NOT NULL, Notes NVARCHAR(500) NULL, Enabled BIT NOT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            """,
            """
            CREATE TABLE rpt.ProfilerAnalyses (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerAnalyses PRIMARY KEY, TargetId INT NOT NULL, SchemaName NVARCHAR(128) NOT NULL, ProcName NVARCHAR(128) NOT NULL,
                DefinitionHash NVARCHAR(64) NULL, EngineVersion NVARCHAR(20) NOT NULL, Utc DATETIME2 NOT NULL, [By] NVARCHAR(100) NULL, SessionId BIGINT NULL, Unsupported NVARCHAR(500) NULL,
                Summary NVARCHAR(MAX) NOT NULL);
            CREATE TABLE rpt.ProfilerFindings (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerFindings PRIMARY KEY, AnalysisId BIGINT NOT NULL, TargetId INT NOT NULL, SchemaName NVARCHAR(128) NOT NULL, ProcName NVARCHAR(128) NOT NULL,
                RuleId NVARCHAR(20) NOT NULL, RuleVersion INT NOT NULL, Severity NVARCHAR(10) NOT NULL, Confidence NVARCHAR(20) NOT NULL, Title NVARCHAR(300) NOT NULL, Evidence NVARCHAR(MAX) NOT NULL,
                EvidenceKind NVARCHAR(100) NOT NULL, Line INT NULL, Col INT NULL, Recommendation NVARCHAR(2000) NOT NULL, Tradeoffs NVARCHAR(2000) NOT NULL, Validation NVARCHAR(2000) NOT NULL,
                FixSupport NVARCHAR(20) NOT NULL);
            CREATE INDEX IX_ProfilerFindings ON rpt.ProfilerFindings (AnalysisId);
            """,
            """
            CREATE TABLE rpt.ProfilerFixes (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerFixes PRIMARY KEY, TargetId INT NOT NULL, SchemaName NVARCHAR(128) NOT NULL, ProcName NVARCHAR(128) NOT NULL, Title NVARCHAR(300) NOT NULL,
                Severity NVARCHAR(10) NOT NULL, State NVARCHAR(30) NOT NULL, FindingIds NVARCHAR(1000) NOT NULL, AnalysisId BIGINT NULL, CandidateId BIGINT NULL, ApprovedCandidateId BIGINT NULL,
                Environment NVARCHAR(20) NOT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, UpdatedUtc DATETIME2 NOT NULL);
            CREATE INDEX IX_ProfilerFixes_State ON rpt.ProfilerFixes (State);
            CREATE TABLE rpt.ProfilerCandidates (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerCandidates PRIMARY KEY, FixId BIGINT NOT NULL, Version INT NOT NULL, Kind NVARCHAR(20) NOT NULL, Author NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL,
                OriginalDefinition NVARCHAR(MAX) NOT NULL, OriginalHash NVARCHAR(64) NOT NULL, ProposedDefinition NVARCHAR(MAX) NOT NULL, ProposedHash NVARCHAR(64) NOT NULL,
                ForwardScript NVARCHAR(MAX) NOT NULL, RollbackScript NVARCHAR(MAX) NOT NULL, RollbackLimits NVARCHAR(2000) NOT NULL, Explanation NVARCHAR(MAX) NOT NULL, RuleIds NVARCHAR(400) NOT NULL,
                Checks NVARCHAR(MAX) NOT NULL, Expectations NVARCHAR(MAX) NOT NULL, AnsiNulls BIT NOT NULL, QuotedIdentifier BIT NOT NULL);
            CREATE UNIQUE INDEX UX_ProfilerCandidates ON rpt.ProfilerCandidates (FixId, Version);
            """,
            """
            CREATE TABLE rpt.ProfilerTestCases (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerTestCases PRIMARY KEY, FixId BIGINT NOT NULL, Name NVARCHAR(150) NOT NULL, ParamsJson NVARCHAR(MAX) NOT NULL, CheckQuery NVARCHAR(4000) NULL,
                OrderSensitive BIT NOT NULL, RollbackAfterRun BIT NOT NULL, Notes NVARCHAR(1000) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            CREATE TABLE rpt.ProfilerTestRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerTestRuns PRIMARY KEY, FixId BIGINT NOT NULL, CandidateId BIGINT NOT NULL, TestTargetId INT NOT NULL, StartedUtc DATETIME2 NOT NULL,
                FinishedUtc DATETIME2 NULL, [By] NVARCHAR(100) NULL, Status NVARCHAR(20) NOT NULL, Passed BIT NOT NULL, Result NVARCHAR(MAX) NOT NULL);
            CREATE INDEX IX_ProfilerTestRuns ON rpt.ProfilerTestRuns (FixId, CandidateId);
            """,
            """
            CREATE TABLE rpt.ProfilerFixEvents (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerFixEvents PRIMARY KEY, FixId BIGINT NOT NULL, CandidateId BIGINT NULL, Utc DATETIME2 NOT NULL, UserName NVARCHAR(100) NULL,
                Action NVARCHAR(40) NOT NULL, FromState NVARCHAR(30) NULL, ToState NVARCHAR(30) NULL, Note NVARCHAR(2000) NULL, Environment NVARCHAR(20) NULL, Details NVARCHAR(MAX) NULL);
            CREATE INDEX IX_ProfilerFixEvents ON rpt.ProfilerFixEvents (FixId, Utc);
            CREATE TABLE rpt.ProfilerDeployments (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ProfilerDeployments PRIMARY KEY, FixId BIGINT NOT NULL, CandidateId BIGINT NOT NULL, Kind NVARCHAR(20) NOT NULL, TargetId INT NOT NULL,
                DatabaseName NVARCHAR(128) NOT NULL, Environment NVARCHAR(20) NOT NULL, Utc DATETIME2 NOT NULL, [By] NVARCHAR(100) NULL, HashBefore NVARCHAR(64) NULL, HashAfter NVARCHAR(64) NULL,
                DefinitionBefore NVARCHAR(MAX) NULL, Outcome NVARCHAR(30) NOT NULL, Error NVARCHAR(2000) NULL, Checks NVARCHAR(MAX) NULL);
            CREATE INDEX IX_ProfilerDeployments ON rpt.ProfilerDeployments (FixId);
            """,
        }),
        new("prof-002-paths-calls-backups", "SQL Profiler: execution path per call, the call a fix came from, backup procedure created before apply", new[]
        {
            "ALTER TABLE rpt.ProfilerCalls ADD Path NVARCHAR(1000) NULL;",
            "ALTER TABLE rpt.ProfilerFixes ADD SessionId BIGINT NULL, CallId BIGINT NULL;",
            "ALTER TABLE rpt.ProfilerDeployments ADD BackupName NVARCHAR(260) NULL;",
        }),
        new("zup-001-znode-upgrade", "ZnodeUpgrade from 9x to 10x: version reading settings, supplied upgrade scripts, runs, run steps and run log", new[]
        {
            """
            CREATE TABLE rpt.ZupSettings (Id INT NOT NULL CONSTRAINT PK_ZupSettings PRIMARY KEY, ConfigJson NVARCHAR(MAX) NOT NULL, UpdatedBy NVARCHAR(100) NULL, UpdatedUtc DATETIME2 NOT NULL);
            """,
            """
            CREATE TABLE rpt.ZupScripts (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupScripts PRIMARY KEY, FileName NVARCHAR(260) NOT NULL, Content NVARCHAR(MAX) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, SizeBytes INT NOT NULL,
                Step INT NULL, Part INT NOT NULL, Requires NVARCHAR(400) NULL, Expects NVARCHAR(400) NULL, DependsOn NVARCHAR(200) NULL, PostCheckSql NVARCHAR(4000) NULL, Notes NVARCHAR(1000) NULL,
                DetectedRequires NVARCHAR(400) NULL, DetectedExpects NVARCHAR(400) NULL, DetectedCondition NVARCHAR(2000) NULL, DetectionState NVARCHAR(20) NOT NULL, DetectionNotes NVARCHAR(2000) NULL,
                AnalysisJson NVARCHAR(MAX) NOT NULL, Validation NVARCHAR(20) NOT NULL, IsArchived BIT NOT NULL, UploadedBy NVARCHAR(100) NULL, UploadedUtc DATETIME2 NOT NULL,
                ConfiguredBy NVARCHAR(100) NULL, ConfiguredUtc DATETIME2 NULL);
            CREATE INDEX IX_ZupScripts_Sha ON rpt.ZupScripts (Sha256);
            """,
            """
            CREATE TABLE rpt.ZupRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupRuns PRIMARY KEY, ConnRef NVARCHAR(20) NOT NULL, InstanceName NVARCHAR(200) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL,
                TargetKey NVARCHAR(400) NOT NULL, TargetFingerprint NVARCHAR(600) NOT NULL, PlanJson NVARCHAR(MAX) NOT NULL, PlanHash NVARCHAR(64) NOT NULL,
                StartVersion NVARCHAR(400) NULL, TargetVersion NVARCHAR(400) NULL, LastVerifiedVersion NVARCHAR(400) NULL, ObservedFinalVersion NVARCHAR(400) NULL,
                StartRecordJson NVARCHAR(MAX) NULL, FinalRecordJson NVARCHAR(MAX) NULL, Status NVARCHAR(30) NOT NULL, HoldsLock BIT NOT NULL, ReviewRequired BIT NOT NULL,
                ReviewedBy NVARCHAR(100) NULL, ReviewedUtc DATETIME2 NULL, ReviewNote NVARCHAR(2000) NULL, CancelRequested BIT NOT NULL, CancelRequestedBy NVARCHAR(100) NULL,
                TotalSteps INT NOT NULL, CompletedSteps INT NOT NULL, ActiveScriptId INT NULL, ActiveFile NVARCHAR(260) NULL, Notification NVARCHAR(1000) NULL, Error NVARCHAR(2000) NULL,
                ResumedFromRunId BIGINT NULL, HangfireJobId NVARCHAR(50) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupRuns_ActiveTarget ON rpt.ZupRuns (TargetKey) WHERE HoldsLock = 1;
            CREATE INDEX IX_ZupRuns_Target ON rpt.ZupRuns (TargetKey, CreatedUtc);
            """,
            """
            CREATE TABLE rpt.ZupRunSteps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupRunSteps PRIMARY KEY, RunId BIGINT NOT NULL, Seq INT NOT NULL, ScriptId INT NOT NULL, Step INT NULL, Part INT NOT NULL, FileName NVARCHAR(260) NOT NULL,
                Sha256 NVARCHAR(64) NOT NULL, Requires NVARCHAR(400) NULL, Expects NVARCHAR(400) NULL, Status NVARCHAR(30) NOT NULL, BeforeRecordJson NVARCHAR(MAX) NULL, AfterRecordJson NVARCHAR(MAX) NULL,
                VerificationJson NVARCHAR(MAX) NULL, BatchesDone INT NOT NULL, BatchesTotal INT NOT NULL, Error NVARCHAR(2000) NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupRunSteps ON rpt.ZupRunSteps (RunId, Seq);
            CREATE INDEX IX_ZupRunSteps_Script ON rpt.ZupRunSteps (ScriptId, Status);
            CREATE TABLE rpt.ZupRunLogs (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupRunLogs PRIMARY KEY, RunId BIGINT NOT NULL, Seq INT NULL, Utc DATETIME2 NOT NULL, Level NVARCHAR(10) NOT NULL, Batch INT NULL, Line INT NULL,
                DurationMs INT NULL, Text NVARCHAR(4000) NOT NULL);
            CREATE INDEX IX_ZupRunLogs ON rpt.ZupRunLogs (RunId, Id);
            """,
        }),
        // The simple flow: a shared script library with immutable revisions, runs bound to exact revisions, and every change that was not applied.
        // New tables (zup-001's tables are left as they were, unused); library files of zup-001 are copied in as revision 1, in their old step order.
        new("zup-002-script-library-revisions", "ZnodeUpgrade: shared script library with revisions, runs with steps bound to revisions, changes not applied", new[]
        {
            """
            CREATE TABLE rpt.ZupLibScripts (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupLibScripts PRIMARY KEY, FileName NVARCHAR(260) NOT NULL, Seq INT NOT NULL, Enabled BIT NOT NULL, FromVersion NVARCHAR(200) NULL, ToVersion NVARCHAR(200) NULL,
                VersionsManual BIT NOT NULL, CurrentRevisionId INT NOT NULL, RevisionCount INT NOT NULL, Notes NVARCHAR(1000) NULL, IsArchived BIT NOT NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE TABLE rpt.ZupLibRevisions (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupLibRevisions PRIMARY KEY, ScriptId INT NOT NULL, RevisionNo INT NOT NULL, Content NVARCHAR(MAX) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, SizeBytes INT NOT NULL,
                DetectedFrom NVARCHAR(200) NULL, DetectedTo NVARCHAR(200) NULL, AnalysisJson NVARCHAR(MAX) NOT NULL, Validation NVARCHAR(20) NOT NULL, Comment NVARCHAR(500) NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_ZupLibRevisions ON rpt.ZupLibRevisions (ScriptId, RevisionNo);
            CREATE INDEX IX_ZupLibRevisions_Sha ON rpt.ZupLibRevisions (Sha256);
            """,
            """
            CREATE TABLE rpt.ZupUpgradeRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupUpgradeRuns PRIMARY KEY, ConnRef NVARCHAR(20) NOT NULL, InstanceName NVARCHAR(200) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL,
                TargetKey NVARCHAR(400) NOT NULL, TargetFingerprint NVARCHAR(600) NOT NULL, StartVersion NVARCHAR(400) NULL, StartDescription NVARCHAR(2000) NULL,
                FinalVersion NVARCHAR(400) NULL, FinalDescription NVARCHAR(2000) NULL, FinalError NVARCHAR(1000) NULL, FinalReadUtc DATETIME2 NULL,
                Status NVARCHAR(30) NOT NULL, HoldsLock BIT NOT NULL, CancelRequested BIT NOT NULL, CancelRequestedBy NVARCHAR(100) NULL, TotalSteps INT NOT NULL, CompletedSteps INT NOT NULL,
                ActiveSeq INT NULL, ActiveFile NVARCHAR(260) NULL, Notification NVARCHAR(2000) NULL, Error NVARCHAR(2000) NULL, HangfireJobId NVARCHAR(50) NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupUpgradeRuns_ActiveTarget ON rpt.ZupUpgradeRuns (TargetKey) WHERE HoldsLock = 1;
            CREATE INDEX IX_ZupUpgradeRuns_Target ON rpt.ZupUpgradeRuns (TargetKey, CreatedUtc);
            """,
            """
            CREATE TABLE rpt.ZupUpgradeSteps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupUpgradeSteps PRIMARY KEY, RunId BIGINT NOT NULL, Seq INT NOT NULL, ScriptId INT NOT NULL, RevisionId INT NOT NULL, RevisionNo INT NOT NULL,
                FileName NVARCHAR(260) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, FromVersion NVARCHAR(200) NULL, ToVersion NVARCHAR(200) NULL, Status NVARCHAR(20) NOT NULL, Note NVARCHAR(1000) NULL,
                ExcludedBatches NVARCHAR(400) NULL, ExclusionReason NVARCHAR(500) NULL, StartBatch INT NOT NULL, BatchesDone INT NOT NULL, BatchesTotal INT NOT NULL, FailedBatch INT NULL,
                TranStartBatch INT NULL, TranOpenAtFailure BIT NOT NULL, FailureKind NVARCHAR(20) NULL, Error NVARCHAR(4000) NULL, ErrorNumber INT NULL, ErrorLine INT NULL,
                VersionAfter NVARCHAR(400) NULL, Attempts INT NOT NULL, DurationMs INT NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupUpgradeSteps ON rpt.ZupUpgradeSteps (RunId, Seq);
            CREATE INDEX IX_ZupUpgradeSteps_Script ON rpt.ZupUpgradeSteps (ScriptId, Status);
            CREATE TABLE rpt.ZupUpgradeLogs (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupUpgradeLogs PRIMARY KEY, RunId BIGINT NOT NULL, Seq INT NULL, Utc DATETIME2 NOT NULL, Level NVARCHAR(10) NOT NULL, Batch INT NULL, Line INT NULL,
                DurationMs INT NULL, Text NVARCHAR(4000) NOT NULL);
            CREATE INDEX IX_ZupUpgradeLogs ON rpt.ZupUpgradeLogs (RunId, Id);
            CREATE TABLE rpt.ZupUpgradeIssues (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupUpgradeIssues PRIMARY KEY, RunId BIGINT NOT NULL, StepId BIGINT NOT NULL, Seq INT NOT NULL, ScriptId INT NOT NULL, RevisionId INT NOT NULL,
                RevisionNo INT NOT NULL, FileName NVARCHAR(260) NOT NULL, Kind NVARCHAR(20) NOT NULL, Batch INT NULL, SqlText NVARCHAR(MAX) NULL, Error NVARCHAR(4000) NULL, ErrorNumber INT NULL,
                Line INT NULL, Reason NVARCHAR(1000) NULL, UserName NVARCHAR(100) NULL, Utc DATETIME2 NOT NULL, Resolution NVARCHAR(20) NOT NULL, ResolvedBy NVARCHAR(100) NULL, ResolvedUtc DATETIME2 NULL);
            CREATE INDEX IX_ZupUpgradeIssues ON rpt.ZupUpgradeIssues (RunId, Id);
            """,
            """
            DECLARE @map TABLE (OldId INT, NewId INT);
            MERGE rpt.ZupLibScripts AS t
            USING (SELECT Id, FileName, ROW_NUMBER() OVER (ORDER BY CASE WHEN Step IS NULL THEN 1 ELSE 0 END, Step, Part, Id) AS rn, UploadedBy, UploadedUtc
                   FROM rpt.ZupScripts WHERE IsArchived = 0) AS s ON 1 = 0
            WHEN NOT MATCHED THEN INSERT (FileName, Seq, Enabled, VersionsManual, CurrentRevisionId, RevisionCount, IsArchived, CreatedBy, CreatedUtc)
                 VALUES (s.FileName, s.rn, 1, 0, 0, 1, 0, s.UploadedBy, s.UploadedUtc)
            OUTPUT s.Id, inserted.Id INTO @map;
            INSERT rpt.ZupLibRevisions (ScriptId, RevisionNo, Content, Sha256, SizeBytes, AnalysisJson, Validation, Comment, CreatedBy, CreatedUtc)
            SELECT m.NewId, 1, o.Content, o.Sha256, o.SizeBytes, '{}', 'Ok', N'Copied from the first library', o.UploadedBy, o.UploadedUtc FROM @map m JOIN rpt.ZupScripts o ON o.Id = m.OldId;
            UPDATE s SET CurrentRevisionId = r.Id FROM rpt.ZupLibScripts s JOIN rpt.ZupLibRevisions r ON r.ScriptId = s.Id AND r.RevisionNo = 1;
            """,
        }),
        // The stored analysis kept a second copy of every batch's text (as large as the scripts themselves) and nothing reads it: keep it small.
        new("zup-003-compact-analysis", "ZnodeUpgrade: drop the copied batch text from stored script analyses", new[]
        {
            "UPDATE rpt.ZupLibRevisions SET AnalysisJson = N'{}' WHERE DATALENGTH(AnalysisJson) > 8000;",
        }),
        new("zup-004-backup-restore", "ZnodeUpgrade: optional database backup and restore from a URL or server path", new[]
        {
            """
            CREATE TABLE rpt.ZupDbOps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupDbOps PRIMARY KEY, Kind NVARCHAR(10) NOT NULL, ConnRef NVARCHAR(20) NOT NULL, InstanceName NVARCHAR(200) NOT NULL,
                DatabaseName NVARCHAR(128) NOT NULL, TargetKey NVARCHAR(400) NOT NULL, Location NVARCHAR(2000) NULL, SecretProtected NVARCHAR(MAX) NULL, ReplaceExisting BIT NOT NULL,
                DetailJson NVARCHAR(MAX) NULL, Status NVARCHAR(20) NOT NULL, [Percent] INT NOT NULL, EstimateMs BIGINT NULL, EstimateBasis NVARCHAR(400) NULL, SizeBytes BIGINT NULL,
                DurationMs BIGINT NULL, Error NVARCHAR(4000) NULL, HangfireJobId NVARCHAR(50) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL,
                StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupDbOps_Active ON rpt.ZupDbOps (TargetKey) WHERE Status IN ('Queued', 'Running');
            CREATE INDEX IX_ZupDbOps_Created ON rpt.ZupDbOps (CreatedUtc);
            """,
        }),
        new("zup-005-projects-azure-readiness", "ZnodeUpgrade: client projects with stages, saved plan and post-migration scripts; Azure SQL readiness scans", new[]
        {
            """
            CREATE TABLE rpt.ZupProjects (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupProjects PRIMARY KEY, ClientName NVARCHAR(100) NOT NULL, Description NVARCHAR(1000) NULL, PlanJson NVARCHAR(MAX) NULL,
                PlanSavedBy NVARCHAR(100) NULL, PlanSavedUtc DATETIME2 NULL, IsArchived BIT NOT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL,
                ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupProjects_Client ON rpt.ZupProjects (ClientName) WHERE IsArchived = 0;
            CREATE TABLE rpt.ZupProjectEnvs (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupProjectEnvs PRIMARY KEY, ProjectId INT NOT NULL, Stage NVARCHAR(40) NOT NULL, Seq INT NOT NULL, ConnRef NVARCHAR(20) NOT NULL,
                InstanceName NVARCHAR(200) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL, CreatedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_ZupProjectEnvs ON rpt.ZupProjectEnvs (ProjectId, Stage);
            CREATE TABLE rpt.ZupCompatScans (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupCompatScans PRIMARY KEY, ProjectId INT NULL, Stage NVARCHAR(40) NULL, ConnRef NVARCHAR(20) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL,
                FindingsJson NVARCHAR(MAX) NOT NULL, Blockers INT NOT NULL, Warnings INT NOT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            CREATE INDEX IX_ZupCompatScans ON rpt.ZupCompatScans (ProjectId, CreatedUtc);
            """,
            "ALTER TABLE rpt.ZupLibScripts ADD ProjectId INT NULL;",
            "ALTER TABLE rpt.ZupUpgradeRuns ADD ProjectId INT NULL, Stage NVARCHAR(40) NULL;",
        }),
        new("zup-006-atomic-steps", "ZnodeUpgrade: each script runs as one transaction (rolled back on failure); per-step opt-out", new[]
        {
            "ALTER TABLE rpt.ZupUpgradeSteps ADD Atomic BIT NOT NULL CONSTRAINT DF_ZupUpgradeSteps_Atomic DEFAULT 0, NoTransaction BIT NOT NULL CONSTRAINT DF_ZupUpgradeSteps_NoTran DEFAULT 0;",
        }),
        new("zup-007-execution-time", "ZnodeUpgrade: execution time of a run (every attempt) and of each script", new[]
        {
            "ALTER TABLE rpt.ZupUpgradeRuns ADD FirstStartedUtc DATETIME2 NULL, ExecMs BIGINT NOT NULL CONSTRAINT DF_ZupUpgradeRuns_ExecMs DEFAULT 0;",
            "ALTER TABLE rpt.ZupUpgradeSteps ADD TotalMs BIGINT NOT NULL CONSTRAINT DF_ZupUpgradeSteps_TotalMs DEFAULT 0;",
            // earlier runs: the best that was recorded (last attempt of each script)
            "UPDATE rpt.ZupUpgradeSteps SET TotalMs = ISNULL(DurationMs, 0);",
            "UPDATE r SET FirstStartedUtc = r.StartedUtc, ExecMs = ISNULL((SELECT SUM(s.TotalMs) FROM rpt.ZupUpgradeSteps s WHERE s.RunId = r.Id), 0) FROM rpt.ZupUpgradeRuns r;",
        }),
        new("mig-001-retry-from-failed-point", "DB Migration: attempt lease and heartbeat, progress time, batch-level checkpoint detail, attempt history", new[]
        {
            "ALTER TABLE rpt.MigrationRuns ADD LeaseId UNIQUEIDENTIFIER NULL, HeartbeatUtc DATETIME2 NULL, ProgressUtc DATETIME2 NULL, Attempt INT NOT NULL CONSTRAINT DF_MigrationRuns_Attempt DEFAULT 0, PendingKind NVARCHAR(20) NULL, PendingBy NVARCHAR(100) NULL, CancelRequestedUtc DATETIME2 NULL;",
            "ALTER TABLE rpt.MigrationRunTables ADD InFlightBatch INT NULL, InFlightToJson NVARCHAR(2000) NULL, FailedBatch INT NULL, ErrorKind NVARCHAR(20) NULL, LastProgressUtc DATETIME2 NULL, JobHash NVARCHAR(64) NULL;",
            """
            CREATE TABLE rpt.MigrationRunAttempts (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_MigrationRunAttempts PRIMARY KEY, RunId UNIQUEIDENTIFIER NOT NULL, AttemptNo INT NOT NULL, Kind NVARCHAR(20) NOT NULL,
                LeaseId UNIQUEIDENTIFIER NOT NULL, StartedBy NVARCHAR(100) NULL, StartedUtc DATETIME2 NOT NULL, EndedUtc DATETIME2 NULL, Outcome NVARCHAR(20) NOT NULL,
                FailedTable NVARCHAR(260) NULL, FailedBatch INT NULL, ErrorKind NVARCHAR(20) NULL, Error NVARCHAR(2000) NULL, [Checkpoint] NVARCHAR(1000) NULL);
            CREATE INDEX IX_MigrationRunAttempts_Run ON rpt.MigrationRunAttempts (RunId, AttemptNo);
            """,
        }),
        new("pm-001-post-migration", "Post 10x Migration: named menus with their scripts, runs against a target (and optional source) database", new[]
        {
            """
            CREATE TABLE rpt.PmMenus (
                Id INT IDENTITY(1,1) CONSTRAINT PK_PmMenus PRIMARY KEY, Name NVARCHAR(60) NOT NULL, Icon NVARCHAR(8) NOT NULL, Description NVARCHAR(500) NULL, Seq INT NOT NULL,
                TargetRef NVARCHAR(20) NULL, TargetDb NVARCHAR(128) NULL, SourceRef NVARCHAR(20) NULL, SourceDb NVARCHAR(128) NULL, IsArchived BIT NOT NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_PmMenus_Name ON rpt.PmMenus (Name) WHERE IsArchived = 0;
            CREATE TABLE rpt.PmScripts (
                Id INT IDENTITY(1,1) CONSTRAINT PK_PmScripts PRIMARY KEY, MenuId INT NOT NULL, FileName NVARCHAR(255) NOT NULL, Seq INT NOT NULL, RunsOn NVARCHAR(10) NOT NULL,
                Enabled BIT NOT NULL, Content NVARCHAR(MAX) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, SizeBytes INT NOT NULL, Revision INT NOT NULL, Batches INT NOT NULL,
                Validation NVARCHAR(10) NOT NULL, ProblemsJson NVARCHAR(MAX) NULL, Notes NVARCHAR(1000) NULL, UploadedBy NVARCHAR(100) NULL, UploadedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_PmScripts_Name ON rpt.PmScripts (MenuId, FileName);
            CREATE TABLE rpt.PmRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_PmRuns PRIMARY KEY, MenuId INT NOT NULL, MenuName NVARCHAR(60) NOT NULL, TargetRef NVARCHAR(20) NOT NULL,
                TargetInstance NVARCHAR(200) NOT NULL, TargetDb NVARCHAR(128) NOT NULL, TargetKey NVARCHAR(400) NOT NULL, TargetFingerprint NVARCHAR(500) NOT NULL,
                SourceRef NVARCHAR(20) NULL, SourceInstance NVARCHAR(200) NULL, SourceDb NVARCHAR(128) NULL, SourceFingerprint NVARCHAR(500) NULL, Status NVARCHAR(20) NOT NULL,
                StopRequested BIT NOT NULL, Error NVARCHAR(2000) NULL, HangfireJobId NVARCHAR(50) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL,
                StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL, ExecMs BIGINT NOT NULL);
            CREATE UNIQUE INDEX UX_PmRuns_ActiveTarget ON rpt.PmRuns (TargetKey) WHERE Status IN ('Queued', 'Running');
            CREATE INDEX IX_PmRuns_Menu ON rpt.PmRuns (MenuId, CreatedUtc);
            CREATE TABLE rpt.PmRunSteps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_PmRunSteps PRIMARY KEY, RunId BIGINT NOT NULL, ScriptId INT NOT NULL, Seq INT NOT NULL, FileName NVARCHAR(255) NOT NULL,
                Revision INT NOT NULL, RunsOn NVARCHAR(10) NOT NULL, Content NVARCHAR(MAX) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, Status NVARCHAR(20) NOT NULL, Atomic BIT NOT NULL,
                BatchesTotal INT NOT NULL, BatchesDone INT NOT NULL, StartBatch INT NOT NULL, RowsAffected BIGINT NOT NULL, Attempts INT NOT NULL, FailureKind NVARCHAR(20) NULL,
                Error NVARCHAR(2000) NULL, ErrorBatch INT NULL, ErrorLine INT NULL, SkipReason NVARCHAR(500) NULL, SkippedBy NVARCHAR(100) NULL, StartedUtc DATETIME2 NULL,
                FinishedUtc DATETIME2 NULL, TotalMs BIGINT NOT NULL);
            CREATE INDEX IX_PmRunSteps_Run ON rpt.PmRunSteps (RunId, Seq);
            CREATE TABLE rpt.PmRunLogs (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_PmRunLogs PRIMARY KEY, RunId BIGINT NOT NULL, StepId BIGINT NULL, Utc DATETIME2 NOT NULL, Level NVARCHAR(10) NOT NULL,
                Message NVARCHAR(2000) NOT NULL);
            CREATE INDEX IX_PmRunLogs_Run ON rpt.PmRunLogs (RunId, Id);
            """,
        }),
        new("sj-001-script-jobs", "Scheduled script jobs: sequential T-SQL steps on added instances (SQL Server, Managed Instance, Azure SQL Database), cron or on demand", new[]
        {
            """
            CREATE TABLE rpt.SjJobs (
                Id INT IDENTITY(1,1) CONSTRAINT PK_SjJobs PRIMARY KEY, Name NVARCHAR(100) NOT NULL, Description NVARCHAR(500) NULL, Enabled BIT NOT NULL,
                Cron NVARCHAR(100) NULL, TimeZoneId NVARCHAR(100) NOT NULL, NotifyOn NVARCHAR(10) NOT NULL, NotifyEmails NVARCHAR(1000) NULL,
                ApprovedHash NVARCHAR(64) NULL, ApprovedBy NVARCHAR(100) NULL, ApprovedUtc DATETIME2 NULL, IsArchived BIT NOT NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_SjJobs_Name ON rpt.SjJobs (Name) WHERE IsArchived = 0;
            CREATE TABLE rpt.SjSteps (
                Id INT IDENTITY(1,1) CONSTRAINT PK_SjSteps PRIMARY KEY, JobId INT NOT NULL, Seq INT NOT NULL, Name NVARCHAR(100) NOT NULL,
                TargetRef NVARCHAR(20) NOT NULL, TargetInstance NVARCHAR(200) NOT NULL, TargetDb NVARCHAR(128) NOT NULL, Platform NVARCHAR(30) NULL,
                Script NVARCHAR(MAX) NOT NULL, OnFailure NVARCHAR(10) NOT NULL, RetryCount INT NOT NULL, RetryDelaySeconds INT NOT NULL, TimeoutSeconds INT NOT NULL, Enabled BIT NOT NULL);
            CREATE INDEX IX_SjSteps_Job ON rpt.SjSteps (JobId, Seq);
            CREATE TABLE rpt.SjRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_SjRuns PRIMARY KEY, JobId INT NOT NULL, JobName NVARCHAR(100) NOT NULL, [Trigger] NVARCHAR(20) NOT NULL,
                Status NVARCHAR(30) NOT NULL, JobHash NVARCHAR(64) NOT NULL, StopRequested BIT NOT NULL, Error NVARCHAR(2000) NULL, HangfireJobId NVARCHAR(50) NULL,
                RetryOfRunId BIGINT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL,
                HeartbeatUtc DATETIME2 NULL, ExecMs BIGINT NOT NULL);
            CREATE UNIQUE INDEX UX_SjRuns_Active ON rpt.SjRuns (JobId) WHERE Status IN ('Queued', 'Running');
            CREATE INDEX IX_SjRuns_Job ON rpt.SjRuns (JobId, Id);
            CREATE INDEX IX_SjRuns_Created ON rpt.SjRuns (CreatedUtc);
            CREATE TABLE rpt.SjRunSteps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_SjRunSteps PRIMARY KEY, RunId BIGINT NOT NULL, StepId INT NOT NULL, Seq INT NOT NULL, Name NVARCHAR(100) NOT NULL,
                TargetRef NVARCHAR(20) NOT NULL, TargetInstance NVARCHAR(200) NOT NULL, TargetDb NVARCHAR(128) NOT NULL, Server NVARCHAR(256) NULL, Platform NVARCHAR(30) NULL,
                Script NVARCHAR(MAX) NOT NULL, OnFailure NVARCHAR(10) NOT NULL, RetryCount INT NOT NULL, RetryDelaySeconds INT NOT NULL, TimeoutSeconds INT NOT NULL,
                Status NVARCHAR(20) NOT NULL, Atomic BIT NOT NULL, Attempts INT NOT NULL, BatchesTotal INT NOT NULL, BatchesDone INT NOT NULL, RowsAffected BIGINT NOT NULL,
                Error NVARCHAR(2000) NULL, ErrorBatch INT NULL, ErrorLine INT NULL, Note NVARCHAR(500) NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, DurationMs BIGINT NOT NULL);
            CREATE INDEX IX_SjRunSteps_Run ON rpt.SjRunSteps (RunId, Seq);
            CREATE TABLE rpt.SjRunLogs (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_SjRunLogs PRIMARY KEY, RunId BIGINT NOT NULL, StepId BIGINT NULL, Utc DATETIME2 NOT NULL, Level NVARCHAR(10) NOT NULL,
                Message NVARCHAR(2000) NOT NULL);
            CREATE INDEX IX_SjRunLogs_Run ON rpt.SjRunLogs (RunId, Id);
            """,
        }),
        new("sj-002-step-transaction", "Scheduled script jobs: per-step choice to run without a wrapping transaction (linked servers to Azure SQL Database cannot join a distributed transaction)", new[]
        {
            "ALTER TABLE rpt.SjSteps ADD UseTransaction BIT NOT NULL CONSTRAINT DF_SjSteps_UseTransaction DEFAULT 1;",
            "ALTER TABLE rpt.SjRunSteps ADD UseTransaction BIT NOT NULL CONSTRAINT DF_SjRunSteps_UseTransaction DEFAULT 1;",
        }),
        new("azs-001-storage-command-center", "Azure Storage Command Center: storage accounts, backup classification, retention policies, storage jobs, runs, grace marks and audit", new[]
        {
            """
            CREATE TABLE rpt.AzsAccounts (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AzsAccounts PRIMARY KEY,
                Name NVARCHAR(100) NOT NULL, AuthKind NVARCHAR(30) NOT NULL, AccountName NVARCHAR(100) NULL, Endpoint NVARCHAR(400) NULL,
                TenantId NVARCHAR(100) NULL, ClientId NVARCHAR(100) NULL, SecretProtected NVARCHAR(MAX) NULL, SecretHint NVARCHAR(20) NULL, SecretUpdatedUtc DATETIME2 NULL,
                Enabled BIT NOT NULL, Subscription NVARCHAR(200) NULL, ResourceGroup NVARCHAR(200) NULL, Region NVARCHAR(100) NULL, Environment NVARCHAR(50) NULL,
                AllowedRoles NVARCHAR(500) NULL, SkuName NVARCHAR(50) NULL, AccountKind NVARCHAR(50) NULL, HierarchicalNamespace BIT NULL,
                SoftDeleteEnabled BIT NULL, SoftDeleteDays INT NULL, LastCheckUtc DATETIME2 NULL, LastOkUtc DATETIME2 NULL, LastError NVARCHAR(1000) NULL,
                CreatedBy NVARCHAR(256) NULL, CreatedUtc DATETIME2 NOT NULL, ModifiedBy NVARCHAR(256) NULL, ModifiedUtc DATETIME2 NULL);
            """,
            "CREATE UNIQUE INDEX UX_AzsAccounts_Name ON rpt.AzsAccounts(Name);",
            """
            CREATE TABLE rpt.AzsClassRules (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AzsClassRules PRIMARY KEY, Seq INT NOT NULL, Name NVARCHAR(100) NOT NULL, Enabled BIT NOT NULL,
                AccountId INT NULL, ContainerPattern NVARCHAR(200) NULL, PathPattern NVARCHAR(400) NULL, Extensions NVARCHAR(200) NULL, Category NVARCHAR(30) NOT NULL,
                ModifiedBy NVARCHAR(256) NULL, ModifiedUtc DATETIME2 NOT NULL);
            """,
            """
            CREATE TABLE rpt.AzsPolicies (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AzsPolicies PRIMARY KEY, Name NVARCHAR(100) NOT NULL, Enabled BIT NOT NULL, Priority INT NOT NULL,
                AccountId INT NULL, ContainerPattern NVARCHAR(200) NULL, PathPattern NVARCHAR(400) NULL, Extensions NVARCHAR(200) NULL, Categories NVARCHAR(200) NULL,
                Protect BIT NOT NULL, KeepDays INT NOT NULL, KeepWeeks INT NOT NULL, KeepMonths INT NOT NULL, KeepYears INT NOT NULL, KeepLatest INT NOT NULL,
                ModifiedBy NVARCHAR(256) NULL, ModifiedUtc DATETIME2 NOT NULL);
            """,
            """
            CREATE TABLE rpt.AzsJobs (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AzsJobs PRIMARY KEY, Name NVARCHAR(200) NOT NULL, Description NVARCHAR(1000) NULL, Kind NVARCHAR(20) NOT NULL,
                AccountId INT NOT NULL, Container NVARCHAR(100) NULL, Prefix NVARCHAR(500) NULL, CriteriaJson NVARCHAR(MAX) NULL, Mode NVARCHAR(10) NOT NULL,
                MaxDeletes INT NOT NULL, GraceHours INT NOT NULL, Enabled BIT NOT NULL, Cron NVARCHAR(100) NULL, TimeZoneId NVARCHAR(100) NOT NULL,
                NotifyOn NVARCHAR(10) NOT NULL, NotifyEmails NVARCHAR(1000) NULL, ApprovedHash NVARCHAR(64) NULL, ApprovedBy NVARCHAR(256) NULL, ApprovedUtc DATETIME2 NULL,
                IsArchived BIT NOT NULL, CreatedBy NVARCHAR(256) NULL, CreatedUtc DATETIME2 NOT NULL, ModifiedBy NVARCHAR(256) NULL, ModifiedUtc DATETIME2 NULL);
            """,
            """
            CREATE TABLE rpt.AzsRuns (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AzsRuns PRIMARY KEY, JobId INT NULL, Kind NVARCHAR(20) NOT NULL, Mode NVARCHAR(10) NOT NULL,
                AccountId INT NOT NULL, AccountName NVARCHAR(100) NULL, Container NVARCHAR(100) NULL, Prefix NVARCHAR(500) NULL, CriteriaJson NVARCHAR(MAX) NULL,
                SourceRunId BIGINT NULL, Status NVARCHAR(30) NOT NULL, [Trigger] NVARCHAR(20) NOT NULL, LockKey NVARCHAR(200) NULL, Active BIT NOT NULL, StopRequested BIT NOT NULL,
                Scanned BIGINT NOT NULL, Matched BIGINT NOT NULL, Eligible BIGINT NOT NULL, Protected BIGINT NOT NULL, Deleted BIGINT NOT NULL, Skipped BIGINT NOT NULL,
                FailedCount BIGINT NOT NULL, BytesScanned BIGINT NOT NULL, BytesEligible BIGINT NOT NULL, BytesReclaimed BIGINT NOT NULL, Truncated BIT NOT NULL,
                SummaryJson NVARCHAR(MAX) NULL, Error NVARCHAR(2000) NULL, HangfireJobId NVARCHAR(100) NULL, CreatedBy NVARCHAR(256) NULL, CreatedUtc DATETIME2 NOT NULL,
                StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL);
            """,
            "CREATE UNIQUE INDEX UX_AzsRuns_Lock ON rpt.AzsRuns(LockKey) WHERE Active = 1 AND LockKey IS NOT NULL;",
            "CREATE INDEX IX_AzsRuns_Job ON rpt.AzsRuns(JobId, Id DESC);",
            "CREATE INDEX IX_AzsRuns_Account ON rpt.AzsRuns(AccountId, Kind, Id DESC);",
            """
            CREATE TABLE rpt.AzsRunItems (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AzsRunItems PRIMARY KEY, RunId BIGINT NOT NULL, Container NVARCHAR(100) NOT NULL, BlobName NVARCHAR(1024) NOT NULL,
                Size BIGINT NOT NULL, LastModifiedUtc DATETIME2 NULL, ETag NVARCHAR(100) NULL, Category NVARCHAR(30) NULL, SetKey NVARCHAR(400) NULL,
                Decision NVARCHAR(20) NOT NULL, Reason NVARCHAR(500) NULL, Result NVARCHAR(20) NULL, ResultNote NVARCHAR(500) NULL);
            """,
            "CREATE INDEX IX_AzsRunItems_Run ON rpt.AzsRunItems(RunId, Decision);",
            """
            CREATE TABLE rpt.AzsMarks (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AzsMarks PRIMARY KEY, JobId INT NOT NULL, Container NVARCHAR(100) NOT NULL, BlobName NVARCHAR(1024) NOT NULL,
                ETag NVARCHAR(100) NULL, FirstSeenUtc DATETIME2 NOT NULL);
            """,
            "CREATE INDEX IX_AzsMarks_Job ON rpt.AzsMarks(JobId);",
            """
            CREATE TABLE rpt.AzsAudit (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AzsAudit PRIMARY KEY, WhenUtc DATETIME2 NOT NULL, UserName NVARCHAR(256) NULL, Role NVARCHAR(100) NULL,
                AccountId INT NULL, AccountName NVARCHAR(100) NULL, Container NVARCHAR(100) NULL, BlobName NVARCHAR(1024) NULL, Operation NVARCHAR(40) NOT NULL,
                JobId INT NULL, RunId BIGINT NULL, Success BIT NOT NULL, Detail NVARCHAR(2000) NULL, Error NVARCHAR(1000) NULL);
            """,
            "CREATE INDEX IX_AzsAudit_When ON rpt.AzsAudit(WhenUtc DESC);",
        }),
        new("azs-002-bulk-cleanup", "Azure Storage bulk cleanup: dry runs of many containers grouped by a batch id", new[]
        {
            "ALTER TABLE rpt.AzsRuns ADD BatchId NVARCHAR(40) NULL;",
            "CREATE INDEX IX_AzsRuns_Batch ON rpt.AzsRuns(BatchId) WHERE BatchId IS NOT NULL;",
        }),
        new("traf-001-database-traffic", "Database traffic: per-client request/response buckets of every monitored server, named networks, server locations and the IP-to-country table", new[]
        {
            """
            CREATE TABLE rpt.TrafficBuckets (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_TrafficBuckets PRIMARY KEY,
                TargetId INT NOT NULL,
                BucketUtc DATETIME2(0) NOT NULL,
                ClientAddr NVARCHAR(64) NOT NULL,
                HostName NVARCHAR(128) NOT NULL,
                ProgramName NVARCHAR(128) NOT NULL,
                LoginName NVARCHAR(128) NOT NULL,
                DatabaseName NVARCHAR(128) NOT NULL,
                PacketsIn BIGINT NOT NULL, PacketsOut BIGINT NOT NULL, BytesIn BIGINT NOT NULL, BytesOut BIGINT NOT NULL,
                CpuMs BIGINT NOT NULL, LogicalReads BIGINT NOT NULL, Writes BIGINT NOT NULL,
                Connects INT NOT NULL, Sessions INT NOT NULL, Active INT NOT NULL, Samples INT NOT NULL);
            """,
            "CREATE INDEX IX_TrafficBuckets_Time ON rpt.TrafficBuckets(BucketUtc, TargetId) INCLUDE (ClientAddr, HostName, ProgramName, LoginName, DatabaseName, PacketsIn, PacketsOut, BytesIn, BytesOut, CpuMs, LogicalReads, Writes, Connects, Sessions, Active);",
            """
            CREATE TABLE rpt.TrafficNetworks (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_TrafficNetworks PRIMARY KEY,
                Cidr NVARCHAR(50) NOT NULL,
                Label NVARCHAR(100) NOT NULL,
                Kind NVARCHAR(20) NOT NULL,
                CountryIso2 CHAR(2) NULL, City NVARCHAR(100) NULL, Lat FLOAT NULL, Lon FLOAT NULL,
                UpdatedBy NVARCHAR(100) NULL, UpdatedUtc DATETIME2 NOT NULL);
            """,
            "CREATE UNIQUE INDEX UX_TrafficNetworks_Cidr ON rpt.TrafficNetworks(Cidr);",
            """
            CREATE TABLE rpt.TrafficSites (
                TargetId INT NOT NULL CONSTRAINT PK_TrafficSites PRIMARY KEY,
                Label NVARCHAR(100) NOT NULL,
                AzureRegion NVARCHAR(50) NULL, CountryIso2 CHAR(2) NULL, Lat FLOAT NOT NULL, Lon FLOAT NOT NULL,
                UpdatedBy NVARCHAR(100) NULL, UpdatedUtc DATETIME2 NOT NULL);
            """,
            """
            CREATE TABLE rpt.TrafficGeoDb (
                Id INT NOT NULL CONSTRAINT PK_TrafficGeoDb PRIMARY KEY,
                FileName NVARCHAR(260) NOT NULL, Source NVARCHAR(400) NOT NULL, Ranges INT NOT NULL,
                Content VARBINARY(MAX) NOT NULL,
                UpdatedBy NVARCHAR(100) NULL, UpdatedUtc DATETIME2 NOT NULL);
            """,
        }),
        new("traf-002-login-failures", "Database traffic security: failed sign-ins per server, address and 5-minute bucket (error log or connectivity ring buffer)", new[]
        {
            """
            CREATE TABLE rpt.TrafficLoginFailures (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_TrafficLoginFailures PRIMARY KEY,
                TargetId INT NOT NULL,
                BucketUtc DATETIME2(0) NOT NULL,
                ClientAddr NVARCHAR(64) NOT NULL,
                LoginName NVARCHAR(128) NOT NULL,
                Reason NVARCHAR(200) NOT NULL,
                Source NVARCHAR(20) NOT NULL,
                Failures INT NOT NULL,
                FirstUtc DATETIME2(0) NOT NULL,
                LastUtc DATETIME2(0) NOT NULL);
            """,
            "CREATE INDEX IX_TrafficLoginFailures_Time ON rpt.TrafficLoginFailures(BucketUtc, TargetId) INCLUDE (ClientAddr, LoginName, Reason, Failures, FirstUtc, LastUtc);",
        }),
        new("traf-003-hourly-rollup", "Database traffic speed: hourly sums of the 5-minute buckets (read by the 24 h, 7 d and 30 d views) and the hours they cover", new[]
        {
            """
            CREATE TABLE rpt.TrafficHourly (
                TargetId INT NOT NULL,
                HourUtc DATETIME2(0) NOT NULL,
                ClientAddr NVARCHAR(64) NOT NULL,
                HostName NVARCHAR(128) NOT NULL,
                ProgramName NVARCHAR(128) NOT NULL,
                LoginName NVARCHAR(128) NOT NULL,
                DatabaseName NVARCHAR(128) NOT NULL,
                PacketsIn BIGINT NOT NULL, PacketsOut BIGINT NOT NULL, BytesIn BIGINT NOT NULL, BytesOut BIGINT NOT NULL,
                CpuMs BIGINT NOT NULL, LogicalReads BIGINT NOT NULL, Writes BIGINT NOT NULL,
                Connects BIGINT NOT NULL, Sessions INT NOT NULL, Active INT NOT NULL);
            """,
            "CREATE CLUSTERED INDEX CX_TrafficHourly ON rpt.TrafficHourly(HourUtc, TargetId);",
            "CREATE TABLE rpt.TrafficRollup (Id INT NOT NULL CONSTRAINT PK_TrafficRollup PRIMARY KEY, FromUtc DATETIME2(0) NOT NULL, ToUtc DATETIME2(0) NOT NULL, UpdatedUtc DATETIME2(0) NOT NULL);",
        }),
        // "Latest value of a metric" (blocking, open transactions, backup horizon) has no Scope filter: IX_DbaMetricSample puts Scope before the time,
        // so SQL Server read and sorted every sample of the metric, and on a busy application database that ran past 30 seconds.
        new("dba-006-metric-latest", "DBA Intelligence speed: index for the newest sample of a metric on a server", new[]
        {
            "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DbaMetricSample_Latest' AND object_id = OBJECT_ID('rpt.DbaMetricSample')) CREATE INDEX IX_DbaMetricSample_Latest ON rpt.DbaMetricSample (TargetId, Metric, CollectedUtc DESC) INCLUDE (Scope, Value, Value2);",
        }),
        new("guard-001-guardrails", "Guardrails: lock switch, production labels, saved connections locked by default, every server locked (the administrator ticks Allow changes again), tamper-evident audit trails", GuardStatements()),
        new("web-001-web-traffic", "Website traffic: production webstore addresses, hit sources (Cloudflare, logs, tracking script, Google Analytics), visitor and page buckets, suspicious requests", new[]
        {
            """
            CREATE TABLE rpt.WebSites (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WebSites PRIMARY KEY,
                Domain NVARCHAR(253) NOT NULL,
                Client NVARCHAR(128) NOT NULL,
                TargetId INT NULL,
                DatabaseName NVARCHAR(128) NULL,
                IsActive BIT NOT NULL,
                Manual BIT NOT NULL,
                FirstSeenUtc DATETIME2(0) NOT NULL,
                LastSeenUtc DATETIME2(0) NOT NULL,
                BeaconKey NVARCHAR(32) NOT NULL,
                Lat FLOAT NULL, Lon FLOAT NULL, PlaceLabel NVARCHAR(100) NULL);
            """,
            "CREATE UNIQUE INDEX UX_WebSites_Domain ON rpt.WebSites(Domain);",
            "CREATE UNIQUE INDEX UX_WebSites_BeaconKey ON rpt.WebSites(BeaconKey);",
            """
            CREATE TABLE rpt.WebSources (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WebSources PRIMARY KEY,
                Kind NVARCHAR(10) NOT NULL,
                Name NVARCHAR(100) NOT NULL,
                Enabled BIT NOT NULL,
                ConfigJson NVARCHAR(4000) NULL,
                SecretProtected NVARCHAR(MAX) NULL,
                SecretHint NVARCHAR(10) NULL,
                CreatedUtc DATETIME2(0) NOT NULL,
                CreatedBy NVARCHAR(100) NULL,
                LastPollUtc DATETIME2(0) NULL,
                LastOkUtc DATETIME2(0) NULL,
                LastError NVARCHAR(1000) NULL,
                WatermarkUtc DATETIME2(0) NULL,
                Ingested BIGINT NOT NULL);
            """,
            """
            CREATE TABLE rpt.WebHits (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WebHits PRIMARY KEY NONCLUSTERED,
                BucketUtc DATETIME2(0) NOT NULL,
                SiteId INT NOT NULL,
                Source NVARCHAR(10) NOT NULL,
                Ip NVARCHAR(64) NOT NULL,
                PlaceKey NVARCHAR(200) NOT NULL,
                PlaceLabel NVARCHAR(200) NOT NULL,
                Country NVARCHAR(2) NOT NULL,
                City NVARCHAR(100) NOT NULL,
                Lat FLOAT NULL, Lon FLOAT NULL,
                Agent NVARCHAR(60) NOT NULL,
                IsBot BIT NOT NULL,
                Requests BIGINT NOT NULL, Visitors BIGINT NOT NULL, Bytes BIGINT NOT NULL,
                Errors4xx BIGINT NOT NULL, Errors5xx BIGINT NOT NULL, Blocked BIGINT NOT NULL,
                Posts BIGINT NOT NULL, Logins BIGINT NOT NULL, Checkouts BIGINT NOT NULL, Attacks BIGINT NOT NULL);
            """,
            "CREATE CLUSTERED INDEX CX_WebHits ON rpt.WebHits(BucketUtc, SiteId);",
            """
            CREATE TABLE rpt.WebVisits (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WebVisits PRIMARY KEY NONCLUSTERED,
                HourUtc DATETIME2(0) NOT NULL,
                SiteId INT NOT NULL,
                Source NVARCHAR(10) NOT NULL,
                Ip NVARCHAR(64) NOT NULL,
                Path NVARCHAR(400) NOT NULL,
                Requests BIGINT NOT NULL, Errors BIGINT NOT NULL, Bytes BIGINT NOT NULL, Attacks BIGINT NOT NULL);
            """,
            "CREATE CLUSTERED INDEX CX_WebVisits ON rpt.WebVisits(HourUtc, SiteId);",
            "CREATE INDEX IX_WebVisits_Ip ON rpt.WebVisits(Ip, HourUtc) INCLUDE (SiteId, Source, Path, Requests, Errors, Bytes, Attacks);",
            """
            CREATE TABLE rpt.WebEvents (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WebEvents PRIMARY KEY NONCLUSTERED,
                Utc DATETIME2(0) NOT NULL,
                LastUtc DATETIME2(0) NOT NULL,
                SiteId INT NULL,
                Source NVARCHAR(10) NOT NULL,
                Ip NVARCHAR(64) NOT NULL,
                Country NVARCHAR(2) NOT NULL,
                Kind NVARCHAR(20) NOT NULL,
                Severity INT NOT NULL,
                Method NVARCHAR(10) NOT NULL,
                Host NVARCHAR(253) NOT NULL,
                Path NVARCHAR(400) NOT NULL,
                Query NVARCHAR(400) NOT NULL,
                Status INT NOT NULL,
                Agent NVARCHAR(300) NOT NULL,
                Detail NVARCHAR(300) NOT NULL,
                Count INT NOT NULL);
            """,
            "CREATE CLUSTERED INDEX CX_WebEvents ON rpt.WebEvents(Utc);",
            """
            CREATE TABLE rpt.WebLogCursors (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WebLogCursors PRIMARY KEY,
                SourceId INT NOT NULL,
                Name NVARCHAR(800) NOT NULL,
                Offset BIGINT NOT NULL,
                ETag NVARCHAR(100) NULL,
                Fields NVARCHAR(2000) NULL,
                UpdatedUtc DATETIME2(0) NOT NULL);
            """,
            "CREATE INDEX IX_WebLogCursors_Source ON rpt.WebLogCursors(SourceId, UpdatedUtc);",
        }),

        new("ops-001-maintenance-investigations", "Maintenance scans (backups, fragmentation, missing indexes, statistics) and background security investigations of many databases", new[]
        {
            """
            CREATE TABLE rpt.MaintenanceScans (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MaintenanceScans PRIMARY KEY,
                Status NVARCHAR(30) NOT NULL,
                CreatedBy NVARCHAR(256) NULL,
                CreatedUtc DATETIME2(0) NOT NULL,
                StartedUtc DATETIME2(0) NULL,
                FinishedUtc DATETIME2(0) NULL,
                Scope NVARCHAR(2000) NULL,
                Done INT NOT NULL CONSTRAINT DF_MaintenanceScans_Done DEFAULT 0,
                Total INT NOT NULL CONSTRAINT DF_MaintenanceScans_Total DEFAULT 0,
                ResultJson NVARCHAR(MAX) NULL,
                Error NVARCHAR(2000) NULL);
            """,
            "CREATE INDEX IX_MaintenanceScans_Created ON rpt.MaintenanceScans(CreatedUtc DESC);",
            """
            CREATE TABLE rpt.InvestigationRuns (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InvestigationRuns PRIMARY KEY,
                Status NVARCHAR(30) NOT NULL,
                CreatedBy NVARCHAR(256) NULL,
                CreatedUtc DATETIME2(0) NOT NULL,
                StartedUtc DATETIME2(0) NULL,
                FinishedUtc DATETIME2(0) NULL,
                TargetsJson NVARCHAR(MAX) NOT NULL,
                FromTime DATETIME2(0) NOT NULL,
                ToTime DATETIME2(0) NOT NULL,
                KeywordsJson NVARCHAR(2000) NULL,
                ScanData BIT NOT NULL,
                DataAudit BIT NOT NULL CONSTRAINT DF_InvestigationRuns_DataAudit DEFAULT 0,
                EmailTo NVARCHAR(1000) NULL,
                EmailStatus NVARCHAR(400) NULL,
                Done INT NOT NULL CONSTRAINT DF_InvestigationRuns_Done DEFAULT 0,
                Total INT NOT NULL CONSTRAINT DF_InvestigationRuns_Total DEFAULT 0,
                Summary NVARCHAR(MAX) NULL,
                ReportProtected NVARCHAR(MAX) NULL,
                Error NVARCHAR(2000) NULL);
            """,
            "CREATE INDEX IX_InvestigationRuns_Created ON rpt.InvestigationRuns(CreatedUtc DESC);",
        }),
        new("net-001-network-zones", "Network zone of each monitored server (EST / CST VPN, Azure): set by hand or detected from the server's time zone", new[]
        {
            "IF COL_LENGTH('rpt.TargetDatabases', 'NetworkZone') IS NULL ALTER TABLE rpt.TargetDatabases ADD NetworkZone NVARCHAR(40) NULL;",
            "IF COL_LENGTH('rpt.TargetDatabases', 'NetworkZoneAuto') IS NULL ALTER TABLE rpt.TargetDatabases ADD NetworkZoneAuto BIT NOT NULL CONSTRAINT DF_TargetDatabases_NetworkZoneAuto DEFAULT 1;",
            "IF COL_LENGTH('rpt.TargetDatabases', 'ServerTimeZone') IS NULL ALTER TABLE rpt.TargetDatabases ADD ServerTimeZone NVARCHAR(100) NULL;",
        }),
        new("traf-004-trusted-addresses", "Addresses a DBA vouched for: their security findings are left out of Database traffic and Website traffic", new[]
        {
            """
            IF OBJECT_ID('rpt.TrafficTrusted') IS NULL
            CREATE TABLE rpt.TrafficTrusted (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_TrafficTrusted PRIMARY KEY,
                Cidr NVARCHAR(64) NOT NULL CONSTRAINT UQ_TrafficTrusted_Cidr UNIQUE,
                Note NVARCHAR(300) NOT NULL,
                CreatedBy NVARCHAR(100) NULL,
                CreatedUtc DATETIME2 NOT NULL);
            """,
        }),
        new("mcp-001-access-tokens", "Personal access tokens for the Claude Desktop connector (only a SHA-256 hash of each token is stored)", new[]
        {
            """
            IF OBJECT_ID('rpt.McpTokens') IS NULL
            CREATE TABLE rpt.McpTokens (
                Id INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_McpTokens PRIMARY KEY,
                UserId INT NOT NULL,
                UserName NVARCHAR(100) NOT NULL,
                Name NVARCHAR(80) NOT NULL,
                TokenHash CHAR(64) NOT NULL CONSTRAINT UQ_McpTokens_Hash UNIQUE,
                Hint NVARCHAR(12) NOT NULL,
                CreatedUtc DATETIME2 NOT NULL,
                ExpiresUtc DATETIME2 NOT NULL,
                LastUsedUtc DATETIME2 NULL,
                Calls INT NOT NULL CONSTRAINT DF_McpTokens_Calls DEFAULT 0,
                RevokedUtc DATETIME2 NULL,
                RevokedBy NVARCHAR(100) NULL);
            """,
            "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_McpTokens_User' AND object_id = OBJECT_ID('rpt.McpTokens')) CREATE INDEX IX_McpTokens_User ON rpt.McpTokens (UserId);",
        }),
        new("own-001-own-statements", "Fingerprints (SHA-256, no text) of every statement VishAi sends to a monitored server, so the security investigation never reports VishAi's own queries", new[]
        {
            """
            IF OBJECT_ID('rpt.OwnStatements') IS NULL
            CREATE TABLE rpt.OwnStatements (
                KeyHash BINARY(16) NOT NULL CONSTRAINT PK_OwnStatements PRIMARY KEY,
                FirstUtc DATETIME2 NOT NULL,
                LastUtc DATETIME2 NOT NULL);
            """,
        }),
    };

    /// <summary>
    /// The guardrails migration. "Lock everything" was the owner's choice on 2026-12-23: every registered server and vault entry starts with
    /// Allow changes off, so nothing is written anywhere until an administrator ticks it again on purpose.
    /// </summary>
    private static string[] GuardStatements()
    {
        var list = new List<string>
        {
            """
            CREATE TABLE rpt.GuardSettings (
                Id INT NOT NULL CONSTRAINT PK_GuardSettings PRIMARY KEY, ChangesLocked BIT NOT NULL, LockReason NVARCHAR(500) NULL,
                LockedBy NVARCHAR(100) NULL, LockedUtc DATETIME2 NULL, AuditKeyProtected NVARCHAR(MAX) NULL);
            """,
            "INSERT INTO rpt.GuardSettings (Id, ChangesLocked) VALUES (1, 0);",
            "CREATE TABLE rpt.GuardTargets (Ref NVARCHAR(20) NOT NULL CONSTRAINT PK_GuardTargets PRIMARY KEY, Production BIT NOT NULL, UpdatedBy NVARCHAR(100) NULL, UpdatedUtc DATETIME2 NOT NULL);",
            "CREATE TABLE rpt.GuardAuditHeads (TableName NVARCHAR(64) NOT NULL CONSTRAINT PK_GuardAuditHeads PRIMARY KEY, LastId BIGINT NOT NULL, LastHash VARBINARY(32) NULL, Sealed BIGINT NOT NULL, UpdatedUtc DATETIME2 NOT NULL);",
            "IF COL_LENGTH('rpt.MigrationConnections','AllowChanges') IS NULL ALTER TABLE rpt.MigrationConnections ADD AllowChanges BIT NOT NULL CONSTRAINT DF_MigrationConnections_AllowChanges DEFAULT (0);",
            "UPDATE rpt.TargetDatabases SET AllowChanges = 0 WHERE AllowChanges = 1;",
            "IF OBJECT_ID('rpt.VaultServers') IS NOT NULL UPDATE rpt.VaultServers SET AllowChanges = 0 WHERE AllowChanges = 1;",
        };
        foreach (var t in ReportScheduler.Services.Guardrails.AuditChain.Tables)
        {
            list.Add($"IF COL_LENGTH('{t.Table}','RowHash') IS NULL ALTER TABLE {t.Table} ADD RowHash VARBINARY(32) NULL;");
            list.Add(ReportScheduler.Services.Guardrails.AuditChain.TriggerSql(t));
        }
        // TRUNCATE skips triggers, but SQL Server refuses it on a table that a foreign key points at.
        list.Add("""
            CREATE TABLE rpt.GuardAuditPins (
                Id INT NOT NULL CONSTRAINT PK_GuardAuditPins PRIMARY KEY,
                MonitorAuditId BIGINT NULL CONSTRAINT FK_GuardAuditPins_MonitorAudit REFERENCES rpt.MonitorAudit(Id),
                AzsAuditId BIGINT NULL CONSTRAINT FK_GuardAuditPins_AzsAudit REFERENCES rpt.AzsAudit(Id),
                ProfilerFixEventId BIGINT NULL CONSTRAINT FK_GuardAuditPins_ProfilerFixEvents REFERENCES rpt.ProfilerFixEvents(Id));
            """);
        list.Add("INSERT INTO rpt.MonitorAudit (WhenUtc, UserName, Action, Success, DurationMs, Detail) VALUES (SYSUTCDATETIME(), N'system', N'GuardInstalled', 1, 0, N'Guardrails installed: every server and vault entry set to Allow changes = off; audit trails sealed from now on.');");
        return list.ToArray();
    }

    /// <summary>Applies every migration that has not been applied yet. Safe to call on every start and from several instances at once (one wins, the others see it applied).</summary>
    public static async Task ApplyAsync(SqlConnection conn, ILogger logger)
    {
        await using (var create = new SqlCommand("""
            IF OBJECT_ID('rpt.SchemaMigrations') IS NULL
            CREATE TABLE rpt.SchemaMigrations (Id NVARCHAR(100) NOT NULL CONSTRAINT PK_SchemaMigrations PRIMARY KEY, Description NVARCHAR(500) NULL, AppliedUtc DATETIME2 NOT NULL);
            """, conn)) await create.ExecuteNonQueryAsync();

        foreach (var m in All)
        {
            // An application lock makes concurrent starts take turns instead of colliding on CREATE TABLE.
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
            await using (var lk = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'vishai-migrations', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 60000; SELECT @r;", conn, tx))
                if (Convert.ToInt32(await lk.ExecuteScalarAsync()) < 0) throw new InvalidOperationException("Could not take the migration lock within 60 seconds.");
            await using (var chk = new SqlCommand("SELECT COUNT(*) FROM rpt.SchemaMigrations WHERE Id = @id", conn, tx))
            {
                chk.Parameters.AddWithValue("@id", m.Id);
                if (Convert.ToInt32(await chk.ExecuteScalarAsync()) > 0) { await tx.RollbackAsync(); continue; }
            }
            foreach (var sql in m.Statements)
                await using (var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 120 }) await cmd.ExecuteNonQueryAsync();
            await using (var ins = new SqlCommand("INSERT rpt.SchemaMigrations (Id, Description, AppliedUtc) VALUES (@id, @d, SYSUTCDATETIME())", conn, tx))
            {
                ins.Parameters.AddWithValue("@id", m.Id); ins.Parameters.AddWithValue("@d", m.Description);
                await ins.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
            logger.LogInformation("Applied migration {Migration}.", m.Id);
        }
    }
}
