using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ReportScheduler.Services.Dba;

// =====================================================================================================================================
// Pure engines for performance monitoring. No I/O, no clock, no database: everything is passed in, so every rule is unit-testable.
// =====================================================================================================================================

public sealed record CounterReading(double Value, DateTime AtUtc, DateTime? SqlStartUtc);
public enum RateStatus { Ok, NoPrevious, Reset, Restart, ClockSkew }
public sealed record RateResult(double? PerSecond, double? Delta, RateStatus Status);

/// <summary>
/// Cumulative counters (batch requests, waits, file I/O, query statistics) only mean something as a difference between two readings.
/// A restart or a manual clear makes the counter fall: that interval is skipped, never turned into a negative or a giant rate.
/// </summary>
public static class CounterMath
{
    public static RateResult Rate(CounterReading? prev, CounterReading cur)
    {
        if (prev is null) return new RateResult(null, null, RateStatus.NoPrevious);
        var seconds = (cur.AtUtc - prev.AtUtc).TotalSeconds;
        if (seconds <= 0) return new RateResult(null, null, RateStatus.ClockSkew);
        if (prev.SqlStartUtc is { } a && cur.SqlStartUtc is { } b && Math.Abs((b - a).TotalSeconds) > 5) return new RateResult(null, null, RateStatus.Restart);
        if (cur.Value < prev.Value) return new RateResult(null, null, RateStatus.Reset);
        var delta = cur.Value - prev.Value;
        return new RateResult(delta / seconds, delta, RateStatus.Ok);
    }
}

/// <summary>Masks anything in a SQL statement that could be customer data (literals, comments) before it is stored or shown.</summary>
public static class SqlSanitizer
{
    private static readonly Regex Comments = new(@"/\*.*?\*/|--[^\r\n]*", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Strings = new(@"N?'(?:[^']|'')*'", RegexOptions.Compiled);
    private static readonly Regex Hex = new(@"\b0x[0-9A-Fa-f]+\b", RegexOptions.Compiled);
    private static readonly Regex Numbers = new(@"(?<![\w@#\[\]])[-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?(?![\w\]])", RegexOptions.Compiled);
    private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);

    public static string Normalize(string? sql, int max = 500)
    {
        if (string.IsNullOrWhiteSpace(sql)) return "";
        var t = Comments.Replace(sql, " ");
        t = Strings.Replace(t, "'?'");
        t = Hex.Replace(t, "?");
        t = Numbers.Replace(t, "?");
        t = Space.Replace(t, " ").Trim();
        return t.Length <= max ? t : t[..(max - 1)] + "…";
    }
}

// ------------------------------------------------------------------------------------------------------------ blocking

public sealed record BlockRow(int SessionId, int BlockerId, long WaitMs, string? WaitType, string? WaitResource, string? Database, string? Login, string? Host, string? Program, string? Status, int? OpenTranSeconds, string? Statement);
public sealed record BlockedSession(int SessionId, int BlockerId, long WaitMs, string? WaitType, string? WaitResource, string? Database, string? Login, string? Statement, int Depth);
public sealed record BlockingChain(BlockRow Head, bool Cyclic, bool Special, List<BlockedSession> Blocked)
{
    public int BlockedCount => Blocked.Count;
    public long MaxWaitMs => Blocked.Count == 0 ? 0 : Blocked.Max(b => b.WaitMs);
    public long TotalWaitMs => Blocked.Sum(b => b.WaitMs);
}

