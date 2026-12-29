namespace ReportScheduler.Data;

/// <summary>An Azure SQL database that reports can run against.</summary>
public class TargetDatabase
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>Connection string encrypted with ASP.NET Core Data Protection. Never stored in plain text.</summary>
    public string ConnectionStringProtected { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Show this server on the Monitoring tiles and poll it for health.</summary>
    public bool MonitorEnabled { get; set; }
    /// <summary>Free-text tile group: Production, Staging, Development ... Used to build the "Production servers" tile.</summary>
    public string? MonitorGroup { get; set; }
    /// <summary>Network the server is reached through (for example "EST" or "CST" for a VPN, "Azure"). Detected from the server's time zone unless set by hand.</summary>
    public string? NetworkZone { get; set; }
    /// <summary>True while <see cref="NetworkZone"/> is the detected value; false once someone set it by hand (detection never overrides that).</summary>
    public bool NetworkZoneAuto { get; set; } = true;
    /// <summary>The time zone the server reported on its last successful poll ("Eastern Standard Time", "UTC-05:00").</summary>
    public string? ServerTimeZone { get; set; }
    /// <summary>Admin gate: when false the query console, session kill and AI "Apply" refuse to change anything on this server.</summary>
    public bool AllowChanges { get; set; }

    /// <summary>The last connection check (Databases → Connection check): when, whether it worked, how long it took and the message.</summary>
    public DateTime? LastCheckUtc { get; set; }
    public bool? LastCheckOk { get; set; }
    public int? LastCheckMs { get; set; }
    public string? LastCheckMessage { get; set; }
}

/// <summary>Scheduler-wide SMTP configuration. The password/API key is stored encrypted.</summary>
public class SmtpConfiguration
{
    public int Id { get; set; }

    /// <summary>Smtp | SendGridApi. With SendGridApi only <see cref="PasswordProtected"/> (the API key) is used.</summary>
    public string Provider { get; set; } = "Smtp";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string Security { get; set; } = "StartTls";
    public string? Username { get; set; }
    public string? PasswordProtected { get; set; }
    public string FromAddress { get; set; } = "";
    public string FromName { get; set; } = "Report Scheduler";

