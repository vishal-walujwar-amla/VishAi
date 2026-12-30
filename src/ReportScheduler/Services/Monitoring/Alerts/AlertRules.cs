using System.Globalization;

namespace ReportScheduler.Services.Monitoring.Alerts;

/// <summary>Every threshold the alert engine uses. Defaults come from appsettings (<see cref="MonitorOptions"/>); the Monitoring settings page can override them.</summary>
public sealed class AlertThresholds
{
    public bool AlertsEnabled { get; set; } = true;
    /// <summary>Show a popup in the browser when an alert opens.</summary>
    public bool Popups { get; set; } = true;
    public bool Sound { get; set; }

    public double CpuWarn { get; set; } = 75;
    public double CpuCrit { get; set; } = 90;
    public double OsMemWarn { get; set; } = 90;
    public double OsMemCrit { get; set; } = 95;
    public int PleWarn { get; set; } = 300;
    public double DiskWarnPct { get; set; } = 20;
    public double DiskCritPct { get; set; } = 10;
    public double DiskWarnGb { get; set; } = 10;
    public double DiskCritGb { get; set; } = 3;
    public int BlockedWarn { get; set; } = 1;
    public int BlockedCrit { get; set; } = 5;
    public int LongRunningWarnSec { get; set; } = 300;
    public int LongRunningCritSec { get; set; } = 1800;
    public int OpenTranWarnSec { get; set; } = 600;
    public double LogUsedWarn { get; set; } = 80;
    public double LogUsedCrit { get; set; } = 90;
    public double IoWarn { get; set; } = 75;
    public double IoCrit { get; set; } = 90;
    /// <summary>Deadlocks over the last ~10 polls that raise a warning.</summary>
    public int DeadlocksWarn { get; set; } = 3;
    public bool BackupAlerts { get; set; } = true;
    /// <summary>A database with no full or differential backup for this long is listed in the backup alert.</summary>
    public int BackupMaxHours { get; set; } = 26;
    /// <summary>
    /// How often a full backup is taken (7 = weekly). A full backup younger than this plus one day is never reported; differential and log backups
    /// in between are what keep the restore point current (weekly full, differential every few hours, log every few minutes is a complete strategy).
    /// </summary>
    public int FullBackupDays { get; set; } = 7;
    /// <summary>master / model / msdb: a backup older than this many days is a warning on the database list (never an alert); no backup at all is not reported.</summary>
    public int SystemBackupDays { get; set; } = 30;
    /// <summary>...and the alert is critical when the oldest one is this many days without.</summary>
    public int BackupCritDays { get; set; } = 7;
    /// <summary>A log smaller than this is only reported when it is about to run out of room (a nearly full 2 MB msdb log is normal and grows by itself).</summary>
    public int LogMinSizeMb { get; set; } = 1024;
    /// <summary>Room that must remain (free log space plus what the file may still grow) before a log counts as running out.</summary>
    public int LogMinHeadroomMb { get; set; } = 512;
    /// <summary>Raise a warning when the SQL Server Agent service is stopped while jobs are enabled.</summary>
    public bool AgentAlerts { get; set; } = true;
    /// <summary>
    /// Databases left out of backup, state and log alerts (for example the Reporting Services catalogs, which nobody restores). Comma separated;
    /// * matches any text. They still appear on the database lists, marked as ignored.
    /// </summary>
    public string IgnoredDatabases { get; set; } = "ReportServer*, rsvr_*";

    /// <summary>A condition must hold for this many consecutive polls before an alert opens (CPU spikes should not page anyone).</summary>
    public int SustainPolls { get; set; } = 2;
    public int CpuSustainPolls { get; set; } = 3;
    /// <summary>...and be clear for this many polls before it resolves.</summary>
    public int ResolvePolls { get; set; } = 2;
    public int OfflinePolls { get; set; } = 2;

    public bool EmailEnabled { get; set; }
    /// <summary>Recipients separated by ; or , (the SMTP settings on the Configure page are used to send).</summary>
    public string? Emails { get; set; }
    public bool EmailOnWarning { get; set; }