public static class BlockingAnalyzer
{
    /// <summary>
    /// Builds blocking chains from the sessions that are waiting on a blocker and the sessions that block them. A head blocker is a session that blocks others and is not blocked itself.
    /// A cycle (A blocked by B, B blocked by A) has no head: the lowest session id is reported with Cyclic = true. Negative blocker ids are special system waits (orphaned DTC, latch waits).
    /// </summary>
    public static List<BlockingChain> Analyze(IReadOnlyCollection<BlockRow> rows)
    {
        var byId = rows.GroupBy(r => r.SessionId).ToDictionary(g => g.Key, g => g.First());
        var children = rows.Where(r => r.BlockerId != 0 && r.BlockerId != r.SessionId).GroupBy(r => r.BlockerId).ToDictionary(g => g.Key, g => g.Select(x => x.SessionId).Distinct().ToList());
        var result = new List<BlockingChain>();
        var covered = new HashSet<int>();

        IEnumerable<int> Heads()
        {
            foreach (var id in children.Keys.OrderBy(i => i))
            {
                if (id < 0) { yield return id; continue; }
                var blocked = byId.TryGetValue(id, out var self) && self.BlockerId != 0 && self.BlockerId != id;
                if (!blocked) yield return id;
            }
        }

        BlockingChain Build(int headId, bool cyclic)
        {
            var head = byId.TryGetValue(headId, out var h) ? h : new BlockRow(headId, 0, 0, null, null, null, null, null, null, headId < 0 ? "special" : "unknown", null, null);
            var blocked = new List<BlockedSession>(); var seen = new HashSet<int> { headId };
            var queue = new Queue<(int Id, int Depth)>(); queue.Enqueue((headId, 0));
            while (queue.Count > 0)
            {
                var (id, depth) = queue.Dequeue();
                if (!children.TryGetValue(id, out var kids)) continue;
                foreach (var k in kids)
                {
                    if (!seen.Add(k) || !byId.TryGetValue(k, out var r)) continue;
                    blocked.Add(new BlockedSession(r.SessionId, r.BlockerId, r.WaitMs, r.WaitType, r.WaitResource, r.Database, r.Login, r.Statement, depth + 1));
                    queue.Enqueue((k, depth + 1));
                }
            }
            foreach (var b in blocked) covered.Add(b.SessionId);
            covered.Add(headId);
            return new BlockingChain(head, cyclic, headId < 0, blocked.OrderByDescending(b => b.WaitMs).ToList());
        }

        foreach (var id in Heads()) result.Add(Build(id, false));
        // Whatever is blocked but not reachable from a head belongs to a cycle.
        foreach (var r in rows.Where(r => r.BlockerId != 0 && r.BlockerId != r.SessionId && !covered.Contains(r.SessionId)).OrderBy(r => r.SessionId))
            if (!covered.Contains(r.SessionId)) result.Add(Build(r.SessionId, true));
        return result.OrderByDescending(c => c.MaxWaitMs).ToList();
    }
}

// ------------------------------------------------------------------------------------------------------------ deadlocks

public sealed record DeadlockProcess(string Id, int? Spid, string? Login, string? Host, string? App, string? Database, string? IsolationLevel, string? WaitResource, bool Victim, string? Statement);
public sealed record DeadlockResource(string Kind, string? Database, string? Object, string? Index, List<string> Owners, List<string> Waiters);
public sealed record ParsedDeadlock(string Key, DateTime? OccurredUtc, List<DeadlockProcess> Processes, List<DeadlockResource> Resources)
{
    public int VictimCount => Processes.Count(p => p.Victim);
    public string Databases => string.Join(", ", Processes.Select(p => p.Database).Where(d => !string.IsNullOrEmpty(d)).Distinct());
    public string Objects => string.Join(", ", Resources.Select(r => r.Object).Where(o => !string.IsNullOrEmpty(o)).Distinct());
    public string Summary
    {
        get
        {
            var v = Processes.FirstOrDefault(p => p.Victim);
            return $"Deadlock between {Processes.Count} session(s)" + (Objects.Length > 0 ? $" on {Objects}" : "") + (Databases.Length > 0 ? $" in {Databases}" : "") +
                   (v is null ? "." : $". Victim: session {v.Spid} ({v.Login ?? "unknown login"}){(string.IsNullOrEmpty(v.Statement) ? "" : $" running: {Trim(v.Statement!, 160)}")}");
        }
    }
    private static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
    public string ToJson() => JsonSerializer.Serialize(new { processes = Processes, resources = Resources });
}

