namespace ReportScheduler.Data;

// Azure Storage Command Center (menu "Azure Storage"): connected storage accounts, backup classification rules, retention policies,
// scheduled storage jobs (inventory scans and cleanups), their runs and per-file results, inventory snapshots and the storage audit.
// Secrets are encrypted with Data Protection and never returned. Migration azs-001.

/// <summary>A connected Azure Storage account. One secret (connection string, account key, SAS or client secret) is stored encrypted.</summary>
public class AzsAccount
{
    public int Id { get; set; }
    /// <summary>The name people see (unique).</summary>
    public string Name { get; set; } = "";
    /// <summary>ConnectionString | AccountKey | Sas | ServicePrincipal | ManagedIdentity</summary>
    public string AuthKind { get; set; } = "ConnectionString";
    /// <summary>Storage account name (read from the connection string or entered).</summary>
    public string? AccountName { get; set; }
    /// <summary>Blob service endpoint, for example https://name.blob.core.windows.net (empty for a connection string).</summary>
    public string? Endpoint { get; set; }
    public string? TenantId { get; set; }
    /// <summary>Application (client) id of a service principal, or of a user-assigned managed identity.</summary>
    public string? ClientId { get; set; }
    public string? SecretProtected { get; set; }
    /// <summary>The last characters of the secret, so people can tell which key is stored without seeing it.</summary>
    public string? SecretHint { get; set; }
    public DateTime? SecretUpdatedUtc { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Optional labels entered by a person (Azure Resource Manager discovery is a later phase).</summary>
    public string? Subscription { get; set; }
    public string? ResourceGroup { get; set; }
    public string? Region { get; set; }
    public string? Environment { get; set; }
    /// <summary>Comma-separated custom role names allowed to use this account; empty = every role with Azure Storage rights.</summary>
    public string? AllowedRoles { get; set; }
    /// <summary>Read from Azure on the last successful test.</summary>
    public string? SkuName { get; set; }
    public string? AccountKind { get; set; }
    public bool? HierarchicalNamespace { get; set; }
    public bool? SoftDeleteEnabled { get; set; }
    public int? SoftDeleteDays { get; set; }
    public DateTime? LastCheckUtc { get; set; }
    public DateTime? LastOkUtc { get; set; }
    public string? LastError { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedUtc { get; set; }
}

/// <summary>An administrator's backup classification rule; checked before the built-in rules, lowest <see cref="Seq"/> first.</summary>
public class AzsClassRule
{
    public int Id { get; set; }
    public int Seq { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int? AccountId { get; set; }
    /// <summary>Wildcards * and ?; empty = any.</summary>
    public string? ContainerPattern { get; set; }
    public string? PathPattern { get; set; }
    /// <summary>Comma-separated extensions without dots; empty = any.</summary>
    public string? Extensions { get; set; }
    /// <summary>One of <see cref="AzsCategories"/> or "NotBackup" to leave matching files out.</summary>
    public string Category { get; set; } = "Custom";
    public string? ModifiedBy { get; set; }
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;
}

public static class AzsCategories
{
    public const string Full = "Full", Differential = "Differential", Log = "TransactionLog", Export = "DatabaseExport", App = "ApplicationBackup", Custom = "Custom", NotBackup = "NotBackup";
    public static readonly string[] All = { Full, Differential, Log, Export, App, Custom };
}

/// <summary>
/// A retention policy: which backup files it covers and how many to keep (daily/weekly/monthly/yearly, grandfather-father-son per backup set).
/// <see cref="Protect"/> = never delete matching files. The most protective answer wins when policies overlap.
/// </summary>
public class AzsPolicy
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 100;
    public int? AccountId { get; set; }
    public string? ContainerPattern { get; set; }
    public string? PathPattern { get; set; }
    public string? Extensions { get; set; }
    /// <summary>Comma-separated categories; empty = every backup category.</summary>
    public string? Categories { get; set; }
    public bool Protect { get; set; }
    public int KeepDays { get; set; } = 7;
    public int KeepWeeks { get; set; }
    public int KeepMonths { get; set; }
    public int KeepYears { get; set; }
    /// <summary>Always keep at least this many newest files of each backup set (never below 1).</summary>
    public int KeepLatest { get; set; } = 1;
    public string? ModifiedBy { get; set; }
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A scheduled storage job: an inventory scan of an account, or a cleanup of one container (dry run unless approved for deletion).</summary>
public class AzsJob
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Inventory | Cleanup</summary>
    public string Kind { get; set; } = "Cleanup";
    public int AccountId { get; set; }
    public string? Container { get; set; }
    public string? Prefix { get; set; }
    /// <summary>Cleanup selection (JSON of <c>AzsCriteria</c>).</summary>
    public string? CriteriaJson { get; set; }
    /// <summary>DryRun | Delete. Delete runs only while <see cref="ApprovedHash"/> matches.</summary>
    public string Mode { get; set; } = "DryRun";
    public int MaxDeletes { get; set; } = 500;
    public int GraceHours { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Cron { get; set; }
    public string TimeZoneId { get; set; } = "UTC";
    public string NotifyOn { get; set; } = "failure";
    public string? NotifyEmails { get; set; }
    public string? ApprovedHash { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedUtc { get; set; }
    public bool IsArchived { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedUtc { get; set; }
}

/// <summary>A run: Inventory, Preview (dry run), Cleanup (scheduled job), or Execute (deletes exactly the files of an earlier preview).</summary>
public class AzsRun
{
    public long Id { get; set; }
    public int? JobId { get; set; }
    public string Kind { get; set; } = "Preview";
    /// <summary>DryRun | Delete</summary>
    public string Mode { get; set; } = "DryRun";
    public int AccountId { get; set; }
    public string? AccountName { get; set; }
    public string? Container { get; set; }
    public string? Prefix { get; set; }
    public string? CriteriaJson { get; set; }
    /// <summary>For Execute: the preview run whose eligible files are deleted.</summary>
    public long? SourceRunId { get; set; }
    /// <summary>Bulk cleanup: the dry runs started together for many containers share this id (one confirmation deletes what they all listed).</summary>
    public string? BatchId { get; set; }
    /// <summary>Queued | Running | Succeeded | CompletedWithErrors | Failed | Skipped | Stopped</summary>
    public string Status { get; set; } = "Queued";
    public string Trigger { get; set; } = "Manual";
    /// <summary>Set while Queued/Running for runs that delete; a filtered unique index allows one per account and container.</summary>
    public string? LockKey { get; set; }
    public bool Active { get; set; } = true;
    public bool StopRequested { get; set; }
    public long Scanned { get; set; }
    public long Matched { get; set; }
    public long Eligible { get; set; }
    public long Protected { get; set; }
    public long Deleted { get; set; }
    public long Skipped { get; set; }
    public long FailedCount { get; set; }
    public long BytesScanned { get; set; }
    public long BytesEligible { get; set; }
    public long BytesReclaimed { get; set; }
    public bool Truncated { get; set; }
    /// <summary>Summary JSON (inventory aggregates or policy conflicts).</summary>
    public string? SummaryJson { get; set; }
    public string? Error { get; set; }
    public string? HangfireJobId { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public DateTime? HeartbeatUtc { get; set; }
}

/// <summary>One file of a run with what was decided and what happened. Kept files beyond a cap are counted, not stored.</summary>
public class AzsRunItem
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public string Container { get; set; } = "";
    public string BlobName { get; set; } = "";
    public long Size { get; set; }
    public DateTime? LastModifiedUtc { get; set; }
    public string? ETag { get; set; }
    public string? Category { get; set; }
    public string? SetKey { get; set; }
    /// <summary>Delete | Keep | Protected | Marked</summary>
    public string Decision { get; set; } = "Keep";
    public string? Reason { get; set; }
    /// <summary>Deleted | Skipped | Failed | null (not acted on)</summary>
    public string? Result { get; set; }
    public string? ResultNote { get; set; }
}

/// <summary>Grace period: a file first found eligible by a deleting job, deleted only after the grace time with an unchanged ETag.</summary>
public class AzsMark
{
    public long Id { get; set; }
    public int JobId { get; set; }
    public string Container { get; set; } = "";
    public string BlobName { get; set; } = "";
    public string? ETag { get; set; }
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Every storage operation (including refused and failed ones). No secrets; the application offers no way to delete these rows.</summary>
public class AzsAuditEntry
{
    public long Id { get; set; }
    public DateTime WhenUtc { get; set; } = DateTime.UtcNow;
    public string? UserName { get; set; }
    public string? Role { get; set; }
    public int? AccountId { get; set; }
    public string? AccountName { get; set; }
    public string? Container { get; set; }
    public string? BlobName { get; set; }
    public string Operation { get; set; } = "";
    public int? JobId { get; set; }
    public long? RunId { get; set; }
    public bool Success { get; set; }
    public string? Detail { get; set; }
    public string? Error { get; set; }
}
