using System.Globalization;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Dba;

/// <summary>An advisory produced by a pure advisor. The evaluator turns it into a stored recommendation with the full contract. Scripts are for review only: nothing here is ever executed.</summary>
public sealed record Advice(string RuleId, string? Database, string? Object, string Key, string Severity, string Confidence, string Title, string Summary, double Score,
    Dictionary<string, string> Observed, List<string> Evidence, List<string> Inference, string? Script, List<string>? ExtraAlternatives = null, List<string>? ExtraRisks = null);

public static class Ident
{
    /// <summary>Bracket-quotes an identifier. Rejects control characters so a hostile object name can never break out of a generated script.</summary>
    public static string Q(string name)
    {
        if (name.Any(char.IsControl)) throw new ArgumentException("Identifier contains control characters.");
        return "[" + name.Replace("]", "]]") + "]";
    }
    public static string Qualified(string schema, string name) => Q(schema) + "." + Q(name);
    public static string Safe(string s, int max = 40) => new string(s.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray()) is { Length: > 0 } t ? (t.Length > max ? t[..max] : t) : "x";
}

// ------------------------------------------------------------------------------------------------------------ queries

public sealed record QuerySnap(string Hash, string? Database, long Exec, long CpuMs, long ElapsedMs, long Reads, long Writes, long Rows, DateTime? PlanCreatedUtc, DateTime? SqlStartUtc, DateTime CollectedUtc, string? Text);
public sealed record QueryDelta(string Hash, string? Database, long Exec, long CpuMs, long ElapsedMs, long Reads, long Writes, string? Text, int SkippedIntervals)
{
    public double AvgCpuMs => Exec == 0 ? 0 : (double)CpuMs / Exec;
    public double AvgElapsedMs => Exec == 0 ? 0 : (double)ElapsedMs / Exec;
    public double AvgReads => Exec == 0 ? 0 : (double)Reads / Exec;
}

public static class QueryAnalyzer
{
    /// <summary>
    /// Turns cumulative per-query counters into what happened between samples. If a counter went down (plan evicted or recompiled, cache cleared) or the server restarted,
    /// the interval is skipped unless the plan is new since the previous sample, in which case everything it has done happened inside the interval and is counted whole.
    /// </summary>
    public static List<QueryDelta> Deltas(IEnumerable<QuerySnap> samples)
    {
        var result = new List<QueryDelta>();
        foreach (var g in samples.GroupBy(s => (s.Hash, s.Database)))     // one statement in two databases (an Azure logical server) is two series
        {
            var ordered = g.OrderBy(s => s.CollectedUtc).ToList();
            long exec = 0, cpu = 0, ela = 0, reads = 0, writes = 0; var skipped = 0;
            for (var i = 1; i < ordered.Count; i++)
            {
                var prev = ordered[i - 1]; var cur = ordered[i];
                var restarted = prev.SqlStartUtc is { } a && cur.SqlStartUtc is { } b && Math.Abs((b - a).TotalSeconds) > 5;
                var decreased = cur.Exec < prev.Exec || cur.CpuMs < prev.CpuMs || cur.Reads < prev.Reads;
                if (restarted || decreased)
                {
                    if (cur.PlanCreatedUtc is { } pc && pc > prev.CollectedUtc) { exec += cur.Exec; cpu += cur.CpuMs; ela += cur.ElapsedMs; reads += cur.Reads; writes += cur.Writes; }
                    else skipped++;
                    continue;
                }
                exec += cur.Exec - prev.Exec; cpu += cur.CpuMs - prev.CpuMs; ela += cur.ElapsedMs - prev.ElapsedMs; reads += cur.Reads - prev.Reads; writes += cur.Writes - prev.Writes;
            }
            if (exec > 0 || cpu > 0 || reads > 0) { var last = ordered[^1]; result.Add(new QueryDelta(g.Key.Hash, last.Database, exec, cpu, ela, reads, writes, last.Text, skipped)); }
        }
        return result;
    }

