namespace ReportScheduler.Services.Users;

/// <summary>One thing a custom role can be allowed to do. <see cref="Area"/> groups it with the "view" permission of the same feature area.</summary>
public sealed record Permission(string Key, string Label, string Description, string Group, string? Area, string[] Prefixes);

/// <summary>
/// The permissions an administrator can give a custom role. A custom role starts as a read-only Viewer limited to the feature areas it may see
/// ("view" permissions), then adds the specific actions below. Administration (users, roles, Hangfire) can never be granted.
/// </summary>
public static class Permissions
{
    public static readonly Permission[] All =
    {
        // ---- which areas the role can open
        new("view.reports", "Reports", "See reports and their run history.", "Can open", "reports", new[] { "/Reports" }),
        new("view.backups", "Backups", "See backup jobs, history and download links.", "Can open", "backups", new[] { "/Backups" }),
        new("view.servers", "Servers list", "See the registered servers on the Databases page.", "Can open", "servers", new[] { "/Databases" }),
        new("view.monitor", "Monitoring", "Command center, server health, alerts, database health, SQL Agent job status.", "Can open", "monitor", new[] { "/Monitor", "/api/monitor" }),
        new("view.insights", "Insights", "Data Quality Monitor and Performance Advisor.", "Can open", "insights", new[] { "/Insights", "/api/insights" }),
        new("view.vishai", "VishAI assistant", "Ask VishAI questions (it also sees a read-only summary of the fleet and alerts).", "Can open", "vishai", new[] { "/VishAI", "/api/vishai" }),
        new("view.dba", "DBA Intelligence", "Backup compliance, disk forecasts, incidents and recommendations (read-only).", "Can open", "dba", new[] { "/Dba", "/api/dba" }),
        new("view.profiler", "SQL Profiler and fixes", "See captures (parameter values redacted), diagnostics, the fix review queue and fix history.", "Can open", "profiler", new[] { "/Profiler", "/api/profiler" }),
        new("view.znode", "ZnodeUpgrade", "Check a database's Znode version, see the shared upgrade scripts and the upgrade history (read-only).", "Can open", "znode", new[] { "/ZnodeUpgrade", "/api/znode-upgrade" }),
        new("view.scriptjobs", "Scheduled script jobs", "See the scheduled script jobs, their steps and scripts, the runs, diagrams and logs (read-only).", "Can open", "scriptjobs", new[] { "/ScriptJobs", "/api/script-jobs" }),
        new("view.postmig", "Post 10x Migration", "See the Post 10x Migration menus, their scripts and the run history (read-only).", "Can open", "postmig", new[] { "/PostMigration", "/api/post-migration" }),
        new("view.azstorage", "Azure Storage (read only)", "See the Azure Storage Command Center: storage dashboards, connected accounts (never their secrets), containers and file lists, backup inventory, retention policies, storage jobs, runs and the storage audit.", "Can open", "azstorage", new[] { "/Storage", "/api/azure-storage" }),

        // ---- what it may change
        new("reports.manage", "Create and edit reports", "Write report queries, set recipients and schedules, run them now.", "Can change", "reports", new[] { "/Reports/Edit" }),
        new("backups.manage", "Create and run backups", "Edit backup jobs and run a backup now.", "Can change", "backups", new[] { "/Backups/Edit", "/Backups/RunNow" }),
        new("servers.manage", "Add and edit servers", "Register servers, edit connections, switch monitoring on, run the connection check.", "Can change", "servers", new[] { "/Databases", "/api/monitor/connections" }),
        new("monitor.alerts", "Acknowledge and clear alerts", "Acknowledge alerts and clear resolved ones.", "Can change", "monitor", new[] { "/api/monitor/alerts" }),
        new("monitor.actions", "Run DBA actions and one-click fixes", "Index maintenance, backups, job start/stop, kill a session, apply an alert fix. Each is previewed and audited.", "Can change", "monitor",
            new[] { "/api/monitor/actions", "/api/monitor/fix", "/api/monitor/kill", "/Monitor/Agents" }),
        new("dba.security", "Database users and roles", "On any registered instance: create and drop logins and database users, reset passwords, create roles, change role membership and grant, deny or revoke permissions. Every change shows its T-SQL first, needs the server's Allow changes and is audited; passwords are never stored.", "Can change", "monitor",
            new[] { "/Monitor/Users", "/api/monitor/security", "/api/monitor/actions" }),
        new("monitor.console", "Query console", "Run read-only T-SQL against monitored servers (writes still need the server's Allow changes).", "Can change", "monitor", new[] { "/Monitor/Console", "/api/monitor/console" }),
        new("monitor.audit", "Audit log and change audit", "Open the audit log and the who-changed-what reports (they show deleted row values).", "Can change", "monitor",
            new[] { "/Monitor/Audit", "/Monitor/Changes", "/Monitor/Investigate", "/api/monitor/audit", "/api/monitor/changes" }),
        new("monitor.tuning", "AI tuning", "Ask the AI service (Claude, Gemini or ChatGPT) for tuning advice and apply approved fixes.", "Can change", "monitor", new[] { "/Monitor/Tuning", "/api/monitor/tuning", "/api/monitor/ai" }),
        new("monitor.settings", "Alert and AI settings", "Change alert thresholds, e-mail recipients and the AI key; place servers and name networks on the Database traffic map; move servers between groups and networks on the Command center.", "Can change", "monitor", new[] { "/Monitor/Settings", "/api/monitor/settings", "/api/monitor/site24x7", "/api/monitor/traffic", "/api/monitor/web", "/api/monitor/servers", "/api/monitor/groups" }),
        new("claude.desktop", "Claude Desktop connector", "Create personal tokens so Claude Desktop can read VishAi (servers, alerts, CPU, traffic findings, read-only queries) with this account's rights.", "Can change", "monitor", new[] { "/Monitor/ClaudeDesktop", "/api/mcp" }),
        new("insights.assistant", "AI Query Assistant", "Generate and run read-only queries from plain English.", "Can change", "insights", new[] { "/Insights/Assistant", "/api/insights/assistant", "/api/insights/schema", "/api/insights/rules" }),
        new("dba.operate", "DBA incident desk", "Acknowledge and comment on incidents, maintenance windows, retry notifications, run collectors.", "Can change", "dba", Array.Empty<string>()),
        new("vishai.teach", "Teach VishAI", "Add notes and web pages to its knowledge, edit its memory and house rules.", "Can change", "vishai", new[] { "/api/vishai/knowledge", "/api/vishai/memory", "/api/vishai/settings" }),
        new("profiler.capture", "Profiler: capture", "Start and stop captures of selected procedures, edit entity mappings, see raw parameter values.", "Can change", "profiler", new[] { "/Profiler", "/api/profiler" }),
        new("profiler.analyze", "Profiler: analyze", "Run SP Diagnostics and open fix items from findings.", "Can change", "profiler", new[] { "/Profiler", "/api/profiler" }),
        new("profiler.edit", "Profiler: edit fixes", "Generate or write candidates, add test cases, run tests on non-production databases.", "Can change", "profiler", new[] { "/Profiler", "/api/profiler" }),
        new("profiler.review", "Profiler: review fixes", "Approve, reject or request changes; accept or reject a verified deployment.", "Can change", "profiler", new[] { "/Profiler", "/api/profiler" }),
        new("profiler.deploy", "Profiler: apply fixes", "Apply an approved candidate to its target database (typed confirmation, live hash check).", "Can change", "profiler", new[] { "/Profiler", "/api/profiler" }),
        new("profiler.rollback", "Profiler: roll back fixes", "Restore the original definition of an applied fix.", "Can change", "profiler", new[] { "/Profiler", "/api/profiler" }),
        new("znode.run", "ZnodeUpgrade: run upgrades", "Choose the scripts and their sequence for a database and run the upgrade; decide on errors (retry, ignore with a reason, stop). Uploading and editing the shared scripts stays with administrators.", "Can change", "znode", new[] { "/ZnodeUpgrade", "/api/znode-upgrade" }),
        new("postmig.run", "Post 10x Migration: run scripts", "Run the scripts of a Post 10x Migration menu on a chosen target (and source) database; stop, continue or skip on errors. Adding menus and uploading scripts stays with administrators.", "Can change", "postmig", new[] { "/PostMigration", "/api/post-migration" }),
        new("scriptjobs.edit", "Scheduled script jobs: create and edit", "Create jobs of T-SQL steps on added instances, change their steps and schedule, switch them on or off. A changed job does not run until an administrator approves it again.", "Can change", "scriptjobs", new[] { "/ScriptJobs", "/api/script-jobs" }),
        new("scriptjobs.run", "Scheduled script jobs: run", "Run an approved job now, stop a run, retry a run from the failed step.", "Can change", "scriptjobs", new[] { "/ScriptJobs", "/api/script-jobs" }),
        new("azstorage.files", "Azure Storage: files (developer)", "Download and preview files, upload new files and copy files to a new name in the storage accounts the role may use. Nothing can be overwritten or deleted.", "Can change", "azstorage", new[] { "/Storage", "/api/azure-storage" }),
        new("azstorage.manage", "Azure Storage: manage (storage administrator)", "Delete, move and rename files, change tiers, metadata and tags, create links and containers, edit retention policies, classification rules and storage jobs, run dry runs. Approving deleting jobs, deleting containers and connecting accounts stay with administrators. Deleting the backups a dry run listed needs \"Delete backups and files\".", "Can change", "azstorage", new[] { "/Storage", "/api/azure-storage" }),
        new("azstorage.delete", "Azure Storage: delete backups and files (DBA)", "Run a cleanup dry run and delete exactly the backups it listed, after typing the container name, and delete chosen files in Containers & files. Every delete is checked against the file's version (ETag), skips protected files and is written to the storage audit. Give it to the DBAs who clean up backups.", "Can change", "azstorage", new[] { "/Storage", "/api/azure-storage" }),
        new("config.manage", "Email and backup settings", "SMTP / SendGrid settings and backup storage accounts.", "Can change", null, new[] { "/Configure", "/Backups/Settings" }),
    };

