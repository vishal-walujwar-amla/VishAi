using System.Security.Claims;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Pages;

/// <summary>
/// One launch tile. The same catalog drives the left menu, the breadcrumbs, the dashboard launchpad and the hub pages, so a new tool is added in one place.
/// <see cref="Sidebar"/> = false keeps a tile off the left menu when the header already offers it (My account).
/// </summary>
public sealed record Tile(string Title, string Description, string Icon, string Url, string Group, bool External = false, string? Tag = null, bool AdminOnly = false, bool OperatorOk = false, bool Sidebar = true);

/// <summary>Where a page sits in the menu: its group and the tile it belongs to (the tile whose address is the longest prefix of the page's address).</summary>
public sealed record NavLocation(string Group, Tile Tile);

public static class NavCatalog
{
    /// <summary>Shown as separate top-level entries right after Dashboard (not inside a collapsible group).</summary>
    public const string Profiling = "SQL Profiler & fixes";
    /// <summary>
    /// The ZnodeUpgrade master menu: the hub (Upgrade Center), the in-place upgrade from 9x to 10x, the post-migration scripts (with the menus
    /// administrators add, listed by the layout under "Post Migration Scripts" from PmMenuCache) and the scheduled script jobs.
    /// </summary>
    public const string ZnodeUpgrade = "ZnodeUpgrade";
    public const string AzureStorage = "Azure Storage";
    public const string Reports = "Reports";
    public const string Backups = "Backups";
    public const string Monitor = "Monitoring";
    public const string Dba = "DBA Intelligence";
    public const string Tools = "Query & audit";
    public const string Intelligence = "AI & Insights";
    public const string Migrate = "Migration";
    public const string Administer = "Administration";
    public const string Settings = "Settings";

    public static readonly string[] GroupOrder = { Profiling, ZnodeUpgrade, AzureStorage, Reports, Backups, Monitor, Dba, Tools, Intelligence, Migrate, Administer, Settings };

    public static readonly Dictionary<string, string> GroupBlurb = new()
    {
        [Profiling] = "Capture selected procedures and entity calls, diagnose them with deterministic rules, and ship reviewed fixes.",
        [ZnodeUpgrade] = "From 9x to 10x in one place: upgrade the database in place, run the post-migration scripts, then keep systems in sync with scheduled script jobs.",
        [AzureStorage] = "Every Azure Storage account in one place: browse and manage files, understand backups, enforce retention safely and schedule cleanups.",
        [Reports] = "Schedule SQL and deliver the results by e-mail.",
        [Backups] = "Protect your databases with scheduled backups.",
        [Monitor] = "Watch every server and know before users do.",
        [Dba] = "Rules-based compliance, incidents and recommendations.",
        [Tools] = "Guarded queries, audit trails and investigations.",
        [Intelligence] = "AI and rules that write, check and tune for you.",
        [Migrate] = "Move data between SQL Server and Azure SQL, safely and with proof.",
        [Administer] = "Accounts, roles, jobs and the application database.",
        [Settings] = "Servers, delivery, storage, thresholds and policies."
    };

    public static readonly Dictionary<string, string> GroupIcon = new()
    {
        [Profiling] = "🔬", [ZnodeUpgrade] = "⏫", [AzureStorage] = "☁️", [Reports] = "🗓️", [Backups] = "💾", [Monitor] = "🛰️", [Dba] = "🩺", [Tools] = "🧰",
        [Intelligence] = "🧠", [Migrate] = "🚚", [Administer] = "🛡️", [Settings] = "⚙️"
    };

    public static readonly Tile Home = new("Dashboard", "Live counts, alerts, recent activity and quick actions in one view.", "📊", "/Dashboard", Reports);