    /// <summary>Dominant CPU consumer (an alert) and advisories for heavy-read and slow queries.</summary>
    public static (PerfIssue? Dominant, List<Advice> Advice) Analyze(IReadOnlyList<QueryDelta> deltas, PerformancePolicy p)
    {
        var totalCpu = deltas.Sum(d => d.CpuMs);
        PerfIssue? dominant = null;
        var advice = new List<Advice>();
        var top = deltas.OrderByDescending(d => d.CpuMs).FirstOrDefault();
        if (top is not null && totalCpu > 0)
        {
            var share = (double)top.CpuMs / totalCpu * 100;
            if (share >= p.QueryDominantSharePct && top.CpuMs / 1000.0 >= p.QueryMinCpuSeconds)
                dominant = new PerfIssue(RuleIds.QueryDominant, top.Hash, share >= 60 ? DbaSeverity.Warning : DbaSeverity.Info, $"One query used {share:0}% of the CPU in the last {p.QueryWindowMinutes} minutes",
                    $"Query {top.Hash} used {top.CpuMs / 1000.0:0} s of CPU ({share:0}% of everything measured) over {top.Exec:N0} executions, an average of {top.AvgCpuMs:0.0} ms each.",
                    new() { ["Query hash"] = top.Hash, ["Share of CPU"] = $"{share:0}%", ["CPU (s)"] = (top.CpuMs / 1000.0).ToString("0", CultureInfo.InvariantCulture), ["Executions"] = top.Exec.ToString(CultureInfo.InvariantCulture), ["Average CPU (ms)"] = top.AvgCpuMs.ToString("0.0", CultureInfo.InvariantCulture), ["Database"] = top.Database ?? "", ["Statement (sanitized)"] = top.Text ?? "" });
        }
        foreach (var d in deltas.Where(d => d.Exec >= p.QueryMinExecutions && d.AvgReads >= p.QueryHighReadsPerExecution).OrderByDescending(d => d.Reads).Take(10))
            advice.Add(new Advice(RuleIds.QueryReads, d.Database, d.Hash, $"{RuleIds.QueryReads}|{d.Database}|{d.Hash}", DbaSeverity.Info, "Medium", $"Query {d.Hash} reads {d.AvgReads:N0} pages per execution",
                $"Over the window it ran {d.Exec:N0} times and averaged {d.AvgReads:N0} logical reads and {d.AvgCpuMs:0.0} ms CPU per execution. High reads per execution usually mean a scan that an index or a rewritten predicate could avoid.",
                d.Reads, new() { ["Query hash"] = d.Hash, ["Executions"] = d.Exec.ToString(CultureInfo.InvariantCulture), ["Average logical reads"] = d.AvgReads.ToString("N0", CultureInfo.InvariantCulture), ["Average CPU (ms)"] = d.AvgCpuMs.ToString("0.0", CultureInfo.InvariantCulture), ["Statement (sanitized)"] = d.Text ?? "" },
                new() { $"Measured from query statistics deltas over {p.QueryWindowMinutes} minutes." }, new() { "The plan was not examined: whether an index would help depends on the predicates and on existing indexes." }, null));
        foreach (var d in deltas.Where(d => d.Exec >= p.QueryMinExecutions && d.AvgElapsedMs / 1000.0 >= p.QuerySlowAvgSeconds).OrderByDescending(d => d.ElapsedMs).Take(10))
            advice.Add(new Advice(RuleIds.QuerySlow, d.Database, d.Hash, $"{RuleIds.QuerySlow}|{d.Database}|{d.Hash}", DbaSeverity.Info, "Medium", $"Query {d.Hash} averages {d.AvgElapsedMs / 1000.0:0.0} s per execution",
                $"Over the window it ran {d.Exec:N0} times with an average elapsed time of {d.AvgElapsedMs / 1000.0:0.0} s but only {d.AvgCpuMs / 1000.0:0.0} s of CPU. A large gap between elapsed and CPU time points to waiting (locks, I/O, memory grants) rather than computing.",
                d.ElapsedMs, new() { ["Query hash"] = d.Hash, ["Executions"] = d.Exec.ToString(CultureInfo.InvariantCulture), ["Average elapsed (s)"] = (d.AvgElapsedMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture), ["Average CPU (s)"] = (d.AvgCpuMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture), ["Statement (sanitized)"] = d.Text ?? "" },
                new() { $"Measured from query statistics deltas over {p.QueryWindowMinutes} minutes." }, new() { d.AvgElapsedMs > d.AvgCpuMs * 3 ? "Elapsed time is more than three times CPU time, which suggests waiting; check blocking and waits at the same time." : "Elapsed and CPU time are close, which suggests the query is computing, not waiting." }, null));
        return (dominant, advice);
    }
}

// ------------------------------------------------------------------------------------------------------------ indexes

