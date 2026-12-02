using System.Security.Claims;
using ReportScheduler.Data;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.AzureStorage;

/// <summary>
/// Who may do what in the Azure Storage Command Center. Administrators may do everything. Custom roles can be given:
/// <list type="bullet">
/// <item><c>view.azstorage</c> (read only): dashboards, accounts (no secrets), containers and file lists, backup inventory, policies, jobs, runs, audit.</item>
/// <item><c>azstorage.files</c> (developer): download, preview, upload new files, copy to a new name.</item>
/// <item><c>azstorage.manage</c> (storage administrator): delete/move/rename files, tiers, metadata, tags, links, containers, policies, classification, jobs and dry runs.</item>
/// </list>
/// <item><c>azstorage.delete</c> (backup cleanup, e.g. for DBAs): run a dry run and delete exactly the backups it listed (typed container name,
/// ETag-checked, audited), and delete chosen files in Containers &amp; files. Retention policies themselves need <c>azstorage.manage</c>.</item>
/// Administrators only (never grantable): connecting accounts and their credentials, approving deleting jobs, deleting containers. An account can also be limited to some roles (<see cref="AzsAccount.AllowedRoles"/>).
/// </summary>
public static class AzsRights
{
    public const string View = "view.azstorage";
    public const string Files = "azstorage.files";
    public const string Manage = "azstorage.manage";
    /// <summary>Delete the backups a dry run listed (and start dry runs). Grantable, so a DBA role can clean up without being an administrator.</summary>
    public const string Delete = "azstorage.delete";
    /// <summary>Starting a dry run: storage administrators and people who may delete backups.</summary>
    public const string Preview = "azstorage.preview";
    /// <summary>Deleting chosen files in Containers &amp; files: storage administrators and people who may delete backups.</summary>
    public const string DeleteFiles = "azstorage.deletefiles";
    public const string Admin = "azstorage.admin";

    public static bool Has(ClaimsPrincipal? user, string permission)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(Roles.Admin)) return true;
        if (permission == Admin || user.FindFirst("kind")?.Value != "custom") return false;
        var perms = Permissions.Split(user.FindFirst("perm")?.Value);
        bool H(string p) => perms.Contains(p, StringComparer.OrdinalIgnoreCase);
        return permission switch
        {
            View => H(View) || H(Files) || H(Manage) || H(Delete),
            Files => H(Files) || H(Manage),
            Manage => H(Manage),
            Delete => H(Delete),
            Preview => H(Manage) || H(Delete),
            DeleteFiles => H(Manage) || H(Delete),
            _ => false
        };
    }

    /// <summary>An account limited to some roles: administrators and those roles only.</summary>
    public static bool CanUse(ClaimsPrincipal? user, AzsAccount a)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(Roles.Admin)) return true;
        if (string.IsNullOrWhiteSpace(a.AllowedRoles)) return true;
        return a.AllowedRoles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(user.IsInRole);
    }

    /// <summary>The permission an API request needs (checked by the endpoint filter for every request; handlers check account scope).</summary>
    public static string Required(string method, string path)
    {
        var p = path.TrimEnd('/').ToLowerInvariant();
        var i = p.IndexOf("/api/azure-storage", StringComparison.Ordinal);
        if (i >= 0) p = p[(i + "/api/azure-storage".Length)..];
        if (p == "/maintenance" || p.StartsWith("/maintenance/")) return Admin;   // queue reset, counters reset, history cleanup
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
            return p.EndsWith("/files/download") || p.EndsWith("/files/preview") || p.EndsWith("/files/zip") ? Files : View;
        if (p.StartsWith("/accounts")) return Admin;
        if (p.EndsWith("/approve") || p == "/containers/delete") return Admin;
        if (p.EndsWith("/execute")) return Delete;
        if (p is "/preview" or "/preview/bulk" || ((p.StartsWith("/runs/") || p.StartsWith("/batches/")) && p.EndsWith("/stop"))) return Preview;   // stopping a run is always safe
        if (p == "/files/delete") return DeleteFiles;
        if (p is "/files/upload" or "/files/copy" or "/files/zip") return Files;
        return Manage;
    }
}
