using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace ReportScheduler.Services.Profiler;

/// <summary>A rule of the deterministic diagnostics engine. <see cref="Fix"/>: "auto" = an AST transformation exists (applied only when its preconditions hold), "manual" = needs a developer, "none" = information.</summary>
public sealed record SpRule(string Id, int Version, string Category, string Title, string Detects, string Fix, string Evidence);

public static class SpRuleCatalog
{
    public const string EngineVersion = "spdiag-1.0";

    public static readonly SpRule[] All =
    {
        new("SPD001", 1, "Contract", "SET NOCOUNT ON missing", "The body never sets NOCOUNT ON, so every statement sends a row-count message to the client.", "auto", "definition"),
        new("SPD002", 1, "Sargability", "Function on a column in a predicate", "A column wrapped in a function or expression in WHERE/ON (YEAR(col) = @y, ISNULL(col, ..) = .., col + 1 = ..). Index seeks on that column are not possible.", "auto", "definition"),
        new("SPD003", 1, "Sargability", "Leading wildcard LIKE", "LIKE pattern that starts with % (literal or '%' + @p).", "manual", "definition"),
        new("SPD004", 1, "Types", "Implicit conversion on a column", "A column compared with a parameter/variable of a higher-precedence type (varchar column = nvarchar parameter, varchar column = int).", "manual", "definition + metadata"),
        new("SPD005", 1, "Security", "Dynamic SQL built from parameters", "EXEC(@sql) / sp_executesql with text concatenated from procedure parameters without QUOTENAME or parameterisation.", "manual", "definition"),
        new("SPD006", 1, "Transactions", "Transaction imbalance", "BEGIN TRAN without COMMIT, or without TRY/CATCH or XACT_ABORT, so an error can leave a transaction open.", "manual", "definition"),
        new("SPD007", 1, "Error handling", "Error swallowed in CATCH", "A CATCH block that neither re-throws (THROW/RAISERROR) nor returns or records the error.", "manual", "definition"),
        new("SPD008", 1, "Parameter sensitivity", "Catch-all predicate", "(col = @p OR @p IS NULL): one cached plan serves very different parameter values.", "manual", "definition"),
        new("SPD009", 1, "Contract", "SELECT * in a result", "The result shape follows the table; adding a column changes the procedure's result contract.", "none", "definition"),
        new("SPD010", 1, "Style", "Cursor", "A cursor; often fine for small sets, slow for large ones.", "none", "definition"),
        new("SPD011", 1, "Contract", "OUTPUT parameter never assigned", "A parameter declared OUTPUT that the body never assigns.", "manual", "definition"),
        new("SPD012", 1, "Performance", "Scalar user function in a predicate", "A schema-qualified scalar function in WHERE runs per row unless SQL Server inlines it.", "none", "definition"),
        new("SPM001", 1, "Indexes", "Overlapping indexes", "Two indexes on a referenced table where one's keys are a left prefix of the other's.", "manual", "metadata"),
        new("SPM002", 1, "Indexes", "Missing-index suggestion", "The optimizer's missing-index DMV suggests an index on a referenced table (a hint, never applied automatically).", "manual", "aggregated: missing-index DMV"),
        new("SPM003", 1, "Statistics", "Stale statistics", "Statistics on a referenced table with many modifications since the last update.", "manual", "metadata"),
        new("SPE001", 1, "Execution", "Expensive statement", "One statement accounts for most of the procedure's CPU or reads.", "manual", "captured or aggregated"),
        new("SPE002", 1, "Execution", "Failed executions", "Captured executions that failed, with error numbers.", "manual", "captured"),
        new("SPE003", 1, "Execution", "Cancelled or timed-out executions", "Captured executions cancelled by the client (attention) or reported as timed out.", "manual", "captured"),
        new("SPE004", 1, "Parameter sensitivity", "High duration variance", "p95 duration far above the median across captured executions.", "manual", "captured"),
        new("SPE005", 1, "Waits", "Duration far above CPU", "Executions spend most of their time waiting (blocking, I/O, network), not computing.", "manual", "captured"),
        new("SPE006", 1, "Entity", "Repeated identical calls (N+1)", "The same procedure or query fingerprint called many times in one correlated application request.", "manual", "captured (instrumented correlation)"),
        new("SPA001", 1, "Memory", "Spills to tempdb", "Statements of this procedure reported sort/hash spills (plan cache totals).", "manual", "aggregated: plan cache"),
        new("SPA002", 1, "Memory", "Excessive memory grant", "Granted memory far above the memory used.", "manual", "aggregated: plan cache"),
        new("SPA003", 1, "Plans", "Plan regression", "Query Store holds plans of one query whose average durations differ widely.", "manual", "aggregated: Query Store"),
        new("SPA004", 1, "Concurrency", "Deadlocks", "Deadlock reports in system_health that name this procedure.", "manual", "system_health (read-only)"),
    };

    public static SpRule Get(string id) => All.First(r => r.Id == id);

    public static string ToMarkdown()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# SP Diagnostics rule catalog");
        sb.AppendLine();
        sb.AppendLine($"Engine `{EngineVersion}`. Generated from `Services/Profiler/SpRules.cs` (`VISHAI_WRITE_DOCS=1 dotnet test --filter ProfilerDocsTests`). Deterministic rules only: no AI, no network.");
        sb.AppendLine();
        sb.AppendLine("Fix: **auto** = an AST-based candidate is generated when the rule's preconditions hold (otherwise the finding is marked Manual Fix Required); **manual** = a developer writes the candidate; **none** = information only.");
        sb.AppendLine();
        sb.AppendLine("| Rule | Version | Category | Title | Detects | Evidence | Fix |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var r in All) sb.AppendLine($"| {r.Id} | {r.Version} | {r.Category} | {r.Title} | {r.Detects} | {r.Evidence} | {r.Fix} |");
        sb.AppendLine();
        sb.AppendLine("Not evaluated: cardinality-estimate discrepancies (they need actual execution plans, which the profiler does not capture in production).");
        return sb.ToString();
    }
}