public sealed record MissingIndexRow(string Database, string Schema, string Table, string? EqualityColumns, string? InequalityColumns, string? IncludedColumns, long UserSeeks, long UserScans, double AvgTotalUserCost, double AvgUserImpact, DateTime? LastUserSeekUtc);
public sealed record IndexDef(string Database, string Schema, string Table, string Index, IReadOnlyList<string> Keys, IReadOnlyList<string> Included, bool IsUnique, bool IsPrimaryKey, bool IsUniqueConstraint, bool IsDisabled, bool IsClustered, string? Filter, string Type, double SizeMb, long Rows);
public sealed record IndexUsageRow(string Database, string Schema, string Table, string Index, long Seeks, long Scans, long Lookups, long Updates);
public sealed record IndexFragRow(string Database, string Schema, string Table, string Index, long Pages, double FragPct);
public sealed record StatRow(string Database, string Schema, string Table, string Stat, long Rows, long Modifications, DateTime? LastUpdatedUtc, bool AutoUpdateStatsOn);

public static class IndexAdvisor
{
    private static readonly string[] OnlineNote = { "ONLINE = ON needs Enterprise edition (or Azure SQL); omit it on other editions." };

    private static List<string> Cols(string? list) => string.IsNullOrWhiteSpace(list) ? new() : list.Split(',').Select(c => c.Trim()).Where(c => c.Length > 0).ToList();

    public static List<Advice> Missing(IEnumerable<MissingIndexRow> rows, IReadOnlyCollection<IndexDef> existing, double uptimeDays, PerformancePolicy p)
    {
        var list = new List<Advice>();
        foreach (var r in rows)
        {
            var uses = r.UserSeeks + r.UserScans;
            var score = r.AvgTotalUserCost * r.AvgUserImpact * uses;
            if (uses < p.MissingIndexMinUses || score < p.MissingIndexMinScore) continue;
            var eq = Cols(r.EqualityColumns); var ineq = Cols(r.InequalityColumns); var inc = Cols(r.IncludedColumns);
            if (eq.Count + ineq.Count == 0 || eq.Count + ineq.Count > 16 || inc.Count > 16) continue;
            var keys = eq.Concat(ineq).ToList();
            var rawName = "IX_" + Ident.Safe(r.Table) + "_" + string.Join("_", keys.Select(k => Ident.Safe(k.Trim('[', ']'), 20)));
            var name = rawName.Length > 128 ? rawName[..128] : rawName;
            var script = $"-- Review first. Check the existing indexes on {Ident.Qualified(r.Schema, r.Table)} and whether an existing index can be extended instead.\n" +
                         $"CREATE NONCLUSTERED INDEX {Ident.Q(name)} ON {Ident.Qualified(r.Schema, r.Table)} ({string.Join(", ", keys)})" + (inc.Count > 0 ? $" INCLUDE ({string.Join(", ", inc)})" : "") + ";";
            var overlapping = existing.Where(i => i.Database == r.Database && i.Schema == r.Schema && i.Table == r.Table && !i.IsDisabled && i.Filter is null && i.Keys.Count >= eq.Count && eq.Count > 0 &&
                eq.Select(e => e.Trim('[', ']')).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(i.Keys.Take(eq.Count).Select(k => k.Trim('[', ']')))).ToList();
            var alt = new List<string>();
            if (overlapping.Count > 0) alt.Add($"An existing index already starts with the same leading columns ({string.Join(", ", overlapping.Select(i => i.Index))}): extending it may be cheaper than adding another.");
            var conf = uptimeDays >= 7 && overlapping.Count == 0 ? "Medium" : "Low";
            list.Add(new Advice(RuleIds.IndexMissing, r.Database, $"{r.Schema}.{r.Table}", $"{RuleIds.IndexMissing}|{r.Database}|{r.Schema}.{r.Table}|{string.Join(",", keys)}|{string.Join(",", inc)}", DbaSeverity.Info, conf,
                $"Missing index on {r.Schema}.{r.Table} ({string.Join(", ", keys)})",
                $"SQL Server asked for this index {uses:N0} times (estimated average improvement {r.AvgUserImpact:0}% of a query cost of {r.AvgTotalUserCost:0.0}). Score {score:N0}.",
                score, new()
                {
                    ["Database"] = r.Database, ["Table"] = $"{r.Schema}.{r.Table}", ["Key columns"] = string.Join(", ", keys), ["Included columns"] = string.Join(", ", inc), ["Seeks + scans that wanted it"] = uses.ToString("N0", CultureInfo.InvariantCulture),
                    ["Average estimated improvement"] = $"{r.AvgUserImpact:0}%", ["Score"] = score.ToString("N0", CultureInfo.InvariantCulture), ["Statistics cover (days)"] = uptimeDays.ToString("0.0", CultureInfo.InvariantCulture)
                },
                new() { "Source: the missing-index DMVs. They are cleared at every restart and keep at most 500 groups." },
                new() { "The DMVs do not look at your existing indexes, and the estimated improvement is the optimizer's guess, not a measurement.", "Several similar requests may be better served by one wider index." }, script, alt, new List<string> { "Every index adds write cost and storage.", "A new index changes plans for other queries too: test it on a copy first." }.Concat(OnlineNote).ToList()));
        }
        return list;
    }

