using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.PostMigration;
using ReportScheduler.Services.ZnodeUpgrade;

namespace ReportScheduler.Services.ScriptJobs;

public sealed record SjIssue(int? Step, string Text, bool Blocking);

/// <summary>A step as the editor sends it (and as the rules see it).</summary>
public sealed record SjStepDef(int Seq, string? Name, string? TargetRef, string? TargetDb, string? Script, string? OnFailure, int RetryCount, int RetryDelaySeconds, int TimeoutSeconds, bool Enabled, bool UseTransaction = true);

/// <summary>Pure rules of scheduled script jobs, unit-tested.</summary>
public static class SjLogic
{
    public const int MaxSteps = 50;
    public const int MaxScriptChars = 2 * 1024 * 1024;
    public static readonly string[] NotifyChoices = { "never", "failure", "always" };
    private static readonly Regex ValidName = new(@"^[^<>""\\/\u0000-\u001F]{1,100}$", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"^[^@\s,;<>""]+@[^@\s,;<>""]+\.[^@\s,;<>""]+$", RegexOptions.Compiled);
    private static readonly string[] Days = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };

    public static string? CheckName(string? name, string what = "job")
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return $"Give the {what} a name.";
        if (n.Length > 100) return $"A {what} name has at most 100 characters.";
        return ValidName.IsMatch(n) ? null : $"A {what} name cannot contain < > \" / \\ or control characters.";
    }

    public static string NormalFailure(string? v) => string.Equals(v, "continue", StringComparison.OrdinalIgnoreCase) ? "continue" : "stop";

    public static string? CheckCron(string? cron)
    {
        if (string.IsNullOrWhiteSpace(cron)) return null;
        if (cron.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5) return "The schedule needs five fields: minute hour day-of-month month day-of-week.";
        try { Cronos.CronExpression.Parse(cron.Trim()); return null; }
        catch (Exception) { return "The schedule is not a valid cron expression (minute hour day-of-month month day-of-week)."; }
    }

    public static TimeZoneInfo? Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); } catch (Exception) { return null; }
    }

    /// <summary>The addresses of a "a@x.com; b@y.com" list, or the first bad one.</summary>
    public static (List<string> Emails, string? Error) ParseEmails(string? text)
    {
        var list = (text ?? "").Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count > 20) return (list, "At most 20 e-mail addresses.");
        var bad = list.FirstOrDefault(e => e.Length > 200 || !Email.IsMatch(e));
        return (list, bad is null ? null : $"\"{bad}\" is not an e-mail address.");
    }

    /// <summary>
    /// Everything that stops a job from being saved or approved: names, the schedule, and for every step the target, the limits and the script
    /// itself (statements never allowed, unsplittable SQLCMD, USE of another database). Warnings (Blocking = false) are shown but allowed.
    /// </summary>
    public static List<SjIssue> Validate(string? name, string? cron, string? timeZone, string? notifyOn, string? notifyEmails, IReadOnlyList<SjStepDef> steps)
    {
        var issues = new List<SjIssue>();
        if (CheckName(name) is { } n) issues.Add(new(null, n, true));
        if ((notifyEmails ?? "").Length > 4000) issues.Add(new(null, "The e-mail list is too long.", true));
        if (CheckCron(cron) is { } c) issues.Add(new(null, c, true));
        if (Zone(timeZone) is null) issues.Add(new(null, $"The time zone \"{timeZone}\" is not known on this server.", true));
        if (!NotifyChoices.Contains(notifyOn ?? "", StringComparer.OrdinalIgnoreCase)) issues.Add(new(null, "Choose when to send an e-mail: never, on failure or always.", true));
        var (emails, emailError) = ParseEmails(notifyEmails);
        if (emailError is not null) issues.Add(new(null, emailError, true));
        if (!string.Equals(notifyOn, "never", StringComparison.OrdinalIgnoreCase) && emails.Count == 0) issues.Add(new(null, "No e-mail address is set, so nobody is told how runs end.", false));
        if (steps.Count == 0) { issues.Add(new(null, "Add at least one step.", true)); return issues; }
        if (steps.Count > MaxSteps) issues.Add(new(null, $"A job has at most {MaxSteps} steps.", true));
        if (!steps.Any(s => s.Enabled)) issues.Add(new(null, "Every step is disabled: enable at least one.", true));
        foreach (var s in steps)
        {
            var at = s.Seq;
            if (CheckName(s.Name, "step") is { } sn) issues.Add(new(at, sn, true));
            if (!ZupService.IsValidRef(s.TargetRef)) issues.Add(new(at, "Choose the instance this step runs on.", true));
            if (!MonitorTargets.IsValidDatabaseName(s.TargetDb)) issues.Add(new(at, "Choose the database this step runs in.", true));
            if (s.RetryCount is < 0 or > 10) issues.Add(new(at, "Retries must be between 0 and 10.", true));
            if (s.RetryDelaySeconds is < 0 or > 3600) issues.Add(new(at, "The wait between retries must be between 0 and 3600 seconds.", true));
            if (s.TimeoutSeconds is < 10 or > 86400) issues.Add(new(at, "The timeout must be between 10 seconds and 24 hours.", true));
            var script = s.Script ?? "";
            if (script.Trim().Length == 0) { issues.Add(new(at, "The step has no script.", true)); continue; }
            if (script.Length > MaxScriptChars) { issues.Add(new(at, "The script is larger than 2 MB.", true)); continue; }
            issues.AddRange(CheckScript(at, script, s.TargetDb));
            if (LinkedServerRefs(script) is { Count: > 0 } linked)
                issues.Add(new(at, $"Uses linked server {string.Join(", ", linked)}: this step runs batch by batch without a wrapping transaction (like SSMS), because a write through a linked server inside a transaction needs a distributed transaction, which Azure SQL Database does not support. A failure part-way leaves earlier batches committed.", false));
            else if (!s.UseTransaction) issues.Add(new(at, "Runs batch by batch without a wrapping transaction: a failure part-way leaves earlier batches committed.", false));
            if (!s.Enabled) issues.Add(new(at, "This step is disabled and will be skipped.", false));
        }
        return issues;
    }

    /// <summary>The checks on one script that run again right before it executes (the database may have been renamed, the rules may be stricter now).</summary>
    public static List<SjIssue> CheckScript(int? at, string script, string? database)
    {
        var issues = new List<SjIssue>();
        if (ConsoleGuard.FindForbidden(script) is { } never) issues.Add(new(at, never, true));
        var a = PmLogic.Analyze(script);
        foreach (var p in a.Problems) issues.Add(new(at, $"Line {p.Line}: {p.Text}", p.Blocking));
        foreach (var u in a.UseTargets.Distinct(StringComparer.OrdinalIgnoreCase))
            if (!u.Equals(database ?? "", StringComparison.OrdinalIgnoreCase))
                issues.Add(new(at, $"USE {u}: a step may only use the database it runs in ({database}). Make a separate step for {u}.", true));
        if (a.ExecutableBatches == 0) issues.Add(new(at, "The script contains no statement.", true));
        return issues;
    }

    /// <summary>
    /// What an approval covers: every step's order, target, script and failure handling, plus the schedule and the e-mail recipients
    /// (an on-demand job must not start running every minute, and error text must not go to a new address, without a new approval).
    /// Changing any of it needs a new approval before the job runs again; the name, description and the on/off switch are not part of it.
    /// </summary>
    public static string Hash(IEnumerable<SjStepDef> steps, string? cron = null, string? timeZone = null, string? notifyEmails = null)
    {
        var sb = new StringBuilder();
        var emails = string.Join(";", ParseEmails(notifyEmails).Emails.Select(e => e.ToLowerInvariant()).OrderBy(e => e, StringComparer.Ordinal));
        if (!string.IsNullOrWhiteSpace(cron) || emails.Length > 0)   // on-demand jobs without recipients hash exactly as before
            sb.Append("schedule\u001F").Append((cron ?? "").Trim()).Append('\u001F').Append(string.IsNullOrWhiteSpace(cron) ? "" : (timeZone ?? "UTC").Trim()).Append('\u001F').Append(emails).Append('\u001E');
        foreach (var s in steps.OrderBy(x => x.Seq))
            sb.Append(s.Seq).Append('\u001F').Append(s.TargetRef).Append('\u001F').Append((s.TargetDb ?? "").Trim().ToLowerInvariant()).Append('\u001F')
              .Append(NormalFailure(s.OnFailure)).Append('\u001F').Append(s.RetryCount).Append('\u001F').Append(s.RetryDelaySeconds).Append('\u001F')
              .Append(s.TimeoutSeconds).Append('\u001F').Append(s.Enabled ? 1 : 0).Append('\u001F').Append((s.Script ?? "").Replace("\r\n", "\n"))
              .Append(s.UseTransaction ? "" : "\u001Fnotran")   // only when off, so approvals made before the option existed stay valid
              .Append('\u001E');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    // Atomic groups (?>...) keep every pattern linear: a 2 MB script with long runs of spaces must never cost more than one pass (ReDoS).
    // The timeout is a second line of defence.
    private static readonly TimeSpan RegexBudget = TimeSpan.FromSeconds(2);
    private const string Id = @"(?>\[(?:[^\]]|\]\])+\]|""[^""]+""|[A-Za-z_][\w@#$]*)";
    private const string Ws = @"(?>\s*)";
    private static readonly Regex FourPart = new($@"(?<![\w\].@#$""])({Id}){Ws}\.{Ws}{Id}{Ws}\.{Ws}(?:{Id}{Ws})?\.{Ws}(?!(?:value|query|nodes|exist|modify){Ws}\()({Id})(?!{Ws}\.)", RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexBudget);
    private static readonly Regex OpenQuery = new($@"\bOPENQUERY{Ws}\({Ws}({Id})", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexBudget);
    private static readonly Regex AdHoc = new(@"\b(OPENDATASOURCE|OPENROWSET)(?>\s*)\(", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexBudget);
    private static readonly Regex ExecAt = new($@"\){Ws}AT(?>\s+)({Id})", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexBudget);

    /// <summary>
    /// Linked servers a script reads or writes through: four-part names (Server.Db.dbo.Table), OPENQUERY, OPENDATASOURCE/OPENROWSET,
    /// EXEC (...) AT Server, and any name of <paramref name="linkedServers"/> (the server's own sys.servers list) used as a prefix.
    /// Comments and string literals are ignored. Such a step cannot run inside a local transaction when the other side is Azure SQL Database.
    /// </summary>
    public static List<string> LinkedServerRefs(string script, IEnumerable<string>? linkedServers = null)
    {
        var code = ZupFacts.Code(script ?? "", keepStrings: false);
        var found = new List<string>();
        void Add(string raw) { var n = Unquote(raw); if (!found.Contains(n, StringComparer.OrdinalIgnoreCase)) found.Add(n); }
        try
        {
            foreach (Match m in FourPart.Matches(code)) Add(m.Groups[1].Value);
            foreach (Match m in OpenQuery.Matches(code)) Add(m.Groups[1].Value);
            foreach (Match m in ExecAt.Matches(code)) Add(m.Groups[1].Value);
            foreach (Match m in AdHoc.Matches(code)) Add(m.Groups[1].Value.ToUpperInvariant());
            foreach (var ls in (linkedServers ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Take(200))
                if (Regex.IsMatch(code, $@"(?<![\w\].@#$])(?:\[{Regex.Escape(ls.Replace("]", "]]"))}\]|{Regex.Escape(ls)}(?![\w@#$])){Ws}\.", RegexOptions.IgnoreCase, RegexBudget)) Add(ls);
        }
        catch (RegexMatchTimeoutException) { Add(TooComplex); }
        return found;
    }

    /// <summary>Reported when the linked-server check ran out of time: the step then runs without a wrapping transaction (the safe side for MSDTC).</summary>
    public const string TooComplex = "(not determined: script too complex to check)";

    private static string Unquote(string id) => id.Length > 1 && id[0] == '[' ? id[1..^1].Replace("]]", "]") : id.Length > 1 && id[0] == '"' ? id[1..^1] : id;

    /// <summary>SQL Server errors that mean "this needed a distributed transaction and could not get one" (MSDTC missing, or Azure SQL Database on the other side).</summary>
    public static bool IsDistributedTransactionError(IEnumerable<int> numbers) => numbers.Any(n => n is 7391 or 7395 or 8501 or 8522 or 8524 or 8525 or 3910);   // 3910: the same promotion through a loopback linked server

    public static string PlatformOf(int engineEdition) => engineEdition switch { 5 => "AzureSqlDatabase", 8 => "ManagedInstance", _ => "SqlServer" };

    /// <summary>The next times the schedule fires, in UTC, within the window (at most <paramref name="max"/>).</summary>
    public static List<DateTime> Occurrences(string? cron, string? timeZone, DateTime fromUtc, DateTime toUtc, int max = 200)
    {
        if (string.IsNullOrWhiteSpace(cron) || CheckCron(cron) is not null || Zone(timeZone) is not { } tz) return new();
        var e = Cronos.CronExpression.Parse(cron.Trim());
        return e.GetOccurrences(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc), DateTime.SpecifyKind(toUtc, DateTimeKind.Utc), tz, fromInclusive: false).Take(max).ToList();
    }

    public static DateTime? Next(string? cron, string? timeZone, DateTime fromUtc)
    {
        if (string.IsNullOrWhiteSpace(cron) || CheckCron(cron) is not null || Zone(timeZone) is not { } tz) return null;
        return Cronos.CronExpression.Parse(cron.Trim()).GetNextOccurrence(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc), tz);
    }

    /// <summary>The schedule in words for the shapes the editor builds; anything else is shown as its cron text.</summary>
    public static string Describe(string? cron, string? timeZone = null)
    {
        if (string.IsNullOrWhiteSpace(cron)) return "On demand only";
        var f = cron.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var zone = string.IsNullOrWhiteSpace(timeZone) || timeZone == "UTC" ? " (UTC)" : $" ({timeZone})";
        if (f.Length != 5) return "cron " + cron;
        string? At() => int.TryParse(f[0], out var m) && int.TryParse(f[1], out var h) && m is >= 0 and < 60 && h is >= 0 and < 24 ? $"{h:00}:{m:00}" : null;
        var rest = f[2] == "*" && f[3] == "*";
        if (f[0].StartsWith("*/") && f[1] == "*" && rest && f[4] == "*") return $"Every {f[0][2..]} minutes";
        if (f[0] == "*" && f[1] == "*" && rest && f[4] == "*") return "Every minute";
        if (int.TryParse(f[0], out var mm) && f[1] == "*" && rest && f[4] == "*") return $"Every hour at :{mm:00}";
        if (int.TryParse(f[0], out var m2) && f[1].StartsWith("*/") && rest && f[4] == "*") return $"Every {f[1][2..]} hours at :{m2:00}";
        if (At() is { } t)
        {
            if (rest && f[4] == "*") return $"Daily at {t}" + zone;
            if (rest && f[4] == "1-5") return $"Weekdays at {t}" + zone;
            if (rest && DayList(f[4]) is { } d) return $"Weekly on {d} at {t}" + zone;
            if (int.TryParse(f[2], out var dom) && f[3] == "*" && f[4] == "*") return $"Monthly on day {dom} at {t}" + zone;
        }
        return "cron " + cron.Trim() + zone;
    }

    private static string? DayList(string field)
    {
        var names = new List<string>();
        foreach (var p in field.Split(','))
        {
            if (int.TryParse(p, out var n) && n is >= 0 and <= 7) names.Add(Days[n % 7]);
            else if (Array.FindIndex(Days, d => d.Equals(p, StringComparison.OrdinalIgnoreCase)) is var i and >= 0) names.Add(Days[i]);
            else return null;
        }
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>How a run ends once no step is left: Stopped, Failed (a stop-on-failure step failed), CompletedWithErrors (only continue-on-failure steps failed) or Succeeded.</summary>
    public static string Outcome(IEnumerable<(string Status, string OnFailure)> steps, bool stopped)
    {
        var list = steps.ToList();
        if (stopped) return "Stopped";
        if (list.Any(s => s.Status is "Failed" && s.OnFailure == "stop")) return "Failed";
        if (list.Any(s => s.Status is "Failed")) return "CompletedWithErrors";
        return "Succeeded";
    }

    /// <summary>Where a retry starts: the first step of the run that failed or was cancelled (null = nothing to retry).</summary>
    public static int? RetryFrom(IEnumerable<(int Seq, string Status)> steps) =>
        steps.Where(s => s.Status is "Failed" or "Cancelled").OrderBy(s => s.Seq).Select(s => (int?)s.Seq).FirstOrDefault();

    /// <summary>Whether an error is worth another attempt: SQL errors and lost connections are; a refused check (wrong database, blocked script) or a stop is not.</summary>
    public static bool Retryable(string kind) => kind is "sql" or "interrupted";

    public static string Exact(long ms) => ZupNotify.Exact(ms);

    public static string Ago(DateTime utc, DateTime now)
    {
        var d = now - utc;
        return d.TotalMinutes < 1 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} min ago" : d.TotalDays < 1 ? $"{(int)d.TotalHours} h ago" : utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
    }
}
