using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Znode.UpgradeKit.Data;

/// <summary>
/// Versioned, idempotent schema migrations of the kit. Each runs once, in one transaction, and is recorded in <c>[schema].[SchemaMigrations]</c>.
/// The ids and statements are the ones VishAi uses (zup-*, pm-*, sj-*), with <c>{S}</c> standing for the configured schema, so a kit pointed at a VishAi
/// database with schema <c>rpt</c> finds them already applied. Add a new migration at the end for every later change; never edit one that has shipped.
/// </summary>
public static class ZukMigrations
{
    public sealed record Migration(string Id, string Description, string[] Statements);

    public static readonly Migration[] All =
    {
        new("zup-001-znode-upgrade", "ZnodeUpgrade from 9x to 10x: version reading settings, supplied upgrade scripts, runs, run steps and run log", new[]
        {
            """
            CREATE TABLE {S}.ZupSettings (Id INT NOT NULL CONSTRAINT PK_ZupSettings PRIMARY KEY, ConfigJson NVARCHAR(MAX) NOT NULL, UpdatedBy NVARCHAR(100) NULL, UpdatedUtc DATETIME2 NOT NULL);
            """,
            """
            CREATE TABLE {S}.ZupScripts (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupScripts PRIMARY KEY, FileName NVARCHAR(260) NOT NULL, Content NVARCHAR(MAX) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, SizeBytes INT NOT NULL,
                Step INT NULL, Part INT NOT NULL, Requires NVARCHAR(400) NULL, Expects NVARCHAR(400) NULL, DependsOn NVARCHAR(200) NULL, PostCheckSql NVARCHAR(4000) NULL, Notes NVARCHAR(1000) NULL,
                DetectedRequires NVARCHAR(400) NULL, DetectedExpects NVARCHAR(400) NULL, DetectedCondition NVARCHAR(2000) NULL, DetectionState NVARCHAR(20) NOT NULL, DetectionNotes NVARCHAR(2000) NULL,
                AnalysisJson NVARCHAR(MAX) NOT NULL, Validation NVARCHAR(20) NOT NULL, IsArchived BIT NOT NULL, UploadedBy NVARCHAR(100) NULL, UploadedUtc DATETIME2 NOT NULL,
                ConfiguredBy NVARCHAR(100) NULL, ConfiguredUtc DATETIME2 NULL);
            CREATE INDEX IX_ZupScripts_Sha ON {S}.ZupScripts (Sha256);
            """,
            """
            CREATE TABLE {S}.ZupRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupRuns PRIMARY KEY, ConnRef NVARCHAR(20) NOT NULL, InstanceName NVARCHAR(200) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL,
                TargetKey NVARCHAR(400) NOT NULL, TargetFingerprint NVARCHAR(600) NOT NULL, PlanJson NVARCHAR(MAX) NOT NULL, PlanHash NVARCHAR(64) NOT NULL,
                StartVersion NVARCHAR(400) NULL, TargetVersion NVARCHAR(400) NULL, LastVerifiedVersion NVARCHAR(400) NULL, ObservedFinalVersion NVARCHAR(400) NULL,
                StartRecordJson NVARCHAR(MAX) NULL, FinalRecordJson NVARCHAR(MAX) NULL, Status NVARCHAR(30) NOT NULL, HoldsLock BIT NOT NULL, ReviewRequired BIT NOT NULL,
                ReviewedBy NVARCHAR(100) NULL, ReviewedUtc DATETIME2 NULL, ReviewNote NVARCHAR(2000) NULL, CancelRequested BIT NOT NULL, CancelRequestedBy NVARCHAR(100) NULL,
                TotalSteps INT NOT NULL, CompletedSteps INT NOT NULL, ActiveScriptId INT NULL, ActiveFile NVARCHAR(260) NULL, Notification NVARCHAR(1000) NULL, Error NVARCHAR(2000) NULL,
                ResumedFromRunId BIGINT NULL, HangfireJobId NVARCHAR(50) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupRuns_ActiveTarget ON {S}.ZupRuns (TargetKey) WHERE HoldsLock = 1;
            CREATE INDEX IX_ZupRuns_Target ON {S}.ZupRuns (TargetKey, CreatedUtc);
            """,
            """
            CREATE TABLE {S}.ZupRunSteps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupRunSteps PRIMARY KEY, RunId BIGINT NOT NULL, Seq INT NOT NULL, ScriptId INT NOT NULL, Step INT NULL, Part INT NOT NULL, FileName NVARCHAR(260) NOT NULL,
                Sha256 NVARCHAR(64) NOT NULL, Requires NVARCHAR(400) NULL, Expects NVARCHAR(400) NULL, Status NVARCHAR(30) NOT NULL, BeforeRecordJson NVARCHAR(MAX) NULL, AfterRecordJson NVARCHAR(MAX) NULL,
                VerificationJson NVARCHAR(MAX) NULL, BatchesDone INT NOT NULL, BatchesTotal INT NOT NULL, Error NVARCHAR(2000) NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupRunSteps ON {S}.ZupRunSteps (RunId, Seq);
            CREATE INDEX IX_ZupRunSteps_Script ON {S}.ZupRunSteps (ScriptId, Status);
            CREATE TABLE {S}.ZupRunLogs (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupRunLogs PRIMARY KEY, RunId BIGINT NOT NULL, Seq INT NULL, Utc DATETIME2 NOT NULL, Level NVARCHAR(10) NOT NULL, Batch INT NULL, Line INT NULL,
                DurationMs INT NULL, Text NVARCHAR(4000) NOT NULL);
            CREATE INDEX IX_ZupRunLogs ON {S}.ZupRunLogs (RunId, Id);
            """,
        }),
        // The simple flow: a shared script library with immutable revisions, runs bound to exact revisions, and every change that was not applied.
        // New tables (zup-001's tables are left as they were, unused); library files of zup-001 are copied in as revision 1, in their old step order.
        new("zup-002-script-library-revisions", "ZnodeUpgrade: shared script library with revisions, runs with steps bound to revisions, changes not applied", new[]
        {
            """
            CREATE TABLE {S}.ZupLibScripts (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupLibScripts PRIMARY KEY, FileName NVARCHAR(260) NOT NULL, Seq INT NOT NULL, Enabled BIT NOT NULL, FromVersion NVARCHAR(200) NULL, ToVersion NVARCHAR(200) NULL,
                VersionsManual BIT NOT NULL, CurrentRevisionId INT NOT NULL, RevisionCount INT NOT NULL, Notes NVARCHAR(1000) NULL, IsArchived BIT NOT NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE TABLE {S}.ZupLibRevisions (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupLibRevisions PRIMARY KEY, ScriptId INT NOT NULL, RevisionNo INT NOT NULL, Content NVARCHAR(MAX) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, SizeBytes INT NOT NULL,
                DetectedFrom NVARCHAR(200) NULL, DetectedTo NVARCHAR(200) NULL, AnalysisJson NVARCHAR(MAX) NOT NULL, Validation NVARCHAR(20) NOT NULL, Comment NVARCHAR(500) NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_ZupLibRevisions ON {S}.ZupLibRevisions (ScriptId, RevisionNo);
            CREATE INDEX IX_ZupLibRevisions_Sha ON {S}.ZupLibRevisions (Sha256);
            """,
            """
            CREATE TABLE {S}.ZupUpgradeRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupUpgradeRuns PRIMARY KEY, ConnRef NVARCHAR(20) NOT NULL, InstanceName NVARCHAR(200) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL,
                TargetKey NVARCHAR(400) NOT NULL, TargetFingerprint NVARCHAR(600) NOT NULL, StartVersion NVARCHAR(400) NULL, StartDescription NVARCHAR(2000) NULL,
                FinalVersion NVARCHAR(400) NULL, FinalDescription NVARCHAR(2000) NULL, FinalError NVARCHAR(1000) NULL, FinalReadUtc DATETIME2 NULL,
                Status NVARCHAR(30) NOT NULL, HoldsLock BIT NOT NULL, CancelRequested BIT NOT NULL, CancelRequestedBy NVARCHAR(100) NULL, TotalSteps INT NOT NULL, CompletedSteps INT NOT NULL,
                ActiveSeq INT NULL, ActiveFile NVARCHAR(260) NULL, Notification NVARCHAR(2000) NULL, Error NVARCHAR(2000) NULL, HangfireJobId NVARCHAR(50) NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupUpgradeRuns_ActiveTarget ON {S}.ZupUpgradeRuns (TargetKey) WHERE HoldsLock = 1;
            CREATE INDEX IX_ZupUpgradeRuns_Target ON {S}.ZupUpgradeRuns (TargetKey, CreatedUtc);
            """,
            """
            CREATE TABLE {S}.ZupUpgradeSteps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupUpgradeSteps PRIMARY KEY, RunId BIGINT NOT NULL, Seq INT NOT NULL, ScriptId INT NOT NULL, RevisionId INT NOT NULL, RevisionNo INT NOT NULL,
                FileName NVARCHAR(260) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, FromVersion NVARCHAR(200) NULL, ToVersion NVARCHAR(200) NULL, Status NVARCHAR(20) NOT NULL, Note NVARCHAR(1000) NULL,
                ExcludedBatches NVARCHAR(400) NULL, ExclusionReason NVARCHAR(500) NULL, StartBatch INT NOT NULL, BatchesDone INT NOT NULL, BatchesTotal INT NOT NULL, FailedBatch INT NULL,
                TranStartBatch INT NULL, TranOpenAtFailure BIT NOT NULL, FailureKind NVARCHAR(20) NULL, Error NVARCHAR(4000) NULL, ErrorNumber INT NULL, ErrorLine INT NULL,
                VersionAfter NVARCHAR(400) NULL, Attempts INT NOT NULL, DurationMs INT NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupUpgradeSteps ON {S}.ZupUpgradeSteps (RunId, Seq);
            CREATE INDEX IX_ZupUpgradeSteps_Script ON {S}.ZupUpgradeSteps (ScriptId, Status);
            CREATE TABLE {S}.ZupUpgradeLogs (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupUpgradeLogs PRIMARY KEY, RunId BIGINT NOT NULL, Seq INT NULL, Utc DATETIME2 NOT NULL, Level NVARCHAR(10) NOT NULL, Batch INT NULL, Line INT NULL,
                DurationMs INT NULL, Text NVARCHAR(4000) NOT NULL);
            CREATE INDEX IX_ZupUpgradeLogs ON {S}.ZupUpgradeLogs (RunId, Id);
            CREATE TABLE {S}.ZupUpgradeIssues (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupUpgradeIssues PRIMARY KEY, RunId BIGINT NOT NULL, StepId BIGINT NOT NULL, Seq INT NOT NULL, ScriptId INT NOT NULL, RevisionId INT NOT NULL,
                RevisionNo INT NOT NULL, FileName NVARCHAR(260) NOT NULL, Kind NVARCHAR(20) NOT NULL, Batch INT NULL, SqlText NVARCHAR(MAX) NULL, Error NVARCHAR(4000) NULL, ErrorNumber INT NULL,
                Line INT NULL, Reason NVARCHAR(1000) NULL, UserName NVARCHAR(100) NULL, Utc DATETIME2 NOT NULL, Resolution NVARCHAR(20) NOT NULL, ResolvedBy NVARCHAR(100) NULL, ResolvedUtc DATETIME2 NULL);
            CREATE INDEX IX_ZupUpgradeIssues ON {S}.ZupUpgradeIssues (RunId, Id);
            """,
            """
            DECLARE @map TABLE (OldId INT, NewId INT);
            MERGE {S}.ZupLibScripts AS t
            USING (SELECT Id, FileName, ROW_NUMBER() OVER (ORDER BY CASE WHEN Step IS NULL THEN 1 ELSE 0 END, Step, Part, Id) AS rn, UploadedBy, UploadedUtc
                   FROM {S}.ZupScripts WHERE IsArchived = 0) AS s ON 1 = 0
            WHEN NOT MATCHED THEN INSERT (FileName, Seq, Enabled, VersionsManual, CurrentRevisionId, RevisionCount, IsArchived, CreatedBy, CreatedUtc)
                 VALUES (s.FileName, s.rn, 1, 0, 0, 1, 0, s.UploadedBy, s.UploadedUtc)
            OUTPUT s.Id, inserted.Id INTO @map;
            INSERT {S}.ZupLibRevisions (ScriptId, RevisionNo, Content, Sha256, SizeBytes, AnalysisJson, Validation, Comment, CreatedBy, CreatedUtc)
            SELECT m.NewId, 1, o.Content, o.Sha256, o.SizeBytes, '{}', 'Ok', N'Copied from the first library', o.UploadedBy, o.UploadedUtc FROM @map m JOIN {S}.ZupScripts o ON o.Id = m.OldId;
            UPDATE s SET CurrentRevisionId = r.Id FROM {S}.ZupLibScripts s JOIN {S}.ZupLibRevisions r ON r.ScriptId = s.Id AND r.RevisionNo = 1;
            """,
        }),
        // The stored analysis kept a second copy of every batch's text (as large as the scripts themselves) and nothing reads it: keep it small.
        new("zup-003-compact-analysis", "ZnodeUpgrade: drop the copied batch text from stored script analyses", new[]
        {
            "UPDATE {S}.ZupLibRevisions SET AnalysisJson = N'{}' WHERE DATALENGTH(AnalysisJson) > 8000;",
        }),
        new("zup-004-backup-restore", "ZnodeUpgrade: optional database backup and restore from a URL or server path", new[]
        {
            """
            CREATE TABLE {S}.ZupDbOps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupDbOps PRIMARY KEY, Kind NVARCHAR(10) NOT NULL, ConnRef NVARCHAR(20) NOT NULL, InstanceName NVARCHAR(200) NOT NULL,
                DatabaseName NVARCHAR(128) NOT NULL, TargetKey NVARCHAR(400) NOT NULL, Location NVARCHAR(2000) NULL, SecretProtected NVARCHAR(MAX) NULL, ReplaceExisting BIT NOT NULL,
                DetailJson NVARCHAR(MAX) NULL, Status NVARCHAR(20) NOT NULL, [Percent] INT NOT NULL, EstimateMs BIGINT NULL, EstimateBasis NVARCHAR(400) NULL, SizeBytes BIGINT NULL,
                DurationMs BIGINT NULL, Error NVARCHAR(4000) NULL, HangfireJobId NVARCHAR(50) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL,
                StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupDbOps_Active ON {S}.ZupDbOps (TargetKey) WHERE Status IN ('Queued', 'Running');
            CREATE INDEX IX_ZupDbOps_Created ON {S}.ZupDbOps (CreatedUtc);
            """,
        }),
        new("zup-005-projects-azure-readiness", "ZnodeUpgrade: client projects with stages, saved plan and post-migration scripts; Azure SQL readiness scans", new[]
        {
            """
            CREATE TABLE {S}.ZupProjects (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupProjects PRIMARY KEY, ClientName NVARCHAR(100) NOT NULL, Description NVARCHAR(1000) NULL, PlanJson NVARCHAR(MAX) NULL,
                PlanSavedBy NVARCHAR(100) NULL, PlanSavedUtc DATETIME2 NULL, IsArchived BIT NOT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL,
                ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZupProjects_Client ON {S}.ZupProjects (ClientName) WHERE IsArchived = 0;
            CREATE TABLE {S}.ZupProjectEnvs (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZupProjectEnvs PRIMARY KEY, ProjectId INT NOT NULL, Stage NVARCHAR(40) NOT NULL, Seq INT NOT NULL, ConnRef NVARCHAR(20) NOT NULL,
                InstanceName NVARCHAR(200) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL, CreatedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_ZupProjectEnvs ON {S}.ZupProjectEnvs (ProjectId, Stage);
            CREATE TABLE {S}.ZupCompatScans (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZupCompatScans PRIMARY KEY, ProjectId INT NULL, Stage NVARCHAR(40) NULL, ConnRef NVARCHAR(20) NOT NULL, DatabaseName NVARCHAR(128) NOT NULL,
                FindingsJson NVARCHAR(MAX) NOT NULL, Blockers INT NOT NULL, Warnings INT NOT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL);
            CREATE INDEX IX_ZupCompatScans ON {S}.ZupCompatScans (ProjectId, CreatedUtc);
            """,
            "ALTER TABLE {S}.ZupLibScripts ADD ProjectId INT NULL;",
            "ALTER TABLE {S}.ZupUpgradeRuns ADD ProjectId INT NULL, Stage NVARCHAR(40) NULL;",
        }),
        new("zup-006-atomic-steps", "ZnodeUpgrade: each script runs as one transaction (rolled back on failure); per-step opt-out", new[]
        {
            "ALTER TABLE {S}.ZupUpgradeSteps ADD Atomic BIT NOT NULL CONSTRAINT DF_ZupUpgradeSteps_Atomic DEFAULT 0, NoTransaction BIT NOT NULL CONSTRAINT DF_ZupUpgradeSteps_NoTran DEFAULT 0;",
        }),
        new("zup-007-execution-time", "ZnodeUpgrade: execution time of a run (every attempt) and of each script", new[]
        {
            "ALTER TABLE {S}.ZupUpgradeRuns ADD FirstStartedUtc DATETIME2 NULL, ExecMs BIGINT NOT NULL CONSTRAINT DF_ZupUpgradeRuns_ExecMs DEFAULT 0;",
            "ALTER TABLE {S}.ZupUpgradeSteps ADD TotalMs BIGINT NOT NULL CONSTRAINT DF_ZupUpgradeSteps_TotalMs DEFAULT 0;",
            // earlier runs: the best that was recorded (last attempt of each script)
            "UPDATE {S}.ZupUpgradeSteps SET TotalMs = ISNULL(DurationMs, 0);",
            "UPDATE r SET FirstStartedUtc = r.StartedUtc, ExecMs = ISNULL((SELECT SUM(s.TotalMs) FROM {S}.ZupUpgradeSteps s WHERE s.RunId = r.Id), 0) FROM {S}.ZupUpgradeRuns r;",
        }),
        new("pm-001-post-migration", "Post 10x Migration: named menus with their scripts, runs against a target (and optional source) database", new[]
        {
            """
            CREATE TABLE {S}.PmMenus (
                Id INT IDENTITY(1,1) CONSTRAINT PK_PmMenus PRIMARY KEY, Name NVARCHAR(60) NOT NULL, Icon NVARCHAR(8) NOT NULL, Description NVARCHAR(500) NULL, Seq INT NOT NULL,
                TargetRef NVARCHAR(20) NULL, TargetDb NVARCHAR(128) NULL, SourceRef NVARCHAR(20) NULL, SourceDb NVARCHAR(128) NULL, IsArchived BIT NOT NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_PmMenus_Name ON {S}.PmMenus (Name) WHERE IsArchived = 0;
            CREATE TABLE {S}.PmScripts (
                Id INT IDENTITY(1,1) CONSTRAINT PK_PmScripts PRIMARY KEY, MenuId INT NOT NULL, FileName NVARCHAR(255) NOT NULL, Seq INT NOT NULL, RunsOn NVARCHAR(10) NOT NULL,
                Enabled BIT NOT NULL, Content NVARCHAR(MAX) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, SizeBytes INT NOT NULL, Revision INT NOT NULL, Batches INT NOT NULL,
                Validation NVARCHAR(10) NOT NULL, ProblemsJson NVARCHAR(MAX) NULL, Notes NVARCHAR(1000) NULL, UploadedBy NVARCHAR(100) NULL, UploadedUtc DATETIME2 NOT NULL);
            CREATE UNIQUE INDEX UX_PmScripts_Name ON {S}.PmScripts (MenuId, FileName);
            CREATE TABLE {S}.PmRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_PmRuns PRIMARY KEY, MenuId INT NOT NULL, MenuName NVARCHAR(60) NOT NULL, TargetRef NVARCHAR(20) NOT NULL,
                TargetInstance NVARCHAR(200) NOT NULL, TargetDb NVARCHAR(128) NOT NULL, TargetKey NVARCHAR(400) NOT NULL, TargetFingerprint NVARCHAR(500) NOT NULL,
                SourceRef NVARCHAR(20) NULL, SourceInstance NVARCHAR(200) NULL, SourceDb NVARCHAR(128) NULL, SourceFingerprint NVARCHAR(500) NULL, Status NVARCHAR(20) NOT NULL,
                StopRequested BIT NOT NULL, Error NVARCHAR(2000) NULL, HangfireJobId NVARCHAR(50) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL,
                StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, HeartbeatUtc DATETIME2 NULL, ExecMs BIGINT NOT NULL);
            CREATE UNIQUE INDEX UX_PmRuns_ActiveTarget ON {S}.PmRuns (TargetKey) WHERE Status IN ('Queued', 'Running');
            CREATE INDEX IX_PmRuns_Menu ON {S}.PmRuns (MenuId, CreatedUtc);
            CREATE TABLE {S}.PmRunSteps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_PmRunSteps PRIMARY KEY, RunId BIGINT NOT NULL, ScriptId INT NOT NULL, Seq INT NOT NULL, FileName NVARCHAR(255) NOT NULL,
                Revision INT NOT NULL, RunsOn NVARCHAR(10) NOT NULL, Content NVARCHAR(MAX) NOT NULL, Sha256 NVARCHAR(64) NOT NULL, Status NVARCHAR(20) NOT NULL, Atomic BIT NOT NULL,
                BatchesTotal INT NOT NULL, BatchesDone INT NOT NULL, StartBatch INT NOT NULL, RowsAffected BIGINT NOT NULL, Attempts INT NOT NULL, FailureKind NVARCHAR(20) NULL,
                Error NVARCHAR(2000) NULL, ErrorBatch INT NULL, ErrorLine INT NULL, SkipReason NVARCHAR(500) NULL, SkippedBy NVARCHAR(100) NULL, StartedUtc DATETIME2 NULL,
                FinishedUtc DATETIME2 NULL, TotalMs BIGINT NOT NULL);
            CREATE INDEX IX_PmRunSteps_Run ON {S}.PmRunSteps (RunId, Seq);
            CREATE TABLE {S}.PmRunLogs (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_PmRunLogs PRIMARY KEY, RunId BIGINT NOT NULL, StepId BIGINT NULL, Utc DATETIME2 NOT NULL, Level NVARCHAR(10) NOT NULL,
                Message NVARCHAR(2000) NOT NULL);
            CREATE INDEX IX_PmRunLogs_Run ON {S}.PmRunLogs (RunId, Id);
            """,
        }),
        new("sj-001-script-jobs", "Scheduled script jobs: sequential T-SQL steps on added instances (SQL Server, Managed Instance, Azure SQL Database), cron or on demand", new[]
        {
            """
            CREATE TABLE {S}.SjJobs (
                Id INT IDENTITY(1,1) CONSTRAINT PK_SjJobs PRIMARY KEY, Name NVARCHAR(100) NOT NULL, Description NVARCHAR(500) NULL, Enabled BIT NOT NULL,
                Cron NVARCHAR(100) NULL, TimeZoneId NVARCHAR(100) NOT NULL, NotifyOn NVARCHAR(10) NOT NULL, NotifyEmails NVARCHAR(1000) NULL,
                ApprovedHash NVARCHAR(64) NULL, ApprovedBy NVARCHAR(100) NULL, ApprovedUtc DATETIME2 NULL, IsArchived BIT NOT NULL,
                CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_SjJobs_Name ON {S}.SjJobs (Name) WHERE IsArchived = 0;
            CREATE TABLE {S}.SjSteps (
                Id INT IDENTITY(1,1) CONSTRAINT PK_SjSteps PRIMARY KEY, JobId INT NOT NULL, Seq INT NOT NULL, Name NVARCHAR(100) NOT NULL,
                TargetRef NVARCHAR(20) NOT NULL, TargetInstance NVARCHAR(200) NOT NULL, TargetDb NVARCHAR(128) NOT NULL, Platform NVARCHAR(30) NULL,
                Script NVARCHAR(MAX) NOT NULL, OnFailure NVARCHAR(10) NOT NULL, RetryCount INT NOT NULL, RetryDelaySeconds INT NOT NULL, TimeoutSeconds INT NOT NULL, Enabled BIT NOT NULL);
            CREATE INDEX IX_SjSteps_Job ON {S}.SjSteps (JobId, Seq);
            CREATE TABLE {S}.SjRuns (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_SjRuns PRIMARY KEY, JobId INT NOT NULL, JobName NVARCHAR(100) NOT NULL, [Trigger] NVARCHAR(20) NOT NULL,
                Status NVARCHAR(30) NOT NULL, JobHash NVARCHAR(64) NOT NULL, StopRequested BIT NOT NULL, Error NVARCHAR(2000) NULL, HangfireJobId NVARCHAR(50) NULL,
                RetryOfRunId BIGINT NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL,
                HeartbeatUtc DATETIME2 NULL, ExecMs BIGINT NOT NULL);
            CREATE UNIQUE INDEX UX_SjRuns_Active ON {S}.SjRuns (JobId) WHERE Status IN ('Queued', 'Running');
            CREATE INDEX IX_SjRuns_Job ON {S}.SjRuns (JobId, Id);
            CREATE INDEX IX_SjRuns_Created ON {S}.SjRuns (CreatedUtc);
            CREATE TABLE {S}.SjRunSteps (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_SjRunSteps PRIMARY KEY, RunId BIGINT NOT NULL, StepId INT NOT NULL, Seq INT NOT NULL, Name NVARCHAR(100) NOT NULL,
                TargetRef NVARCHAR(20) NOT NULL, TargetInstance NVARCHAR(200) NOT NULL, TargetDb NVARCHAR(128) NOT NULL, Server NVARCHAR(256) NULL, Platform NVARCHAR(30) NULL,
                Script NVARCHAR(MAX) NOT NULL, OnFailure NVARCHAR(10) NOT NULL, RetryCount INT NOT NULL, RetryDelaySeconds INT NOT NULL, TimeoutSeconds INT NOT NULL,
                Status NVARCHAR(20) NOT NULL, Atomic BIT NOT NULL, Attempts INT NOT NULL, BatchesTotal INT NOT NULL, BatchesDone INT NOT NULL, RowsAffected BIGINT NOT NULL,
                Error NVARCHAR(2000) NULL, ErrorBatch INT NULL, ErrorLine INT NULL, Note NVARCHAR(500) NULL, StartedUtc DATETIME2 NULL, FinishedUtc DATETIME2 NULL, DurationMs BIGINT NOT NULL);
            CREATE INDEX IX_SjRunSteps_Run ON {S}.SjRunSteps (RunId, Seq);
            CREATE TABLE {S}.SjRunLogs (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_SjRunLogs PRIMARY KEY, RunId BIGINT NOT NULL, StepId BIGINT NULL, Utc DATETIME2 NOT NULL, Level NVARCHAR(10) NOT NULL,
                Message NVARCHAR(2000) NOT NULL);
            CREATE INDEX IX_SjRunLogs_Run ON {S}.SjRunLogs (RunId, Id);
            """,
        }),
        new("sj-002-step-transaction", "Scheduled script jobs: per-step choice to run without a wrapping transaction (linked servers to Azure SQL Database cannot join a distributed transaction)", new[]
        {
            "ALTER TABLE {S}.SjSteps ADD UseTransaction BIT NOT NULL CONSTRAINT DF_SjSteps_UseTransaction DEFAULT 1;",
            "ALTER TABLE {S}.SjRunSteps ADD UseTransaction BIT NOT NULL CONSTRAINT DF_SjRunSteps_UseTransaction DEFAULT 1;",
        }),
        new("zuk-001-connections-audit", "UpgradeKit: saved connections (encrypted) and the audit trail", new[]
        {
            """
            CREATE TABLE {S}.ZukConnections (
                Id INT IDENTITY(1,1) CONSTRAINT PK_ZukConnections PRIMARY KEY, Name NVARCHAR(100) NOT NULL, GroupName NVARCHAR(100) NULL, Protected NVARCHAR(MAX) NOT NULL,
                Summary NVARCHAR(400) NULL, AllowChanges BIT NOT NULL, Note NVARCHAR(500) NULL, CreatedBy NVARCHAR(100) NULL, CreatedUtc DATETIME2 NOT NULL,
                ModifiedBy NVARCHAR(100) NULL, ModifiedUtc DATETIME2 NULL);
            CREATE UNIQUE INDEX UX_ZukConnections_Name ON {S}.ZukConnections (Name);
            """,
            """
            CREATE TABLE {S}.ZukAudit (
                Id BIGINT IDENTITY(1,1) CONSTRAINT PK_ZukAudit PRIMARY KEY, WhenUtc DATETIME2 NOT NULL, UserName NVARCHAR(256) NULL, DatabaseName NVARCHAR(128) NULL,
                Action NVARCHAR(60) NOT NULL, Statement NVARCHAR(4000) NULL, Success BIT NOT NULL, DurationMs INT NOT NULL, Detail NVARCHAR(2000) NULL);
            CREATE INDEX IX_ZukAudit_When ON {S}.ZukAudit (WhenUtc DESC);
            """,
        }),
        new("zuk-002-dataprotection-keys", "UpgradeKit: Data Protection keys (used only when PersistDataProtectionKeys is on)", new[]
        {
            "CREATE TABLE {S}.DataProtectionKeys (Id INT IDENTITY(1,1) CONSTRAINT PK_ZukDataProtectionKeys PRIMARY KEY, FriendlyName NVARCHAR(MAX) NULL, Xml NVARCHAR(MAX) NULL);",
        }),
    };