    public static List<Advice> Unused(IEnumerable<IndexDef> defs, IReadOnlyCollection<IndexUsageRow> usage, double uptimeDays, PerformancePolicy p)
    {
        var list = new List<Advice>();
        if (uptimeDays < p.UnusedIndexMinUptimeDays) return list;   // too little history to call anything unused
        var u = usage.ToDictionary(x => (x.Database, x.Schema, x.Table, x.Index));
        foreach (var d in defs)
        {
            if (d.IsPrimaryKey || d.IsUniqueConstraint || d.IsUnique || d.IsDisabled || d.IsClustered || d.Type.Contains("COLUMNSTORE", StringComparison.OrdinalIgnoreCase) || d.SizeMb < p.UnusedIndexMinSizeMb) continue;
            var use = u.GetValueOrDefault((d.Database, d.Schema, d.Table, d.Index));
            var reads = (use?.Seeks ?? 0) + (use?.Scans ?? 0) + (use?.Lookups ?? 0);
            var updates = use?.Updates ?? 0;
            if (reads > 0 || updates < p.UnusedIndexMinUpdates) continue;
            list.Add(new Advice(RuleIds.IndexUnused, d.Database, $"{d.Schema}.{d.Table}.{d.Index}", $"{RuleIds.IndexUnused}|{d.Database}|{d.Schema}.{d.Table}.{d.Index}", DbaSeverity.Info, uptimeDays >= 30 ? "Medium" : "Low",
                $"Index {d.Index} on {d.Schema}.{d.Table} has not been read",
                $"No seeks, scans or lookups in {uptimeDays:0} days, but {updates:N0} writes to maintain it. It takes {d.SizeMb:N0} MB.",
                updates * Math.Max(1, d.SizeMb), new() { ["Database"] = d.Database, ["Index"] = $"{d.Schema}.{d.Table}.{d.Index}", ["Reads"] = "0", ["Writes (maintenance)"] = updates.ToString("N0", CultureInfo.InvariantCulture), ["Size (MB)"] = d.SizeMb.ToString("N0", CultureInfo.InvariantCulture), ["Statistics cover (days)"] = uptimeDays.ToString("0.0", CultureInfo.InvariantCulture) },
                new() { "Source: sys.dm_db_index_usage_stats, cleared at every restart." }, new() { "A quarterly, yearly or month-end report may use it and not have run in the observed period.", "The index may be needed to enforce nothing but to serve a rare, important query." },
                $"-- Review first. Disable before dropping, so it can be brought back without knowing its definition:\nALTER INDEX {Ident.Q(d.Index)} ON {Ident.Qualified(d.Schema, d.Table)} DISABLE;\n-- To bring it back:\n-- ALTER INDEX {Ident.Q(d.Index)} ON {Ident.Qualified(d.Schema, d.Table)} REBUILD;",
                new() { "Leave it, and review again after a full business cycle (month-end or year-end)." }, new() { "A report that needs it will become slow until it is rebuilt." }));
        }
        return list;
    }

