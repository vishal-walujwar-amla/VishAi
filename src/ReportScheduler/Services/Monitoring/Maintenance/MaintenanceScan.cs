using System.Collections.Concurrent;
using System.Text.Json;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Actions;
using ReportScheduler.Services.Monitoring.Alerts;

namespace ReportScheduler.Services.Monitoring.Maintenance;

public sealed record FragRow(string Schema, string Table, string Index, double Pct, long Pages, string Action);
public sealed record MissingRow(string Schema, string Table, string Keys, string? Include, double Impact, long Uses, double Score, DateTime? LastSeek);
public sealed record StatRow(string Schema, string Table, string Stat, DateTime? LastUpdated, long Rows, long Modified, double Pct);
public sealed record BackupInfo(DateTime? Full, DateTime? Diff, DateTime? Log, string Recovery, int Severity, string Text);

/// <summary>What the scan found in one database. Names only, never data.</summary>
public sealed class DbMaintenance
{
    public int TargetId { get; set; }
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public string Platform { get; set; } = "";
    public string? Error { get; set; }
    public BackupInfo? Backup { get; set; }
    public int FragCount { get; set; }
    public List<FragRow> Frag { get; set; } = new();
    public int MissingCount { get; set; }
    public List<MissingRow> Missing { get; set; } = new();
    public int StatsCount { get; set; }
    public List<StatRow> Stats { get; set; } = new();
}

public sealed class ServerMaintenance
{
    public int TargetId { get; set; }
    public string Server { get; set; } = "";
    public string Platform { get; set; } = "";
    public int Databases { get; set; }
    public string? Error { get; set; }
    public string? Note { get; set; }
}

public sealed class MaintenanceResult
{
    public List<ServerMaintenance> Servers { get; set; } = new();
    public List<DbMaintenance> Databases { get; set; } = new();
}

/// <summary>
/// Read-only scan of every database on the chosen servers: backup cadence (msdb, judged by <see cref="BackupCadence"/>), fragmented indexes
/// (<c>dm_db_index_physical_stats</c> LIMITED, 1000+ pages, 5%+), missing indexes (the optimizer's suggestions since the last restart) and stale
/// statistics (20% of the rows changed, or a week old with 10,000+ changes). Fixes are the normal DBA actions, many databases at a time.
/// </summary>
public sealed class MaintenanceScanner
{
    public const int MaxDatabasesPerServer = 150;
    public const int ServerParallelism = 4;
    internal const int MinPages = 1000;

    internal const string FragSql = """
        SELECT TOP (50) OBJECT_SCHEMA_NAME(ips.object_id) AS s, OBJECT_NAME(ips.object_id) AS t, i.name AS i,
               CAST(ips.avg_fragmentation_in_percent AS float) AS f, ips.page_count AS p, COUNT(*) OVER () AS n
        FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') ips
        JOIN sys.indexes i ON i.object_id = ips.object_id AND i.index_id = ips.index_id
        WHERE ips.index_id > 0 AND ips.page_count >= 1000 AND ips.avg_fragmentation_in_percent >= 5 AND ips.alloc_unit_type_desc = N'IN_ROW_DATA'
          AND OBJECTPROPERTY(ips.object_id, 'IsMsShipped') = 0 AND i.is_disabled = 0 AND i.type IN (1, 2)
        ORDER BY ips.avg_fragmentation_in_percent * ips.page_count DESC
        OPTION (MAXDOP 1);
        """;

    internal const string MissingSql = """
        SELECT TOP (20) OBJECT_SCHEMA_NAME(d.object_id) AS s, OBJECT_NAME(d.object_id) AS t, d.equality_columns AS eq, d.inequality_columns AS ineq, d.included_columns AS inc,
               CAST(gs.avg_user_impact AS float) AS impact, gs.user_seeks + gs.user_scans AS uses,
               CAST(gs.avg_total_user_cost * gs.avg_user_impact * (gs.user_seeks + gs.user_scans) AS float) AS score, gs.last_user_seek AS seek, COUNT(*) OVER () AS n
        FROM sys.dm_db_missing_index_details d
        JOIN sys.dm_db_missing_index_groups g ON g.index_handle = d.index_handle
        JOIN sys.dm_db_missing_index_group_stats gs ON gs.group_handle = g.index_group_handle
        WHERE d.database_id = DB_ID() AND d.object_id IS NOT NULL AND OBJECT_NAME(d.object_id) IS NOT NULL
        ORDER BY score DESC;
        """;

