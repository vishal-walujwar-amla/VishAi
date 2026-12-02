using System.Security.Claims;

namespace Znode.UpgradeKit.Integration;

/// <summary>
/// Settings of the kit, bound from the configuration section <c>ZnodeUpgradeKit</c> (see <see cref="ZukServiceCollectionExtensions.AddZnodeUpgradeKit"/>).
/// Everything has a working default except <see cref="ConnectionString"/>.
/// </summary>
public sealed class ZukOptions
{
    public const string Section = "ZnodeUpgradeKit";

    /// <summary>The kit's own database (script library, runs, history, jobs). It may be the host's database: every table lives in <see cref="Schema"/>.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>SQL schema of the kit's tables. Use <c>rpt</c> to share the tables of an existing VishAi database (same tables, same migration ids).</summary>
    public string Schema { get; set; } = "zup";

    /// <summary>Apply the kit's schema migrations at start (idempotent, safe with several instances).</summary>
    public bool ApplyMigrationsOnStart { get; set; } = true;

    /// <summary>Role that may do everything, including the administrator-only actions (library setup, approving jobs, restore).</summary>
    public string AdminRole { get; set; } = "Admin";

    /// <summary>Claim type that carries permissions such as <c>znode.run</c> (one claim per permission, or one comma-separated claim).</summary>
    public string PermissionClaim { get; set; } = "perm";

    /// <summary>Layout of the kit's pages. Null: the kit's own layout. Set to the host's layout (for example <c>/Pages/Shared/_Layout.cshtml</c>) to show
    /// the pages inside the host's menu; that layout must load Bootstrap 5.3 (CSS and bundle JS) and render the <c>Scripts</c> section.</summary>
    public string? Layout { get; set; }

    /// <summary>Sign-out address (POST) shown by the kit's own layout; null hides the button. The standalone host sets <c>~/Account/Logout</c>.</summary>
    public string? SignOutPath { get; set; }

    /// <summary>Title shown by the kit's own layout and used in e-mail subjects.</summary>
    public string ProductName { get; set; } = "Znode UpgradeKit";

    /// <summary>https address of the application, used for links in e-mails. Optional.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>Hangfire: <c>Own</c> = the kit configures Hangfire storage (in <see cref="HangfireSchema"/>) and a server;
    /// <c>Host</c> = the host already calls AddHangfire / AddHangfireServer and the kit only enqueues its jobs.</summary>
    public string Hangfire { get; set; } = "Own";
    public string HangfireSchema { get; set; } = "ZukHangFire";
    public int HangfireWorkers { get; set; } = 5;

    /// <summary>Keep the Data Protection keys (used to encrypt saved connections and backup secrets) in the kit's database.
    /// Leave false when the host already persists its keys; the standalone host sets it to true.</summary>
    public bool PersistDataProtectionKeys { get; set; }

    /// <summary>Connections defined in configuration (read-only in the UI). Referenced as <c>s:&lt;Key&gt;</c>.</summary>
    public List<ZukConfiguredConnection> Connections { get; set; } = new();

    public ZukSmtpOptions Smtp { get; set; } = new();

    /// <summary>More links for the kit's menu (for example the host's user management). <c>~/</c> is resolved against the path base.</summary>
    public List<ZukNavLink> ExtraNav { get; set; } = new();
}

public sealed class ZukNavLink
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public bool AdminOnly { get; set; }
}

public sealed class ZukConfiguredConnection
{
    /// <summary>Short id (letters, digits, '-' or '_', at most 15 characters).</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "Configured connections";
    public string ConnectionString { get; set; } = "";
    /// <summary>Scheduled script jobs may write to this instance only when true.</summary>
    public bool AllowChanges { get; set; }
}

public sealed class ZukSmtpOptions
{
    /// <summary>Empty: e-mail is switched off (notifications are skipped, nothing fails).</summary>
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    /// <summary>Auto (TLS required), StartTls, SslOnConnect or None (only to a relay on this machine).</summary>
    public string Security { get; set; } = "Auto";
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string? From { get; set; }
}

/// <summary>Who may do what. Pages and every API request go through <see cref="Has"/>.</summary>
public static class ZukAccess
{
    private static ZukOptions _o = new();

    /// <summary>Optional override by the host: return true/false to decide, or null to fall back to the default rules (admin role, permission claims).</summary>
    public static Func<ClaimsPrincipal, string, bool?>? Resolver { get; set; }

    internal static void Configure(ZukOptions o) => _o = o;

    public static bool IsAdmin(ClaimsPrincipal? user) => user?.Identity?.IsAuthenticated == true && user.IsInRole(_o.AdminRole);

    /// <summary>The permissions of the person: every claim of <see cref="ZukOptions.PermissionClaim"/>, each possibly a comma-separated list.</summary>
    public static string[] Permissions(ClaimsPrincipal? user) =>
        user is null ? Array.Empty<string>() :
        user.FindAll(_o.PermissionClaim).SelectMany(c => c.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Shared rule of the three modules: signed in; administrators may do everything; <paramref name="adminOnly"/> is never granted;
    /// otherwise the permission must be held, and View is implied by any of <paramref name="viewImpliedBy"/>.</summary>
    public static bool Has(ClaimsPrincipal? user, string permission, string adminOnly, string view, params string[] viewImpliedBy)
    {
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (Resolver?.Invoke(user, permission) is { } decided) return decided;
        if (user.IsInRole(_o.AdminRole)) return true;
        if (permission == adminOnly) return false;
        var perms = Permissions(user);
        if (perms.Contains(permission, StringComparer.OrdinalIgnoreCase)) return true;
        return permission == view && viewImpliedBy.Any(p => perms.Contains(p, StringComparer.OrdinalIgnoreCase));
    }
}