    public static List<Advice> Duplicates(IEnumerable<IndexDef> defs)
    {
        var list = new List<Advice>();
        foreach (var g in defs.Where(d => !d.IsDisabled && d.Type is "NONCLUSTERED" or "CLUSTERED").GroupBy(d => (d.Database, d.Schema, d.Table)))
        {
            var items = g.ToList();
            foreach (var a in items.Where(x => !x.IsPrimaryKey && !x.IsUniqueConstraint && !x.IsClustered))
            {
                foreach (var b in items.Where(x => x != a))
                {
                    var sameFilter = string.Equals(a.Filter, b.Filter, StringComparison.OrdinalIgnoreCase);
                    var exact = a.Keys.SequenceEqual(b.Keys, StringComparer.OrdinalIgnoreCase) && a.Included.OrderBy(x => x).SequenceEqual(b.Included.OrderBy(x => x), StringComparer.OrdinalIgnoreCase) && a.IsUnique == b.IsUnique && sameFilter;
                    var prefix = !exact && !a.IsUnique && sameFilter && a.Keys.Count < b.Keys.Count && a.Keys.SequenceEqual(b.Keys.Take(a.Keys.Count), StringComparer.OrdinalIgnoreCase) && a.Included.All(i => b.Keys.Concat(b.Included).Contains(i, StringComparer.OrdinalIgnoreCase));
                    if (!exact && !prefix) continue;
                    // Report each exact pair once: the index with the later name is the suggested drop (an index backing a key or clustered index is always the one kept).
                    if (exact && !(b.IsPrimaryKey || b.IsUniqueConstraint || b.IsClustered) && string.CompareOrdinal(a.Index, b.Index) < 0) continue;
                    list.Add(new Advice(RuleIds.IndexDuplicate, a.Database, $"{a.Schema}.{a.Table}.{a.Index}", $"{RuleIds.IndexDuplicate}|{a.Database}|{a.Schema}.{a.Table}.{a.Index}|{b.Index}", DbaSeverity.Info, exact ? "High" : "Medium",
                        exact ? $"Index {a.Index} duplicates {b.Index} on {a.Schema}.{a.Table}" : $"Index {a.Index} is covered by {b.Index} on {a.Schema}.{a.Table}",
                        exact ? $"{a.Index} and {b.Index} have the same key columns, included columns and filter. One of them only adds write cost and storage." : $"The keys of {a.Index} ({string.Join(", ", a.Keys)}) are the leading keys of {b.Index} ({string.Join(", ", b.Keys)}), so queries that use {a.Index} can usually use {b.Index}.",
                        a.SizeMb, new() { ["Database"] = a.Database, ["Redundant index"] = a.Index, ["Kept index"] = b.Index, ["Redundant keys"] = string.Join(", ", a.Keys), ["Kept keys"] = string.Join(", ", b.Keys), ["Size (MB)"] = a.SizeMb.ToString("N0", CultureInfo.InvariantCulture) },
                        new() { "Source: index definitions from sys.indexes and sys.index_columns." }, new() { exact ? "Query hints may refer to either index by name." : "A narrower index can be cheaper to scan than a wide one for queries that need only its columns." },
                        $"-- Review first (check for index hints that name it):\nALTER INDEX {Ident.Q(a.Index)} ON {Ident.Qualified(a.Schema, a.Table)} DISABLE;\n-- To bring it back:\n-- ALTER INDEX {Ident.Q(a.Index)} ON {Ident.Qualified(a.Schema, a.Table)} REBUILD;"));
                    break;
                }
            }
        }
        return list;
    }

    public static List<Advice> Fragmentation(IEnumerable<IndexFragRow> rows, PerformancePolicy p)
    {
        var list = new List<Advice>();
        foreach (var r in rows.Where(r => r.Pages >= p.FragmentationMinPages && r.FragPct >= p.FragmentationReorganizePct))
        {
            var rebuild = r.FragPct >= p.FragmentationRebuildPct;
            var stmt = rebuild ? "REBUILD" : "REORGANIZE";
            list.Add(new Advice(RuleIds.IndexFragmentation, r.Database, $"{r.Schema}.{r.Table}.{r.Index}", $"{RuleIds.IndexFragmentation}|{r.Database}|{r.Schema}.{r.Table}.{r.Index}", DbaSeverity.Info, "Low",
                $"Index {r.Index} on {r.Schema}.{r.Table} is {r.FragPct:0}% fragmented", $"{r.Pages:N0} pages, {r.FragPct:0}% logical fragmentation. Microsoft's guidance is to reorganize between {p.FragmentationReorganizePct:0}% and {p.FragmentationRebuildPct:0}% and rebuild above that. On flash storage fragmentation often matters little.",
                r.Pages * r.FragPct / 100, new() { ["Database"] = r.Database, ["Index"] = $"{r.Schema}.{r.Table}.{r.Index}", ["Pages"] = r.Pages.ToString("N0", CultureInfo.InvariantCulture), ["Fragmentation"] = $"{r.FragPct:0.0}%" },
                new() { "Source: sys.dm_db_index_physical_stats in LIMITED mode, indexes of at least " + p.FragmentationMinPages + " pages only." }, new() { "Whether fragmentation hurts depends on the storage and on whether queries scan ranges." },
                $"-- Review first. {stmt} takes locks and generates log; schedule it in a quiet period.\nALTER INDEX {Ident.Q(r.Index)} ON {Ident.Qualified(r.Schema, r.Table)} {stmt};", new() { "Do nothing: fragmentation on SSD storage rarely changes query time." }, new() { "REBUILD is offline unless ONLINE = ON is available and uses log and tempdb space." }));
        }
        return list;
    }