public sealed class FindingDraft
{
    public string RuleId { get; set; } = "";
    public int RuleVersion { get; set; } = 1;
    public string Severity { get; set; } = "Low";
    public string Confidence { get; set; } = "Hypothesis";
    public string Title { get; set; } = "";
    public string Evidence { get; set; } = "";
    public string EvidenceKind { get; set; } = "definition (parsed)";
    public int? Line { get; set; }
    public int? Col { get; set; }
    public string Recommendation { get; set; } = "";
    public string Tradeoffs { get; set; } = "";
    public string Validation { get; set; } = "";
    public string FixSupport { get; set; } = "none";
}

public sealed record IndexInfo(string Table, string Name, string[] Keys, string[] Includes, bool Unique, bool Primary, bool Disabled);
public sealed record StatInfo(string Table, string Name, long Rows, long Modifications, DateTime? LastUpdated);
public sealed record MissingIndexInfo(string Table, string Equality, string Inequality, string Include, double Impact, long Seeks);
public sealed record CachedStatement(int OffsetStart, int OffsetEnd, string Text, long Executions, long WorkerUs, long Reads, long Spills, long MaxGrantKb, long MaxUsedGrantKb);
public sealed record QsPlan(long QueryId, long PlanId, double AvgDurationUs, long Executions, string Text);
public sealed record CapturedCall(DateTime Utc, string Status, long? DurationUs, long? CpuUs, long? Reads, string? Correlation, string? Fingerprint, string? Error, string MetricBasis);
public sealed record CapturedStatement(int OffsetStart, int Line, string Text, long CpuUs, long Reads, long DurationUs);

/// <summary>Everything the rules look at for one procedure. Filled from the database (<c>SpEvidenceLoader</c>) or by tests.</summary>
public sealed class SpContext
{
    public string Schema { get; set; } = "dbo";
    public string Name { get; set; } = "";
    public string? Definition { get; set; }
    public bool QuotedIdentifier { get; set; } = true;
    public int Compatibility { get; set; }
    /// <summary>"schema.table" (lower case) → column → type ("varchar(50)").</summary>
    public Dictionary<string, Dictionary<string, string>> Columns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<IndexInfo> Indexes { get; set; } = new();
    public List<StatInfo> Stats { get; set; } = new();
    public List<MissingIndexInfo> MissingIndexes { get; set; } = new();
    public List<CachedStatement> Cached { get; set; } = new();
    public List<QsPlan> QueryStore { get; set; } = new();
    public int? Deadlocks { get; set; }
    public List<CapturedCall> Calls { get; set; } = new();
    public List<CapturedStatement> Statements { get; set; } = new();
    public int NPlusOneThreshold { get; set; } = 5;
    public List<string> NotEvaluated { get; set; } = new();
}

/// <summary>The deterministic analysis. Pure: same input, same findings.</summary>
public static class SpAnalyzer
{
    public static List<FindingDraft> Analyze(SpContext ctx)
    {
        var list = new List<FindingDraft>();
        if (!string.IsNullOrEmpty(ctx.Definition))
        {
            var p = SpModule.Parse(ctx.Definition, ctx.QuotedIdentifier, ctx.Compatibility);
            if (p.Body is null || p.Errors.Count > 0)
                ctx.NotEvaluated.Add("Definition rules: the definition could not be parsed" + (p.Errors.Count > 0 ? $" ({p.Errors[0].Message} at line {p.Errors[0].Line})" : "") + ".");
            else DefinitionRules(ctx, p, list);
        }
        MetadataRules(ctx, list);
        EvidenceRules(ctx, list);
        if (ctx.Calls.Count == 0) ctx.NotEvaluated.Add("Execution rules (failures, variance, waits, N+1): no captured executions were included.");
        ctx.NotEvaluated.Add("Cardinality-estimate discrepancies: need actual execution plans, which are not captured.");
        return list.OrderBy(f => Rank(f.Severity)).ThenBy(f => f.RuleId).ThenBy(f => f.Line).ToList();
    }

    public static int Rank(string s) => s switch { "High" => 0, "Medium" => 1, "Low" => 2, _ => 3 };

    private static FindingDraft F(string id, string sev, string conf, string evidence, TSqlFragment? at, string rec, string trade, string val, string fix, string? kind = null, string? title = null)
    {
        var r = SpRuleCatalog.Get(id);
        return new FindingDraft
        {
            RuleId = id, RuleVersion = r.Version, Severity = sev, Confidence = conf, Title = title ?? r.Title, Evidence = evidence, EvidenceKind = kind ?? "definition (parsed)",
            Line = at?.StartLine, Col = at?.StartColumn, Recommendation = rec, Tradeoffs = trade, Validation = val, FixSupport = fix
        };
    }