    public static readonly Tile[] All =
    {
        Home,
        // One module, one menu entry: the other three are tabs inside it (_ProfilerTabs.cshtml); they stay tiles for breadcrumbs and the launchpad.
        new("SQL Profiler", "Trace the stored procedures of a database (SQL Server and Azure SQL), see each call's path, diagnose it, and review, apply and roll back fixes.", "🔬", "/Profiler", Profiling, AdminOnly: true),
        new("SP Diagnostics", "Deterministic rules over the definition, metadata and captured evidence. Findings with exact evidence; prepare a fix.", "🩻", "/Profiler/Diagnostics", Profiling, AdminOnly: true, Sidebar: false),
        new("Fix Review", "Candidates waiting for review: diff, test evidence, forward and rollback scripts. Approve and apply with a backup procedure.", "✅", "/Profiler/Review", Profiling, AdminOnly: true, Sidebar: false),
        new("Fix History", "Every finding, candidate version, test, decision, deployment and rollback, with who and when.", "📚", "/Profiler/History", Profiling, AdminOnly: true, Sidebar: false),
        // ZnodeUpgrade master menu. Histories are tabs/buttons inside their modules (Sidebar: false); the Post 10x Migration menus
        // administrators add are listed by _Layout under "Post Migration Scripts" (PmMenuCache).
        new("Upgrade Center", "The whole 9x to 10x journey on one page: upgrades in progress, post-migration runs and script jobs, with live status and diagrams.", "🧭", RoleAccess.UpgradeCenter, ZnodeUpgrade, AdminOnly: true),
        new("ZnodeUpgrade from 9x to 10x", "Upgrade one Znode database in place: check its version, review the shared upgrade scripts, run them one by one with a live flow diagram, decide on errors, see what was not applied.", "⏫", "/ZnodeUpgrade", ZnodeUpgrade, AdminOnly: true),
        new("Upgrade history", "Every upgrade run: who, which database, previous and current version, each script with its revision, changes not applied and the log.", "🗂️", "/ZnodeUpgrade/History", ZnodeUpgrade, AdminOnly: true, Sidebar: false),
        new("Post Migration Scripts", "After the 10x upgrade: your own menus (User migration, Order migration...) with uploaded scripts, run on a chosen target and source database.", "🧩", "/PostMigration", ZnodeUpgrade, AdminOnly: true),
        new("Post-migration run history", "Every Post 10x Migration run: menu, target and source database, each script, who ran it, errors and the log.", "🗂️", "/PostMigration/History", ZnodeUpgrade, AdminOnly: true, Sidebar: false),
        new("Scheduled script jobs", "Sequential T-SQL steps on any added instance (SQL Server, Managed Instance, Azure SQL Database, linked servers), on a schedule or on demand: approval, retries, live status and a flow diagram.", "⏱️", "/ScriptJobs", ZnodeUpgrade, AdminOnly: true),
        new("Storage overview", "All connected Azure Storage accounts: health, consumption, containers, backups, largest and oldest files and growth, from real inventory scans.", "☁️", "/Storage", AzureStorage, AdminOnly: true),
        new("Storage accounts", "Connect storage accounts (connection string, key, SAS, Microsoft Entra service principal or managed identity), test them and rotate secrets. Secrets are encrypted and never shown.", "🔌", "/Storage/Accounts", AzureStorage, AdminOnly: true),
        new("Containers & files", "Browse containers and folders, search, preview, upload, download, copy, move, rename, delete, tiers, metadata, tags and temporary links.", "🗂️", "/Storage/Explorer", AzureStorage, AdminOnly: true),
        new("Backup center", "Backup inventory per database (full, differential, log, exports), retention policies, classification rules and a dry-run preview before any cleanup.", "🛡️", "/Storage/Backups", AzureStorage, AdminOnly: true),
        new("Bulk cleanup", "Clean up many containers in every storage account at once: tick them (or all), one dry run for all of them, then one confirmation deletes what it listed.", "🧽", "/Storage/Cleanup", AzureStorage, AdminOnly: true),
        new("Blob insights", "Leased, held and immutable files (for example backups left leased by a failed BACKUP TO URL), the largest and the oldest files of every storage account, each with a link that opens it in the Azure portal.", "🔎", "/Storage/Insights", AzureStorage, AdminOnly: true),
        new("Storage jobs", "Scheduled inventory scans and cleanups: dry run by default, deleting only after an administrator approved it, with a delete limit, grace period and full report.", "🧹", "/Storage/Jobs", AzureStorage, AdminOnly: true),
        new("Storage audit", "Every storage operation: who, which account, container and file, what happened, with filters and CSV export.", "📜", "/Storage/Audit", AzureStorage, AdminOnly: true),
        new("Reports", "Schedule SQL or stored procedures and email HTML, Excel or CSV on a cron.", "🗓️", "/Reports", Reports),
        new("New report", "Write a query, preview it, pick recipients and a schedule.", "➕", "/Reports/Edit", Reports, AdminOnly: true),
        new("Run history", "Every report run with status, rows, duration and errors.", "🕘", "/Reports/History", Reports),

        new("Backups", "Automated backups to your Blob Storage with expiring download links.", "💾", "/Backups", Backups),
        new("One-time backup", "Back up one database now and e-mail a time-limited download link.", "⏱️", "/Backups/RunNow", Backups, AdminOnly: true),

        new("Command center", "Every server on one page: live health, graphs and alerts.", "🛰️", "/Monitor", Monitor),
        new("Database health", "Every database of every server: size, backups, log, CHECKDB and a health verdict. Azure SQL included.", "🗄️", "/Monitor/Databases", Monitor),
        new("Database traffic", "Where the traffic to every database server comes from: world map with source-to-server arcs, countries and regions, request and response volume, top clients, applications and databases.", "🌍", "/Monitor/Traffic", Monitor),
        new("Website traffic", "Who browses the production webstores (wbst_<client>_pr): globe of visitors, pages, browsers and bots, and attacks or phishing signs, from Cloudflare, web server logs, the tracking script or Google Analytics.", "🛒", "/Monitor/WebTraffic", Monitor),
        new("Alerts", "Open and past alerts with acknowledge and notification state.", "🔔", "/Monitor/Alerts", Monitor),
        new("Database users & roles", "Logins, database users, roles and permissions on any instance: create, change and review them (previewed and audited).", "👥", "/Monitor/Users", Monitor, AdminOnly: true),
        new("SQL Agent jobs", "Every job with its schedule and last result. Run, stop, enable or disable from here.", "🗓️", "/Monitor/Agents", Monitor, AdminOnly: true),
        new("Site24x7", "External uptime and web-transaction monitors from your Site24x7 account: status, availability, outages, daily report.", "🌐", "/Monitor/Site24x7", Monitor),

        new("DBA Intelligence", "Backup compliance, disk forecasts, incidents and notifications for every SQL Server, from rules, not guesses.", "🩺", "/Dba", Dba),
        new("DBA incidents", "Open problems with owner, history, suggested action and delivery state.", "🚨", "/Dba/Incidents", Dba),
        new("DBA recommendations", "Index, statistics, query and configuration advice with review scripts. Advice never pages anyone.", "💡", "/Dba/Recommendations", Dba),
        new("Collectors", "Collector workers and pools: who is collecting for which servers, and whether anyone is.", "📡", "/Dba/Collectors", Dba),
        new("Maintenance windows", "Silence expected alerts during planned work. Every window ends and is audited.", "🛠️", "/Dba/Maintenance", Dba),
        new("DBA rule catalog", "Every rule the DBA module evaluates, with its version, severity and what it checks.", "📚", "/Dba/Rules", Dba),
        new("DBA audit", "Who acknowledged, suppressed or changed what in the DBA module.", "🧾", "/Dba/Audit", Dba, AdminOnly: true, OperatorOk: true),

        new("Query Toolkit", "Ready-made DBA queries, the Server Vault (9x / 10x credential sheets) and a query window that can run one statement on many servers.", "🧰", "/Tools/Toolkit", Tools, AdminOnly: true),
        new("Query console", "Guarded T-SQL console: read-only by default, fully audited.", "⌨️", "/Monitor/Console", Tools, AdminOnly: true),
        new("Change & delete audit", "Who deleted or changed what, with the deleted row values.", "🔎", "/Monitor/Changes", Tools, AdminOnly: true),
        new("Security investigation", "One click: tables created, code changed, SQL injection signs, new accounts, failed sign-ins, who and from where, as a report.", "🕵️", "/Monitor/Investigate", Tools, AdminOnly: true),
        new("Audit log", "Everything run from the tools: statements, users, results.", "📜", "/Monitor/Audit", Tools, AdminOnly: true),

        new("VishAI", "Your organisation's own AI assistant: ask anything about your servers, alerts and runbooks. It learns from your notes and web pages, and remembers what you teach it.", "🤖", "/VishAI", Intelligence),
        new("Insights", "Overview of the AI and rules-based analysis tools.", "🧠", "/Insights", Intelligence),
        new("AI Query Assistant", "Ask in plain English. Get validated, read-only T-SQL you can run, refine or save as a report.", "💬", "/Insights/Assistant", Intelligence, AdminOnly: true),
        new("Data Quality Monitor", "Scan for orphans, duplicates, blanks, bad dates and stale feeds. Add your own rules and track the score.", "🛡️", "/Insights/Quality", Intelligence),
        new("Performance Advisor", "Score a database and get ranked fixes with scripts: indexes, statistics, waits, IO, Query Store.", "📈", "/Insights/Advisor", Intelligence),
        new("AI tuning", "Claude reviews DMV evidence and proposes safe, one-click fixes.", "✨", "/Monitor/Tuning", Intelligence, AdminOnly: true),

        new("DB Migration", "Home of the migration tools: compare, plan, move and prove data between SQL Server, Azure SQL Database and Managed Instance.", "🚚", "/Migration", Migrate, AdminOnly: true),
        new("Migration wizard", "Source to destination in eleven steps: tables, dependencies, mapping, strategy, mode, SQL preview, dry run, approval, execution and reconciliation. On-premises to Azure SQL and back, without linked servers.", "🧭", "/Migration/Wizard", Migrate, AdminOnly: true),
        new("Migration runs", "Every run with progress, log, report, reconciliation and its script package. Resume an interrupted run from its checkpoint.", "📋", "/Migration/Runs", Migrate, AdminOnly: true),
        new("Migration connections", "Save and test SQL Server, Azure SQL Database and Managed Instance endpoints: TLS, firewall hints, Microsoft Entra, private endpoints.", "🔌", "/Migration/Connections", Migrate, AdminOnly: true),
        new("Compare databases", "Records matched by business key (not Id), new and different records, structure, procedures, row counts, leftover tables, module diagrams.", "🔍", "/Migration/Compare", Migrate, AdminOnly: true),

        new("Users & roles", "Create accounts, invite people by e-mail, reset passwords.", "👥", "/Admin/Users", Administer, AdminOnly: true),
        new("Roles & permissions", "Create custom roles with exactly the features a person needs.", "🔐", "/Admin/Roles", Administer, AdminOnly: true),
        new("Application database", "What the app stores in its own local database: tables, rows, size.", "🧱", "/Admin/Database", Administer, AdminOnly: true),
        new("Guardrails", "Lock all changes, choose which servers may be changed and which are production, check the sealed audit trail, see what the gate refused.", "🛡️", "/Admin/Guardrails", Administer, AdminOnly: true),
        new("Background jobs", "What waits in each job queue and which servers work on it; reset a queue, restart the counters, delete old job history.", "🧰", "/Admin/Jobs", Administer, AdminOnly: true),
        new("Job monitor", "Hangfire queues, servers, recurring jobs and retries.", "⚙️", "/hangfire", Administer, External: true, AdminOnly: true),

        new("Databases", "Register servers, test connections, switch on monitoring.", "🗄️", "/Databases", Settings, AdminOnly: true),
        new("Email delivery", "SMTP or SendGrid settings and a test email.", "✉️", "/Configure", Settings, AdminOnly: true),
        new("Backup settings", "Storage accounts, retention and notification defaults.", "📦", "/Backups/Settings", Settings, AdminOnly: true),
        new("Monitor & AI settings", "Alert thresholds, AI key, model and privacy switches.", "🎛️", "/Monitor/Settings", Settings, AdminOnly: true),
        new("Claude Desktop connector", "Ask Claude Desktop about your servers, alerts and traffic: VishAi becomes a connector, on your own Claude plan.", "🔌", "/Monitor/ClaudeDesktop", Settings, AdminOnly: true),
        new("DBA policies", "Backup schedule, disk thresholds and alert rules, with overrides per environment, server and database.", "📐", "/Dba/Policies", Settings, AdminOnly: true),
        new("DBA notifications", "Email channels, routing rules and the delivery queue with retries.", "📨", "/Dba/Notifications", Settings, AdminOnly: true, OperatorOk: true),
        new("Downloads & mobile app", "Install the VishAi mobile app on your phone: alerts, one-click fixes and VishAI. Scan a QR code or tap install.", "📱", "/Downloads", Settings),
        new("About VishAi", "What the console does, the technologies it is built with, how it keeps your databases safe and what happens to your data.", "ℹ️", "/About", Settings),
        new("My account", "Change your password and see your role.", "🙋", "/Account", Settings, Sidebar: false),
    };