    internal const string StatsSql = """
        SELECT TOP (30) OBJECT_SCHEMA_NAME(s.object_id) AS sch, OBJECT_NAME(s.object_id) AS t, s.name AS st, sp.last_updated AS lu, sp.rows AS r, sp.modification_counter AS m,
               CAST(sp.modification_counter * 100.0 / NULLIF(sp.rows, 0) AS float) AS pct, COUNT(*) OVER () AS n
        FROM sys.stats s
        CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
        WHERE OBJECTPROPERTY(s.object_id, 'IsUserTable') = 1 AND OBJECTPROPERTY(s.object_id, 'IsMsShipped') = 0 AND sp.rows >= 1000 AND sp.modification_counter > 0
          AND (sp.modification_counter * 100.0 / NULLIF(sp.rows, 0) >= 20 OR (sp.last_updated < DATEADD(DAY, -7, SYSDATETIME()) AND sp.modification_counter >= 10000))
        ORDER BY sp.modification_counter * 1.0 / NULLIF(sp.rows, 0) DESC;
        """;

    /// <summary>Last backups per database from msdb, read in the server's own clock (backupset stores local time).</summary>
    internal const string BackupsSql = """
        SELECT d.name, d.recovery_model_desc AS rm,
               (SELECT MAX(b.backup_finish_date) FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'D') AS f,
               (SELECT MAX(b.backup_finish_date) FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'I') AS di,
               (SELECT MAX(b.backup_finish_date) FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'L') AS l,
               GETDATE() AS now
        FROM sys.databases d
        WHERE d.database_id > 4 AND d.state = 0 AND d.source_database_id IS NULL;
        """;

    internal const string DatabasesSql = "SELECT name, CAST(HAS_DBACCESS(name) AS int) AS can FROM sys.databases WHERE database_id > 4 AND state = 0 AND source_database_id IS NULL AND is_read_only = 0 ORDER BY name;";
    internal const string AzureDatabasesSql = "SELECT name, 1 AS can FROM sys.databases WHERE database_id > 1 AND state = 0 ORDER BY name;";

    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly MonitorSettingsService _settings;
    private readonly ILogger<MaintenanceScanner> _log;

    public MaintenanceScanner(MonitorTargets targets, MonitorService monitor, MonitorSettingsService settings, ILogger<MaintenanceScanner> log)
    { _targets = targets; _monitor = monitor; _settings = settings; _log = log; }

    /// <summary>"REBUILD" at 30% and more, else "REORGANIZE" (the thresholds of the index maintenance action).</summary>
    public static string ActionFor(double pct) => pct >= 30 ? "REBUILD" : "REORGANIZE";

    /// <summary>Key columns of a missing-index suggestion: equality columns first, then inequality ones.</summary>
    public static string KeysOf(string? eq, string? ineq) => string.Join(", ", new[] { eq, ineq }.Where(x => !string.IsNullOrWhiteSpace(x)));