    // ------------------------------------------------------------------ definition rules
    private static void DefinitionRules(SpContext ctx, SpModule.Parsed p, List<FindingDraft> list)
    {
        var script = ctx.Definition!;
        var body = p.Body!;
        var all = new Collector(); body.Accept(all);
        var vars = VariableTypes(body);

        // SPD001
        if (!all.Sets.Any(s => s.Options.HasFlag(SetOptions.NoCount) && s.IsOn) && body.StatementList?.Statements.Count > 0)
            list.Add(F("SPD001", "Low", "Confirmed", "The body has no SET NOCOUNT ON statement.", body.StatementList.Statements[0],
                "Add SET NOCOUNT ON as the first statement.",
                "Clients that read the rows-affected count (ExecuteNonQuery's return value, DataAdapter concurrency checks, some ORM update checks) then see -1. Check callers first.",
                "Run the application's integration tests that call this procedure; compare result sets and output parameters.", "auto"));

        // SPD002 / SPD004 / SPD008 / SPD012 through the predicate scopes
        foreach (var scope in all.Scopes)
        {
            var tables = scope.Tables;
            foreach (var cmp in scope.Comparisons)
            {
                foreach (var (colSide, other) in new[] { (cmp.FirstExpression, cmp.SecondExpression), (cmp.SecondExpression, cmp.FirstExpression) })
                {
                    if (WrapsColumn(colSide, out var col, out var func) && !References(other, typeof(ColumnReferenceExpression)))
                    {
                        if (func == "CAST/CONVERT to date") continue;  // CAST(datetime AS date) is seekable
                        var type = col is null ? null : ResolveType(ctx, tables, col);
                        var canAuto = YearRewrite.Applies(cmp, ctx, tables, vars, out _);
                        list.Add(F("SPD002", "Medium", "Hypothesis",
                            $"{func} applied to {Show(col)}{(type is null ? "" : " (" + type + ")")}: `{Clip(SpModule.Text(cmp, script))}`. Whether it costs time depends on the table size and indexes; execution evidence (reads of this statement) confirms it.",
                            cmp, canAuto ? "Rewrite as a range on the bare column (generated candidate)." : "Rewrite the predicate so the column stands alone (for example a range), or add a persisted computed column with an index.",
                            canAuto ? "Equivalent for every value in range; a year outside the column type's range (for example 9999 or before 1753 for datetime) now raises a conversion error instead of returning no rows." : "Rewrites must keep NULL handling and every value range identical.",
                            "Compare result sets for representative and boundary parameter values; compare logical reads.", canAuto ? "auto" : "manual"));
                        break;
                    }
                }
                // SPD004 implicit conversion
                foreach (var (a, b) in new[] { (cmp.FirstExpression, cmp.SecondExpression), (cmp.SecondExpression, cmp.FirstExpression) })
                {
                    if (a is ColumnReferenceExpression c && b is VariableReference v && vars.TryGetValue(v.Name, out var vt))
                    {
                        var ct = ResolveType(ctx, tables, c);
                        if (ct is not null && ColumnConverted(SpModule.BaseType(ct), SpModule.BaseType(vt)))
                        {
                            list.Add(F("SPD004", "Medium", "Confirmed", $"Column {Show(c)} is {ct} and {v.Name} is {vt}: SQL Server converts the column (CONVERT_IMPLICIT), which usually prevents an index seek. The type mismatch is confirmed from metadata; its cost is confirmed only by a plan warning or reads.",
                                cmp, "Use a parameter/variable of the column's type (or convert the parameter, not the column).",
                                "Changing a parameter's type changes the procedure's contract; converting the value can change results for characters the column's code page cannot hold.",
                                "Test with values containing non-ASCII characters and with NULL; compare results and reads.", "manual", "definition + metadata"));
                            break;
                        }
                    }
                }
            }
            foreach (var like in scope.Likes)
                if (LeadingWildcard(like.SecondExpression))
                    list.Add(F("SPD003", "Low", "Hypothesis", $"`{Clip(SpModule.Text(like, script))}` starts with a wildcard, so an index on the column can only be scanned.", like,
                        "If the search really is a 'contains' search, consider full-text search or a different search design; if it is 'starts with', drop the leading %.",
                        "Changing the pattern changes which rows match.", "Confirm with the business owner which matches are expected.", "manual"));
            foreach (var or in scope.Ors)
                if (IsCatchAll(or))
                    list.Add(F("SPD008", "Medium", "Hypothesis", $"Catch-all predicate `{Clip(SpModule.Text(or, script))}`: one cached plan is reused for very different parameter values.", or,
                        "Split into separate statements per parameter combination, or build parameterised dynamic SQL with sp_executesql. OPTION (RECOMPILE) is a possible, not universal, choice.",
                        "RECOMPILE costs compile CPU on every call; dynamic SQL adds plans to the cache and must stay parameterised.", "Compare durations with NULL and non-NULL parameters; captured duration variance supports this finding.", "manual"));
            foreach (var fn in scope.Functions.Where(f => f.CallTarget is MultiPartIdentifierCallTarget))
                list.Add(F("SPD012", "Low", "Hypothesis", $"Scalar function `{Clip(SpModule.Text(fn, script))}` in a predicate.", fn,
                    "Check whether SQL Server 2019+ inlines it (sys.sql_modules.is_inlineable); otherwise consider an inline table-valued function.", "Rewriting the function changes every caller.", "Compare results and CPU.", "none"));
        }

        // SPD005 dynamic SQL from parameters
        var paramNames = new HashSet<string>(body.Parameters.Select(x => x.VariableName.Value), StringComparer.OrdinalIgnoreCase);
        var built = all.Assignments.Where(a => a.Value is BinaryExpression be && ConcatenatesParameter(be, paramNames)).Select(a => a.Variable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var ex in all.Executes)
        {
            var dyn = ex.ExecuteSpecification?.ExecutableEntity switch
            {
                ExecutableStringList s => s.Strings.Any(x => x is VariableReference vr && (built.Contains(vr.Name) || (paramNames.Contains(vr.Name) && s.Strings.Count > 1))),
                ExecutableProcedureReference r when string.Equals(r.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value, "sp_executesql", StringComparison.OrdinalIgnoreCase)
                    => r.Parameters.Count > 0 && ((r.Parameters[0].ParameterValue is VariableReference v0 && built.Contains(v0.Name)) || (r.Parameters[0].ParameterValue is BinaryExpression b0 && ConcatenatesParameter(b0, paramNames))),
                _ => false
            };
            if (dyn)
                list.Add(F("SPD005", "High", "Confirmed", $"`{Clip(SpModule.Text(ex, script))}` runs text concatenated from procedure parameters. A parameter value can change the statement (SQL injection) and every value compiles a new plan.", ex,
                    "Pass values as sp_executesql parameters; wrap identifiers in QUOTENAME and check them against sys.objects/sys.columns.",
                    "Parameterising can change plan reuse; identifier checks may reject inputs that worked before.", "Test with values containing quotes, brackets and semicolons; confirm only the intended statement runs.", "manual"));
        }

        // SPD006 transactions
        var begins = all.Begins.Count; var commits = all.Commits; var hasTry = all.TryCatch.Count > 0;
        var xactAbort = all.Sets.Any(s => s.Options.HasFlag(SetOptions.XactAbort) && s.IsOn);
        if (begins > 0 && commits == 0)
            list.Add(F("SPD006", "High", "Confirmed", $"{begins} BEGIN TRANSACTION and no COMMIT in the body.", all.Begins[0], "Commit on success and roll back in CATCH; check @@TRANCOUNT / XACT_STATE() before rolling back.",
                "If a caller commits on the procedure's behalf this is intended; confirm with the callers.", "Run success and failure paths; check @@TRANCOUNT afterwards.", "manual"));
        else if (begins > 0 && !hasTry && !xactAbort)
            list.Add(F("SPD006", "Medium", "Hypothesis", "BEGIN TRANSACTION without TRY/CATCH and without SET XACT_ABORT ON: a statement error can leave the transaction open on the connection.", all.Begins[0],
                "Add TRY/CATCH with ROLLBACK, or SET XACT_ABORT ON.", "XACT_ABORT changes error behaviour: the whole transaction rolls back on most errors.", "Force an error inside the transaction in a test database; check @@TRANCOUNT.", "manual"));

        // SPD007 swallowed errors
        foreach (var tc in all.TryCatch)
        {
            var inner = new Collector(); tc.CatchStatements?.Accept(inner);
            if (inner.Throws == 0 && inner.Returns == 0 && inner.Executes.Count == 0 && inner.Inserts == 0 && inner.Selects == 0)
                list.Add(F("SPD007", "Medium", "Confirmed", "The CATCH block does not re-throw, return or record the error: callers see success.", tc,
                    "Re-throw with THROW (after any rollback), or record the error and return a failure code.", "Callers that relied on the silent behaviour will start seeing errors.", "Force the error path in a test database and confirm the caller's behaviour.", "manual"));
        }

        // SPD009 SELECT * (only in returned results, not in EXISTS)
        foreach (var star in all.Stars.Take(3))
            list.Add(F("SPD009", "Info", "Hypothesis", "SELECT * returns every column of the table; the result contract changes when the table does.", star,
                "List the columns the callers use.", "Callers that read columns by position may break if the order changes.", "Compare the result-set schema before and after.", "none"));
        // SPD010 cursors
        foreach (var cur in all.Cursors.Take(3))
            list.Add(F("SPD010", "Info", "Hypothesis", "Cursor declared. Row-by-row processing is slow on large sets; on small sets it can be fine.", cur,
                "Consider a set-based rewrite if the cursor runs over many rows (captured duration/reads tell).", "A set-based rewrite changes ordering and error behaviour per row.", "Compare results and duration on representative data.", "none"));
        // SPD011 OUTPUT never assigned
        foreach (var prm in body.Parameters.Where(x => x.Modifier == ParameterModifier.Output))
            if (!all.Assignments.Any(a => string.Equals(a.Variable, prm.VariableName.Value, StringComparison.OrdinalIgnoreCase)) && !all.OutputArgs.Contains(prm.VariableName.Value))
                list.Add(F("SPD011", "Low", "Confirmed", $"{prm.VariableName.Value} is declared OUTPUT but never assigned in the body.", prm,
                    "Assign it, or remove OUTPUT in a coordinated contract change.", "Removing OUTPUT changes the contract for every caller.", "Check every caller's use of the parameter.", "manual"));
    }

