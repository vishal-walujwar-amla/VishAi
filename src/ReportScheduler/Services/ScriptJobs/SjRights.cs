using System.Security.Claims;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.ScriptJobs;

/// <summary>
/// Who may do what with scheduled script jobs. Administrators may do everything. A custom role can be given:
/// <list type="bullet">
/// <item><c>view.scriptjobs</c>: see jobs, their steps and scripts, runs and logs.</item>
/// <item><c>scriptjobs.edit</c>: create, change, switch on/off and remove jobs (a changed job waits for a new approval).</item>
/// <item><c>scriptjobs.run</c>: run an approved job now, stop a run, retry from the failed step.</item>
/// </list>
/// Approving a job (which lets its scripts change databases) stays with administrators and is never grantable.
/// </summary>
public static class SjRights
{
    public const string View = "view.scriptjobs";
    public const string Edit = "scriptjobs.edit";
    public const string Run = "scriptjobs.run";
    public const string Approve = "scriptjobs.approve";   // administrators only

    public static bool Has(ClaimsPrincipal? user, string permission)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(Roles.Admin)) return true;
        if (permission == Approve || user.FindFirst("kind")?.Value != "custom") return false;
        var perms = Permissions.Split(user.FindFirst("perm")?.Value);
        if (perms.Contains(permission, StringComparer.OrdinalIgnoreCase)) return true;
        return permission == View && (perms.Contains(Edit, StringComparer.OrdinalIgnoreCase) || perms.Contains(Run, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The permission an API request needs (path relative or absolute; the endpoint filter checks it for every request).</summary>
    public static string Required(string method, string path)
    {
        var p = path.TrimEnd('/');
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) return View;
        if (p.EndsWith("/approve", StringComparison.OrdinalIgnoreCase)) return Approve;
        if (p.EndsWith("/run", StringComparison.OrdinalIgnoreCase) || p.Contains("/runs/", StringComparison.OrdinalIgnoreCase)) return Run;
        if (p.EndsWith("/validate", StringComparison.OrdinalIgnoreCase)) return Edit;   // only editors need live checks; it parses up to 50 × 2 MB
        if (p.EndsWith("/test", StringComparison.OrdinalIgnoreCase)) return Edit;
        return Edit;   // create, save, enable/disable, remove
    }
}