    public async Task<MaintenanceResult> ScanAsync(IReadOnlyList<MonitorTarget> servers, Action<int, int>? progress, CancellationToken ct)
    {
        var th = await _settings.GetAsync(ct);
        var result = new MaintenanceResult();
        var dbs = new ConcurrentBag<DbMaintenance>();
        var srv = new ConcurrentBag<ServerMaintenance>();
        int done = 0, total = 0;
        using var gate = new SemaphoreSlim(ServerParallelism);
        await Task.WhenAll(servers.Select(async t =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var s = new ServerMaintenance { TargetId = t.Id, Server = t.Name };
                srv.Add(s);
                SqlPlatform platform;
                List<string> names;
                Dictionary<string, BackupInfo> backups = new(StringComparer.OrdinalIgnoreCase);
                try
                {
                    platform = await _monitor.DetectPlatformAsync(t, ct);
                    s.Platform = platform.Label();
                    await using var conn = await _targets.OpenAsync(t, null, ct, 15);
                    var connected = conn.Database;
                    if (platform == SqlPlatform.AzureDb && !string.Equals(connected, "master", StringComparison.OrdinalIgnoreCase)) names = new() { connected };
                    else
                    {
                        var all = await NamesAsync(conn, platform == SqlPlatform.AzureDb ? AzureDatabasesSql : DatabasesSql, ct);
                        names = all.Where(x => x.Can).Select(x => x.Name).ToList();
                        // Databases the monitoring login may not open are skipped with a note, not reported one by one as failures.
                        if (all.Count > names.Count) s.Note = $"{all.Count - names.Count} database(s) the monitoring login cannot open were skipped.";
                    }
                    names = names.Where(n => !MonitorQueries.IsIgnored(n, th.IgnoredDatabases)).ToList();
                    if (names.Count > MaxDatabasesPerServer) { s.Note = (s.Note + " " + $"Only the first {MaxDatabasesPerServer} of {names.Count} databases were scanned.").Trim(); names = names.Take(MaxDatabasesPerServer).ToList(); }
                    if (platform == SqlPlatform.AzureDb) s.Note = (s.Note + " Azure SQL Database takes its backups itself.").Trim();
                    else
                    {
                        try { backups = await BackupsAsync(conn, th, ct); }
                        catch (SqlException ex) { s.Note = (s.Note + " Backups not read: " + MonitorService.FriendlyError(ex)).Trim(); }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    s.Error = MonitorService.FriendlyError(ex);
                    return;
                }
                s.Databases = names.Count;
                Interlocked.Add(ref total, names.Count);
                progress?.Invoke(Volatile.Read(ref done), Volatile.Read(ref total));
                foreach (var name in names)
                {
                    ct.ThrowIfCancellationRequested();
                    var d = new DbMaintenance { TargetId = t.Id, Server = t.Name, Database = name, Platform = s.Platform, Backup = backups.GetValueOrDefault(name) };
                    try { await ScanDatabaseAsync(t, d, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { d.Error = MonitorService.FriendlyError(ex); }
                    dbs.Add(d);
                    progress?.Invoke(Interlocked.Increment(ref done), Volatile.Read(ref total));
                }
            }
            finally { gate.Release(); }
        }));
        result.Servers = srv.OrderBy(s => s.Server, StringComparer.OrdinalIgnoreCase).ToList();
        result.Databases = dbs.OrderBy(d => d.Server, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Database, StringComparer.OrdinalIgnoreCase).ToList();
        return result;
    }

    private static async Task<List<(string Name, bool Can)>> NamesAsync(SqlConnection conn, string sql, CancellationToken ct)
    {
        var list = new List<(string, bool)>();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add((r.GetString(0), !r.IsDBNull(1) && Convert.ToInt32(r.GetValue(1)) == 1));
        return list;
    }

    private static async Task<Dictionary<string, BackupInfo>> BackupsAsync(SqlConnection conn, AlertThresholds th, CancellationToken ct)
    {
        var map = new Dictionary<string, BackupInfo>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqlCommand(BackupsSql, conn) { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            DateTime? D(int i) => r.IsDBNull(i) ? null : r.GetDateTime(i);
            var rm = r.GetString(1);
            var full = D(2); var diff = D(3); var log = D(4); var now = r.GetDateTime(5);
            var j = BackupCadence.IsSystemDatabase(r.GetString(0))
                ? BackupCadence.JudgeSystem(full, diff, now, th.SystemBackupDays)          // master / model / msdb: only older than a month, never "no backup"
                : BackupCadence.Judge(full, diff, rm == "SIMPLE" ? null : log, now, th.FullBackupDays, th.BackupMaxHours);
            var worst = j.Count == 0 ? 0 : j.Max(x => x.Severity);
            map[r.GetString(0)] = new BackupInfo(ToUtc(full, now), ToUtc(diff, now), ToUtc(log, now), rm, worst, j.Count == 0 ? "On schedule" : string.Join("; ", j.Select(x => x.Text)));
        }
        return map;
    }

    /// <summary>A server-local time as UTC, using the server's own clock difference.</summary>
    private static DateTime? ToUtc(DateTime? local, DateTime serverNow) =>
        local is { } l ? DateTime.SpecifyKind(l - (serverNow - DateTime.UtcNow), DateTimeKind.Utc) : null;

    private async Task ScanDatabaseAsync(MonitorTarget t, DbMaintenance d, CancellationToken ct)
    {
        await using var conn = await _targets.OpenAsync(t, d.Database, ct, 15);
        var errors = new List<string>();
        async Task Each(string sql, Action<SqlDataReader> row, string what)
        {
            try
            {
                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) row(r);
            }
            catch (SqlException ex) { errors.Add(what + ": " + MonitorService.FriendlyError(ex)); }
        }
        static string S(SqlDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetValue(i).ToString() ?? "";
        static long L(SqlDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i));
        static double F(SqlDataReader r, int i) => r.IsDBNull(i) ? 0 : Math.Round(Convert.ToDouble(r.GetValue(i)), 1);
        static DateTime? T(SqlDataReader r, int i) => r.IsDBNull(i) ? null : DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);

