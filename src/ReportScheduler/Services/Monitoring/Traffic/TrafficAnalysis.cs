using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Ai;
using ReportScheduler.Services.Monitoring.Audit;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>
/// Detailed analysis of one traffic finding: what moved (from the stored 5-minute traffic), which statements most likely returned it,
/// which tables they touch (row counts and sensitive column NAMES, never values), who is connected from the address right now,
/// what the login may read, and a verdict with next steps. Read-only; every part that cannot be read says why ("not checked"), never "clean".
/// SQL Server does not record which client ran a statement, so statements are matched by database and time unless a live session proves it.
/// </summary>
public sealed class TrafficAnalyzer
{
    /// <summary>The longest window analysed (5-minute rows of one address on one server).</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(7);
    public const int MaxStatements = 25;
    private const int Timeout = 20;

    private readonly AppDbContext _db;
    private readonly MonitorTargets _targets;

    public TrafficAnalyzer(AppDbContext db, MonitorTargets targets) { _db = db; _targets = targets; }

    /// <summary>Checks the request: a real address, a known server, a database name that fits, and a window of at most a week (the newest week is kept).</summary>
    public static string? Validate(TrafficAnalysisRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Addr) || r.Addr.Length > 64 || !IpMath.TryParse(r.Addr.Trim(), out _)) return "Give the client address of the finding.";
        if (r.Database is { Length: > 128 } || r.Login is { Length: > 128 }) return "A database or login name has at most 128 characters.";
        if (r.ToUtc <= r.FromUtc) return "The period is empty.";
        return null;
    }

    public static (DateTime From, DateTime To) Window(DateTime fromUtc, DateTime toUtc, DateTime nowUtc)
    {
        var to = toUtc > nowUtc ? nowUtc : toUtc;
        var from = fromUtc < to - MaxWindow ? to - MaxWindow : fromUtc;
        // a little either side: a transfer that started just before the first 5-minute bucket still shows
        return (from.AddMinutes(-10), to.AddMinutes(5) > nowUtc ? nowUtc : to.AddMinutes(5));
    }

    public async Task<TrafficAnalysisDto> AnalyseAsync(TrafficAnalysisRequest req, CancellationToken ct)
    {
        var addr = req.Addr.Trim();
        var (from, to) = Window(req.FromUtc, req.ToUtc, DateTime.UtcNow);
        var a = new TrafficAnalysisDto { Addr = addr, TargetId = req.TargetId, Database = Empty(req.Database), Login = Empty(req.Login), FromUtc = from, ToUtc = to, GeneratedUtc = DateTime.UtcNow };

        // 1. What moved: the stored traffic of this address on this server (all its databases, so a second database is not missed)
        var rows = await _db.TrafficBuckets.AsNoTracking()
            .Where(b => b.TargetId == req.TargetId && b.ClientAddr == addr && b.BucketUtc >= from && b.BucketUtc < to)
            .Select(b => new TrafficAnalysisRow(b.BucketUtc, b.DatabaseName, b.LoginName, b.ProgramName, b.HostName, b.PacketsIn, b.PacketsOut, b.BytesIn, b.BytesOut, b.CpuMs, b.LogicalReads, b.Writes, b.Connects))
            .ToListAsync(ct);
        Summarize(a, rows);
        var serverOut = await _db.TrafficBuckets.AsNoTracking().Where(b => b.TargetId == req.TargetId && b.BucketUtc >= from && b.BucketUtc < to).SumAsync(b => (long?)b.BytesOut, ct) ?? 0;
        a.ShareOfServerPct = serverOut > 0 ? Math.Round(a.BytesOut * 100.0 / serverOut, 1) : null;
        var firstEver = await _db.TrafficBuckets.AsNoTracking().Where(b => b.TargetId == req.TargetId && b.ClientAddr == addr).MinAsync(b => (DateTime?)b.BucketUtc, ct);
        a.FirstEverUtc = firstEver;
        a.OtherServers = await _db.TrafficBuckets.AsNoTracking().Where(b => b.ClientAddr == addr && b.TargetId != req.TargetId && b.BucketUtc >= from && b.BucketUtc < to)
            .Select(b => b.TargetId).Distinct().Take(20).ToListAsync(ct);

        // 2-5. The server itself (read-only, each part on its own)
        var t = await _targets.GetAsync(req.TargetId, ct);
        if (t is null) { a.NotChecked.Add("Server: it is no longer registered, so its statements and sessions could not be read."); return Finish(a); }
        a.Server = t.Name;
        var db = a.Database ?? a.ByDatabase.FirstOrDefault()?.Name;
        a.AnalysedDatabase = db;
        SqlConnection? conn = null;
        try { conn = await _targets.OpenAsync(t, db, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { a.NotChecked.Add($"Server: {MonitorService.FriendlyError(ex)}"); return Finish(a); }
        await using (conn)
        {
            await Part(a, "Live sessions", () => LiveSessionsAsync(conn, a, addr, ct));
            if (db is null) a.NotChecked.Add("Statements: no database is known for this traffic.");
            else
            {
                await Part(a, "Query Store", () => QueryStoreAsync(conn, a, from, to, ct));
                await Part(a, "Plan cache", () => PlanCacheAsync(conn, a, from, ct));
                Attribute(a);
                await Part(a, "Tables", () => TablesAsync(conn, a, ct));
            }
            var login = a.Login ?? a.ByLogin.FirstOrDefault()?.Name;
            if (login is not null) await Part(a, "Login permissions", () => LoginReachAsync(conn, a, login, db, ct));
        }
        return Finish(a);
    }

    private static TrafficAnalysisDto Finish(TrafficAnalysisDto a)
    {
        (a.Level, a.Verdict, a.Reasons) = Judge(a);
        a.Steps = StepsFor(a);
        return a;
    }

    private static async Task Part(TrafficAnalysisDto a, string name, Func<Task> run)
    {
        try { await run(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { a.NotChecked.Add($"{name}: {MonitorService.FriendlyError(ex)}"); }
    }

    // ------------------------------------------------------------------ pure parts (unit-tested)

    /// <summary>Totals, the timeline, the peak and the split by database / login / program / host.</summary>
    public static void Summarize(TrafficAnalysisDto a, IReadOnlyList<TrafficAnalysisRow> rows)
    {
        a.BytesOut = rows.Sum(r => r.BytesOut); a.BytesIn = rows.Sum(r => r.BytesIn);
        a.Requests = rows.Sum(r => r.PacketsIn); a.Responses = rows.Sum(r => r.PacketsOut);
        a.LogicalReads = rows.Sum(r => r.LogicalReads); a.CpuMs = rows.Sum(r => r.CpuMs); a.Writes = rows.Sum(r => r.Writes); a.Connects = rows.Sum(r => r.Connects);
        a.Timeline = rows.GroupBy(r => r.BucketUtc).OrderBy(g => g.Key)
            .Select(g => new TrafficAnalysisPoint(DateTime.SpecifyKind(g.Key, DateTimeKind.Utc), g.Sum(r => r.BytesOut), g.Sum(r => r.BytesIn), g.Sum(r => r.PacketsIn), g.Sum(r => r.LogicalReads))).ToList();
        if (a.Timeline.Count > 0)
        {
            var peak = a.Timeline.MaxBy(p => p.BytesOut)!;
            a.PeakUtc = peak.Utc; a.PeakBytesOut = peak.BytesOut;
            a.ActiveFromUtc = a.Timeline[0].Utc; a.ActiveToUtc = a.Timeline[^1].Utc.AddMinutes(5);
            a.ActiveBuckets = a.Timeline.Count(p => p.Requests > 0 || p.BytesOut > 0);
        }
        List<TrafficAnalysisShare> By(Func<TrafficAnalysisRow, string> key) => rows.GroupBy(r => key(r) ?? "").Where(g => g.Key.Length > 0)
            .Select(g => new TrafficAnalysisShare(g.Key, g.Sum(r => r.BytesOut), g.Sum(r => r.PacketsIn), g.Sum(r => r.LogicalReads)))
            .OrderByDescending(s => s.BytesOut).ThenByDescending(s => s.Requests).Take(15).ToList();
        a.ByDatabase = By(r => r.Database); a.ByLogin = By(r => r.Login); a.ByProgram = By(r => r.Program); a.ByHost = By(r => r.Host);
        // Hour of day the traffic ran (UTC): a sync job runs at the same hours every day, a person or an intruder does not
        a.Hours = rows.Where(r => r.BytesOut > 0).GroupBy(r => r.BucketUtc.Hour).OrderBy(g => g.Key).Select(g => new TrafficAnalysisHour(g.Key, g.Sum(r => r.BytesOut))).ToList();
        a.Days = rows.Select(r => r.BucketUtc.Date).Distinct().Count();
    }

    /// <summary>
    /// A statement is "exact" when a session from the address is running it or ran it last; otherwise "likely" when it ran in the
    /// database during the window (the server keeps no sender for a statement). The top ones by rows returned are kept.
    /// </summary>
    public static void Attribute(TrafficAnalysisDto a)
    {
        var mine = a.Sessions.Select(s => Norm(s.Statement)).Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);
        foreach (var s in a.Statements) s.Match = mine.Contains(Norm(s.Text)) ? "exact" : "likely";
        a.Statements = a.Statements
            .GroupBy(s => Norm(s.Text)).Select(g => g.OrderByDescending(x => x.Match == "exact").ThenByDescending(x => x.Rows ?? 0).First())
            .OrderByDescending(s => s.Match == "exact").ThenByDescending(s => s.Rows ?? 0).ThenByDescending(s => s.Reads ?? 0).Take(MaxStatements).ToList();
        foreach (var s in a.Statements)
            s.Tables = InjectionForensics.Tables(s.RawForParse ?? s.Text).Where(x => !x.System).Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
        foreach (var s in a.Statements) s.RawForParse = null;     // never leaves the server
    }

    /// <summary>
    /// Drops the parameter list SQL Server puts before a prepared or auto-parameterized statement ("(@1 tinyint)SELECT ..."): it is not part
    /// of what ran, it does not parse, and the same statement sent by a session would otherwise not match its plan-cache entry.
    /// </summary>
    public static string StripParameters(string? text)
    {
        var t = (text ?? "").TrimStart();
        if (!t.StartsWith("(@", StringComparison.Ordinal)) return text ?? "";
        var depth = 0; var quote = false;
        for (var i = 0; i < t.Length; i++)
        {
            var c = t[i];
            if (c == '\'' ) quote = !quote;
            else if (!quote && c == '(') depth++;
            else if (!quote && c == ')' && --depth == 0) return t[(i + 1)..].TrimStart();
        }
        return text ?? "";
    }

    private static string Norm(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    /// <summary>clear | review | suspicious, with the reasons a person can check.</summary>
    public static (string Level, string Verdict, List<string> Reasons) Judge(TrafficAnalysisDto a)
    {
        var bad = new List<string>(); var ok = new List<string>();
        var programs = a.ByProgram.Select(p => p.Name).ToList();
        var tool = programs.FirstOrDefault(SuspicionRules.IsInteractiveTool);
        if (tool is not null) bad.Add($"A hands-on tool ({tool}) moved data: a person, not an application, was reading.");
        else if (programs.Count > 0) ok.Add($"An application program ({programs[0]}) did the transfer.");
        if (a.FirstEverUtc is { } fe && fe >= a.FromUtc) bad.Add($"This address was never seen on this server before {fe:yyyy-MM-dd HH:mm} UTC.");
        else if (a.FirstEverUtc is { } old) ok.Add($"This address has used the server since {old:yyyy-MM-dd} (UTC).");
        var sensitive = a.Tables.Where(t => t.Sensitive.Count > 0).Select(t => t.Name).ToList();
        if (sensitive.Count > 0 && a.Statements.Any(s => s.Tables.Any(t => sensitive.Contains(t, StringComparer.OrdinalIgnoreCase))))
            bad.Add($"Statements in the window read tables with sensitive columns ({string.Join(", ", sensitive.Take(5))}).");
        if (a.LoginReach.Any(r => r is "sysadmin" or "db_owner" or "securityadmin" or "CONTROL SERVER")) bad.Add($"The login has wide rights ({string.Join(", ", a.LoginReach.Take(4))}): it can read every table.");
        if (a.Days >= 2 && a.Hours.Count is > 0 and <= 6) ok.Add($"The transfers repeat at the same hours on {a.Days} days, like a scheduled job.");
        if (a.Hours.Count >= 18) bad.Add("Data left at nearly every hour of the day, not only in a job's window.");
        if (a.ShareOfServerPct is >= 50) bad.Add($"This one address received {a.ShareOfServerPct:0.#}% of everything the server sent in the period.");
        if (a.Statements.Any(s => s.Match == "exact")) ok.Add("A live session from the address shows exactly which statement it runs (marked \"exact\").");

        var level = bad.Count >= 2 ? "suspicious" : bad.Count == 1 ? "review" : "clear";
        var verdict = level switch
        {
            "suspicious" => "Treat this as a possible data theft until the owner of the address confirms it.",
            "review" => "Probably an application transfer, but one thing does not fit: confirm it with the owner.",
            _ => a.BytesOut == 0 ? "No data left the server for this address in the period." : "Looks like a regular application transfer. Confirm once that it is expected, then name the network under Places & networks.",
        };
        return (level, verdict, bad.Concat(ok.Select(x => "✓ " + x)).ToList());
    }

    public static List<string> StepsFor(TrafficAnalysisDto a)
    {
        var steps = new List<string>();
        var login = a.Login ?? a.ByLogin.FirstOrDefault()?.Name;
        steps.Add($"Ask who owns {a.Addr}{(a.ByHost.FirstOrDefault()?.Name is { } h ? $" (host name {h})" : "")} and whether a transfer of {Bytes(a.BytesOut)} {(a.ActiveFromUtc is { } f ? $"between {f:yyyy-MM-dd HH:mm} and {a.ActiveToUtc:yyyy-MM-dd HH:mm} UTC" : "in this period")} was planned.");
        if (a.Statements.Count > 0) steps.Add("Check the statements below with the application team: the tables they read are the data that most likely left. \"likely\" means same database and time; the server does not record the sender of a statement.");
        if (a.Level != "clear")
        {
            steps.Add($"If nobody owns it: press Block for {a.Addr}, then disable the login{(login is not null ? $" [{login}]" : "")} or change its password and update the applications that use it.");
            steps.Add("Close the route: allow the database port only from known networks (firewall / network security group), never from the whole internet.");
            if (a.Tables.Any(t => t.Sensitive.Count > 0)) steps.Add("If personal or payment data was in those tables, follow your data-breach procedure (notify your security officer; legal deadlines may apply).");
        }
        if (login is not null) steps.Add("To see every statement this login runs from now on, run the capture script below on the server (Query console, Allow changes) and read it back after the next transfer.");
        steps.Add("Keep this report: download it as text and attach it to the ticket.");
        return steps;
    }

    /// <summary>An Extended Events session that records what the login runs (statement, rows, client host and address), for the DBA to start by hand.</summary>
    public static string CaptureScript(string login) =>
        $"""
        -- Captures every completed batch and RPC of login {login} with rows and client details. Review, then run on the server.
        CREATE EVENT SESSION [VishAi_Capture_{Safe(login)}] ON SERVER
        ADD EVENT sqlserver.sql_batch_completed (ACTION (sqlserver.client_hostname, sqlserver.client_app_name, sqlserver.database_name, sqlserver.username)
            WHERE sqlserver.username = N'{login.Replace("'", "''")}'),
        ADD EVENT sqlserver.rpc_completed (ACTION (sqlserver.client_hostname, sqlserver.client_app_name, sqlserver.database_name, sqlserver.username)
            WHERE sqlserver.username = N'{login.Replace("'", "''")}')
        ADD TARGET package0.event_file (SET filename = N'VishAi_Capture_{Safe(login)}', max_file_size = 100, max_rollover_files = 5)
        WITH (MAX_DISPATCH_LATENCY = 30 SECONDS, STARTUP_STATE = OFF);
        ALTER EVENT SESSION [VishAi_Capture_{Safe(login)}] ON SERVER STATE = START;
        -- Stop and remove it afterwards:
        -- ALTER EVENT SESSION [VishAi_Capture_{Safe(login)}] ON SERVER STATE = STOP; DROP EVENT SESSION [VishAi_Capture_{Safe(login)}] ON SERVER;
        """;

    private static string Safe(string s) => new(s.Where(c => char.IsLetterOrDigit(c) || c == '_').Take(60).ToArray());

    public static string Bytes(long v) => v >= 1L << 30 ? (v / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB"
        : v >= 1L << 20 ? (v / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MB" : (v / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";

    /// <summary>The plain-text report (for the ticket). Statement text is already redacted; values never appear.</summary>
    public static string Report(TrafficAnalysisDto a)
    {
        var sb = new StringBuilder();
        static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
        sb.AppendLine($"VishAi traffic threat analysis — {a.Addr} → {a.Server ?? "server #" + a.TargetId}{(a.AnalysedDatabase is { } d ? " / " + d : "")}");
        sb.AppendLine($"Generated {a.GeneratedUtc:yyyy-MM-dd HH:mm} UTC · period {a.FromUtc:yyyy-MM-dd HH:mm} – {a.ToUtc:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine().AppendLine($"VERDICT: {a.Level.ToUpperInvariant()} — {a.Verdict}");
        foreach (var r in a.Reasons) sb.AppendLine("  - " + r);
        sb.AppendLine().AppendLine("WHAT MOVED");
        sb.AppendLine($"  Sent to the address: up to {Bytes(a.BytesOut)} ({N(a.Responses)} response packets; packets × packet size, an upper bound)");
        sb.AppendLine($"  Received from it: up to {Bytes(a.BytesIn)} ({N(a.Requests)} requests) · logical reads {N(a.LogicalReads)} · CPU {N(a.CpuMs)} ms · connections {N(a.Connects)}");
        if (a.PeakUtc is { } p) sb.AppendLine($"  Peak 5 minutes: {Bytes(a.PeakBytesOut)} at {p:yyyy-MM-dd HH:mm} UTC");
        if (a.ShareOfServerPct is { } s) sb.AppendLine($"  Share of everything the server sent: {s:0.#}%");
        void List(string title, List<TrafficAnalysisShare> xs) { if (xs.Count > 0) sb.AppendLine($"  {title}: " + string.Join("; ", xs.Take(6).Select(x => $"{x.Name} {Bytes(x.BytesOut)}"))); }
        List("Databases", a.ByDatabase); List("Logins", a.ByLogin); List("Programs", a.ByProgram); List("Host names", a.ByHost);
        sb.AppendLine().AppendLine("WHICH DATA (statements that most likely returned it)");
        if (a.Statements.Count == 0) sb.AppendLine("  None found.");
        foreach (var st in a.Statements)
            sb.AppendLine($"  [{st.Match}] {st.Source}: {(st.Rows is { } r ? N(r) + " rows" : "rows not recorded")}, {(st.Executions is { } e ? N(e) + " runs" : "")}, tables {(st.Tables.Count > 0 ? string.Join(", ", st.Tables) : "-")}{Environment.NewLine}      {st.Text.Replace(Environment.NewLine, " ")}");
        if (a.Tables.Count > 0)
        {
            sb.AppendLine().AppendLine("TABLES");
            foreach (var t in a.Tables) sb.AppendLine($"  {t.Name}: {(t.Rows is { } r ? N(r) + " rows" : "rows unknown")}{(t.Sensitive.Count > 0 ? " · sensitive columns: " + string.Join(", ", t.Sensitive) : "")}");
        }
        if (a.Sessions.Count > 0)
        {
            sb.AppendLine().AppendLine("CONNECTED NOW");
            foreach (var x in a.Sessions) sb.AppendLine($"  session {x.SessionId} {x.Login} · {x.Program} · {x.Host} · {x.Database} · since {x.ConnectUtc:yyyy-MM-dd HH:mm} UTC · rows of last request {x.RowCount}");
        }
        if (a.LoginReach.Count > 0) sb.AppendLine().AppendLine("LOGIN RIGHTS: " + string.Join(", ", a.LoginReach));
        if (a.NotChecked.Count > 0) { sb.AppendLine().AppendLine("NOT CHECKED"); foreach (var n in a.NotChecked) sb.AppendLine("  - " + n); }
        sb.AppendLine().AppendLine("NEXT STEPS");
        var i = 1; foreach (var st in a.Steps) sb.AppendLine($"  {i++}. {st}");
        sb.AppendLine().AppendLine("Note: the database only sees the connecting machine, never the end user behind an application. Values of rows are never read or shown.");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ reads from the server

    private static SqlCommand Cmd(SqlConnection c, string sql) => new(sql, c) { CommandTimeout = Timeout };

    internal static async Task LiveSessionsAsync(SqlConnection c, TrafficAnalysisDto a, string addr, CancellationToken ct)
    {
        await using var cmd = Cmd(c, """
            SELECT TOP (20) s.session_id, s.login_name, ISNULL(s.program_name, N''), ISNULL(s.host_name, N''), ISNULL(DB_NAME(s.database_id), N''),
                   c.connect_time, s.last_request_end_time, s.row_count, s.reads, s.logical_reads, c.num_writes,
                   CAST(LEFT(t.text, 8000) AS nvarchar(max))
            FROM sys.dm_exec_connections c
            JOIN sys.dm_exec_sessions s ON s.session_id = c.session_id
            OUTER APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) t
            WHERE c.client_net_address = @addr AND ISNULL(s.program_name, N'') NOT LIKE N'VishAi%'
            ORDER BY s.logical_reads DESC;
            """);
        cmd.Parameters.AddWithValue("@addr", addr);
        var offset = await OffsetAsync(c, ct);   // connect_time and last_request_end_time are server local time
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var raw = r.IsDBNull(11) ? "" : r.GetString(11);
            a.Sessions.Add(new TrafficAnalysisSession
            {
                SessionId = r.GetInt16(0), Login = r.GetString(1), Program = r.GetString(2), Host = r.GetString(3), Database = r.GetString(4),
                ConnectUtc = DateTime.SpecifyKind(r.GetDateTime(5) - offset, DateTimeKind.Utc), LastRequestUtc = r.IsDBNull(6) ? null : DateTime.SpecifyKind(r.GetDateTime(6) - offset, DateTimeKind.Utc),
                RowCount = r.IsDBNull(7) ? 0 : r.GetInt64(7), LogicalReads = r.IsDBNull(9) ? 0 : r.GetInt64(9), NetWrites = r.IsDBNull(10) ? 0 : r.GetInt32(10),
                Statement = LiteralRedactor.Redact(StripParameters(raw), 2000),
            });
        }
    }

    internal static async Task QueryStoreAsync(SqlConnection c, TrafficAnalysisDto a, DateTime from, DateTime to, CancellationToken ct)
    {
        await using (var on = Cmd(c, "SELECT actual_state_desc FROM sys.database_query_store_options"))
            if (await on.ExecuteScalarAsync(ct) is not string state || state == "OFF") { a.NotChecked.Add("Query Store: it is off in this database, so statements come from the plan cache only."); return; }
        await using var cmd = Cmd(c, """
            SELECT TOP (40) CAST(LEFT(qt.query_sql_text, 8000) AS nvarchar(max)), SUM(rs.count_executions),
                   CAST(SUM(rs.avg_rowcount * rs.count_executions) AS bigint), CAST(SUM(rs.avg_logical_io_reads * rs.count_executions) AS bigint),
                   MIN(rs.first_execution_time), MAX(rs.last_execution_time), OBJECT_NAME(q.object_id)
            FROM sys.query_store_runtime_stats rs
            JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = rs.runtime_stats_interval_id
            JOIN sys.query_store_plan p ON p.plan_id = rs.plan_id
            JOIN sys.query_store_query q ON q.query_id = p.query_id
            JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
            WHERE i.end_time > @from AND i.start_time < @to AND qt.query_sql_text NOT LIKE N'%sys.%' AND qt.query_sql_text NOT LIKE N'%VishAi%'
            GROUP BY qt.query_sql_text, q.object_id
            ORDER BY SUM(rs.avg_rowcount * rs.count_executions) DESC;
            """);
        cmd.Parameters.AddWithValue("@from", new DateTimeOffset(from, TimeSpan.Zero));
        cmd.Parameters.AddWithValue("@to", new DateTimeOffset(to, TimeSpan.Zero));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) a.Statements.Add(Statement("Query Store", r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3),
            r.GetDateTimeOffset(4).UtcDateTime, r.GetDateTimeOffset(5).UtcDateTime, r.IsDBNull(6) ? null : r.GetString(6)));
    }

    internal static async Task PlanCacheAsync(SqlConnection c, TrafficAnalysisDto a, DateTime from, CancellationToken ct)
    {
        // last_execution_time is server local time; GETUTCDATE() - GETDATE() turns the UTC window into it
        await using var cmd = Cmd(c, """
            -- ad hoc and prepared statements carry no database id in their text: the plan attribute "dbid" says where they ran.
            -- Only recently used entries are looked at, so a large cache is not walked plan by plan.
            ;WITH recent AS (SELECT TOP (2000) * FROM sys.dm_exec_query_stats WHERE last_execution_time >= DATEADD(MINUTE, DATEDIFF(MINUTE, GETUTCDATE(), GETDATE()), @from) ORDER BY total_rows DESC)
            SELECT TOP (40) ISNULL(CAST(SUBSTRING(t.text, qs.statement_start_offset / 2 + 1, (CASE WHEN qs.statement_end_offset = -1 THEN DATALENGTH(t.text) ELSE qs.statement_end_offset END - qs.statement_start_offset) / 2 + 1) AS nvarchar(max)), N''),
                   qs.execution_count, qs.total_rows, qs.total_logical_reads, qs.creation_time, qs.last_execution_time, OBJECT_NAME(t.objectid, t.dbid)
            FROM recent qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) t
            CROSS APPLY (SELECT CONVERT(int, pa.value) AS dbid FROM sys.dm_exec_plan_attributes(qs.plan_handle) pa WHERE pa.attribute = N'dbid') pa
            WHERE ISNULL(t.dbid, pa.dbid) = DB_ID() AND t.text NOT LIKE N'%sys.%' AND t.text NOT LIKE N'%VishAi%'
            ORDER BY qs.total_rows DESC;
            """);
        cmd.Parameters.AddWithValue("@from", from);
        var offset = await OffsetAsync(c, ct);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) a.Statements.Add(Statement("Plan cache", r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
            r.GetDateTime(4) - offset, r.GetDateTime(5) - offset, r.IsDBNull(6) ? null : r.GetString(6)));
    }

    private static async Task<TimeSpan> OffsetAsync(SqlConnection c, CancellationToken ct)
    {
        await using var cmd = Cmd(c, "SELECT DATEDIFF(MINUTE, GETUTCDATE(), GETDATE())");
        return TimeSpan.FromMinutes(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));
    }

    private static TrafficAnalysisStatement Statement(string source, string raw, long runs, long? rows, long? reads, DateTime first, DateTime last, string? proc) => new()
    {
        Source = source, Text = LiteralRedactor.Redact(StripParameters(raw), 2000), RawForParse = StripParameters(raw), Executions = runs, Rows = rows, Reads = reads,
        FirstUtc = DateTime.SpecifyKind(first, DateTimeKind.Utc), LastUtc = DateTime.SpecifyKind(last, DateTimeKind.Utc), Procedure = proc,
    };

    /// <summary>Row counts and sensitive column NAMES of the tables the statements touch (values are never read).</summary>
    internal static async Task TablesAsync(SqlConnection c, TrafficAnalysisDto a, CancellationToken ct)
    {
        var names = a.Statements.SelectMany(s => s.Tables).Where(n => n.Count(ch => ch == '.') == 1).Distinct(StringComparer.OrdinalIgnoreCase).Take(60).ToList();
        if (names.Count == 0) return;
        await using var cmd = Cmd(c, """
            SELECT SCHEMA_NAME(t.schema_id) + N'.' + t.name, (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)), c.name
            FROM sys.tables t LEFT JOIN sys.columns c ON c.object_id = t.object_id
            WHERE t.object_id IN (SELECT OBJECT_ID(value) FROM STRING_SPLIT(@names, N'|'));
            """);
        cmd.Parameters.AddWithValue("@names", string.Join('|', names.Select(n => string.Join('.', n.Split('.').Select(p => "[" + p.Replace("]", "]]") + "]")))));
        var map = new Dictionary<string, TrafficAnalysisTable>(StringComparer.OrdinalIgnoreCase);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var name = r.GetString(0);
            if (!map.TryGetValue(name, out var t)) map[name] = t = new TrafficAnalysisTable { Name = name, Rows = r.IsDBNull(1) ? null : r.GetInt64(1) };
            if (!r.IsDBNull(2) && InjectionForensics.IsSensitive(r.GetString(2)) && t.Sensitive.Count < 15) t.Sensitive.Add(r.GetString(2));
        }
        a.Tables = map.Values.OrderByDescending(t => t.Sensitive.Count).ThenByDescending(t => t.Rows ?? 0).ToList();
    }

    /// <summary>Server roles and database roles of the login: how much it could read.</summary>
    internal static async Task LoginReachAsync(SqlConnection c, TrafficAnalysisDto a, string login, string? db, CancellationToken ct)
    {
        await using var cmd = Cmd(c, """
            SELECT CAST(r.name AS nvarchar(256)) COLLATE DATABASE_DEFAULT FROM sys.server_principals p
            JOIN sys.server_role_members m ON m.member_principal_id = p.principal_id JOIN sys.server_principals r ON r.principal_id = m.role_principal_id
            WHERE p.name = @login
            UNION ALL
            SELECT CAST(pe.permission_name AS nvarchar(256)) COLLATE DATABASE_DEFAULT FROM sys.server_principals p JOIN sys.server_permissions pe ON pe.grantee_principal_id = p.principal_id
            WHERE p.name = @login AND pe.state IN ('G', 'W') AND pe.permission_name IN (N'CONTROL SERVER', N'VIEW ANY DATABASE')
            UNION ALL
            SELECT CAST(r.name AS nvarchar(256)) COLLATE DATABASE_DEFAULT FROM sys.database_principals u
            JOIN sys.database_role_members m ON m.member_principal_id = u.principal_id JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
            WHERE u.sid = SUSER_SID(@login);
            """);
        cmd.Parameters.AddWithValue("@login", login);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) if (!a.LoginReach.Contains(r.GetString(0))) a.LoginReach.Add(r.GetString(0));
        a.LoginChecked = login;
        a.CaptureScript = CaptureScript(login);
    }

    private static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed record TrafficAnalysisRequest(int TargetId, string Addr, string? Database, string? Login, DateTime FromUtc, DateTime ToUtc);
public sealed record TrafficAnalysisRow(DateTime BucketUtc, string Database, string Login, string Program, string Host, long PacketsIn, long PacketsOut, long BytesIn, long BytesOut, long CpuMs, long LogicalReads, long Writes, int Connects);
public sealed record TrafficAnalysisPoint(DateTime Utc, long BytesOut, long BytesIn, long Requests, long LogicalReads);
public sealed record TrafficAnalysisShare(string Name, long BytesOut, long Requests, long LogicalReads);
public sealed record TrafficAnalysisHour(int Hour, long BytesOut);

public sealed class TrafficAnalysisSession
{
    public int SessionId { get; set; }
    public string Login { get; set; } = "";
    public string Program { get; set; } = "";
    public string Host { get; set; } = "";
    public string Database { get; set; } = "";
    public DateTime ConnectUtc { get; set; }
    public DateTime? LastRequestUtc { get; set; }
    public long RowCount { get; set; }
    public long LogicalReads { get; set; }
    public int NetWrites { get; set; }
    public string Statement { get; set; } = "";
}

public sealed class TrafficAnalysisStatement
{
    public string Source { get; set; } = "";
    /// <summary>exact (a live session from the address runs it) | likely (same database and time)</summary>
    public string Match { get; set; } = "likely";
    public string Text { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public string? RawForParse { get; set; }
    public string? Procedure { get; set; }
    public long? Executions { get; set; }
    public long? Rows { get; set; }
    public long? Reads { get; set; }
    public DateTime FirstUtc { get; set; }
    public DateTime LastUtc { get; set; }
    public List<string> Tables { get; set; } = new();
}

public sealed class TrafficAnalysisTable
{
    public string Name { get; set; } = "";
    public long? Rows { get; set; }
    public List<string> Sensitive { get; set; } = new();
}

public sealed class TrafficAnalysisDto
{
    public string Addr { get; set; } = "";
    public int TargetId { get; set; }
    public string? Server { get; set; }
    public string? Database { get; set; }
    public string? AnalysedDatabase { get; set; }
    public string? Login { get; set; }
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }
    public DateTime GeneratedUtc { get; set; }
    public string Level { get; set; } = "clear";
    public string Verdict { get; set; } = "";
    public List<string> Reasons { get; set; } = new();
    public long BytesOut { get; set; }
    public long BytesIn { get; set; }
    public long Requests { get; set; }
    public long Responses { get; set; }
    public long LogicalReads { get; set; }
    public long CpuMs { get; set; }
    public long Writes { get; set; }
    public long Connects { get; set; }
    public double? ShareOfServerPct { get; set; }
    public DateTime? PeakUtc { get; set; }
    public long PeakBytesOut { get; set; }
    public DateTime? ActiveFromUtc { get; set; }
    public DateTime? ActiveToUtc { get; set; }
    public int ActiveBuckets { get; set; }
    public int Days { get; set; }
    public DateTime? FirstEverUtc { get; set; }
    public List<int> OtherServers { get; set; } = new();
    public List<TrafficAnalysisPoint> Timeline { get; set; } = new();
    public List<TrafficAnalysisHour> Hours { get; set; } = new();
    public List<TrafficAnalysisShare> ByDatabase { get; set; } = new();
    public List<TrafficAnalysisShare> ByLogin { get; set; } = new();
    public List<TrafficAnalysisShare> ByProgram { get; set; } = new();
    public List<TrafficAnalysisShare> ByHost { get; set; } = new();
    public List<TrafficAnalysisSession> Sessions { get; set; } = new();
    public List<TrafficAnalysisStatement> Statements { get; set; } = new();
    public List<TrafficAnalysisTable> Tables { get; set; } = new();
    public List<string> LoginReach { get; set; } = new();
    public string? LoginChecked { get; set; }
    public string? CaptureScript { get; set; }
    public List<string> Steps { get; set; } = new();
    public List<string> NotChecked { get; set; } = new();
}