    public static IEnumerable<IGrouping<string, Tile>> Grouped() =>
        All.GroupBy(t => t.Group).OrderBy(g => Array.IndexOf(GroupOrder, g.Key));

    /// <summary>
    /// Whether this person may open the tile. Uses the same rules the request middleware enforces (<see cref="ViewerAccess"/>, <see cref="RoleAccess"/>),
    /// so a visible link is never a dead end and a hidden page is also refused on the server. Signed-out visitors see nothing.
    /// </summary>
    /// <summary>
    /// Whether the access middleware in Program.cs would let this person make the request (same rules, same order).
    /// Used to show only the buttons that will work, e.g. in the alert drawer; the server still checks every call.
    /// </summary>
    public static bool CanCall(ClaimsPrincipal? user, string method, string path)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.FindFirst("kind")?.Value == "custom") return RoleAccess.IsAllowed(Permissions.Split(user.FindFirst("perm")?.Value), method, path);
        if (user.IsInRole(Roles.Operator)) return ViewerAccess.IsAllowedForOperator(method, path);
        if (user.IsInRole(Roles.Viewer)) return ViewerAccess.IsAllowed(method, path);
        return true;
    }

    public static bool CanSee(ClaimsPrincipal? user, Tile t)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (user.IsInRole(Roles.Admin)) return true;
        if (t.External) return false;                                   // the job dashboard is administrators only
        if (user.FindFirst("kind")?.Value == "custom")
            return RoleAccess.IsAllowed(Permissions.Split(user.FindFirst("perm")?.Value), "GET", t.Url);
        if (user.IsInRole(Roles.Operator)) return (!t.AdminOnly || t.OperatorOk) && ViewerAccess.IsAllowedForOperator("GET", t.Url);
        return !t.AdminOnly && ViewerAccess.IsAllowed("GET", t.Url);
    }

    /// <summary>The tiles this person may use, grouped in menu order. Empty groups are left out.</summary>
    public static IEnumerable<IGrouping<string, Tile>> GroupedFor(ClaimsPrincipal? user) =>
        All.Where(t => CanSee(user, t)).GroupBy(t => t.Group).OrderBy(g => Array.IndexOf(GroupOrder, g.Key)).ToList();

    /// <summary>The left menu: like <see cref="GroupedFor"/> without the dashboard (it is the first, separate entry) and header-only tiles.</summary>
    public static IEnumerable<IGrouping<string, Tile>> SidebarFor(ClaimsPrincipal? user) =>
        All.Where(t => t.Sidebar && t != Home && !IsTopLevel(t.Group) && CanSee(user, t)).GroupBy(t => t.Group).OrderBy(g => Array.IndexOf(GroupOrder, g.Key)).ToList();

    public static bool IsTopLevel(string group) => group == Profiling;

    /// <summary>Entries shown directly under Dashboard, outside any collapsible group.</summary>
    public static IEnumerable<Tile> TopLevelFor(ClaimsPrincipal? user) => All.Where(t => IsTopLevel(t.Group) && t.Sidebar && CanSee(user, t)).ToList();

    /// <summary>The tabs of a module that has one menu entry (SQL Profiler): every tile of the group the person may open.</summary>
    public static IEnumerable<Tile> TabsFor(ClaimsPrincipal? user, string group) => All.Where(t => t.Group == group && CanSee(user, t)).ToList();

    public static IEnumerable<Tile> In(string group) => All.Where(t => t.Group == group);

    /// <summary>The tile a page belongs to: exact address, else the longest tile address that is a path prefix (so /Monitor/Instance sits under Command center).</summary>
    public static NavLocation? Locate(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        path = path.Length > 1 ? path.TrimEnd('/') : path;
        if (path.EndsWith("/Index", StringComparison.OrdinalIgnoreCase)) path = path[..^6];
        var best = All.Where(t => !t.External && (path.Equals(t.Url, StringComparison.OrdinalIgnoreCase) || path.StartsWith(t.Url + "/", StringComparison.OrdinalIgnoreCase)))
                      .OrderByDescending(t => t.Url.Length).FirstOrDefault();
        return best is null ? null : new NavLocation(best.Group, best);
    }

    /// <summary>
    /// The navigation map (docs/NAVIGATION-MAP.md): every menu entry with its address and who may open it, derived from the same rules the
    /// server enforces. A test keeps the document equal to this output.
    /// </summary>
    public static string ToMarkdown()
    {
        ClaimsPrincipal Built(string role) => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "x"), new Claim(ClaimTypes.Role, role) }, "doc"));
        ClaimsPrincipal Custom(string perm) => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "x"), new Claim(ClaimTypes.Role, "custom"), new Claim("kind", "custom"), new Claim("perm", perm) }, "doc"));
        var op = Built(Roles.Operator); var viewer = Built(Roles.Viewer);
        string Who(Tile t)
        {
            if (CanSee(viewer, t)) return "Every signed-in role";
            return CanSee(op, t) ? "Admin, Operator" : "Admin";
        }
        string Grants(Tile t)
        {
            if (CanSee(viewer, t)) return "any";
            var keys = Permissions.All.Where(p => CanSee(Custom(p.Key), t)).Select(p => "`" + p.Key + "`").ToList();
            return keys.Count == 0 ? "not grantable" : string.Join(", ", keys);
        }
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# Navigation map");
        sb.AppendLine();
        sb.AppendLine("Generated from `Pages/Shared/NavCatalog.cs` and the access rules (`ViewerAccess`, `RoleAccess`). Do not edit by hand:");
        sb.AppendLine("`VISHAI_WRITE_DOCS=1 dotnet test tests/ReportScheduler.Tests --filter NavigationMapDocTests`.");
        sb.AppendLine();
        sb.AppendLine("A menu entry is shown only to people who may open it, and the same rule is enforced on the server for the page and its API");
        sb.AppendLine("(signed out: redirect to `/Login`, API `401`; not permitted: `/AccessDenied`, API `403`). *Custom role* lists the permissions that");
        sb.AppendLine("make the entry visible to a custom role (any = every role).");
        sb.AppendLine();
        sb.AppendLine("| Group | Menu label | Route | Built-in roles | Custom role |");
        sb.AppendLine("|---|---|---|---|---|");
        sb.AppendLine($"| (first entry) | {Home.Title} | `{Home.Url}` | {Who(Home)} | {Grants(Home)} |");
        foreach (var g in Grouped())
            foreach (var t in g.Where(t => t != Home))
                sb.AppendLine($"| {g.Key}{(IsTopLevel(g.Key) ? " (top-level entries after Dashboard)" : "")} | {t.Title}{(t.Sidebar ? "" : " (header account menu)")} | `{t.Url}`{(t.External ? " (new tab)" : "")} | {Who(t)} | {Grants(t)} |");
        sb.AppendLine();
        sb.AppendLine("Header (every signed-in user): page title and breadcrumbs, alerts bell (opens the alert drawer on the current page; Ctrl+click opens `/Monitor/Alerts`; buttons and data stay permission-checked), theme switch, account menu with **My profile** (`/Account`), **Change password** (`/Account#password`) and **Sign out** (`POST /Logout`).");
        return sb.ToString();
    }

    /// <summary>True when the menu entry is the current page or the page sits under it, and no more specific entry matches.</summary>
    public static bool IsCurrent(Tile t, string? path) => Locate(path)?.Tile == t;
}