    /// <summary>Optional address that receives an email when a report fails.</summary>
    public string? FailureNotificationEmail { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A scheduled report: a query, a schedule, and who gets the email.</summary>
public class ReportDefinition
{
    public int Id { get; set; }
    public string Name { get; set; } = "";

    public int TargetDatabaseId { get; set; }
    public TargetDatabase? TargetDatabase { get; set; }

    /// <summary>SELECT statement(s) or EXEC of a stored procedure. Each result set becomes a table / sheet.</summary>
    public string SqlQuery { get; set; } = "";

    /// <summary>Cron expression (5 fields, or 6 with seconds). Evaluated in <see cref="TimeZoneId"/>.</summary>
    public string CronExpression { get; set; } = "0 9 * * *";
    public string TimeZoneId { get; set; } = "India Standard Time";

    /// <summary>Recipients separated by ; or , or new lines.</summary>
    public string Recipients { get; set; } = "";
    public string? Cc { get; set; }

    /// <summary>Supports tokens: {ReportName} {Database} {Date} {DateTime} {RowCount}</summary>
    public string Subject { get; set; } = "{ReportName} - {Date}";

    /// <summary>Optional HTML/text shown above the results in the email.</summary>
    public string? BodyIntro { get; set; }

    public bool IncludeHtmlTable { get; set; } = true;
    public bool AttachExcel { get; set; } = true;
    public bool AttachCsv { get; set; }
    public bool SkipIfEmpty { get; set; }

    public int CommandTimeoutSeconds { get; set; } = 300;
    public bool IsEnabled { get; set; } = true;

    public DateTime? LastRunUtc { get; set; }
    public string? LastStatus { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>History row written for every execution (scheduled or manual).</summary>
public class ReportRun
{
    public long Id { get; set; }
    public int ReportId { get; set; }
    public ReportDefinition? Report { get; set; }
    public DateTime StartedUtc { get; set; }
    public int DurationMs { get; set; }
    public int RowsReturned { get; set; }
    public string Status { get; set; } = "";   // Success | Failed | Skipped
    public string? TriggeredBy { get; set; }
    public string? Error { get; set; }
}

/// <summary>Scheduler-wide settings for database backups: blob storage target and Azure management credentials. Secrets are stored encrypted.</summary>
public class BackupSettings
{
    public int Id { get; set; }

    /// <summary>Azure Storage connection string (encrypted). Used to write/list blobs and to mint download links.</summary>
    public string? StorageConnectionProtected { get; set; }
    public string Container { get; set; } = "db-backups";
    /// <summary>Lifetime of the download link emailed after a backup.</summary>
    public int LinkExpiryHours { get; set; } = 72;

    // Only needed for BACPAC export of Azure SQL Database (Azure Resource Manager export API).
    public string? TenantId { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecretProtected { get; set; }
    public string? SubscriptionId { get; set; }
    public string? ResourceGroup { get; set; }

    /// <summary>
    /// Connection string (encrypted) of a real SQL Server / Managed Instance used as a scratch server to turn a BACPAC into a native .bak
    /// (Azure SQL Database cannot create .bak itself).
    /// </summary>
    public string? StagingConnectionProtected { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public static class BackupModes
{
    /// <summary>Azure SQL Managed Instance / SQL Server: native BACKUP DATABASE ... TO URL WITH COPY_ONLY (a real .bak).</summary>
    public const string CopyOnlyBak = "CopyOnlyBak";
    /// <summary>Azure SQL Database: BACPAC export through the Azure Resource Manager API (Azure SQL Database cannot create .bak).</summary>
    public const string Bacpac = "Bacpac";
    /// <summary>Azure SQL Database: BACPAC exported by this app straight from the database (SQL login only, no Azure tenant / service principal), then uploaded to Blob Storage.</summary>
    public const string BacpacDirect = "BacpacDirect";
    /// <summary>Azure SQL Database → BACPAC → temporary restore on a staging SQL Server → native COPY_ONLY .bak in Blob Storage.</summary>
    public const string BakViaStaging = "BakViaStaging";

    public static bool IsBak(string mode) => mode is CopyOnlyBak or BakViaStaging;

    public static string Label(string mode) => mode switch
    {
        CopyOnlyBak => ".bak (COPY_ONLY)",
        BakViaStaging => ".bak via staging server",
        BacpacDirect => ".bacpac (direct)",
        _ => ".bacpac"
    };
}

/// <summary>A scheduled backup: which database, how, when, and who gets the download link.</summary>
public class BackupJobDefinition
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int TargetDatabaseId { get; set; }
    public TargetDatabase? TargetDatabase { get; set; }

    /// <summary>CopyOnlyBak | Bacpac</summary>
    public string Mode { get; set; } = BackupModes.Bacpac;
    /// <summary>Which database on the server to back up. Null = the database named in the connection string.</summary>
    public string? DatabaseName { get; set; }

    /// <summary>Where the backup file is written. Null = the first storage account.</summary>
    public int? StorageAccountId { get; set; }
    public BackupStorageAccount? StorageAccount { get; set; }

    /// <summary>True for a one-off backup started from "Back up now" (never scheduled).</summary>
    public bool IsOneTime { get; set; }

    /// <summary>Virtual folder inside the container, e.g. "sales/".</summary>
    public string? BlobFolder { get; set; }

    public string CronExpression { get; set; } = "0 2 * * *";
    public string TimeZoneId { get; set; } = "India Standard Time";
    public string Recipients { get; set; } = "";
    public string? Cc { get; set; }
    public string Subject { get; set; } = "Backup completed: {Database} - {Date}";
    public int TimeoutMinutes { get; set; } = 240;
    public bool IsEnabled { get; set; } = true;

    public DateTime? LastRunUtc { get; set; }
    public string? LastStatus { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class BackupRun
{
    public long Id { get; set; }
    public int JobId { get; set; }
    public BackupJobDefinition? Job { get; set; }
    public DateTime StartedUtc { get; set; }
    public int DurationMs { get; set; }
    public string Status { get; set; } = "";   // Success | Failed
    public string? DatabaseName { get; set; }
    public string? BlobName { get; set; }
    public long? SizeBytes { get; set; }
    /// <summary>Size of the source database when the run started (drives the time estimate).</summary>
    public long? DatabaseSizeBytes { get; set; }
    /// <summary>Estimated total duration, shown as progress while Status = Running.</summary>
    public long? EstimatedMs { get; set; }
    /// <summary>What the run is doing right now (shown while Status = Running).</summary>
    public string? Phase { get; set; }
    /// <summary>The Hangfire job executing this run, so the console can tell a live run from one whose process died.</summary>
    public string? HangfireJobId { get; set; }
    public string? TriggeredBy { get; set; }
    public string? Error { get; set; }
}

/// <summary>A named Azure Blob Storage destination for backups. The connection string is stored encrypted.</summary>
public class BackupStorageAccount
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string ConnectionProtected { get; set; } = "";
    public string Container { get; set; } = "db-backups";
    /// <summary>Lifetime of the download link emailed after a backup.</summary>
    public int LinkExpiryHours { get; set; } = 72;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Every statement the Monitoring module ran that could change something (and every console run), for accountability.</summary>
public class MonitorAuditEntry
{
    public long Id { get; set; }
    public DateTime WhenUtc { get; set; } = DateTime.UtcNow;
    public string? UserName { get; set; }
    public int? TargetId { get; set; }
    public string? TargetName { get; set; }
    public string? DatabaseName { get; set; }
    /// <summary>Console | ConsoleWrite | KillSession | AiApply | AiAnalyze</summary>
    public string Action { get; set; } = "";
    public string? Statement { get; set; }
    public bool Success { get; set; }
    public int DurationMs { get; set; }
    public string? Detail { get; set; }
}

/// <summary>One execution of a DBA toolbox action (backup, CHECKDB, index maintenance ...). Runs as a background job so closing the browser never stops it.</summary>
public class DbaActionRun
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string TargetName { get; set; } = "";
    public string ActionKey { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? DatabaseName { get; set; }
    public string Sql { get; set; } = "";
    /// <summary>Queued | Running | Succeeded | Failed</summary>
    public string Status { get; set; } = "Queued";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public int DurationMs { get; set; }
    /// <summary>Server messages (DBCC output, PRINT, row counts), one per line.</summary>
    public string? Messages { get; set; }
    /// <summary>Result sets as JSON, capped.</summary>
    public string? ResultJson { get; set; }
    public string? Error { get; set; }
    public string? TriggeredBy { get; set; }
    /// <summary>Passwords of the action (Data Protection encrypted JSON), kept only between queueing and the job using them; then null.</summary>
    public string? SecretsProtected { get; set; }
}
/// <summary>One health sample of one monitored server (written every poll, kept for <c>Monitor:RetentionDays</c>). Drives the charts.</summary>
public class MonitorSample
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public DateTime SampledUtc { get; set; }
    /// <summary>0 ok, 1 warn, 2 crit, 3 offline</summary>
    public byte State { get; set; }
    public double? Cpu { get; set; }
    /// <summary>SQL Server memory used vs target (on-prem) or memory % of the limit (Azure SQL Database).</summary>
    public double? Memory { get; set; }
    public double? OsMemUsed { get; set; }
    public double? DataIo { get; set; }
    public double? LogWrite { get; set; }
    public double? Worker { get; set; }
    public double? MinDiskFree { get; set; }
    public double? LogUsed { get; set; }
    public double? BatchReqSec { get; set; }
    public int? Ple { get; set; }
    public int? Sessions { get; set; }
    public int? Active { get; set; }
    public int? Blocked { get; set; }
    public int? LongestSec { get; set; }
    public int? Connections { get; set; }
    public int? Deadlocks { get; set; }
    public int PollMs { get; set; }
}

/// <summary>An alert about a monitored server. Opens when a condition holds for several polls, resolves by itself when it stops.</summary>
public class MonitorAlert
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string TargetName { get; set; } = "";
    /// <summary>cpu | memory | disk | blocking | longrunning | opentran | log | io | backup | jobs | database | deadlock | offline | limited</summary>
    public string Kind { get; set; } = "";
    /// <summary>Distinguishes several alerts of one kind on one server (a volume, a database).</summary>
    public string AlertKey { get; set; } = "";
    /// <summary>warn | crit</summary>
    public string Severity { get; set; } = "warn";
    public string Title { get; set; } = "";
    public string? Detail { get; set; }
    public double? Value { get; set; }
    public DateTime OpenedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ClosedUtc { get; set; }
    public int Occurrences { get; set; } = 1;
    public string? AckedBy { get; set; }
    public DateTime? AckedUtc { get; set; }
    /// <summary>Dismissed by a person ("Clear"): hidden from the lists, the bell and the pop-ups while the condition lasts; the row closes by itself when it ends.</summary>
    public string? ClearedBy { get; set; }
    public DateTime? ClearedUtc { get; set; }
    public bool Notified { get; set; }
    public bool ResolvedNotified { get; set; }
    /// <summary>What a DBA needs to act: what is wrong, which databases/sessions, why it matters and the steps with their T-SQL (JSON, see AlertEvidence).</summary>
    public string? EvidenceJson { get; set; }
}

/// <summary>Small settings blobs (JSON), for example the alert thresholds edited on the Monitoring settings page.</summary>
public class MonitorSettingRow
{
    public int Id { get; set; }
    public string Json { get; set; } = "{}";
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
/// <summary>One "who changed / deleted what" audit of one database over a time range. The report holds deleted row values, so it is stored encrypted.</summary>
public class ChangeAuditRun
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string TargetName { get; set; } = "";
    public string? DatabaseName { get; set; }
    /// <summary>Range start / end in the server's local time.</summary>
    public DateTime FromTime { get; set; }
    public DateTime ToTime { get; set; }
    public string? OptionsJson { get; set; }
    /// <summary>Queued | Running | Completed | Failed</summary>
    public string Status { get; set; } = "Queued";
    public string? Summary { get; set; }
    /// <summary>The whole report as JSON, encrypted with Data Protection.</summary>
    public string? ReportProtected { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; set; }
    public string? TriggeredBy { get; set; }
}

/// <summary>Anthropic (Claude) settings for AI performance tuning. The API key is stored encrypted.</summary>
public class AiSettings
{
    public int Id { get; set; }
    public string? ApiKeyProtected { get; set; }
    public string Model { get; set; } = "claude-sonnet-5-5";
    /// <summary>Anthropic workspace id (wrkspc_...). Needed only when the API key is not scoped to one workspace: Anthropic then requires the anthropic-workspace-id header.</summary>
    public string? WorkspaceId { get; set; }
    /// <summary>Replace string and numeric literals in query text with placeholders before anything leaves this server.</summary>
    public bool RedactLiterals { get; set; } = true;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Which service answers: anthropic | gemini | openai (null = anthropic, as before 2026-12-29).</summary>
    public string? Provider { get; set; }
    /// <summary>Google Gemini API key (AI Studio), encrypted with Data Protection.</summary>
    public string? GeminiKeyProtected { get; set; }
    public string? GeminiModel { get; set; }
    /// <summary>OpenAI API key, encrypted with Data Protection.</summary>
    public string? OpenAiKeyProtected { get; set; }
    public string? OpenAiModel { get; set; }
}

/// <summary>Site24x7 connection (singleton row). The client secret and refresh token are stored encrypted.</summary>
public class Site24x7Settings
{
    public int Id { get; set; } = 1;
    public string DataCenter { get; set; } = "us";
    public string? ClientId { get; set; }
    public string? ClientSecretProtected { get; set; }
    public string? RefreshTokenProtected { get; set; }
    public bool Enabled { get; set; }
    public int PollMinutes { get; set; } = 60;
    /// <summary>Site24x7 period constant (1 = last 24 hours).</summary>
    public int Period { get; set; } = 1;
    public string? ReportEmails { get; set; }
    public bool EmailDaily { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One collected Site24x7 report (monitors, status, availability) stored as JSON, so history and exports work without calling Site24x7 again.</summary>
public class Site24x7Snapshot
{
    public long Id { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
    public int Period { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public int MonitorCount { get; set; }
    public int DownCount { get; set; }
    public double? AvgAvailability { get; set; }
    public string? Json { get; set; }
}

/// <summary>VishAI settings (singleton row): the assistant's name, the organisation it serves and the owner's house rules.</summary>
public class VishAiSettings
{
    public int Id { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "VishAI";
    public string Organisation { get; set; } = "the organisation";
    public string? Instructions { get; set; }
    /// <summary>Allow answers to search the web (needs web search enabled for the Anthropic organisation).</summary>
    public bool WebSearch { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One thing VishAI has learned: a note, a web page or an uploaded text file. The full text is kept so it can be re-chunked and shown.</summary>
public class VishAiDocument
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    /// <summary>note | url | file | answer</summary>
    public string Kind { get; set; } = "note";
    public string? Url { get; set; }
    public string Text { get; set; } = "";
    public int ChunkCount { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class VishAiChunk
{
    public long Id { get; set; }
    public long DocumentId { get; set; }
    public int Ordinal { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>A short fact the owner told VishAI to remember ("the billing server is ACL-417"). Always part of its context.</summary>
public class VishAiMemory
{
    public long Id { get; set; }
    public string Text { get; set; } = "";
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public class VishAiConversation
{
    public long Id { get; set; }
    public string UserName { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class VishAiMessage
{
    public long Id { get; set; }
    public long ConversationId { get; set; }
    /// <summary>user | assistant</summary>
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    public string? SourcesJson { get; set; }
    public bool UsedWeb { get; set; }
    /// <summary>+1 helpful, -1 not helpful</summary>
    public int? Rating { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One AI analysis of one database: the evidence summary, the recommendations (JSON) and their apply status.</summary>
public class TuningRun
{
    public long Id { get; set; }
    public int TargetId { get; set; }
    public string TargetName { get; set; } = "";
    public string? DatabaseName { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Running | Completed | Failed</summary>
    public string Status { get; set; } = "Running";
    public string? Summary { get; set; }
    public string? RecommendationsJson { get; set; }
    public string? Error { get; set; }
    public string? Model { get; set; }
    public string? TriggeredBy { get; set; }
}



/// <summary>One stored run of a rule-based insight module (data quality scan or performance advisor review). Results are JSON.</summary>
public class InsightRun
{
    public long Id { get; set; }
    /// <summary>quality | advisor</summary>
    public string Kind { get; set; } = "";
    public int TargetId { get; set; }
    public string TargetName { get; set; } = "";
    public string? DatabaseName { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Queued | Running | Completed | Failed</summary>
    public string Status { get; set; } = "Queued";
    /// <summary>0-100, higher is healthier.</summary>
    public int? Score { get; set; }
    public string? Summary { get; set; }
    public string? ResultJson { get; set; }
    public string? Error { get; set; }
    public int DurationMs { get; set; }
    public string? TriggeredBy { get; set; }
}

/// <summary>A user-defined data quality rule: a read-only query whose row count (or single numeric value) is the number of violations.</summary>
public class DataQualityRule
{
    public int Id { get; set; }
    public int TargetId { get; set; }
    public string? DatabaseName { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Sql { get; set; } = "";
    /// <summary>crit | warn | info</summary>
    public string Severity { get; set; } = "warn";
    /// <summary>The rule passes while violations are at or below this number.</summary>
    public long MaxViolations { get; set; }
    public bool Enabled { get; set; } = true;
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastRunUtc { get; set; }
    public long? LastViolations { get; set; }
    public string? LastError { get; set; }
}


/// <summary>A person who can sign in to the console. The password is stored only as a salted PBKDF2 hash.</summary>
public class AppUser
{
    public int Id { get; set; }
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Email { get; set; }
    public string PasswordHash { get; set; } = "";
    /// <summary>Admin | Viewer</summary>
    public string Role { get; set; } = "Viewer";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
    public DateTime? LastLoginUtc { get; set; }
    public int FailedLogins { get; set; }
    public DateTime? LockedUntilUtc { get; set; }
    /// <summary>Changes whenever the password, role or status changes; a sign-in cookie carrying an older stamp is rejected, so those changes end every other session.</summary>
    public string? SecurityStamp { get; set; }
}

/// <summary>A custom role: a named set of permissions (see Permissions). Admin, Operator and Viewer are built in and not stored here.</summary>
public class AppRole
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Comma-separated permission keys.</summary>
    public string Permissions { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
}

/// <summary>A single-use link token (invitation or password reset). Only the SHA-256 of the token is stored.</summary>
public class AppUserToken
{
    public long Id { get; set; }
    public int UserId { get; set; }
    public string TokenHash { get; set; } = "";
    /// <summary>invite | reset</summary>
    public string Purpose { get; set; } = "reset";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresUtc { get; set; }
    public DateTime? UsedUtc { get; set; }
}

/// <summary>Per-user UI settings (tile order and size, filters...) stored as JSON, so they follow the person to any browser.</summary>
public class UserPreference
{
    public long Id { get; set; }
    public string UserName { get; set; } = "";
    public string Key { get; set; } = "";
    public string Json { get; set; } = "";
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One row of the Server Vault: where a server is and how to sign in. The password is encrypted with Data Protection and only ever shown by an explicit, audited "reveal".</summary>
public class VaultServer
{
    public int Id { get; set; }
    /// <summary>The credential sheet (tab) the server is listed on: "9x", "10x" or any label an administrator chooses.</summary>
    public string Sheet { get; set; } = "9x";
    public string Name { get; set; } = "";
    /// <summary>Host, optionally with an instance or port ("sql01\INST", "sql01,1433").</summary>
    public string Host { get; set; } = "";
    public string? DatabaseName { get; set; }
    public string? UserName { get; set; }
    public string? PasswordProtected { get; set; }
    public string? Environment { get; set; }
    public string? Notes { get; set; }
    /// <summary>Same gate as on registered servers: writes from the Query window are refused unless this is on.</summary>
    public bool AllowChanges { get; set; }
    public bool TrustCert { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
}

/// <summary>Who besides the administrators may open the Server Vault and the Query window, and for which sheets. One row per user.</summary>
public class VaultGrant
{
    public int Id { get; set; }
    public string UserName { get; set; } = "";
    public bool CanRun { get; set; }
    public bool CanReveal { get; set; }
    /// <summary>Comma separated sheet names this person may see; empty means every sheet.</summary>
    public string? Sheets { get; set; }
    public string? GrantedBy { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A tab of the Query Toolkit's library (for example "Query library", "Znode scripts", "Knox"). Administrators can add, rename and remove them.</summary>
public class ToolkitTab
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>"library" is the built-in query library tab (it can be renamed, never removed); "custom" tabs are created by an administrator or by an import.</summary>
    public string Kind { get; set; } = "custom";
    public int Sort { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? CreatedBy { get; set; }
}

/// <summary>A script or reference link kept in a Toolkit tab, added by hand or imported from a spreadsheet.</summary>
public class ToolkitQuery
{
    public int Id { get; set; }
    public int TabId { get; set; }
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? Sql { get; set; }
    /// <summary>An http(s) address for a reference entry (a document, a shared drive file). Never run or fetched by the application.</summary>
    public string? Url { get; set; }
    public string Scope { get; set; } = "any";
    public string? Source { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
}

/// <summary>A decision a DBA made about repeated values in one database, kept so the next scan respects it: a column that may repeat, a table to skip, or a declared key.</summary>
public class DataQualityKeyHint
{
    public int Id { get; set; }
    public int TargetId { get; set; }
    public string? DatabaseName { get; set; }
    /// <summary>schema.table</summary>
    public string TableName { get; set; } = "";
    public string? ColumnName { get; set; }
    /// <summary>ignore (this column or, with no column, the whole table) | key (KeyColumns identify a row)</summary>
    public string Mode { get; set; } = "ignore";
    /// <summary>Comma separated, for Mode = key.</summary>
    public string? KeyColumns { get; set; }
    public string? Note { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A saved migration module: which tables belong together and how their rows are matched (by business key, not by Id). The JSON is a <c>MigrationModuleDef</c>.</summary>
public class MigrationModule
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string DefinitionJson { get; set; } = "{}";
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A connection saved for the migration tool (any SQL Server, Azure SQL or Managed Instance). The whole connection string is encrypted; it is never sent back to the browser.</summary>
public class MigrationConnection
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Protected { get; set; } = "";
    /// <summary>Safe summary for lists: host, database, login type. No secret in it.</summary>
    public string Summary { get; set; } = "";
    public string? Note { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Guardrails: a saved connection is only written to when an administrator ticked this (off by default).</summary>
    public bool AllowChanges { get; set; }
}

/// <summary>Application-wide guardrail settings (one row, Id 1): the "Lock all changes" switch and the protected audit-chain key.</summary>
public class GuardSettingsRow
{
    public int Id { get; set; }
    public bool ChangesLocked { get; set; }
    public string? LockReason { get; set; }
    public string? LockedBy { get; set; }
    public DateTime? LockedUtc { get; set; }
    /// <summary>Random key for the audit hash chain, protected with Data Protection (used when Guard:AuditKey is not configured).</summary>
    public string? AuditKeyProtected { get; set; }
}

/// <summary>Production label of a target (m:N / v:N / c:N). No row = the safe default (production; a vault entry follows its Environment text).</summary>
public class GuardTargetLabel
{
    public string Ref { get; set; } = "";
    public bool Production { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class MigrationPlanRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string PlanJson { get; set; } = "{}";
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One execution of a plan. The plan is copied into the run, so changing a saved plan never changes a run that was approved.</summary>
public class MigrationRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string PlanName { get; set; } = "";
    public string PlanJson { get; set; } = "{}";
    public string PlanHash { get; set; } = "";
    public string Mode { get; set; } = "direct";
    public bool DryRun { get; set; }
    /// <summary>draft, preflighted, approved, queued, running, completed, failed, cancelled</summary>
    public string State { get; set; } = "draft";
    public string? CreatedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedUtc { get; set; }
    public string? ApprovedHash { get; set; }
    public bool AllowDeletes { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public bool CancelRequested { get; set; }
    public string? Error { get; set; }
    public string? ReportJson { get; set; }
    public string? PreflightJson { get; set; }
    public string? ScriptDir { get; set; }
    public string? JobId { get; set; }
    /// <summary>The attempt that owns the run. A new attempt takes a new id; an older worker whose id no longer matches is fenced off and may not commit or checkpoint.</summary>
    public Guid? LeaseId { get; set; }
    /// <summary>The owning worker is alive (written every 15 s). Null after a clean host shutdown, so the re-queued job can take over at once.</summary>
    public DateTime? HeartbeatUtc { get; set; }
    /// <summary>The last committed checkpoint (real progress), separate from the heartbeat: a long batch is alive without progress.</summary>
    public DateTime? ProgressUtc { get; set; }
    public int Attempt { get; set; }
    /// <summary>What the next attempt is for: start, retry-failed, resume, force (shown in the attempt history).</summary>
    public string? PendingKind { get; set; }
    public string? PendingBy { get; set; }
    public DateTime? CancelRequestedUtc { get; set; }
}

/// <summary>One attempt of a run (first start, retry of a failed step, resume, take-over): who, when, where it stopped and how it ended.</summary>
public class MigrationRunAttempt
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public int AttemptNo { get; set; }
    public string Kind { get; set; } = "start";
    public Guid LeaseId { get; set; }
    public string? StartedBy { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedUtc { get; set; }
    /// <summary>running, completed, failed, cancelled, interrupted, fenced</summary>
    public string Outcome { get; set; } = "running";
    public string? FailedTable { get; set; }
    public int? FailedBatch { get; set; }
    public string? ErrorKind { get; set; }
    public string? Error { get; set; }
    /// <summary>Where the work stood when the attempt began, e.g. "3 of 4 table(s) done; dbo.C after batch 3".</summary>
    public string? Checkpoint { get; set; }
}

public class MigrationRunTable
{
    public int Id { get; set; }
    public Guid RunId { get; set; }
    public string TableName { get; set; } = "";
    /// <summary>pending, running, done, failed, skipped</summary>
    public string State { get; set; } = "pending";
    public long RowsRead { get; set; }
    public long RowsInserted { get; set; }
    public long RowsUpdated { get; set; }
    public long RowsSkipped { get; set; }
    public long RowsDeleted { get; set; }
    public int Batches { get; set; }
    public int Retries { get; set; }
    public string? LastKeyJson { get; set; }
    public string? UpperBound { get; set; }
    public string? LowerBound { get; set; }
    public long? TotalRows { get; set; }
    public int BatchSize { get; set; }
    public string? Error { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    /// <summary>The batch being written when the run stopped (its checkpoint was not saved): reconciled against the destination before it is retried.</summary>
    public int? InFlightBatch { get; set; }
    public string? InFlightToJson { get; set; }
    public int? FailedBatch { get; set; }
    /// <summary>timeout, connection, permission, data, schema, plan-changed, other: tells the person what to fix.</summary>
    public string? ErrorKind { get; set; }
    public DateTime? LastProgressUtc { get; set; }
    /// <summary>Hash of the table's column mapping, keys and apply statement when its first batch ran; a different hash on resume means the plan or schema changed.</summary>
    public string? JobHash { get; set; }
}

public class MigrationRunLog
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public string Level { get; set; } = "info";
    public string? TableName { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>Where the last incremental run for a pair of databases and a table stopped, so the next run starts there.</summary>
public class MigrationWatermark
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public string TableName { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A relationship the ETL Studio may follow that is not (only) a declared foreign key: approved by a person, or rejected so it is never proposed again. Scope is the source database name.</summary>
public class EtlRelationship
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public string ChildTable { get; set; } = "";
    public string ChildColumns { get; set; } = "";
    public string ParentTable { get; set; } = "";
    public string ParentColumns { get; set; } = "";
    /// <summary>approved, rejected</summary>
    public string Status { get; set; } = "approved";
    /// <summary>ownership (the child belongs to the parent: follow it down), reference (only the referenced parent row is needed), audit (CreatedBy-style: not followed unless a foreign key forces it)</summary>
    public string Kind { get; set; } = "ownership";
    public string? Note { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime DecidedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>The business key a person approved for a table (used to match rows across databases instead of the Id).</summary>
public class EtlKeyProfile
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public string TableName { get; set; } = "";
    public string Columns { get; set; } = "";
    public string? DecidedBy { get; set; }
    public DateTime DecidedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A reusable table and column mapping (for example Znode 9x to 10x), stored as JSON.</summary>
public class EtlMappingProfile
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string ProfileJson { get; set; } = "{}";
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class EtlVerificationRun
{
    public int Id { get; set; }
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public string Mode { get; set; } = "metadata";
    public int Tables { get; set; }
    public int Mismatches { get; set; }
    public string ResultJson { get; set; } = "{}";
    public string? RunBy { get; set; }
    public DateTime RunUtc { get; set; } = DateTime.UtcNow;
}

public class EtlCsvImport
{
    public int Id { get; set; }
    public string FileName { get; set; } = "";
    public long FileBytes { get; set; }
    public string FileSha256 { get; set; } = "";
    public string Destination { get; set; } = "";
    public string TableName { get; set; } = "";
    /// <summary>validated, imported, failed, cancelled</summary>
    public string State { get; set; } = "validated";
    public long TotalRows { get; set; }
    public long ValidRows { get; set; }
    public long RejectedRows { get; set; }
    public long InsertedRows { get; set; }
    public long FailedRows { get; set; }
    public long? DestinationCount { get; set; }
    public int DurationMs { get; set; }
    public string SecurityResult { get; set; } = "";
    public string? ResultJson { get; set; }
    public string? TempPath { get; set; }
    public string? ImportedBy { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A saved migration plan that runs on a schedule. The approval is stored with the plan hash: if the plan changes, scheduled runs stop until someone approves again.</summary>
public class EtlSchedule
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int PlanId { get; set; }
    public string Cron { get; set; } = "0 2 * * *";
    public string TimeZoneId { get; set; } = "UTC";
    public bool Enabled { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedUtc { get; set; }
    public string? ApprovedHash { get; set; }
    public Guid? LastRunId { get; set; }
    public DateTime? LastRunUtc { get; set; }
    public string? LastState { get; set; }
}

/// <summary>ETL Studio settings (one row): safe defaults for new migrations and the CSV policy, as JSON.</summary>
public class EtlSetting
{
    public int Id { get; set; }
    public string SettingsJson { get; set; } = "{}";
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
