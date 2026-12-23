using System.Globalization;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Monitoring.Alerts;

public sealed record AlertStep(string Text, string? Sql = null);

/// <summary>
/// What a DBA needs to act on an alert without opening anything else: what is wrong in plain words, why it matters, the exact objects involved
/// (database, session, login, host...), and the steps to take, with the T-SQL for each. Stored with the alert and shown on the tile's server page,
/// the Alerts page and in the e-mail.
/// </summary>
public sealed class AlertEvidence
{
    public string? What { get; set; }
    public string? Why { get; set; }
    public string[] Columns { get; set; } = Array.Empty<string>();
    public List<string[]> Rows { get; set; } = new();
    /// <summary>Per row: what a Fix button on that row acts on ("db:Sales", "session:87"). Same order as <see cref="Rows"/>.</summary>
    public List<string?> RowTargets { get; set; } = new();
    public List<AlertStep> Steps { get; set; } = new();
    public string? Note { get; set; }
}

public sealed record BackupGap(string Database, string Recovery, DateTime Created, DateTime? LastFull, DateTime? LastDiff, DateTime? LastLog, DateTime? LastAny, double? DataGb);
public sealed record LogInfo(string Database, string Recovery, string ReuseWait, double SizeMb, double UsedMb, double UsedPct, double GrowRoomMb);
public sealed record OpenTran(int Session, string? Login, string? Host, string? Program, string? Database, string Status, long Seconds, double LogMb, int Locks, int Blocking, string? Command, string? WaitType, DateTime? LastRequestEnd, string? LastSql);

/// <summary>Per-database facts read only when the cheap counters say something may be wrong. A null list means "could not read it": the old summary rules apply.</summary>
public sealed class AlertContext
{
    public List<BackupGap>? BackupGaps { get; set; }
    public List<LogInfo>? Logs { get; set; }
    public List<OpenTran>? OpenTrans { get; set; }
    public int BackupMaxHours { get; set; } = 26;
    public DateTime Now { get; set; } = DateTime.Now;     // the server's clock, because backup history is in server time
}

/// <summary>The decisions and the wording behind the three alerts that used to be one vague line each. Pure, so every rule is unit-tested.</summary>
public static class AlertEvidenceRules
{
    // ------------------------------------------------------------------ formatting
    public static string Span(TimeSpan s)
    {
        if (s < TimeSpan.Zero) s = TimeSpan.Zero;
        if (s.TotalMinutes < 1) return "under a minute";
        if (s.TotalHours < 1) return $"{(int)s.TotalMinutes} min";
        if (s.TotalHours < 48) return $"{(int)s.TotalHours} h {s.Minutes} min".Replace(" 0 min", "");
        return $"{(int)s.TotalDays} d {s.Hours} h".Replace(" 0 h", "");
    }
    public static string Mb(double mb) => mb >= 1024 ? $"{mb / 1024:0.#} GB" : $"{mb:0.#} MB";
    private static string Stamp(DateTime? d) => d is { } x ? x.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "none on record";
    private static readonly HashSet<string> SystemDbs = new(StringComparer.OrdinalIgnoreCase) { "master", "model", "msdb" };
    public static bool IsSystemDb(string name) => SystemDbs.Contains(name);
    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    // ------------------------------------------------------------------ backups
    public static AlertCandidate? Backup(IReadOnlyList<BackupGap> gaps, AlertThresholds t, AlertContext ctx)
    {
        if (gaps.Count == 0) return null;
        var now = ctx.Now;
        double Age(BackupGap g) => ((g.LastAny is { } l ? now - l : now - g.Created)).TotalHours;
        var worst = gaps.Max(Age);
        // the system databases (master, model, msdb) are watched but never critical on their own: user data is what a missing backup puts at risk first
        var userWorst = gaps.Where(g => !IsSystemDb(g.Database)).Select(Age).DefaultIfEmpty(0).Max();
        var crit = userWorst >= t.BackupCritDays * 24;
        var names = gaps.OrderByDescending(Age).Select(g => g.Database).ToList();
        var shown = string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" (+{names.Count - 3} more)" : "");
        var title = gaps.Count == 1 ? $"No recent full or differential backup of {names[0]}" : $"No recent full or differential backup: {shown}";

