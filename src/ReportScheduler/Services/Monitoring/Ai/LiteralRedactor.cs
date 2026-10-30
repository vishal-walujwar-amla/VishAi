using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Monitoring.Ai;

/// <summary>
/// Replaces string and numeric literals in SQL text with placeholders so customer values (names, e-mail addresses, ids...) never leave the server.
/// Identifiers, parameters and structure stay, which is what query tuning needs.
/// </summary>
public static class LiteralRedactor
{
    private static readonly Regex Strings = new(@"N?'(?:[^']|'')*'", RegexOptions.Compiled);
    private static readonly Regex Hex = new(@"\b0x[0-9A-Fa-f]+\b", RegexOptions.Compiled);
    private static readonly Regex Numbers = new(@"(?<![\w@#.\[\]])\d+(?:\.\d+)?(?![\w\]])", RegexOptions.Compiled);

    public static string Redact(string? sql, int maxLength = 1500)
    {
        if (string.IsNullOrEmpty(sql)) return "";
        var s = Strings.Replace(sql, "'?'");
        s = Hex.Replace(s, "?");
        s = Numbers.Replace(s, "?");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length <= maxLength ? s : s[..maxLength] + " …[truncated]";
    }

    /// <summary>Same whitespace clean-up and length cap, but keeps the literals (used when redaction is switched off in settings).</summary>
    public static string Compact(string? sql, int maxLength = 1500)
    {
        if (string.IsNullOrEmpty(sql)) return "";
        var s = Regex.Replace(sql, @"\s+", " ").Trim();
        return s.Length <= maxLength ? s : s[..maxLength] + " …[truncated]";
    }
}
