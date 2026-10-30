using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Pages.Admin;

public sealed record AppTable(string Schema, string Name, long Rows, double SizeMb, string Purpose, string? ManageUrl);

/// <summary>Read-only view of the application's own database: where it lives and what each table stores. Nothing here changes data.</summary>
public class DatabaseModel : PageModel
{
    private readonly IConfiguration _config;
    public DatabaseModel(IConfiguration config) => _config = config;

    public string Server { get; private set; } = "";
    public string Database { get; private set; } = "";
    public string AuthMode { get; private set; } = "";
    public string? Version { get; private set; }
    public double SizeMb { get; private set; }
    public string? Recovery { get; private set; }
    public List<AppTable> Tables { get; private set; } = new();
    public string? Error { get; private set; }

    /// <summary>What each table is for and which page manages it.</summary>
    public static readonly Dictionary<string, (string Purpose, string? Url)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AppRoles"] = ("Custom roles and the permissions they grant", "/Admin/Roles"),
        ["AppUserTokens"] = ("Single-use invitation and password reset links (hashes only)", "/Admin/Users"),
        ["AppUsers"] = ("Console accounts and roles (passwords are salted hashes)", "/Admin/Users"),
        ["UserPreferences"] = ("Per-user tile order and size", "/Account"),
        ["TargetDatabases"] = ("Registered servers and databases (connection strings are encrypted)", "/Databases"),
        ["Reports"] = ("Scheduled report definitions", "/Reports"),
        ["ReportRuns"] = ("Report run history", "/Reports/History"),
        ["SmtpConfigurations"] = ("E-mail delivery settings (password encrypted)", "/Configure"),
        ["BackupSettings"] = ("Backup defaults", "/Backups/Settings"),
        ["BackupStorageAccounts"] = ("Blob storage accounts for backups (keys encrypted)", "/Backups/Settings"),
        ["BackupJobs"] = ("Scheduled backup jobs", "/Backups"),
        ["BackupRuns"] = ("Backup run history", "/Backups"),
        ["MonitorSamples"] = ("Health history behind the server charts", "/Monitor"),
        ["MonitorAlerts"] = ("Open and past alerts", "/Monitor/Alerts"),
        ["MonitorSettings"] = ("Alert thresholds, ignored databases and notification settings", "/Monitor/Settings"),
        ["MonitorAudit"] = ("Audit trail of everything run from the monitoring tools", "/Monitor/Audit"),
        ["AiSettings"] = ("AI key (encrypted), model and privacy switch", "/Monitor/Settings"),
        ["TuningRuns"] = ("AI tuning analyses", "/Monitor/Tuning"),
        ["ChangeAuditRuns"] = ("Change and delete audit reports (encrypted)", "/Monitor/Changes"),
        ["DbaActionRuns"] = ("DBA toolbox and Agent job actions that were run", "/Monitor/Audit"),
        ["InsightRuns"] = ("Data quality scans and performance advisor reviews", "/Insights"),
        ["DataQualityRules"] = ("Your data quality rules", "/Insights/Quality"),
        ["DataProtectionKeys"] = ("Encryption keys for stored secrets: do not delete", null),
    };

    public async Task OnGetAsync()
    {
        var cs = _config.GetConnectionString("SchedulerDb") ?? "";
        try
        {
            var b = new SqlConnectionStringBuilder(cs);
            Server = b.DataSource; Database = b.InitialCatalog;
            AuthMode = b.IntegratedSecurity ? "Windows authentication" : $"SQL login '{b.UserID}'";
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync(HttpContext.RequestAborted);
            var info = await SqlRunner.RunAsync(conn, """
                SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)) + N' ' + CAST(SERVERPROPERTY('Edition') AS nvarchar(100)),
                       (SELECT CAST(SUM(size) * 8 / 1024.0 AS decimal(18,1)) FROM sys.database_files),
                       (SELECT recovery_model_desc FROM sys.databases WHERE name = DB_NAME());
                """, null, 20, 1, HttpContext.RequestAborted);
            var r = info[0].Rows[0];
            Version = r[0]?.ToString(); SizeMb = Convert.ToDouble(r[1] ?? 0); Recovery = r[2]?.ToString();
            var t = await SqlRunner.RunAsync(conn, """
                SELECT s.name, t.name, SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END),
                       CAST(SUM(ps.reserved_page_count) * 8 / 1024.0 AS decimal(18,2))
                FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
                JOIN sys.dm_db_partition_stats ps ON ps.object_id = t.object_id
                WHERE s.name IN (N'rpt', N'HangFire') GROUP BY s.name, t.name ORDER BY s.name, t.name;
                """, null, 20, 500, HttpContext.RequestAborted);
            foreach (var row in t[0].Rows)
            {
                var schema = row[0]!.ToString()!; var name = row[1]!.ToString()!;
                Known.TryGetValue(name, out var k);
                Tables.Add(new AppTable(schema, name, Convert.ToInt64(row[2] ?? 0), Convert.ToDouble(row[3] ?? 0),
                    schema == "HangFire" ? "Background job storage (Hangfire)" : k.Purpose ?? "Application data", k.Url));
            }
        }
        catch (Exception ex) { Error = MonitorService.FriendlyError(ex); }
    }
}
