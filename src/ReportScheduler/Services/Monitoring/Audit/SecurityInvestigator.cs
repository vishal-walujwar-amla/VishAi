using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Audit;

public sealed class SecRow
{
    public string[] Cells { get; set; } = Array.Empty<string>();
    public string Severity { get; set; } = "Info";
    /// <summary>The full script or statement, so the DBA can read what was flagged. Shown on click.</summary>
    public string? Script { get; set; }
    public List<RuleHit> Hits { get; set; } = new();
    /// <summary>For an injection-shaped statement: where it starts, where it came from, who sent it, what it reached, and a report to hand on.</summary>
    public SqliIncident? Incident { get; set; }
    /// <summary>What the statement source recorded about it, kept until the incident is built; not sent.</summary>
    [System.Text.Json.Serialization.JsonIgnore] internal StatementMeta? Meta { get; set; }
}

/// <summary>Facts a statement source recorded about one statement (Query Store, plan cache or a live session).</summary>
internal sealed record StatementMeta(string Source, string? Database, string? Procedure, SqliExecution? Execution, SqliSource? Exact = null);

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
    /// <summary>Weakest score kept once the working list is full (so a better row replaces it); internal bookkeeping, not sent.</summary>
    [System.Text.Json.Serialization.JsonIgnore] internal int MinKept = -1;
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
    private readonly IServiceScopeFactory? _scopes;
    private readonly OwnStatementLog? _ownLog;
    private readonly ReportScheduler.Services.Monitoring.Traffic.TrafficGeo? _geo;

    /// <param name="scopes">Reads the Database traffic history (who was connected when a statement ran); without it that part says so.</param>
    /// <param name="geo">Names the place of a client address (named networks, offline IP table).</param>
    public SecurityInvestigator(MonitorTargets targets, MonitorService monitor, IOptions<MonitorOptions> opt, IServiceScopeFactory? scopes = null, ReportScheduler.Services.Monitoring.Traffic.TrafficGeo? geo = null, OwnStatementLog? ownLog = null)
    { _targets = targets; _monitor = monitor; _opt = opt.Value; _scopes = scopes; _geo = geo; _ownLog = ownLog; }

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
        public int Timeout; public List<TraceRow>? Trace; public string? TraceProblem; public int SampleRows = DefaultSampleRows;
        public MonitorTarget Target = null!; public int UtcOffsetMinutes; public string? Login;
        /// <summary>"VishAi sent this text" from <see cref="OwnStatementLog"/>; null when the log could not be read.</summary>
        public Func<string, bool>? SentByVishAi;
        /// <summary>The same investigation on another connection: checks run in parallel, each on its own session.</summary>
        public Ctx With(SqlConnection c) => new() { Conn = c, Platform = Platform, From = From, To = To, Keywords = Keywords, Report = Report, Timeout = Timeout, Trace = Trace, TraceProblem = TraceProblem, SampleRows = SampleRows, Target = Target, UtcOffsetMinutes = UtcOffsetMinutes, Login = Login, SentByVishAi = SentByVishAi };
    }
    private sealed record TraceRow(DateTime Time, string Event, string? Login, string? Host, string? App, string? Database, string? Object, string? ObjectType, string? TargetLogin, string? TargetUser, string? Role, string? Text);

    /// <summary>Checks running at the same time. Each holds one connection; more would only compete for the same server.</summary>
    public const int Parallelism = 4;
    /// <summary>Rows read per table by the stored-payload scan.</summary>
    public const int DefaultSampleRows = 2000;
    /// <summary>Statements read per source (Query Store, plan cache, plan stubs). Far above a normal window; a cap only so a runaway cache cannot hold the scan forever.</summary>
    public const int MaxStatements = 50_000;

    public async Task<SecReport> RunAsync(MonitorTarget t, string database, DateTime from, DateTime to, IReadOnlyList<string> keywords, CancellationToken ct, Action<int, int, string>? onStep = null, bool scanData = true)
    {
        Validate(from, to, keywords);
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        var report = new SecReport { Server = t.Server, Database = database, Platform = platform.Label(), From = from, To = to, Keywords = keywords.ToArray() };
        var x = new Ctx { Platform = platform, From = from, To = to, Keywords = keywords.ToList(), Report = report, Timeout = Math.Clamp(_opt.AuditTimeoutMinutes * 60, 60, 300) };
        if (_ownLog is not null) x.SentByVishAi = await _ownLog.MatcherAsync(ct);
        await using (var conn = await _targets.OpenAsync(t, database, ct))
        {
            report.Database = conn.Database;
            x.Target = t;
            try
            {
                await using var who = new SqlCommand("SELECT DATEDIFF(MINUTE, SYSUTCDATETIME(), SYSDATETIME()), SUSER_SNAME()", conn) { CommandTimeout = 30 };
                await using var rd = await who.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct)) { x.UtcOffsetMinutes = rd.GetInt32(0); x.Login = rd.IsDBNull(1) ? null : rd.GetString(1); }
            }
            catch (SqlException) { /* only used for wording and the traffic time match */ }
            x.Conn = conn;
            onStep?.Invoke(0, 10, "Connected. Reading the server's default trace…");
            await LoadTraceAsync(x, ct);
        }

        var checks = new List<(string Id, string Category, string Title, Func<Ctx, Task<List<SecFinding>>> Run)>
        {
            // the slow ones first, so they start at once and the quick ones fill the gaps
            ("statements", "Statements", "Statements that look like SQL injection or abuse", c => Statements(c, ct)),
            ("modules", "Code", "Risky code stored in the database", c => Modules(c, ct)),
            ("ddl", "Objects", "Objects created, changed or dropped", c => Ddl(c, ct)),
            ("session-sql", "Statements", "Last statement sent by each connected session", c => SessionSql(c, ct)),
            ("errors", "Statements", "Errors an injection attempt leaves behind", c => ProbeErrors(c, ct)),
            ("grants", "Accounts", "Dangerous permissions", c => Grants(c, ct)),
            ("principals", "Accounts", "Accounts and permissions", c => Principals(c, ct)),
            ("config", "Configuration", "Settings and features an attacker uses", c => Config(c, ct)),
            ("jobs", "Jobs", "SQL Agent jobs created or changed", c => Jobs(c, ct)),
            ("logins", "Sign-ins", "Failed and suspicious sign-ins", c => Logins(c, ct)),
            ("security-events", "Security events", "Security-relevant events (default trace)", c => SecurityEvents(c, ct)),
            ("connections", "Connections", "Who is connected right now, and from where", c => Connections(c, ct)),
        };
        if (scanData) checks.Insert(2, ("data", "Data", "Attack text stored in table data", c => StoredPayloads(c, ct)));

        var results = new List<SecFinding>[checks.Count];
        var done = 0;
        using var gate = new SemaphoreSlim(Parallelism);
        await Task.WhenAll(checks.Select(async (c, i) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await using var own = await _targets.OpenAsync(t, report.Database, ct);
                    results[i] = await c.Run(x.With(own));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    var perm = MonitorService.IsPermissionError(ex);
                    results[i] = new() { new SecFinding
                    {
                        Id = c.Id, Category = c.Category, Title = c.Title, Checked = false,
                        Message = perm ? "Not checked: the login used for this server lacks permission (" + NeededFor(c.Id) + "). Use a login that has it, or run this part in SSMS." : "Not checked: " + MonitorService.FriendlyError(ex)
                    } };
                }
            }
            finally
            {
                gate.Release();
                onStep?.Invoke(1 + Interlocked.Increment(ref done), checks.Count + 1, c.Title + " done");
            }
        }));
        foreach (var r in results) report.Findings.AddRange(r);
        Finish(report, platform);
        return report;
    }

    private static string NeededFor(string id) => id switch
    {
        "statements" or "session-sql" => "VIEW DATABASE STATE / VIEW SERVER STATE",
        "errors" => "VIEW SERVER STATE",
        "data" => "SELECT on the tables",
        "grants" => "VIEW DEFINITION (and VIEW ANY DEFINITION for server permissions)",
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

    private Task<List<ResultSetDto>> Q(Ctx x, string sql, CancellationToken ct, int maxRows = 5000)
    {
        RememberOwn(sql);
        return SqlRunner.RunAsync(x.Conn, sql, P(x), x.Timeout, maxRows, ct);
    }

    /// <summary>Reads rows one at a time, so a whole plan cache or module catalogue never sits in memory. Returns how many rows were read.</summary>
    private static async Task<int> Stream(Ctx x, string sql, Action<SqlDataReader> row, CancellationToken ct, int max, params SqlParameter[] extra)
    {
        RememberOwn(sql);
        await using var cmd = new SqlCommand(sql, x.Conn) { CommandTimeout = x.Timeout };
        cmd.Parameters.AddRange(P(x)); cmd.Parameters.AddRange(extra);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var n = 0;
        while (n < max && await rd.ReadAsync(ct)) { row(rd); n++; }
        return n;
    }
    private static object? V(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetValue(i);

    // ------------------------------------------------------------------ this investigator's own statements
    // Its queries read sys.sql_logins, password hashes and the like, so a second run used to find the first run's queries in the plan cache and
    // flag them, crowding real findings out. They are recognised by their exact text (parameter list removed) and skipped.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Own = new();
    private static readonly Regex ParamPrefix = new(@"^\s*\((?:[^()]|\([^()]*\))*\)", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(500));
    internal static string NormaliseStatement(string text)
    {
        try
        {
            var t = text.TrimStart();
            if (t.StartsWith("(@", StringComparison.Ordinal)) t = ParamPrefix.Replace(t, "", 1);
            return Spaces.Replace(t, " ").Trim();
        }
        catch (RegexMatchTimeoutException) { return text; }
    }
    internal static void RememberOwn(string sql) { if (Own.Count < 500) Own.TryAdd(NormaliseStatement(sql), 0); }
    private static bool IsOwn(Ctx x, string text) => IsOwn(text) || (x.SentByVishAi?.Invoke(text) ?? false);
    internal static bool IsOwn(string text) => SuspicionRules.IsPayloadScan(text) || (text.Length < 20_000 && Own.ContainsKey(NormaliseStatement(text)));

    private static string Rank(Sev s) => s.ToString();
    private static Sev Parse(string s) => Enum.TryParse<Sev>(s, out var v) ? v : Sev.Info;

    private static SecFinding NewFinding(string id, string cat, string title, string what, string action, params string[] columns) =>
        new() { Id = id, Category = cat, Title = title, What = what, Action = action, Columns = columns };

    /// <summary>Rows kept while a check runs. Only <see cref="MaxRows"/> are sent, but they are the worst of all of them, not the first ones read.</summary>
    internal const int KeepRows = 2000;

    /// <summary>
    /// Worst first: severity, then injection shapes and your own search terms ahead of mere capabilities, then rows with more evidence.
    /// Before this ranking, rows past the first 150 were dropped as they arrived, so on a busy server (or a second run, which also saw the
    /// first run's own queries) a real injection statement read late silently vanished from the report.
    /// </summary>
    internal static int Score(SecRow r) => (int)Parse(r.Severity) * 100 + (r.Hits.Any(h => h.Rule.StartsWith("sqli-", StringComparison.Ordinal) || h.Rule == "keyword") ? 50 : 0) + Math.Min(r.Hits.Count, 9);

    /// <returns>The row, or null when it was not kept (the list is full of worse rows).</returns>
    internal static SecRow? Add(SecFinding f, Sev sev, string[] cells, string? script = null, IEnumerable<RuleHit>? hits = null)
    {
        f.Count++;
        if (Parse(f.Severity) < sev) f.Severity = Rank(sev);
        var row = new SecRow { Cells = cells, Severity = Rank(sev), Script = script, Hits = hits?.ToList() ?? new() };
        if (f.Rows.Count < KeepRows) { f.Rows.Add(row); return row; }
        f.Truncated = true;
        if (f.MinKept < 0) f.MinKept = f.Rows.Min(Score);
        var s = Score(row);
        if (s <= f.MinKept) return null;
        var weakest = f.Rows.FindIndex(r => Score(r) == f.MinKept);
        f.Rows[weakest] = row;
        f.MinKept = f.Rows.Min(Score);
        return row;
    }

    private static void Tl(Ctx x, DateTime? time, Sev sev, string ev, string? obj, string? who, string? from, string? app, string source)
    {
        if (time is null) return;
        lock (x.Report.Timeline)
        {
            if (x.Report.Timeline.Count >= 3000) return;
            x.Report.Timeline.Add(new SecTimelineItem { Time = time.Value, Severity = Rank(sev), Event = ev, Object = obj, Who = who, From = from, App = app, Source = source });
        }
    }

    /// <summary>Sorts rows worst first (stable, so the order the check read them in breaks ties) and keeps the <see cref="MaxRows"/> worst.</summary>
    internal static void Order(SecFinding f)
    {
        f.Rows = f.Rows.Select((r, i) => (r, i)).OrderByDescending(p => Score(p.r)).ThenBy(p => p.i).Select(p => p.r).ToList();
        if (f.Rows.Count > MaxRows) { f.Rows = f.Rows.Take(MaxRows).ToList(); f.Truncated = true; }
    }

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
        var inj = NewFinding("injectable", "Code", "Routines that build SQL from their own text parameters (injection entry points)", "Stored procedures and functions that glue a text parameter into dynamic SQL without QUOTENAME or sp_executesql parameters. If the application passes user input to that parameter, this is where an injection gets in, even when the application itself uses parameters.",
            "Rewrite the dynamic SQL with sp_executesql and real parameters (QUOTENAME for object names). Until then, check the callers validate the value. Click a row to read the routine with the concatenation highlighted.", "Routine", "Parameters glued into SQL", "Runs as", "Last changed");

        // text parameters of every routine (alias types resolve to their base type through system_type_id)
        var stringParams = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        await Stream(x, """
            SELECT SCHEMA_NAME(o.schema_id) + N'.' + o.name, p.name
            FROM sys.parameters p JOIN sys.objects o ON o.object_id = p.object_id
            WHERE o.is_ms_shipped = 0 AND p.system_type_id IN (35, 99, 167, 175, 231, 239) AND p.name <> N''
            """, r =>
        {
            var n = r.GetString(0);
            if (!stringParams.TryGetValue(n, out var l)) stringParams[n] = l = new();
            l.Add(r.GetString(1));
        }, ct, 200_000);

        var total = await Stream(x, """
            SELECT SCHEMA_NAME(o.schema_id) + N'.' + o.name AS name, o.type_desc, o.create_date, o.modify_date,
                   CASE WHEN m.definition IS NULL THEN 1 ELSE 0 END AS enc, m.execute_as_principal_id, LEFT(m.definition, 60000) AS def
            FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id
            WHERE o.is_ms_shipped = 0 ORDER BY o.modify_date DESC
            """, r =>
        {

            var name = r.GetString(0); var type = r.GetString(1); var created = r.GetDateTime(2); var mod = r.GetDateTime(3);
            var enc = r.GetInt32(4) == 1; var execAs = r.IsDBNull(5) ? (int?)null : r.GetInt32(5); var def = r.IsDBNull(6) ? null : r.GetString(6);
            var inWindow = (mod >= x.From && mod < x.To) || (created >= x.From && created < x.To);

            var hits = SuspicionRules.ScanCode(def); hits.AddRange(SuspicionRules.ScanKeywords(name + "\n" + def, x.Keywords));
            if (enc) hits.Add(new RuleHit("encrypted", "encrypted, cannot be read", Sev.Medium, "The code is stored encrypted and can not be inspected.", name));
            if (hits.Count > 0)
            {
                var sev = SuspicionRules.Max(hits);
                // old code that is merely using dynamic SQL is normal; the same finding on code changed in the window is what matters
                if (!inWindow && sev <= Sev.Medium) sev = Sev.Low;
                if (inWindow && sev < Sev.High) sev = Sev.High;
                Add(f, sev, new[] { name, type.Replace('_', ' ').ToLowerInvariant() + (inWindow ? " · CHANGED IN WINDOW" : ""), F(mod), string.Join(", ", hits.Select(h => h.Label).Distinct()) }, def, hits);
            }

            if (def is not null && stringParams.TryGetValue(name, out var ps))
            {
                var glued = SuspicionRules.InjectableParameters(def, ps);
                if (glued.Count > 0)
                {
                    // EXECUTE AS OWNER (-2) or a named user: an injected statement runs with those rights, not the caller's
                    var elevated = execAs is not null;
                    var sev = inWindow || elevated ? Sev.High : Sev.Medium;
                    var gHits = glued.Select(g => new RuleHit("sqli-entry", "parameter " + g.Param + " glued into dynamic SQL", sev, "The value of " + g.Param + " becomes part of the SQL text, so a quote in it changes the statement.", g.Snippet)).ToList();
                    Add(inj, sev, new[] { name + (inWindow ? "  · CHANGED IN WINDOW" : ""), string.Join(", ", glued.Select(g => g.Param)), execAs switch { null => "caller", -2 => "OWNER", _ => "user id " + execAs }, F(mod) }, def, gHits);
                }
            }
        }, ct, 50_000);
        Order(f); Order(inj);
        f.Message = f.Count == 0 ? $"{total:N0} routine(s) read: none contains the dangerous patterns searched for." : $"{total:N0} routine(s) read, {f.Count} flagged.";
        if (f.Count == 0) f.Severity = "Info";
        inj.Message = inj.Count == 0 ? $"{total:N0} routine(s) read: none glues a text parameter into dynamic SQL." : "A heuristic: the routine may check the value before using it. Routines running as OWNER are ranked higher because an injection there gets the owner's rights.";
        if (inj.Count == 0) inj.Severity = "Info";
        return new() { f, inj };
    }

    // ------------------------------------------------------------------ 3. statements the server ran
    private async Task<List<SecFinding>> Statements(Ctx x, CancellationToken ct)
    {
        string[] cols = { "First seen", "Last seen", "Runs / result", "Where it comes from", "Likely sender", "Flags" };
        var strong = NewFinding("statements", "Statements", "Statements that look like SQL injection or abuse", "Statements the server executed in the window that match known injection and abuse shapes (always-true conditions, stacked commands after a quote, UNION probes, xp_cmdshell, hex/CHAR obfuscation). Open a row for the incident: where the injection starts in the statement, where it came from, who was sending it, which tables it reached, and a report to hand to the application team.",
            "Open each incident and send its report (Copy report) to the application team: they fix the code that built the statement with parameters. Check the sign-ins and Objects findings for what the attacker did next.", cols);
        var weak = NewFinding("statements-weak", "Statements", "Weaker signals in statements (probes and enumeration)", "Statements that read schema or version details. Often normal tools; listed so you can check the pattern against the strong findings.",
            "Only interesting if the same time and source line up with a strong finding.", cols);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<string>(); var problems = new List<string>(); var skippedOwn = 0;
        void Consider(string text, string src, string? db, string? proc, SqliExecution e)
        {
            if (!seen.Add(text.Length > 400 ? text[..400] + text.Length : text)) return;
            if (IsOwn(x, text)) { skippedOwn++; return; }
            var hits = SuspicionRules.ScanStatement(text); hits.AddRange(SuspicionRules.ScanKeywords(text, x.Keywords));
            if (hits.Count == 0) return;
            var sev = SuspicionRules.Max(hits);
            var target = sev >= Sev.High ? strong : weak;
            var (kind, _) = InjectionForensics.OriginOf(text, proc, db);
            var where = (kind switch { "procedure" => "inside " + proc, "prepared" => "client, prepared statement", _ => "client, ad hoc SQL" }) + (db is null ? "" : " · " + db) + " · " + src;
            var row = Add(target, target == weak ? Sev.Low : sev, new[] { F(e.First), F(e.Last), RunsCell(e), where, "—", string.Join(", ", hits.Select(h => h.Label).Distinct()) }, text, hits);
            if (row is not null && target == strong) row.Meta = new StatementMeta(src, db, proc, e);
            if (sev >= Sev.High) Tl(x, e.Last, sev, "Suspicious statement executed", Cap(Regex.Replace(text, @"\s+", " "), 80), null, null, null, src);
        }
        SqlParameter MaxParam() => new("@max", System.Data.SqlDbType.Int) { Value = MaxStatements };   // a parameter belongs to one command only
        static double? D(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);
        static string? Str(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
        static SqliExecution Exec(long runs, DateTime? first, DateTime? last, long? failed, long? aborted, double? rowsTotal, double? maxRows, double? durUs, double? cpuUs, double? reads)
        {
            double? Avg(double? total) => total is { } t && runs > 0 ? t / runs : null;
            return new SqliExecution
            {
                Runs = runs, First = first, Last = last, Failed = failed, Aborted = aborted, AvgRows = Avg(rowsTotal), MaxRows = maxRows is { } m ? (long)m : null,
                AvgMs = Avg(durUs) / 1000, AvgCpuMs = Avg(cpuUs) / 1000, AvgReads = Avg(reads)
            };
        }

        // Every statement in the window, not the newest few thousand: on a busy server a one-off injection from an hour ago is far down the list,
        // which is why it used to disappear when the investigation was run again a little later.
        try
        {
            var n = await Stream(x, """
                DECLARE @tz int = DATEPART(TZOFFSET, SYSDATETIMEOFFSET());
                DECLARE @f datetimeoffset = TODATETIMEOFFSET(@from, @tz), @t datetimeoffset = TODATETIMEOFFSET(@to, @tz);
                WITH r AS (
                    SELECT q.query_text_id, MAX(q.object_id) AS obj, SUM(rs.count_executions) AS runs,
                           SUM(CASE WHEN rs.execution_type = 4 THEN rs.count_executions ELSE 0 END) AS failed,
                           SUM(CASE WHEN rs.execution_type = 3 THEN rs.count_executions ELSE 0 END) AS aborted,
                           SUM(rs.avg_rowcount * rs.count_executions) AS rows_total, CAST(MAX(rs.max_rowcount) AS float) AS max_rows,
                           SUM(rs.avg_duration * rs.count_executions) AS dur_total, SUM(rs.avg_cpu_time * rs.count_executions) AS cpu_total,
                           SUM(rs.avg_logical_io_reads * rs.count_executions) AS reads_total,
                           MIN(rs.first_execution_time) AS f, MAX(rs.last_execution_time) AS l
                    FROM sys.query_store_runtime_stats rs
                    JOIN sys.query_store_plan p ON p.plan_id = rs.plan_id
                    JOIN sys.query_store_query q ON q.query_id = p.query_id
                    WHERE rs.last_execution_time >= @f AND rs.first_execution_time < @t
                    GROUP BY q.query_text_id)
                SELECT TOP (@max) r.runs, CONVERT(datetime2, SWITCHOFFSET(r.f, @tz)), CONVERT(datetime2, SWITCHOFFSET(r.l, @tz)), LEFT(qt.query_sql_text, 8000),
                       CASE WHEN r.obj > 0 THEN OBJECT_SCHEMA_NAME(r.obj) + N'.' + OBJECT_NAME(r.obj) END,
                       r.failed, r.aborted, r.rows_total, r.max_rows, r.dur_total, r.cpu_total, r.reads_total
                FROM r JOIN sys.query_store_query_text qt ON qt.query_text_id = r.query_text_id
                ORDER BY r.l DESC
                """, r =>
            {
                var e = Exec(L(V(r, 0)), Dt(V(r, 1)), Dt(V(r, 2)), L(V(r, 5)), L(V(r, 6)), D(r, 7), D(r, 8), D(r, 9), D(r, 10), D(r, 11));
                Consider(Str(r, 3) ?? "", "Query Store", x.Report.Database, Str(r, 4), e);
            }, ct, MaxStatements, MaxParam());
            sources.Add($"Query Store ({n:N0} statements)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add("Query Store: " + (MonitorService.IsPermissionError(ex) ? "no permission (" + Grant(x, "VIEW DATABASE STATE") + ")" : MonitorService.FriendlyError(ex))); }
        try
        {
            // One row per batch (its statements summed), and one batch per shape: ad hoc copies that differ only in literal values share a query_hash,
            // so a server with 100,000 near-identical cached batches sends each shape once (the newest two of it). Injected text changes the shape.
            var n = await Stream(x, """
                WITH s AS (
                    SELECT qs.sql_handle, SUM(qs.execution_count) AS runs, MIN(qs.creation_time) AS first_seen, MAX(qs.last_execution_time) AS last_seen,
                           CHECKSUM_AGG(CHECKSUM(qs.query_hash)) AS shape, COUNT(*) AS stmts, MAX(qs.plan_handle) AS ph,
                           CAST(SUM(qs.total_rows) AS float) AS rows_total, CAST(MAX(qs.max_rows) AS float) AS max_rows, CAST(SUM(qs.total_elapsed_time) AS float) AS dur_total,
                           CAST(SUM(qs.total_worker_time) AS float) AS cpu_total, CAST(SUM(qs.total_logical_reads) AS float) AS reads_total
                    FROM sys.dm_exec_query_stats qs
                    WHERE qs.last_execution_time >= @from AND qs.creation_time < @to
                    GROUP BY qs.sql_handle),
                d AS (SELECT s.*, ROW_NUMBER() OVER (PARTITION BY s.shape, s.stmts ORDER BY s.last_seen DESC) AS rn, COUNT(*) OVER (PARTITION BY s.shape, s.stmts) AS copies FROM s)
                SELECT TOP (@max) d.runs, d.first_seen, d.last_seen, d.copies, DB_NAME(CONVERT(int, pa.value)) AS db, LEFT(t.text, 8000),
                       CASE WHEN t.objectid IS NOT NULL THEN OBJECT_SCHEMA_NAME(t.objectid, t.dbid) + N'.' + OBJECT_NAME(t.objectid, t.dbid) END,
                       d.rows_total, d.max_rows, d.dur_total, d.cpu_total, d.reads_total
                FROM d CROSS APPLY sys.dm_exec_sql_text(d.sql_handle) t
                OUTER APPLY (SELECT value FROM sys.dm_exec_plan_attributes(d.ph) WHERE attribute = N'dbid') pa
                WHERE d.rn <= 2
                ORDER BY d.last_seen DESC
                """, r =>
            {
                var copies = L(V(r, 3));
                var e = Exec(L(V(r, 0)), Dt(V(r, 1)), Dt(V(r, 2)), null, null, D(r, 7), D(r, 8), D(r, 9), D(r, 10), D(r, 11));
                Consider(Str(r, 5) ?? "", "plan cache" + (copies > 2 ? $" ({copies:N0} copies)" : ""), Str(r, 4), Str(r, 6), e);
            }, ct, MaxStatements, MaxParam());
            sources.Add($"plan cache ({n:N0} batches)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add("Plan cache: " + (MonitorService.IsPermissionError(ex) ? "needs " + Grant(x, "VIEW SERVER STATE") : MonitorService.FriendlyError(ex))); }
        try
        {
            // Plans without run statistics: the stubs "optimize for ad hoc workloads" keeps for a one-off batch, and the shells of auto-parameterised
            // statements. They hold the original text (with the literal the attacker typed) but no time, so they are listed as "time not recorded".
            var n = await Stream(x, """
                SELECT TOP (@max) cp.usecounts, cp.cacheobjtype, DB_NAME(CONVERT(int, pa.value)) AS db, LEFT(t.text, 8000)
                FROM sys.dm_exec_cached_plans cp
                CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) t
                OUTER APPLY (SELECT value FROM sys.dm_exec_plan_attributes(cp.plan_handle) WHERE attribute = N'dbid') pa
                WHERE cp.objtype IN (N'Adhoc', N'Prepared') AND NOT EXISTS (SELECT 1 FROM sys.dm_exec_query_stats qs WHERE qs.plan_handle = cp.plan_handle)
                """, r =>
            {
                Consider(Str(r, 3) ?? "", (r.GetString(1).Contains("Stub") ? "plan stub" : "plan shell") + " (time not recorded)", Str(r, 2), null, new SqliExecution { Runs = L(V(r, 0)) });
            }, ct, MaxStatements, MaxParam());
            sources.Add($"{n:N0} plan stubs/shells");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add("Plan stubs: " + (MonitorService.IsPermissionError(ex) ? "needs " + Grant(x, "VIEW SERVER STATE") : MonitorService.FriendlyError(ex))); }

        if (sources.Count == 0) { strong.Checked = false; strong.Message = "Not checked. " + string.Join(" ", problems); return new() { strong }; }
        Order(strong); Order(weak);
        await EnrichAsync(x, strong.Rows, ct);
        var note = "Read " + string.Join(", ", sources) + (problems.Count > 0 ? "; " + string.Join("; ", problems) : "") + (skippedOwn > 0 ? $"; {skippedOwn} queries sent by VishAi itself skipped (monitoring, scans, console and toolkit queries, recognised by their exact text)" : "")
            + (x.SentByVishAi is null ? "; VishAi's record of its own queries could not be read, so only this investigation's own queries and its deep data scans were left out" : "") + ". The server does not record which client sent an ad hoc statement: each incident names the exact session when it is still connected, otherwise the clients that were talking to the database at that time (Monitoring › Database traffic). Query Store skips cheap one-off statements by default and the plan cache forgets on restart, so a missing statement is not proof it never ran.";
        strong.Message = (strong.Count == 0 ? "No statement matched an injection or abuse pattern. " : "") + note;
        if (strong.Count == 0) strong.Severity = "Info";
        if (weak.Count == 0) { weak.Severity = "Info"; weak.Message = "Nothing."; }
        return new() { strong, weak };
    }

    private static string RunsCell(SqliExecution e) =>
        e.Runs.ToString("N0", CultureInfo.InvariantCulture) + (e.Failed > 0 ? $" · {e.Failed:N0} failed" : "") + (e.Aborted > 0 ? $" · {e.Aborted:N0} cancelled" : "") + (e.MaxRows is { } m ? $" · up to {m:N0} rows" : "");

    /// <summary>The GRANT that would let this check run, for the login the investigation used.</summary>
    private static string Grant(Ctx x, string permission) =>
        x.Platform == SqlPlatform.AzureDb
            ? $"run in the database: GRANT VIEW DATABASE STATE TO [{(x.Login ?? "<login>").Replace("]", "]]")}];"
            : $"{permission}: run on the server as an administrator: GRANT {permission} TO [{(x.Login ?? "<login>").Replace("]", "]]")}];";

    // ------------------------------------------------------------------ incidents: everything needed to report an injection to the team
    /// <summary>Incidents built per finding (worst rows first); a finding with more keeps its other rows without one.</summary>
    internal const int MaxIncidents = 40;

    private const string SessionsSql = """
        SELECT s.session_id, s.login_name, s.host_name, c.client_net_address, s.program_name, DB_NAME(s.database_id), s.last_request_start_time, LEFT(t.text, 8000)
        FROM sys.dm_exec_sessions s
        JOIN sys.dm_exec_connections c ON c.session_id = s.session_id AND c.parent_connection_id IS NULL
        CROSS APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) t
        WHERE s.is_user_process = 1 AND s.session_id <> @@SPID
        """;

    private const string SensitiveColumnsSql = """
        SELECT SCHEMA_NAME(t.schema_id) + N'.' + t.name, c.name
        FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id
        WHERE t.is_ms_shipped = 0 AND (c.name LIKE N'%pass%' OR c.name LIKE N'%pwd%' OR c.name LIKE N'%hash%' OR c.name LIKE N'%salt%' OR c.name LIKE N'%secret%'
           OR c.name LIKE N'%token%' OR c.name LIKE N'%key%' OR c.name LIKE N'%mail%' OR c.name LIKE N'%phone%' OR c.name LIKE N'%mobile%' OR c.name LIKE N'%ssn%'
           OR c.name LIKE N'%social%' OR c.name LIKE N'%tax%' OR c.name LIKE N'%card%' OR c.name LIKE N'%cc%' OR c.name LIKE N'%cvv%' OR c.name LIKE N'%iban%'
           OR c.name LIKE N'%account%' OR c.name LIKE N'%routing%' OR c.name LIKE N'%birth%' OR c.name LIKE N'%dob%' OR c.name LIKE N'%address%'
           OR c.name LIKE N'%zip%' OR c.name LIKE N'%postal%' OR c.name LIKE N'%salary%')
        """;

    private static SqliIncident Build(Ctx x, SecRow r)
    {
        var m = r.Meta!; var text = r.Script!;
        var inc = new SqliIncident
        {
            Id = InjectionForensics.IdOf(text), Severity = r.Severity, Database = m.Database ?? x.Report.Database, Procedure = m.Procedure, Execution = m.Execution, Evidence = m.Source,
            Techniques = InjectionForensics.Techniques(r.Hits), StartsAt = InjectionForensics.StartOf(text, r.Hits), Tables = InjectionForensics.Tables(text),
        };
        (inc.AppPart, inc.Payload) = InjectionForensics.Split(text, inc.StartsAt);
        if (m.Procedure is null) inc.SearchHint = InjectionForensics.SearchHint(inc.AppPart);
        (inc.Kind, inc.Origin) = InjectionForensics.OriginOf(text, m.Procedure, inc.Database);
        if (m.Exact is not null) inc.Sources.Add(m.Exact);
        return inc;
    }

    /// <param name="senderCell">Index of the row cell that shows the likely sender, or -1.</param>
    private async Task EnrichAsync(Ctx x, List<SecRow> rows, CancellationToken ct, int senderCell = 4)
    {
        var todo = rows.Where(r => r.Meta is not null && r.Script is not null && Parse(r.Severity) >= Sev.High).Take(MaxIncidents).ToList();
        if (todo.Count == 0) return;
        foreach (var r in todo) r.Incident = Build(x, r);
        var incidents = todo.Select(r => r.Incident!).ToList();

        // tables of this database: size and sensitive columns, one catalog read for all incidents
        var names = incidents.SelectMany(i => i.Tables).Where(t => !t.System && t.Name.Count(c => c == '.') == 1).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count > 0)
        {
            try
            {
                var size = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                var sens = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                await Stream(x, "SELECT SCHEMA_NAME(t.schema_id) + N'.' + t.name, (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)) FROM sys.tables t",
                    r => { var n = r.GetString(0); if (names.Contains(n)) size[n] = L(V(r, 1)); }, ct, 500_000);
                await Stream(x, SensitiveColumnsSql, r =>
                {
                    var n = r.GetString(0); var c = r.GetString(1);
                    if (!names.Contains(n) || !InjectionForensics.IsSensitive(c)) return;
                    if (!sens.TryGetValue(n, out var l)) sens[n] = l = new();
                    if (l.Count < 12) l.Add(c);
                }, ct, 500_000);
                foreach (var t in incidents.SelectMany(i => i.Tables))
                {
                    if (size.TryGetValue(t.Name, out var n)) t.Rows = n;
                    if (sens.TryGetValue(t.Name, out var l)) t.Sensitive = l;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* the tables stay listed without sizes */ }
        }

        // the exact sender: a session still connected whose last batch is this statement
        try
        {
            var bySql = new Dictionary<string, SqliSource>(StringComparer.Ordinal);
            await Stream(x, SessionsSql, r =>
            {
                if (r.IsDBNull(7)) return;
                var key = NormaliseStatement(r.GetString(7));
                string S2(int i) => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture) ?? "";
                bySql.TryAdd(key, new SqliSource { Match = "exact", Session = S2(0), Login = S2(1), Host = S2(2), Address = S2(3), Program = S2(4), Seen = Dt(V(r, 6)) });
            }, ct, 20_000);
            foreach (var r in todo)
                if (r.Incident!.Sources.All(s => s.Match != "exact") && bySql.TryGetValue(NormaliseStatement(r.Script!), out var s)) r.Incident.Sources.Insert(0, s);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* needs VIEW SERVER STATE; the time match below still works */ }

        await TrafficSourcesAsync(x, incidents, ct);

        if (_geo is not null)
            foreach (var s in incidents.SelectMany(i => i.Sources).Where(s => s.Address.Length > 0 && s.Place is null))
            {
                try { var p = await _geo.ResolveAsync(s.Address, ct); if (!string.IsNullOrEmpty(p.Label) && p.Kind != ReportScheduler.Services.Monitoring.Traffic.PlaceKind.Unknown) s.Place = p.Label; }
                catch (Exception ex) when (ex is not OperationCanceledException) { break; }
            }

        foreach (var r in todo)
        {
            var i = r.Incident!;
            i.Result = InjectionForensics.ResultOf(i.Execution);
            i.Steps = InjectionForensics.Steps(i);
            i.ReportText = InjectionForensics.Report(i, x.Report.Server, x.Report.Database, x.Report.GeneratedUtc);
            if (senderCell >= 0 && senderCell < r.Cells.Length) r.Cells[senderCell] = SenderCell(i);
        }
    }

    private static string SenderCell(SqliIncident i)
    {
        var s = i.Sources.FirstOrDefault();
        if (s is null) return "not recorded";
        var who = $"{Dash(s.Host)} ({Dash(s.Address)}){(s.Place is null ? "" : ", " + s.Place)} · {Dash(s.Login)} · {Dash(s.Program)}";
        return s.Match == "exact" ? $"SENT BY session {s.Session}: {who}" : $"≈ {who}" + (i.Sources.Count > 1 ? $" (+{i.Sources.Count - 1} more connected then)" : "");
    }

    /// <summary>
    /// Clients that were talking to the database within minutes of the statement, from Monitoring › Database traffic. SQL Server does not record
    /// who sent an ad hoc statement; these are the candidates, busiest first. Their own logs (web / API) at that time name the real caller.
    /// </summary>
    private async Task TrafficSourcesAsync(Ctx x, List<SqliIncident> incidents, CancellationToken ct)
    {
        var need = incidents.Where(i => i.Sources.All(s => s.Match != "exact")).ToList();
        foreach (var i in incidents.Except(need)) i.SourceNote = "Sent by a session that is still connected (its last statement is this one).";
        if (need.Count == 0) return;
        if (_scopes is null) { foreach (var i in need) i.SourceNote = "Connection history (Database traffic) is not available here."; return; }
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var id = x.Target.Id;
            var since = await db.TrafficBuckets.AsNoTracking().Where(b => b.TargetId == id).MinAsync(b => (DateTime?)b.BucketUtc, ct);
            foreach (var i in need)
            {
                var times = new[] { i.Execution?.First, i.Execution?.Last }.Where(d => d is not null).Select(d => d!.Value.AddMinutes(-x.UtcOffsetMinutes)).Distinct().ToList();
                if (times.Count == 0) { i.SourceNote = "This source keeps no time for the statement, so the clients connected then cannot be looked up. Check the application servers' web / API logs for the injected text."; continue; }
                if (since is null) { i.SourceNote = "Monitoring › Database traffic has no history for this server yet, so the clients connected at that time are unknown. Search the application servers' web / API logs for the injected text at the time shown."; continue; }
                if (times.Max() < since) { i.SourceNote = $"Connection history for this server starts at {F(since.Value.AddMinutes(x.UtcOffsetMinutes))} (server time), after this statement ran."; continue; }
                DateTime a0 = times[0].AddMinutes(-10), b0 = times[0].AddMinutes(5), a1 = times[^1].AddMinutes(-10), b1 = times[^1].AddMinutes(5);
                var dbName = i.Database ?? x.Report.Database;
                var list = await db.TrafficBuckets.AsNoTracking()
                    .Where(b => b.TargetId == id && b.DatabaseName == dbName && ((b.BucketUtc >= a0 && b.BucketUtc <= b0) || (b.BucketUtc >= a1 && b.BucketUtc <= b1)))
                    .GroupBy(b => new { b.ClientAddr, b.HostName, b.ProgramName, b.LoginName })
                    .Select(g => new { g.Key.ClientAddr, g.Key.HostName, g.Key.ProgramName, g.Key.LoginName, Req = g.Sum(b => b.PacketsIn), Ses = g.Max(b => b.Sessions), Last = g.Max(b => b.BucketUtc) })
                    .OrderByDescending(g => g.Req).Take(6).ToListAsync(ct);
                foreach (var g in list)
                    i.Sources.Add(new SqliSource { Match = "time", Address = g.ClientAddr, Host = g.HostName, Program = g.ProgramName, Login = g.LoginName, Requests = g.Req, Sessions = g.Ses, Seen = g.Last.AddMinutes(x.UtcOffsetMinutes) });
                i.SourceNote = list.Count == 0
                    ? "No client of this database was recorded in those minutes (a connection shorter than the sampling interval can be missed)."
                    : $"Clients connected to {dbName} within minutes of the statement, busiest first. SQL Server does not record which of them sent it; the application server among them did so on behalf of a user, and its web / API logs at that time hold the attacker's address. VishAi's own connections are never in this list, and this statement is not one of VishAi's queries: those (its reads and its deep data scans) are recognised by their exact text and left out of this report.";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { foreach (var i in need) i.SourceNote ??= "Connection history could not be read: " + MonitorService.FriendlyError(ex); }
    }

    // ------------------------------------------------------------------ 3b. the last batch of every open connection: the one statement source that says who
    private async Task<List<SecFinding>> SessionSql(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("session-sql", "Statements", "Last statement sent by each connected session (who sent it, and from where)", "For every open connection SQL Server keeps the last batch it received. Unlike the plan cache, this says who sent it: login, machine, program and address. Sessions whose last batch matches an injection or abuse shape are listed.",
            "The address and program say which application server or tool sent the statement. KILL the session from the Instance page if it is hostile, block the address, and fix the code path that built the statement.", "Session", "Login", "From (client)", "Program", "Database", "Last request", "Flags");
        var read = await Stream(x, SessionsSql, r =>
        {
            var text = r.IsDBNull(7) ? "" : r.GetString(7);
            if (text.Length == 0 || IsOwn(x, text)) return;
            string Str(int i) => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture) ?? "";
            var login = Str(1); var host = Str(2); var addr = Str(3); var prog = Str(4);
            var hits = SuspicionRules.ScanStatement(text); hits.AddRange(SuspicionRules.ScanKeywords(string.Join("\n", text, login, host, addr), x.Keywords));
            if (hits.Count == 0) return;
            // this app's own monitoring reads catalog views that look like enumeration; only an injection shape or a search term from it is shown
            if (prog.StartsWith("VishAi", StringComparison.OrdinalIgnoreCase) && !hits.Any(h => h.Rule.StartsWith("sqli-", StringComparison.Ordinal) || h.Rule == "keyword")) return;
            var sev = SuspicionRules.Max(hits); if (sev < Sev.High) sev = Sev.Low;
            var at = Dt(V(r, 6));
            var row = Add(f, sev, new[] { Str(0), Dash(login), Dash(addr) + (host.Length > 0 ? " (" + host + ")" : ""), Dash(prog), Dash(Str(5)), F(at), string.Join(", ", hits.Select(h => h.Label).Distinct()) }, text, hits);
            if (row is not null && sev >= Sev.High)
                row.Meta = new StatementMeta("last batch of a connected session", Str(5), null, new SqliExecution { Runs = 1, Last = at },
                    new SqliSource { Match = "exact", Session = Str(0), Login = login, Host = host, Address = addr, Program = prog, Seen = at });
            if (sev >= Sev.High) Tl(x, at, sev, "Suspicious statement from a connected session", Cap(Regex.Replace(text, @"\s+", " "), 80), login, string.IsNullOrEmpty(addr) ? host : addr, prog, "Session's last batch");
        }, ct, 20_000);
        Order(f);
        await EnrichAsync(x, f.Rows, ct, senderCell: -1);
        f.Message = f.Count == 0 ? $"{read:N0} open session(s) read: no last batch matches an injection or abuse shape." : $"{read:N0} open session(s) read. This is the present moment: sessions that already disconnected are not shown.";
        if (f.Count == 0) f.Severity = "Info";
        return new() { f };
    }

    // ------------------------------------------------------------------ 3c. errors failed injection attempts leave in the exception ring buffer
    private async Task<List<SecFinding>> ProbeErrors(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("errors", "Statements", "Errors an injection attempt leaves behind", "Injection attempts leave errors behind: conversion failures that print data (error-based extraction, the most common technique against SQL Server), permission denials, a blocked xp_cmdshell, and inside dynamic SQL also unclosed quotes, ORDER BY column counting and UNION mismatches. SQL Server keeps its most recent exceptions in a ring buffer; those in the window are counted here.",
            "Dozens of unclosed-quote or ORDER BY errors mean someone is probing an input. Match the times with the web server's logs to find the page and the caller, and fix that query with parameters.", "Error", "Meaning", "Times in window", "First", "Last");
        if (x.Platform == SqlPlatform.AzureDb)
        {
            f.Checked = false; f.Message = "Azure SQL Database does not expose the exception ring buffer. Azure SQL Auditing, or an Extended Events session on error_reported, records failed statements.";
            return new() { f };
        }
        var sets = await Q(x, """
            DECLARE @now datetime2 = SYSDATETIME(), @ticks bigint = (SELECT ms_ticks FROM sys.dm_os_sys_info);
            WITH e AS (
                SELECT DISTINCT rb.[timestamp] AS ts, CAST(rb.record AS xml).value('(//Exception/Error)[1]', 'int') AS err
                FROM sys.dm_os_ring_buffers rb WHERE rb.ring_buffer_type = N'RING_BUFFER_EXCEPTION'),
            t AS (SELECT err, DATEADD(SECOND, -CONVERT(int, (@ticks - ts) / 1000), @now) AS at FROM e)
            SELECT err, SUM(CASE WHEN at >= @from AND at < @to THEN 1 ELSE 0 END) AS n,
                   MIN(CASE WHEN at >= @from AND at < @to THEN at END) AS first_at, MAX(CASE WHEN at >= @from AND at < @to THEN at END) AS last_at,
                   MIN(at) AS oldest, COUNT(*) AS kept
            FROM t GROUP BY err
            """, ct);
        DateTime? oldest = null; long kept = 0, other = 0;
        foreach (var r in sets[0].Rows)
        {
            var err = (int)L(r[0]); var n = (int)L(r[1]); kept += L(r[5]);
            if (Dt(r[4]) is { } o && (oldest is null || o < oldest)) oldest = o;
            if (n == 0) continue;
            if (!SuspicionRules.ProbeErrors.TryGetValue(err, out var meaning)) { other += n; continue; }
            var sev = SuspicionRules.ProbeSeverity(err, n);
            Add(f, sev, new[] { err.ToString(CultureInfo.InvariantCulture), meaning.Meaning, n.ToString("N0", CultureInfo.InvariantCulture), F(Dt(r[2])), F(Dt(r[3])) });
            if (sev >= Sev.High) Tl(x, Dt(r[3]), sev, $"{n} × error {err} ({meaning.Meaning.Split(':')[0]})", null, null, null, null, "Exception ring buffer");
        }
        Order(f);
        var cover = kept == 0 ? "The ring buffer is empty (it restarts with SQL Server)." :
            $"The ring buffer holds only the last {kept:N0} exceptions, server-wide, reaching back to {F(oldest)}" + (oldest > x.From ? " (later than the start of the window, so earlier errors are no longer there)" : "") + ". It records no login, address or database, and syntax errors in a batch the client sent are usually not kept (they fail before running); conversion and permission errors are.";
        f.Message = (f.Count == 0 ? "No injection-style errors in the window. " : "") + cover + (other > 0 ? $" {other:N0} other error(s) were not counted." : "");
        if (f.Count == 0) f.Severity = "Info";
        return new() { f };
    }

    // ------------------------------------------------------------------ 3d. permissions that turn an injection into a takeover
    private async Task<List<SecFinding>> Grants(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("grants", "Accounts", "Dangerous permissions (everyone, guest, impersonation, control)", "Rights that let any user, or an injected statement running as the application's login, do far more than read: grants to public or guest, IMPERSONATE, CONTROL, rights to change users and roles, grants WITH GRANT OPTION, and EXECUTE on xp_cmdshell-style procedures.",
            "Revoke what the application does not need (REVOKE ... FROM public), disable guest in user databases (REVOKE CONNECT FROM guest), and remove IMPERSONATE and CONTROL grants nobody can explain. Least privilege limits what an injection can reach.", "Scope", "Grantee", "Permission", "On", "Why it matters");
        var notes = new List<string>();

        var g = await Q(x, "SELECT CASE WHEN DB_ID() > 4 AND EXISTS (SELECT 1 FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'guest') AND permission_name = N'CONNECT' AND state IN ('G', 'W')) THEN 1 ELSE 0 END", ct);
        if (L(g[0].Rows[0][0]) == 1) Add(f, Sev.High, new[] { "database", "guest", "CONNECT", x.Report.Database, "The guest user is enabled: every login on the server can enter this database without a user of its own." });

        var dp = await Q(x, """
            SELECT pr.name, p.class, p.permission_name, p.state,
                   CASE p.class WHEN 0 THEN N'(whole database)' WHEN 1 THEN OBJECT_SCHEMA_NAME(p.major_id) + N'.' + OBJECT_NAME(p.major_id)
                                WHEN 3 THEN N'schema ' + SCHEMA_NAME(p.major_id) WHEN 4 THEN N'user ' + USER_NAME(p.major_id) END AS on_what
            FROM sys.database_permissions p JOIN sys.database_principals pr ON pr.principal_id = p.grantee_principal_id
            WHERE p.state IN ('G', 'W') AND p.class IN (0, 1, 3, 4) AND pr.name <> N'dbo'
              AND NOT (p.class = 1 AND OBJECTPROPERTY(p.major_id, 'IsMSShipped') = 1)
              AND NOT (p.class = 0 AND p.permission_name = N'CONNECT')
              AND ((pr.name IN (N'public', N'guest') AND p.permission_name NOT IN (N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', N'VIEW ANY COLUMN MASTER KEY DEFINITION', N'REFERENCES', N'VIEW DEFINITION'))
                   OR p.permission_name IN (N'IMPERSONATE', N'CONTROL', N'TAKE OWNERSHIP', N'ALTER ANY USER', N'ALTER ANY ROLE', N'ALTER ANY APPLICATION ROLE', N'ALTER ANY SCHEMA', N'AUTHENTICATE', N'ALTER ANY DATABASE DDL TRIGGER', N'ALTER ANY DATABASE AUDIT')
                   OR (p.class = 0 AND p.permission_name IN (N'ALTER', N'CREATE ASSEMBLY', N'BACKUP DATABASE', N'UNMASK'))
                   OR p.state = 'W')
            """, ct);
        foreach (var r in dp[0].Rows)
        {
            var who = S(r[0]); var cls = (int)L(r[1]); var perm = S(r[2]); var withGrant = S(r[3]) == "W"; var on = S(r[4]);
            var (sev, why) = DbGrant(who is "public" or "guest", cls, perm);
            if (withGrant) { sev = (Sev)Math.Max((int)sev, (int)Sev.Medium); why += " Granted WITH GRANT OPTION: the holder can hand it to others."; }
            Add(f, sev, new[] { cls == 0 ? "database" : cls == 1 ? "object" : cls == 3 ? "schema" : "user", who, perm + (withGrant ? " (with grant)" : ""), on, why }, null, SuspicionRules.ScanKeywords(who + " " + on, x.Keywords));
        }

        if (x.Platform != SqlPlatform.AzureDb)
        {
            try
            {
                var sp = await Q(x, """
                    SELECT pr.name, p.permission_name, p.state, CASE p.class WHEN 100 THEN N'(server)' WHEN 101 THEN N'login ' + SUSER_NAME(p.major_id) ELSE p.class_desc END,
                           CASE WHEN p.class = 101 AND IS_SRVROLEMEMBER(N'sysadmin', SUSER_NAME(p.major_id)) = 1 THEN 1 ELSE 0 END
                    FROM sys.server_permissions p JOIN sys.server_principals pr ON pr.principal_id = p.grantee_principal_id
                    WHERE p.state IN ('G', 'W') AND pr.name NOT LIKE N'##%' AND pr.name NOT LIKE N'NT SERVICE\%' AND pr.name NOT LIKE N'NT AUTHORITY\%' AND pr.name <> N'sa'
                      AND p.permission_name IN (N'CONTROL SERVER', N'IMPERSONATE ANY LOGIN', N'IMPERSONATE', N'ALTER ANY LOGIN', N'ALTER ANY SERVER ROLE', N'ALTER SETTINGS', N'ALTER ANY LINKED SERVER',
                                                N'ALTER ANY CREDENTIAL', N'EXTERNAL ACCESS ASSEMBLY', N'UNSAFE ASSEMBLY', N'CONTROL', N'ALTER TRACE', N'ALTER ANY DATABASE')
                    """, ct);
                foreach (var r in sp[0].Rows)
                {
                    var who = S(r[0]); var perm = S(r[1]); var on = S(r[3]); var toAdmin = L(r[4]) == 1;
                    var sev = who == "public" || perm is "CONTROL SERVER" or "IMPERSONATE ANY LOGIN" || toAdmin ? Sev.Critical : perm is "IMPERSONATE" or "CONTROL" or "ALTER ANY LOGIN" or "UNSAFE ASSEMBLY" ? Sev.High : Sev.Medium;
                    var why = perm switch
                    {
                        "CONTROL SERVER" => "Equivalent to sysadmin.",
                        "IMPERSONATE ANY LOGIN" => "Can act as any login, sysadmins included.",
                        "IMPERSONATE" or "CONTROL" => toAdmin ? "Can act as a sysadmin login: a direct path to full control." : "Can act as that login.",
                        "ALTER ANY LOGIN" => "Can reset passwords and create logins.",
                        _ => "A server-wide right an attacker uses to widen access."
                    };
                    Add(f, sev, new[] { "server", who, perm + (S(r[2]) == "W" ? " (with grant)" : ""), on, (who == "public" ? "Granted to EVERY login. " : "") + why }, null, SuspicionRules.ScanKeywords(who, x.Keywords));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("Server permissions not read: " + (MonitorService.IsPermissionError(ex) ? "needs VIEW ANY DEFINITION." : MonitorService.FriendlyError(ex))); }
            try
            {
                var xp = await Q(x, """
                    SELECT pr.name, o.name, p.state
                    FROM master.sys.database_permissions p
                    JOIN master.sys.all_objects o ON o.object_id = p.major_id
                    JOIN master.sys.database_principals pr ON pr.principal_id = p.grantee_principal_id
                    WHERE p.class = 1 AND p.state IN ('G', 'W') AND p.permission_name = N'EXECUTE'
                      AND o.name IN (N'xp_cmdshell', N'sp_OACreate', N'sp_OAMethod', N'xp_regwrite', N'xp_regdeletekey', N'xp_regdeletevalue', N'xp_servicecontrol', N'sp_addextendedproc',
                                     N'xp_dirtree', N'xp_fileexist', N'xp_subdirs', N'xp_regread', N'xp_availablemedia')
                    """, ct);
                foreach (var r in xp[0].Rows)
                {
                    var who = S(r[0]); var proc = S(r[1]); var everyone = who == "public";
                    var dangerous = proc is not ("xp_dirtree" or "xp_fileexist" or "xp_subdirs" or "xp_regread" or "xp_availablemedia");
                    if (!dangerous && !everyone) continue;
                    var sev = dangerous ? (everyone ? Sev.Critical : Sev.High) : Sev.Low;
                    Add(f, sev, new[] { "server (master)", who, "EXECUTE", proc, dangerous ? "Runs commands, writes the registry or creates COM objects for whoever holds it." : "Lets any login make the server open a network path or read the registry: used to capture the service account's hash (NTLM relay)." });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("EXECUTE grants in master not read: " + MonitorService.FriendlyError(ex)); }
        }
        Order(f);
        f.Message = (f.Count == 0 ? "No dangerous grants found. " : "") + string.Join(" ", notes);
        if (f.Message.Length == 0) f.Message = null;
        if (f.Count == 0) f.Severity = "Info";
        return new() { f };
    }

    /// <summary>How serious a database-level grant is, and why. Pure, so the table of cases is unit-tested.</summary>
    internal static (Sev, string) DbGrant(bool everyone, int cls, string perm)
    {
        var wide = cls is 0 or 3;
        if (everyone && wide)
            return perm == "SELECT" ? (Sev.High, "Every user of the database can read every table " + (cls == 0 ? "in it." : "in this schema."))
                 : perm is "EXECUTE" ? (Sev.High, "Every user can run every procedure " + (cls == 0 ? "in the database." : "in this schema."))
                 : (Sev.Critical, "Every user of the database holds " + perm + (cls == 0 ? " on the whole database." : " on this schema."));
        if (everyone)
            return perm is "SELECT" or "EXECUTE" ? (Sev.Low, "Every user of the database can " + (perm == "SELECT" ? "read" : "run") + " it.")
                 : perm is "INSERT" or "UPDATE" or "DELETE" ? (Sev.Medium, "Every user of the database can change its rows.")
                 : (Sev.High, "Every user of the database holds " + perm + " on it.");
        return perm switch
        {
            "IMPERSONATE" => (Sev.High, "Can act as that user, with all of its rights."),
            "CONTROL" when cls == 0 => (Sev.High, "Full control of the database, like db_owner."),
            "CONTROL" or "TAKE OWNERSHIP" => (Sev.Medium, "Full control of the object, including changing who may use it."),
            "ALTER ANY USER" or "ALTER ANY ROLE" or "ALTER ANY APPLICATION ROLE" or "AUTHENTICATE" => (Sev.Medium, "Can create users or change role membership: a way to grant itself more."),
            "ALTER ANY SCHEMA" or "ALTER" or "CREATE ASSEMBLY" or "ALTER ANY DATABASE DDL TRIGGER" => (Sev.Medium, "Can change the database's code and structure."),
            _ => (Sev.Low, "Worth confirming it is needed.")
        };
    }

    // ------------------------------------------------------------------ 3e. attack text stored in table data (sampled; counts only)
    private async Task<List<SecFinding>> StoredPayloads(Ctx x, CancellationToken ct)
    {
        var f = NewFinding("data", "Data", "Attack text stored in table data (sampled)", "Text columns are sampled for what attackers type into forms and APIs: SQL injection probes (' OR 1=1, UNION SELECT, WAITFOR DELAY), script injection (<script>, javascript:) and command or path injection (${jndi:, ../../, cmd.exe). A stored probe shows an input was attacked, even if the attack failed. Only counts are shown, never the values.",
            "Click a row for the query that reads those rows, and run it in SSMS. Find which page or API writes that column and check it validates and encodes input. Content tables (CMS pages, widgets, e-mail templates) may hold scripts on purpose.", "Table", "Column", "SQL injection probes", "Script / HTML", "Command / path", "Rows sampled");
        var hasExternal = await Q(x, "SELECT CASE WHEN COL_LENGTH('sys.tables', 'is_external') IS NULL THEN 0 ELSE 1 END", ct);
        var tables = new Dictionary<(string S, string T), (long Rows, List<string> Cols)>();
        await Stream(x, $"""
            SELECT SCHEMA_NAME(t.schema_id), t.name, c.name, ISNULL((SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)), 0)
            FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id
            WHERE t.is_ms_shipped = 0 AND c.is_computed = 0 AND c.system_type_id IN (167, 175, 231, 239) AND (c.max_length = -1 OR c.max_length >= 40)
              {(L(hasExternal[0].Rows[0][0]) == 1 ? "AND t.is_external = 0" : "")}
            ORDER BY t.object_id, c.column_id
            """, r =>
        {
            var key = (r.GetString(0), r.GetString(1));
            if (!tables.TryGetValue(key, out var v)) tables[key] = v = (L(r.GetValue(3)), new List<string>());
            if (v.Cols.Count < MaxPayloadColumns) v.Cols.Add(r.GetString(2));
        }, ct, 200_000);

        // biggest first: large tables are where user input piles up; the time budget decides how far the scan gets
        var order = tables.Where(t => t.Value.Rows > 0).OrderByDescending(t => t.Value.Rows).ThenBy(t => t.Key.S).ThenBy(t => t.Key.T).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew(); int scanned = 0, failed = 0; long rowsRead = 0;
        foreach (var ((schema, table), (rows, cols)) in order)
        {
            ct.ThrowIfCancellationRequested();
            if (sw.Elapsed > PayloadBudget || scanned >= MaxPayloadTables) break;
            try
            {
              // One statement per group of columns, each short enough that every statement source keeps its whole text (so it is never mistaken for injection).
              var first = true;
              foreach (var chunk in SuspicionRules.PayloadScanChunks(schema, table, cols, x.SampleRows))
              {
                var sql = SuspicionRules.PayloadScanSql(schema, table, chunk, x.SampleRows);
                await using var cmd = new SqlCommand(sql, x.Conn) { CommandTimeout = 60 };
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                if (!await rd.ReadAsync(ct)) break;
                var sampled = rd.GetInt64(0);
                if (first) { scanned++; rowsRead += sampled; first = false; }
                var kinds = SuspicionRules.DataPayloads.Length;
                for (var i = 0; i < chunk.Count; i++)
                {
                    var counts = Enumerable.Range(0, kinds).Select(k => rd.IsDBNull(1 + i * kinds + k) ? 0 : Convert.ToInt64(rd.GetValue(1 + i * kinds + k), CultureInfo.InvariantCulture)).ToArray();
                    if (counts.All(c => c == 0)) continue;
                    var hitKinds = SuspicionRules.DataPayloads.Where((p, k) => counts[k] > 0).ToList();
                    var sev = hitKinds.Select(p => p.Severity).Max();
                    var full = schema + "." + table;
                    Add(f, sev, new[] { full, chunk[i], counts[0].ToString("N0", CultureInfo.InvariantCulture), counts[1].ToString("N0", CultureInfo.InvariantCulture), counts[2].ToString("N0", CultureInfo.InvariantCulture), sampled.ToString("N0", CultureInfo.InvariantCulture) + (rows > sampled ? $" of {rows:N0}" : "") },
                        "-- Read the flagged rows yourself (the investigation never shows them):\n" + SuspicionRules.PayloadReviewSql(schema, table, chunk[i], hitKinds.Select(p => p.Kind)),
                        hitKinds.Select(p => new RuleHit("data-" + p.Kind, p.Label, p.Severity, "Rows in this column hold text that matches " + p.Label + ".", full + "." + chunk[i])));
                }
              }
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException) { failed++; }
        }
        Order(f);
        var withRows = order.Count;
        f.Message = $"Sampled up to {x.SampleRows:N0} rows of {scanned:N0} of {withRows:N0} table(s) with text columns ({rowsRead:N0} rows read in {sw.Elapsed.TotalSeconds:N0} s)"
            + (scanned < withRows ? $"; the rest were left out to keep the investigation quick ({PayloadBudget.TotalSeconds:N0} s budget, largest tables first)" : "")
            + (failed > 0 ? $"; {failed} table(s) could not be read" : "") + "." + (f.Count == 0 ? " No stored attack text found in the sample." : "");
        if (f.Count == 0) f.Severity = "Info";
        return new() { f };
    }
    private const int MaxPayloadColumns = 40, MaxPayloadTables = 500;
    private static readonly TimeSpan PayloadBudget = TimeSpan.FromSeconds(90);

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
        foreach (var f in r.Findings) Order(f);   // every finding worst first and cut to MaxRows, whichever check made it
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
        r.Limits.Add("This report reads what SQL Server already keeps: catalog dates and permissions, the default trace, Query Store, the whole plan cache (including plan stubs), the last batch of every open session, the exception ring buffer and the error log. It can show who and from where only where the server recorded it.");
        r.Limits.Add("The stored-data scan reads a sample of rows from the largest tables first and reports counts per column only; it never copies or shows a value.");
        r.Limits.Add("Data changes (rows deleted, inserted, updated) come from the transaction log and are produced by the 'Change & delete audit' tab; tick the box when running the investigation to start that audit too.");
        if (platform == SqlPlatform.AzureDb) r.Limits.Add("Azure SQL Database keeps no default trace or error log: turn on Azure SQL Auditing and give its location to the Change & delete audit to learn who ran which statement.");
        r.Limits.Add("Signatures are evidence, not proof. Each flag shows the words that matched so a DBA can judge it.");
    }
}
