using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using ReportScheduler.Services.Monitoring.Alerts;

namespace ReportScheduler.Services.Monitoring;

public sealed class DbHealthItem
{
    public string Name { get; set; } = "";
    public string State { get; set; } = "ONLINE";
    public string? Recovery { get; set; }
    public int? CompatLevel { get; set; }
    public string? Collation { get; set; }
    public string? Owner { get; set; }
    public DateTime? CreateDate { get; set; }
    public bool IsReadOnly { get; set; }
    public bool AutoShrink { get; set; }
    public bool AutoClose { get; set; }
    public string? PageVerify { get; set; }
    public string? LogReuseWait { get; set; }

    /// <summary>Total size on disk (data + log) in MB. For Azure SQL Database the storage the database uses.</summary>
    public double? SizeMb { get; set; }
    public double? DataMb { get; set; }
    public double? LogMb { get; set; }
    /// <summary>Azure SQL Database: the size limit of the tier, and how much of it is used.</summary>
    public double? MaxSizeMb { get; set; }
    public double? UsedPct { get; set; }
    public double? LogUsedPct { get; set; }

    public DateTime? LastFull { get; set; }
    public DateTime? LastDiff { get; set; }
    public DateTime? LastLog { get; set; }
    public DateTime? LastCheckDb { get; set; }
    /// <summary>False when the backup history (msdb) could not be read: missing backups are then "unknown", never reported as missing.</summary>
    public bool BackupKnown { get; set; } = true;

    public string? Tier { get; set; }
    public string? Objective { get; set; }
    public string? ElasticPool { get; set; }
    public double? CpuPct { get; set; }
    public double? DataIoPct { get; set; }
    public double? LogWritePct { get; set; }
    public double? WorkersPct { get; set; }
    public double? SessionsPct { get; set; }
    public double? DtuLimit { get; set; }
    /// <summary>The elastic pool the database belongs to shares one limit: how full that pool is right now.</summary>
    public double? PoolCpuPct { get; set; }
    public double? PoolDataIoPct { get; set; }
    public double? PoolStoragePct { get; set; }
    public double? PoolWorkersPct { get; set; }

    public bool Ignored { get; set; }
    /// <summary>ok | warn | crit | ignored</summary>
    public string Health { get; set; } = "ok";
    public List<string> Findings { get; set; } = new();
}

public sealed class DbHealthResult
{
    public int TargetId { get; set; }
    public string TargetName { get; set; } = "";
    public string? Platform { get; set; }
    public string Server { get; set; } = "";
    /// <summary>server = every database of the server is listed; database = only the connected database is visible to this login.</summary>
    public string Scope { get; set; } = "server";
    public List<DbHealthItem> Items { get; set; } = new();
    public double TotalMb => Items.Sum(i => i.SizeMb ?? 0);
    public List<string> Notes { get; set; } = new();
    public string? Error { get; set; }
    public DateTime CollectedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Lists the databases of a server with their size and a health verdict. SQL Server and Managed Instance read the server catalog;
/// Azure SQL Database connects to <c>master</c> so every database of the logical server is listed with its tier, limits and recent usage.
/// </summary>
public sealed class DatabaseHealthService
{
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly MonitorSettingsService _settings;
    private readonly MonitorOptions _opt;
    private readonly ConcurrentDictionary<int, DbHealthResult> _cache = new();

    public DatabaseHealthService(MonitorTargets targets, MonitorService monitor, MonitorSettingsService settings, Microsoft.Extensions.Options.IOptions<MonitorOptions> opt)
    {
        _targets = targets; _monitor = monitor; _settings = settings; _opt = opt.Value;
    }