    // ------------------------------------------------------------------ metadata rules
    private static void MetadataRules(SpContext ctx, List<FindingDraft> list)
    {
        foreach (var g in ctx.Indexes.Where(i => !i.Disabled).GroupBy(i => i.Table, StringComparer.OrdinalIgnoreCase))
        {
            var ix = g.ToList();
            for (var i = 0; i < ix.Count; i++)
                for (var j = 0; j < ix.Count; j++)
                {
                    if (i == j) continue;
                    var a = ix[i]; var b = ix[j];
                    if (a.Keys.Length == 0 || a.Keys.Length > b.Keys.Length || a.Primary || a.Unique) continue;
                    if (a.Keys.Length == b.Keys.Length && string.CompareOrdinal(a.Name, b.Name) > 0) continue;
                    if (a.Keys.Select((k, n) => string.Equals(k, b.Keys[n], StringComparison.OrdinalIgnoreCase)).All(x => x))
                        list.Add(F("SPM001", "Low", "Hypothesis", $"On {g.Key}: index {a.Name} ({string.Join(", ", a.Keys)}) is a left prefix of {b.Name} ({string.Join(", ", b.Keys)}).", null,
                            "Check index usage (sys.dm_db_index_usage_stats) before consolidating; never drop an index on this evidence alone.", "Dropping an index can slow other queries that use it or its includes.", "Review usage over a full business cycle.", "manual", "metadata"));
                }
        }
        foreach (var m in ctx.MissingIndexes.OrderByDescending(m => m.Impact).Take(3))
            list.Add(F("SPM002", "Low", "Hypothesis", $"Missing-index DMV for {m.Table}: equality ({m.Equality}) inequality ({m.Inequality}) include ({m.Include}), estimated impact {m.Impact:0}%, {m.Seeks} seeks. A server-wide optimizer hint, not proof that this procedure needs it.", null,
                "Review together with existing indexes; never create it automatically.", "Every index costs writes, storage and maintenance; the DMV ignores existing similar indexes.", "Measure the statement's reads before/after in a test database.", "manual", "aggregated: missing-index DMV"));
        foreach (var s in ctx.Stats.Where(s => s.Rows >= 1000 && s.Modifications > Math.Max(500, s.Rows / 5)))
            list.Add(F("SPM003", "Low", "Hypothesis", $"Statistics {s.Name} on {s.Table}: {s.Modifications:N0} modifications since {(s.LastUpdated is { } d ? d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "never")} on {s.Rows:N0} rows.", null,
                "Update statistics in a maintenance window if estimates are off.", "Updating statistics recompiles plans that use them.", "Compare estimated and actual rows in a test environment.", "manual", "metadata"));
    }

