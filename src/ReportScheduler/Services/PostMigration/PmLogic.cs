using System.Security.Claims;
using System.Text.RegularExpressions;
using ReportScheduler.Services.Users;
using ReportScheduler.Services.ZnodeUpgrade;

namespace ReportScheduler.Services.PostMigration;

/// <summary>Who may do what in Post 10x Migration. Menus and their scripts are administrators only; running needs postmig.run; reading needs view.postmig.</summary>
public static class PmRights
{
    public const string View = "view.postmig";
    public const string Run = "postmig.run";
    public const string Manage = "postmig.manage";   // administrators only, never grantable

    public static bool Has(ClaimsPrincipal? user, string permission)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(Roles.Admin)) return true;
        if (permission == Manage || user.FindFirst("kind")?.Value != "custom") return false;
        var perms = Permissions.Split(user.FindFirst("perm")?.Value);
        if (perms.Contains(permission, StringComparer.OrdinalIgnoreCase)) return true;
        return permission == View && perms.Contains(Run, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The permission an API request needs: reads need View, the connection test only reads, runs and the menu's last connections need Run, the rest (menus, scripts) Manage.</summary>
    public static string Required(string method, string path)
    {
        var p = path.TrimEnd('/');
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) return View;
        if (p.EndsWith("/connections/test", StringComparison.OrdinalIgnoreCase)) return View;
        if (p.EndsWith("/connections", StringComparison.OrdinalIgnoreCase)) return Run;
        if (p.Contains("/api/post-migration/runs", StringComparison.OrdinalIgnoreCase)) return Run;
        return Manage;
    }
}

/// <summary>One side of a run as the server reported it when it was checked.</summary>
public sealed record PmSide(string Server, string Database, int EngineEdition)
{
    /// <summary>Azure SQL Database: one database per connection, no three-part names to another database.</summary>
    public bool IsAzureSqlDatabase => EngineEdition == 5;
}

public sealed record PmPlanScript(int Id, string FileName, string RunsOn, string Content, bool Enabled);
public sealed record PmIssue(string? File, string Text, bool Blocking);

/// <summary>Pure rules of Post 10x Migration, unit-tested.</summary>
public static class PmLogic
{
    public const string TargetVar = "TargetDb", SourceVar = "SourceDb";
    private static readonly Regex VarRef = new(@"\$\((TargetDb|SourceDb)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ValidName = new(@"^[^<>""\\/\u0000-\u001F]{1,60}$", RegexOptions.Compiled);

    public static string? CheckMenuName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return "Give the menu a name, for example User migration.";
        if (n.Length > 60) return "A menu name has at most 60 characters.";
        return ValidName.IsMatch(n) ? null : "A menu name cannot contain < > \" / \\ or control characters.";
    }