    public static List<Advice> Statistics(IEnumerable<StatRow> rows, DateTime nowUtc, PerformancePolicy p)
    {
        var list = new List<Advice>();
        foreach (var r in rows.Where(r => r.Rows >= p.StatsMinRows))
        {
            var pct = (double)r.Modifications / Math.Max(1, r.Rows) * 100;
            var age = r.LastUpdatedUtc is null ? double.MaxValue : (nowUtc - r.LastUpdatedUtc.Value).TotalDays;
            if (pct < p.StatsModificationPct || age < p.StatsStaleDays) continue;
            list.Add(new Advice(RuleIds.StatsStale, r.Database, $"{r.Schema}.{r.Table}.{r.Stat}", $"{RuleIds.StatsStale}|{r.Database}|{r.Schema}.{r.Table}.{r.Stat}", DbaSeverity.Info, r.AutoUpdateStatsOn ? "Low" : "Medium",
                $"Statistics {r.Stat} on {r.Schema}.{r.Table} are out of date",
                $"{r.Modifications:N0} of {r.Rows:N0} rows ({pct:0}%) changed since the statistics were last updated" + (r.LastUpdatedUtc is null ? " (never)." : $" {age:0} days ago.") + (r.AutoUpdateStatsOn ? " Automatic update is on and will run when a query needs them, so this matters mainly for plans that were already compiled." : " Automatic update is OFF for this database."),
                pct * Math.Log10(Math.Max(10, r.Rows)), new() { ["Database"] = r.Database, ["Statistics"] = $"{r.Schema}.{r.Table}.{r.Stat}", ["Rows"] = r.Rows.ToString("N0", CultureInfo.InvariantCulture), ["Modified rows"] = r.Modifications.ToString("N0", CultureInfo.InvariantCulture), ["Modified"] = $"{pct:0}%", ["Last updated (UTC)"] = r.LastUpdatedUtc?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "never", ["Automatic update"] = r.AutoUpdateStatsOn ? "on" : "off" },
                new() { "Source: sys.dm_db_stats_properties." }, new() { "Out-of-date statistics can produce poor plans, but an up-to-date histogram on skewed data can still mislead the optimizer." },
                $"-- Review first. Updating statistics can cause plans to recompile.\nUPDATE STATISTICS {Ident.Qualified(r.Schema, r.Table)} ({Ident.Q(r.Stat)});", new() { "Switch on AUTO_UPDATE_STATISTICS (and consider ASYNC) instead of updating by hand.", "Use a scheduled maintenance solution that updates only modified statistics." }, new() { "Plans that used the old statistics are recompiled and may change, better or worse." }));
        }
        return list;
    }
}

// ------------------------------------------------------------------------------------------------------------ configuration

public sealed record ServerConfig(long MaxServerMemoryMb, long MinServerMemoryMb, int MaxDop, int CostThreshold, bool OptimizeAdHoc, int Cpus, int Schedulers, int NumaNodes, long PhysicalMemoryMb);
public sealed record DatabaseOptions(string Name, bool IsSystem, string State, bool AutoClose, bool AutoShrink, string PageVerify, bool AutoCreateStats, bool AutoUpdateStats, int CompatLevel, bool Rcsi, bool QueryStoreOn, bool IsReadOnly);

public static class ConfigAdvisor
{
    /// <summary>A common starting point for max server memory: leave 1 GB for the OS plus 1 GB per 4 GB up to 16 GB and 1 GB per 8 GB above that. A guideline from practice, not a Microsoft rule.</summary>
    public static long SuggestedMaxMemoryMb(long physicalMb)
    {
        var gb = physicalMb / 1024.0; double reserve;
        reserve = 1 + Math.Min(gb, 16) / 4 + Math.Max(0, gb - 16) / 8;
        return (long)Math.Max(1024, Math.Floor((gb - reserve) * 1024));
    }

