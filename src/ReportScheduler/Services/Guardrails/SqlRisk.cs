using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace ReportScheduler.Services.Guardrails;

public enum SqlRiskKind { Forbidden, Destructive }

/// <summary>One risky statement found in a script: <see cref="SqlRiskKind.Forbidden"/> is never run, <see cref="SqlRiskKind.Destructive"/> needs a typed confirmation.</summary>
public sealed record SqlRiskHit(SqlRiskKind Kind, string Code, string Message, int Line);

public sealed record SqlRiskReport(IReadOnlyList<SqlRiskHit> Hits, bool Parsed)
{
    public bool Forbidden => Hits.Any(h => h.Kind == SqlRiskKind.Forbidden);
    public bool Destructive => Hits.Any(h => h.Kind == SqlRiskKind.Destructive);
    public static readonly SqlRiskReport Empty = new(Array.Empty<SqlRiskHit>(), true);

    /// <summary>Plain words for a message: the first few hits, one per code.</summary>
    public string Describe(SqlRiskKind kind, int max = 4) =>
        string.Join("; ", Hits.Where(h => h.Kind == kind).GroupBy(h => h.Code).Take(max).Select(g => g.First().Message + (g.First().Line > 0 ? $" (line {g.First().Line})" : "")));
}

/// <summary>
/// Classifies T-SQL before the app runs it against a database it manages. Pure and unit-tested.
/// <para>Forbidden (never run, whatever the confirmation): SHUTDOWN, DROP DATABASE, xp_cmdshell, OLE automation, registry writes, and turning
/// those features on. Destructive (needs the target typed): DROP TABLE, TRUNCATE, DELETE/UPDATE without WHERE, MERGE that deletes, dropping
/// columns, RESTORE, taking a database offline or single-user, repairs that may lose data.</para>
/// <para>Unlike the old token check, it also looks inside dynamic SQL: string literals that parse as T-SQL are classified too, names in
/// brackets or quotes are unwrapped, and adjacent literals are joined so <c>'xp_cmd' + 'shell'</c> is still found. Text the parser cannot
/// read (SQLCMD, very large files) falls back to patterns. This is a guard rail on top of the login's own permissions, not a replacement:
/// a least-privilege login (see <c>sql/</c>) remains the real boundary.</para>
/// </summary>
public static class SqlRisk
{
    /// <summary>Above this many characters the parser is skipped (an upgrade file can be 50 MB) and only patterns are used.</summary>
    public const int MaxParseChars = 2_000_000;
    private const int MaxDepth = 4;
    private static readonly TimeSpan RegexBudget = TimeSpan.FromSeconds(2);

    /// <summary>Names that have no harmless use from this tool, matched anywhere (identifiers, brackets, strings, joined strings).</summary>
    private static readonly (string Name, string Code, string Message)[] ForbiddenNames =
    {
        ("xp_cmdshell", "xp_cmdshell", "xp_cmdshell runs operating-system commands"),
        ("sp_oacreate", "ole_automation", "OLE automation (sp_OACreate) runs code outside SQL Server"),
        ("sp_oamethod", "ole_automation", "OLE automation (sp_OAMethod) runs code outside SQL Server"),
        ("ole automation procedures", "ole_automation", "turning on OLE automation lets SQL Server run outside code"),
        ("xp_regwrite", "registry", "xp_regwrite changes the Windows registry"),
        ("xp_regdeletekey", "registry", "xp_regdeletekey changes the Windows registry"),
        ("xp_regdeletevalue", "registry", "xp_regdeletevalue changes the Windows registry"),
        ("xp_instance_regwrite", "registry", "xp_instance_regwrite changes the Windows registry"),
    };

