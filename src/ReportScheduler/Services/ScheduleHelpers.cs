using System.Text.RegularExpressions;
using Cronos;
using MimeKit;

namespace ReportScheduler.Services;

public static class TimeZoneHelper
{
    /// <summary>Accepts Windows ("India Standard Time") or IANA ("Asia/Kolkata") ids on any OS.</summary>
    public static TimeZoneInfo Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win)) return TimeZoneInfo.FindSystemTimeZoneById(win);
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana)) return TimeZoneInfo.FindSystemTimeZoneById(iana);
        throw new TimeZoneNotFoundException($"Unknown time zone '{id}'.");
    }

    public static bool IsValid(string? id)
    {
        try { Find(id); return !string.IsNullOrWhiteSpace(id); } catch { return false; }
    }
}

public static class CronHelper
{
    public static CronExpression Parse(string expression)
    {
        var parts = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return CronExpression.Parse(string.Join(' ', parts), parts.Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
    }

    public static bool TryValidate(string? expression, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(expression)) { error = "Schedule is required."; return false; }
        try { Parse(expression); return true; }
        catch (Exception ex) { error = $"Invalid cron expression: {ex.Message}"; return false; }
    }

    /// <summary>Next N run times, expressed in the report's local time zone.</summary>
    public static List<DateTime> NextRuns(string expression, string timeZoneId, int count = 3)
    {
        var result = new List<DateTime>();
        var cron = Parse(expression);
        var tz = TimeZoneHelper.Find(timeZoneId);
        var from = DateTime.UtcNow;
        for (var i = 0; i < count; i++)
        {
            var next = cron.GetNextOccurrence(from, tz);
            if (next is null) break;
            result.Add(TimeZoneInfo.ConvertTimeFromUtc(next.Value, tz));
            from = next.Value;
        }
        return result;
    }

    /// <summary>Common presets shown as buttons in the report editor.</summary>
    public static readonly (string Label, string Cron)[] Presets =
    {
        ("Every hour", "0 * * * *"),
        ("Daily 9:00 AM", "0 9 * * *"),
        ("Weekdays 8:30 AM", "30 8 * * 1-5"),
        ("Every Monday 9:00 AM", "0 9 * * 1"),
        ("1st of month 7:00 AM", "0 7 1 * *"),
        ("Twice daily 9 AM & 6 PM", "0 9,18 * * *")
    };
}

public static class EmailListHelper
{
    public static List<string> Split(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? new List<string>()
            : Regex.Split(value, @"[;,\r\n]+").Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Returns the invalid addresses (empty list = all good).</summary>
    public static List<string> Invalid(string? value) =>
        Split(value).Where(a => !MailboxAddress.TryParse(a, out var mb) || !mb.Address.Contains('@')).ToList();
}
