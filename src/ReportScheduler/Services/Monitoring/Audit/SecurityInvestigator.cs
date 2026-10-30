using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace ReportScheduler.Services.Monitoring.Audit;

public sealed class SecRow
{
    public string[] Cells { get; set; } = Array.Empty<string>();
    public string Severity { get; set; } = "Info";
    /// <summary>The full script or statement, so the DBA can read what was flagged. Shown on click.</summary>
    public string? Script { get; set; }
    public List<RuleHit> Hits { get; set; } = new();
}

public sealed class SecFinding
{
    public string Id { get; set; } = "";
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Severity { get; set; } = "Info";
    public string What { get; set; } = "";
    public string Action { get; set; } = "";
    /// <summary>False when the check could not run (permission, platform, feature off): the report says so instead of pretending it was clean.</summary>
    public bool Checked { get; set; } = true;
    public string? Message { get; set; }
    public int Count { get; set; }
    public bool Truncated { get; set; }
    public string[] Columns { get; set; } = Array.Empty<string>();
    public List<SecRow> Rows { get; set; } = new();
}

public sealed class SecTimelineItem
{
    public DateTime Time { get; set; }
    public string Severity { get; set; } = "Info";
    public string Event { get; set; } = "";
    public string? Object { get; set; }
    public string? Who { get; set; }
    public string? From { get; set; }
    public string? App { get; set; }
    public string Source { get; set; } = "";
}

public sealed class SecReport
{
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public string Platform { get; set; } = "";
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;
    public string[] Keywords { get; set; } = Array.Empty<string>();
    public string Verdict { get; set; } = "Info";
    public string Headline { get; set; } = "";
    public Dictionary<string, int> Counts { get; set; } = new();
    public List<SecFinding> Findings { get; set; } = new();
    public List<SecTimelineItem> Timeline { get; set; } = new();
    public List<string> NextSteps { get; set; } = new();
    public List<string> Limits { get; set; } = new();
    public long? DataAuditRunId { get; set; }
}

/// <summary>
/// One-click security investigation of a database: what was created, changed or dropped and by whom and from where, which code or statements look like an
/// attack (SQL injection, xp_cmdshell, backdoors), new accounts and permissions, risky server settings, job changes, failed logins and who is connected now.
/// Read-only: every query only reads catalog views, DMVs, the default trace and the error log. Checks that cannot run say why instead of reporting "clean".
/// </summary>
public sealed class SecurityInvestigator
{
    private const int MaxRows = 150;
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly MonitorOptions _opt;

    public SecurityInvestigator(MonitorTargets targets, MonitorService monitor, IOptions<MonitorOptions> opt) { _targets = targets; _monitor = monitor; _opt = opt.Value; }

    public static void Validate(DateTime from, DateTime to, IReadOnlyList<string> keywords)
    {
        if (to <= from) throw new ArgumentException("The end of the range must be after its start.");
        if ((to - from).TotalDays > 92) throw new ArgumentException("Choose a range of 92 days or less.");
        if (keywords.Count > 8) throw new ArgumentException("Use 8 search terms at most.");
        if (keywords.Any(k => k.Length is 0 or > 80)) throw new ArgumentException("A search term must be 1 to 80 characters.");
    }

    public static List<string> CleanKeywords(IEnumerable<string>? raw) =>
        (raw ?? Array.Empty<string>()).Select(k => (k ?? "").Trim()).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(9).ToList();

    private sealed class Ctx
    {
        public SqlConnection Conn = null!; public SqlPlatform Platform; public DateTime From, To; public List<string> Keywords = new(); public SecReport Report = null!;
        public int Timeout; public List<TraceRow>? Trace; public string? TraceProblem;
    }
    private sealed record TraceRow(DateTime Time, string Event, string? Login, string? Host, string? App, string? Database, string? Object, string? ObjectType, string? TargetLogin, string? TargetUser, string? Role, string? Text);

    public async Task<SecReport> RunAsync(MonitorTarget t, string database, DateTime from, DateTime to, IReadOnlyList<string> keywords, CancellationToken ct, Action<int, int, string>? onStep = null)
    {
        Validate(from, to, keywords);
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        var report = new SecReport { Server = t.Server, Database = database, Platform = platform.Label(), From = from, To = to, Keywords = keywords.ToArray() };
        await using var conn = await _targets.OpenAsync(t, database, ct);
        report.Database = conn.Database;
        var x = new Ctx { Conn = conn, Platform = platform, From = from, To = to, Keywords = keywords.ToList(), Report = report, Timeout = Math.Clamp(_opt.AuditTimeoutMinutes * 60, 60, 300) };

        onStep?.Invoke(0, 10, "Connected. Reading the server's default trace…");
        await LoadTraceAsync(x, ct);

        var checks = new (string Id, string Category, string Title, Func<Task<List<SecFinding>>> Run)[]
        {
            ("ddl", "Objects", "Objects created, changed or dropped", () => Ddl(x, ct)),
            ("modules", "Code", "Risky code stored in the database", () => Modules(x, ct)),
            ("statements", "Statements", "Statements that look like SQL injection or abuse", () => Statements(x, ct)),
            ("principals", "Accounts", "Accounts and permissions", () => Principals(x, ct)),
            ("config", "Configuration", "Settings and features an attacker uses", () => Config(x, ct)),
            ("jobs", "Jobs", "SQL Agent jobs created or changed", () => Jobs(x, ct)),
            ("logins", "Sign-ins", "Failed and suspicious sign-ins", () => Logins(x, ct)),
            ("security-events", "Security events", "Security-relevant events (default trace)", () => SecurityEvents(x, ct)),
            ("connections", "Connections", "Who is connected right now, and from where", () => Connections(x, ct)),
        };
        var done = 1;
        foreach (var c in checks)
        {
            ct.ThrowIfCancellationRequested();
            onStep?.Invoke(done++, checks.Length + 1, c.Title + "…");
            try { report.Findings.AddRange(await c.Run()); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var perm = MonitorService.IsPermissionError(ex);
                report.Findings.Add(new SecFinding
                {
                    Id = c.Id, Category = c.Category, Title = c.Title, Checked = false,
                    Message = perm ? "Not checked: the login used for this server lacks permission (" + NeededFor(c.Id) + "). Use a login that has it, or run this part in SSMS." : "Not checked: " + MonitorService.FriendlyError(ex)
                });
            }
        }
        Finish(report, platform);
        return report;
    }

    private static string NeededFor(string id) => id switch
    {
        "statements" => "VIEW DATABASE STATE / VIEW SERVER STATE",
        "principals" or "config" or "security-events" => "VIEW SERVER STATE, VIEW ANY DEFINITION, ALTER ANY LOGIN (sysadmin is simplest)",
        "jobs" => "SELECT on msdb job tables, SQLAgentReaderRole",
        "logins" => "sysadmin or securityadmin, to read the error log",
        _ => "VIEW DEFINITION and VIEW DATABASE STATE"
    };

    // ------------------------------------------------------------------ helpers
    private static string S(object? v) => v is null or DBNull ? "" : Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
    private static DateTime? Dt(object? v) => v is null or DBNull ? null : Convert.ToDateTime(v, CultureInfo.InvariantCulture);
    private static string F(DateTime? d) => d is { } x ? x.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "";
    private static long L(object? v) => v is null or DBNull ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
    private static string Cap(string s, int n) => s.Length <= n ? s : s[..n] + " …";
    private static string Dash(string? s) => string.IsNullOrWhiteSpace(s) ? "—" : s!;