        await Each(FragSql, r => { d.FragCount = (int)L(r, 5); var pct = F(r, 3); d.Frag.Add(new FragRow(S(r, 0), S(r, 1), S(r, 2), pct, L(r, 4), ActionFor(pct))); }, "fragmentation");
        await Each(MissingSql, r => { d.MissingCount = (int)L(r, 9); d.Missing.Add(new MissingRow(S(r, 0), S(r, 1), KeysOf(S(r, 2), S(r, 3)), r.IsDBNull(4) ? null : S(r, 4), F(r, 5), L(r, 6), Math.Round(F(r, 7)), T(r, 8))); }, "missing indexes");
        await Each(StatsSql, r => { d.StatsCount = (int)L(r, 7); d.Stats.Add(new StatRow(S(r, 0), S(r, 1), S(r, 2), T(r, 3), L(r, 4), L(r, 5), F(r, 6))); }, "statistics");
        if (errors.Count > 0) d.Error = string.Join(" · ", errors);
    }
}

/// <summary>Runs a queued <see cref="MaintenanceScan"/> on Hangfire. Never retried: a crash marks the scan failed.</summary>
public sealed class MaintenanceScanJob
{
    private readonly IServiceScopeFactory _scopes;
    private readonly MaintenanceScanner _scanner;
    private readonly MonitorTargets _targets;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public MaintenanceScanJob(IServiceScopeFactory scopes, MaintenanceScanner scanner, MonitorTargets targets) { _scopes = scopes; _scanner = scanner; _targets = targets; }

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(long id, CancellationToken ct)
    {
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var claimed = await db.MaintenanceScans.Where(s => s.Id == id && s.Status == "Queued")
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "Running").SetProperty(s => s.StartedUtc, DateTime.UtcNow), ct);
            if (claimed == 0)
            {
                await db.MaintenanceScans.Where(s => s.Id == id && s.Status == "Running")
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "Failed").SetProperty(s => s.Error, "Interrupted (the application restarted). Start a new scan.").SetProperty(s => s.FinishedUtc, DateTime.UtcNow), ct);
                return;
            }
        }
        try
        {
            string? scopeText;
            using (var scope = _scopes.CreateScope())
                scopeText = await scope.ServiceProvider.GetRequiredService<AppDbContext>().MaintenanceScans.Where(s => s.Id == id).Select(s => s.Scope).FirstAsync(ct);
            var servers = await ServersAsync(scopeText, ct);
            var last = DateTime.MinValue;
            var result = await _scanner.ScanAsync(servers, (done, total) =>
            {
                if ((DateTime.UtcNow - last).TotalSeconds < 2 && done < total) return;
                last = DateTime.UtcNow;
                using var scope = _scopes.CreateScope();
                scope.ServiceProvider.GetRequiredService<AppDbContext>().MaintenanceScans.Where(s => s.Id == id)
                    .ExecuteUpdate(u => u.SetProperty(s => s.Done, done).SetProperty(s => s.Total, total));
            }, ct);
            var errors = result.Servers.Count(s => s.Error is not null) + result.Databases.Count(d => d.Error is not null);
            using var done = _scopes.CreateScope();
            var ddb = done.ServiceProvider.GetRequiredService<AppDbContext>();
            await ddb.MaintenanceScans.Where(s => s.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, errors == 0 ? "Succeeded" : "CompletedWithErrors")
                .SetProperty(s => s.ResultJson, JsonSerializer.Serialize(result, Json))
                .SetProperty(s => s.Done, result.Databases.Count).SetProperty(s => s.Total, result.Databases.Count)
                .SetProperty(s => s.Error, errors == 0 ? null : $"{errors} server(s) or database(s) could not be read completely.")
                .SetProperty(s => s.FinishedUtc, DateTime.UtcNow), CancellationToken.None);
        }
        catch (Exception ex)
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().MaintenanceScans.Where(s => s.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, "Failed").SetProperty(s => s.Error, Clip(MonitorService.FriendlyError(ex), 2000)).SetProperty(s => s.FinishedUtc, DateTime.UtcNow), CancellationToken.None);
        }
    }

    private async Task<List<MonitorTarget>> ServersAsync(string? scope, CancellationToken ct)
    {
        var ids = MaintenanceScanApi.ParseScope(scope);
        var all = (await _targets.ListMonitoredAsync(ct)).Where(t => t.Id != MonitorTargets.SchedulerDbId).ToList();
        if (ids.Count == 0) return all;
        var list = new List<MonitorTarget>();
        foreach (var id in ids.Where(i => i != MonitorTargets.SchedulerDbId))
            if (await _targets.GetAsync(id, ct) is { } t) list.Add(t);
        return list;
    }

    internal static string Clip(string s, int n) => s.Length <= n ? s : s[..n];
}