    public async Task<DbHealthResult> GetAsync(MonitorTarget t, bool refresh, CancellationToken ct)
    {
        if (!refresh && _cache.TryGetValue(t.Id, out var hit) && (DateTime.UtcNow - hit.CollectedUtc).TotalSeconds < 30) return hit;
        var thresholds = await _settings.GetAsync(ct);
        var res = new DbHealthResult { TargetId = t.Id, TargetName = t.Name, Server = t.Server };
        try
        {
            var platform = await _monitor.DetectPlatformAsync(t, ct);
            res.Platform = platform.Label();
            if (platform == SqlPlatform.AzureDb) await CollectAzureAsync(t, res, ct);
            else await CollectServerAsync(t, res, ct);
            foreach (var i in res.Items) Assess(i, platform, thresholds, DateTime.Now);
            res.Items = res.Items.OrderByDescending(i => i.SizeMb ?? 0).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { res.Error = MonitorService.FriendlyError(ex); }
        res.CollectedUtc = DateTime.UtcNow;
        _cache[t.Id] = res;
        return res;
    }

    // ---------------------------------------------------------------- SQL Server / Managed Instance

    private async Task CollectServerAsync(MonitorTarget t, DbHealthResult res, CancellationToken ct)
    {
        await using var conn = await _targets.OpenAsync(t, null, ct);
        var sets = await SqlRunner.RunAsync(conn, """
            SELECT d.name, d.state_desc, d.recovery_model_desc, d.compatibility_level, d.collation_name, d.page_verify_option_desc,
              d.is_auto_close_on, d.is_auto_shrink_on, d.is_read_only, d.log_reuse_wait_desc, d.create_date, SUSER_SNAME(d.owner_sid) AS owner_name,
              f.data_mb, f.log_mb, lu.log_used_pct, CAST(DATABASEPROPERTYEX(d.name, 'LastGoodCheckDbTime') AS datetime) AS last_checkdb
            FROM sys.databases d
            OUTER APPLY (SELECT SUM(CASE WHEN mf.type = 0 THEN CAST(mf.size AS bigint) END) * 8.0 / 1024 AS data_mb,
                                SUM(CASE WHEN mf.type = 1 THEN CAST(mf.size AS bigint) END) * 8.0 / 1024 AS log_mb
                         FROM sys.master_files mf WHERE mf.database_id = d.database_id) f
            OUTER APPLY (SELECT TOP (1) pc.cntr_value AS log_used_pct FROM sys.dm_os_performance_counters pc
                         WHERE pc.counter_name = N'Percent Log Used' AND RTRIM(pc.instance_name) = d.name) lu
            ORDER BY d.name;
            """, null, _opt.PanelTimeoutSeconds, 2000, ct);
        var set = sets.FirstOrDefault() ?? new ResultSetDto();
        foreach (var r in set.Rows)
        {
            var c = new Row(set.Columns, r);
            var data = c.D("data_mb"); var log = c.D("log_mb");
            res.Items.Add(new DbHealthItem
            {
                Name = c.S("name"), State = c.S("state_desc"), Recovery = c.S("recovery_model_desc"), CompatLevel = (int?)c.D("compatibility_level"), Collation = c.S("collation_name"),
                PageVerify = c.S("page_verify_option_desc"), AutoClose = c.B("is_auto_close_on"), AutoShrink = c.B("is_auto_shrink_on"), IsReadOnly = c.B("is_read_only"),
                LogReuseWait = c.S("log_reuse_wait_desc"), CreateDate = c.Dt("create_date"), Owner = c.S("owner_name"),
                DataMb = data, LogMb = log, SizeMb = (data ?? 0) + (log ?? 0), LogUsedPct = c.D("log_used_pct"),
                LastCheckDb = c.Dt("last_checkdb") is { Year: > 1990 } checkdb ? checkdb : null   // SQL Server reports "never" as 1900-01-01
            });
        }

        try
        {
            var b = await SqlRunner.RunAsync(conn, """
                SELECT database_name, MAX(CASE WHEN type = 'D' THEN backup_finish_date END) AS last_full,
                       MAX(CASE WHEN type = 'I' THEN backup_finish_date END) AS last_diff, MAX(CASE WHEN type = 'L' THEN backup_finish_date END) AS last_log
                FROM msdb.dbo.backupset GROUP BY database_name;
                """, null, _opt.PanelTimeoutSeconds, 5000, ct);
            var bs = b.FirstOrDefault();
            if (bs is not null)
            {
                var byName = res.Items.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var r in bs.Rows)
                {
                    var c = new Row(bs.Columns, r);
                    if (byName.TryGetValue(c.S("database_name"), out var item)) { item.LastFull = c.Dt("last_full"); item.LastDiff = c.Dt("last_diff"); item.LastLog = c.Dt("last_log"); }
                }
            }
        }
        catch (Exception ex) when (ex is SqlException)
        {
            res.Notes.Add("Backup history could not be read (needs access to msdb): " + MonitorService.FriendlyError(ex));
            foreach (var item in res.Items) item.BackupKnown = false;
        }
    }

    // ---------------------------------------------------------------- Azure SQL Database