        var ev = new AlertEvidence
        {
            What = $"{gaps.Count} database{(gaps.Count == 1 ? " has" : "s have")} had no full or differential backup for more than {ctx.BackupMaxHours} h (the limit set in Monitoring settings). The list below says which, and how long each has been without.",
            Why = "Without a recent backup, a failed disk, a bad deployment or a mistaken delete can only be undone back to the last restore point, or not at all.",
            Columns = new[] { "Database", "Recovery model", "Last full backup", "Time since a full or differential", "Last differential", "Last log backup", "Data size", "Why it is flagged" },
        };
        foreach (var g in gaps.OrderByDescending(Age))
        {
            var why = g.LastAny is null ? $"No backup on record (the database is {Span(now - g.Created)} old)" : $"Last backup {Span(now - g.LastAny.Value)} ago; the limit is {ctx.BackupMaxHours} h";
            if (g.Recovery == "FULL" && (g.LastLog is null || now - g.LastLog > TimeSpan.FromHours(24))) why += ". FULL recovery with no log backup in 24 h: the log cannot be reused and keeps growing";
            ev.Rows.Add(new[] { g.Database, g.Recovery, Stamp(g.LastFull), g.LastAny is null ? "no backup on record" : Span(now - g.LastAny.Value), Stamp(g.LastDiff), Stamp(g.LastLog), g.DataGb is { } gb ? $"{gb:0.#} GB" : "", why });
            ev.RowTargets.Add("db:" + g.Database);
        }
        var first = names[0];
        ev.Steps.Add(new AlertStep("Find out why the backup did not run: open the server's Agent jobs and look at the history of your backup job or maintenance plan (a failed or disabled job, or a database missing from the plan)."));
        ev.Steps.Add(new AlertStep("Check that the backup destination has free space and that the SQL Server service account can write to it."));
        ev.Steps.Add(new AlertStep($"Take a backup now. COPY_ONLY keeps your normal backup chain untouched (the Fix button next to each database does this through the audited action dialog):",
            $"BACKUP DATABASE {Q(first)} TO DISK = N'<backup folder>\\{first}_full.bak' WITH COPY_ONLY, COMPRESSION, CHECKSUM, STATS = 10;"));
        ev.Steps.Add(new AlertStep("If a database is backed up some other way (another product, an availability-group secondary, a database nobody restores), add it to \"Ignored databases\" in Monitoring → Settings so this alert stops.",
            null));
        var sys = names.Where(IsSystemDb).ToList();
        ev.Note = "Databases created in the last " + ctx.BackupMaxHours + " h, read-only databases, snapshots, tempdb and availability-group databases whose backups are taken on another replica are not listed. Backup history is read for the last 400 days."
            + (sys.Count > 0 ? $" {string.Join(", ", sys)} {(sys.Count == 1 ? "is a system database" : "are system databases")}: master holds logins and server settings, msdb the jobs and backup history, model the template for new databases. They are cheap to back up and expensive to lose, but if a backup of them is deliberately not taken, add \"{string.Join(", ", sys)}\" to Ignored databases in Monitoring → Settings." : "");
        return new AlertCandidate("backup", "backup", crit ? 2 : 1, title, $"{gaps.Count} database(s) without a full or differential backup in {ctx.BackupMaxHours} h: {shown}. Open the alert for the list and what to do.", gaps.Count, ev);
    }

    // ------------------------------------------------------------------ transaction log
    private static readonly HashSet<string> Holding = new(StringComparer.OrdinalIgnoreCase)
        { "LOG_BACKUP", "ACTIVE_TRANSACTION", "REPLICATION", "AVAILABILITY_REPLICA", "DATABASE_MIRRORING", "LOG_SCAN" };

    public static string ReuseText(string wait) => wait.ToUpperInvariant() switch
    {
        "LOG_BACKUP" => "it is waiting for a log backup",
        "ACTIVE_TRANSACTION" => "an open transaction is holding it",
        "REPLICATION" => "replication has not read it yet",
        "AVAILABILITY_REPLICA" => "an availability replica has not caught up",
        "DATABASE_MIRRORING" => "database mirroring has not caught up",
        "ACTIVE_BACKUP_OR_RESTORE" => "a backup or restore is running",
        "LOG_SCAN" => "a log scan is running",
        "CHECKPOINT" => "it is waiting for a checkpoint",
        "NOTHING" or "" => "nothing is holding it; the space is simply in use",
        _ => wait
    };

    /// <summary>
    /// A small system log that is "90% full" of 2 MB is normal and grows by itself; the alert is for a log that is about to run out of room or that is big and cannot be reused.
    /// Returns null when there is nothing for a DBA to do.
    /// </summary>
    public static (int Severity, string Reason)? LogRisk(LogInfo l, AlertThresholds t)
    {
        if (l.UsedPct < t.LogUsedWarn) return null;
        var free = Math.Max(0, l.SizeMb - l.UsedMb);
        var headroom = free + Math.Max(0, l.GrowRoomMb);
        if (headroom < Math.Max(t.LogMinHeadroomMb, l.SizeMb * 0.10))
            return (l.UsedPct >= t.LogUsedCrit ? 2 : 1, $"only {Mb(headroom)} of room is left, counting what the file is still allowed to grow");
        if (Holding.Contains(l.ReuseWait) && l.SizeMb >= t.LogMinSizeMb)
            return (1, $"the log is {Mb(l.SizeMb)} and cannot be reused: {ReuseText(l.ReuseWait)}");
        return null;
    }

    public static List<AlertCandidate> Logs(IReadOnlyList<LogInfo> logs, AlertThresholds t)
    {
        var list = new List<AlertCandidate>();
        foreach (var l in logs)
        {
            if (LogRisk(l, t) is not { } risk) continue;
            var db = Q(l.Database);
            var ev = new AlertEvidence
            {
                What = $"The transaction log of {l.Database} is {l.UsedPct:0}% used ({Mb(l.UsedMb)} of {Mb(l.SizeMb)}); {risk.Reason}.",
                Why = "When a log has no room left, every change in that database stops with error 9002 until space is freed.",
                Columns = new[] { "Database", "Recovery model", "Log size", "Used", "Room to grow", "What holds the log" },
                Rows = { new[] { l.Database, l.Recovery, Mb(l.SizeMb), $"{Mb(l.UsedMb)} ({l.UsedPct:0}%)", l.GrowRoomMb <= 0 ? "none (cannot grow)" : Mb(l.GrowRoomMb), l.ReuseWait } },
                RowTargets = { "db:" + l.Database },
                Note = "Logs smaller than " + Mb(t.LogMinSizeMb) + " that can still grow are not reported: a nearly full small log (msdb, model) just grows."
            };
            switch (l.ReuseWait.ToUpperInvariant())
            {
                case "LOG_BACKUP":
                    ev.Steps.Add(new AlertStep("A log backup is what frees the space. Check that the log backup job runs and has not failed (Agent jobs), then take one now:", $"BACKUP LOG {db} TO DISK = N'<backup folder>\\{l.Database}_log.trn' WITH COMPRESSION, CHECKSUM;"));
                    if (l.Recovery == "FULL") ev.Steps.Add(new AlertStep("If point-in-time recovery is not needed for this database, SIMPLE recovery frees the log by itself (this ends the log backup chain, so take a full backup after):", $"ALTER DATABASE {db} SET RECOVERY SIMPLE;"));
                    break;
                case "ACTIVE_TRANSACTION":
                    ev.Steps.Add(new AlertStep("An open transaction is holding the log. Find it (the open-transaction alert on this server names the session) and have it committed or ended:", $"DBCC OPENTRAN({db});"));
                    break;
                case "REPLICATION":
                    ev.Steps.Add(new AlertStep("Replication has not read the log yet: check the Log Reader Agent is running and not failing (Replication Monitor), or remove replication if it is unused."));
                    break;
                case "AVAILABILITY_REPLICA":
                case "DATABASE_MIRRORING":
                    ev.Steps.Add(new AlertStep("A secondary has not caught up: check the replica's connection and its redo queue (the AlwaysOn dashboard). The log cannot shrink until it does."));
                    break;
                default:
                    ev.Steps.Add(new AlertStep($"Nothing is holding the log, so it is simply too small for the workload. See what the file may do:", $"SELECT name, size * 8 / 1024 AS size_mb, max_size, growth, is_percent_growth FROM sys.master_files WHERE database_id = DB_ID(N'{l.Database.Replace("'", "''")}') AND type = 1;"));
                    break;
            }
            ev.Steps.Add(new AlertStep(l.GrowRoomMb <= 0 ? "The log cannot grow (growth is off or it is at its maximum size). Allow it room, and make sure the disk has space:" : "If the disk is the limit, free space on the volume or add a log file on another volume:",
                $"ALTER DATABASE {db} MODIFY FILE (NAME = N'<log file name>', SIZE = <new size>MB, MAXSIZE = UNLIMITED, FILEGROWTH = 512MB);"));
            ev.Steps.Add(new AlertStep("Avoid shrinking the log as a first move: it fragments the log and it will grow back."));
            list.Add(new AlertCandidate("log", "log:" + l.Database, risk.Severity, $"The log of {l.Database} is {l.UsedPct:0}% full: {risk.Reason}", ev.What, l.UsedPct, ev));
        }
        return list;
    }

    // ------------------------------------------------------------------ open transaction
    private static readonly string[] Maintenance = { "BACKUP", "RESTORE", "DBCC", "ALTER INDEX", "CREATE INDEX", "UPDATE STATISTICS", "ROLLBACK" };

    /// <summary>Planned work (a backup, an index rebuild, CHECKDB) legitimately holds a transaction open for a long time; it is only reported when it runs for hours.</summary>
    public static bool IsPlannedWork(OpenTran o) =>
        o.Status.Equals("running", StringComparison.OrdinalIgnoreCase) && o.Command is { Length: > 0 } c && Maintenance.Any(m => c.StartsWith(m, StringComparison.OrdinalIgnoreCase)) && o.Seconds < 6 * 3600;

    public static AlertCandidate? OpenTransaction(IReadOnlyList<OpenTran> trans, AlertThresholds t)
    {
        var real = trans.Where(o => o.Seconds >= t.OpenTranWarnSec && !IsPlannedWork(o) && !(o.Program?.StartsWith("VishAi", StringComparison.OrdinalIgnoreCase) ?? false)).OrderByDescending(o => o.Seconds).ToList();
        if (real.Count == 0) return null;
        var o1 = real[0];
        var who = string.IsNullOrWhiteSpace(o1.Login) ? "an unknown login" : o1.Login;
        var idle = o1.Status.Equals("sleeping", StringComparison.OrdinalIgnoreCase);
        var min = o1.Seconds / 60.0;
        var sev = o1.Seconds >= t.OpenTranWarnSec * 4L && o1.Blocking > 0 ? 2 : 1;
        var doing = idle
            ? $"Session {o1.Session} is idle (sleeping){(o1.LastRequestEnd is { } e ? $": its last request ended at {e:HH:mm}" : "")}, but it never committed or rolled back. This usually means an application started a transaction and lost track of it (a missing COMMIT, an error path, or a connection returned to the pool still open)."
            : $"Session {o1.Session} is still running {(string.IsNullOrWhiteSpace(o1.Command) ? "a request" : o1.Command)}{(string.IsNullOrWhiteSpace(o1.WaitType) ? "" : $" and is waiting on {o1.WaitType}")}: one long operation inside a transaction.";
        var ev = new AlertEvidence
        {
            What = $"{doing} It has held the transaction open for {Span(TimeSpan.FromSeconds(o1.Seconds))}, holds {o1.Locks:N0} lock(s), has written {Mb(o1.LogMb)} to the log{(o1.Blocking > 0 ? $" and is blocking {o1.Blocking} other session(s)" : "")}.",
            Why = "An open transaction keeps its locks, so other work can queue behind it, and it stops the transaction log from being reused: the log grows until the transaction ends.",
            Columns = new[] { "Session", "Login", "Host", "Program", "Database", "Open for", "State", "Log written", "Locks", "Blocking", "Last statement (values hidden)" },
            Note = "Backups, restores, CHECKDB and index rebuilds that are running are not counted: they legitimately keep a transaction open. Sessions of this tool are ignored."
        };
        foreach (var o in real.Take(5))
        {
            ev.Rows.Add(new[] { o.Session.ToString(CultureInfo.InvariantCulture), o.Login ?? "", o.Host ?? "", o.Program ?? "", o.Database ?? "", Span(TimeSpan.FromSeconds(o.Seconds)), o.Status + (string.IsNullOrWhiteSpace(o.Command) ? "" : " · " + o.Command), Mb(o.LogMb), o.Locks.ToString("N0", CultureInfo.InvariantCulture), o.Blocking.ToString(CultureInfo.InvariantCulture), LiteralRedactor.Redact(o.LastSql, 220) });
            ev.RowTargets.Add("session:" + o.Session);
        }
        ev.Steps.Add(new AlertStep($"Find the owner: login {who}{(string.IsNullOrWhiteSpace(o1.Host) ? "" : $" on host {o1.Host}")}{(string.IsNullOrWhiteSpace(o1.Program) ? "" : $", program \"{o1.Program}\"")}. Ask them, or check that application, whether the work is still needed."));
        ev.Steps.Add(new AlertStep("See what it last ran:", $"DBCC INPUTBUFFER({o1.Session});"));
        ev.Steps.Add(new AlertStep("See what it is holding:", $"SELECT resource_type, request_mode, request_status, COUNT(*) AS locks FROM sys.dm_tran_locks WHERE request_session_id = {o1.Session} GROUP BY resource_type, request_mode, request_status;"));
        ev.Steps.Add(new AlertStep($"If the work is not needed, end the session (the Fix button does this after a confirmation). Its transaction rolls back, which can take about as long as the work done so far ({Mb(o1.LogMb)} of log). Watch the rollback:", $"KILL {o1.Session};  -- then: KILL {o1.Session} WITH STATUSONLY;"));
        ev.Steps.Add(new AlertStep("If this keeps happening, fix the cause in the application: always COMMIT or ROLLBACK in a finally/using block, and set SET XACT_ABORT ON for procedures that open transactions."));
        return new AlertCandidate("opentran", "opentran", sev, $"Session {o1.Session} ({who}) has had a transaction open for {min:0} min" + (string.IsNullOrWhiteSpace(o1.Database) ? "" : $" in {o1.Database}"),
            ev.What, o1.Seconds, ev);
    }
}