    private static readonly Dictionary<string, Permission> Index = All.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);

    public static bool Exists(string key) => Index.ContainsKey(key);
    public static Permission? Find(string key) => Index.GetValueOrDefault(key);

    /// <summary>Keeps only known keys, trimmed and distinct.</summary>
    public static string[] Clean(IEnumerable<string>? keys) =>
        (keys ?? Array.Empty<string>()).Select(k => (k ?? "").Trim()).Where(Exists).Select(k => Index[k].Key).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static string Join(IEnumerable<string> keys) => string.Join(",", keys);
    public static string[] Split(string? csv) => Clean((csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Decides what a custom role may request. Pure, so it is unit-tested; the middleware in Program.cs calls it for every request.</summary>
public static class RoleAccess
{
    private static readonly string[] NeverGrantable = { "/Admin", "/Account/Admin", "/hangfire" };
    public const string UpgradeCenter = "/UpgradeCenter";

    private static readonly (string Area, string[] Prefixes)[] Areas =
    {
        ("reports", new[] { "/Reports" }), ("backups", new[] { "/Backups" }), ("servers", new[] { "/Databases" }),
        ("monitor", new[] { "/Monitor", "/api/monitor" }), ("insights", new[] { "/Insights", "/api/insights" }), ("dba", new[] { "/Dba", "/api/dba" }), ("vishai", new[] { "/VishAI", "/api/vishai" }), ("profiler", new[] { "/Profiler", "/api/profiler" }),
        ("znode", new[] { "/ZnodeUpgrade", "/api/znode-upgrade" }), ("postmig", new[] { "/PostMigration", "/api/post-migration" }),
        ("scriptjobs", new[] { "/ScriptJobs", "/api/script-jobs" }), ("azstorage", new[] { "/Storage", "/api/azure-storage" }),
    };

    private static bool Matches(string path, IEnumerable<string> prefixes) =>
        prefixes.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase));

    public static string? AreaOf(string path) => Areas.FirstOrDefault(a => Matches(path, a.Prefixes)).Area;

    public static bool IsAllowed(IReadOnlyCollection<string> perms, string method, string path)
    {
        path = path.Length > 1 ? path.TrimEnd('/') : path;
        if (Matches(path, NeverGrantable)) return false;

        var has = new HashSet<string>(perms, StringComparer.OrdinalIgnoreCase);
        var area = AreaOf(path);
        if (area is not null && !has.Contains("view." + area) && !Permissions.All.Any(p => p.Area == area && p.Group == "Can change" && has.Contains(p.Key))) return false;

        // The profiler is closed to built-in Viewers; a custom role opens it with view.profiler (reading) or any profiler.* permission.
        // The API checks the specific permission of every action itself (ProfilerRights).
        // ZnodeUpgrade works the same way (view.znode / znode.run, checked per endpoint by ZupRights).
        if (area is "profiler" or "znode" or "postmig" or "scriptjobs" or "azstorage") return true;
        // The ZnodeUpgrade hub shows only the parts the person may open; it is reachable with any of the three areas.
        if (path.Equals(UpgradeCenter, StringComparison.OrdinalIgnoreCase))
            return Permissions.All.Any(p => p.Area is "znode" or "postmig" or "scriptjobs" && has.Contains(p.Key));
        if (ViewerAccess.IsAllowed(method, path)) return true;
        if (has.Contains("dba.operate") && ViewerAccess.IsAllowedForOperator(method, path)) return true;
        foreach (var p in Permissions.All)
            if (p.Group == "Can change" && has.Contains(p.Key) && p.Prefixes.Length > 0 && Matches(path, p.Prefixes)) return true;
        return false;
    }
}