    private async Task CollectAzureAsync(MonitorTarget t, DbHealthResult res, CancellationToken ct)
    {
        SqlConnection? conn = null;
        try { conn = await _targets.OpenAsync(t, "master", ct); }
        catch (SqlException ex) when (ex.Number is 916 or 4060 or 18456 or 40615 or 40532 or 40613 || ex.Message.Contains("master", StringComparison.OrdinalIgnoreCase))
        {
            // A login that only exists inside one database cannot open master: show that database alone, and say why.
            res.Scope = "database";
            res.Notes.Add("This connection can only open its own database, so only that database is listed. Use the logical server's admin login (or a login created in master with the dbmanager role) to see every database.");
            await CollectAzureSingleAsync(t, res, ct);
            return;
        }
        await using (conn)
        {
            var sets = await SqlRunner.RunAsync(conn, """
                SELECT d.name, d.state_desc, d.create_date, d.compatibility_level, d.collation_name, d.is_read_only, d.recovery_model_desc,
                  so.edition, so.service_objective, so.elastic_pool_name, CAST(DATABASEPROPERTYEX(d.name, 'MaxSizeInBytes') AS bigint) AS max_bytes
                FROM sys.databases d LEFT JOIN sys.database_service_objectives so ON so.database_id = d.database_id
                WHERE d.name <> N'master' ORDER BY d.name;
                """, null, _opt.PanelTimeoutSeconds, 2000, ct);
            var set = sets.FirstOrDefault() ?? new ResultSetDto();
            foreach (var r in set.Rows)
            {
                var c = new Row(set.Columns, r);
                var max = c.D("max_bytes");
                res.Items.Add(new DbHealthItem
                {
                    Name = c.S("name"), State = c.S("state_desc"), CreateDate = c.Dt("create_date"), CompatLevel = (int?)c.D("compatibility_level"), Collation = c.S("collation_name"),
                    IsReadOnly = c.B("is_read_only"), Recovery = c.S("recovery_model_desc"), Tier = c.S("edition"), Objective = c.S("service_objective"), ElasticPool = c.S("elastic_pool_name"),
                    MaxSizeMb = max is > 0 ? max / 1048576.0 : null
                });
            }
            try
            {
                var u = await SqlRunner.RunAsync(conn, """
                    SELECT r.database_name, r.sku, r.dtu_limit, r.storage_in_megabytes, r.avg_cpu_percent, r.avg_data_io_percent, r.avg_log_write_percent, r.max_worker_percent, r.max_session_percent
                    FROM sys.resource_stats r
                    WHERE r.end_time = (SELECT MAX(x.end_time) FROM sys.resource_stats x WHERE x.database_name = r.database_name);
                    """, null, _opt.PanelTimeoutSeconds, 2000, ct);
                var us = u.FirstOrDefault();
                if (us is not null)
                {
                    var byName = res.Items.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
                    foreach (var r in us.Rows)
                    {
                        var c = new Row(us.Columns, r);
                        if (!byName.TryGetValue(c.S("database_name"), out var item)) continue;
                        item.SizeMb = c.D("storage_in_megabytes"); item.CpuPct = c.D("avg_cpu_percent"); item.DataIoPct = c.D("avg_data_io_percent");
                        item.LogWritePct = c.D("avg_log_write_percent"); item.WorkersPct = c.D("max_worker_percent"); item.SessionsPct = c.D("max_session_percent"); item.DtuLimit = c.D("dtu_limit");
                        if (item.MaxSizeMb is > 0 && item.SizeMb is { } s) item.UsedPct = Math.Round(s * 100 / item.MaxSizeMb.Value, 1);
                    }
                }
            }
            catch (SqlException ex)
            {
                res.Notes.Add("Size and usage figures need access to sys.resource_stats (server admin or dbmanager): " + MonitorService.FriendlyError(ex));
            }

            if (res.Items.Any(i => !string.IsNullOrEmpty(i.ElasticPool)))
            {
                try
                {
                    var pools = await SqlRunner.RunAsync(conn, """
                        SELECT p.elastic_pool_name, p.avg_cpu_percent, p.avg_data_io_percent, p.avg_storage_percent, p.max_worker_percent
                        FROM sys.elastic_pool_resource_stats p
                        WHERE p.end_time = (SELECT MAX(x.end_time) FROM sys.elastic_pool_resource_stats x WHERE x.elastic_pool_name = p.elastic_pool_name)
                          AND p.end_time > DATEADD(HOUR, -2, GETUTCDATE());
                        """, null, _opt.PanelTimeoutSeconds, 200, ct);
                    var ps = pools.FirstOrDefault();
                    if (ps is not null)
                        foreach (var r in ps.Rows)
                        {
                            var c = new Row(ps.Columns, r);
                            foreach (var item in res.Items.Where(i => string.Equals(i.ElasticPool, c.S("elastic_pool_name"), StringComparison.OrdinalIgnoreCase)))
                            { item.PoolCpuPct = c.D("avg_cpu_percent"); item.PoolDataIoPct = c.D("avg_data_io_percent"); item.PoolStoragePct = c.D("avg_storage_percent"); item.PoolWorkersPct = c.D("max_worker_percent"); }
                        }
                }
                catch (SqlException) { /* pool figures are a bonus: the per-database numbers above are what matters */ }
            }
        }
    }