    // ------------------------------------------------------------------ evidence rules
    private static void EvidenceRules(SpContext ctx, List<FindingDraft> list)
    {
        // SPE001: statement share, captured first, else plan cache
        if (ctx.Statements.Count > 0)
        {
            var groups = ctx.Statements.GroupBy(s => s.OffsetStart).Select(g => new { g.Key, Line = g.First().Line, Text = g.First().Text, Cpu = g.Sum(x => x.CpuUs), Reads = g.Sum(x => x.Reads), N = g.Count() }).ToList();
            long tc = groups.Sum(x => x.Cpu), tr = groups.Sum(x => x.Reads);
            var top = groups.OrderByDescending(g => g.Cpu + g.Reads * 10).First();
            if (groups.Count > 1 && ((tc > 0 && top.Cpu * 2 >= tc) || (tr > 0 && top.Reads * 2 >= tr)))
                list.Add(new FindingDraft { RuleId = "SPE001", Severity = "Medium", Confidence = "Confirmed", Title = SpRuleCatalog.Get("SPE001").Title, EvidenceKind = "captured statements",
                    Evidence = $"Line {top.Line}: {Pct(top.Cpu, tc)} of CPU and {Pct(top.Reads, tr)} of reads across {top.N} captured executions of this statement: `{Clip(top.Text)}`.", Line = top.Line,
                    Recommendation = "Start tuning here: check its predicates, indexes and the plan.", Tradeoffs = "Optimising one statement can move the cost elsewhere.", Validation = "Compare this statement's reads and CPU before/after on a test copy.", FixSupport = "manual" });
        }
        else if (ctx.Cached.Count > 1)
        {
            long tw = ctx.Cached.Sum(x => x.WorkerUs), tr = ctx.Cached.Sum(x => x.Reads);
            var top = ctx.Cached.OrderByDescending(x => x.WorkerUs).First();
            if (tw > 0 && top.WorkerUs * 2 >= tw)
                list.Add(new FindingDraft { RuleId = "SPE001", Severity = "Low", Confidence = "Hypothesis", Title = SpRuleCatalog.Get("SPE001").Title, EvidenceKind = "aggregated: plan cache (since the plan was cached; not individual executions)",
                    Evidence = $"{Pct(top.WorkerUs, tw)} of CPU and {Pct(top.Reads, tr)} of reads over {top.Executions:N0} cached executions: `{Clip(top.Text)}`.",
                    Recommendation = "Capture the procedure in focused mode to confirm with per-execution evidence.", Tradeoffs = "Plan cache totals mix every parameter value.", Validation = "Focused capture or a test-copy comparison.", FixSupport = "manual" });
        }
        foreach (var s in ctx.Cached.Where(x => x.Spills > 0).Take(3))
            list.Add(new FindingDraft { RuleId = "SPA001", Severity = "Medium", Confidence = "Confirmed", Title = SpRuleCatalog.Get("SPA001").Title, EvidenceKind = "aggregated: plan cache",
                Evidence = $"{s.Spills:N0} pages spilled over {s.Executions:N0} executions: `{Clip(s.Text)}`.", Recommendation = "Check estimates (statistics) and the sort/hash input sizes; avoid fixing with memory grant hints alone.",
                Tradeoffs = "Bigger grants reduce concurrency.", Validation = "Compare spills in a test copy (actual plans).", FixSupport = "manual" });
        foreach (var s in ctx.Cached.Where(x => x.MaxGrantKb >= 100 * 1024 && x.MaxUsedGrantKb * 4 < x.MaxGrantKb).Take(3))
            list.Add(new FindingDraft { RuleId = "SPA002", Severity = "Low", Confidence = "Hypothesis", Title = SpRuleCatalog.Get("SPA002").Title, EvidenceKind = "aggregated: plan cache",
                Evidence = $"Granted up to {s.MaxGrantKb / 1024:N0} MB, used at most {s.MaxUsedGrantKb / 1024:N0} MB: `{Clip(s.Text)}`.", Recommendation = "Check row estimates and wide sort columns.",
                Tradeoffs = "Grant hints are a last resort and do not fix estimates.", Validation = "Compare grants in a test copy.", FixSupport = "manual" });
        foreach (var q in ctx.QueryStore.GroupBy(x => x.QueryId).Where(g => g.Count() > 1))
        {
            var best = q.Where(x => x.Executions >= 5).OrderBy(x => x.AvgDurationUs).FirstOrDefault(); var worst = q.Where(x => x.Executions >= 5).OrderByDescending(x => x.AvgDurationUs).FirstOrDefault();
            if (best is null || worst is null || best.PlanId == worst.PlanId || worst.AvgDurationUs < best.AvgDurationUs * 2) continue;
            list.Add(new FindingDraft { RuleId = "SPA003", Severity = "Medium", Confidence = "Hypothesis", Title = SpRuleCatalog.Get("SPA003").Title, EvidenceKind = "aggregated: Query Store history",
                Evidence = $"Query {q.Key}: plan {worst.PlanId} averages {worst.AvgDurationUs / 1000:N1} ms over {worst.Executions:N0} runs, plan {best.PlanId} {best.AvgDurationUs / 1000:N1} ms over {best.Executions:N0}. `{Clip(worst.Text)}`",
                Recommendation = "Find why the plans differ (parameter values, statistics). Plan forcing is a possible, reviewed, temporary measure, never applied automatically.",
                Tradeoffs = "A forced plan can be wrong for other parameter values and can fail after schema changes.", Validation = "Compare both plans in a test copy with the same parameter values.", FixSupport = "manual" });
        }
        if (ctx.Deadlocks is > 0)
            list.Add(new FindingDraft { RuleId = "SPA004", Severity = "High", Confidence = "Confirmed", Title = SpRuleCatalog.Get("SPA004").Title, EvidenceKind = "system_health (read-only)",
                Evidence = $"{ctx.Deadlocks} deadlock report(s) in system_health name this procedure.", Recommendation = "Read the deadlock graphs; access objects in one order, keep transactions short, check indexes on the contended keys.",
                Tradeoffs = "Isolation-level changes alter behaviour for every reader.", Validation = "Reproduce with two sessions in a test copy.", FixSupport = "manual" });

        var calls = ctx.Calls;
        if (calls.Count == 0) return;
        var failed = calls.Where(c => c.Status == CallStatus.Failed).ToList();
        if (failed.Count > 0)
            list.Add(new FindingDraft { RuleId = "SPE002", Severity = failed.Count * 10 >= calls.Count ? "High" : "Medium", Confidence = "Confirmed", Title = SpRuleCatalog.Get("SPE002").Title, EvidenceKind = "captured",
                Evidence = $"{failed.Count} of {calls.Count} captured executions failed. First errors: " + string.Join(" | ", failed.Select(f => f.Error).Where(e => !string.IsNullOrEmpty(e)).Distinct().Take(3)),
                Recommendation = "Read the error details of the failed calls; check parameter values that cause them.", Tradeoffs = "", Validation = "The failing parameters must succeed (or fail by design) after the change.", FixSupport = "manual" });
        var cancelled = calls.Count(c => c.Status is CallStatus.Cancelled or CallStatus.TimedOut);
        if (cancelled > 0)
            list.Add(new FindingDraft { RuleId = "SPE003", Severity = "Medium", Confidence = "Confirmed", Title = SpRuleCatalog.Get("SPE003").Title, EvidenceKind = "captured",
                Evidence = $"{cancelled} of {calls.Count} captured executions were cancelled by the client or reported as timed out.", Recommendation = "Compare their durations with the client's command timeout; look for blocking at those times.",
                Tradeoffs = "Raising the client timeout hides the problem.", Validation = "No cancellations under the same workload.", FixSupport = "manual" });
        var done = calls.Where(c => c.Status == CallStatus.Completed && c.DurationUs is > 0).Select(c => c.DurationUs!.Value).OrderBy(x => x).ToList();
        if (done.Count >= 10)
        {
            var med = Percentile(done, 0.5); var p95 = Percentile(done, 0.95);
            if (med > 0 && p95 >= med * 10 && p95 >= 100_000)
                list.Add(new FindingDraft { RuleId = "SPE004", Severity = "Medium", Confidence = "Hypothesis", Title = SpRuleCatalog.Get("SPE004").Title, EvidenceKind = "captured",
                    Evidence = $"Median {med / 1000.0:N1} ms, p95 {p95 / 1000.0:N1} ms over {done.Count} completed executions. Different parameter values may need different plans (or some calls waited).",
                    Recommendation = "Compare parameters of slow and fast calls; check for a catch-all predicate or skewed data.", Tradeoffs = "", Validation = "Re-run slow and fast parameter sets in a test copy.", FixSupport = "manual" });
        }
        var measured = calls.Where(c => c.Status == CallStatus.Completed && c.DurationUs is > 0 && c.CpuUs is not null && c.MetricBasis.StartsWith("rpc_completed", StringComparison.Ordinal)).ToList();
        if (measured.Count >= 5)
        {
            var dur = measured.Sum(c => c.DurationUs!.Value); var cpu = measured.Sum(c => c.CpuUs!.Value);
            if (dur >= 1_000_000 && cpu * 5 < dur)
                list.Add(new FindingDraft { RuleId = "SPE005", Severity = "Low", Confidence = "Hypothesis", Title = SpRuleCatalog.Get("SPE005").Title, EvidenceKind = "captured",
                    Evidence = $"CPU is {Pct(cpu, dur)} of the duration over {measured.Count} executions ({cpu / 1000.0:N0} ms CPU, {dur / 1000.0:N0} ms total).",
                    Recommendation = "Look at waits at those times: blocking chains, I/O latency, large results sent to a slow client.", Tradeoffs = "", Validation = "Capture again with blocking information; compare waits.", FixSupport = "manual" });
        }
        foreach (var g in calls.Where(c => !string.IsNullOrEmpty(c.Correlation)).GroupBy(c => (c.Correlation, Key: c.Fingerprint ?? "proc")).Where(g => g.Count() >= ctx.NPlusOneThreshold).OrderByDescending(g => g.Count()).Take(3))
            list.Add(new FindingDraft { RuleId = "SPE006", Severity = "Medium", Confidence = "Confirmed", Title = SpRuleCatalog.Get("SPE006").Title, EvidenceKind = "captured (instrumented correlation)",
                Evidence = $"{g.Count()} calls in one application request (correlation {g.Key.Correlation}).", Recommendation = "Load the data in one set-based call (batch the ids) in the application.",
                Tradeoffs = "A batched call returns more data at once.", Validation = "Count calls per request after the change.", FixSupport = "manual" });
        if (calls.All(c => string.IsNullOrEmpty(c.Correlation)))
            ctx.NotEvaluated.Add("N+1 / repeated calls per request: the captured calls carry no application correlation (instrumentation not present).");
    }

