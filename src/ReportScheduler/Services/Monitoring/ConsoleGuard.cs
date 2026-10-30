using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Monitoring;

/// <summary>
/// Classifies console T-SQL. This is a safety net against accidents, not a security boundary: the real limit is what the connection's
/// SQL login is allowed to do, and read-only runs are additionally wrapped in a transaction that is always rolled back.
/// </summary>
public static class ConsoleGuard
{
    private static readonly Regex GoLine = new(@"^[ \t]*GO[ \t]*(\d+)?[ \t]*(--.*)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    /// <summary>Words that make a statement a change (or make it run something we cannot inspect). Blocked unless "Allow changes" is on.</summary>
    public static readonly string[] WriteKeywords =
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "DROP", "ALTER", "TRUNCATE", "CREATE", "GRANT", "REVOKE", "DENY",
        "BACKUP", "RESTORE", "DBCC", "KILL", "EXEC", "EXECUTE", "INTO", "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "BULK",
        "RECONFIGURE", "SHUTDOWN", "UPDATETEXT", "WRITETEXT", "ENABLE", "DISABLE"
    };

    /// <summary>Never allowed, even with "Allow changes".</summary>
    public static readonly string[] AlwaysBlocked = { "SHUTDOWN", "XP_CMDSHELL" };

    private static readonly Regex DropDatabase = new(@"(?<![\w@#$])DROP\s+DATABASE(?![\w$])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Clean(string sql)
    {
        return SqlTokens.Clean(sql);
    }

    private static bool HasWord(string cleaned, string word) =>
        Regex.IsMatch(cleaned, $@"(?<![\w@#$]){Regex.Escape(word)}(?![\w$])", RegexOptions.IgnoreCase);

    /// <summary>Returns the offending keyword if the text is not read-only, else null.</summary>
    public static string? FindWriteKeyword(string sql)
    {
        var cleaned = Clean(sql);
        return WriteKeywords.FirstOrDefault(k => HasWord(cleaned, k));
    }

    /// <summary>Returns a reason when the text must never run, even with changes allowed.</summary>
    public static string? FindForbidden(string sql)
    {
        var cleaned = Clean(sql);
        foreach (var k in AlwaysBlocked)
            if (HasWord(cleaned, k)) return $"'{k}' is never allowed from this tool.";
        if (DropDatabase.IsMatch(cleaned)) return "DROP DATABASE is never allowed from this tool.";
        return null;
    }

    /// <summary>Splits on GO separator lines (SSMS style). Empty batches are dropped.</summary>
    public static List<string> SplitBatches(string sql)
    {
        var text = sql ?? "";
        var batches = new List<string>();
        var start = 0;
        foreach (Match m in GoLine.Matches(text))
        {
            if (m.Index > start) AddBatch(text[start..m.Index]);
            start = m.Index + m.Length;
        }
        AddBatch(text[start..]);
        return batches;

        void AddBatch(string b)
        {
            if (!string.IsNullOrWhiteSpace(b)) batches.Add(b.Trim());
        }
    }
}