    private static SqlParameter[] P(Ctx x) => new[]
    {
        new SqlParameter("@from", System.Data.SqlDbType.DateTime2) { Value = x.From },
        new SqlParameter("@to", System.Data.SqlDbType.DateTime2) { Value = x.To },
    };

    private Task<List<ResultSetDto>> Q(Ctx x, string sql, CancellationToken ct, int maxRows = 5000) =>
        SqlRunner.RunAsync(x.Conn, sql, P(x), x.Timeout, maxRows, ct);

    private static string Rank(Sev s) => s.ToString();
    private static Sev Parse(string s) => Enum.TryParse<Sev>(s, out var v) ? v : Sev.Info;

    private static SecFinding NewFinding(string id, string cat, string title, string what, string action, params string[] columns) =>
        new() { Id = id, Category = cat, Title = title, What = what, Action = action, Columns = columns };

    private static void Add(SecFinding f, Sev sev, string[] cells, string? script = null, IEnumerable<RuleHit>? hits = null)
    {
        f.Count++;
        if (Parse(f.Severity) < sev) f.Severity = Rank(sev);
        if (f.Rows.Count >= MaxRows) { f.Truncated = true; return; }
        f.Rows.Add(new SecRow { Cells = cells, Severity = Rank(sev), Script = script, Hits = hits?.ToList() ?? new() });
    }

    private static void Tl(Ctx x, DateTime? time, Sev sev, string ev, string? obj, string? who, string? from, string? app, string source)
    {
        if (time is null || x.Report.Timeline.Count >= 3000) return;
        x.Report.Timeline.Add(new SecTimelineItem { Time = time.Value, Severity = Rank(sev), Event = ev, Object = obj, Who = who, From = from, App = app, Source = source });
    }

    /// <summary>Sorts rows so the worst come first, newest first inside a severity.</summary>
    private static void Order(SecFinding f) => f.Rows = f.Rows.OrderByDescending(r => Parse(r.Severity)).ToList();

    private static SecFinding Clean(SecFinding f, string message) { f.Message = message; return f; }

    // ------------------------------------------------------------------ the default trace, read once and shared by several checks
    private async Task LoadTraceAsync(Ctx x, CancellationToken ct)
    {
        if (x.Platform == SqlPlatform.AzureDb) { x.TraceProblem = "Azure SQL Database keeps no default trace. Turn on Azure SQL Auditing to learn who did things: the 'Audit file' box on the Change & delete audit tab reads it."; return; }
        try
        {
            var sets = await Q(x, """
                DECLARE @path nvarchar(260) = (SELECT TOP (1) path FROM sys.traces WHERE is_default = 1);
                IF @path IS NOT NULL
                BEGIN
                    DECLARE @base nvarchar(260) = LEFT(@path, LEN(@path) - CHARINDEX('_', REVERSE(@path))) + N'.trc';
                    SELECT TOP (3000) t.StartTime, te.name AS event_name, t.LoginName, t.HostName, t.ApplicationName, t.DatabaseName, t.ObjectName, t.ObjectType,
                           t.TargetLoginName, t.TargetUserName, t.RoleName, CAST(t.TextData AS nvarchar(2000)) AS text_data
                    FROM sys.fn_trace_gettable(@base, DEFAULT) t
                    JOIN sys.trace_events te ON te.trace_event_id = t.EventClass
                    WHERE t.StartTime >= @from AND t.StartTime < @to
                      AND (te.category_id = 8 OR te.name IN (N'Object:Created', N'Object:Altered', N'Object:Deleted'))
                      AND (te.category_id = 8 OR (t.DatabaseName = DB_NAME() AND t.ObjectName IS NOT NULL AND t.ObjectName NOT LIKE N'#%' AND ISNULL(t.ObjectType, 0) NOT IN (21587, 8278, 21321)))
                    ORDER BY t.StartTime DESC;
                END
                """, ct, 3000);
            x.Trace = (sets.FirstOrDefault()?.Rows ?? new()).Select(r => new TraceRow(Dt(r[0]) ?? x.From, S(r[1]), Nullish(r[2]), Nullish(r[3]), Nullish(r[4]), Nullish(r[5]), Nullish(r[6]), Nullish(r[7]), Nullish(r[8]), Nullish(r[9]), Nullish(r[10]), Nullish(r[11]))).ToList();
            if (sets.Count == 0) x.TraceProblem = "The default trace is switched off on this server (sp_configure 'default trace enabled'), so who/where for schema and security events is not recorded.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            x.TraceProblem = MonitorService.IsPermissionError(ex) ? "The default trace needs the ALTER TRACE permission (sysadmin has it)." : "Default trace not readable: " + MonitorService.FriendlyError(ex);
        }
    }
    private static string? Nullish(object? v) { var s = S(v).Trim(); return s.Length == 0 ? null : s; }

    private static TraceRow? WhoMade(Ctx x, string? name, DateTime when, params string[] events)
    {
        if (x.Trace is null || name is null) return null;
        return x.Trace.Where(t => events.Contains(t.Event) && string.Equals(t.Object, name, StringComparison.OrdinalIgnoreCase) && Math.Abs((t.Time - when).TotalMinutes) <= 5)
                      .OrderBy(t => Math.Abs((t.Time - when).TotalSeconds)).FirstOrDefault();
    }

