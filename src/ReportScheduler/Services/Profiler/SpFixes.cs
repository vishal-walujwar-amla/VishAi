using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace ReportScheduler.Services.Profiler;

/// <summary>Result of an AST-based transformation: the new definition and what was changed, or why nothing was.</summary>
public sealed record FixResult(string? Definition, List<string> Changes, List<string> Refused);

/// <summary>
/// The fix-capable rules. Each one finds its target on the parsed tree, checks strict preconditions, and replaces exactly the text span of that
/// tree node (no regular-expression rewriting). The result is parsed again and must keep the procedure name and parameter contract.
/// </summary>
public static class SpFixer
{
    public const string FixEngineVersion = "spfix-1.0";

    public static FixResult Apply(SpContext ctx, IReadOnlyCollection<string> ruleIds)
    {
        var def = ctx.Definition ?? "";
        var changes = new List<string>(); var refused = new List<string>();
        var p = SpModule.Parse(def, ctx.QuotedIdentifier, ctx.Compatibility);
        if (p.Body is null || p.Errors.Count > 0) return new FixResult(null, changes, new List<string> { "The definition could not be parsed; no automatic candidate." });

        var edits = new List<(int Start, int Length, string Text)>();
        if (ruleIds.Contains("SPD002")) YearRewrite.Collect(ctx, p, def, edits, changes, refused);
        if (ruleIds.Contains("SPD001")) NoCount(p, def, edits, changes, refused);
        if (edits.Count == 0) return new FixResult(null, changes, refused);

        // non-overlapping spans, applied from the end so earlier offsets stay valid
        edits = edits.OrderByDescending(e => e.Start).ToList();
        for (var i = 1; i < edits.Count; i++)
            if (edits[i].Start + edits[i].Length > edits[i - 1].Start) return new FixResult(null, changes, new List<string> { "Two transformations touch the same text; generate them one at a time." });
        var text = def;
        foreach (var e in edits) text = text[..e.Start] + e.Text + text[(e.Start + e.Length)..];

        var check = ValidateCandidate(def, text, ctx.QuotedIdentifier, ctx.Compatibility);
        if (check is not null) return new FixResult(null, changes, new List<string> { check });
        return new FixResult(text, changes, refused);
    }

    /// <summary>Null when <paramref name="proposed"/> parses, names the same procedure and keeps every parameter exactly; otherwise the reason.</summary>
    public static string? ValidateCandidate(string original, string proposed, bool quotedIdentifier, int compatibility)
    {
        var a = SpModule.Parse(original, quotedIdentifier, compatibility);
        var b = SpModule.Parse(proposed, quotedIdentifier, compatibility);
        if (b.Errors.Count > 0) return $"The proposed definition does not parse: {b.Errors[0].Message} (line {b.Errors[0].Line}).";
        if (b.Body is null) return "The proposed text is not a CREATE/ALTER PROCEDURE statement.";
        if (b.Fragment is TSqlScript s && s.Batches.Sum(x => x.Statements.Count) != 1) return "The proposal must contain exactly one CREATE/ALTER PROCEDURE statement (no GO, no extra statements).";
        var na = SpModule.NameOf(a); var nb = SpModule.NameOf(b);
        if (na is null || nb is null || !string.Equals(na.Value.Schema, nb.Value.Schema, StringComparison.OrdinalIgnoreCase) || !string.Equals(na.Value.Name, nb.Value.Name, StringComparison.OrdinalIgnoreCase))
            return "The proposal must define the same procedure (schema and name).";
        var pa = SpModule.Parameters(a, original); var pb = SpModule.Parameters(b, proposed);
        if (pa.Count != pb.Count || pa.Zip(pb).Any(x => !string.Equals(x.First.Name, x.Second.Name, StringComparison.OrdinalIgnoreCase) || x.First.Type != x.Second.Type || x.First.Output != x.Second.Output || x.First.ReadOnly != x.Second.ReadOnly || x.First.Default != x.Second.Default))
            return "The proposal changes the parameter contract (names, types, OUTPUT, READONLY or defaults). Contract changes are not supported by the fix workflow.";
        var oa = a.Body?.Options.Select(o => o.OptionKind.ToString()).OrderBy(x => x).ToList() ?? new();
        var ob = b.Body.Options.Select(o => o.OptionKind.ToString()).OrderBy(x => x).ToList();
        if (!oa.SequenceEqual(ob)) return "The proposal changes procedure options (EXECUTE AS, RECOMPILE, ENCRYPTION, NATIVE_COMPILATION...). Keep them as they are.";
        if (a.Body?.IsForReplication != b.Body.IsForReplication) return "The proposal changes FOR REPLICATION.";
        return null;
    }