    private async Task CollectAzureSingleAsync(MonitorTarget t, DbHealthResult res, CancellationToken ct)
    {
        await using var conn = await _targets.OpenAsync(t, null, ct);
        var sets = await SqlRunner.RunAsync(conn, """
            SELECT DB_NAME() AS name, CAST(DATABASEPROPERTYEX(DB_NAME(), 'Status') AS nvarchar(30)) AS state_desc,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'Edition') AS nvarchar(64)) AS edition, CAST(DATABASEPROPERTYEX(DB_NAME(), 'ServiceObjective') AS nvarchar(64)) AS service_objective,
              CAST(DATABASEPROPERTYEX(DB_NAME(), 'MaxSizeInBytes') AS bigint) AS max_bytes,
              CAST((SELECT SUM(CAST(size AS bigint)) FROM sys.database_files) * 8.0 / 1024 AS decimal(18,1)) AS size_mb,
              CAST((SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) FROM sys.database_files WHERE type_desc = N'ROWS') * 8.0 / 1024 AS decimal(18,1)) AS used_mb,
              (SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()) AS compatibility_level,
              rs.avg_cpu_percent, rs.avg_data_io_percent, rs.avg_log_write_percent, rs.max_worker_percent, rs.max_session_percent
            FROM (SELECT TOP (1) * FROM sys.dm_db_resource_stats ORDER BY end_time DESC) rs;
            """, null, _opt.PanelTimeoutSeconds, 5, ct);
        var set = sets.FirstOrDefault();
        if (set is null || set.Rows.Count == 0) return;
        var c = new Row(set.Columns, set.Rows[0]);
        var max = c.D("max_bytes"); var used = c.D("used_mb");
        res.Items.Add(new DbHealthItem
        {
            Name = c.S("name"), State = c.S("state_desc") is { Length: > 0 } st ? st.ToUpperInvariant() : "ONLINE", Tier = c.S("edition"), Objective = c.S("service_objective"),
            CompatLevel = (int?)c.D("compatibility_level"), SizeMb = used ?? c.D("size_mb"), MaxSizeMb = max is > 0 ? max / 1048576.0 : null,
            UsedPct = max is > 0 && used is { } u ? Math.Round(u * 100 / (max.Value / 1048576.0), 1) : null,
            CpuPct = c.D("avg_cpu_percent"), DataIoPct = c.D("avg_data_io_percent"), LogWritePct = c.D("avg_log_write_percent"), WorkersPct = c.D("max_worker_percent"), SessionsPct = c.D("max_session_percent")
        });
    }

    // ---------------------------------------------------------------- the health verdict (pure, unit-tested)