    private static readonly Regex DropDatabaseText = new(@"\bDROP\s+DATABASE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget);
    private static readonly Regex ShutdownText = new(@"(^|;|\bGO\b)\s*SHUTDOWN\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, RegexBudget);
    private static readonly (Regex Rx, string Code, string Message)[] DestructiveText =
    {
        (new Regex(@"\bDROP\s+TABLE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget), "drop_table", "DROP TABLE removes a table and its rows"),
        (new Regex(@"\bTRUNCATE\s+TABLE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget), "truncate", "TRUNCATE TABLE removes every row"),
        (new Regex(@"\bRESTORE\s+DATABASE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget), "restore", "RESTORE DATABASE overwrites a database"),
        (new Regex(@"\bSET\s+(OFFLINE|EMERGENCY|SINGLE_USER)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget), "db_state", "takes a database offline or out of normal use"),
        (new Regex(@"\bREPAIR_ALLOW_DATA_LOSS\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget), "repair_loss", "a repair that may lose data"),
        (new Regex(@"\bDROP\s+COLUMN\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget), "drop_column", "dropping a column removes its data"),
    };

    public static SqlRiskReport Assess(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return SqlRiskReport.Empty;
        var hits = new List<SqlRiskHit>();
        var parsed = true;
        try { parsed = AssessInto(sql, hits, 0, 0); }
        catch (RegexMatchTimeoutException) { hits.Add(new(SqlRiskKind.Destructive, "unreadable", "the script could not be checked in time, so it is treated as destructive", 0)); parsed = false; }
        return new SqlRiskReport(hits.DistinctBy(h => (h.Kind, h.Code, h.Line)).ToList(), parsed);
    }

    private static bool AssessInto(string sql, List<SqlRiskHit> hits, int depth, int lineOffset)
    {
        var (clean, literals, joined) = Scan(sql);
        // Names that are never harmless, wherever they hide.
        foreach (var (name, code, message) in ForbiddenNames)
        {
            if (clean.Contains(name, StringComparison.OrdinalIgnoreCase) || literals.Contains(name, StringComparison.OrdinalIgnoreCase) || joined.Contains(name, StringComparison.OrdinalIgnoreCase))
                hits.Add(new(SqlRiskKind.Forbidden, code, message, LineOf(sql, name) + lineOffset));
        }
        if (joined.Contains("dropdatabase", StringComparison.OrdinalIgnoreCase) && DropDatabaseText.IsMatch(JoinedWithSpaces(sql)))
            hits.Add(new(SqlRiskKind.Forbidden, "drop_database", "DROP DATABASE deletes a whole database", 0));

        if (sql.Length > MaxParseChars || depth >= MaxDepth) { Patterns(clean, sql, hits, lineOffset); return false; }

        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        var tree = parser.Parse(reader, out var errors);
        if (errors.Count > 0 || tree is null)
        {
            // SQLCMD lines (:setvar, :r) and engine-specific syntax: fall back to patterns rather than guess.
            Patterns(clean, sql, hits, lineOffset);
            return false;
        }
        var v = new RiskVisitor(hits, lineOffset);
        tree.Accept(v);
        // Dynamic SQL: every literal long enough to be a statement is classified on its own, as is the concatenation of adjacent literals.
        foreach (var lit in v.Literals.Distinct())
            if (LooksLikeSql(lit)) AssessInto(lit, hits, depth + 1, lineOffset);
        foreach (var lit in v.Joined)
            if (LooksLikeSql(lit)) AssessInto(lit, hits, depth + 1, lineOffset);
        return true;
    }

    private static void Patterns(string clean, string original, List<SqlRiskHit> hits, int lineOffset)
    {
        if (DropDatabaseText.IsMatch(clean)) hits.Add(new(SqlRiskKind.Forbidden, "drop_database", "DROP DATABASE deletes a whole database", LineOfRegex(original, DropDatabaseText) + lineOffset));
        if (ShutdownText.IsMatch(clean)) hits.Add(new(SqlRiskKind.Forbidden, "shutdown", "SHUTDOWN stops the SQL Server service", LineOfRegex(original, ShutdownText) + lineOffset));
        foreach (var (rx, code, message) in DestructiveText)
            if (rx.IsMatch(clean)) hits.Add(new(SqlRiskKind.Destructive, code, message, LineOfRegex(original, rx) + lineOffset));
        // DELETE/UPDATE without WHERE cannot be judged reliably without parsing: unreadable scripts that change rows are treated as destructive.
        if (Regex.IsMatch(clean, @"\b(DELETE|UPDATE|MERGE)\b", RegexOptions.IgnoreCase, RegexBudget))
            hits.Add(new(SqlRiskKind.Destructive, "unparsed_change", "changes rows in a script the checker could not fully read", 0));
    }

    private static bool LooksLikeSql(string s) =>
        s.Length >= 8 && Regex.IsMatch(s, @"\b(SELECT|INSERT|UPDATE|DELETE|MERGE|DROP|TRUNCATE|ALTER|CREATE|EXEC|EXECUTE|SHUTDOWN|RESTORE|DBCC|GRANT)\b", RegexOptions.IgnoreCase, RegexBudget);

    /// <summary>
    /// One pass over the text: <c>clean</c> = code without comments and literals, names unwrapped from [] and "";
    /// <c>literals</c> = every string literal's content separated by spaces; <c>joined</c> = everything (code names + literal contents) with
    /// whitespace, quotes, plus signs and brackets removed, so split names come back together.
    /// </summary>
    internal static (string Clean, string Literals, string Joined) Scan(string sql)
    {
        var clean = new StringBuilder(sql.Length);
        var lits = new StringBuilder();
        var joined = new StringBuilder(sql.Length);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { while (i < sql.Length && sql[i] != '\n') i++; clean.Append(' '); continue; }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var depth = 0;
                while (i < sql.Length)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; continue; }
                    if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; i += 2; if (depth == 0) break; continue; }
                    i++;
                }
                clean.Append(' ');
                continue;
            }
            if (c == '\'' || (c is 'N' or 'n' && i + 1 < sql.Length && sql[i + 1] == '\'' && (i == 0 || !char.IsLetterOrDigit(sql[i - 1]))))
            {
                if (c != '\'') i++;
                i++;
                var start = lits.Length;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'') { if (i + 1 < sql.Length && sql[i + 1] == '\'') { lits.Append('\''); i += 2; continue; } i++; break; }
                    lits.Append(sql[i]); i++;
                }
                var content = lits.ToString(start, lits.Length - start);
                lits.Append(' ');
                foreach (var ch in content) if (!char.IsWhiteSpace(ch) && ch is not ('[' or ']' or '"' or '\'')) joined.Append(char.ToLowerInvariant(ch));
                clean.Append(" '' ");
                continue;
            }
            if (c is '[' or '"')
            {
                var close = c == '[' ? ']' : '"';
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == close) { if (i + 1 < sql.Length && sql[i + 1] == close) { clean.Append(close); joined.Append(close); i += 2; continue; } i++; break; }
                    clean.Append(sql[i]); if (!char.IsWhiteSpace(sql[i])) joined.Append(char.ToLowerInvariant(sql[i])); i++;
                }
                continue;
            }
            clean.Append(c);
            if (!char.IsWhiteSpace(c) && c != '+') joined.Append(char.ToLowerInvariant(c));
            i++;
        }
        return (clean.ToString(), lits.ToString(), joined.ToString());
    }

    /// <summary>The literal contents joined (for "'DROP DATA' + 'BASE x'") with code kept, spaces normalised.</summary>
    private static string JoinedWithSpaces(string sql)
    {
        var (clean, literals, _) = Scan(sql);
        return clean + " " + literals.Replace("' + '", "");
    }

    private static int LineOf(string text, string needle)
    {
        var at = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? 0 : 1 + text.AsSpan(0, at).Count('\n');
    }

    private static int LineOfRegex(string text, Regex rx)
    {
        var m = rx.Match(text);
        return m.Success ? 1 + text.AsSpan(0, m.Index).Count('\n') : 0;
    }

    private sealed class RiskVisitor(List<SqlRiskHit> hits, int lineOffset) : TSqlFragmentVisitor
    {
        public readonly List<string> Literals = new();
        public readonly List<string> Joined = new();

        private void Add(SqlRiskKind kind, string code, string message, TSqlFragment f) => hits.Add(new(kind, code, message, f.StartLine + lineOffset));

        public override void Visit(ShutdownStatement node) => Add(SqlRiskKind.Forbidden, "shutdown", "SHUTDOWN stops the SQL Server service", node);
        public override void Visit(DropDatabaseStatement node) => Add(SqlRiskKind.Forbidden, "drop_database", "DROP DATABASE deletes a whole database", node);
        public override void Visit(DropTableStatement node) => Add(SqlRiskKind.Destructive, "drop_table", "DROP TABLE removes a table and its rows", node);
        public override void Visit(TruncateTableStatement node) => Add(SqlRiskKind.Destructive, "truncate", "TRUNCATE TABLE removes every row", node);
        // Only a real restore overwrites anything; VERIFYONLY / HEADERONLY / FILELISTONLY / LABELONLY just read a backup file.
        public override void Visit(RestoreStatement node)
        {
            if (node.Kind is RestoreStatementKind.Database or RestoreStatementKind.TransactionLog)
                Add(SqlRiskKind.Destructive, "restore", "RESTORE overwrites a database", node);
        }
        public override void Visit(DropSchemaStatement node) => Add(SqlRiskKind.Destructive, "drop_schema", "DROP SCHEMA removes a schema", node);
        public override void Visit(AlterTableDropTableElementStatement node)
        {
            if (node.AlterTableDropTableElements.Any(e => e.TableElementType == TableElementType.Column))
                Add(SqlRiskKind.Destructive, "drop_column", "dropping a column removes its data", node);
        }
        public override void Visit(AlterDatabaseSetStatement node)
        {
            if (Regex.IsMatch(Text(node), @"\b(OFFLINE|EMERGENCY|SINGLE_USER)\b", RegexOptions.IgnoreCase, RegexBudget))
                Add(SqlRiskKind.Destructive, "db_state", "takes a database offline or out of normal use", node);
        }
        public override void Visit(DbccStatement node)
        {
            if (Regex.IsMatch(Text(node), @"\bREPAIR_ALLOW_DATA_LOSS\b", RegexOptions.IgnoreCase, RegexBudget))
                Add(SqlRiskKind.Destructive, "repair_loss", "a repair that may lose data", node);
        }
        public override void Visit(DeleteSpecification node)
        {
            if (node.WhereClause is null) Add(SqlRiskKind.Destructive, "delete_all", "DELETE without WHERE removes every row", node);
        }
        public override void Visit(UpdateSpecification node)
        {
            if (node.WhereClause is null) Add(SqlRiskKind.Destructive, "update_all", "UPDATE without WHERE changes every row", node);
        }
        public override void Visit(MergeSpecification node)
        {
            if (node.ActionClauses.Any(a => a.Action is DeleteMergeAction && a.Condition == MergeCondition.NotMatchedBySource))
                Add(SqlRiskKind.Destructive, "merge_delete", "MERGE ... WHEN NOT MATCHED BY SOURCE THEN DELETE removes rows", node);
        }
        public override void Visit(StringLiteral node) { if (node.Value is { Length: > 0 } s) Literals.Add(s); }
        // EXEC('TRUNC' + 'ATE TABLE x') parses as a list of strings, not as an addition: join them too.
        public override void Visit(ExecutableStringList node)
        {
            if (node.Strings.Count > 1) Joined.Add(string.Concat(node.Strings.Select(v => v is StringLiteral s ? s.Value : " ")));
        }
        public override void Visit(BinaryExpression node)
        {
            // 'DROP ' + 'TABLE x': the joined text of adjacent literals is classified too.
            if (node.BinaryExpressionType != BinaryExpressionType.Add) return;
            var parts = new List<string>();
            Collect(node, parts);
            if (parts.Count > 1) Joined.Add(string.Concat(parts));
        }

        private static void Collect(ScalarExpression e, List<string> parts)
        {
            switch (e)
            {
                case StringLiteral s: parts.Add(s.Value); break;
                case BinaryExpression b when b.BinaryExpressionType == BinaryExpressionType.Add: Collect(b.FirstExpression, parts); Collect(b.SecondExpression, parts); break;
                case ParenthesisExpression p: Collect(p.Expression, parts); break;
                default: parts.Add(" "); break;
            }
        }

        private static string Text(TSqlFragment f)
        {
            if (f.ScriptTokenStream is null || f.FirstTokenIndex < 0) return "";
            var sb = new StringBuilder();
            for (var i = f.FirstTokenIndex; i <= f.LastTokenIndex && i < f.ScriptTokenStream.Count; i++) sb.Append(f.ScriptTokenStream[i].Text);
            return sb.ToString();
        }
    }
}