    public static AlertThresholds FromOptions(MonitorOptions o) => new()
    {
        CpuWarn = o.CpuWarn, CpuCrit = o.CpuCrit, PleWarn = o.PleWarn, DiskWarnPct = o.DiskWarnPct, DiskCritPct = o.DiskCritPct,
        BlockedWarn = o.BlockedWarn, BlockedCrit = o.BlockedCrit, LongRunningWarnSec = o.LongRunningWarnSec, LongRunningCritSec = o.LongRunningCritSec
    };

    public AlertThresholds Clone() => (AlertThresholds)MemberwiseClone();

    /// <summary>Keeps saved values sane, so a typo on the settings page cannot disable or flood alerts.</summary>
    public void Normalize()
    {
        CpuWarn = Math.Clamp(CpuWarn, 1, 100); CpuCrit = Math.Clamp(Math.Max(CpuCrit, CpuWarn), 1, 100);
        OsMemWarn = Math.Clamp(OsMemWarn, 1, 100); OsMemCrit = Math.Clamp(Math.Max(OsMemCrit, OsMemWarn), 1, 100);
        DiskWarnPct = Math.Clamp(DiskWarnPct, 0, 100); DiskCritPct = Math.Clamp(Math.Min(DiskCritPct, DiskWarnPct), 0, 100);
        DiskWarnGb = Math.Max(0, DiskWarnGb); DiskCritGb = Math.Clamp(DiskCritGb, 0, DiskWarnGb);
        LogUsedWarn = Math.Clamp(LogUsedWarn, 1, 100); LogUsedCrit = Math.Clamp(Math.Max(LogUsedCrit, LogUsedWarn), 1, 100);
        IoWarn = Math.Clamp(IoWarn, 1, 100); IoCrit = Math.Clamp(Math.Max(IoCrit, IoWarn), 1, 100);
        PleWarn = Math.Max(0, PleWarn); BlockedWarn = Math.Max(1, BlockedWarn); BlockedCrit = Math.Max(BlockedWarn, BlockedCrit);
        LongRunningWarnSec = Math.Max(10, LongRunningWarnSec); LongRunningCritSec = Math.Max(LongRunningWarnSec, LongRunningCritSec);
        OpenTranWarnSec = Math.Max(10, OpenTranWarnSec); DeadlocksWarn = Math.Max(1, DeadlocksWarn);
        BackupMaxHours = Math.Clamp(BackupMaxHours, 1, 24 * 365); BackupCritDays = Math.Clamp(BackupCritDays, 1, 3650); FullBackupDays = Math.Clamp(FullBackupDays, 1, 366); SystemBackupDays = Math.Clamp(SystemBackupDays, 1, 3650); LogMinSizeMb = Math.Clamp(LogMinSizeMb, 0, 1_000_000); LogMinHeadroomMb = Math.Clamp(LogMinHeadroomMb, 0, 1_000_000);
        SustainPolls = Math.Clamp(SustainPolls, 1, 20); CpuSustainPolls = Math.Clamp(CpuSustainPolls, 1, 20);
        ResolvePolls = Math.Clamp(ResolvePolls, 1, 20); OfflinePolls = Math.Clamp(OfflinePolls, 1, 20);
        if (Emails is { Length: > 1000 }) Emails = Emails[..1000];
        IgnoredDatabases = string.Join(", ", MonitorQueries.IgnorePatterns(IgnoredDatabases).Select(x => x.Replace('%', '*')));
    }
}

public sealed record DiskVolume(string Mount, double? TotalGb, double? FreeGb, double? FreePct);

/// <summary>One condition that is true right now. Whether it becomes an alert depends on how long it lasts.</summary>
public sealed record AlertCandidate(string Kind, string Key, int Severity, string Title, string? Detail = null, double? Value = null, AlertEvidence? Evidence = null)
{
    public string SeverityName => Severity >= 2 ? "crit" : "warn";
}

