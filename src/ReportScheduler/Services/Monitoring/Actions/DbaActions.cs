using System.Globalization;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Monitoring.Actions;

/// <summary>Secret: a password. It reaches SQL only as a parameter (never in the T-SQL text), is never shown, logged or audited, and is kept
/// encrypted with the run only until the job has used it.</summary>
public enum ParamType { Text, Number, Select, Bool, Path, Sql, Secret }

/// <summary>One input of an action form.</summary>
public sealed record ActionParam(string Key, string Label, ParamType Type, bool Required = true, string? Default = null, string[]? Options = null, string? Help = null, int? Min = null, int? Max = null);

/// <summary>The T-SQL an action will run, built from validated inputs only. Shown to the user before anything executes.</summary>
public sealed record ActionPlan(string Sql, string? Database, int TimeoutSeconds, string Summary, string[]? Warnings = null)
{
    /// <summary>Values sent as SQL parameters (passwords). The T-SQL refers to them by name, so they never appear in the text that is shown, stored or audited.</summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }
}

public sealed class ActionValidationException(string message) : Exception(message);

/// <summary>Reads and validates the values a user typed into an action form. Nothing here ever concatenates raw input into SQL: identifiers are bracket-quoted, strings are literal-escaped, numbers are parsed and range-checked.</summary>
public sealed class ActionInput
{
    public SqlPlatform Platform { get; init; }
    /// <summary>The database the user is looking at (also used when the form has no database field).</summary>
    public string? ContextDatabase { get; init; }
    public IReadOnlyDictionary<string, string?> Values { get; init; } = new Dictionary<string, string?>();

    private string? Raw(string key) => Values.TryGetValue(key, out var v) ? v?.Trim() : null;

    public string Text(string key, int max = 128, bool required = true)
    {
        var v = Raw(key);
        if (string.IsNullOrEmpty(v)) { if (required) throw new ActionValidationException($"'{key}' is required."); return ""; }
        if (v.Length > max) throw new ActionValidationException($"'{key}' is too long ({max} characters at most).");
        if (v.Any(char.IsControl)) throw new ActionValidationException($"'{key}' contains control characters.");
        return v;
    }

    /// <summary>Free text that may span lines (a job step's T-SQL). Still length-limited; it only ever reaches SQL as an escaped N'literal'.</summary>
    public string Multiline(string key, int max = 4000, bool required = true)
    {
        var v = Raw(key);
        if (string.IsNullOrWhiteSpace(v)) { if (required) throw new ActionValidationException($"'{key}' is required."); return ""; }
        if (v.Length > max) throw new ActionValidationException($"'{key}' is too long ({max} characters at most).");
        if (v.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t')) throw new ActionValidationException($"'{key}' contains control characters.");
        return v;
    }

    public string Database(string key = "database")
    {
        var v = Raw(key);
        if (string.IsNullOrEmpty(v)) v = ContextDatabase;
        if (string.IsNullOrWhiteSpace(v)) throw new ActionValidationException("Choose a database.");
        if (v.Length > 128 || v.Any(char.IsControl)) throw new ActionValidationException("That is not a valid database name.");
        return v;
    }

    /// <summary>A password: 1 to 128 characters, no control characters. Only ever sent to SQL as a parameter.</summary>
    public string Secret(string key, bool required = true)
    {
        var v = Values.TryGetValue(key, out var x) ? x : null;   // not trimmed: spaces are legal in a password
        if (string.IsNullOrEmpty(v)) { if (required) throw new ActionValidationException("Enter the password."); return ""; }
        if (v.Length > 128) throw new ActionValidationException("The password is too long (128 characters at most).");
        if (v.Any(char.IsControl)) throw new ActionValidationException("The password contains control characters.");
        return v;
    }

    public int Int(string key, int min, int max, int? def = null)
    {
        var v = Raw(key);
        if (string.IsNullOrEmpty(v)) { if (def is { } d) return d; throw new ActionValidationException($"'{key}' is required."); }
        if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) throw new ActionValidationException($"'{key}' must be a whole number.");
        if (n < min || n > max) throw new ActionValidationException($"'{key}' must be between {min:N0} and {max:N0}.");
        return n;
    }

    public int? OptionalInt(string key, int min, int max) => string.IsNullOrEmpty(Raw(key)) ? null : Int(key, min, max);

    public bool Bool(string key, bool def = false)
    {
        var v = Raw(key);
        return string.IsNullOrEmpty(v) ? def : v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1" || v.Equals("on", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A dotted IPv4 address, normalised (leading zeros removed). Anything else is refused.</summary>
    public string Ipv4(string key)
    {
        var v = Text(key, 15);
        var parts = v.Split('.');
        if (parts.Length != 4 || parts.Any(p => p.Length is 0 or > 3 || !p.All(char.IsAsciiDigit) || int.Parse(p, CultureInfo.InvariantCulture) > 255))
            throw new ActionValidationException($"'{key}' must be an IPv4 address such as 203.0.113.7.");
        return string.Join('.', parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)));
    }

    public static uint IpValue(string ipv4) => ipv4.Split('.').Aggregate(0u, (acc, p) => (acc << 8) | uint.Parse(p, CultureInfo.InvariantCulture));

    /// <summary>Letters, digits and underscores (and optionally dashes): service objective and pool names. Nothing else is allowed through.</summary>
    public string Identifier(string key, int max, bool allowDash = false)
    {
        var v = Text(key, max);
        if (!v.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || (allowDash && c == '-')))
            throw new ActionValidationException($"'{key}' may only contain letters, digits and underscores{(allowDash ? " and dashes" : "")}.");
        return v;
    }

    /// <summary>Returns the canonical spelling from <paramref name="allowed"/>, so user text never reaches the SQL.</summary>
    public string Choice(string key, params string[] allowed)
    {
        var v = Raw(key);
        var hit = allowed.FirstOrDefault(a => a.Equals(v, StringComparison.OrdinalIgnoreCase));
        return hit ?? throw new ActionValidationException($"'{key}' must be one of: {string.Join(", ", allowed)}.");
    }

    /// <summary>A backup / restore target: a Windows path, a UNC share or an https:// blob URL.</summary>
    public string BackupTarget(string key = "target")
    {
        var v = Text(key, 400);
        if (!(v.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(v, @"^([A-Za-z]:\\|\\\\)")))
            throw new ActionValidationException("The backup location must be a full path (D:\\Backups\\x.bak or \\\\server\\share\\x.bak) or an https:// blob URL.");
        return v;
    }
}

/// <summary>The T-SQL quoting helpers.</summary>
public static class Sql
{
    /// <summary>[bracket-quoted identifier]; a closing bracket inside the name is doubled, so a name can never break out.</summary>
    public static string Q(string name) => "[" + name.Replace("]", "]]") + "]";
    /// <summary>N'string literal'</summary>
    public static string Lit(string s) => "N'" + s.Replace("'", "''") + "'";
    public static string Obj(string schema, string table) => Q(schema) + "." + Q(table);
}