    /// <summary>Microsoft's guidance: on a single NUMA node with 8 or fewer logical processors, MAXDOP up to the number of processors; above 8, 8. With several NUMA nodes, no more than the processors of one node, and never above 8.</summary>
    public static int SuggestedMaxDop(int cpus, int numaNodes)
    {
        var perNode = Math.Max(1, cpus / Math.Max(1, numaNodes));
        return Math.Min(8, perNode);
    }

    public static List<Advice> Server(ServerConfig c, bool isManagedInstance)
    {
        var list = new List<Advice>();
        if (!isManagedInstance && c.PhysicalMemoryMb > 0 && c.MaxServerMemoryMb >= 2147483647)
        {
            var s = SuggestedMaxMemoryMb(c.PhysicalMemoryMb);
            list.Add(new Advice(RuleIds.ConfigMemory, null, "max server memory", RuleIds.ConfigMemory, DbaSeverity.Warning, "Medium", "Max server memory is not limited",
                $"SQL Server may use all {c.PhysicalMemoryMb / 1024.0:0.#} GB of the machine's memory and starve the operating system. A common starting point is {s / 1024.0:0.#} GB.",
                1000, new() { ["Max server memory (MB)"] = "2147483647 (default, unlimited)", ["Physical memory (MB)"] = c.PhysicalMemoryMb.ToString("N0", CultureInfo.InvariantCulture), ["Suggested starting point (MB)"] = s.ToString("N0", CultureInfo.InvariantCulture) },
                new() { "Source: sys.configurations and sys.dm_os_sys_info." }, new() { "The suggested value is a guideline: leave more if other services (Reporting Services, Analysis Services, antivirus, other instances) share the machine." },
                $"-- Review first. Takes effect immediately, no restart.\nEXEC sys.sp_configure N'show advanced options', 1; RECONFIGURE;\nEXEC sys.sp_configure N'max server memory (MB)', {s}; RECONFIGURE;\n-- Roll back:\n-- EXEC sys.sp_configure N'max server memory (MB)', 2147483647; RECONFIGURE;", new() { "Leave it unlimited on a dedicated server with nothing else installed and monitor the OS memory instead." }, new() { "Too low a value starves SQL Server of buffer pool memory." }));
        }
        if (c.MaxDop == 0 && c.Cpus > 8)
        {
            var d = SuggestedMaxDop(c.Cpus, c.NumaNodes);
            list.Add(new Advice(RuleIds.ConfigMaxDop, null, "max degree of parallelism", RuleIds.ConfigMaxDop, DbaSeverity.Info, "High", "Max degree of parallelism is 0 on a machine with more than 8 processors",
                $"With MAXDOP 0 one query can use all {c.Cpus} logical processors. Microsoft recommends no more than 8 (and no more than the processors of one NUMA node). Suggested: {d}.",
                100, new() { ["MAXDOP"] = "0", ["Logical processors"] = c.Cpus.ToString(CultureInfo.InvariantCulture), ["NUMA nodes"] = c.NumaNodes.ToString(CultureInfo.InvariantCulture), ["Suggested"] = d.ToString(CultureInfo.InvariantCulture) },
                new() { "Source: sys.configurations and sys.dm_os_sys_info; Microsoft guidance for configuring max degree of parallelism." }, new() { "Specific workloads (large data warehouse scans) may do better with a different value." },
                $"-- Review first.\nEXEC sys.sp_configure N'show advanced options', 1; RECONFIGURE;\nEXEC sys.sp_configure N'max degree of parallelism', {d}; RECONFIGURE;\n-- Roll back:\n-- EXEC sys.sp_configure N'max degree of parallelism', 0; RECONFIGURE;", new() { "Set MAXDOP per database with ALTER DATABASE SCOPED CONFIGURATION instead of server-wide." }, new() { "Large single queries may run slower with fewer processors." }));
        }
        if (c.CostThreshold == 5)
            list.Add(new Advice(RuleIds.ConfigCostThreshold, null, "cost threshold for parallelism", RuleIds.ConfigCostThreshold, DbaSeverity.Info, "Low", "Cost threshold for parallelism is still the default of 5",
                "The default of 5 dates from the 1990s, so even small queries get parallel plans. Many administrators raise it to 25-50 as a starting point and measure.",
                10, new() { ["Cost threshold for parallelism"] = "5 (default)", ["Common starting point"] = "50" },
                new() { "Source: sys.configurations." }, new() { "The right value depends on the workload; this is a starting point to test, not a measured need." },
                "-- Review first, and measure before and after.\nEXEC sys.sp_configure N'show advanced options', 1; RECONFIGURE;\nEXEC sys.sp_configure N'cost threshold for parallelism', 50; RECONFIGURE;\n-- Roll back:\n-- EXEC sys.sp_configure N'cost threshold for parallelism', 5; RECONFIGURE;", new() { "Leave it if CPU is low and queries are fast." }, new() { "Queries that benefited from parallelism at a low cost may slow down." }));
        return list;
    }

