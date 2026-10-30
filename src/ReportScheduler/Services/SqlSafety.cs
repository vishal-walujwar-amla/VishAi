using System.Text.RegularExpressions;

namespace ReportScheduler.Services;

public sealed class ReportQueryBlockedException(string message) : Exception(message);

/// <summary>
/// First line of defence against accidental writes. The REAL protection is running reports
/// with a read-only database user (db_datareader) — see sql/create-readonly-reporting-user.sql.
/// </summary>
/// <summary>
/// Blanks comments and replaces literals / quoted names in ONE left-to-right pass, the way SQL Server tokenises. Stripping them one kind at a time
/// let "SELECT '--'; EXEC xp_cmdshell 'x'; --'" hide the second statement behind a comment marker that is really inside a string.
/// </summary>
public static class SqlTokens
{
    private static readonly Regex Token = new(@"--[^\r\n]*|/\*.*?(?:\*/|\z)|N?'(?:[^']|'')*(?:'|\z)|\[(?:[^\]]|\]\])*(?:\]|\z)|""(?:[^""]|"""")*(?:""|\z)",
        RegexOptions.Compiled | RegexOptions.Singleline);

    public static string Clean(string? sql) => Token.Replace(sql ?? "", m => m.Value[0] switch
    {
        '-' or '/' => " ",
        '[' or '"' => "[x]",
        _ => "''"
    });
}

public static class SqlSafety
{
    public static readonly string[] DefaultBlocked =
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "DROP", "ALTER", "TRUNCATE", "CREATE",
        "GRANT", "REVOKE", "DENY", "BACKUP", "RESTORE", "SHUTDOWN", "DBCC", "KILL",
        "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "BULK", "XP_CMDSHELL", "RECONFIGURE"
    };


    public static void EnsureAllowed(string sql, IEnumerable<string>? blocked)
    {
        if (string.IsNullOrWhiteSpace(sql))
            throw new ReportQueryBlockedException("The query is empty.");

        var cleaned = SqlTokens.Clean(sql);   // [Update Date] etc. are fine

        var list = blocked?.Where(k => !string.IsNullOrWhiteSpace(k)).ToArray();
        if (list is null || list.Length == 0) list = DefaultBlocked;

        foreach (var kw in list)
        {
            if (Regex.IsMatch(cleaned, $@"(?<![\w@#$]){Regex.Escape(kw.Trim())}(?![\w$])", RegexOptions.IgnoreCase))
                throw new ReportQueryBlockedException(
                    $"The query contains the blocked keyword '{kw.Trim().ToUpperInvariant()}'. Report queries must be read-only " +
                    "(adjust Reporting:BlockedKeywords if you really need it).");
        }
    }
}
