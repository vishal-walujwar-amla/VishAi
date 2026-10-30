using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Monitoring.Ai;

public sealed record ScriptCheck(bool Ok, string Kind, string? Reason, string Normalized);

/// <summary>
/// Output of an AI model is untrusted text. "Apply" may only run a script that is exactly ONE statement of a small, fixed set of
/// non-destructive tuning operations, written with bracket-quoted identifiers. Everything else is shown as advice only.
/// Allowed: CREATE INDEX, UPDATE STATISTICS, ALTER INDEX REBUILD/REORGANIZE, Query Store force/unforce plan, sp_recompile.
/// Never allowed: DROP, DELETE/UPDATE data, ALTER TABLE, permissions, configuration, multiple statements, comments.
/// </summary>
public static class TuningScriptValidator
{
    // [identifier]: no closing bracket, quotes, semicolons or comment characters inside, so nothing can break out of the quoting.
    private const string Id = @"\[[^\[\]\r\n'"";\-/*]{1,128}\]";
    private const string Obj = Id + @"\." + Id;                                   // [schema].[table]  (two-part only: runs in the chosen database)
    private const string Col = Id + @"(?:\s+(?:ASC|DESC))?";
    private const string ColList = @"\(\s*" + Col + @"(?:\s*,\s*" + Col + @")*\s*\)";
    private const string IndexOpt = @"(?:ONLINE\s*=\s*(?:ON|OFF)|SORT_IN_TEMPDB\s*=\s*(?:ON|OFF)|MAXDOP\s*=\s*\d{1,3}|FILLFACTOR\s*=\s*\d{1,3}|DATA_COMPRESSION\s*=\s*(?:NONE|ROW|PAGE)|RESUMABLE\s*=\s*(?:ON|OFF)|PAD_INDEX\s*=\s*(?:ON|OFF))";
    private const string WithOpts = @"(?:\s+WITH\s*\(\s*" + IndexOpt + @"(?:\s*,\s*" + IndexOpt + @")*\s*\))?";

    private static readonly (string Kind, Regex Pattern)[] Allowed =
    {
        ("CREATE INDEX", Make(@"CREATE\s+(?:UNIQUE\s+)?(?:NONCLUSTERED\s+)?INDEX\s+" + Id + @"\s+ON\s+" + Obj + @"\s*" + ColList
                              + @"(?:\s*INCLUDE\s*" + ColList + @")?" + WithOpts)),
        ("UPDATE STATISTICS", Make(@"UPDATE\s+STATISTICS\s+" + Obj + @"(?:\s+" + Id + @")?(?:\s+WITH\s+(?:FULLSCAN|RESAMPLE|SAMPLE\s+\d{1,3}\s+PERCENT))?")),
        ("ALTER INDEX", Make(@"ALTER\s+INDEX\s+(?:" + Id + @"|ALL)\s+ON\s+" + Obj + @"\s+(?:REBUILD|REORGANIZE)" + WithOpts)),
        ("FORCE PLAN", Make(@"EXEC(?:UTE)?\s+sp_query_store_(?:force|unforce)_plan\s+@query_id\s*=\s*\d{1,12}\s*,\s*@plan_id\s*=\s*\d{1,12}")),
        ("RECOMPILE", Make(@"EXEC(?:UTE)?\s+sp_recompile\s+N?'" + Obj + @"'")),
    };

    private static Regex Make(string body) => new(@"^\s*" + body + @"\s*;?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static ScriptCheck Validate(string? script)
    {
        if (string.IsNullOrWhiteSpace(script)) return new(false, "", "No script.", "");
        var s = script.Trim();
        if (s.Length > 4000) return new(false, "", "The script is too long to be a single tuning statement.", s);
        if (s.Contains("--") || s.Contains("/*") || s.Contains("*/")) return new(false, "", "Comments are not allowed in an auto-applied script.", s);
        if (s.IndexOf(';') is var semi && semi >= 0 && semi != s.Length - 1) return new(false, "", "Only one statement is allowed.", s);

        foreach (var (kind, pattern) in Allowed)
            if (pattern.IsMatch(s)) return new(true, kind, null, s.TrimEnd(';', ' ', '\r', '\n', '\t'));

        return new(false, "", "Not one of the allowed tuning statements (CREATE INDEX, UPDATE STATISTICS, ALTER INDEX REBUILD/REORGANIZE, Query Store force/unforce plan, sp_recompile) with [bracketed] [schema].[object] names. Run it yourself from the console if you still want it.", s);
    }
}