    /// <summary>The schema name, checked: letters, digits and '_' only (it is placed into SQL text).</summary>
    public static string CheckSchema(string? schema)
    {
        var s = (schema ?? "").Trim();
        if (s.Length is 0 or > 64 || !s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || char.IsAsciiDigit(s[0]))
            throw new InvalidOperationException("ZnodeUpgradeKit:Schema must be letters, digits or '_' (at most 64, not starting with a digit).");
        return s;
    }

    public static string Sql(string statement, string schema) => statement.Replace("{S}.", "[" + schema + "].");

    /// <summary>Applies every migration not applied yet. Safe on every start and from several instances at once.</summary>
    public static async Task ApplyAsync(string connectionString, string schema, ILogger logger, CancellationToken ct = default)
    {
        schema = CheckSchema(schema);
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using (var create = new SqlCommand($"""
            IF SCHEMA_ID(N'{schema}') IS NULL EXEC(N'CREATE SCHEMA [{schema}]');
            IF OBJECT_ID(N'[{schema}].[SchemaMigrations]') IS NULL
            CREATE TABLE [{schema}].[SchemaMigrations] (Id NVARCHAR(100) NOT NULL CONSTRAINT PK_{schema}_SchemaMigrations PRIMARY KEY, Description NVARCHAR(500) NULL, AppliedUtc DATETIME2 NOT NULL);
            """, conn)) await create.ExecuteNonQueryAsync(ct);

        foreach (var m in All)
        {
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            await using (var lk = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 60000; SELECT @r;", conn, tx))
            {
                lk.Parameters.AddWithValue("@res", "zuk-migrations-" + schema);
                if (Convert.ToInt32(await lk.ExecuteScalarAsync(ct)) < 0) throw new InvalidOperationException("Could not take the migration lock within 60 seconds.");
            }
            await using (var chk = new SqlCommand($"SELECT COUNT(*) FROM [{schema}].[SchemaMigrations] WHERE Id = @id", conn, tx))
            {
                chk.Parameters.AddWithValue("@id", m.Id);
                if (Convert.ToInt32(await chk.ExecuteScalarAsync(ct)) > 0) { await tx.RollbackAsync(ct); continue; }
            }
            foreach (var sql in m.Statements)
                await using (var cmd = new SqlCommand(Sql(sql, schema), conn, tx) { CommandTimeout = 120 }) await cmd.ExecuteNonQueryAsync(ct);
            await using (var ins = new SqlCommand($"INSERT [{schema}].[SchemaMigrations] (Id, Description, AppliedUtc) VALUES (@id, @d, SYSUTCDATETIME())", conn, tx))
            {
                ins.Parameters.AddWithValue("@id", m.Id); ins.Parameters.AddWithValue("@d", m.Description);
                await ins.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            logger.LogInformation("ZnodeUpgradeKit: applied migration {Migration}.", m.Id);
        }
    }
}