    // ------------------------------------------------------------------ 1. objects
    private async Task<List<SecFinding>> Ddl(Ctx x, CancellationToken ct)
    {
        var tables = NewFinding("ddl-tables", "Objects", "Tables created or changed", "Tables that appeared or were altered in the window. A table an attacker creates is usually staging for stolen data, or a note.",
            "Check each table with the application owner. Anything unexpected: script it out for evidence, then drop it. Look at its rows before dropping.", "Time", "Event", "Table", "Rows", "Who", "From (host)", "Application");
        var code = NewFinding("ddl-code", "Objects", "Procedures, functions, views and triggers created or changed", "Code objects created or altered in the window. Click a row to read the script and see which words were flagged.",
            "Compare the script with source control or the last deployment. Anything not from a release: treat as hostile, keep a copy, and restore the original.", "Time", "Event", "Type", "Object", "Who", "From (host)", "Application");

        var sets = await Q(x, """
            SELECT TOP (600) SCHEMA_NAME(o.schema_id) AS sch, o.name, o.type_desc, o.create_date, o.modify_date, o.type, LEFT(m.definition, 30000) AS def,
                   CASE WHEN o.type IN ('P', 'FN', 'IF', 'TF', 'V', 'TR') AND m.definition IS NULL THEN 1 ELSE 0 END AS enc
            FROM sys.objects o LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF', 'TR', 'PC', 'FT', 'FS', 'SN')
              AND ((o.create_date >= @from AND o.create_date < @to) OR (o.modify_date >= @from AND o.modify_date < @to))
            ORDER BY o.modify_date DESC
            """, ct, 600);

        var rowCounts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var rc = await SqlRunner.RunAsync(x.Conn, "SELECT SCHEMA_NAME(o.schema_id) + N'.' + o.name, SUM(ps.row_count) FROM sys.dm_db_partition_stats ps JOIN sys.objects o ON o.object_id = ps.object_id WHERE o.type = 'U' AND ps.index_id IN (0, 1) AND (o.create_date >= @from OR o.modify_date >= @from) GROUP BY o.schema_id, o.name", P(x), x.Timeout, 5000, ct);
            foreach (var r in rc[0].Rows) rowCounts[S(r[0])] = L(r[1]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* row counts are a bonus */ }

        foreach (var r in sets[0].Rows)
        {
            var full = $"{S(r[0])}.{S(r[1])}"; var created = Dt(r[3]) ?? x.From; var modified = Dt(r[4]) ?? x.From;
            var isNew = created >= x.From && created < x.To; var when = isNew ? created : modified; var ev = isNew ? "Created" : "Altered";
            var who = WhoMade(x, S(r[1]), when, isNew ? "Object:Created" : "Object:Altered", "Object:Created", "Object:Altered");
            var isTable = S(r[5]).Trim() == "U"; var def = r[6] is DBNull or null ? null : S(r[6]); var encrypted = L(r[7]) == 1;
            var hits = new List<RuleHit>();
            if (!isTable) hits.AddRange(SuspicionRules.ScanCode(def));
            if (encrypted) hits.Add(new RuleHit("encrypted", "encrypted, cannot be read", Sev.High, "The code is stored encrypted, so it can not be inspected: attackers use this to hide a backdoor.", full));
            if (SuspicionRules.ScanName(S(r[1])) is { } nm) hits.Add(nm);
            hits.AddRange(SuspicionRules.ScanKeywords(full + "\n" + def, x.Keywords));
            var sev = (Sev)Math.Max((int)Sev.Medium, (int)SuspicionRules.Max(hits));
            Tl(x, when, sev, $"{(isTable ? "Table" : S(r[2]).Replace('_', ' ').ToLowerInvariant())} {ev.ToLowerInvariant()}", full, who?.Login, who?.Host, who?.App, "Object dates" + (who is null ? "" : " + default trace"));
            var cells = new[] { F(when), ev, isTable ? "" : S(r[2]).Replace('_', ' ').ToLowerInvariant(), full };
            if (isTable) Add(tables, sev, new[] { F(when), ev, full, rowCounts.TryGetValue(full, out var n) ? n.ToString("N0", CultureInfo.InvariantCulture) : "", Dash(who?.Login), Dash(who?.Host), Dash(who?.App) }, null, hits);
            else Add(code, sev, cells.Concat(new[] { Dash(who?.Login), Dash(who?.Host), Dash(who?.App) }).ToArray(), def, hits);
        }
        var list = new List<SecFinding> { tables, code };
        foreach (var f in list) { Order(f); if (f.Count == 0) { f.Severity = "Info"; f.Message = "Nothing created or altered in this window."; } }
        if (x.Trace is null && list.Any(f => f.Count > 0)) foreach (var f in list) f.Message = (f.Message is null ? "" : f.Message + " ") + "Who and where are blank: " + x.TraceProblem;

        // dropped objects: only the default trace remembers them
        var dropped = NewFinding("ddl-dropped", "Objects", "Objects dropped", "Objects deleted in the window. Dropped tables are the clearest sign of sabotage or cleaning up after an attack.",
            "Restore the object from backup (point in time if needed) and find out who dropped it from the Who / Host columns.", "Time", "Object", "Type", "Who", "From (host)", "Application");
        if (x.Trace is null) { dropped.Checked = false; dropped.Message = x.TraceProblem; }
        else
        {
            foreach (var t in x.Trace.Where(t => t.Event == "Object:Deleted" && string.Equals(t.Database, x.Report.Database, StringComparison.OrdinalIgnoreCase)))
            {
                var hits = SuspicionRules.ScanKeywords(t.Object, x.Keywords);
                Add(dropped, Sev.High, new[] { F(t.Time), Dash(t.Object), Dash(t.ObjectType), Dash(t.Login), Dash(t.Host), Dash(t.App) }, null, hits);
                Tl(x, t.Time, Sev.High, "Object dropped", t.Object, t.Login, t.Host, t.App, "Default trace");
            }
            if (dropped.Count == 0) dropped.Message = "No dropped objects recorded in the window.";
        }
        list.Add(dropped);
        return list;
    }

    // ------------------------------------------------------------------ 2. every module's code
    private async Task<List<SecFinding>> Modules(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("modules", "Code", "Risky code in procedures, functions, views and triggers (whole database)", "Every stored routine is read for dangerous capabilities (running commands, reading logins, calling out to the network, building SQL from text, hiding code). Click a row to read the script.",
            "Read each flagged script. If it is not part of the application, keep a copy as evidence, drop it, and find who created it (see Objects).", "Object", "Type", "Last changed", "Flags");
        var sets = await Q(x, """
            SELECT TOP (4000) SCHEMA_NAME(o.schema_id) + N'.' + o.name AS name, o.type_desc, o.create_date, o.modify_date, LEFT(m.definition, 60000) AS def,
                   CASE WHEN m.definition IS NULL THEN 1 ELSE 0 END AS enc
            FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id
            WHERE o.is_ms_shipped = 0 ORDER BY o.modify_date DESC
            """, ct, 4000);
        var total = sets[0].Rows.Count;
        foreach (var r in sets[0].Rows)
        {
            var name = S(r[0]); var def = r[4] is DBNull or null ? null : S(r[4]); var mod = Dt(r[3]) ?? DateTime.MinValue; var created = Dt(r[2]) ?? DateTime.MinValue;
            var hits = SuspicionRules.ScanCode(def); hits.AddRange(SuspicionRules.ScanKeywords(name + "\n" + def, x.Keywords));
            if (L(r[5]) == 1) hits.Add(new RuleHit("encrypted", "encrypted, cannot be read", Sev.Medium, "The code is stored encrypted and can not be inspected.", name));
            if (hits.Count == 0) continue;
            var inWindow = (mod >= x.From && mod < x.To) || (created >= x.From && created < x.To);
            var sev = SuspicionRules.Max(hits);
            // old code that is merely using dynamic SQL is normal; the same finding on code changed in the window is what matters
            if (!inWindow && sev <= Sev.Medium) sev = Sev.Low;
            if (inWindow && sev < Sev.High) sev = Sev.High;
            Add(f, sev, new[] { name, S(r[1]).Replace('_', ' ').ToLowerInvariant() + (inWindow ? " · CHANGED IN WINDOW" : ""), F(mod), string.Join(", ", hits.Select(h => h.Label).Distinct()) }, def, hits);
        }
        Order(f);
        f.Message = f.Count == 0 ? $"{total:N0} routine(s) read: none contains the dangerous patterns searched for." : $"{total:N0} routine(s) read, {f.Count} flagged.";
        if (f.Count == 0) f.Severity = "Info";
        return new() { f };
    }

