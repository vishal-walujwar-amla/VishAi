using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Pages;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.Sage;

/// <summary>The index of the whole application as Sage sees it: every menu tile, handy shortcuts, and the live things people name (reports, backup jobs, servers and what is on each server).</summary>
public sealed class SageCatalog
{
    /// <summary>The words people actually say for each menu tile (by title).</summary>
    private static readonly Dictionary<string, string[]> TileWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dashboard"] = new[] { "home dashboard", "overview", "summary", "main page", "landing" },
        ["Reports"] = new[] { "report list", "scheduled reports", "email reports", "excel report", "csv report", "my reports" },
        ["New report"] = new[] { "create report", "add report", "new scheduled report", "write report" },
        ["Run history"] = new[] { "report history", "report runs", "past reports", "failed reports", "report log", "report failures" },
        ["Backups"] = new[] { "backup", "backup jobs", "database backup", "bacpac", "bak file", "backup history", "restore point", "blob backup" },
        ["Job monitor"] = new[] { "hangfire", "background jobs", "queues", "retries", "recurring jobs", "job dashboard" },
        ["Command center"] = new[] { "monitoring", "monitor", "fleet", "all servers", "server health", "health", "tiles", "estate", "live status" },
        ["Database health"] = new[] { "database list", "db health", "database size", "checkdb", "last backup of database", "log full", "all databases" },
        ["SQL Agent jobs"] = new[] { "sql jobs", "agent jobs", "sql agent", "jobs", "job history", "run job", "start job", "stop job", "sql job" },
        ["DBA Intelligence"] = new[] { "dba", "intelligence", "compliance", "disk forecast", "backup compliance", "dba dashboard" },
        ["DBA recommendations"] = new[] { "recommendations", "advice", "suggestions", "index advice", "tuning advice" },
        ["DBA incidents"] = new[] { "incidents", "tickets", "open problems", "incident desk", "on call" },
        ["Collectors"] = new[] { "collector", "workers", "pools", "collector status" },
        ["Site24x7"] = new[] { "site 24x7", "site24", "uptime", "website monitor", "external monitoring", "availability report", "web monitors" },
        ["Alerts"] = new[] { "alert", "alarms", "notifications", "bell", "clear alerts", "acknowledge", "dismiss alerts", "critical", "warnings", "problems", "pop ups", "alert history" },
        ["Query console"] = new[] { "console", "sql console", "run query", "run sql", "ssms", "t-sql", "tsql", "execute query" },
        ["Change & delete audit"] = new[] { "change audit", "delete audit", "who deleted", "who changed", "deleted rows", "row audit", "data changes" },
        ["Audit log"] = new[] { "audit", "activity log", "what did people run", "console history", "action log" },
        ["VishAI"] = new[] { "vishai", "ai", "assistant", "chat", "ask ai", "ai assistant", "claude", "chatbot", "teach ai", "knowledge", "memory" },
        ["AI Query Assistant"] = new[] { "query assistant", "sql from english", "text to sql", "generate sql", "write query", "ai query", "natural language" },
        ["Data Quality Monitor"] = new[] { "data quality", "orphans", "duplicates", "bad data", "quality score", "blanks", "stale data" },
        ["Performance Advisor"] = new[] { "performance", "slow", "slow queries", "tuning", "indexes", "missing indexes", "advisor", "speed", "optimize", "optimise", "performance score" },
        ["AI tuning"] = new[] { "ai tuning", "claude tuning", "tune database", "tuning scripts", "apply tuning" },
        ["DBA policies"] = new[] { "policies", "policy", "thresholds per server", "backup policy", "disk policy" },
        ["DBA notifications"] = new[] { "notification channels", "routing", "delivery queue", "whatsapp", "sms", "pager" },
        ["Maintenance windows"] = new[] { "maintenance", "silence alerts", "planned work", "downtime window", "mute" },
        ["Databases"] = new[] { "servers", "connections", "registered servers", "connection strings", "sql connections", "server list", "instances" },
        ["Email delivery"] = new[] { "email", "smtp", "sendgrid", "mail settings", "email settings", "test email", "mail server" },
        ["Backup settings"] = new[] { "storage account", "blob storage", "retention", "azure storage", "backup storage", "backup retention" },
        ["Users & roles"] = new[] { "users", "user management", "create user", "add user", "invite user", "reset password", "disable user", "accounts", "people", "who can login" },
        ["Roles & permissions"] = new[] { "roles", "permissions", "access rights", "rbac", "custom role", "limited access", "role" },
        ["Application database"] = new[] { "app database", "vishaidb", "tables", "scheduler database", "where is data stored" },
        ["Downloads & mobile app"] = new[] { "downloads", "mobile", "mobile app", "android", "iphone", "ios", "install app", "pwa", "qr code", "phone" },
        ["My account"] = new[] { "account", "password", "change password", "profile", "my password", "layout reset" },
        ["Monitor & AI settings"] = new[] { "settings", "alert settings", "alert thresholds", "thresholds", "anthropic", "api key", "ai key", "workspace id", "claude key", "model", "ai settings", "monitor settings", "email alerts" },
    };

    /// <summary>Shortcuts into a specific part of a screen.</summary>
    private static readonly Dest[] Shortcuts =
    {
        new("Connection check", "/Databases#tab-check", "Administer", "🔌", "Test every SQL connection at once", new[] { "test connections", "verify connections", "check connections", "connectivity", "can not connect", "server not connecting", "test all servers", "connection status" }, Boost: 4),
        new("Teach VishAI", "/VishAI#vp-know", "Intelligence", "🎓", "Add notes and web pages to VishAI's knowledge", new[] { "add knowledge", "teach", "learn from url", "add runbook", "upload notes", "train ai" }),
        new("VishAI memory", "/VishAI#vp-mem", "Intelligence", "🧠", "Facts VishAI always remembers", new[] { "ai memory", "remember", "facts" }),
        new("Install the mobile app", "/Downloads", "Administer", "📱", "QR code and install steps", new[] { "install mobile", "get the app", "download app", "app store" }),
        new("Cleared alerts", "/Monitor/Alerts?state=cleared", "Monitor", "🧹", "Alerts someone dismissed", new[] { "dismissed alerts", "restore alert" }),
        new("Acknowledged alerts", "/Monitor/Alerts?state=acked", "Monitor", "👀", "Alerts someone has seen", new[] { "ack alerts", "seen alerts" }),
        new("Resolved alerts", "/Monitor/Alerts?state=resolved", "Monitor", "✅", "Alerts whose problem ended", new[] { "alert history", "past alerts", "closed alerts" }),
        new("Create a SQL Agent job", "/Monitor/Agents", "Monitor", "➕", "Use + New job on the SQL Agent page", new[] { "create job", "new job", "new sql job", "add job", "make job", "create sql job", "schedule a job", "schedule job" }, Boost: 3),
        new("Add a server", "/Databases/Edit", "Administer", "➕", "Register a SQL Server or Azure SQL connection", new[] { "add server", "new server", "new connection", "add connection", "register server", "add sql server", "new database connection" }, Boost: 3),
        new("Add a report", "/Reports/Edit", "Operate", "➕", "Write a query and schedule an email", new[] { "create report", "new report", "schedule query" }),
        new("Add a backup job", "/Backups/Edit", "Operate", "➕", "Schedule a database backup", new[] { "new backup", "create backup job", "schedule backup" }),
        new("Sign-in problems", "/Account", "Administer", "🔑", "Change your password", new[] { "forgot password", "reset my password", "cannot login", "login problem" }),
        new("Alert e-mail recipients", "/Monitor/Settings", "Administer", "✉️", "Who is e-mailed when something is critical", new[] { "alert emails", "who gets alerts", "alert recipients" }),
    };

    private static readonly (string Tab, string Key, string Label)[] ServerModules =
    {
        ("dashboard", "", "Dashboard"), ("agent", "", "SQL Agent jobs"), ("actions", "", "DBA actions"), ("health", "", "Health check"), ("alerts", "", "Alerts"),
    };

    private readonly IServiceScopeFactory _scopes;
    private readonly FleetState _fleet;
    private (DateTime At, List<Dest> Items)? _dynamic;

    public SageCatalog(IServiceScopeFactory scopes, FleetState fleet) { _scopes = scopes; _fleet = fleet; }

    private static bool Allowed(ClaimsPrincipal user, string url)
    {
        var path = url.Split('?', '#')[0];
        if (user.IsInRole(Roles.Admin)) return true;
        if (user.FindFirst("kind")?.Value == "custom") return RoleAccess.IsAllowed(Permissions.Split(user.FindFirst("perm")?.Value), "GET", path);
        if (user.IsInRole(Roles.Operator)) return ViewerAccess.IsAllowedForOperator("GET", path);
        return ViewerAccess.IsAllowed("GET", path);
    }

    /// <summary>Home, every menu tile and the shortcuts: the fixed part of the index.</summary>
    public static List<Dest> StaticDests()
    {
        var list = new List<Dest> { new("Home", "/", "Operate", "🏠", "The landing page", new[] { "start", "main", "index", "front page" }) };
        foreach (var t in NavCatalog.All)
        {
            if (t.External) continue;
            list.Add(new Dest(t.Title, t.Url, t.Group, t.Icon, t.Description, TileWords.GetValueOrDefault(t.Title) ?? Array.Empty<string>()));
        }
        list.AddRange(Shortcuts);
        return list;
    }

    /// <summary>The menu tiles, the shortcuts and the live items that this person is allowed to open.</summary>
    public async Task<List<Dest>> BuildAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var list = StaticDests();
        list.AddRange(await DynamicAsync(ct));
        return list.Where(d => Allowed(user, d.Url)).ToList();
    }

    /// <summary>Everything Sage can say about one server: the server itself, its tabs and every panel.</summary>
    public static IEnumerable<Dest> ServerDests(int id, string name, string? platform, string? state, string? group)
    {
        var isAzure = platform?.Contains("Azure", StringComparison.OrdinalIgnoreCase) == true;
        yield return new Dest("Server: " + name, "/Monitor/Instance?id=" + id, "Monitor", "🛰️", $"{platform} · {state}", new[] { name, group ?? "", "server " + name }, "server", Boost: state is "crit" or "offline" ? 3 : 0);
        foreach (var (tab, _, label) in ServerModules)
        {
            if (tab == "agent" && isAzure) continue;
            yield return new Dest($"{label} on {name}", $"/Monitor/Instance?id={id}&tab={tab}", "Monitor", tab == "agent" ? "🗓️" : tab == "health" ? "🩺" : tab == "alerts" ? "🔔" : tab == "actions" ? "🛠️" : "📊", $"{label} for this server", new[] { label + " " + name, name + " " + label }, "servertab", Boost: -8);   // a generic word should prefer the menu, not one of many per-server entries
        }
        foreach (var p in MonitorQueries.Panels.Where(p => p.Group != "Azure" && p.Group != "Agent"))
            yield return new Dest($"{p.Label} on {name}", $"/Monitor/Instance?id={id}&tab={Uri.EscapeDataString(p.Group)}&panel={p.Key}", "Monitor", "📈", $"{p.Group} panel of this server", PanelWords(p.Key, p.Label, name), "panel", Boost: -8);
    }

    /// <summary>Reports, backup jobs and servers change rarely, so the live part is cached for a minute.</summary>
    private async Task<List<Dest>> DynamicAsync(CancellationToken ct)
    {
        if (_dynamic is { } c && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(60) && _fleet.All.Count == c.Items.Count(i => i.Kind == "server")) return c.Items;
        var items = new List<Dest>();
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var r in await db.Reports.AsNoTracking().OrderBy(r => r.Name).Take(300).Select(r => new { r.Id, r.Name }).ToListAsync(ct))
                items.Add(new Dest("Report: " + r.Name, "/Reports/Edit?id=" + r.Id, "Reports", "🗓️", "Open this report", new[] { r.Name }, "report"));
            foreach (var b in await db.BackupJobs.AsNoTracking().OrderBy(b => b.Name).Take(200).Select(b => new { b.Id, b.Name }).ToListAsync(ct))
                items.Add(new Dest("Backup job: " + b.Name, "/Backups/Edit?id=" + b.Id, "Backups", "💾", "Open this backup job", new[] { b.Name, "backup " + b.Name }, "backup"));
        }
        foreach (var s in _fleet.All) items.AddRange(ServerDests(s.Id, s.Name, s.Platform, s.State, s.Group));
        _dynamic = (DateTime.UtcNow, items);
        return items;
    }

    private static string[] PanelWords(string key, string label, string server)
    {
        var extra = key switch
        {
            "blocking" => new[] { "blocked", "blocker", "head blocker", "blocking sessions", "locks held" },
            "activity" => new[] { "sessions", "who is connected", "running queries", "active requests", "kill session" },
            "openTransactions" => new[] { "open transaction", "uncommitted", "long transaction" },
            "deadlocks" => new[] { "deadlock", "deadlock graph" },
            "waits" => new[] { "wait stats", "wait types", "what is slow" },
            "topQueries" => new[] { "slow queries", "expensive queries", "top sql", "worst queries", "high cpu queries" },
            "ioLatency" => new[] { "disk latency", "io", "slow disk", "file io" },
            "missingIndexes" => new[] { "missing index", "index suggestions" },
            "tempdb" => new[] { "temp db", "tempdb usage" },
            "dbLoad" => new[] { "cpu by database", "memory by database", "which database uses cpu", "which database uses memory", "cpu and memory per database" },
            "dbRequests" => new[] { "requests by database", "rpm by database", "which database is busy", "busiest database" },
            "backups" => new[] { "backup status", "last backup", "databases without backup", "backup gaps" },
            "backupHistory" => new[] { "backup log", "past backups" },
            "jobHistory" => new[] { "job history", "failed jobs", "agent history" },
            "indexFragmentation" => new[] { "fragmentation", "fragmented indexes", "rebuild index" },
            "statistics" => new[] { "stale statistics", "update statistics" },
            "tableSizes" => new[] { "biggest tables", "largest tables", "table size" },
            "errorLog" => new[] { "error log", "sql errors", "errorlog" },
            "serverConfig" => new[] { "sp_configure", "max memory", "maxdop", "server settings" },
            "disk" => new[] { "disk space", "free space", "drives", "volumes", "storage", "disk full" },
            "databases" => new[] { "database sizes", "all databases on" },
            "serverInfo" => new[] { "version", "edition", "server info", "uptime" },
            "availabilityGroups" => new[] { "always on", "availability group", "replicas", "ag" },
            "logins" => new[] { "logins", "sql logins", "security" },
            _ => Array.Empty<string>()
        };
        return extra.SelectMany(e => new[] { e, e + " " + server }).Append(label + " " + server).Append(server + " " + label).Append(label).ToArray();
    }
}