    private static long Percentile(List<long> sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
    private static string Pct(long part, long total) => total <= 0 ? "n/a" : (part * 100.0 / total).ToString("0", CultureInfo.InvariantCulture) + "%";
    private static string Clip(string s) { s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim(); return s.Length <= 160 ? s : s[..160] + "…"; }
    private static string Show(ColumnReferenceExpression? c) => c?.MultiPartIdentifier is null ? "a column" : string.Join(".", c.MultiPartIdentifier.Identifiers.Select(i => i.Value));

    // ------------------------------------------------------------------ helpers
    internal static Dictionary<string, string> VariableTypes(ProcedureStatementBody body)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in body.Parameters) d[p.VariableName.Value] = SpModule.TypeText(p.DataType);
        var v = new DeclareCollector(); body.Accept(v);
        foreach (var (n, t) in v.Found) d.TryAdd(n, t);
        return d;
    }

    internal static bool WrapsColumn(ScalarExpression e, out ColumnReferenceExpression? col, out string func)
    {
        col = null; func = "";
        switch (e)
        {
            case FunctionCall f when f.Parameters.Any(x => x is ColumnReferenceExpression || (x is not null && References(x, typeof(ColumnReferenceExpression)))):
                col = Find<ColumnReferenceExpression>(f); func = f.FunctionName.Value.ToUpperInvariant() + "()"; return col is not null && f.CallTarget is null;
            case CastCall c when References(c.Parameter, typeof(ColumnReferenceExpression)):
                col = Find<ColumnReferenceExpression>(c); func = IsDate(c.DataType) ? "CAST/CONVERT to date" : "CAST"; return col is not null;
            case ConvertCall c when References(c.Parameter, typeof(ColumnReferenceExpression)):
                col = Find<ColumnReferenceExpression>(c); func = IsDate(c.DataType) ? "CAST/CONVERT to date" : "CONVERT"; return col is not null;
            case BinaryExpression b when References(b, typeof(ColumnReferenceExpression)) && (b.FirstExpression is not ColumnReferenceExpression || b.SecondExpression is not ColumnReferenceExpression):
                col = Find<ColumnReferenceExpression>(b); func = "Arithmetic/concatenation"; return col is not null;
            default: return false;
        }
    }

    private static bool IsDate(DataTypeReference? t) => t is SqlDataTypeReference s && s.SqlDataTypeOption == SqlDataTypeOption.Date;

    internal static bool References(TSqlFragment? f, Type t) { if (f is null) return false; var v = new TypeFinder(t); f.Accept(v); return v.Found is not null; }
    internal static T? Find<T>(TSqlFragment f) where T : TSqlFragment { var v = new TypeFinder(typeof(T)); f.Accept(v); return v.Found as T; }

    /// <summary>The column's type from metadata: alias/table qualified, or the only table in scope that has the column.</summary>
    internal static string? ResolveType(SpContext ctx, IReadOnlyList<NamedTableReference> tables, ColumnReferenceExpression c)
    {
        var ids = c.MultiPartIdentifier?.Identifiers; if (ids is null || ids.Count == 0) return null;
        var colName = ids[^1].Value;
        IEnumerable<NamedTableReference> candidates = tables;
        if (ids.Count >= 2)
        {
            var q = ids[^2].Value;
            candidates = tables.Where(t => string.Equals(t.Alias?.Value, q, StringComparison.OrdinalIgnoreCase) || (t.Alias is null && string.Equals(t.SchemaObject.BaseIdentifier.Value, q, StringComparison.OrdinalIgnoreCase)));
        }
        var hits = candidates.Select(t => ctx.Columns.TryGetValue(Key(t), out var cols) && cols.TryGetValue(colName, out var type) ? type : null).Where(x => x is not null).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    internal static string Key(NamedTableReference t) => ((t.SchemaObject.SchemaIdentifier?.Value ?? "dbo") + "." + t.SchemaObject.BaseIdentifier.Value).ToLowerInvariant();

    /// <summary>True when comparing a column of type <paramref name="col"/> with a value of type <paramref name="val"/> converts the column.</summary>
    internal static bool ColumnConverted(string col, string val)
    {
        string[] chars = { "char", "varchar" }, nchars = { "nchar", "nvarchar" }, nums = { "tinyint", "smallint", "int", "bigint", "decimal", "numeric", "float", "real", "money", "smallmoney", "bit" };
        if (chars.Contains(col) && nchars.Contains(val)) return true;
        if ((chars.Contains(col) || nchars.Contains(col)) && nums.Contains(val)) return true;
        if (col == "date" && val is "datetime" or "datetime2" or "datetimeoffset") return false;
        return false;
    }

    private static bool LeadingWildcard(ScalarExpression e) => e switch
    {
        StringLiteral s => s.Value.StartsWith('%'),
        BinaryExpression b => LeadingWildcard(b.FirstExpression),
        ParenthesisExpression p => LeadingWildcard(p.Expression),
        _ => false
    };

    private static bool IsCatchAll(BooleanBinaryExpression or)
    {
        if (or.BinaryExpressionType != BooleanBinaryExpressionType.Or) return false;
        static bool IsNullVar(BooleanExpression e) => e is BooleanIsNullExpression n && !n.IsNot && n.Expression is VariableReference
            || e is BooleanParenthesisExpression p && IsNullVar(p.Expression);
        return IsNullVar(or.FirstExpression) || IsNullVar(or.SecondExpression);
    }

    private static bool ConcatenatesParameter(BinaryExpression b, HashSet<string> parameters)
    {
        var v = new VarFinder(); b.Accept(v);
        var q = new QuoteNameFinder(); b.Accept(q);
        return v.Names.Any(n => parameters.Contains(n) && !q.Guarded.Contains(n));
    }

    // ------------------------------------------------------------------ visitors
    internal sealed class Scope
    {
        public List<NamedTableReference> Tables { get; } = new();
        public List<BooleanComparisonExpression> Comparisons { get; } = new();
        public List<LikePredicate> Likes { get; } = new();
        public List<BooleanBinaryExpression> Ors { get; } = new();
        public List<FunctionCall> Functions { get; } = new();
    }

    /// <summary>Collects facts from the whole body; predicates are collected per query (FROM tables + WHERE/ON), so column types resolve against the right tables.</summary>
    internal sealed class Collector : TSqlFragmentVisitor
    {
        public List<PredicateSetStatement> Sets { get; } = new();
        public List<Scope> Scopes { get; } = new();
        public List<ExecuteStatement> Executes { get; } = new();
        public List<BeginTransactionStatement> Begins { get; } = new();
        public int Commits, Throws, Returns, Inserts, Selects;
        public List<TryCatchStatement> TryCatch { get; } = new();
        public List<SelectStarExpression> Stars { get; } = new();
        public List<DeclareCursorStatement> Cursors { get; } = new();
        public List<(string Variable, ScalarExpression? Value)> Assignments { get; } = new();
        public HashSet<string> OutputArgs { get; } = new(StringComparer.OrdinalIgnoreCase);
        private int _exists;

        public override void Visit(PredicateSetStatement node) => Sets.Add(node);
        public override void Visit(ExecuteStatement node)
        {
            Executes.Add(node);
            if (node.ExecuteSpecification?.ExecutableEntity is ExecutableProcedureReference r)
                foreach (var p in r.Parameters.Where(p => p.IsOutput && p.ParameterValue is VariableReference)) OutputArgs.Add(((VariableReference)p.ParameterValue).Name);
        }
        public override void Visit(BeginTransactionStatement node) => Begins.Add(node);
        public override void Visit(CommitTransactionStatement node) => Commits++;
        public override void Visit(ThrowStatement node) => Throws++;
        public override void Visit(RaiseErrorStatement node) => Throws++;
        public override void Visit(ReturnStatement node) => Returns++;
        public override void Visit(InsertStatement node) => Inserts++;
        public override void Visit(SelectStatement node) => Selects++;
        public override void Visit(TryCatchStatement node) => TryCatch.Add(node);
        public override void Visit(DeclareCursorStatement node) => Cursors.Add(node);
        public override void Visit(SetVariableStatement node) => Assignments.Add((node.Variable.Name, node.Expression));
        public override void Visit(SelectSetVariable node) => Assignments.Add((node.Variable.Name, node.Expression));
        public override void Visit(DeclareVariableElement node) { if (node.Value is not null) Assignments.Add((node.VariableName.Value, node.Value)); }
        public override void ExplicitVisit(ExistsPredicate node) { _exists++; base.ExplicitVisit(node); _exists--; }
        public override void Visit(SelectStarExpression node) { if (_exists == 0) Stars.Add(node); }
        public override void Visit(QuerySpecification node) => AddScope(node.FromClause, node.WhereClause?.SearchCondition, null);
        public override void Visit(UpdateSpecification node) => AddScope(node.FromClause, node.WhereClause?.SearchCondition, node.Target);
        public override void Visit(DeleteSpecification node) => AddScope(node.FromClause, node.WhereClause?.SearchCondition, node.Target);

        private void AddScope(FromClause? from, BooleanExpression? where, TableReference? target)
        {
            var s = new Scope();
            var tf = new TableFinder(); from?.Accept(tf); target?.Accept(tf);
            s.Tables.AddRange(tf.Tables);
            var pc = new PredicateFinder(s);
            where?.Accept(pc);
            foreach (var j in tf.Joins) j.SearchCondition?.Accept(pc);
            if (s.Comparisons.Count + s.Likes.Count + s.Ors.Count + s.Functions.Count > 0) Scopes.Add(s);
        }
    }

    private sealed class TableFinder : TSqlFragmentVisitor
    {
        public List<NamedTableReference> Tables { get; } = new();
        public List<QualifiedJoin> Joins { get; } = new();
        public override void Visit(NamedTableReference node) { if (!node.SchemaObject.BaseIdentifier.Value.StartsWith('#')) Tables.Add(node); }
        public override void Visit(QualifiedJoin node) => Joins.Add(node);
        public override void ExplicitVisit(QueryDerivedTable node) { }   // a derived table is its own scope
    }

    private sealed class PredicateFinder : TSqlFragmentVisitor
    {
        private readonly Scope _s;
        public PredicateFinder(Scope s) => _s = s;
        public override void ExplicitVisit(QuerySpecification node) { }     // nested queries are separate scopes
        public override void ExplicitVisit(ScalarSubquery node) { }
        public override void Visit(BooleanComparisonExpression node) => _s.Comparisons.Add(node);
        public override void Visit(LikePredicate node) => _s.Likes.Add(node);
        public override void Visit(BooleanBinaryExpression node) => _s.Ors.Add(node);
        public override void Visit(FunctionCall node) => _s.Functions.Add(node);
    }

    private sealed class DeclareCollector : TSqlFragmentVisitor
    {
        public List<(string, string)> Found { get; } = new();
        public override void Visit(DeclareVariableElement node) => Found.Add((node.VariableName.Value, SpModule.TypeText(node.DataType)));
    }

    private sealed class TypeFinder : TSqlFragmentVisitor
    {
        private readonly Type _t; public TSqlFragment? Found;
        public TypeFinder(Type t) => _t = t;
        public override void Visit(TSqlFragment node) { if (Found is null && _t.IsInstanceOfType(node)) Found = node; }
    }

    private sealed class VarFinder : TSqlFragmentVisitor
    {
        public List<string> Names { get; } = new();
        public override void Visit(VariableReference node) => Names.Add(node.Name);
    }

    private sealed class QuoteNameFinder : TSqlFragmentVisitor
    {
        public HashSet<string> Guarded { get; } = new(StringComparer.OrdinalIgnoreCase);
        public override void Visit(FunctionCall node)
        {
            if (!string.Equals(node.FunctionName.Value, "QUOTENAME", StringComparison.OrdinalIgnoreCase)) return;
            var v = new VarFinder(); node.Accept(v); foreach (var n in v.Names) Guarded.Add(n);
        }
    }
}
