using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Actions;

namespace ReportScheduler.Services.Monitoring.Alerts;

/// <summary>What one click on an alert's "Fix" button does. Either opens a DBA action pre-filled (preview, confirm, audit) or kills one session after a confirmation.</summary>
public sealed class AlertFix
{
    /// <summary>"action" (open the DBA action dialog), "kill" (confirm, then KILL one session) or "none" (nothing safe to automate).</summary>
    public string Type { get; set; } = "none";
    public string Title { get; set; } = "";
    public string? Explain { get; set; }
    public string? ActionKey { get; set; }
    public Dictionary<string, string?> Values { get; set; } = new();
    public string? Database { get; set; }
    public int? SessionId { get; set; }
}

/// <summary>
/// Works out the relevant repair for an open alert by looking at the live server (the head blocker, the databases missing a backup, the default backup folder).
/// Nothing runs here: the fix goes through the same preview, confirm, "Allow changes" gate and audit as every other DBA action.
/// </summary>
public sealed class AlertFixService
{
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly IServiceScopeFactory _scopes;

    public AlertFixService(MonitorTargets targets, MonitorService monitor, IServiceScopeFactory scopes)
    {
        _targets = targets; _monitor = monitor; _scopes = scopes;
    }

    public async Task<AlertFix> ForAlertAsync(long alertId, CancellationToken ct, string? db = null, int? session = null)
    {
        MonitorAlert? a;
        using (var scope = _scopes.CreateScope())
            a = await scope.ServiceProvider.GetRequiredService<AppDbContext>().MonitorAlerts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == alertId, ct);
        if (a is null) return None("That alert no longer exists.");
        var t = await _targets.GetAsync(a.TargetId, ct);
        if (t is null) return None("The server of this alert is no longer registered.");
        try { return await BuildAsync(a, t, ct, db, session); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return None("Could not look at the server to work out a fix: " + MonitorService.FriendlyError(ex)); }
    }

    private static AlertFix None(string why) => new() { Type = "none", Title = "No automatic fix", Explain = why };

    /// <summary>The objects the alert itself named ("db:Sales", "session:87"): a fix may only act on one of those, never on anything typed into the request.</summary>
    internal static HashSet<string> Named(MonitorAlert a)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(a.EvidenceJson)) return set;
        try { var ev = System.Text.Json.JsonSerializer.Deserialize<AlertEvidence>(a.EvidenceJson, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)); foreach (var x in ev?.RowTargets ?? new()) if (x is not null) set.Add(x); }
        catch (System.Text.Json.JsonException) { }
        return set;
    }

    private async Task<AlertFix> BuildAsync(MonitorAlert a, MonitorTarget t, CancellationToken ct, string? pickedDb, int? pickedSession)
    {
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        var key = a.AlertKey ?? "";
        switch (a.Kind)
        {
            case "blocking":
            {
                var s = await Scalar(t, null, """
                    SELECT TOP (1) r.blocking_session_id FROM sys.dm_exec_requests r WHERE r.blocking_session_id > 50
                      AND r.blocking_session_id NOT IN (SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id <> 0) ORDER BY r.wait_time DESC;
                    """, ct);
                return s is null ? None("The blocking cleared on its own, or the head blocker is idle with an open transaction. Check the Blocking panel.")
                    : new AlertFix { Type = "kill", SessionId = Convert.ToInt32(s, CultureInfo.InvariantCulture), Title = $"Kill the head blocker (session {s})", Explain = "The session at the head of the blocking chain is ended and its transaction rolls back; everything it blocks then continues." };
            }
            case "longrunning":
            {
                var s = await Scalar(t, null, "SELECT TOP (1) session_id FROM sys.dm_exec_requests WHERE session_id > 50 AND session_id <> @@SPID ORDER BY total_elapsed_time DESC;", ct);
                return s is null ? None("No request is running now.")
                    : new AlertFix { Type = "kill", SessionId = Convert.ToInt32(s, CultureInfo.InvariantCulture), Title = $"Kill the longest running request (session {s})", Explain = "Ends the request that has been running longest. It rolls back; the application may retry it." };
            }
            case "opentran" when pickedSession is { } sid:
            {
                if (!Named(a).Contains("session:" + sid)) return None($"Session {sid} is not one of the sessions listed in this alert.");
                var still = await Scalar(t, null, $"SELECT COUNT(*) FROM sys.dm_tran_session_transactions WHERE session_id = {sid};", ct);
                return Convert.ToInt32(still, CultureInfo.InvariantCulture) == 0 ? None($"Session {sid} no longer has an open transaction: it finished on its own.")
                    : new AlertFix { Type = "kill", SessionId = sid, Title = $"End session {sid}", Explain = "Ends this session. Its open transaction is rolled back, which can take about as long as the work already done; nothing it did without committing is kept. Locks and log space are released when the rollback finishes. Written to the audit log." };
            }
            case "opentran":
            {
                var s = await Scalar(t, null, """
                    SELECT TOP (1) st.session_id FROM sys.dm_tran_active_transactions tr JOIN sys.dm_tran_session_transactions st ON st.transaction_id = tr.transaction_id
                    JOIN sys.dm_exec_sessions se ON se.session_id = st.session_id WHERE se.is_user_process = 1 AND se.session_id > 50 ORDER BY tr.transaction_begin_time;
                    """, ct);
                return s is null ? None("No open transaction found any more.")
                    : new AlertFix { Type = "kill", SessionId = Convert.ToInt32(s, CultureInfo.InvariantCulture), Title = $"End the oldest open transaction (session {s})", Explain = "Kills the session holding the oldest open transaction so locks are released and the log can truncate." };
            }
            case "cpu":
            {
                var s = await Scalar(t, null, "SELECT TOP (1) session_id FROM sys.dm_exec_requests WHERE session_id > 50 AND session_id <> @@SPID ORDER BY cpu_time DESC;", ct);
                return s is null ? None("No request is consuming CPU right now. Use Performance → CPU & memory by database.")
                    : new AlertFix { Type = "kill", SessionId = Convert.ToInt32(s, CultureInfo.InvariantCulture), Title = $"Kill the request using the most CPU (session {s})", Explain = "Ends the active request with the highest CPU time. If CPU stays high afterwards, see Performance → CPU & memory by database." };
            }
            case "memory" when key is "os_memory" or "ple" or "memory_grants":
            {
                if (platform != SqlPlatform.OnPrem) return None("Memory is managed by the platform on this server type.");
                var mb = await Scalar(t, null, "SELECT CAST(physical_memory_kb / 1024 * 0.8 AS int) FROM sys.dm_os_sys_info;", ct);
                return new AlertFix { Type = "action", ActionKey = "server_config", Title = "Cap SQL Server's memory at 80% of RAM", Explain = "Leaves room for the operating system so Windows stops paging. Takes effect immediately, no restart.",
                    Values = new() { ["name"] = "max server memory (MB)", ["value"] = Convert.ToString(mb, CultureInfo.InvariantCulture) } };
            }
            case "database":
            {
                var db = await Scalar(t, null, "SELECT TOP (1) name FROM sys.databases WHERE state_desc IN (N'OFFLINE', N'RECOVERY_PENDING', N'SUSPECT', N'EMERGENCY') ORDER BY name;", ct);
                if (db is null) return None("Databases are online again, or still restoring/recovering, which cannot be rushed.");
                return new AlertFix { Type = "action", ActionKey = "set_online", Database = Convert.ToString(db), Title = $"Bring {db} online", Explain = "Runs ALTER DATABASE … SET ONLINE. A SUSPECT database needs a restore or repair first: read the error log before forcing it.",
                    Values = new() { ["database"] = Convert.ToString(db) } };
            }
            case "backup" when pickedDb is not null:
            {
                if (!Named(a).Contains("db:" + pickedDb)) return None($"{pickedDb} is not one of the databases listed in this alert.");
                return await BackupFixAsync(t, platform, pickedDb, "Full", $"Take a COPY_ONLY full backup of {pickedDb}", ct);
            }
            case "log" when pickedDb is not null && Named(a).Contains("db:" + pickedDb) && key != "log:" + pickedDb:
                return None("That database is not the one this alert is about.");
            case "backup":
            {
                var db = await Scalar(t, null, """
                    SELECT TOP (1) d.name FROM sys.databases d WHERE d.database_id > 4 AND d.state = 0 AND d.name <> N'tempdb' AND d.source_database_id IS NULL
                      AND NOT EXISTS (SELECT 1 FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'D' AND b.backup_finish_date > DATEADD(DAY, -7, GETDATE()))
                    ORDER BY d.name;
                    """, ct);
                if (db is null) return None("Every user database has a full backup in the last 7 days.");
                return await BackupFixAsync(t, platform, Convert.ToString(db)!, "Full", $"Take a COPY_ONLY full backup of {db}", ct);
            }
            case "log":
            {
                var db = key.StartsWith("log:", StringComparison.Ordinal) ? key[4..] : null;
                if (string.IsNullOrWhiteSpace(db)) return None("Which database's log is full is not recorded for this alert.");
                var model = Convert.ToString(await Scalar(t, null, "SELECT recovery_model_desc FROM sys.databases WHERE name = " + Sql.Lit(db) + ";", ct));
                if (model == "SIMPLE") return None($"{db} uses the SIMPLE recovery model, so the log cannot be freed by a log backup: it is held by an open transaction. Kill the oldest open transaction from the Open transactions panel.");
                return await BackupFixAsync(t, platform, db, "Log", $"Back up the transaction log of {db}", ct);
            }
            case "jobs" when key == "jobs":
            {
                var job = await Scalar(t, null, """
                    SELECT TOP (1) j.name FROM msdb.dbo.sysjobs j JOIN msdb.dbo.sysjobservers s ON s.job_id = j.job_id
                    WHERE j.enabled = 1 AND s.last_run_outcome = 0 AND s.last_run_date > 0 ORDER BY s.last_run_date DESC, s.last_run_time DESC;
                    """, ct);
                return job is null ? None("No failed Agent job found now. Open Agent jobs to see the history.")
                    : new AlertFix { Type = "action", ActionKey = "job_start", Title = $"Re-run the failed job “{job}”", Explain = "Starts the job again. Read its history first if it failed because of a data problem; running it again will fail the same way.",
                        Values = new() { ["job"] = Convert.ToString(job) } };
            }
        }
        return None(a.Kind switch
        {
            "offline" => "The server cannot be reached from here: check the SQL Server service, the network and the firewall.",
            "disk" => "Free space on the volume (old backups, logs, temp files) or extend the disk. This tool never deletes files.",
            "jobs" => "The SQL Server Agent service can only be started in Windows Services on the host.",
            _ => "Use AI tuning or the Health check tab to find the cause."
        });
    }

    private async Task<AlertFix> BackupFixAsync(MonitorTarget t, SqlPlatform platform, string db, string type, string title, CancellationToken ct)
    {
        if (platform != SqlPlatform.OnPrem)
            return new AlertFix { Type = "action", ActionKey = "backup", Database = db, Title = title, Explain = "This platform needs a blob URL as the backup target. Fill it in the dialog.", Values = new() { ["database"] = db, ["type"] = type, ["copy_only"] = "true" } };
        var dir = Convert.ToString(await Scalar(t, null, "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400));", ct));
        if (string.IsNullOrWhiteSpace(dir))
            dir = Convert.ToString(await Scalar(t, null, "SELECT TOP (1) LEFT(mf.physical_device_name, LEN(mf.physical_device_name) - CHARINDEX('\\', REVERSE(mf.physical_device_name))) FROM msdb.dbo.backupmediafamily mf JOIN msdb.dbo.backupset b ON b.media_set_id = mf.media_set_id WHERE mf.device_type = 2 ORDER BY b.backup_finish_date DESC;", ct));
        var ext = type == "Log" ? "trn" : "bak";
        var file = string.IsNullOrWhiteSpace(dir) ? "" : $"{dir.TrimEnd('\\')}\\{db}_{type.ToLowerInvariant()}_{DateTime.Now:yyyyMMdd_HHmm}.{ext}";
        return new AlertFix
        {
            Type = "action", ActionKey = "backup", Database = db, Title = title,
            Explain = file.Length == 0 ? "No default backup folder was found: type the destination in the dialog." : $"Writes {file} on the server (the server's default backup folder). COPY_ONLY, compressed and verified, so it does not disturb your backup chain.",
            Values = new() { ["database"] = db, ["type"] = type, ["target"] = file, ["copy_only"] = type == "Log" ? "false" : "true", ["compression"] = "true", ["verify"] = "true" }
        };
    }

    private async Task<object?> Scalar(MonitorTarget t, string? database, string sql, CancellationToken ct)
    {
        await using var conn = await _targets.OpenAsync(t, database, ct);
        return await SqlRunner.ScalarAsync(conn, sql, 20, ct);
    }
}