public static class MaintenanceScanApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static List<int> ParseScope(string? scope) =>
        (scope ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => int.TryParse(s, out var v) ? v : -1).Where(v => v > 0).Distinct().ToList();

    public sealed record ScanBody(int[]? TargetIds);

    /// <summary>Under <c>/api/monitor/actions</c>, so it needs "Run DBA actions" (custom roles) and is closed to built-in Viewers and Operators.</summary>
    public static void MapMaintenanceScan(this RouteGroupBuilder api)
    {
        api.MapPost("/actions/maint/scan", async (HttpContext http, ScanBody body, AppDbContext db, IBackgroundJobClient jobs, MonitorAuditor auditor, CancellationToken ct) =>
        {
            if (!DbaApi.MayUse(http.User, "index_maintenance")) return Results.Json(new { error = "Scanning needs the permission \"Run DBA actions and one-click fixes\"." }, statusCode: 403);
            var active = await db.MaintenanceScans.AsNoTracking().Where(s => (s.Status == "Queued" || s.Status == "Running") && s.CreatedUtc > DateTime.UtcNow.AddHours(-6)).OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);
            if (active is not null) return Results.Ok(new { active.Id, already = true });
            var ids = (body.TargetIds ?? Array.Empty<int>()).Where(i => i > 0).Distinct().Take(500).ToArray();
            var scan = new MaintenanceScan { CreatedBy = http.User.Identity?.Name, Scope = ids.Length == 0 ? null : string.Join(",", ids) };
            db.MaintenanceScans.Add(scan);
            await db.SaveChangesAsync(ct);
            jobs.Enqueue<MaintenanceScanJob>(j => j.RunAsync(scan.Id, CancellationToken.None));
            await auditor.WriteAsync(http.User.Identity?.Name, null, null, "MaintenanceScan", null, true, 0, ids.Length == 0 ? "Maintenance scan of every server queued" : $"Maintenance scan of {ids.Length} server(s) queued");
            return Results.Ok(new { scan.Id, already = false });
        });

        api.MapGet("/actions/maint/latest", async (AppDbContext db, CancellationToken ct) =>
        {
            var last = await db.MaintenanceScans.AsNoTracking().OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);
            if (last is null) return Results.Ok(new { scan = (object?)null });
            // While a scan runs, the page still shows the previous finished one.
            var shown = last.ResultJson is null
                ? await db.MaintenanceScans.AsNoTracking().Where(s => s.ResultJson != null).OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct)
                : last;
            return Results.Ok(new
            {
                scan = new { last.Id, last.Status, last.CreatedBy, last.CreatedUtc, last.StartedUtc, last.FinishedUtc, last.Done, last.Total, last.Error },
                result = shown?.ResultJson is null ? null : JsonSerializer.Deserialize<MaintenanceResult>(shown.ResultJson, Json),
                resultOf = shown is null ? null : new { shown.Id, shown.FinishedUtc, shown.Status }
            });
        });
    }
}