public static class DeadlockParser
{
    /// <summary>Parses an xml_deadlock_report (bare, or wrapped in an XE event). Returns null when the text is not a deadlock graph. Statements are normalized: literals never reach the database.</summary>
    public static ParsedDeadlock? Parse(string? xml, DateTime? eventTimeUtc = null)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        XDocument doc;
        try { doc = XDocument.Parse(xml, LoadOptions.None); } catch (System.Xml.XmlException) { return null; }
        var ev = doc.Descendants("event").FirstOrDefault(e => (string?)e.Attribute("name") == "xml_deadlock_report");
        var when = eventTimeUtc;
        if (ev?.Attribute("timestamp") is { } ts && DateTime.TryParse(ts.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)) when ??= t;
        var dl = doc.Descendants("deadlock").FirstOrDefault();
        if (dl is null) return null;
        var victims = dl.Descendants("victimProcess").Select(v => (string?)v.Attribute("id") ?? "").ToHashSet();
        var procs = new List<DeadlockProcess>();
        foreach (var p in dl.Descendants("process"))
        {
            var id = (string?)p.Attribute("id") ?? "";
            var frame = p.Descendants("frame").FirstOrDefault()?.Value;
            var stmt = SqlSanitizer.Normalize(string.IsNullOrWhiteSpace(frame) ? p.Element("inputbuf")?.Value : frame, 300);
            procs.Add(new DeadlockProcess(id, int.TryParse((string?)p.Attribute("spid"), out var sp) ? sp : null, (string?)p.Attribute("loginname"), (string?)p.Attribute("hostname"), (string?)p.Attribute("clientapp"),
                (string?)p.Attribute("currentdbname"), (string?)p.Attribute("isolationlevel"), (string?)p.Attribute("waitresource"), victims.Contains(id), stmt));
        }
        if (procs.Count == 0) return null;
        var res = new List<DeadlockResource>();
        var resList = dl.Element("resource-list");
        if (resList is not null)
            foreach (var r in resList.Elements())
                res.Add(new DeadlockResource(r.Name.LocalName, (string?)r.Attribute("dbid") is { } d ? "db " + d : null, (string?)r.Attribute("objectname") ?? (string?)r.Attribute("associatedObjectId"), (string?)r.Attribute("indexname"),
                    r.Element("owner-list")?.Elements("owner").Select(o => (string?)o.Attribute("id") ?? "").ToList() ?? new(), r.Element("waiter-list")?.Elements("waiter").Select(o => (string?)o.Attribute("id") ?? "").ToList() ?? new()));
        if (when is null && procs.Count > 0)
        {
            var started = dl.Descendants("process").Select(p => (string?)p.Attribute("lasttranstarted")).Where(x => !string.IsNullOrEmpty(x)).Select(x => DateTime.TryParse(x, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var q) ? q : (DateTime?)null).Where(x => x is not null).Max();
            when = started;
        }
        // Same event read again -> same key, so it is stored once.
        var basis = (when?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) ?? "") + "|" + string.Join(";", procs.OrderBy(p => p.Spid).Select(p => $"{p.Spid}|{p.App}|{p.Statement}")) + "|" + string.Join(";", res.Select(r => $"{r.Kind}|{r.Object}|{r.Index}"));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(basis)))[..32];
        return new ParsedDeadlock(key, when, procs, res);
    }
}

// ------------------------------------------------------------------------------------------------------------ performance rules

public sealed record PerfIssue(string RuleId, string Scope, string Severity, string Title, string Summary, Dictionary<string, string> Observed, string Confidence = "High");

public static class PerformanceEvaluator
{
    /// <summary>The level reached by the most recent <paramref name="needed"/> values: all of them must be at or beyond the threshold. Fewer values than needed is never an alert.</summary>
    public static string SustainedLevel(IReadOnlyList<double> values, int needed, double warn, double crit, bool higherIsWorse = true)
    {
        if (needed < 1) needed = 1;
        if (values.Count < needed) return DbaSeverity.Info;
        var tail = values.Skip(values.Count - needed).ToList();
        bool Beyond(double v, double t) => higherIsWorse ? v >= t : v <= t;
        if (crit > 0 && tail.All(v => Beyond(v, crit))) return DbaSeverity.Critical;
        if (tail.All(v => Beyond(v, warn))) return DbaSeverity.Warning;
        return DbaSeverity.Info;
    }

    /// <summary>Expected page life expectancy in seconds for a buffer pool of this size: the often-quoted 300 s per 4 GB, never below 300. A guideline, not a rule of the engine.</summary>
    public static double ExpectedPle(double bufferPoolGb) => Math.Max(300, Math.Ceiling(bufferPoolGb / 4.0) * 300);

