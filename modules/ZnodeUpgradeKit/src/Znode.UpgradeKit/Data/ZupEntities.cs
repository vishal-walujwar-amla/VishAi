namespace Znode.UpgradeKit.Data;

// ZnodeUpgrade from 9x to 10x: the shared library of upgrade scripts (with immutable revisions) and every run with its steps, log and
// "changes not applied". All of it lives in the application database, never in the database being upgraded.

/// <summary>One upgrade file of the shared library: uploaded once, used for every project. Runs follow <see cref="Seq"/>, never the file name.</summary>
public class ZupScript
{
    public int Id { get; set; }
    public string FileName { get; set; } = "";
    /// <summary>Execution order (Step 1, 2, 3... shown to the user), maintained by the user.</summary>
    public int Seq { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>VersionName the file starts from / produces: detected from the file's own checks, or set by the user (<see cref="VersionsManual"/>).</summary>
    public string? FromVersion { get; set; }
    public string? ToVersion { get; set; }
    public bool VersionsManual { get; set; }
    public int CurrentRevisionId { get; set; }
    public int RevisionCount { get; set; }
    public string? Notes { get; set; }
    public bool IsArchived { get; set; }
    /// <summary>Null: the shared upgrade library. Set: a post-migration script of that client project, run after the upgrade scripts.</summary>
    public int? ProjectId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedUtc { get; set; }
}

/// <summary>One client migration project (UNEC, TCG, HYG...): its stages, its saved plan and its own post-migration scripts.</summary>
public class ZupProject
{
    public int Id { get; set; }
    public string ClientName { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>JSON of the saved selection: scripts, skips with reasons, exclusions (with the revision they were made on).</summary>
    public string? PlanJson { get; set; }
    public string? PlanSavedBy { get; set; }
    public DateTime? PlanSavedUtc { get; set; }
    public bool IsArchived { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedUtc { get; set; }
}

/// <summary>A stage of a project (Dev, Stage, Production...): the instance and database it upgrades.</summary>
public class ZupProjectEnv
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Stage { get; set; } = "Dev";
    public int Seq { get; set; }
    public string ConnRef { get; set; } = "";
    public string InstanceName { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>An Azure SQL Database readiness scan of one database: the findings as JSON, kept for the project history.</summary>
public class ZupCompatScan
{
    public long Id { get; set; }
    public int? ProjectId { get; set; }
    public string? Stage { get; set; }
    public string ConnRef { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    public string FindingsJson { get; set; } = "[]";
    public int Blockers { get; set; }
    public int Warnings { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One saved text of a library file. Never changed after it is written: runs point at the exact revision they used.</summary>
public class ZupRevision
{
    public int Id { get; set; }
    public int ScriptId { get; set; }
    public int RevisionNo { get; set; }
    public string Content { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public int SizeBytes { get; set; }
    public string? DetectedFrom { get; set; }
    public string? DetectedTo { get; set; }
    /// <summary>JSON of <c>ScriptAnalysis</c>: batches, GO counts, SQLCMD constructs, problems.</summary>
    public string AnalysisJson { get; set; } = "{}";
    /// <summary>Ok | Warning | Blocked.</summary>
    public string Validation { get; set; } = "Ok";
    public string? Comment { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One upgrade of one database: the reviewed steps, run one by one in order.</summary>
public class ZupRun
{
    public long Id { get; set; }
    public string ConnRef { get; set; } = "";
    public string InstanceName { get; set; } = "";
    public string DatabaseName { get; set; } = "";
    /// <summary>server|database (lower case) as reported by the server itself; one active run per key.</summary>
    public string TargetKey { get; set; } = "";
    /// <summary>@@SERVERNAME, DB_NAME() and the database's create date: a restored or swapped database is refused.</summary>
    public string TargetFingerprint { get; set; } = "";
    public int? ProjectId { get; set; }
    public string? Stage { get; set; }
    public string? StartVersion { get; set; }
    public string? StartDescription { get; set; }
    /// <summary>The record read by the same query when the run last stopped (completed, paused or stopped); null with <see cref="FinalError"/> when unavailable.</summary>
    public string? FinalVersion { get; set; }
    public string? FinalDescription { get; set; }
    public string? FinalError { get; set; }
    public DateTime? FinalReadUtc { get; set; }
    /// <summary>Queued | Running | Paused (a step failed: the user decides) | Completed | CompletedWithExclusions | Stopped.</summary>
    public string Status { get; set; } = "Queued";
    /// <summary>True while the run blocks other runs on the same database: queued, running or paused.</summary>
    public bool HoldsLock { get; set; } = true;
    public bool CancelRequested { get; set; }
    public string? CancelRequestedBy { get; set; }
    public int TotalSteps { get; set; }
    public int CompletedSteps { get; set; }
    public int? ActiveSeq { get; set; }
    public string? ActiveFile { get; set; }
    public string? Notification { get; set; }
    public string? Error { get; set; }
    public string? HangfireJobId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    /// <summary>When the first attempt started (StartedUtc moves on every retry or resume).</summary>
    public DateTime? FirstStartedUtc { get; set; }
    /// <summary>Execution time: how long the worker actually ran this upgrade, summed over every start (retries, resumes); waiting for a decision is not counted.</summary>
    public long ExecMs { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public DateTime? HeartbeatUtc { get; set; }
}

/// <summary>One script of a run, bound to the exact revision it runs.</summary>
public class ZupRunStep
{
    public long Id { get; set; }
    public long RunId { get; set; }
    /// <summary>1..n: the execution order of this run.</summary>
    public int Seq { get; set; }
    public int ScriptId { get; set; }
    public int RevisionId { get; set; }
    public int RevisionNo { get; set; }
    public string FileName { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string? FromVersion { get; set; }
    public string? ToVersion { get; set; }
    /// <summary>Pending | Running | Completed | Failed | Skipped (shown as "Skipped by User").</summary>
    public string Status { get; set; } = "Pending";
    public string? Note { get; set; }
    /// <summary>Batch numbers the user excluded for this run only, comma separated.</summary>
    public string? ExcludedBatches { get; set; }
    public string? ExclusionReason { get; set; }
    /// <summary>First batch the next attempt runs (1 normally; set by a reviewed retry or an ignored batch).</summary>
    public int StartBatch { get; set; } = 1;
    public int BatchesDone { get; set; }
    public int BatchesTotal { get; set; }
    public int? FailedBatch { get; set; }
    /// <summary>Batch in which the transaction that was open at the failure began (its work was rolled back).</summary>
    public int? TranStartBatch { get; set; }
    public bool TranOpenAtFailure { get; set; }
    /// <summary>sql | check | interrupted: what kind of failure (a SQL error, a version checkpoint, an unknown outcome).</summary>
    public string? FailureKind { get; set; }
    public string? Error { get; set; }
    public int? ErrorNumber { get; set; }
    public int? ErrorLine { get; set; }
    public string? VersionAfter { get; set; }
    /// <summary>The last attempt ran as one transaction (committed only at the end), so a failure rolled back everything it did.</summary>
    public bool Atomic { get; set; }
    /// <summary>The user chose to run this step without the protecting transaction (for a statement SQL Server refuses inside one).</summary>
    public bool NoTransaction { get; set; }
    public int Attempts { get; set; }
    /// <summary>Time spent running this script over every attempt (DurationMs is the last attempt only).</summary>
    public long TotalMs { get; set; }
    public int? DurationMs { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
}

public class ZupRunLog
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public int? Seq { get; set; }
    public DateTime Utc { get; set; } = DateTime.UtcNow;
    /// <summary>info | message | warn | error.</summary>
    public string Level { get; set; } = "info";
    public int? Batch { get; set; }
    public int? Line { get; set; }
    public int? DurationMs { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>A change that was not applied (or failed first): kept for ever, also after the file is edited or the issue is resolved.</summary>
public class ZupIssue
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public long StepId { get; set; }
    public int Seq { get; set; }
    public int ScriptId { get; set; }
    public int RevisionId { get; set; }
    public int RevisionNo { get; set; }
    public string FileName { get; set; } = "";
    /// <summary>Failed | IgnoredBatch | IgnoredScript | Excluded | SkippedScript.</summary>
    public string Kind { get; set; } = "Failed";
    public int? Batch { get; set; }
    public string? SqlText { get; set; }
    public string? Error { get; set; }
    public int? ErrorNumber { get; set; }
    public int? Line { get; set; }
    public string? Reason { get; set; }
    public string? UserName { get; set; }
    public DateTime Utc { get; set; } = DateTime.UtcNow;
    /// <summary>Open | Retried | Ignored | Stopped | Resolved (a failure), or Skipped for exclusions and skips.</summary>
    public string Resolution { get; set; } = "Open";
    public string? ResolvedBy { get; set; }
    public DateTime? ResolvedUtc { get; set; }
}

/// <summary>An optional backup or restore of a database, started from ZnodeUpgrade and run as a background job.</summary>
public class ZupDbOp
{
    public long Id { get; set; }
    /// <summary>Backup | Restore.</summary>
    public string Kind { get; set; } = "Backup";
    public string ConnRef { get; set; } = "";
    public string InstanceName { get; set; } = "";
    /// <summary>The database backed up, or the database restored into.</summary>
    public string DatabaseName { get; set; } = "";
    /// <summary>server|database (lower case): one operation per database at a time.</summary>
    public string TargetKey { get; set; } = "";
    /// <summary>Backup file location without any SAS token (safe to show).</summary>
    public string? Location { get; set; }
    /// <summary>The full URL with its SAS token, encrypted, kept only while the job runs.</summary>
    public string? SecretProtected { get; set; }
    public bool ReplaceExisting { get; set; }
    /// <summary>JSON: what the backup holds (database, date, files) for a restore; the command options for a backup.</summary>
    public string? DetailJson { get; set; }
    /// <summary>Queued | Running | Completed | Failed.</summary>
    public string Status { get; set; } = "Queued";
    public int Percent { get; set; }
    public long? EstimateMs { get; set; }
    public string? EstimateBasis { get; set; }
    public long? SizeBytes { get; set; }
    public long? DurationMs { get; set; }
    public string? Error { get; set; }
    public string? HangfireJobId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public DateTime? HeartbeatUtc { get; set; }
}
