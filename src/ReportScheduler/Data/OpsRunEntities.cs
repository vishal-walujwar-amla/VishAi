namespace ReportScheduler.Data;

/// <summary>
/// One maintenance scan of the fleet: backups (from msdb), fragmented indexes, missing indexes and stale statistics per database. Read-only;
/// the result holds object and column names only, never data. Shown on the Command center.
/// </summary>
public class MaintenanceScan
{
    public long Id { get; set; }
    /// <summary>Queued | Running | Succeeded | CompletedWithErrors | Failed</summary>
    public string Status { get; set; } = "Queued";
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    /// <summary>Comma-separated server ids, or empty for every registered server.</summary>
    public string? Scope { get; set; }
    public int Done { get; set; }
    public int Total { get; set; }
    public string? ResultJson { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// A security investigation of one or more databases run in the background, then e-mailed. The reports are stored encrypted (Data Protection):
/// they hold statement text and login names.
/// </summary>
public class InvestigationRun
{
    public long Id { get; set; }
    /// <summary>Queued | Running | Succeeded | CompletedWithErrors | Failed</summary>
    public string Status { get; set; } = "Queued";
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    /// <summary>JSON list of {targetId, database}.</summary>
    public string TargetsJson { get; set; } = "[]";
    public DateTime FromTime { get; set; }
    public DateTime ToTime { get; set; }
    public string? KeywordsJson { get; set; }
    public bool ScanData { get; set; } = true;
    /// <summary>Also queue the transaction-log data audit for each database.</summary>
    public bool DataAudit { get; set; }
    /// <summary>Recipients, separated by ";". Empty = not e-mailed.</summary>
    public string? EmailTo { get; set; }
    public string? EmailStatus { get; set; }
    public int Done { get; set; }
    public int Total { get; set; }
    /// <summary>One line per database: verdict and counts (no statement text).</summary>
    public string? Summary { get; set; }
    public string? ReportProtected { get; set; }
    public string? Error { get; set; }
}