    public static PerfIssue? Cpu(IReadOnlyList<double> pct, PerformancePolicy p)
    {
        var lvl = SustainedLevel(pct, p.CpuSustainedSamples, p.CpuWarnPct, p.CpuCritPct);
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.PerfCpu, "", lvl, $"SQL Server CPU is high ({pct[^1]:0}%)",
            $"SQL Server process CPU stayed at or above {(lvl == DbaSeverity.Critical ? p.CpuCritPct : p.CpuWarnPct):0}% for the last {p.CpuSustainedSamples} samples.",
            new() { ["Latest"] = $"{pct[^1]:0}%", ["Samples above threshold"] = p.CpuSustainedSamples.ToString(CultureInfo.InvariantCulture), ["Warning at"] = $"{p.CpuWarnPct:0}%", ["Critical at"] = $"{p.CpuCritPct:0}%" });
    }

    public static PerfIssue? GrantsPending(IReadOnlyList<double> pending, PerformancePolicy p)
    {
        var lvl = SustainedLevel(pending, p.GrantsPendingSamples, 1, p.GrantsPendingCritical);
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.PerfMemoryGrants, "", lvl, $"Queries are waiting for a memory grant ({pending[^1]:0})",
            $"Memory grants were pending in the last {p.GrantsPendingSamples} samples: queries are queued because workspace memory is exhausted.",
            new() { ["Pending now"] = pending[^1].ToString("0", CultureInfo.InvariantCulture), ["Samples with pending grants"] = p.GrantsPendingSamples.ToString(CultureInfo.InvariantCulture) });
    }

    public static PerfIssue? PageLife(IReadOnlyList<double> ple, double bufferPoolGb, PerformancePolicy p)
    {
        if (!p.PleEnabled || bufferPoolGb <= 0) return null;
        var expected = ExpectedPle(bufferPoolGb);
        var lvl = SustainedLevel(ple, p.PleSustainedSamples, expected, expected / 3, higherIsWorse: false);
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.PerfPle, "", lvl == DbaSeverity.Critical ? DbaSeverity.Warning : lvl, $"Page life expectancy is low ({ple[^1]:0} s)",
            $"Page life expectancy stayed below the guideline of {expected:0} s for a {bufferPoolGb:0.#} GB buffer pool. This is a weak signal on its own: look at what is reading the data.",
            new() { ["Latest (s)"] = ple[^1].ToString("0", CultureInfo.InvariantCulture), ["Guideline (s)"] = expected.ToString("0", CultureInfo.InvariantCulture), ["Buffer pool (GB)"] = bufferPoolGb.ToString("0.#", CultureInfo.InvariantCulture) }, "Low");
    }

    /// <summary>Average file latency over an interval. Only judged when there was enough I/O to mean something.</summary>
    public static PerfIssue? IoLatency(string scope, bool isLog, IReadOnlyList<double> latencyMs, double latestOps, PerformancePolicy p)
    {
        if (latestOps < p.IoMinOperations) return null;
        var warn = isLog ? p.LogWriteWarnMs : p.DataReadWarnMs; var crit = isLog ? p.LogWriteCritMs : p.DataReadCritMs;
        var lvl = SustainedLevel(latencyMs, p.IoSustainedSamples, warn, crit);
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.PerfIo, scope, lvl, $"{(isLog ? "Log write" : "Data read")} latency is high on {scope} ({latencyMs[^1]:0} ms)",
            $"Average {(isLog ? "log write" : "data read")} latency stayed at or above {(lvl == DbaSeverity.Critical ? crit : warn):0} ms for {p.IoSustainedSamples} samples ({latestOps:0} operations in the latest interval).",
            new() { ["Latest (ms)"] = latencyMs[^1].ToString("0.0", CultureInfo.InvariantCulture), ["Operations in interval"] = latestOps.ToString("0", CultureInfo.InvariantCulture), ["Warning at (ms)"] = warn.ToString("0", CultureInfo.InvariantCulture), ["Critical at (ms)"] = crit.ToString("0", CultureInfo.InvariantCulture) });
    }

    public static PerfIssue? LogUsed(string database, double usedPct, string? reuseWait, PerformancePolicy p)
    {
        var lvl = usedPct >= p.LogUsedCritPct ? DbaSeverity.Critical : usedPct >= p.LogUsedWarnPct ? DbaSeverity.Warning : DbaSeverity.Info;
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.PerfLogFull, database, lvl, $"Transaction log of {database} is {usedPct:0}% used",
            $"The log is {usedPct:0}% full" + (string.IsNullOrEmpty(reuseWait) || reuseWait == "NOTHING" ? "." : $" and cannot be reused because it is waiting for: {reuseWait}."),
            new() { ["Used"] = $"{usedPct:0.0}%", ["Log reuse wait"] = reuseWait ?? "unknown", ["Warning at"] = $"{p.LogUsedWarnPct:0}%", ["Critical at"] = $"{p.LogUsedCritPct:0}%" });
    }

    public static PerfIssue? TempDb(double usedPct, PerformancePolicy p)
    {
        var lvl = usedPct >= p.TempDbCritPct ? DbaSeverity.Critical : usedPct >= p.TempDbWarnPct ? DbaSeverity.Warning : DbaSeverity.Info;
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.PerfTempDb, "tempdb", lvl, $"tempdb is {usedPct:0}% used", $"tempdb data files are {usedPct:0}% full of their allowed size.",
            new() { ["Used"] = $"{usedPct:0.0}%", ["Warning at"] = $"{p.TempDbWarnPct:0}%", ["Critical at"] = $"{p.TempDbCritPct:0}%" });
    }

    public static PerfIssue? ThreadPool(IReadOnlyList<double> threadpoolWaitMs, PerformancePolicy p)
    {
        var lvl = SustainedLevel(threadpoolWaitMs, p.ThreadPoolSamples, 1, 0);
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.PerfThreadPool, "", DbaSeverity.Critical, "Queries are waiting for a worker thread (THREADPOOL)",
            $"THREADPOOL waits occurred in each of the last {p.ThreadPoolSamples} samples ({threadpoolWaitMs[^1]:0} ms in the latest interval): the server ran out of worker threads, usually because of blocking or too many concurrent requests.",
            new() { ["Wait in latest interval (ms)"] = threadpoolWaitMs[^1].ToString("0", CultureInfo.InvariantCulture), ["Samples"] = p.ThreadPoolSamples.ToString(CultureInfo.InvariantCulture) });
    }

    public static PerfIssue? Blocking(IReadOnlyList<BlockingChain> chains, PerformancePolicy p)
    {
        var worst = chains.OrderByDescending(c => c.MaxWaitMs).FirstOrDefault();
        if (worst is null) return null;
        var sec = worst.MaxWaitMs / 1000.0;
        var lvl = sec >= p.BlockingCritSeconds ? DbaSeverity.Critical : sec >= p.BlockingWarnSeconds ? DbaSeverity.Warning : DbaSeverity.Info;
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.Blocking, "", lvl, $"Session {worst.Head.SessionId} is blocking {worst.BlockedCount} session(s) for {sec:0} s",
            $"Head blocker: session {worst.Head.SessionId}{(string.IsNullOrEmpty(worst.Head.Login) ? "" : $" ({worst.Head.Login})")}{(string.IsNullOrEmpty(worst.Head.Database) ? "" : $" in {worst.Head.Database}")}, status {worst.Head.Status ?? "unknown"}. The longest wait behind it is {sec:0} s.",
            new()
            {
                ["Head blocker session"] = worst.Head.SessionId.ToString(CultureInfo.InvariantCulture), ["Blocked sessions"] = worst.BlockedCount.ToString(CultureInfo.InvariantCulture), ["Longest wait (s)"] = sec.ToString("0", CultureInfo.InvariantCulture),
                ["Head status"] = worst.Head.Status ?? "", ["Head open transaction (s)"] = worst.Head.OpenTranSeconds?.ToString(CultureInfo.InvariantCulture) ?? "unknown", ["Chains"] = chains.Count.ToString(CultureInfo.InvariantCulture),
                ["Statement (sanitized)"] = worst.Head.Statement ?? ""
            });
    }

    public static PerfIssue? LongTransaction(int sessionId, string? login, string? database, int openSeconds, PerformancePolicy p)
    {
        var lvl = openSeconds >= p.LongTranCritSeconds ? DbaSeverity.Critical : openSeconds >= p.LongTranWarnSeconds ? DbaSeverity.Warning : DbaSeverity.Info;
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.LongTransaction, sessionId.ToString(CultureInfo.InvariantCulture), lvl, $"Session {sessionId} has had a transaction open for {openSeconds / 60} min",
            "An open transaction holds locks and stops the transaction log from being reused, even when the session is idle.",
            new() { ["Session"] = sessionId.ToString(CultureInfo.InvariantCulture), ["Login"] = login ?? "", ["Database"] = database ?? "", ["Open for (min)"] = (openSeconds / 60).ToString(CultureInfo.InvariantCulture) });
    }

    public static PerfIssue? Deadlocks(int countInWindow, int windowMinutes, PerformancePolicy p)
    {
        var perHour = countInWindow * 60.0 / Math.Max(1, windowMinutes);
        var lvl = perHour >= p.DeadlockCritPerHour ? DbaSeverity.Critical : perHour >= p.DeadlockWarnPerHour ? DbaSeverity.Warning : DbaSeverity.Info;
        if (lvl == DbaSeverity.Info) return null;
        return new PerfIssue(RuleIds.Deadlocks, "", lvl, $"{countInWindow} deadlock(s) in the last {windowMinutes} minutes", "Deadlocks make one of the competing sessions fail. A few are normal for busy systems; a pattern needs a code or index fix.",
            new() { ["Deadlocks in window"] = countInWindow.ToString(CultureInfo.InvariantCulture), ["Window (min)"] = windowMinutes.ToString(CultureInfo.InvariantCulture), ["Warning at (per hour)"] = p.DeadlockWarnPerHour.ToString("0", CultureInfo.InvariantCulture), ["Critical at (per hour)"] = p.DeadlockCritPerHour.ToString("0", CultureInfo.InvariantCulture) });
    }
}
