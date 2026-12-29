using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>One pain point: what is wrong, where, the evidence, the likely cause and what to do. Read-only SQL is for the DBA to run.</summary>
public sealed record RcaItem(string Id, string Level, string Kind, string Title, int TargetId, string Server, string Database,
    string? Host, string? Addr, string? Program, string? Login, List<string> Evidence, string Cause, List<string> Steps, string? Sql);

/// <summary>Last-hour totals of one client of one database (from the 5-minute buckets).</summary>
public sealed record RcaUse(int TargetId, string Database, string Host, string Addr, string Program, string Login, long CpuMs, long Reads, long Connects);

/// <summary>
/// Root-cause view of Database traffic: turns the open connections (idle time, open transactions) and the last hour's per-client totals
/// into a short ranked list of pain points, each pointing at the database, machine and program to look at. Pure and unit-tested.
/// </summary>
public static class TrafficRca
{
    /// <summary>The default Max Pool Size of SqlClient (.NET, ODBC pooling differs): a machine at this many connections is out of connections.</summary>
    public const int DefaultPoolMax = 100;
    public const int PileupMin = 100, PileupCrit = 500, BusyMin = 20, TranIdleWarnSec = 60, TranIdleCritSec = 600;
    public const long HogCpuMs = 300_000, HogReads = 50_000_000;
    public const double HogShare = 0.6;
    public const int StormPerHour = 3600;
    public const int MaxItems = 40;