    public static void Assess(DbHealthItem i, SqlPlatform platform, AlertThresholds t, DateTime now)
    {
        i.Findings = new List<string>();
        i.Ignored = MonitorQueries.IsIgnored(i.Name, t.IgnoredDatabases);
        var worst = 0;
        void Flag(int sev, string text) { i.Findings.Add(text); worst = Math.Max(worst, sev); }

        if (!i.State.Equals("ONLINE", StringComparison.OrdinalIgnoreCase)) Flag(2, $"State is {i.State}");

        var online = i.State.Equals("ONLINE", StringComparison.OrdinalIgnoreCase);
        var isTemp = i.Name.Equals("tempdb", StringComparison.OrdinalIgnoreCase);
        var isModel = i.Name.Equals("model", StringComparison.OrdinalIgnoreCase);

        // Backups: SQL Server only (Azure SQL backs itself up), never for tempdb/model, and only when the history could be read.
        // System databases (master, model, msdb): only a backup older than a month is a warning, and none at all is not reported.
        if (platform == SqlPlatform.OnPrem && online && !isTemp && i.BackupKnown && BackupCadence.IsSystemDatabase(i.Name))
            foreach (var (sev, text) in BackupCadence.JudgeSystem(i.LastFull, i.LastDiff, now, t.SystemBackupDays)) Flag(sev, text);
        else if (platform == SqlPlatform.OnPrem && online && !isTemp && !isModel && i.BackupKnown)
        {
            // judged against the full backup interval (weekly by default) and the differentials in between, never against a day
            foreach (var (sev, text) in BackupCadence.Judge(i.LastFull, i.LastDiff, i.LastLog, now, t.FullBackupDays, t.BackupMaxHours)) Flag(sev, text);
            if (i.Recovery == "FULL" && !i.Name.Equals("master", StringComparison.OrdinalIgnoreCase) && i.LastFull is not null && (i.LastLog is null || (now - i.LastLog.Value).TotalHours > 24))
                Flag(1, i.LastLog is null ? "FULL recovery but no log backup recorded: the log cannot truncate" : $"No log backup for {(now - i.LastLog.Value).TotalHours:0} h (FULL recovery)");
        }
        if (i.LogUsedPct is { } lu)
        {
            if (lu >= t.LogUsedCrit) Flag(2, $"Transaction log {lu:0}% full");
            else if (lu >= t.LogUsedWarn) Flag(1, $"Transaction log {lu:0}% full");
        }
        if (i.LogReuseWait is "ACTIVE_TRANSACTION" or "REPLICATION" or "AVAILABILITY_REPLICA" or "DATABASE_MIRRORING" && (i.LogUsedPct ?? 0) >= 50)
            Flag(1, $"Log cannot truncate: {i.LogReuseWait}");
        if (platform == SqlPlatform.OnPrem && !isTemp && online)
        {
            if (i.LastCheckDb is null) Flag(1, "CHECKDB has never completed (or is not recorded)");
            else if ((now - i.LastCheckDb.Value).TotalDays > 30) Flag(1, $"Last CHECKDB {(now - i.LastCheckDb.Value).TotalDays:0} days ago");
        }
        if (i.AutoShrink) Flag(1, "AUTO_SHRINK is on");
        if (i.AutoClose) Flag(1, "AUTO_CLOSE is on");
        if (!string.IsNullOrEmpty(i.PageVerify) && !i.PageVerify.Equals("CHECKSUM", StringComparison.OrdinalIgnoreCase)) Flag(i.PageVerify.Equals("NONE", StringComparison.OrdinalIgnoreCase) ? 2 : 1, $"PAGE_VERIFY is {i.PageVerify}");

        if (i.UsedPct is { } up)
        {
            if (up >= 90) Flag(2, $"Storage {up:0}% of the {i.MaxSizeMb / 1024:0.#} GB limit");
            else if (up >= 80) Flag(1, $"Storage {up:0}% of the {i.MaxSizeMb / 1024:0.#} GB limit");
        }
        void Pct(double? v, string label, double warn, double crit)
        {
            if (v is not { } p) return;
            if (p >= crit) Flag(2, $"{label} {p:0}%"); else if (p >= warn) Flag(1, $"{label} {p:0}%");
        }
        Pct(i.CpuPct, "CPU", t.CpuWarn, t.CpuCrit); Pct(i.DataIoPct, "Data IO", t.IoWarn, t.IoCrit); Pct(i.LogWritePct, "Log IO", t.IoWarn, t.IoCrit);
        Pct(i.WorkersPct, "Workers", t.IoWarn, t.IoCrit); Pct(i.SessionsPct, "Sessions", t.IoWarn, t.IoCrit);

        // An ignored database is left out of the verdict entirely: no findings, no colour, so it never looks like a problem.
        if (i.Ignored) i.Findings = new List<string>();
        i.Health = i.Ignored ? "ignored" : worst >= 2 ? "crit" : worst == 1 ? "warn" : "ok";
    }

    /// <summary>One result row with null-safe typed access.</summary>
    private sealed class Row
    {
        private readonly List<string> _cols; private readonly object?[] _v;
        public Row(List<string> cols, object?[] v) { _cols = cols; _v = v; }
        private object? Get(string n) { var i = _cols.FindIndex(c => string.Equals(c, n, StringComparison.OrdinalIgnoreCase)); return i < 0 ? null : _v[i]; }
        public string S(string n) => Convert.ToString(Get(n), CultureInfo.InvariantCulture) ?? "";
        public double? D(string n) => Get(n) is { } v && double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : null;
        public bool B(string n) => Get(n) is bool b ? b : S(n) == "1" || S(n).Equals("true", StringComparison.OrdinalIgnoreCase);
        public DateTime? Dt(string n) => Get(n) is { } v && DateTime.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }
}