public sealed record ActionDef(string Key, string Label, string Category, string Description, ActionParam[] Params, bool NeedsDatabase, bool Destructive,
    SqlPlatform[] Platforms, Func<ActionInput, ActionPlan> Plan)
{
    public bool Supports(SqlPlatform p) => Platforms.Contains(p);

    /// <summary>Actions that change no data or schema: a DBA can run them on any server, even one without Allow changes (still previewed, confirmed and audited).</summary>
    private static readonly HashSet<string> NoDataChangeKeys = new(StringComparer.OrdinalIgnoreCase) { "backup", "restore_verify" };
    public bool ChangesData => !NoDataChangeKeys.Contains(Key);

    /// <summary>Builds the plan after filling every missing or empty field with the form's default, so the API, the health-check fixes and the UI behave the same.</summary>
    public ActionPlan Build(ActionInput input)
    {
        var merged = new Dictionary<string, string?>(input.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var p in Params)
            if (p.Default is not null && string.IsNullOrWhiteSpace(merged.GetValueOrDefault(p.Key))) merged[p.Key] = p.Default;
        return Plan(new ActionInput { Platform = input.Platform, ContextDatabase = input.ContextDatabase, Values = merged });
    }
}

public static partial class DbaActions
{
    private static readonly SqlPlatform[] All = { SqlPlatform.OnPrem, SqlPlatform.ManagedInstance, SqlPlatform.AzureDb };
    private static readonly SqlPlatform[] Server = { SqlPlatform.OnPrem, SqlPlatform.ManagedInstance };
    private static readonly SqlPlatform[] OnPremOnly = { SqlPlatform.OnPrem };
    private static readonly SqlPlatform[] AzureOnly = { SqlPlatform.AzureDb };
    private const string AzureCategory = "Azure SQL";