    public static List<RcaItem> Find(IReadOnlyList<TrafficAccumulator.LiveRow> live, IReadOnlyList<RcaUse> lastHour, Func<int, string> server)
    {
        var items = new List<RcaItem>();
        static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
        static string Who(TrafficKey k) => (k.Host.Length > 0 ? k.Host : k.ClientAddr) + (k.Program.Length > 0 ? " (" + k.Program + ")" : "");
        static string Dur(int sec) => sec >= 3600 ? (sec / 3600) + " h " + (sec % 3600 / 60) + " min" : sec >= 60 ? (sec / 60) + " min" : sec + " s";

        foreach (var g in live.GroupBy(r => (r.Key.TargetId, Db: r.Key.Database)))
        {
            var (tid, db) = g.Key;
            var name = server(tid);
            var open = g.Sum(r => r.Stat.Sessions); var running = g.Sum(r => r.Stat.Active); var idle10 = g.Sum(r => r.Stat.Idle10);
            var machines = g.Select(r => r.Key.Host.Length > 0 ? r.Key.Host : r.Key.ClientAddr).Distinct(StringComparer.OrdinalIgnoreCase).Count();

            // 1. One machine at the pool limit: the next request on that machine waits, then fails with "max pool size was reached".
            foreach (var m in g.GroupBy(r => (r.Key.Host, r.Key.ClientAddr, r.Key.Program)).Where(m => m.Sum(r => r.Stat.Sessions) >= DefaultPoolMax))
            {
                var k = m.First().Key; var n = m.Sum(r => r.Stat.Sessions); var act = m.Sum(r => r.Stat.Active);
                items.Add(new RcaItem(Id("pool", tid, db, k.Host + k.ClientAddr + k.Program), act * 10 < n ? "crit" : "warn", "pool",
                    $"{Who(k)} holds {N(n)} connections to {db}: at or past the usual pool limit of {DefaultPoolMax}", tid, name, db, k.Host, k.ClientAddr, k.Program, k.Login,
                    new() { $"{N(n)} connections open from this machine, {N(act)} running a query", $"{N(m.Sum(r => r.Stat.Idle10))} asleep for 10 minutes or more", $"Server {name}, database {db}" },
                    "A .NET application gets at most 100 pooled connections per connection string by default. When they are all taken, the next request waits 15 s and fails with \"Timeout expired ... max pool size was reached\". Connections that are opened but not closed (a missing using/Dispose, or a reader left open) fill the pool.",
                    new() { "Check the application's error log on this machine for \"max pool size was reached\" at the same time.", "Look for code paths that open a connection without disposing it, or long-lived DataReaders.", "Raise Max Pool Size only after the leak is fixed; a higher limit just postpones the outage.", "Restarting the application pool releases the connections at once (a stop-gap)." },
                    SessionsSql(db, k.Host)));
            }

            // 2. Asleep with an open transaction: locks are held until the application commits; others queue behind them.
            foreach (var r in g.Where(r => r.Stat.IdleTran > 0 && r.Stat.MaxTranIdleSec >= TranIdleWarnSec).OrderByDescending(r => r.Stat.MaxTranIdleSec).Take(5))
            {
                var k = r.Key;
                items.Add(new RcaItem(Id("tran", tid, db, k.Host + k.ClientAddr + k.Program + k.Login), r.Stat.MaxTranIdleSec >= TranIdleCritSec ? "crit" : "warn", "tran",
                    $"{Who(k)} left a transaction open on {db} for {Dur(r.Stat.MaxTranIdleSec)}", tid, name, db, k.Host, k.ClientAddr, k.Program, k.Login,
                    new() { $"{N(r.Stat.IdleTran)} session(s) asleep with an open transaction, the oldest idle for {Dur(r.Stat.MaxTranIdleSec)}", $"Login {k.Login}" },
                    "The application started a transaction, ran its statements and then stopped talking to the server without COMMIT or ROLLBACK. Every lock it took is still held, so other sessions that touch the same rows wait behind it: this is the usual hidden cause of \"the site is slow / timing out\".",
                    new() { "Run the query below to see the session, its last statement and who is waiting on it.", "If it blocks others and the application is not going to finish it, kill the session (its work is rolled back).", "Fix in the application: commit or roll back in a finally block, and never wait for user input inside a transaction." },
                    OpenTranSql(db)));
            }

            // 3. Many connections, almost none working: pools sized much bigger than the load (fine on its own, a risk near the server's limit).
            if (open >= PileupMin && running * 20 < open && idle10 * 2 >= open)
                items.Add(new RcaItem(Id("pileup", tid, db, ""), open >= PileupCrit ? "warn" : "info", "pileup",
                    $"{N(open)} connections open on {db}, {N(running)} running", tid, name, db, null, null, null, null,
                    new() { $"{N(machines)} machine(s) connected", $"{N(idle10)} connections asleep for 10 minutes or more", $"Busiest: {string.Join(", ", g.OrderByDescending(r => r.Stat.Sessions).Take(3).Select(r => Who(r.Key) + " " + N(r.Stat.Sessions)))}" },
                    "Connection pools keep idle connections open, so many open connections with few running is normal for web farms. It becomes a problem when the count keeps growing (a leak) or nears the server's limit (Azure SQL Database: a few hundred to a few thousand workers by tier).",
                    new() { "Compare with yesterday at the same hour (Database traffic, 24 h): a steady number is pooling, a climbing one is a leak.", "If one machine holds far more than the others, look at that application first." },
                    SessionsSql(db, null)));

            // 4. Many requests running at once: the database is busy right now.
            if (running >= BusyMin)
                items.Add(new RcaItem(Id("busy", tid, db, ""), running >= BusyMin * 3 ? "crit" : "warn", "busy",
                    $"{N(running)} requests running at once on {db}", tid, name, db, null, null, null, null,
                    new() { $"{N(open)} connections open", $"Most running: {string.Join(", ", g.Where(r => r.Stat.Active > 0).OrderByDescending(r => r.Stat.Active).Take(3).Select(r => Who(r.Key) + " " + N(r.Stat.Active)))}" },
                    "Requests pile up when queries are slow (missing index, changed plan), when they wait on locks, or when the server is short of CPU.",
                    new() { "Open CPU & activity for this database: it shows what is running, what it waits on and who blocks whom." },
                    null));
        }

        foreach (var g in lastHour.GroupBy(u => (u.TargetId, u.Database)))
        {
            var (tid, db) = g.Key; var name = server(tid);
            var cpu = g.Sum(u => u.CpuMs); var reads = g.Sum(u => u.Reads);
            var byClient = g.GroupBy(u => (u.Host, u.Addr, u.Program)).Select(c => (Key: c.Key, Login: c.First().Login, Cpu: c.Sum(u => u.CpuMs), Reads: c.Sum(u => u.Reads), Connects: c.Sum(u => u.Connects))).ToList();

            // 5. One client takes most of the database's CPU or reads in the last hour: the first place to look for a bad query.
            var top = byClient.OrderByDescending(c => c.Cpu).FirstOrDefault();
            if (cpu >= HogCpuMs && top.Cpu >= cpu * HogShare)
                items.Add(Hog("cpu", tid, name, db, top.Key, top.Login, $"{Pct(top.Cpu, cpu)} of the CPU of {db} in the last hour",
                    $"{Dur((int)Math.Min(int.MaxValue, top.Cpu / 1000))} of CPU out of {Dur((int)Math.Min(int.MaxValue, cpu / 1000))}"));
            else
            {
                var topR = byClient.OrderByDescending(c => c.Reads).FirstOrDefault();
                if (reads >= HogReads && topR.Reads >= reads * HogShare)
                    items.Add(Hog("reads", tid, name, db, topR.Key, topR.Login, $"{Pct(topR.Reads, reads)} of the reads of {db} in the last hour",
                        $"{N(topR.Reads)} logical reads out of {N(reads)}"));
            }

            // 6. A new connection for almost every request: pooling is off or the connection string keeps changing.
            foreach (var c in byClient.Where(c => c.Connects >= StormPerHour).OrderByDescending(c => c.Connects).Take(3))
                items.Add(new RcaItem(Id("storm", tid, db, c.Key.Host + c.Key.Addr + c.Key.Program), "warn", "storm",
                    $"{(c.Key.Host.Length > 0 ? c.Key.Host : c.Key.Addr)} opened {N(c.Connects)} new connections to {db} in the last hour", tid, name, db, c.Key.Host, c.Key.Addr, c.Key.Program, c.Login,
                    new() { $"About {N(c.Connects / 60)} per minute", c.Key.Program.Length > 0 ? "Program: " + c.Key.Program : "Program name not set" },
                    "Every new connection costs a sign-in, TLS and a session on the server. That many usually means pooling is switched off (Pooling=false), the connection string changes per request, or the program is a script that connects for each query.",
                    new() { "Check the connection string of this program for Pooling=false or a value that changes (user, application name).", "Failed sign-ins show under Security if the connections are being refused." },
                    null));
        }

        var order = new Dictionary<string, int> { ["crit"] = 0, ["warn"] = 1, ["info"] = 2 };
        return items.GroupBy(i => i.Id).Select(x => x.First()).OrderBy(i => order.GetValueOrDefault(i.Level, 3)).ThenBy(i => i.Server, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Database).Take(MaxItems).ToList();

        static RcaItem Hog(string what, int tid, string name, string db, (string Host, string Addr, string Program) k, string login, string share, string figures) =>
            new(Id("hog-" + what, tid, db, k.Host + k.Addr + k.Program), "warn", "hog",
                $"{(k.Host.Length > 0 ? k.Host : k.Addr)}{(k.Program.Length > 0 ? " (" + k.Program + ")" : "")} used {share}", tid, name, db, k.Host, k.Addr, k.Program, login,
                new() { figures, $"Login {login}" },
                "When one client takes most of a database's work, one of its queries is usually the cause: a missing index, a changed plan or a job that reads a whole table.",
                new() { "Open CPU & activity: the top queries of the last hour are listed with their CPU and reads.", "Check Missing indexes on the server page for the tables those queries use.", "If it is a scheduled job, move it out of business hours." },
                null);
    }

