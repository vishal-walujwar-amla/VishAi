namespace Znode.UpgradeKit.Data;

// Post 10x Migration: menus the administrators name (User migration, Order migration...), each with its own uploaded scripts, and every run of
// those scripts against a selected target database (and, optionally, a source database). All of it lives in the application database.

/// <summary>One menu under "Post 10x Migration". Archived instead of deleted, so its run history stays readable.</summary>
public class PmMenu
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "🧩";
    public string? Description { get; set; }
    /// <summary>Position in the left menu and on the overview.</summary>
    public int Seq { get; set; }
    /// <summary>The connections last used with this menu (references only; credentials stay in the vault / saved connections).</summary>
    public string? TargetRef { get; set; }
    public string? TargetDb { get; set; }
    public string? SourceRef { get; set; }
    public string? SourceDb { get; set; }
    public bool IsArchived { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedUtc { get; set; }
}

/// <summary>A script of a menu. A run copies the text into its step, so replacing or removing a script never changes the history.</summary>
public class PmScript
{
    public int Id { get; set; }
    public int MenuId { get; set; }
    public string FileName { get; set; } = "";
    public int Seq { get; set; }
    /// <summary>"Target" or "Source": the database the script runs in.</summary>
    public string RunsOn { get; set; } = "Target";
    public bool Enabled { get; set; } = true;
    public string Content { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public int SizeBytes { get; set; }
    /// <summary>1 on upload, +1 every time a file of the same name replaces it.</summary>
    public int Revision { get; set; } = 1;
    public int Batches { get; set; }
    /// <summary>Ok / Warning / Blocked, from the batch splitter.</summary>
    public string Validation { get; set; } = "Ok";
    public string? ProblemsJson { get; set; }
    public string? Notes { get; set; }
    public string? UploadedBy { get; set; }
    public DateTime UploadedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One run of a menu's scripts. Status: Queued, Running, Failed (waiting for a decision), Stopped, Completed.</summary>
public class PmRun
{
    public long Id { get; set; }
    public int MenuId { get; set; }
    public string MenuName { get; set; } = "";
    public string TargetRef { get; set; } = "";
    public string TargetInstance { get; set; } = "";
    public string TargetDb { get; set; } = "";
    /// <summary>server|database of the target (from the server itself): at most one queued or running run per database.</summary>
    public string TargetKey { get; set; } = "";
    public string TargetFingerprint { get; set; } = "";
    public string? SourceRef { get; set; }
    public string? SourceInstance { get; set; }
    public string? SourceDb { get; set; }
    public string? SourceFingerprint { get; set; }
    public string Status { get; set; } = "Queued";
    public bool StopRequested { get; set; }
    public string? Error { get; set; }
    public string? HangfireJobId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public DateTime? HeartbeatUtc { get; set; }
    /// <summary>Time the scripts actually ran, every attempt added (waiting for a decision not counted).</summary>
    public long ExecMs { get; set; }
}

/// <summary>A script inside a run, with the exact text that runs. Status: Pending, Running, Completed, Failed, Skipped.</summary>
public class PmRunStep
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public int ScriptId { get; set; }
    public int Seq { get; set; }
    public string FileName { get; set; } = "";
    public int Revision { get; set; }
    public string RunsOn { get; set; } = "Target";
    public string Content { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Status { get; set; } = "Pending";
    /// <summary>The last attempt ran as one transaction (a failure or a stop undid all of it).</summary>
    public bool Atomic { get; set; }
    public int BatchesTotal { get; set; }
    public int BatchesDone { get; set; }
    /// <summary>Batch the next attempt starts at (1, or the failed batch of a script that cannot run in a transaction).</summary>
    public int StartBatch { get; set; } = 1;
    public long RowsAffected { get; set; }
    public int Attempts { get; set; }
    /// <summary>sql | check | stopped | interrupted.</summary>
    public string? FailureKind { get; set; }
    public string? Error { get; set; }
    public int? ErrorBatch { get; set; }
    public int? ErrorLine { get; set; }
    public string? SkipReason { get; set; }
    public string? SkippedBy { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public long TotalMs { get; set; }
}

public class PmRunLog
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public long? StepId { get; set; }
    public DateTime Utc { get; set; } = DateTime.UtcNow;
    /// <summary>info | warn | error | print (messages the script printed).</summary>
    public string Level { get; set; } = "info";
    public string Message { get; set; } = "";
}