    private static readonly string[] DayNames = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };

    /// <summary>sp_add_job + sp_add_jobstep + sp_add_jobschedule + sp_add_jobserver in one batch; a failure part-way removes the half-made job.</summary>
    internal static ActionPlan JobCreate(ActionInput i)
    {
        var name = i.Text("job", 128);
        var desc = i.Text("description", 400, required: false);
        var cmd = i.Multiline("command", 4000);
        var db = i.Text("step_database", 128);
        var schedule = i.Choice("schedule", "None (run manually)", "Daily", "Weekly", "Every N minutes", "Every N hours");
        var enabled = i.Bool("enabled", true);
        var n = Sql.Lit(name);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("BEGIN TRY");
        sb.AppendLine($"  EXEC msdb.dbo.sp_add_job @job_name = {n}, @enabled = {(enabled ? 1 : 0)}{(desc.Length > 0 ? ", @description = " + Sql.Lit(desc) : "")};");
        sb.AppendLine($"  EXEC msdb.dbo.sp_add_jobstep @job_name = {n}, @step_name = N'Step 1', @subsystem = N'TSQL', @database_name = {Sql.Lit(db)}, @command = {Sql.Lit(cmd)};");

        string? summarySchedule = null;
        if (schedule != "None (run manually)")
        {
            var start = i.Text("start_time", 5, required: false);
            if (start.Length == 0) start = "02:00";
            if (!System.Text.RegularExpressions.Regex.IsMatch(start, @"^([01]?\d|2[0-3]):[0-5]\d$")) throw new ActionValidationException("'start_time' must look like 02:30 (24-hour).");
            var hhmm = start.Split(':');
            var time = int.Parse(hhmm[0], CultureInfo.InvariantCulture) * 10000 + int.Parse(hhmm[1], CultureInfo.InvariantCulture) * 100;
            int freqType = 4, interval = 1, subType = 1, subInterval = 0, recurrence = 0;
            switch (schedule)
            {
                case "Daily": summarySchedule = $"daily at {start}"; break;
                case "Weekly":
                {
                    var days = i.Text("days", 60).Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var mask = 0;
                    foreach (var d in days)
                    {
                        var ix = Array.FindIndex(DayNames, x => d.StartsWith(x, StringComparison.OrdinalIgnoreCase));
                        if (ix < 0) throw new ActionValidationException($"'{d}' is not a day. Use Mon,Tue,Wed,Thu,Fri,Sat,Sun.");
                        mask |= 1 << ix;
                    }
                    if (mask == 0) throw new ActionValidationException("Choose at least one day.");
                    freqType = 8; interval = mask; recurrence = 1; summarySchedule = $"weekly ({string.Join(",", days)}) at {start}"; break;
                }
                case "Every N minutes": subType = 4; subInterval = i.Int("every", 1, 1440, 15); summarySchedule = $"every {subInterval} min from {start}"; break;
                default: subType = 8; subInterval = i.Int("every", 1, 24, 1); summarySchedule = $"every {subInterval} h from {start}"; break;
            }
            sb.AppendLine($"  EXEC msdb.dbo.sp_add_jobschedule @job_name = {n}, @name = {Sql.Lit(name + " schedule")}, @enabled = 1, @freq_type = {freqType}, @freq_interval = {interval}, @freq_subday_type = {subType}, @freq_subday_interval = {subInterval}, @freq_recurrence_factor = {recurrence}, @active_start_time = {time};");
        }
        sb.AppendLine($"  EXEC msdb.dbo.sp_add_jobserver @job_name = {n}, @server_name = N'(local)';");
        sb.AppendLine("END TRY");
        sb.AppendLine("BEGIN CATCH");
        sb.AppendLine($"  IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs WHERE name = {n}) EXEC msdb.dbo.sp_delete_job @job_name = {n};");
        sb.AppendLine("  THROW;");
        sb.AppendLine("END CATCH;");
        return new ActionPlan(sb.ToString(), "msdb", 120, $"Create job {name}" + (summarySchedule is null ? " (manual)" : " — " + summarySchedule),
            new[] { "The step runs under the SQL Server Agent service account (or the job owner's proxy), not under your login." });
    }

    private static ActionParam Db(bool required = true) => new("database", "Database", ParamType.Text, required, Help: "The database to act on.");
    private static ActionParam Schema => new("schema", "Schema", ParamType.Text, true, "dbo");
    private static ActionParam Table => new("table", "Table", ParamType.Text);

    /// <summary>The sp_configure options the toolbox may change, with the allowed range.</summary>
    public static readonly IReadOnlyDictionary<string, (int Min, int Max)> ServerConfigs = new Dictionary<string, (int, int)>
    {
        ["max server memory (MB)"] = (128, 2147483647),
        ["min server memory (MB)"] = (0, 2147483647),
        ["max degree of parallelism"] = (0, 64),
        ["cost threshold for parallelism"] = (0, 32767),
        ["optimize for ad hoc workloads"] = (0, 1),
        ["backup compression default"] = (0, 1),
        ["remote admin connections"] = (0, 1),
    };

    public static readonly IReadOnlyList<ActionDef> Catalog = new List<ActionDef>
    {
        // ------------------------------------------------------------------ integrity
        new("checkdb", "Check database integrity (DBCC CHECKDB)", "Integrity", "Finds corruption. Heavy on IO: run it off-peak. PHYSICAL_ONLY is much faster and still catches the common problems.",
            new[] { Db(), new ActionParam("mode", "Mode", ParamType.Select, true, "PHYSICAL_ONLY", new[] { "PHYSICAL_ONLY", "FULL" }) }, true, false, All,
            i => { var db = i.Database(); var mode = i.Choice("mode", "PHYSICAL_ONLY", "FULL");
                return new ActionPlan($"DBCC CHECKDB ({Sql.Lit(db)}) WITH NO_INFOMSGS{(mode == "PHYSICAL_ONLY" ? ", PHYSICAL_ONLY" : "")};", db, 4 * 3600, $"CHECKDB {db} ({mode})",
                    mode == "FULL" ? new[] { "A full CHECKDB reads every page and can take hours on a big database." } : null); }),

        // ------------------------------------------------------------------ indexes & statistics
        new("index_rebuild", "Rebuild an index", "Indexes & statistics", "Rebuilds one index (or all indexes of a table) and refreshes its statistics. ONLINE keeps the table usable but needs Enterprise edition or Azure SQL.",
            new[] { Db(), Schema, Table, new ActionParam("index", "Index (empty = all indexes of the table)", ParamType.Text, false), new ActionParam("online", "Online", ParamType.Bool, false, "false"),
                    new ActionParam("maxdop", "MAXDOP (empty = server default)", ParamType.Number, false, Min: 1, Max: 64), new ActionParam("sort_in_tempdb", "Sort in tempdb", ParamType.Bool, false, "false") }, true, false, All,
            i => { var db = i.Database(); var obj = Sql.Obj(i.Text("schema"), i.Text("table")); var idx = i.Text("index", required: false);
                var opts = new List<string>(); if (i.Bool("online")) opts.Add("ONLINE = ON"); if (i.OptionalInt("maxdop", 1, 64) is { } md) opts.Add($"MAXDOP = {md}"); if (i.Bool("sort_in_tempdb")) opts.Add("SORT_IN_TEMPDB = ON");
                return new ActionPlan($"ALTER INDEX {(idx.Length == 0 ? "ALL" : Sql.Q(idx))} ON {obj} REBUILD{(opts.Count > 0 ? " WITH (" + string.Join(", ", opts) + ")" : "")};", db, 4 * 3600,
                    $"Rebuild {(idx.Length == 0 ? "all indexes" : idx)} on {obj}", i.Bool("online") ? null : new[] { "An offline rebuild locks the table for the duration." }); }),

        new("index_reorganize", "Reorganize an index", "Indexes & statistics", "A lighter, always-online defragmentation (use for 5-30% fragmentation).",
            new[] { Db(), Schema, Table, new ActionParam("index", "Index (empty = all indexes of the table)", ParamType.Text, false) }, true, false, All,
            i => { var db = i.Database(); var obj = Sql.Obj(i.Text("schema"), i.Text("table")); var idx = i.Text("index", required: false);
                return new ActionPlan($"ALTER INDEX {(idx.Length == 0 ? "ALL" : Sql.Q(idx))} ON {obj} REORGANIZE;", db, 4 * 3600, $"Reorganize {(idx.Length == 0 ? "all indexes" : idx)} on {obj}"); }),

        new("index_maintenance", "Maintain all fragmented indexes in a database", "Indexes & statistics", "The classic nightly job in one click: reorganizes indexes at 5-30% fragmentation and rebuilds those above 30%, biggest first, up to a limit per run.",
            new[] { Db(), new ActionParam("min_pages", "Ignore indexes smaller than (pages)", ParamType.Number, true, "1000", Min: 100, Max: 100000000), new ActionParam("rebuild_at", "Rebuild at fragmentation %", ParamType.Number, true, "30", Min: 10, Max: 100),
                    new ActionParam("reorg_at", "Reorganize at fragmentation %", ParamType.Number, true, "5", Min: 1, Max: 99), new ActionParam("max_indexes", "At most this many indexes", ParamType.Number, true, "25", Min: 1, Max: 500),
                    new ActionParam("online", "Rebuild online", ParamType.Bool, false, "false") }, true, false, All,
            i => { var db = i.Database(); var pages = i.Int("min_pages", 100, 100_000_000, 1000); var rebuild = i.Int("rebuild_at", 10, 100, 30); var reorg = i.Int("reorg_at", 1, 99, 5); var max = i.Int("max_indexes", 1, 500, 25);
                if (reorg >= rebuild) throw new ActionValidationException("The reorganize threshold must be lower than the rebuild threshold.");
                var online = i.Bool("online");
                var sql = $@"SET NOCOUNT ON;
DECLARE @stmt nvarchar(max), @name nvarchar(300), @frag float, @done int = 0;
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
  SELECT TOP ({max}) N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON ' + QUOTENAME(OBJECT_SCHEMA_NAME(ips.object_id)) + N'.' + QUOTENAME(OBJECT_NAME(ips.object_id))
         + CASE WHEN ips.avg_fragmentation_in_percent >= {rebuild} THEN N' REBUILD' + {(online ? "N' WITH (ONLINE = ON)'" : "N''")} ELSE N' REORGANIZE' END,
         QUOTENAME(OBJECT_SCHEMA_NAME(ips.object_id)) + N'.' + QUOTENAME(OBJECT_NAME(ips.object_id)) + N'.' + QUOTENAME(i.name), ips.avg_fragmentation_in_percent
  FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') ips
  JOIN sys.indexes i ON i.object_id = ips.object_id AND i.index_id = ips.index_id
  WHERE ips.index_id > 0 AND ips.page_count >= {pages} AND ips.avg_fragmentation_in_percent >= {reorg} AND ips.alloc_unit_type_desc = N'IN_ROW_DATA'
    AND OBJECTPROPERTY(ips.object_id, 'IsMsShipped') = 0 AND i.is_disabled = 0 AND i.type IN (1, 2)
  ORDER BY ips.avg_fragmentation_in_percent * ips.page_count DESC;
OPEN c; FETCH NEXT FROM c INTO @stmt, @name, @frag;
WHILE @@FETCH_STATUS = 0
BEGIN
  BEGIN TRY EXEC (@stmt); SET @done += 1; PRINT CONCAT(N'OK    ', @name, N'  (', CAST(@frag AS decimal(5,1)), N'% fragmented)');
  END TRY BEGIN CATCH PRINT CONCAT(N'FAILED ', @name, N': ', ERROR_MESSAGE()); END CATCH
  FETCH NEXT FROM c INTO @stmt, @name, @frag;
END
CLOSE c; DEALLOCATE c;
PRINT CONCAT(N'Done: ', @done, N' index(es) maintained.');";
                return new ActionPlan(sql, db, 8 * 3600, $"Index maintenance in {db} (reorganize ≥{reorg}%, rebuild ≥{rebuild}%, max {max})", online ? null : new[] { "Offline rebuilds lock their table while they run." }); }),

        new("update_statistics", "Update statistics", "Indexes & statistics", "Refreshes the optimizer's statistics for one table (or one statistic).",
            new[] { Db(), Schema, Table, new ActionParam("stats", "Statistic (empty = all on the table)", ParamType.Text, false), new ActionParam("mode", "Sampling", ParamType.Select, true, "FULLSCAN", new[] { "FULLSCAN", "SAMPLE 50 PERCENT", "SAMPLE 25 PERCENT", "SAMPLE 10 PERCENT", "DEFAULT" }) }, true, false, All,
            i => { var db = i.Database(); var obj = Sql.Obj(i.Text("schema"), i.Text("table")); var st = i.Text("stats", required: false); var mode = i.Choice("mode", "FULLSCAN", "SAMPLE 50 PERCENT", "SAMPLE 25 PERCENT", "SAMPLE 10 PERCENT", "DEFAULT");
                return new ActionPlan($"UPDATE STATISTICS {obj}{(st.Length > 0 ? " " + Sql.Q(st) : "")}{(mode == "DEFAULT" ? "" : " WITH " + mode)};", db, 3600, $"Update statistics on {obj} ({mode})"); }),

        new("index_create", "Create an index", "Indexes & statistics", "Creates a nonclustered index, for example one SQL Server reported as missing. Key columns first (equality, then inequality), then included columns.",
            new[] { Db(), Schema, Table, new ActionParam("columns", "Key columns (comma separated)", ParamType.Text, Help: "CustomerId, OrderDate"),
                    new ActionParam("include", "Included columns (comma separated)", ParamType.Text, false), new ActionParam("name", "Index name (empty = generated)", ParamType.Text, false),
                    new ActionParam("online", "Online", ParamType.Bool, false, "false") }, true, false, All,
            i => { var db = i.Database(); var obj = Sql.Obj(i.Text("schema"), i.Text("table"));
                var keys = IndexColumns(i.Text("columns"), "key"); var inc = IndexColumns(i.Text("include", required: false), "included");
                if (keys.Count == 0) throw new ActionValidationException("Give at least one key column.");
                if (inc.Intersect(keys, StringComparer.OrdinalIgnoreCase).Any()) throw new ActionValidationException("A column cannot be both a key and an included column.");
                var name = i.Text("name", required: false);
                if (name.Length == 0) name = GeneratedIndexName(i.Text("table"), keys, inc);
                if (name.Length > 128) throw new ActionValidationException("The index name is longer than 128 characters.");
                var sql = $"CREATE NONCLUSTERED INDEX {Sql.Q(name)} ON {obj} ({string.Join(", ", keys.Select(Sql.Q))})" + (inc.Count > 0 ? $" INCLUDE ({string.Join(", ", inc.Select(Sql.Q))})" : "") + (i.Bool("online") ? " WITH (ONLINE = ON)" : "") + ";";
                return new ActionPlan(sql, db, 4 * 3600, $"Create index {name} on {obj}", new[] { "Every index slows inserts and updates on the table a little and takes space: create the ones that are used often." }); }),

        new("update_stats_all", "Update statistics for the whole database (sp_updatestats)", "Indexes & statistics", "Updates every statistic that has changed. Cheap and safe after a big load.",
            new[] { Db() }, true, false, All, i => { var db = i.Database(); return new ActionPlan("EXEC sys.sp_updatestats;", db, 4 * 3600, $"sp_updatestats in {db}"); }),

        new("recompile", "Mark an object for recompile", "Indexes & statistics", "Forces fresh execution plans for a table, view or procedure on its next use.",
            new[] { Db(), Schema, new ActionParam("table", "Object name", ParamType.Text) }, true, false, All,
            i => { var db = i.Database(); var obj = Sql.Obj(i.Text("schema"), i.Text("table")); return new ActionPlan($"EXEC sys.sp_recompile {Sql.Lit(obj)};", db, 120, $"sp_recompile {obj}"); }),

        // ------------------------------------------------------------------ backups
        new("backup", "Back up a database", "Backup & restore", "Native backup to a disk path, a share or an Azure blob URL (needs a credential on the server). On Managed Instance only COPY_ONLY backups to a URL are possible.",
            new[] { Db(), new ActionParam("type", "Type", ParamType.Select, true, "Full", new[] { "Full", "Differential", "Log" }), new ActionParam("target", "Backup file or URL", ParamType.Path, Help: @"D:\Backups\Sales.bak, \\fileserver\sql\Sales.bak or https://account.blob.core.windows.net/container/Sales.bak"),
                    new ActionParam("copy_only", "COPY_ONLY (does not disturb the backup chain)", ParamType.Bool, false, "true"), new ActionParam("compression", "Compress", ParamType.Bool, false, "true"), new ActionParam("verify", "Verify the backup afterwards", ParamType.Bool, false, "true") }, true, false, Server,
            i => { var db = i.Database(); var type = i.Choice("type", "Full", "Differential", "Log"); var target = i.BackupTarget(); var url = target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                var copyOnly = i.Bool("copy_only", true); if (i.Platform == SqlPlatform.ManagedInstance && (!copyOnly || !url || type != "Full")) throw new ActionValidationException("Managed Instance only allows COPY_ONLY full backups to a URL.");
                if (type == "Log" && copyOnly) { /* COPY_ONLY log backups are allowed and keep the chain */ }
                var opts = new List<string> { "CHECKSUM", "STATS = 10" }; if (copyOnly) opts.Insert(0, "COPY_ONLY"); if (type == "Differential") opts.Insert(0, "DIFFERENTIAL");
                var dest = url ? $"URL = {Sql.Lit(target)}" : $"DISK = {Sql.Lit(target)}"; var verb = type == "Log" ? "BACKUP LOG" : "BACKUP DATABASE";
                var plain = $"{verb} {Sql.Q(db)} TO {dest} WITH {string.Join(", ", opts)};";
                // SQL Server Express (engine edition 4) cannot compress a backup and refuses the whole statement, so it gets the same backup uncompressed.
                var backup = i.Bool("compression", true)
                    ? $"IF CAST(SERVERPROPERTY('EngineEdition') AS int) = 4   -- Express: backup compression is not available\n    {plain}\nELSE\n    {verb} {Sql.Q(db)} TO {dest} WITH {string.Join(", ", opts)}, COMPRESSION;"
                    : plain;
                var sql = backup + (i.Bool("verify", true) ? $"\nRESTORE VERIFYONLY FROM {dest} WITH CHECKSUM;" : "");
                return new ActionPlan(sql, "master", 8 * 3600, $"{type} backup of {db} to {target}", type == "Differential" || type == "Log" ? new[] { "This must have a recent full backup behind it to be restorable." } : null); }),

        new("restore_verify", "Verify a backup file (RESTORE VERIFYONLY)", "Backup & restore", "Checks that a backup file is readable and complete without restoring it.",
            new[] { new ActionParam("target", "Backup file or URL", ParamType.Path) }, false, false, Server,
            i => { var target = i.BackupTarget(); var url = target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                return new ActionPlan($"RESTORE VERIFYONLY FROM {(url ? "URL" : "DISK")} = {Sql.Lit(target)} WITH CHECKSUM;", "master", 4 * 3600, $"Verify {target}"); }),

        // ------------------------------------------------------------------ files & log
        new("shrink_file", "Shrink a database or log file", "Files & space", "Last resort for a runaway log: shrinking fragments indexes and the file will grow again. Prefer fixing the cause (open transaction, missing log backup).",
            new[] { Db(), new ActionParam("file", "Logical file name", ParamType.Text, Help: "As shown in the Files & space panel."), new ActionParam("target_mb", "Shrink to (MB)", ParamType.Number, true, Min: 1, Max: 100_000_000) }, true, true, All,
            i => { var db = i.Database(); var file = i.Text("file"); var mb = i.Int("target_mb", 1, 100_000_000);
                return new ActionPlan($"DBCC SHRINKFILE ({Sql.Lit(file)}, {mb});", db, 4 * 3600, $"Shrink {file} in {db} to {mb:N0} MB", new[] { "Shrinking a data file fragments its indexes.", "The file regrows by its autogrowth setting if it is needed again." }); }),

        new("grow_file", "Grow a database file", "Files & space", "Pre-sizes a file so it does not autogrow during business hours.",
            new[] { Db(), new ActionParam("file", "Logical file name", ParamType.Text), new ActionParam("size_mb", "New size (MB)", ParamType.Number, true, Min: 1, Max: 100_000_000) }, true, false, OnPremOnly,
            i => { var db = i.Database(); var file = i.Text("file"); var mb = i.Int("size_mb", 1, 100_000_000);
                return new ActionPlan($"ALTER DATABASE {Sql.Q(db)} MODIFY FILE (NAME = {Sql.Q(file)}, SIZE = {mb}MB);", "master", 1800, $"Grow {file} of {db} to {mb:N0} MB"); }),

        new("autogrowth", "Set a file's autogrowth", "Files & space", "Replaces tiny or percentage growth with a sensible fixed step.",
            new[] { Db(), new ActionParam("file", "Logical file name", ParamType.Text), new ActionParam("growth_mb", "Grow by (MB)", ParamType.Number, true, "512", Min: 1, Max: 100_000) }, true, false, OnPremOnly,
            i => { var db = i.Database(); var file = i.Text("file"); var mb = i.Int("growth_mb", 1, 100_000, 512);
                return new ActionPlan($"ALTER DATABASE {Sql.Q(db)} MODIFY FILE (NAME = {Sql.Q(file)}, FILEGROWTH = {mb}MB);", "master", 600, $"Autogrowth of {file} in {db}: {mb} MB"); }),

        // ------------------------------------------------------------------ database settings
        new("set_recovery", "Change the recovery model", "Database settings", "FULL needs regular log backups. SIMPLE discards the log at each checkpoint and breaks the log backup chain.",
            new[] { Db(), new ActionParam("model", "Recovery model", ParamType.Select, true, "FULL", new[] { "FULL", "SIMPLE", "BULK_LOGGED" }) }, true, true, OnPremOnly,
            i => { var db = i.Database(); var m = i.Choice("model", "FULL", "SIMPLE", "BULK_LOGGED");
                return new ActionPlan($"ALTER DATABASE {Sql.Q(db)} SET RECOVERY {m};", "master", 300, $"{db}: recovery model → {m}", m == "SIMPLE" ? new[] { "Switching to SIMPLE breaks the log backup chain: take a full backup afterwards if you go back to FULL." } : new[] { "After switching to FULL, take a full backup to start the log chain." }); }),

        new("set_compat", "Change the compatibility level", "Database settings", "Controls which optimizer behaviour the database uses. Test first: plans can change.",
            new[] { Db(), new ActionParam("level", "Compatibility level", ParamType.Select, true, "150", new[] { "100", "110", "120", "130", "140", "150", "160", "170" }) }, true, true, All,
            i => { var db = i.Database(); var l = i.Choice("level", "100", "110", "120", "130", "140", "150", "160", "170");
                return new ActionPlan($"ALTER DATABASE {Sql.Q(db)} SET COMPATIBILITY_LEVEL = {l};", db, 300, $"{db}: compatibility level → {l}", new[] { "Queries can get different plans. Turn Query Store on first so a regression can be reverted." }); }),

        new("set_option", "Change a database option", "Database settings", "A safe list of options DBAs change most often.",
            new[] { Db(), new ActionParam("option", "Option", ParamType.Select, true, "AUTO_SHRINK", new[] { "AUTO_SHRINK", "AUTO_CLOSE", "AUTO_CREATE_STATISTICS", "AUTO_UPDATE_STATISTICS", "AUTO_UPDATE_STATISTICS_ASYNC", "PAGE_VERIFY", "PARAMETERIZATION" }),
                    new ActionParam("value", "Value", ParamType.Select, true, "OFF", new[] { "ON", "OFF", "CHECKSUM", "NONE", "SIMPLE", "FORCED" }) }, true, false, All,
            i => { var db = i.Database(); var o = i.Choice("option", "AUTO_SHRINK", "AUTO_CLOSE", "AUTO_CREATE_STATISTICS", "AUTO_UPDATE_STATISTICS", "AUTO_UPDATE_STATISTICS_ASYNC", "PAGE_VERIFY", "PARAMETERIZATION");
                var v = i.Choice("value", "ON", "OFF", "CHECKSUM", "NONE", "SIMPLE", "FORCED");
                var ok = o switch { "PAGE_VERIFY" => v is "CHECKSUM" or "NONE", "PARAMETERIZATION" => v is "SIMPLE" or "FORCED", _ => v is "ON" or "OFF" };
                if (!ok) throw new ActionValidationException($"{v} is not a valid value for {o}.");
                return new ActionPlan($"ALTER DATABASE {Sql.Q(db)} SET {o} {v};", db, 300, $"{db}: {o} = {v}"); }),

        new("set_online", "Bring a database online", "Database settings", "Brings an OFFLINE or RECOVERY_PENDING database online. A SUSPECT database needs a restore or repair first.",
            new[] { Db() }, true, false, Server,
            i => { var db = i.Database(); return new ActionPlan($"ALTER DATABASE {Sql.Q(db)} SET ONLINE;", "master", 600, $"Bring {db} online"); }),

        new("query_store", "Query Store: turn on, off or clear", "Database settings", "Query Store keeps query history and plans: the safety net for plan regressions. ALL captures every statement (best for audits).",
            new[] { Db(), new ActionParam("mode", "Action", ParamType.Select, true, "ON (capture ALL)", new[] { "ON (capture ALL)", "ON (capture AUTO)", "OFF", "CLEAR (delete all history)" }) }, true, false, All,
            i => { var db = i.Database(); var m = i.Choice("mode", "ON (capture ALL)", "ON (capture AUTO)", "OFF", "CLEAR (delete all history)");
                var sql = m switch { "ON (capture ALL)" => $"ALTER DATABASE {Sql.Q(db)} SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);", "ON (capture AUTO)" => $"ALTER DATABASE {Sql.Q(db)} SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = AUTO);",
                    "OFF" => $"ALTER DATABASE {Sql.Q(db)} SET QUERY_STORE = OFF;", _ => $"ALTER DATABASE {Sql.Q(db)} SET QUERY_STORE CLEAR;" };
                return new ActionPlan(sql, db, 300, $"{db}: Query Store {m}", m.StartsWith("CLEAR") ? new[] { "All Query Store history of this database is deleted." } : null); }),

        new("qs_force_plan", "Query Store: force a plan", "Database settings", "Pins a query to a known-good plan (get ids from Performance → Query Store).",
            new[] { Db(), new ActionParam("query_id", "Query id", ParamType.Number, true, Min: 1, Max: int.MaxValue), new ActionParam("plan_id", "Plan id", ParamType.Number, true, Min: 1, Max: int.MaxValue), new ActionParam("mode", "Action", ParamType.Select, true, "Force", new[] { "Force", "Unforce" }) }, true, false, All,
            i => { var db = i.Database(); var q = i.Int("query_id", 1, int.MaxValue); var p = i.Int("plan_id", 1, int.MaxValue); var m = i.Choice("mode", "Force", "Unforce");
                return new ActionPlan($"EXEC sys.sp_query_store_{(m == "Force" ? "force" : "unforce")}_plan @query_id = {q}, @plan_id = {p};", db, 120, $"{m} plan {p} for query {q} in {db}"); }),

        new("scoped_config", "Change a database-scoped setting", "Database settings", "MAXDOP, parameter sniffing, legacy cardinality estimation: per database, without touching the server.",
            new[] { Db(), new ActionParam("option", "Setting", ParamType.Select, true, "MAXDOP", new[] { "MAXDOP", "PARAMETER_SNIFFING", "LEGACY_CARDINALITY_ESTIMATION", "QUERY_OPTIMIZER_HOTFIXES" }),
                    new ActionParam("value", "Value (MAXDOP: a number, others: ON or OFF)", ParamType.Text) }, true, false, All,
            i => { var db = i.Database(); var o = i.Choice("option", "MAXDOP", "PARAMETER_SNIFFING", "LEGACY_CARDINALITY_ESTIMATION", "QUERY_OPTIMIZER_HOTFIXES");
                var v = o == "MAXDOP" ? i.Int("value", 0, 64).ToString(CultureInfo.InvariantCulture) : i.Choice("value", "ON", "OFF");
                return new ActionPlan($"ALTER DATABASE SCOPED CONFIGURATION SET {o} = {v};", db, 120, $"{db}: {o} = {v}"); }),

        // ------------------------------------------------------------------ server configuration
        new("server_config", "Change a server setting (sp_configure)", "Server settings", "The settings DBAs tune first. Takes effect immediately (RECONFIGURE).",
            new[] { new ActionParam("name", "Setting", ParamType.Select, true, "max degree of parallelism", ServerConfigs.Keys.ToArray()), new ActionParam("value", "Value", ParamType.Number, true, Min: 0, Max: int.MaxValue, Help: "max server memory (MB): leave memory for the OS (about 80% of RAM on a dedicated server). MAXDOP: usually 8 or fewer. Cost threshold: 50 is a common start.") }, false, false, OnPremOnly,
            i => { var name = i.Choice("name", ServerConfigs.Keys.ToArray()); var (min, max) = ServerConfigs[name]; var v = i.Int("value", min, max);
                return new ActionPlan($"EXEC sys.sp_configure N'show advanced options', 1; RECONFIGURE;\nEXEC sys.sp_configure {Sql.Lit(name)}, {v}; RECONFIGURE;", "master", 120, $"{name} = {v}",
                    name == "max server memory (MB)" ? new[] { "Setting this too low starves SQL Server; too high starves the operating system." } : null); }),

        new("clear_waits", "Clear wait statistics", "Server settings", "Resets the cumulative wait stats so you can measure from now. Does not affect queries.",
            Array.Empty<ActionParam>(), false, false, Server, _ => new ActionPlan("DBCC SQLPERF (N'sys.dm_os_wait_stats', CLEAR);", "master", 60, "Clear wait statistics")),

        new("flush_plan_cache", "Clear the plan cache of a database", "Server settings", "Forces every query in the database to compile a new plan on its next run (a short CPU spike). Use after fixing a bad plan.",
            new[] { Db() }, true, false, All, i => { var db = i.Database(); return new ActionPlan("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;", db, 120, $"Clear the plan cache of {db}", new[] { "Expect a short CPU increase while plans recompile." }); }),

        new("cycle_errorlog", "Start a new error log file", "Server settings", "Keeps the current error log readable by starting a fresh file.",
            Array.Empty<ActionParam>(), false, false, Server, _ => new ActionPlan("EXEC sys.sp_cycle_errorlog;", "master", 60, "Cycle the error log")),

        // ------------------------------------------------------------------ SQL Server Agent
        new("job_create", "Create an Agent job", "SQL Server Agent", "Creates a job with one T-SQL step and, if you choose, a schedule. The job is created on this server only; nothing runs until its schedule fires or you start it.",
            new[] { new ActionParam("job", "Job name", ParamType.Text, Help: "Up to 128 characters."),
                    new ActionParam("description", "Description", ParamType.Text, false),
                    new ActionParam("command", "T-SQL to run", ParamType.Sql, Help: "The step text, for example: EXEC dbo.usp_NightlyLoad;  or  BACKUP DATABASE [Sales] TO DISK = N'D:\\Backups\\Sales.bak' WITH COPY_ONLY;"),
                    new ActionParam("step_database", "Run in database", ParamType.Text, true, "master"),
                    new ActionParam("schedule", "Schedule", ParamType.Select, true, "None (run manually)", new[] { "None (run manually)", "Daily", "Weekly", "Every N minutes", "Every N hours" }),
                    new ActionParam("start_time", "Start time (HH:mm, server time)", ParamType.Text, false, "02:00"),
                    new ActionParam("days", "Weekly: days", ParamType.Text, false, "Mon,Tue,Wed,Thu,Fri", Help: "Comma separated: Mon,Tue,Wed,Thu,Fri,Sat,Sun."),
                    new ActionParam("every", "Every N (minutes or hours)", ParamType.Number, false, "15", Min: 1, Max: 1440),
                    new ActionParam("enabled", "Enable the job", ParamType.Bool, false, "true") }, false, false, Server, JobCreate),
        new("job_delete", "Delete an Agent job", "SQL Server Agent", "Removes a job, its steps, schedules and history. Cannot be undone.", new[] { new ActionParam("job", "Job name", ParamType.Text) }, false, true, Server,
            i => { var j = i.Text("job", 128); return new ActionPlan($"EXEC msdb.dbo.sp_delete_job @job_name = {Sql.Lit(j)}, @delete_unused_schedule = 1;", "msdb", 120, $"Delete job {j}"); }),
        new("job_start", "Start an Agent job", "SQL Server Agent", "Runs a job now.", new[] { new ActionParam("job", "Job name", ParamType.Text) }, false, false, Server,
            i => { var j = i.Text("job", 128); return new ActionPlan($"EXEC msdb.dbo.sp_start_job @job_name = {Sql.Lit(j)};", "master", 120, $"Start job {j}"); }),
        new("job_stop", "Stop a running Agent job", "SQL Server Agent", "Cancels the running execution of a job.", new[] { new ActionParam("job", "Job name", ParamType.Text) }, false, true, Server,
            i => { var j = i.Text("job", 128); return new ActionPlan($"EXEC msdb.dbo.sp_stop_job @job_name = {Sql.Lit(j)};", "master", 120, $"Stop job {j}"); }),
        new("job_enable", "Enable an Agent job", "SQL Server Agent", "Lets the job run on its schedule again.", new[] { new ActionParam("job", "Job name", ParamType.Text) }, false, false, Server,
            i => { var j = i.Text("job", 128); return new ActionPlan($"EXEC msdb.dbo.sp_update_job @job_name = {Sql.Lit(j)}, @enabled = 1;", "master", 120, $"Enable job {j}"); }),
        new("job_disable", "Disable an Agent job", "SQL Server Agent", "Stops the job from running on its schedule (it can still be started by hand).", new[] { new ActionParam("job", "Job name", ParamType.Text) }, false, false, Server,
            i => { var j = i.Text("job", 128); return new ActionPlan($"EXEC msdb.dbo.sp_update_job @job_name = {Sql.Lit(j)}, @enabled = 0;", "master", 120, $"Disable job {j}"); }),

        // ------------------------------------------------------------------ security
        new("login_state", "Enable or disable a login", "Security", "Disabling a login stops it signing in without deleting it.",
            new[] { new ActionParam("login", "Login name", ParamType.Text), new ActionParam("state", "Action", ParamType.Select, true, "DISABLE", new[] { "ENABLE", "DISABLE" }) }, false, true, Server,
            i => { var l = i.Text("login"); var s = i.Choice("state", "ENABLE", "DISABLE"); return new ActionPlan($"ALTER LOGIN {Sql.Q(l)} {s};", "master", 60, $"{s} login {l}"); }),
        new("fix_orphan", "Fix an orphaned database user", "Security", "Re-links a database user to the server login with the same name (after a restore or migration).",
            new[] { Db(), new ActionParam("user", "Database user", ParamType.Text), new ActionParam("login", "Login to link to (empty = same name)", ParamType.Text, false) }, true, false, Server,
            i => { var db = i.Database(); var u = i.Text("user"); var l = i.Text("login", required: false); if (l.Length == 0) l = u;
                return new ActionPlan($"ALTER USER {Sql.Q(u)} WITH LOGIN = {Sql.Q(l)};", db, 60, $"Link user {u} in {db} to login {l}"); }),

        // ------------------------------------------------------------------ Azure SQL (logical server in master, or one database)
        new("az_firewall_add", "Add or update a server firewall rule", AzureCategory, "Lets an IP address (or a small range) reach this Azure SQL server. Runs sp_set_firewall_rule in master; it takes effect within about five minutes.",
            new[] { new ActionParam("name", "Rule name", ParamType.Text, Help: "For example the person or office, and the date."), new ActionParam("start_ip", "Start IP address", ParamType.Text), new ActionParam("end_ip", "End IP address (empty = just the start address)", ParamType.Text, false) },
            false, true, AzureOnly,
            i => { var n = i.Text("name", 128); var a = i.Ipv4("start_ip"); var e = i.Text("end_ip", 15, required: false).Length == 0 ? a : i.Ipv4("end_ip");
                if (ActionInput.IpValue(e) < ActionInput.IpValue(a)) throw new ActionValidationException("The end address must not be lower than the start address.");
                if (ActionInput.IpValue(a) == 0 && ActionInput.IpValue(e) == uint.MaxValue) throw new ActionValidationException("A rule for every IP address is not allowed from this tool.");
                return new ActionPlan($"EXEC sys.sp_set_firewall_rule @name = {Sql.Lit(n)}, @start_ip_address = {Sql.Lit(a)}, @end_ip_address = {Sql.Lit(e)};", "master", 60, a == e ? $"Firewall rule '{n}': allow {a}" : $"Firewall rule '{n}': allow {a} to {e}",
                    new[] { "This widens who can connect to the server. Prefer a single address, and remove the rule when it is no longer needed." }); }),

        new("az_firewall_remove", "Remove a server firewall rule", AzureCategory, "Closes the server to an address range again (sp_delete_firewall_rule in master). Make sure nobody who needs access is relying on it.",
            new[] { new ActionParam("name", "Rule name", ParamType.Text) }, false, true, AzureOnly,
            i => { var n = i.Text("name", 128); return new ActionPlan($"EXEC sys.sp_delete_firewall_rule @name = {Sql.Lit(n)};", "master", 60, $"Remove firewall rule '{n}'", new[] { "Applications connecting from that range will fail to connect within about five minutes." }); }),

        new("az_auto_tuning", "Automatic tuning: force last good plan, create or drop indexes", AzureCategory, "Lets Azure fix plan regressions and manage indexes by itself. FORCE_LAST_GOOD_PLAN is the safe, popular one.",
            new[] { Db(), new ActionParam("option", "Option", ParamType.Select, true, "FORCE_LAST_GOOD_PLAN", new[] { "FORCE_LAST_GOOD_PLAN", "CREATE_INDEX", "DROP_INDEX" }), new ActionParam("state", "State (DEFAULT = inherit from the server)", ParamType.Select, true, "ON", new[] { "ON", "OFF", "DEFAULT" }) }, true, false, AzureOnly,
            i => { var db = i.Database(); var o = i.Choice("option", "FORCE_LAST_GOOD_PLAN", "CREATE_INDEX", "DROP_INDEX"); var s = i.Choice("state", "ON", "OFF", "DEFAULT");
                return new ActionPlan($"ALTER DATABASE CURRENT SET AUTOMATIC_TUNING ( {o} = {s} );", db, 120, $"{db}: automatic tuning {o} = {s}",
                    o != "FORCE_LAST_GOOD_PLAN" && s == "ON" ? new[] { "Azure will create or drop indexes on its own. Review the recommendations for a while first, and keep Query Store on." } : null); }),

        new("az_scale", "Change service objective or move to an elastic pool", AzureCategory, "Scales a database up or down (for example S3, GP_Gen5_4, P2, HS_Gen5_2) or moves it into an elastic pool. Runs in master.",
            new[] { Db(), new ActionParam("mode", "Change to", ParamType.Select, true, "Service objective", new[] { "Service objective", "Elastic pool" }), new ActionParam("value", "Objective name (S3, GP_Gen5_4...) or elastic pool name", ParamType.Text) }, true, true, AzureOnly,
            i => { var db = i.Database(); var m = i.Choice("mode", "Service objective", "Elastic pool"); var v = i.Identifier("value", 128, allowDash: m == "Elastic pool");
                var sql = m == "Elastic pool" ? $"ALTER DATABASE {Sql.Q(db)} MODIFY (SERVICE_OBJECTIVE = ELASTIC_POOL(name = {Sql.Q(v)}));" : $"ALTER DATABASE {Sql.Q(db)} MODIFY (SERVICE_OBJECTIVE = '{v}');";   // v is letters, digits and underscores only (Identifier), so it cannot close the quote;
                return new ActionPlan(sql, "master", 120, $"{db}: {(m == "Elastic pool" ? "move to elastic pool" : "service objective →")} {v}",
                    new[] { "The database stays online, but connections are dropped for a moment when the change completes. It can take minutes to hours for a large database.", "The cost changes with the new objective or pool." }); }),

        new("az_max_size", "Change the maximum database size", AzureCategory, "Raises (or lowers) the size limit of a database. The allowed values depend on the service tier.",
            new[] { Db(), new ActionParam("size_gb", "Maximum size (GB)", ParamType.Number, true, Min: 1, Max: 4096) }, true, false, AzureOnly,
            i => { var db = i.Database(); var g = i.Int("size_gb", 1, 4096);
                return new ActionPlan($"ALTER DATABASE {Sql.Q(db)} MODIFY (MAXSIZE = {g} GB);", "master", 120, $"{db}: maximum size → {g} GB", new[] { "Storage above the included amount is billed. Lowering the limit below the used size is rejected." }); }),

        new("az_copy_db", "Copy a database", AzureCategory, "Creates a transactionally consistent copy on this server (CREATE DATABASE ... AS COPY OF). It runs in the background: watch the database list until it is ONLINE.",
            new[] { Db(), new ActionParam("new_name", "Name of the copy", ParamType.Text) }, true, false, AzureOnly,
            i => { var src = i.Database(); var n = i.Text("new_name", 128); if (string.Equals(src, n, StringComparison.OrdinalIgnoreCase)) throw new ActionValidationException("The copy needs a different name.");
                return new ActionPlan($"CREATE DATABASE {Sql.Q(n)} AS COPY OF {Sql.Q(src)};", "master", 120, $"Copy {src} → {n}", new[] { "The copy is billed like any other database until you delete it." }); }),

        new("az_entra_user", "Add a Microsoft Entra user or group to a database", AzureCategory, "Creates a contained database user for an Entra identity (no password is stored) and can give it read or write access.",
            new[] { Db(), new ActionParam("name", "Entra user (name@domain) or group name", ParamType.Text), new ActionParam("role", "Access", ParamType.Select, true, "(no role)", new[] { "(no role)", "db_datareader", "db_datawriter", "db_datareader + db_datawriter", "db_ddladmin" }) }, true, false, AzureOnly,
            i => { var db = i.Database(); var u = i.Text("name", 128); var r = i.Choice("role", "(no role)", "db_datareader", "db_datawriter", "db_datareader + db_datawriter", "db_ddladmin");
                var sb = new System.Text.StringBuilder($"CREATE USER {Sql.Q(u)} FROM EXTERNAL PROVIDER;");
                foreach (var role in r == "(no role)" ? Array.Empty<string>() : r.Split(" + ")) sb.Append($" ALTER ROLE {role} ADD MEMBER {Sql.Q(u)};");
                return new ActionPlan(sb.ToString(), db, 60, $"{db}: add Entra user {u}{(r == "(no role)" ? "" : " as " + r)}", new[] { "The Entra administrator must be set on the server for this to work, and the identity must exist in the tenant." }); }),

        new("az_role_member", "Add or remove a database role member", AzureCategory, "Grants or takes away standard access (reader, writer, DDL admin, security admin, owner) for an existing database user.",
            new[] { Db(), new ActionParam("user", "Database user", ParamType.Text), new ActionParam("role", "Role", ParamType.Select, true, "db_datareader", new[] { "db_datareader", "db_datawriter", "db_ddladmin", "db_securityadmin", "db_owner" }), new ActionParam("operation", "Operation", ParamType.Select, true, "ADD", new[] { "ADD", "DROP" }) }, true, false, AzureOnly,
            i => { var db = i.Database(); var u = i.Text("user", 128); var r = i.Choice("role", "db_datareader", "db_datawriter", "db_ddladmin", "db_securityadmin", "db_owner"); var o = i.Choice("operation", "ADD", "DROP");
                return new ActionPlan($"ALTER ROLE {r} {o} MEMBER {Sql.Q(u)};", db, 60, $"{db}: {o} {u} {(o == "ADD" ? "to" : "from")} {r}", r is "db_owner" or "db_securityadmin" ? new[] { $"{r} gives very wide control of the database." } : null); }),
    }.Concat(SecurityCatalog()).ToList();

    private static readonly Dictionary<string, ActionDef> Index = Catalog.ToDictionary(a => a.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Column names from a comma-separated list, brackets removed (the missing-index views return <c>[A], [B]</c>); each is re-quoted when the SQL is built.</summary>
    internal static List<string> IndexColumns(string? list, string what)
    {
        var cols = new List<string>();
        foreach (var raw in (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var c = raw.StartsWith('[') && raw.EndsWith(']') && raw.Length > 2 ? raw[1..^1].Replace("]]", "]") : raw;
            if (c.Length is 0 or > 128 || c.Any(char.IsControl)) throw new ActionValidationException($"'{raw}' is not a valid {what} column name.");
            if (cols.Contains(c, StringComparer.OrdinalIgnoreCase)) throw new ActionValidationException($"Column '{c}' is listed twice.");
            cols.Add(c);
        }
        if (cols.Count > 32) throw new ActionValidationException($"At most 32 {what} columns.");
        return cols;
    }

    /// <summary>IX_&lt;table&gt;_&lt;first key&gt;_&lt;6 hex&gt;: readable and stable for the same suggestion.</summary>
    internal static string GeneratedIndexName(string table, IReadOnlyList<string> keys, IReadOnlyList<string> inc)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(table + "|" + string.Join(",", keys) + "|" + string.Join(",", inc))))[..6];
        string Part(string s) => new string(s.Where(ch => char.IsLetterOrDigit(ch) || ch == '_').Take(40).ToArray());
        return $"IX_{Part(table)}_{Part(keys[0])}_{hash}";
    }

    public static ActionDef? Find(string key) => Index.TryGetValue(key ?? "", out var d) ? d : null;
}