    private static string Pct(long part, long whole) => whole <= 0 ? "0%" : Math.Round(100.0 * part / whole).ToString(CultureInfo.InvariantCulture) + "%";

    /// <summary>Stable across refreshes so the page can keep an item open.</summary>
    private static string Id(string kind, int tid, string db, string who)
    {
        var h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(kind + "|" + tid + "|" + db + "|" + who));
        return "RCA-" + Convert.ToHexString(h, 0, 4);
    }

    private static string Lit(string s) => "N'" + s.Replace("'", "''") + "'";

    /// <summary>Read-only: sessions of a database (optionally one machine) with idle time and open transactions.</summary>
    public static string SessionsSql(string db, string? host) => $"""
        -- Sessions of {db.Replace("\r", "").Replace("\n", "")}: who holds them, how long asleep, open transactions (read-only)
        SELECT s.session_id, s.host_name, s.program_name, s.login_name, s.status, s.open_transaction_count,
               DATEDIFF(SECOND, s.last_request_end_time, GETDATE()) AS idle_sec, c.client_net_address
        FROM sys.dm_exec_sessions AS s JOIN sys.dm_exec_connections AS c ON c.session_id = s.session_id
        WHERE s.database_id = DB_ID({Lit(db)}){(host is { Length: > 0 } ? " AND s.host_name = " + Lit(host) : "")}
        ORDER BY s.open_transaction_count DESC, idle_sec DESC;
        """;

    /// <summary>Read-only: sleeping sessions with an open transaction, their last statement and the sessions they block.</summary>
    public static string OpenTranSql(string db) => $"""
        -- Sleeping sessions holding a transaction in {db.Replace("\r", "").Replace("\n", "")}, and who waits on them (read-only)
        SELECT s.session_id, s.host_name, s.program_name, s.login_name, s.open_transaction_count,
               DATEDIFF(SECOND, s.last_request_end_time, GETDATE()) AS idle_sec,
               (SELECT COUNT(*) FROM sys.dm_exec_requests w WHERE w.blocking_session_id = s.session_id) AS sessions_waiting,
               t.text AS last_statement
        FROM sys.dm_exec_sessions AS s
        JOIN sys.dm_exec_connections AS c ON c.session_id = s.session_id
        OUTER APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) AS t
        WHERE s.status = N'sleeping' AND s.open_transaction_count > 0 AND s.database_id = DB_ID({Lit(db)})
        ORDER BY idle_sec DESC;
        -- To end one (its work is rolled back): KILL <session_id>;
        """;

    /// <summary>Last hour per client of every database, from the 5-minute buckets (covering index IX_TrafficBuckets_Time).</summary>
    public static async Task<List<RcaUse>> LastHourAsync(AppDbContext db, DateTime nowUtc, CancellationToken ct)
    {
        var from = nowUtc.AddMinutes(-65);
        return await db.TrafficBuckets.AsNoTracking().Where(b => b.BucketUtc >= from)
            .GroupBy(b => new { b.TargetId, b.DatabaseName, b.HostName, b.ClientAddr, b.ProgramName, b.LoginName })
            .Select(g => new RcaUse(g.Key.TargetId, g.Key.DatabaseName, g.Key.HostName, g.Key.ClientAddr, g.Key.ProgramName, g.Key.LoginName,
                g.Sum(b => b.CpuMs), g.Sum(b => b.LogicalReads), g.Sum(b => (long)b.Connects)))
            .ToListAsync(ct);
    }
}
