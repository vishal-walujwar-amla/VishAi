namespace Znode.UpgradeKit.Data;

// Scheduled script jobs (Migration menu): a named job holds an ordered list of T-SQL steps, each aimed at one database of an instance added
// to the kit (SQL Server, Managed Instance or Azure SQL Database). The job runs the steps one after another, on a cron schedule or on demand.
// Every run keeps a copy of each step's script, so editing a job never changes its history. Migration sj-001.

/// <summary>A scheduled script job. Archived instead of deleted so its run history stays readable.</summary>
public class SjJob
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Off = the schedule does not fire (Run now still works once approved).</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Five-field cron (minute hour day month weekday); null = run on demand only.</summary>
    public string? Cron { get; set; }
    /// <summary>Time zone the cron is read in (Windows or IANA id).</summary>
    public string TimeZoneId { get; set; } = "UTC";
    /// <summary>never | failure | always: when the addresses in <see cref="NotifyEmails"/> get an e-mail after a run.</summary>
    public string NotifyOn { get; set; } = "failure";
    public string? NotifyEmails { get; set; }
    /// <summary>Hash of the steps and their targets when an administrator approved the job; any change makes the job wait for a new approval.</summary>
    public string? ApprovedHash { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedUtc { get; set; }
    public bool IsArchived { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedUtc { get; set; }
}

/// <summary>One step of a job: a script for one database of one added instance.</summary>
public class SjStep
{
    public int Id { get; set; }
    public int JobId { get; set; }
    public int Seq { get; set; }
    public string Name { get; set; } = "";
    /// <summary>m:/v:/c: reference of the instance (credentials stay in the registered server, vault or saved connection).</summary>
    public string TargetRef { get; set; } = "";
    /// <summary>Display name of the instance when the step was saved.</summary>
    public string TargetInstance { get; set; } = "";
    public string TargetDb { get; set; } = "";
    /// <summary>Last platform the server reported: SqlServer | ManagedInstance | AzureSqlDatabase (null until tested or run).</summary>
    public string? Platform { get; set; }
    public string Script { get; set; } = "";
    /// <summary>stop | continue: what the job does when this step fails after its retries.</summary>
    public string OnFailure { get; set; } = "stop";
    public int RetryCount { get; set; }
    public int RetryDelaySeconds { get; set; } = 60;
    public int TimeoutSeconds { get; set; } = 3600;
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// Wrap the step in one transaction (all or nothing). Off, or a script that writes through a linked server, runs batch by batch like SSMS:
    /// a write to Azure SQL Database through a linked server inside a transaction needs MSDTC, which Azure SQL Database does not support (Msg 7391).
    /// </summary>
    public bool UseTransaction { get; set; } = true;
}

/// <summary>One run of a job. Status: Queued, Running, Succeeded, Failed, CompletedWithErrors, Stopped, Skipped (the schedule fired but the run could not start).</summary>
public class SjRun
{
    public long Id { get; set; }
    public int JobId { get; set; }
    public string JobName { get; set; } = "";
    /// <summary>Schedule | Manual | Retry.</summary>
    public string Trigger { get; set; } = "Manual";
    public string Status { get; set; } = "Queued";
    public string JobHash { get; set; } = "";
    public bool StopRequested { get; set; }
    public string? Error { get; set; }
    public string? HangfireJobId { get; set; }
    /// <summary>The run this one retries (Retry from the failed step).</summary>
    public long? RetryOfRunId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public DateTime? HeartbeatUtc { get; set; }
    public long ExecMs { get; set; }
}

/// <summary>A step inside a run with the exact script that ran. Status: Pending, Running, Succeeded, Failed, Skipped, Cancelled.</summary>
public class SjRunStep
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public int StepId { get; set; }
    public int Seq { get; set; }
    public string Name { get; set; } = "";
    public string TargetRef { get; set; } = "";
    public string TargetInstance { get; set; } = "";
    public string TargetDb { get; set; } = "";
    /// <summary>@@SERVERNAME as the server reported it during the run.</summary>
    public string? Server { get; set; }
    public string? Platform { get; set; }
    public string Script { get; set; } = "";
    public string OnFailure { get; set; } = "stop";
    public int RetryCount { get; set; }
    public int RetryDelaySeconds { get; set; }
    public int TimeoutSeconds { get; set; }
    public bool UseTransaction { get; set; } = true;
    public string Status { get; set; } = "Pending";
    public bool Atomic { get; set; }
    public int Attempts { get; set; }
    public int BatchesTotal { get; set; }
    public int BatchesDone { get; set; }
    public long RowsAffected { get; set; }
    public string? Error { get; set; }
    public int? ErrorBatch { get; set; }
    public int? ErrorLine { get; set; }
    public string? Note { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public long DurationMs { get; set; }
}

public class SjRunLog
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public long? StepId { get; set; }
    public DateTime Utc { get; set; } = DateTime.UtcNow;
    /// <summary>info | warn | error | print (messages the script printed).</summary>
    public string Level { get; set; } = "info";
    public string Message { get; set; } = "";
}