/// <summary>The rules: which metric values are a problem. Pure, so every rule is unit-tested.</summary>
public static class AlertRules
{
    public static List<AlertCandidate> Evaluate(IReadOnlyDictionary<string, object?> m, IReadOnlyList<DiskVolume>? volumes, AlertThresholds t, bool isAzureDb, AlertContext? ctx = null)
    {
        var list = new List<AlertCandidate>();
        double? Num(string k) => m.TryGetValue(k, out var v) && v is not null &&
            double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        void Add(string kind, string key, int sev, string title, string? detail = null, double? value = null) => list.Add(new AlertCandidate(kind, key, sev, title, detail, value));

        if (Num("cpu_pct") is { } cpu)
        {
            if (cpu >= t.CpuCrit) Add("cpu", "cpu", 2, $"CPU {cpu:0}%", $"CPU is at {cpu:0}% (critical from {t.CpuCrit:0}%).", cpu);
            else if (cpu >= t.CpuWarn) Add("cpu", "cpu", 1, $"CPU {cpu:0}%", $"CPU is at {cpu:0}% (warning from {t.CpuWarn:0}%).", cpu);
        }

        if (!isAzureDb && Num("os_mem_used_pct") is { } mem)
        {
            if (mem >= t.OsMemCrit) Add("memory", "os_memory", 2, $"Memory {mem:0}% used", $"Operating-system memory is {mem:0}% used.", mem);
            else if (mem >= t.OsMemWarn) Add("memory", "os_memory", 1, $"Memory {mem:0}% used", $"Operating-system memory is {mem:0}% used.", mem);
        }
        if (!isAzureDb && Num("ple_sec") is { } ple && ple > 0 && ple < t.PleWarn)
            Add("memory", "ple", 1, $"Page life expectancy {ple:0}s", $"Pages stay in the buffer pool only {ple:0} s (threshold {t.PleWarn}). The server may need more memory or its queries are scanning too much.", ple);
        if (Num("memory_grants_pending") is { } grants && grants > 0)
            Add("memory", "memory_grants", 1, $"{grants:0} memory grants pending", "Queries are waiting for workspace memory.", grants);

        if (Num("blocked_requests") is { } blocked)
        {
            if (blocked >= t.BlockedCrit) Add("blocking", "blocking", 2, $"{blocked:0} blocked requests", "Sessions are blocked. Open the server's Activity panel to see the head blocker.", blocked);
            else if (blocked >= t.BlockedWarn) Add("blocking", "blocking", 1, $"{blocked:0} blocked request{(blocked == 1 ? "" : "s")}", "A session is blocked. Open the server's Activity panel to see the head blocker.", blocked);
        }
        if (Num("longest_request_sec") is { } longest)
        {
            if (longest >= t.LongRunningCritSec) Add("longrunning", "longrunning", 2, $"A request has run {longest / 60:0} min", "A single request has been running for a very long time.", longest);
            else if (longest >= t.LongRunningWarnSec) Add("longrunning", "longrunning", 1, $"A request has run {longest / 60:0} min", "A single request has been running for a long time.", longest);
        }
        if (ctx?.OpenTrans is { } trans)
        {
            if (AlertEvidenceRules.OpenTransaction(trans, t) is { } ot) list.Add(ot);          // names the session, the login, the host and what it last ran
        }
        else if (Num("oldest_open_tran_sec") is { } tran && tran >= t.OpenTranWarnSec)
            Add("opentran", "opentran", 1, $"Open transaction for {tran / 60:0} min", "An open transaction holds locks and stops log truncation.", tran);

        if (Num("db_not_online") is { } offline && offline > 0)
            Add("database", "dbstate", 2, $"{offline:0} database(s) not online", "A database is offline, suspect, recovering or restoring.", offline);

        // Disk: every volume separately; a server without a volume list falls back to the single smallest-free figure.
        if (volumes is { Count: > 0 })
        {
            // a volume can be listed more than once (one row per database file, mount points, case): judge each mount once, by its worst row
            foreach (var v in volumes.GroupBy(v => v.Mount, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderBy(v => v.FreePct ?? double.MaxValue).ThenBy(v => v.FreeGb ?? double.MaxValue).First()))
            {
                var sev = 0;
                if (v.FreePct is { } p) sev = p <= t.DiskCritPct ? 2 : p <= t.DiskWarnPct ? 1 : 0;
                if (v.FreeGb is { } g && v.TotalGb is > 0) sev = Math.Max(sev, g <= t.DiskCritGb ? 2 : g <= t.DiskWarnGb ? 1 : 0);
                if (sev > 0)
                    Add("disk", "disk:" + v.Mount, sev, $"{v.Mount} {v.FreePct:0.#}% free", $"{v.Mount}: {v.FreeGb:0.#} GB free of {v.TotalGb:0.#} GB ({v.FreePct:0.#}% free).", v.FreePct);
            }
        }
        else if (Num("min_disk_free_pct") is { } free)
        {
            if (free <= t.DiskCritPct) Add("disk", "disk", 2, $"Only {free:0.#}% storage free", null, free);
            else if (free <= t.DiskWarnPct) Add("disk", "disk", 1, $"{free:0.#}% storage free", null, free);
        }

        if (ctx?.Logs is { } logs) list.AddRange(AlertEvidenceRules.Logs(logs, t));            // per database, and only when there is something to do
        else if (Num("log_used_pct") is { } logUsed)
        {
            var db = m.TryGetValue("log_used_db", out var d) ? d?.ToString() : null;
            var label = string.IsNullOrEmpty(db) ? "A transaction log" : $"The log of {db}";
            if (logUsed >= t.LogUsedCrit) Add("log", "log:" + db, 2, $"{label} is {logUsed:0}% full", "A full log stops all writes. Check for an open transaction, a missing log backup, or replication / AG lag.", logUsed);
            else if (logUsed >= t.LogUsedWarn) Add("log", "log:" + db, 1, $"{label} is {logUsed:0}% full", "Check for an open transaction or a missing log backup.", logUsed);
        }

        foreach (var (key, label, kind) in new[] { ("data_io_pct", "Data IO", "io"), ("log_write_pct", "Log IO", "io"), ("worker_pct", "Workers", "io"), ("session_pct", "Sessions", "io") })
        {
            if (Num(key) is not { } p) continue;
            if (p >= t.IoCrit) Add(kind, key, 2, $"{label} {p:0}% of the limit", "The database is hitting its resource limit; queries will slow down or fail.", p);
            else if (p >= t.IoWarn) Add(kind, key, 1, $"{label} {p:0}% of the limit", "The database is approaching its resource limit.", p);
        }

        if (t.BackupAlerts)
        {
            if (ctx?.BackupGaps is { } gaps) { if (AlertEvidenceRules.Backup(gaps, t, ctx) is { } bk) list.Add(bk); }      // names the databases
            else if (Num("dbs_missing_backup") is { } nb && nb > 0) Add("backup", "backup", 1, $"{nb:0} database(s) without a recent full or differential backup", m.TryGetValue("fleetBackupGaps_error", out var why) && why is not null ? $"The databases could not be listed ({why}). Open the server's Databases tab to see which ones." : "Open the server's Databases tab to see which ones, and check the backup jobs.", nb);
            if (Num("failed_jobs_24h") is { } fj && fj > 0) Add("jobs", "jobs", 1, $"{fj:0} failed Agent job(s) in 24 h", "Open the server's Agent jobs panel.", fj);
        }
        if (t.AgentAlerts && m.TryGetValue("agent_status", out var agent) && string.Equals(agent?.ToString(), "Stopped", StringComparison.OrdinalIgnoreCase) && Num("agent_jobs_enabled") is { } enabledJobs and > 0)
            Add("jobs", "agent_stopped", 1, "SQL Server Agent is stopped", $"{enabledJobs:0} enabled job(s) will not run until the Agent service is started.", enabledJobs);
        if (Num("deadlocks_recent") is { } dl && dl >= t.DeadlocksWarn)
            Add("deadlock", "deadlocks", 1, $"{dl:0} deadlocks in the last few minutes", "Look at the Deadlocks panel for the graphs and the statements involved.", dl);

        return list;
    }
}