/// <summary>Turns the evidence queries' result sets into the records the rules use. Missing columns read as empty, so an older server's answer never throws.</summary>
public static class AlertContextReader
{
    private static int Ix(ResultSetDto s, string name) => s.Columns.FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
    private static string? Str(ResultSetDto s, object?[] r, string c) { var i = Ix(s, c); return i < 0 || r[i] is null or DBNull ? null : Convert.ToString(r[i], CultureInfo.InvariantCulture); }
    private static double? Num(ResultSetDto s, object?[] r, string c) { var i = Ix(s, c); return i < 0 || r[i] is null or DBNull ? null : double.TryParse(Convert.ToString(r[i], CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null; }
    private static DateTime? When(ResultSetDto s, object?[] r, string c) { var i = Ix(s, c); return i < 0 || r[i] is null or DBNull ? null : r[i] is DateTime d ? d : DateTime.TryParse(Convert.ToString(r[i], CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, DateTimeStyles.None, out var p) ? p : null; }

    public static List<BackupGap> BackupGaps(ResultSetDto s) => s.Rows.Where(r => Str(s, r, "db") is not null).Select(r =>
        new BackupGap(Str(s, r, "db")!, Str(s, r, "recovery") ?? "", When(s, r, "create_date") ?? DateTime.Now, When(s, r, "last_full"), When(s, r, "last_diff"), When(s, r, "last_log"), When(s, r, "last_any"), Num(s, r, "data_gb"))).ToList();

    public static List<LogInfo> Logs(ResultSetDto s) => s.Rows.Where(r => Str(s, r, "db") is not null).Select(r =>
        new LogInfo(Str(s, r, "db")!, Str(s, r, "recovery") ?? "", Str(s, r, "reuse_wait") ?? "", Num(s, r, "size_mb") ?? 0, Num(s, r, "used_mb") ?? 0, Num(s, r, "used_pct") ?? 0, Num(s, r, "grow_room_mb") ?? 0)).ToList();

    public static List<OpenTran> OpenTrans(ResultSetDto s) => s.Rows.Where(r => Num(s, r, "session_id") is not null).Select(r =>
        new OpenTran((int)Num(s, r, "session_id")!.Value, Str(s, r, "login_name"), Str(s, r, "host_name"), Str(s, r, "program_name"), Str(s, r, "db"), Str(s, r, "status") ?? "",
            (long)(Num(s, r, "tran_sec") ?? 0), Num(s, r, "log_mb") ?? 0, (int)(Num(s, r, "locks") ?? 0), (int)(Num(s, r, "blocking") ?? 0), Str(s, r, "command"), Str(s, r, "wait_type"), When(s, r, "last_request_end_time"), Str(s, r, "last_sql"))).ToList();
}