    public static List<Advice> Databases(IEnumerable<DatabaseOptions> dbs, int serverCompatMax)
    {
        var list = new List<Advice>();
        foreach (var d in dbs.Where(d => !d.IsSystem && d.State == "ONLINE" && !d.IsReadOnly))
        {
            void Add(string what, string why, string alter, string undo, string conf = "High", string sev = DbaSeverity.Info) =>
                list.Add(new Advice(RuleIds.ConfigDatabase, d.Name, what, $"{RuleIds.ConfigDatabase}|{d.Name}|{what}", sev, conf, $"{what} on {d.Name}", why, 50, new() { ["Database"] = d.Name, ["Setting"] = what },
                    new() { "Source: sys.databases." }, new(), $"-- Review first.\n{alter}\n-- Roll back:\n-- {undo}", null, null));
            if (d.AutoShrink) Add("AUTO_SHRINK is ON", "Auto-shrink repeatedly shrinks and regrows files, fragmenting indexes and wasting I/O. Almost never wanted.", $"ALTER DATABASE {Ident.Q(d.Name)} SET AUTO_SHRINK OFF;", $"ALTER DATABASE {Ident.Q(d.Name)} SET AUTO_SHRINK ON;", sev: DbaSeverity.Warning);
            if (d.AutoClose) Add("AUTO_CLOSE is ON", "Auto-close shuts the database down when the last connection leaves and reopens it for the next one, which is slow and clears caches.", $"ALTER DATABASE {Ident.Q(d.Name)} SET AUTO_CLOSE OFF;", $"ALTER DATABASE {Ident.Q(d.Name)} SET AUTO_CLOSE ON;", sev: DbaSeverity.Warning);
            if (!string.Equals(d.PageVerify, "CHECKSUM", StringComparison.OrdinalIgnoreCase)) Add($"PAGE_VERIFY is {d.PageVerify}", "CHECKSUM detects storage corruption when a page is read. Other settings can let corruption pass unnoticed.", $"ALTER DATABASE {Ident.Q(d.Name)} SET PAGE_VERIFY CHECKSUM;", $"ALTER DATABASE {Ident.Q(d.Name)} SET PAGE_VERIFY {d.PageVerify};", sev: DbaSeverity.Warning);
            if (!d.AutoCreateStats) Add("AUTO_CREATE_STATISTICS is OFF", "Without automatic statistics the optimizer guesses row counts for columns nobody created statistics on.", $"ALTER DATABASE {Ident.Q(d.Name)} SET AUTO_CREATE_STATISTICS ON;", $"ALTER DATABASE {Ident.Q(d.Name)} SET AUTO_CREATE_STATISTICS OFF;", "Medium");
            if (!d.AutoUpdateStats) Add("AUTO_UPDATE_STATISTICS is OFF", "Statistics are never refreshed automatically, so plans degrade as data changes unless a maintenance job updates them.", $"ALTER DATABASE {Ident.Q(d.Name)} SET AUTO_UPDATE_STATISTICS ON;", $"ALTER DATABASE {Ident.Q(d.Name)} SET AUTO_UPDATE_STATISTICS OFF;", "Medium");
            if (serverCompatMax > 0 && d.CompatLevel > 0 && d.CompatLevel < serverCompatMax - 30) Add($"Compatibility level {d.CompatLevel} is old", $"The server supports {serverCompatMax}. Older levels miss optimizer improvements, but raising it changes query plans, so test first.", $"ALTER DATABASE {Ident.Q(d.Name)} SET COMPATIBILITY_LEVEL = {serverCompatMax};", $"ALTER DATABASE {Ident.Q(d.Name)} SET COMPATIBILITY_LEVEL = {d.CompatLevel};", "Low");
        }
        return list;
    }
}
