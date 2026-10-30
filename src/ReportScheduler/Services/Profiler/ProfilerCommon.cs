using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.Profiler;

/// <summary>Limits and thresholds of the profiler and the fix workflow (section <c>Profiler</c>).</summary>
public sealed class ProfilerOptions
{
    public int DefaultCaptureMinutes { get; set; } = 15;
    public int MaxCaptureMinutes { get; set; } = 120;
    public int FocusedMaxMinutes { get; set; } = 10;
    public int MaxEventsPerSession { get; set; } = 50_000;
    public int RingBufferKb { get; set; } = 4096;
    public int RingBufferEvents { get; set; } = 5000;
    public int MaxSelectedProcedures { get; set; } = 50;
    public int RetentionDays { get; set; } = 14;
    public int PollMinSeconds { get; set; } = 5;
    public int PollMaxSeconds { get; set; } = 30;
    public int TestRuns { get; set; } = 5;
    public int TestTimeoutSeconds { get; set; } = 120;
    public double MaxDurationRegressionPct { get; set; } = 10;
    public double MaxCpuRegressionPct { get; set; } = 20;
    public double MaxReadsRegressionPct { get; set; } = 10;
    public bool RequireDifferentReviewerInProduction { get; set; } = true;
    public int NPlusOneThreshold { get; set; } = 5;
}

/// <summary>Who may do what in the profiler. Administrators may do everything; a custom role needs the matching permission. Viewer and Operator have no access.</summary>
public static class ProfilerRights
{
    public const string View = "view.profiler";
    public const string Capture = "profiler.capture";
    public const string Analyze = "profiler.analyze";
    public const string Edit = "profiler.edit";
    public const string Review = "profiler.review";
    public const string Deploy = "profiler.deploy";
    public const string Rollback = "profiler.rollback";
    public static readonly string[] All = { View, Capture, Analyze, Edit, Review, Deploy, Rollback };

    public static bool Has(ClaimsPrincipal? user, string permission)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(Roles.Admin)) return true;
        if (user.FindFirst("kind")?.Value != "custom") return false;
        var perms = Permissions.Split(user.FindFirst("perm")?.Value);
        if (perms.Contains(permission, StringComparer.OrdinalIgnoreCase)) return true;
        // any profiler permission includes looking at the module
        return permission == View && perms.Any(p => p.StartsWith("profiler.", StringComparison.OrdinalIgnoreCase));
    }
}

public static class ProfilerEnvironments
{
    public static readonly string[] All = { "Development", "Test", "Staging", "Production" };
    public static string? Normalize(string? env) => All.FirstOrDefault(e => string.Equals(e, env?.Trim(), StringComparison.OrdinalIgnoreCase));
}

public static class ProfilerText
{
    /// <summary>Application name of every connection the profiler opens; the capture predicate excludes it (and every other VishAi connection).</summary>
    public const string AppName = "VishAi Profiler";
    public const string SessionPrefix = "VishAi_Prof_";

    public static string Sha256(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    public static string Clip(string? s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];

    /// <summary>[schema].[name] with closing brackets doubled.</summary>
    public static string Quote(string schema, string name) => "[" + schema.Replace("]", "]]") + "].[" + name.Replace("]", "]]") + "]";

    /// <summary>Splits "schema.name", "[schema].[name]" or "name" (dbo).</summary>
    public static (string Schema, string Name)? SplitName(string? full)
    {
        if (string.IsNullOrWhiteSpace(full)) return null;
        var parts = new List<string>(); var sb = new StringBuilder(); var inBr = false;
        var s = full.Trim();
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (inBr) { if (c == ']') { if (i + 1 < s.Length && s[i + 1] == ']') { sb.Append(']'); i++; } else inBr = false; } else sb.Append(c); }
            else if (c == '[') inBr = true;
            else if (c == '.') { parts.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        parts.Add(sb.ToString());
        if (parts.Any(p => p.Length == 0 || p.Length > 128 || p.Any(char.IsControl))) return null;
        return parts.Count switch { 1 => ("dbo", parts[0]), 2 => (parts[0], parts[1]), _ => null };
    }
}