    /// <summary>A short emoji or symbol for the menu; anything else falls back to the default.</summary>
    public static string CleanIcon(string? icon)
    {
        var i = (icon ?? "").Trim();
        return i.Length is > 0 and <= 8 && !i.Any(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) || c is '<' or '>' or '"' or '\'' or '&') ? i : "🧩";
    }

    public static string NormalSide(string? runsOn) => string.Equals(runsOn, "Source", StringComparison.OrdinalIgnoreCase) ? "Source" : "Target";

    /// <summary>Which of $(TargetDb) / $(SourceDb) the text names (comments included: a commented reference is harmless, but asking for the source then is the safe side).</summary>
    public static (bool Target, bool Source) VariablesUsed(string content)
    {
        bool t = false, s = false;
        foreach (Match m in VarRef.Matches(content))
            if (m.Groups[1].Value.Equals(TargetVar, StringComparison.OrdinalIgnoreCase)) t = true; else s = true;
        return (t, s);
    }

    /// <summary>
    /// Replaces $(TargetDb) and $(SourceDb) with the database names chosen for the run, escaped for use inside [brackets] (scripts write
    /// [$(SourceDb)].dbo.Users). The names come from the server's own database list, never from free text.
    /// </summary>
    public static string Substitute(string content, string targetDb, string? sourceDb) =>
        VarRef.Replace(content, m => m.Groups[1].Value.Equals(TargetVar, StringComparison.OrdinalIgnoreCase) ? targetDb.Replace("]", "]]") : (sourceDb ?? m.Value).Replace("]", "]]"));

    /// <summary>
    /// Everything that stops (or should be read before) a run, checked when the run is created and again when it starts: no scripts chosen,
    /// a disabled or blocked script, a script for the source without a source database, a reference to the other database that the server cannot
    /// follow (different servers, or Azure SQL Database, which has no cross-database names), and USE of another database.
    /// </summary>
    public static List<PmIssue> Validate(IReadOnlyList<PmPlanScript> scripts, PmSide target, PmSide? source)
    {
        var issues = new List<PmIssue>();
        if (scripts.Count == 0) { issues.Add(new(null, "Choose at least one script.", true)); return issues; }
        if (source is not null && SameDatabase(target, source))
            issues.Add(new(null, "The source and the target are the same database. Choose a different source, or no source.", true));
        foreach (var s in scripts)
        {
            var side = NormalSide(s.RunsOn);
            if (!s.Enabled) issues.Add(new(s.FileName, "This script is disabled.", true));
            if (side == "Source" && source is null) { issues.Add(new(s.FileName, "This script runs on the source database: choose a source database first.", true)); continue; }
            var (usesT, usesS) = VariablesUsed(s.Content);
            var other = side == "Target" ? usesS : usesT;
            if (other && source is null) { issues.Add(new(s.FileName, "This script uses $(SourceDb): choose a source database first.", true)); continue; }
            if (other && source is not null)
            {
                var why = CrossDatabaseProblem(target, source);
                if (why is not null) issues.Add(new(s.FileName, why, true));
            }
            var a = Analyze(Substitute(s.Content, target.Database, source?.Database));
            foreach (var p in a.Problems) issues.Add(new(s.FileName, $"Line {p.Line}: {p.Text}", p.Blocking));
            var runsIn = side == "Target" ? target.Database : source!.Database;
            foreach (var u in a.UseTargets.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!u.Equals(runsIn, StringComparison.OrdinalIgnoreCase))
                    issues.Add(new(s.FileName, $"USE {u}: a script may only use the database it runs in ({runsIn}). Use $(SourceDb)/$(TargetDb) in three-part names instead.", true));
            if (a.ExecutableBatches == 0) issues.Add(new(s.FileName, "The script contains no statement.", true));
        }
        return issues;
    }

    /// <summary>Batches and problems of a script, with the databases its USE statements name.</summary>
    public static ScriptAnalysis Analyze(string text)
    {
        var a = BatchSplitter.Split(text);
        a.UseTargets = ZupFacts.Of(a).Batches.SelectMany(b => b.UseTargets).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return a;
    }

    /// <summary>Null when a script in one database can name the other with three-part names; else why not.</summary>
    public static string? CrossDatabaseProblem(PmSide target, PmSide source)
    {
        if (target.IsAzureSqlDatabase || source.IsAzureSqlDatabase)
            return "Azure SQL Database cannot read another database by name ([$(SourceDb)].dbo.Table). Run the script on the source side instead, or wait for the data migration step (next phase).";
        if (!target.Server.Equals(source.Server, StringComparison.OrdinalIgnoreCase))
            return $"The source ({source.Server}) and the target ({target.Server}) are on different servers, so a script cannot read one from the other by name (linked servers are not used). Put both databases on one server, or wait for the data migration step (next phase).";
        return null;
    }

    public static bool SameDatabase(PmSide a, PmSide b) =>
        a.Server.Equals(b.Server, StringComparison.OrdinalIgnoreCase) && a.Database.Equals(b.Database, StringComparison.OrdinalIgnoreCase);

    /// <summary>Where a stopped or failed run continues: the first step that is not Completed or Skipped (null = nothing left).</summary>
    public static int? NextSeq(IEnumerable<(int Seq, string Status)> steps) =>
        steps.Where(s => s.Status is not ("Completed" or "Skipped")).OrderBy(s => s.Seq).Select(s => (int?)s.Seq).FirstOrDefault();

    /// <summary>Whether a run may continue, and if not, why. Only Failed and Stopped runs continue; a newer run of the same menu on the same database makes an old one history.</summary>
    public static string? CanContinue(string status, int? nextSeq, bool newerRunSameMenu)
    {
        if (status is not ("Failed" or "Stopped")) return status is "Queued" or "Running" ? "The run is still going." : "The run is finished.";
        if (nextSeq is null) return "Nothing is left to run.";
        return newerRunSameMenu ? "A newer run of this menu was started on this database, so this one can no longer continue." : null;
    }

    /// <summary>A measured time as text: "12 s", "3 min 05 s", "1 h 02 min".</summary>
    public static string Exact(long ms) => ZupNotify.Exact(ms);
}