    // ------------------------------------------------------------------ 3. statements the server ran
    private async Task<List<SecFinding>> Statements(Ctx x, CancellationToken ct)
    {
        var strong = NewFinding("statements", "Statements", "Statements that look like SQL injection or abuse", "Statements the server executed in the window that match known injection and abuse shapes (always-true conditions, stacked commands after a quote, UNION probes, xp_cmdshell, hex/CHAR obfuscation). Click a row to read the whole statement.",
            "Take the statement to the application team: find the page or API that built it and fix it with parameters. Check the sign-ins and Objects findings for what the attacker did next.", "First seen", "Last seen", "Runs", "Source", "Flags");
        var weak = NewFinding("statements-weak", "Statements", "Weaker signals in statements (probes and enumeration)", "Statements that read schema or version details. Often normal tools; listed so you can check the pattern against the strong findings.",
            "Only interesting if the same time and source line up with a strong finding.", "First seen", "Last seen", "Runs", "Source", "Flags");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<string>(); var problems = new List<string>();
        void Consider(string text, DateTime? first, DateTime? last, long runs, string src)
        {
            if (!seen.Add(text.Length > 400 ? text[..400] + text.Length : text)) return;
            var hits = SuspicionRules.ScanStatement(text); hits.AddRange(SuspicionRules.ScanKeywords(text, x.Keywords));
            if (hits.Count == 0) return;
            var sev = SuspicionRules.Max(hits);
            var target = sev >= Sev.High ? strong : weak;
            Add(target, target == weak ? Sev.Low : sev, new[] { F(first), F(last), runs.ToString("N0", CultureInfo.InvariantCulture), src, string.Join(", ", hits.Select(h => h.Label).Distinct()) }, text, hits);
            if (sev >= Sev.High) Tl(x, last, sev, "Suspicious statement executed", Cap(Regex.Replace(text, @"\s+", " "), 80), null, null, null, src);
        }

        try
        {
            var qs = await Q(x, """
                DECLARE @off int = DATEDIFF(MINUTE, SYSUTCDATETIME(), SYSDATETIME());
                SELECT TOP (4000) LEFT(qt.query_sql_text, 4000) AS txt, SUM(rs.count_executions) AS runs,
                       DATEADD(MINUTE, @off, MIN(CAST(rs.first_execution_time AS datetime2))) AS first_exec, DATEADD(MINUTE, @off, MAX(CAST(rs.last_execution_time AS datetime2))) AS last_exec
                FROM sys.query_store_query q
                JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
                JOIN sys.query_store_plan p ON p.query_id = q.query_id
                JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
                WHERE DATEADD(MINUTE, @off, CAST(rs.last_execution_time AS datetime2)) >= @from AND DATEADD(MINUTE, @off, CAST(rs.first_execution_time AS datetime2)) < @to
                GROUP BY q.query_id, qt.query_sql_text
                """, ct, 4000);
            foreach (var r in qs[0].Rows) Consider(S(r[0]), Dt(r[2]), Dt(r[3]), L(r[1]), "Query Store");
            sources.Add($"Query Store ({qs[0].Rows.Count:N0} statements)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add("Query Store: " + (MonitorService.IsPermissionError(ex) ? "no permission" : MonitorService.FriendlyError(ex))); }
        try
        {
            var pc = await Q(x, """
                SELECT TOP (4000) LEFT(t.text, 4000) AS txt, qs.execution_count, qs.creation_time, qs.last_execution_time
                FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
                WHERE qs.last_execution_time >= @from AND qs.creation_time < @to ORDER BY qs.last_execution_time DESC
                """, ct, 4000);
            foreach (var r in pc[0].Rows) Consider(S(r[0]), Dt(r[2]), Dt(r[3]), L(r[1]), "Plan cache");
            sources.Add($"plan cache ({pc[0].Rows.Count:N0} statements)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add("Plan cache: " + (MonitorService.IsPermissionError(ex) ? "needs VIEW SERVER STATE" : MonitorService.FriendlyError(ex))); }

        if (sources.Count == 0) { strong.Checked = false; strong.Message = "Not checked. " + string.Join(" ", problems); return new() { strong }; }
        Order(strong); Order(weak);
        var note = "Read " + string.Join(" and ", sources) + (problems.Count > 0 ? "; " + string.Join("; ", problems) : "") + ". Neither records WHO ran a statement: use the Sign-ins, Security events and connection findings, or an audit file, to put a name to it. Query Store skips cheap one-off statements by default and the plan cache forgets on restart, so a missing statement is not proof it never ran.";
        strong.Message = (strong.Count == 0 ? "No statement matched an injection or abuse pattern. " : "") + note;
        if (strong.Count == 0) strong.Severity = "Info";
        if (weak.Count == 0) { weak.Severity = "Info"; weak.Message = "Nothing."; }
        return new() { strong, weak };
    }

    // ------------------------------------------------------------------ 4. accounts and permissions
    private async Task<List<SecFinding>> Principals(Ctx x, CancellationToken ct)
    {
        var db = NewFinding("principals-db", "Accounts", "Database users and roles created or changed", "Users and roles added to this database in the window, with the roles they hold.",
            "Confirm each with the person who asked for it. Remove any you do not recognise (DROP USER) and review what the account touched.", "Time", "Name", "Type", "Roles", "Event");
        var sets = await Q(x, """
            SELECT p.name, p.type_desc, p.create_date, p.modify_date,
                   STUFF((SELECT N', ' + r.name FROM sys.database_role_members rm JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id WHERE rm.member_principal_id = p.principal_id FOR XML PATH(N'')), 1, 2, N'') AS roles
            FROM sys.database_principals p
            WHERE p.type IN ('S', 'U', 'G', 'E', 'X', 'R', 'A') AND p.is_fixed_role = 0 AND p.name NOT IN (N'public', N'dbo', N'guest', N'INFORMATION_SCHEMA', N'sys')
              AND ((p.create_date >= @from AND p.create_date < @to) OR (p.modify_date >= @from AND p.modify_date < @to))
            """, ct);
        foreach (var r in sets[0].Rows)
        {
            var created = Dt(r[2]) ?? x.From; var isNew = created >= x.From && created < x.To; var when = isNew ? created : (Dt(r[3]) ?? x.From);
            var roles = S(r[4]); var powerful = Regex.IsMatch(roles, @"db_owner|db_securityadmin|db_accessadmin|db_ddladmin");
            var sev = powerful ? Sev.High : isNew ? Sev.Medium : Sev.Low;
            var hits = SuspicionRules.ScanKeywords(S(r[0]), x.Keywords); if (hits.Count > 0) sev = Sev.High;
            var who = x.Trace?.Where(t => (t.Event.Contains("Add DB User") || t.Event.Contains("Database Principal")) && (string.Equals(t.TargetUser, S(r[0]), StringComparison.OrdinalIgnoreCase) || string.Equals(t.Object, S(r[0]), StringComparison.OrdinalIgnoreCase))).FirstOrDefault();
            Add(db, sev, new[] { F(when), S(r[0]), S(r[1]).Replace('_', ' ').ToLowerInvariant(), Dash(roles), (isNew ? "created" : "changed") + (who is null ? "" : $" by {who.Login} from {Dash(who.Host)}") }, null, hits);
            Tl(x, when, sev, "Database " + (isNew ? "user created" : "principal changed"), S(r[0]), who?.Login, who?.Host, who?.App, "Catalog");
        }
        Order(db); if (db.Count == 0) { db.Severity = "Info"; db.Message = "No database users or roles created or changed in the window."; }
        var list = new List<SecFinding> { db };

        var priv = NewFinding("principals-priv", "Accounts", "Who holds powerful roles in this database", "Current members of db_owner, db_securityadmin, db_accessadmin and db_ddladmin. A member added in the window is a red flag.",
            "Remove members that do not need the role (ALTER ROLE ... DROP MEMBER).", "Role", "Member", "Type", "Member created", "Member changed");
        var pr = await Q(x, """
            SELECT r.name, m.name, m.type_desc, m.create_date, m.modify_date
            FROM sys.database_role_members rm JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
            WHERE r.name IN (N'db_owner', N'db_securityadmin', N'db_accessadmin', N'db_ddladmin') AND m.name <> N'dbo'
            """, ct);
        foreach (var r in pr[0].Rows)
        {
            var c = Dt(r[3]) ?? DateTime.MinValue; var m = Dt(r[4]) ?? DateTime.MinValue;
            var fresh = (c >= x.From && c < x.To) || (m >= x.From && m < x.To);
            Add(priv, fresh ? Sev.High : Sev.Info, new[] { S(r[0]), S(r[1]) + (fresh ? "  · NEW IN WINDOW" : ""), S(r[2]).Replace('_', ' ').ToLowerInvariant(), F(c), F(m) }, null, SuspicionRules.ScanKeywords(S(r[1]), x.Keywords));
        }
        Order(priv); priv.Message = priv.Count == 0 ? "No extra members in these roles." : null; if (priv.Count == 0) priv.Severity = "Info";
        list.Add(priv);

        if (x.Platform == SqlPlatform.AzureDb) return list;

        var srv = NewFinding("principals-server", "Accounts", "Server logins created or changed", "Logins added or modified on the server in the window. A new sysadmin login is the most common thing an intruder leaves.",
            "Disable (ALTER LOGIN ... DISABLE) any login you do not recognise, then review the server roles it holds.", "Time", "Login", "Type", "Sysadmin", "Disabled", "Event");
        var ls = await Q(x, """
            SELECT name, type_desc, create_date, modify_date, is_disabled, IS_SRVROLEMEMBER(N'sysadmin', name) AS sysadm
            FROM sys.server_principals
            WHERE type IN ('S', 'U', 'G', 'C', 'K') AND name NOT LIKE N'##%' AND name NOT LIKE N'NT SERVICE\%' AND name NOT LIKE N'NT AUTHORITY\%'
              AND ((create_date >= @from AND create_date < @to) OR (modify_date >= @from AND modify_date < @to))
            """, ct);
        foreach (var r in ls[0].Rows)
        {
            var created = Dt(r[2]) ?? x.From; var isNew = created >= x.From && created < x.To; var when = isNew ? created : (Dt(r[3]) ?? x.From);
            var sysadm = L(r[5]) == 1; var sev = sysadm ? Sev.Critical : isNew ? Sev.High : Sev.Medium;
            var who = x.Trace?.Where(t => t.Event.Contains("Login") && string.Equals(t.TargetLogin, S(r[0]), StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
            Add(srv, sev, new[] { F(when), S(r[0]), S(r[1]).Replace('_', ' ').ToLowerInvariant(), sysadm ? "YES" : "no", L(r[4]) == 1 ? "yes" : "no", (isNew ? "created" : "changed") + (who is null ? "" : $" by {who.Login} from {Dash(who.Host)}") }, null, SuspicionRules.ScanKeywords(S(r[0]), x.Keywords));
            Tl(x, when, sev, isNew ? "Server login created" : "Server login changed", S(r[0]), who?.Login, who?.Host, who?.App, "Catalog");
        }
        Order(srv); if (srv.Count == 0) { srv.Severity = "Info"; srv.Message = "No server logins created or changed in the window."; }
        list.Add(srv);

        var adm = NewFinding("principals-sysadmin", "Accounts", "Members of the server's powerful roles", "Everyone in sysadmin, securityadmin, serveradmin and setupadmin, and whether the account is enabled.",
            "Keep this list as short as possible. Disable or remove accounts nobody can explain.", "Role", "Member", "Type", "Disabled", "Created");
        var am = await Q(x, "SELECT r.name, m.name, m.type_desc, m.is_disabled, m.create_date FROM sys.server_role_members rm JOIN sys.server_principals r ON r.principal_id = rm.role_principal_id JOIN sys.server_principals m ON m.principal_id = rm.member_principal_id WHERE r.name IN (N'sysadmin', N'securityadmin', N'serveradmin', N'setupadmin')", ct);
        foreach (var r in am[0].Rows)
        {
            var created = Dt(r[4]); var fresh = created >= x.From && created < x.To;
            Add(adm, fresh ? Sev.Critical : Sev.Info, new[] { S(r[0]), S(r[1]) + (fresh ? "  · CREATED IN WINDOW" : ""), S(r[2]).Replace('_', ' ').ToLowerInvariant(), L(r[3]) == 1 ? "yes" : "no", F(created) }, null, SuspicionRules.ScanKeywords(S(r[1]), x.Keywords));
        }
        Order(adm); list.Add(adm);

        var weak = NewFinding("principals-weak", "Accounts", "SQL logins with weak or unprotected passwords", "Checked by SQL Server itself against the stored hash: a blank password, or a password equal to the login name. Nothing is read or shown.",
            "Reset the password (ALTER LOGIN ... WITH PASSWORD) and turn on CHECK_POLICY. A weak enabled login is how many injections become full compromises.", "Login", "Problem", "Disabled");
        try
        {
            var wk = await Q(x, "SELECT name, CASE WHEN PWDCOMPARE(N'', password_hash) = 1 THEN N'blank password' WHEN PWDCOMPARE(name, password_hash) = 1 THEN N'password is the same as the login name' WHEN is_policy_checked = 0 THEN N'password policy is off' END AS problem, is_disabled FROM sys.sql_logins WHERE name NOT LIKE N'##%'", ct);
            foreach (var r in wk[0].Rows.Where(r => !string.IsNullOrEmpty(S(r[1]))))
            {
                var bad = !S(r[1]).Contains("policy"); var off = L(r[2]) == 1;
                Add(weak, bad ? (off ? Sev.Medium : Sev.Critical) : (off ? Sev.Info : Sev.Low), new[] { S(r[0]), S(r[1]), off ? "yes" : "no" });
            }
            Order(weak); if (weak.Count == 0) { weak.Severity = "Info"; weak.Message = "No blank or login-name passwords found."; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { weak.Checked = false; weak.Message = MonitorService.IsPermissionError(ex) ? "Needs permission to read password hashes (sysadmin / CONTROL SERVER)." : MonitorService.FriendlyError(ex); }
        list.Add(weak);
        return list;
    }

    // ------------------------------------------------------------------ 5. configuration an attacker uses
    private async Task<List<SecFinding>> Config(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("config", "Configuration", "Risky settings, trusts and persistence points", "Features that give an attacker a way to run commands, reach other servers or come back later: xp_cmdshell, OLE automation, CLR, linked servers, logon triggers, trustworthy databases, startup procedures, credentials.",
            "Turn off anything the application does not use (sp_configure), drop unexplained triggers, assemblies and linked servers, and set TRUSTWORTHY OFF.", "Setting", "State", "Changed", "Why it matters");
        void Row(string name, string state, DateTime? changed, Sev sev, string why, params string[] kw) =>
            Add(f, sev, new[] { name, state, F(changed), why }, null, SuspicionRules.ScanKeywords(name + " " + state, x.Keywords));
        bool Fresh(DateTime? d) => d >= x.From && d < x.To;

        if (x.Platform != SqlPlatform.AzureDb)
        {
            var cfg = await Q(x, "SELECT name, CAST(value_in_use AS int) FROM sys.configurations WHERE name IN (N'xp_cmdshell', N'Ole Automation Procedures', N'Ad Hoc Distributed Queries', N'clr enabled', N'clr strict security', N'cross db ownership chaining', N'external scripts enabled', N'Database Mail XPs', N'remote access', N'default trace enabled')", ct);
            foreach (var r in cfg[0].Rows)
            {
                var n = S(r[0]); var on = L(r[1]) == 1;
                switch (n)
                {
                    case "xp_cmdshell" when on: Row(n, "ON", null, Sev.High, "Lets SQL run operating-system commands. Attackers switch it on first."); break;
                    case "Ole Automation Procedures" when on: Row(n, "ON", null, Sev.High, "Lets SQL create COM objects: a way to run code or download files."); break;
                    case "Ad Hoc Distributed Queries" when on: Row(n, "ON", null, Sev.Medium, "Enables OPENROWSET/OPENDATASOURCE to arbitrary servers."); break;
                    case "clr enabled" when on: Row(n, "ON", null, Sev.Medium, ".NET code can run inside SQL Server."); break;
                    case "clr strict security" when !on: Row(n, "OFF", null, Sev.Medium, "Unsigned CLR code can be loaded."); break;
                    case "cross db ownership chaining" when on: Row(n, "ON", null, Sev.Medium, "Permissions can flow between databases."); break;
                    case "external scripts enabled" when on: Row(n, "ON", null, Sev.Medium, "R / Python scripts can run on the server."); break;
                    case "default trace enabled" when !on: Row(n, "OFF", null, Sev.Medium, "Somebody turned the default trace off: schema and security events are no longer recorded, a common step in hiding tracks."); break;
                }
            }
            var ls = await Q(x, "SELECT name, product, provider, data_source, modify_date FROM sys.servers WHERE is_linked = 1", ct);
            foreach (var r in ls[0].Rows) { var m = Dt(r[4]); Row("Linked server " + S(r[0]), Dash(S(r[3])), m, Fresh(m) ? Sev.High : Sev.Low, "A route to another server: used to move sideways."); }
            var st = await Q(x, "SELECT name, create_date, modify_date, is_disabled FROM sys.server_triggers", ct);
            foreach (var r in st[0].Rows) { var m = Dt(r[2]); Row("Server trigger " + S(r[0]), L(r[3]) == 1 ? "disabled" : "enabled", m, Fresh(m) ? Sev.Critical : Sev.High, "Runs on every login or DDL change. Rare in genuine setups; a classic persistence trick."); }
            var sp = await Q(x, "SELECT name, create_date, modify_date FROM master.sys.procedures WHERE is_auto_executed = 1", ct);
            foreach (var r in sp[0].Rows) { var m = Dt(r[2]); Row("Startup procedure " + S(r[0]), "runs at every start", m, Fresh(m) ? Sev.Critical : Sev.Medium, "Runs by itself each time SQL Server starts."); }
            var cr = await Q(x, "SELECT name, credential_identity, create_date, modify_date FROM sys.credentials", ct);
            foreach (var r in cr[0].Rows) { var m = Dt(r[3]); Row("Credential " + S(r[0]), "identity " + S(r[1]), m, Fresh(m) ? Sev.High : Sev.Info, "Stored external login used by jobs, proxies and linked servers."); }
            var tw = await Q(x, "SELECT name, SUSER_SNAME(owner_sid) FROM sys.databases WHERE is_trustworthy_on = 1 AND database_id > 4", ct);
            foreach (var r in tw[0].Rows) Row("TRUSTWORTHY database " + S(r[0]), "owner " + Dash(S(r[1])), null, Sev.Medium, "A trustworthy database lets its code act with the owner's server rights.");
        }
        var dt = await Q(x, "SELECT name, create_date, modify_date, is_disabled FROM sys.triggers WHERE parent_class = 0", ct);
        foreach (var r in dt[0].Rows) { var m = Dt(r[2]); Row("Database DDL trigger " + S(r[0]), L(r[3]) == 1 ? "disabled" : "enabled", m, Fresh(m) ? Sev.Critical : Sev.High, "Fires on schema changes in this database: can hide or undo changes."); }
        var asm = await Q(x, "SELECT name, permission_set_desc, create_date FROM sys.assemblies WHERE is_user_defined = 1", ct);
        foreach (var r in asm[0].Rows) { var m = Dt(r[2]); var unsafeSet = !S(r[1]).Contains("SAFE_ACCESS"); Row("CLR assembly " + S(r[0]), S(r[1]).Replace('_', ' ').ToLowerInvariant(), m, Fresh(m) || unsafeSet ? Sev.High : Sev.Medium, "Compiled code loaded into the database; UNSAFE assemblies can do anything."); }

        Order(f);
        f.Message = f.Count == 0 ? "None of the risky settings or persistence points was found." : null;
        if (f.Count == 0) f.Severity = "Info";
        return new() { f };
    }

    // ------------------------------------------------------------------ 6. Agent jobs
    private async Task<List<SecFinding>> Jobs(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("jobs", "Jobs", "SQL Agent jobs created or changed", "Scheduled jobs are how an attacker makes code run again and again. Jobs created or changed in the window, and any job step that runs a command line, PowerShell or a script engine.",
            "Disable the job (sp_update_job @enabled = 0), keep its steps as evidence, then find who owns it.", "Time", "Job", "Owner", "Step", "Type", "Flags");
        if (x.Platform == SqlPlatform.AzureDb) { f.Checked = false; f.Message = "Azure SQL Database has no SQL Agent."; return new() { f }; }
        var sets = await Q(x, """
            SELECT TOP (800) j.name, j.date_created, j.date_modified, SUSER_SNAME(j.owner_sid) AS owner_name, j.enabled, s.step_id, s.step_name, s.subsystem, LEFT(s.command, 8000) AS command
            FROM msdb.dbo.sysjobs j LEFT JOIN msdb.dbo.sysjobsteps s ON s.job_id = j.job_id
            WHERE (j.date_created >= @from AND j.date_created < @to) OR (j.date_modified >= @from AND j.date_modified < @to) OR s.subsystem IN (N'CmdExec', N'PowerShell', N'ActiveScripting')
            ORDER BY j.date_modified DESC
            """, ct, 800);
        foreach (var r in sets[0].Rows)
        {
            var created = Dt(r[1]) ?? DateTime.MinValue; var modified = Dt(r[2]) ?? DateTime.MinValue;
            var fresh = (created >= x.From && created < x.To) || (modified >= x.From && modified < x.To);
            var sub = S(r[7]); var cmd = r[8] is DBNull or null ? null : S(r[8]);
            var shell = sub is "CmdExec" or "PowerShell" or "ActiveScripting";
            var hits = SuspicionRules.ScanCode(cmd); hits.AddRange(SuspicionRules.ScanKeywords(S(r[0]) + "\n" + cmd, x.Keywords));
            if (!fresh && !shell) continue;
            if (!fresh && shell && hits.Count == 0) continue;   // an old command-line job nobody touched and nothing odd in it: not worth the noise
            var sev = fresh ? (shell ? Sev.High : Sev.Medium) : Sev.Low; sev = (Sev)Math.Max((int)sev, (int)SuspicionRules.Max(hits));
            var when = fresh ? (created >= x.From && created < x.To ? created : modified) : modified;
            Add(f, sev, new[] { F(when), S(r[0]) + (L(r[4]) == 1 ? "" : " (disabled)"), Dash(S(r[3])), r[5] is DBNull ? "" : S(r[5]) + " " + S(r[6]), sub, string.Join(", ", hits.Select(h => h.Label).Distinct()) }, cmd, hits);
            if (fresh) Tl(x, when, sev, created >= x.From && created < x.To ? "Agent job created" : "Agent job changed", S(r[0]), S(r[3]), null, null, "msdb");
        }
        Order(f); if (f.Count == 0) { f.Severity = "Info"; f.Message = "No jobs created or changed in the window, and no unexplained command-line job steps."; }
        return new() { f };
    }

    // ------------------------------------------------------------------ 7. sign-ins from the error log
    private async Task<List<(DateTime Time, string Text)>> ReadErrorLog(Ctx x, string search, CancellationToken ct, int max = 4000)
    {
        var all = new List<(DateTime, string)>();
        for (var n = 0; n <= 6 && all.Count < max; n++)
        {
            await using var cmd = new SqlCommand("EXEC master.dbo.xp_readerrorlog @p1, 1, @s, NULL, @from, @to, N'desc'", x.Conn) { CommandTimeout = x.Timeout };
            cmd.Parameters.Add(new SqlParameter("@p1", System.Data.SqlDbType.Int) { Value = n });
            cmd.Parameters.Add(new SqlParameter("@s", System.Data.SqlDbType.NVarChar, 256) { Value = search });
            cmd.Parameters.Add(new SqlParameter("@from", System.Data.SqlDbType.DateTime) { Value = x.From });
            cmd.Parameters.Add(new SqlParameter("@to", System.Data.SqlDbType.DateTime) { Value = x.To });
            var count = 0;
            try
            {
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) { all.Add((rd.GetDateTime(0), rd.GetString(2))); count++; if (all.Count >= max) break; }
            }
            catch (SqlException) when (n > 0) { break; }   // fewer archives than asked for
            if (n > 0 && count == 0) break;
        }
        return all;
    }

    private async Task<List<SecFinding>> Logins(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("logins", "Sign-ins", "Failed sign-ins, grouped by login and address", "Repeated failures from one address, or one address trying many logins, are password guessing. A success from an address that failed many times means the guessing worked.",
            "Block the address at the firewall, disable or rotate the targeted logins, and check what that login did afterwards (Statements, Objects).", "Login", "From (client)", "Failures", "First", "Last", "Reasons");
        if (x.Platform == SqlPlatform.AzureDb)
        {
            f.Checked = false; f.Message = "Azure SQL Database has no error log. Failed connections are in the master database's sys.event_log (connect to master) and in Azure SQL Auditing.";
            return new() { f };
        }
        var fails = await ReadErrorLog(x, "Login failed", ct);
        var groups = new Dictionary<(string, string), (int N, DateTime First, DateTime Last, HashSet<string> Reasons)>();
        foreach (var (time, text) in fails)
        {
            var (u, reason, client) = SuspicionRules.ParseLoginFailure(text);
            if (u is null) continue;
            var key = (u, client ?? "(unknown)");
            groups.TryGetValue(key, out var g);
            g.Reasons ??= new HashSet<string>();
            if (reason is not null) g.Reasons.Add(Cap(reason, 70));
            groups[key] = (g.N + 1, g.N == 0 ? time : (time < g.First ? time : g.First), g.N == 0 ? time : (time > g.Last ? time : g.Last), g.Reasons);
        }
        var perIp = groups.GroupBy(g => g.Key.Item2).ToDictionary(g => g.Key, g => g.Select(k => k.Key.Item1).Distinct().Count());
        // did a guessing address later get in? Only visible when successful logins are written to the error log.
        var wins = new Dictionary<string, DateTime>();
        try
        {
            foreach (var (time, text) in await ReadErrorLog(x, "Login succeeded", ct, 3000))
            {
                var m = Regex.Match(text, @"\[CLIENT:\s*(?<c>[^\]]+)\]");
                if (m.Success && (!wins.TryGetValue(m.Groups["c"].Value.Trim(), out var d) || time > d)) wins[m.Groups["c"].Value.Trim()] = time;
            }
        }
        catch (SqlException) { /* success auditing is optional */ }
        foreach (var (key, g) in groups.OrderByDescending(k => k.Value.N))
        {
            var (login, client) = key; var spray = client != "(unknown)" && perIp.GetValueOrDefault(client) >= 5;
            var sev = g.N >= 50 || spray ? Sev.High : g.N >= 10 ? Sev.Medium : Sev.Low;
            var flags = new List<string>(); if (spray) flags.Add($"{perIp[client]} different logins tried from this address");
            if (wins.TryGetValue(client, out var win) && win >= g.First && g.N >= 10) { sev = Sev.Critical; flags.Add($"a sign-in SUCCEEDED from this address at {F(win)}"); }
            var hits = SuspicionRules.ScanKeywords(login + " " + client, x.Keywords); if (hits.Count > 0) sev = (Sev)Math.Max((int)sev, (int)Sev.High);
            Add(f, sev, new[] { login, client, g.N.ToString("N0", CultureInfo.InvariantCulture) + (flags.Count > 0 ? "  ⚠ " + string.Join("; ", flags) : ""), F(g.First), F(g.Last), string.Join("; ", g.Reasons) }, null, hits);
            if (sev >= Sev.Medium) Tl(x, g.Last, sev, $"{g.N} failed sign-ins" + (flags.Count > 0 ? " (" + flags[^1] + ")" : ""), login, login, client, null, "Error log");
        }
        Order(f);
        f.Message = fails.Count == 0 ? "No failed sign-ins in the error log for this window." : $"{fails.Count:N0} failed sign-in(s) read from the SQL Server error log. " + (wins.Count == 0 ? "Successful sign-ins are not written to the error log here (login auditing is set to failures only), so a guessing address that later got in can not be shown." : "");
        if (f.Count == 0) f.Severity = "Info";
        var list = new List<SecFinding> { f };

        var cfg = NewFinding("logins-config", "Sign-ins", "Server settings changed (error log)", "SQL Server writes a line whenever someone changes a server option such as xp_cmdshell. This shows when, though not by whom: match the time against the Security events and Sign-ins.",
            "Confirm each change against your change records.", "Time", "Message");
        foreach (var (time, text) in await ReadErrorLog(x, "Configuration option", ct, 400))
        {
            var risky = Regex.IsMatch(text, @"xp_cmdshell|Ole Automation|Ad Hoc Distributed|clr enabled|default trace|remote admin|external scripts", RegexOptions.IgnoreCase);
            Add(cfg, risky ? Sev.High : Sev.Low, new[] { F(time), Cap(text, 200) });
            if (risky) Tl(x, time, Sev.High, "Server option changed", Cap(text, 90), null, null, null, "Error log");
        }
        Order(cfg); if (cfg.Count == 0) { cfg.Severity = "Info"; cfg.Message = "No server option changes in this window."; }
        list.Add(cfg);
        return list;
    }

    // ------------------------------------------------------------------ 8. security events from the default trace
    private Task<List<SecFinding>> SecurityEvents(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("security-events", "Security events", "Permission, account and backup events (who, from where)", "Everything the server's built-in audit recorded that touches security: logins and users added or changed, role membership, permission grants and revokes, ownership changes, backups and restores.",
            "Match unexpected events with the Who / Host / Application columns to the person or server responsible. A backup or restore you did not run can mean the data was copied.", "Time", "Event", "Who", "From (host)", "Application", "Target", "Detail");
        if (x.Trace is null) { f.Checked = false; f.Message = x.TraceProblem; return Task.FromResult(new List<SecFinding> { f }); }
        foreach (var t in x.Trace.Where(t => !t.Event.StartsWith("Object:")))
        {
            var e = t.Event;
            var sev = Regex.IsMatch(e, @"Add Login to Server Role|Add Member to DB Role|Add DB User|Add Login|Login Change|Add Role|Server Principal|Database Principal|Take Ownership|Server Role|Credential|Impersonation", RegexOptions.IgnoreCase) ? Sev.High
                    : Regex.IsMatch(e, @"GDR|Backup|Restore|Database Operation|Server Alter Trace|Assembly", RegexOptions.IgnoreCase) ? Sev.Medium
                    : Regex.IsMatch(e, @"DBCC|Server Starts|Server Stops", RegexOptions.IgnoreCase) ? Sev.Low : Sev.Info;
            var target = string.Join(" / ", new[] { t.TargetLogin, t.TargetUser, t.Role, t.Object }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var hits = SuspicionRules.ScanKeywords(string.Join(" ", t.Login, t.Host, t.Object, t.Text, target), x.Keywords);
            if (hits.Count > 0) sev = (Sev)Math.Max((int)sev, (int)Sev.High);
            Add(f, sev, new[] { F(t.Time), e.Replace("Audit ", ""), Dash(t.Login), Dash(t.Host), Dash(t.App), Dash(target), Cap(Dash(t.Text), 160) }, t.Text, hits);
            if (sev >= Sev.Medium) Tl(x, t.Time, sev, e.Replace("Audit ", ""), Dash(target), t.Login, t.Host, t.App, "Default trace");
        }
        Order(f);
        f.Message = f.Count == 0 ? "The default trace recorded no security events in this window." : (x.Trace.Count == 0 ? null : "The default trace is small and rolls over: on a busy server it may only reach back a few days. Events older than its first record are not covered.");
        if (f.Count == 0) f.Severity = "Info";
        return Task.FromResult(new List<SecFinding> { f });
    }

    // ------------------------------------------------------------------ 9. connections right now
    private async Task<List<SecFinding>> Connections(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("connections", "Connections", "Who is connected right now, and from where", "Every client with open sessions: login, machine, program and address. A web or service login connecting with a query tool, an unknown address, or the sa login, is worth asking about.",
            "Ask the owner of each unfamiliar address or program. KILL the session from the Instance page if it is hostile.", "Login", "Host", "Program", "Client address", "Sessions", "Connected since");
        var sets = await Q(x, """
            SELECT s.login_name, s.host_name, s.program_name, c.client_net_address, COUNT(*) AS sessions, MIN(s.login_time) AS since
            FROM sys.dm_exec_sessions s LEFT JOIN sys.dm_exec_connections c ON c.session_id = s.session_id
            WHERE s.is_user_process = 1 AND s.session_id <> @@SPID
            GROUP BY s.login_name, s.host_name, s.program_name, c.client_net_address
            """, ct);
        foreach (var r in sets[0].Rows)
        {
            var login = S(r[0]); var prog = S(r[2]); var tool = SuspicionRules.IsInteractiveTool(prog);
            var sa = string.Equals(login, "sa", StringComparison.OrdinalIgnoreCase);
            var hits = new List<RuleHit>();
            if (tool) hits.Add(new RuleHit("tool", "interactive or attack tool", Sev.Medium, "A query tool or scripting client, not the application's own driver.", prog));
            if (sa) hits.Add(new RuleHit("sa", "sa login in use", Sev.High, "The built-in sa account should not be used day to day.", login));
            hits.AddRange(SuspicionRules.ScanKeywords(string.Join(" ", login, S(r[1]), prog, S(r[3])), x.Keywords));
            var sev = hits.Count == 0 ? Sev.Info : SuspicionRules.Max(hits);
            Add(f, sev, new[] { login, Dash(S(r[1])), Dash(prog), Dash(S(r[3])), L(r[4]).ToString("N0", CultureInfo.InvariantCulture), F(Dt(r[5])) }, null, hits);
        }
        Order(f);
        if (f.Rows.Count > 0 && f.Rows.All(r => r.Severity == "Info")) f.Message = "Nothing unusual about the programs or logins connected now. (This is the present moment, not the attack window: sessions that already disconnected are not shown.)";
        else f.Message = "This is the present moment, not the attack window: sessions that already disconnected are not shown.";
        return new() { f };
    }

    // ------------------------------------------------------------------ verdict and report
    private static void Finish(SecReport r, SqlPlatform platform)
    {
        var real = r.Findings.Where(f => f.Checked && f.Count > 0).ToList();
        foreach (Sev s in new[] { Sev.Critical, Sev.High, Sev.Medium, Sev.Low })
            r.Counts[s.ToString()] = real.Count(f => Parse(f.Severity) == s);
        r.Counts["NotChecked"] = r.Findings.Count(f => !f.Checked);
        r.Counts["Clean"] = r.Findings.Count(f => f.Checked && f.Count == 0);
        var top = real.Select(f => Parse(f.Severity)).DefaultIfEmpty(Sev.Info).Max();
        r.Verdict = top.ToString();
        r.Headline = top switch
        {
            Sev.Critical => "Critical signs of compromise found. Treat this server as potentially breached until each critical finding is explained.",
            Sev.High => "High-risk findings need explaining before you can call this server clean.",
            Sev.Medium => "Some unusual activity to review. No clear sign of an attack.",
            Sev.Low => "Only minor observations. Nothing points at an attack.",
            _ => r.Counts["NotChecked"] > 0 ? "Nothing suspicious found in what could be checked; some checks could not run (see Coverage)." : "Nothing suspicious found in this window."
        };
        r.Findings = r.Findings.OrderBy(f => !f.Checked ? 1 : 0).ThenByDescending(f => f.Count > 0 ? (int)Parse(f.Severity) : -1).ThenBy(f => f.Category).ToList();
        r.Timeline = r.Timeline.OrderBy(t => t.Time).ToList();
        r.NextSteps = real.Where(f => Parse(f.Severity) >= Sev.Medium).OrderByDescending(f => Parse(f.Severity)).Select(f => $"[{f.Severity}] {f.Title}: {f.Action}").Take(8).ToList();
        if (r.NextSteps.Count > 0)
        {
            r.NextSteps.Add("Preserve evidence first: export this report, script out suspicious objects, and keep the transaction log and backups from the time of the incident.");
            r.NextSteps.Add("Contain: rotate the application's SQL password and any credential an attacker could have read, block the offending addresses, and fix the code path that allowed injection.");
        }
        r.Limits.Add("This report reads what SQL Server already keeps: catalog dates, the default trace, Query Store, the plan cache and the error log. It can show who and from where only where the server recorded it.");
        r.Limits.Add("Data changes (rows deleted, inserted, updated) come from the transaction log and are produced by the 'Change & delete audit' tab; tick the box when running the investigation to start that audit too.");
        if (platform == SqlPlatform.AzureDb) r.Limits.Add("Azure SQL Database keeps no default trace or error log: turn on Azure SQL Auditing and give its location to the Change & delete audit to learn who ran which statement.");
        r.Limits.Add("Signatures are evidence, not proof. Each flag shows the words that matched so a DBA can judge it.");
    }
}