    private static void NoCount(SpModule.Parsed p, string def, List<(int, int, string)> edits, List<string> changes, List<string> refused)
    {
        var c = new SpAnalyzer.Collector(); p.Body!.Accept(c);
        if (c.Sets.Any(s => s.Options.HasFlag(SetOptions.NoCount))) { refused.Add("SPD001: the body already sets NOCOUNT (ON or OFF); not changed."); return; }
        var stmts = p.Body.StatementList?.Statements;
        if (stmts is null || stmts.Count == 0) { refused.Add("SPD001: the procedure has no statements."); return; }
        var first = stmts[0] is BeginEndBlockStatement be && be.StatementList.Statements.Count > 0 ? be.StatementList.Statements[0] : stmts[0];
        var lineStart = def.LastIndexOf('\n', Math.Max(0, first.StartOffset - 1)) + 1;
        var indent = def[lineStart..first.StartOffset];
        if (indent.Any(ch => !char.IsWhiteSpace(ch))) indent = "";
        var nl = def.Contains("\r\n") ? "\r\n" : "\n";
        edits.Add((first.StartOffset, 0, "SET NOCOUNT ON;" + nl + indent));
        changes.Add($"SPD001: added SET NOCOUNT ON before the first statement (line {first.StartLine}).");
    }
}

/// <summary>
/// SPD002 auto fix: <c>YEAR(col) = x</c> → <c>(col &gt;= DATEFROMPARTS(x, 1, 1) AND col &lt; DATEFROMPARTS(x + 1, 1, 1))</c>.
/// Preconditions: equality; col resolves through metadata to date, datetime, datetime2 or smalldatetime; x is an integer literal or an
/// int/smallint/tinyint parameter or variable. NULL behaves the same on both sides (unknown).
/// </summary>
public static class YearRewrite
{
    private static readonly string[] DateTypes = { "date", "datetime", "datetime2", "smalldatetime" };
    private static readonly string[] IntTypes = { "int", "smallint", "tinyint" };

    public static bool Applies(BooleanComparisonExpression cmp, SpContext ctx, IReadOnlyList<NamedTableReference> tables, IReadOnlyDictionary<string, string> vars, out (ColumnReferenceExpression Col, ScalarExpression Value)? parts)
    {
        parts = null;
        if (cmp.ComparisonType != BooleanComparisonType.Equals) return false;
        foreach (var (f, v) in new[] { (cmp.FirstExpression, cmp.SecondExpression), (cmp.SecondExpression, cmp.FirstExpression) })
        {
            if (f is not FunctionCall fc || fc.CallTarget is not null || !string.Equals(fc.FunctionName.Value, "YEAR", StringComparison.OrdinalIgnoreCase) || fc.Parameters.Count != 1) continue;
            if (fc.Parameters[0] is not ColumnReferenceExpression col) continue;
            var type = SpAnalyzer.ResolveType(ctx, tables, col);
            if (type is null || !DateTypes.Contains(SpModule.BaseType(type))) continue;
            var okValue = v switch
            {
                IntegerLiteral => true,
                VariableReference vr => vars.TryGetValue(vr.Name, out var vt) && IntTypes.Contains(SpModule.BaseType(vt)),
                _ => false
            };
            if (!okValue) continue;
            parts = (col, v);
            return true;
        }
        return false;
    }

    public static void Collect(SpContext ctx, SpModule.Parsed p, string def, List<(int, int, string)> edits, List<string> changes, List<string> refused)
    {
        var all = new SpAnalyzer.Collector(); p.Body!.Accept(all);
        var vars = SpAnalyzer.VariableTypes(p.Body);
        var n = 0;
        foreach (var scope in all.Scopes)
            foreach (var cmp in scope.Comparisons)
            {
                if (!SpAnalyzer.WrapsColumn(cmp.FirstExpression, out _, out _) && !SpAnalyzer.WrapsColumn(cmp.SecondExpression, out _, out _)) continue;
                if (!Applies(cmp, ctx, scope.Tables, vars, out var parts) || parts is null)
                {
                    refused.Add($"SPD002 at line {cmp.StartLine}: no automatic rewrite (only YEAR(column) = integer value on a date/datetime column with known type is supported).");
                    continue;
                }
                var col = SpModule.Text(parts.Value.Col, def); var val = SpModule.Text(parts.Value.Value, def);
                edits.Add((cmp.StartOffset, cmp.FragmentLength, $"({col} >= DATEFROMPARTS({val}, 1, 1) AND {col} < DATEFROMPARTS({val} + 1, 1, 1))"));
                changes.Add($"SPD002: line {cmp.StartLine}: YEAR({col}) = {val} rewritten as a range on {col}.");
                n++;
            }
        if (n == 0 && refused.Count == 0) refused.Add("SPD002: nothing to rewrite.");
    }
}
