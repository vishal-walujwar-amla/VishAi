using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Pages;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Alerts;
using ReportScheduler.Services.Users;
using System.Security.Claims;

namespace ReportScheduler.Tests;

// ======================================================================= accounts, roles, read-only viewers

public class UserServiceTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly IMemoryCache _cache = new MemoryCache(new MemoryCacheOptions());

    public UserServiceTests()
    {
        var store = Guid.NewGuid().ToString();
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(store)).BuildServiceProvider();
    }
    public void Dispose() { _sp.Dispose(); _cache.Dispose(); }

    private AppDbContext NewDb() => _sp.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();
    private UserService Svc(AppDbContext? db = null) => new(db ?? NewDb(), _cache);
    private async Task<string?> StampOf(int id) => (await NewDb().AppUsers.FindAsync(id))!.SecurityStamp;

    private async Task<AppUser> Make(UserService s, string name = "alice", string role = Roles.Viewer, string pw = "Correct-horse9")
    {
        var (u, err) = await s.CreateAsync("tester", name, "Alice A", "alice@corp.test", role, pw);
        Assert.Null(err); return u!;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("short1", false)]
    [InlineData("allletterspassword", false)]
    [InlineData("1234567890123", false)]
    [InlineData("Correct-horse9", true)]
    [InlineData("a1b2c3d4e5f6", true)]
    public void Password_rules(string? pw, bool ok) => Assert.Equal(ok, UserService.CheckPassword(pw) is null);

    [Fact]
    public void A_password_may_not_contain_the_user_name() => Assert.NotNull(UserService.CheckPassword("alice-Password1", "alice"));

    [Theory]
    [InlineData("ab")]
    [InlineData("has space")]
    [InlineData("-leading")]
    [InlineData("semi;colon")]
    [InlineData("a'b\"c")]
    public async Task Bad_user_names_are_rejected(string name)
    {
        var (u, err) = await Svc().CreateAsync("t", name, null, null, Roles.Viewer, "Correct-horse9");
        Assert.Null(u); Assert.Contains("user name", err);
    }

    [Fact]
    public async Task Creating_validates_role_email_and_duplicates_and_admin_is_an_ordinary_name()
    {
        var s = Svc(); var db = NewDb();
        Assert.Contains("role", (await s.CreateAsync("t", "bob", null, null, "Root", "Correct-horse9")).Error);
        Assert.Contains("e-mail", (await s.CreateAsync("t", "bob", null, "not-an-email", Roles.Viewer, "Correct-horse9")).Error);
        Assert.Contains("password", (await s.CreateAsync("t", "bob", null, null, Roles.Viewer, "weak")).Error);
        Assert.Null((await s.CreateAsync("t", "admin", null, null, Roles.Admin, "Correct-horse9")).Error);   // admin is a normal database account now
        await Make(s, "bob");
        Assert.Contains("already taken", (await s.CreateAsync("t", "BOB", null, null, Roles.Viewer, "Correct-horse9")).Error);   // case-insensitive
    }

    [Fact]
    public async Task Passwords_are_hashed_and_salted()
    {
        var s = Svc(); var a = await Make(s, "alice"); var b = await Make(s, "bobby");
        Assert.DoesNotContain("Correct-horse9", a.PasswordHash);
        Assert.NotEqual(a.PasswordHash, b.PasswordHash);          // same password, different salt
        Assert.True(a.PasswordHash.Length > 40);
    }

    [Fact]
    public async Task Sign_in_succeeds_for_the_right_password_and_builds_role_claims()
    {
        var s = Svc(); await Make(s, "alice", Roles.Admin);
        var r = await s.SignInAsync("alice", "Correct-horse9");
        Assert.True(r.Ok);
        Assert.True(r.Principal!.IsInRole(Roles.Admin)); Assert.Equal("alice", r.Principal.Identity!.Name); Assert.NotEqual("0", r.Principal.FindFirst("uid")!.Value);
        Assert.NotNull(NewDb().AppUsers.Single().LastLoginUtc);
        Assert.False((await s.SignInAsync("alice", "wrong")).Ok);
        Assert.False((await s.SignInAsync("nobody", "Correct-horse9")).Ok);
        Assert.False((await s.SignInAsync("", "")).Ok);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_even_against_the_right_password()
    {
        var s = Svc(); await Make(s);
        for (var i = 0; i < UserService.MaxFailedLogins; i++) Assert.False((await s.SignInAsync("alice", "nope-nope-1")).Ok);
        var locked = await s.SignInAsync("alice", "Correct-horse9");
        Assert.False(locked.Ok); Assert.Contains("locked", locked.Error);
        // an administrator re-enabling the account clears the lock
        var id = NewDb().AppUsers.Single().Id;
        Assert.Null(await Svc().UpdateAsync(id, "Alice", null, Roles.Viewer, true));
        Assert.True((await Svc().SignInAsync("alice", "Correct-horse9")).Ok);
    }

    [Fact]
    public async Task A_successful_sign_in_resets_the_failure_count()
    {
        var s = Svc(); await Make(s);
        for (var i = 0; i < 3; i++) await s.SignInAsync("alice", "nope-nope-1");
        Assert.True((await s.SignInAsync("alice", "Correct-horse9")).Ok);
        Assert.Equal(0, NewDb().AppUsers.Single().FailedLogins);
    }

    [Fact]
    public async Task A_disabled_account_cannot_sign_in()
    {
        var s = Svc(); var u = await Make(s);
        Assert.Null(await s.UpdateAsync(u.Id, "Alice", null, Roles.Viewer, false));
        var r = await s.SignInAsync("alice", "Correct-horse9");
        Assert.False(r.Ok); Assert.Contains("disabled", r.Error);
    }

    [Fact]
    public async Task Admin_signs_in_only_through_its_database_row()
    {
        var s = Svc();
        Assert.False((await s.SignInAsync("admin", "boot-strap-pw1")).Ok);     // no row, no sign-in: there is no configuration path any more
        var (outcome, _) = await s.ProvisionAdminAsync("admin", "Strong-pass-2026", null, null, "test");
        Assert.Equal(ProvisionOutcome.Created, outcome);
        var row = await NewDb().AppUsers.SingleAsync(u => u.UserName == "admin");
        Assert.Equal(Roles.Admin, row.Role); Assert.True(row.IsActive); Assert.StartsWith("AQAAAA", row.PasswordHash); Assert.DoesNotContain("Strong-pass-2026", row.PasswordHash);
        Assert.False(string.IsNullOrEmpty(row.SecurityStamp));
        var r = await s.SignInAsync("ADMIN", "Strong-pass-2026");
        Assert.True(r.Ok); Assert.True(r.Principal!.IsInRole(Roles.Admin)); Assert.Equal(row.Id.ToString(), r.Principal.FindFirst("uid")!.Value);
        Assert.False((await s.SignInAsync("admin", "wrong-pass-1")).Ok);
        Assert.False(await s.IsStillValidAsync(0, Roles.Admin));                 // an old configuration-admin cookie (uid 0) is rejected
    }

    [Fact]
    public async Task Provisioning_never_overwrites_a_password_or_promotes_another_account()
    {
        var s = Svc();
        Assert.Equal(ProvisionOutcome.Created, (await s.ProvisionAdminAsync("admin", "Strong-pass-2026", null, null, "test")).Outcome);
        Assert.Equal(ProvisionOutcome.AlreadyAdministrator, (await s.ProvisionAdminAsync("admin", "Other-pass-2027", null, null, "test")).Outcome);
        Assert.True((await s.SignInAsync("admin", "Strong-pass-2026")).Ok);      // the rerun did not change the password
        await Make(s, "bob", Roles.Viewer);
        Assert.Equal(ProvisionOutcome.ExistsWithOtherRole, (await s.ProvisionAdminAsync("BOB", "Bob-admin-2026", null, null, "test")).Outcome);
        Assert.Equal(Roles.Viewer, (await NewDb().AppUsers.SingleAsync(u => u.UserName == "bob")).Role);
        Assert.Equal(ProvisionOutcome.Invalid, (await s.ProvisionAdminAsync("root", "weak", null, null, "test")).Outcome);
        Assert.Equal(ProvisionOutcome.Created, (await s.ProvisionAdminAsync("legacy", "short", null, null, AdminProvisioner.MigratedBy, enforcePolicy: false)).Outcome);
    }

    [Fact]
    public async Task A_password_reset_ends_the_sessions_opened_with_the_old_password()
    {
        var s = Svc(); var u = await Make(s, "alice", Roles.Admin);
        var before = (await s.SignInAsync("alice", "Correct-horse9")).Principal!.FindFirst("stamp")!.Value;
        Assert.True(await s.IsStillValidAsync(u.Id, Roles.Admin, before));
        Assert.Null(await s.ResetPasswordByNameAsync("alice", "Brand-new-pass7"));
        Assert.False(await s.IsStillValidAsync(u.Id, Roles.Admin, before));
        Assert.True(await s.IsStillValidAsync(u.Id, Roles.Admin, await StampOf(u.Id)));
        Assert.Contains("no account", await s.ResetPasswordByNameAsync("nobody", "Brand-new-pass7"));
    }

    [Fact]
    public async Task The_last_active_administrator_is_always_protected()
    {
        var withoutBoot = Svc(); var only = await Make(withoutBoot, "root", Roles.Admin);
        Assert.Contains("last active administrator", await withoutBoot.UpdateAsync(only.Id, "Root", null, Roles.Viewer, true));
        Assert.Contains("last active administrator", await withoutBoot.UpdateAsync(only.Id, "Root", null, Roles.Admin, false));
        Assert.Contains("last active administrator", await withoutBoot.DeleteAsync(only.Id, "someone-else"));
        var second = await Make(withoutBoot, "root2", Roles.Admin);
        Assert.Null(await withoutBoot.UpdateAsync(second.Id, "Root2", null, Roles.Viewer, true));       // two admins: one may step down
        Assert.Contains("last active administrator", await withoutBoot.UpdateAsync(only.Id, "Root", null, Roles.Viewer, true));
    }

    [Fact]
    public async Task You_cannot_delete_your_own_account_but_can_delete_others()
    {
        var s = Svc(); var a = await Make(s, "alice"); var b = await Make(s, "bobby");
        Assert.Contains("signed in with", await s.DeleteAsync(a.Id, "ALICE"));
        Assert.Null(await s.DeleteAsync(b.Id, "alice"));
        Assert.Single(await s.ListAsync());
        Assert.Contains("not found", await s.DeleteAsync(999, "x"));
    }

    [Fact]
    public async Task Reset_and_own_password_change_follow_the_rules()
    {
        var s = Svc(); var u = await Make(s);
        Assert.Contains("at least", await s.ResetPasswordAsync(u.Id, "weak"));
        Assert.Null(await s.ResetPasswordAsync(u.Id, "Brand-new-pass7"));
        Assert.False((await s.SignInAsync("alice", "Correct-horse9")).Ok);
        Assert.True((await s.SignInAsync("alice", "Brand-new-pass7")).Ok);
        Assert.Contains("current password", await s.ChangeOwnPasswordAsync("alice", "wrong", "Another-pass-8"));
        Assert.Contains("at least", await s.ChangeOwnPasswordAsync("alice", "Brand-new-pass7", "x"));
        Assert.Null(await s.ChangeOwnPasswordAsync("alice", "Brand-new-pass7", "Another-pass-8"));
        Assert.True((await s.SignInAsync("alice", "Another-pass-8")).Ok);
        Assert.Contains("could not be found", await s.ChangeOwnPasswordAsync("admin", "x", "Another-pass-9"));
    }

    [Fact]
    public async Task A_disabled_deleted_or_re_roled_account_stops_being_valid_immediately()
    {
        var s = Svc(); var keep = await Make(s, "root", Roles.Admin); var u = await Make(s, "alice", Roles.Admin);
        var stamp = u.SecurityStamp;
        Assert.True(await s.IsStillValidAsync(u.Id, Roles.Admin, stamp));
        Assert.False(await s.IsStillValidAsync(u.Id, Roles.Viewer, stamp));     // the cookie claims a role the account no longer has
        Assert.Null(await s.UpdateAsync(u.Id, "Alice", null, Roles.Viewer, true));
        Assert.False(await s.IsStillValidAsync(u.Id, Roles.Admin, stamp));      // demoted: the old Admin cookie is rejected
        Assert.False(await s.IsStillValidAsync(u.Id, Roles.Viewer, stamp));     // and the role change rotated the stamp
        Assert.True(await s.IsStillValidAsync(u.Id, Roles.Viewer, await StampOf(u.Id)));
        Assert.Null(await s.UpdateAsync(u.Id, "Alice", null, Roles.Viewer, false));
        Assert.False(await s.IsStillValidAsync(u.Id, Roles.Viewer, await StampOf(u.Id)));   // disabled
        Assert.False(await s.IsStillValidAsync(12345, Roles.Viewer));           // never existed
        Assert.False(await s.IsStillValidAsync(0, Roles.Admin));                // no configuration account exists
    }
}

public class ViewerAccessTests
{
    [Theory]
    [InlineData("GET", "/Dashboard")]
    [InlineData("GET", "/Monitor")]
    [InlineData("GET", "/Monitor/Instance")]
    [InlineData("GET", "/Monitor/Databases")]
    [InlineData("GET", "/Monitor/Alerts")]
    [InlineData("GET", "/Insights/Advisor")]
    [InlineData("GET", "/Insights/Quality")]
    [InlineData("GET", "/Reports")]
    [InlineData("GET", "/Reports/History")]
    [InlineData("GET", "/Account")]
    [InlineData("GET", "/api/monitor/fleet")]
    [InlineData("GET", "/api/monitor/dbhealth")]
    [InlineData("GET", "/api/monitor/panel")]
    [InlineData("GET", "/api/prefs/layout-home")]
    [InlineData("POST", "/Logout")]
    [InlineData("POST", "/Account")]
    [InlineData("PUT", "/api/prefs/layout-home")]
    [InlineData("DELETE", "/api/prefs/layout-home")]
    [InlineData("POST", "/api/insights/runs/start")]
    [InlineData("POST", "/api/monitor/fleet/refresh")]
    public void Viewers_may_look_and_may_save_their_own_layout(string method, string path) => Assert.True(ViewerAccess.IsAllowed(method, path));

    [Theory]
    [InlineData("GET", "/Admin/Users")]
    [InlineData("GET", "/Admin/Database")]
    [InlineData("GET", "/hangfire")]
    [InlineData("GET", "/hangfire/jobs/failed")]
    [InlineData("GET", "/Monitor/Console")]
    [InlineData("GET", "/Monitor/Changes")]
    [InlineData("GET", "/Monitor/Audit")]
    [InlineData("GET", "/Monitor/Settings")]
    [InlineData("GET", "/Monitor/Tuning")]
    [InlineData("GET", "/Insights/Assistant")]
    [InlineData("GET", "/Databases/Edit")]
    [InlineData("GET", "/Configure")]
    [InlineData("GET", "/Reports/Edit")]
    [InlineData("GET", "/Backups/Settings")]
    [InlineData("GET", "/api/monitor/audit")]
    [InlineData("GET", "/api/monitor/changes/runs")]
    [InlineData("GET", "/api/insights/schema")]
    [InlineData("POST", "/api/monitor/console")]
    [InlineData("POST", "/api/monitor/kill")]
    [InlineData("POST", "/api/monitor/actions/run")]
    [InlineData("POST", "/api/monitor/actions/preview")]
    [InlineData("POST", "/api/monitor/tuning/apply")]
    [InlineData("POST", "/api/monitor/settings/alerts")]
    [InlineData("POST", "/api/monitor/alerts/ack")]
    [InlineData("POST", "/api/insights/assistant")]
    [InlineData("POST", "/api/insights/rules/save")]
    [InlineData("POST", "/api/insights/rules/test")]
    [InlineData("POST", "/api/insights/runs/delete")]
    [InlineData("POST", "/Reports/Edit")]
    [InlineData("POST", "/Databases/Edit")]
    [InlineData("POST", "/Backups/RunNow")]
    [InlineData("POST", "/Admin/Users")]
    [InlineData("POST", "/hangfire/jobs/actions/requeue")]
    public void Viewers_are_kept_out_of_administration_queries_and_every_change(string method, string path) => Assert.False(ViewerAccess.IsAllowed(method, path));

    [Theory]
    [InlineData("/admin/users")]
    [InlineData("/ADMIN/USERS/")]
    [InlineData("/Monitor/console/")]
    [InlineData("/HANGFIRE")]
    public void Matching_ignores_case_and_a_trailing_slash(string path) => Assert.False(ViewerAccess.IsAllowed("GET", path));

    [Theory]
    [InlineData("/Administration")]       // a different page that merely starts with the same letters is not blocked
    [InlineData("/Monitoring")]
    public void Only_whole_path_segments_are_matched(string path) => Assert.True(ViewerAccess.IsAllowed("GET", path));

    [Fact]
    public void Unknown_write_verbs_are_not_allowed() => Assert.False(ViewerAccess.IsAllowed("PATCH", "/Dashboard"));
}

public class NavCatalogRoleTests
{
    private static ClaimsPrincipal Who(string? role) => role is null ? new ClaimsPrincipal(new ClaimsIdentity())
        : new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "x"), new Claim(ClaimTypes.Role, role) }, "Cookies"));
    private static List<string> Titles(ClaimsPrincipal? u) => NavCatalog.GroupedFor(u).SelectMany(g => g).Select(t => t.Title).ToList();

    [Fact]
    public void Viewers_do_not_see_tools_they_cannot_open_but_keep_the_monitoring_ones()
    {
        var v = Titles(Who(Roles.Viewer));
        foreach (var hidden in new[] { "Query console", "Audit log", "Users & roles", "Application database", "SQL Agent jobs", "AI Query Assistant", "Databases", "Email delivery" }) Assert.DoesNotContain(hidden, v);
        foreach (var kept in new[] { "Dashboard", "Command center", "Database health", "Alerts", "Performance Advisor", "Data Quality Monitor", "My account", "Reports" }) Assert.Contains(kept, v);
    }

    [Fact]
    public void Administrators_see_every_tile_and_signed_out_visitors_see_none()
    {
        Assert.Equal(NavCatalog.All.Length, Titles(Who(Roles.Admin)).Count);
        Assert.Empty(Titles(null));
        Assert.Empty(Titles(Who(null)));
    }

    [Fact]
    public void Tile_titles_are_unique_because_they_are_the_layout_ids()
    {
        Assert.Equal(NavCatalog.All.Length, NavCatalog.All.Select(t => t.Title).Distinct().Count());
        Assert.All(NavCatalog.All, t => Assert.DoesNotContain("\"", t.Title));
    }

    [Fact]
    public void Everything_that_viewer_access_denies_is_admin_only_in_the_catalog()
    {
        foreach (var t in NavCatalog.All.Where(t => !t.External || t.Url == "/hangfire"))
            if (!ViewerAccess.IsAllowed("GET", t.Url)) Assert.True(t.AdminOnly, $"'{t.Title}' ({t.Url}) is closed to viewers, so its tile must be admin-only");
    }
}

// ======================================================================= monitoring: ignore list, health verdicts, alert rule, query library

public class IgnoreListTests
{
    [Fact]
    public void Patterns_are_split_cleaned_and_turned_into_like_patterns()
    {
        Assert.Equal(new[] { "ReportServer%", "ReportServerTempDB", "Test_%" }, MonitorQueries.IgnorePatterns(" ReportServer* ; ReportServerTempDB,\nTest_*, , "));
        Assert.Empty(MonitorQueries.IgnorePatterns(null)); Assert.Empty(MonitorQueries.IgnorePatterns("  ,; "));
        Assert.Single(MonitorQueries.IgnorePatterns("a*,A*"));                                // case-insensitive duplicates collapse
    }

    [Theory]
    [InlineData("x'; DROP TABLE t;--")]
    [InlineData("a' UNION SELECT name FROM sys.sql_logins --")]
    [InlineData("[evil] \"quote\" \\ ( )")]
    public void Dangerous_characters_never_reach_the_sql(string hostile)
    {
        var sql = MonitorQueries.IgnoreTable(hostile);
        Assert.DoesNotContain(";", sql); Assert.DoesNotContain("[", sql); Assert.DoesNotContain("\"", sql);
        Assert.Equal(0, sql.Count(c => c == '\'') % 2);                                        // quotes stay balanced: N'..' literals only
        var literals = System.Text.RegularExpressions.Regex.Matches(sql, "N'([^']*)'").Select(m => m.Groups[1].Value).Where(v => v.Length > 0);
        Assert.All(literals, v => Assert.Matches("^[A-Za-z0-9_%$#@. -]+$", v));                  // only plain pattern characters ever sit inside a literal
        foreach (var p in MonitorQueries.IgnorePatterns(hostile)) Assert.DoesNotContain('\'', p);
    }

    [Theory]
    [InlineData("ReportServer", "ReportServer*", true)]
    [InlineData("ReportServerTempDB", "ReportServer*", true)]
    [InlineData("reportserver", "ReportServer*", true)]
    [InlineData("MyReportServer", "ReportServer*", false)]
    [InlineData("Sales", "ReportServer*", false)]
    [InlineData("Test_1", "Test_*", true)]
    [InlineData("TestX1", "Test_*", true)]            // _ is a single-character wildcard, like in LIKE
    [InlineData("Test", "Test_*", false)]
    [InlineData("a.b", "a.b", true)]                   // dots are literal, not regex
    [InlineData("axb", "a.b", false)]
    [InlineData("Sales", "", false)]
    [InlineData("", "ReportServer*", false)]
    public void Name_matching_follows_like_rules(string name, string list, bool ignored) => Assert.Equal(ignored, MonitorQueries.IsIgnored(name, list));

    [Fact]
    public void Defaults_ignore_the_reporting_services_catalogs_and_settings_are_normalized()
    {
        var t = new AlertThresholds();
        Assert.True(MonitorQueries.IsIgnored("ReportServer", t.IgnoredDatabases)); Assert.True(MonitorQueries.IsIgnored("ReportServerTempDB", t.IgnoredDatabases));
        t.IgnoredDatabases = "ReportServer*,, x'y ; Z*"; t.Normalize();
        Assert.Equal("ReportServer*, xy, Z*", t.IgnoredDatabases);
    }
}

public class AgentAlertRuleTests
{
    private static List<AlertCandidate> Eval(Dictionary<string, object?> m, AlertThresholds? t = null) => AlertRules.Evaluate(m, null, t ?? new AlertThresholds(), false);

    [Fact]
    public void A_stopped_agent_with_enabled_jobs_raises_a_warning()
    {
        var found = Eval(new() { ["agent_status"] = "Stopped", ["agent_jobs_enabled"] = 3 });
        var a = Assert.Single(found, c => c.Key == "agent_stopped");
        Assert.Equal(1, a.Severity); Assert.Equal("jobs", a.Kind); Assert.Contains("3 enabled job", a.Detail);
    }

    [Theory]
    [InlineData("Running", 3)]
    [InlineData("Stopped", 0)]
    [InlineData(null, 3)]
    public void No_alert_when_the_agent_runs_or_has_nothing_to_do(string? status, int enabled) =>
        Assert.DoesNotContain(Eval(new() { ["agent_status"] = status, ["agent_jobs_enabled"] = enabled }), c => c.Key == "agent_stopped");

    [Fact]
    public void The_agent_alert_can_be_switched_off() =>
        Assert.DoesNotContain(Eval(new() { ["agent_status"] = "Stopped", ["agent_jobs_enabled"] = 3 }, new AlertThresholds { AgentAlerts = false }), c => c.Key == "agent_stopped");
}

public class DatabaseHealthAssessTests
{
    private static readonly DateTime Now = new(2026, 10, 22, 12, 0, 0);
    private static AlertThresholds T => new();

    private static DbHealthItem Db(string name = "Sales", Action<DbHealthItem>? tweak = null)
    {
        var d = new DbHealthItem { Name = name, State = "ONLINE", Recovery = "SIMPLE", PageVerify = "CHECKSUM", LastFull = Now.AddHours(-3), LastCheckDb = Now.AddDays(-2), SizeMb = 100 };
        tweak?.Invoke(d); return d;
    }
    private static DbHealthItem Run(DbHealthItem d, SqlPlatform p = SqlPlatform.OnPrem, AlertThresholds? t = null) { DatabaseHealthService.Assess(d, p, t ?? T, Now); return d; }

    [Fact] public void A_well_kept_database_is_healthy() { var d = Run(Db()); Assert.Equal("ok", d.Health); Assert.Empty(d.Findings); }

    [Fact] public void An_offline_database_is_critical() => Assert.Equal("crit", Run(Db(tweak: d => d.State = "RECOVERY_PENDING")).Health);

    [Theory]
    [InlineData(10, "ok")]
    [InlineData(30, "warn")]     // no full or differential for more than 26 h
    [InlineData(24 * 9, "crit")] // the weekly full was missed and nothing came after it
    public void Backup_age_sets_the_verdict(int hours, string expected) => Assert.Equal(expected, Run(Db(tweak: d => d.LastFull = Now.AddHours(-hours))).Health);

    [Fact]
    public void A_recent_differential_covers_a_day_old_full()
    {
        var d = Run(Db(tweak: x => { x.LastFull = Now.AddHours(-40); x.LastDiff = Now.AddHours(-2); }));
        Assert.Equal("ok", d.Health);
    }

    [Theory]                     // weekly full on Sunday, differential every 3 hours, log every 5 minutes: never a warning, whatever the day
    [InlineData(1)] [InlineData(4)] [InlineData(7 * 24 + 5)] [InlineData(8 * 24 - 1)]
    public void A_weekly_full_with_differentials_and_logs_is_healthy_all_week(int fullHoursAgo)
    {
        var d = Run(Db(tweak: x => { x.Recovery = "FULL"; x.LastFull = Now.AddHours(-fullHoursAgo); x.LastDiff = Now.AddHours(-Math.Min(fullHoursAgo, 2)); x.LastLog = Now.AddMinutes(-4); }));
        Assert.Equal("ok", d.Health); Assert.Empty(d.Findings);
    }

    [Fact]
    public void A_missed_weekly_full_with_current_differentials_is_a_warning_not_critical()
    {
        var d = Run(Db(tweak: x => { x.Recovery = "FULL"; x.LastFull = Now.AddDays(-10); x.LastDiff = Now.AddHours(-2); x.LastLog = Now.AddMinutes(-5); }));
        Assert.Equal("warn", d.Health); Assert.Contains("weekly full backup (differential and log backups are current)", d.Findings[0]);
    }

    [Fact]
    public void The_full_backup_interval_comes_from_the_settings()
    {
        var daily = new AlertThresholds { FullBackupDays = 1 }; daily.Normalize();
        Assert.Equal("warn", Run(Db(tweak: x => { x.LastFull = Now.AddDays(-3); x.LastDiff = Now.AddHours(-1); }), t: daily).Health);
        var monthly = new AlertThresholds { FullBackupDays = 30 }; monthly.Normalize();
        Assert.Equal("ok", Run(Db(tweak: x => { x.LastFull = Now.AddDays(-20); x.LastDiff = Now.AddHours(-1); }), t: monthly).Health);
    }

    [Fact] public void Never_backed_up_is_critical() => Assert.Contains("No full backup", string.Join(";", Run(Db(tweak: d => d.LastFull = null)).Findings));

    [Fact]
    public void Unreadable_backup_history_is_unknown_not_missing()
    {
        var d = Run(Db(tweak: x => { x.LastFull = null; x.BackupKnown = false; }));
        Assert.Equal("ok", d.Health); Assert.Empty(d.Findings);
    }

    [Theory] [InlineData("tempdb")] [InlineData("model")]
    public void Tempdb_and_model_are_exempt_from_backup_checks(string name) => Assert.Equal("ok", Run(Db(name, d => d.LastFull = null)).Health);

    [Fact]
    public void Azure_sql_databases_are_not_flagged_for_backups_it_does_by_itself() =>
        Assert.Equal("ok", Run(Db(tweak: d => { d.LastFull = null; d.LastCheckDb = null; }), SqlPlatform.AzureDb).Health);

    [Fact]
    public void Full_recovery_without_log_backups_is_a_warning()
    {
        var d = Run(Db(tweak: x => { x.Recovery = "FULL"; x.LastLog = null; }));
        Assert.Equal("warn", d.Health); Assert.Contains("log backup", d.Findings[0]);
        Assert.Equal("ok", Run(Db(tweak: x => { x.Recovery = "FULL"; x.LastLog = Now.AddHours(-1); })).Health);
        Assert.Equal("warn", Run(Db(tweak: x => { x.Recovery = "FULL"; x.LastLog = Now.AddHours(-30); })).Health);
    }

    [Theory] [InlineData(50, "ok")] [InlineData(85, "warn")] [InlineData(95, "crit")]
    public void Log_fullness_sets_the_verdict(double used, string expected) => Assert.Equal(expected, Run(Db(tweak: d => d.LogUsedPct = used)).Health);

    [Fact]
    public void Checkdb_age_and_never()
    {
        Assert.Equal("ok", Run(Db(tweak: d => d.LastCheckDb = Now.AddDays(-10))).Health);
        Assert.Equal("warn", Run(Db(tweak: d => d.LastCheckDb = Now.AddDays(-45))).Health);
        Assert.Equal("warn", Run(Db(tweak: d => d.LastCheckDb = null)).Health);
    }

    [Fact]
    public void Risky_options_are_flagged()
    {
        Assert.Equal("warn", Run(Db(tweak: d => d.AutoShrink = true)).Health);
        Assert.Equal("warn", Run(Db(tweak: d => d.AutoClose = true)).Health);
        Assert.Equal("crit", Run(Db(tweak: d => d.PageVerify = "NONE")).Health);
        Assert.Equal("warn", Run(Db(tweak: d => d.PageVerify = "TORN_PAGE_DETECTION")).Health);
    }

    [Fact]
    public void A_log_that_cannot_truncate_only_matters_when_it_is_getting_full()
    {
        Assert.Equal("ok", Run(Db(tweak: d => { d.LogReuseWait = "ACTIVE_TRANSACTION"; d.LogUsedPct = 10; })).Health);
        Assert.Equal("warn", Run(Db(tweak: d => { d.LogReuseWait = "ACTIVE_TRANSACTION"; d.LogUsedPct = 60; })).Health);
    }

    [Fact]
    public void Ignored_databases_show_no_findings_and_no_colour()
    {
        var d = Run(Db("ReportServerTempDB", x => { x.LastFull = null; x.State = "OFFLINE"; x.LogUsedPct = 99; }));
        Assert.True(d.Ignored); Assert.Equal("ignored", d.Health); Assert.Empty(d.Findings);
        Assert.Equal("crit", Run(Db("ReportServerTempDB", x => x.State = "OFFLINE"), t: new AlertThresholds { IgnoredDatabases = "" }).Health);   // empty list: counts again
    }

    [Fact]
    public void Azure_storage_and_resource_use_sets_the_verdict()
    {
        DbHealthItem Az(Action<DbHealthItem> tweak) => Run(Db(tweak: d => { d.Tier = "Standard"; d.MaxSizeMb = 10240; tweak(d); }), SqlPlatform.AzureDb);
        Assert.Equal("ok", Az(d => d.UsedPct = 40).Health);
        Assert.Equal("warn", Az(d => d.UsedPct = 85).Health);
        Assert.Equal("crit", Az(d => d.UsedPct = 93).Health);
        Assert.Equal("warn", Az(d => d.CpuPct = 80).Health);
        Assert.Equal("crit", Az(d => d.CpuPct = 95).Health);
        Assert.Equal("warn", Az(d => d.DataIoPct = 80).Health);
        Assert.Equal("crit", Az(d => d.WorkersPct = 99).Health);
        Assert.Contains("GB limit", Az(d => d.UsedPct = 93).Findings[0]);
    }
}

public class QueryLibraryPlatformTests
{
    [Fact]
    public void Panel_keys_are_unique_and_every_panel_has_sql_for_at_least_one_platform()
    {
        Assert.Equal(MonitorQueries.Panels.Length, MonitorQueries.Panels.Select(p => p.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var p in MonitorQueries.Panels)
            Assert.True(new[] { SqlPlatform.OnPrem, SqlPlatform.ManagedInstance, SqlPlatform.AzureDb }.Any(pl => MonitorQueries.Get(p.Key, pl) is not null), p.Key);
    }

    [Fact]
    public void Platform_specific_panels_exist_only_where_the_views_exist()
    {
        foreach (var k in new[] { "azureObjective", "azureResources", "azureServerResources", "azureElasticPools", "azureConnections", "azureFirewall", "azureAutoTuning", "azureGeo" })
        {
            Assert.NotNull(MonitorQueries.Get(k, SqlPlatform.AzureDb)); Assert.Null(MonitorQueries.Get(k, SqlPlatform.OnPrem)); Assert.Null(MonitorQueries.Get(k, SqlPlatform.ManagedInstance));
        }
        foreach (var k in new[] { "agentStatus", "agentJobsFull" }) { Assert.NotNull(MonitorQueries.Get(k, SqlPlatform.OnPrem)); Assert.Null(MonitorQueries.Get(k, SqlPlatform.AzureDb)); }
        Assert.All(MonitorQueries.Panels.Where(p => p.MasterScoped), p => Assert.Equal("Azure", p.Group));
        Assert.NotNull(MonitorQueries.Get("fleetAgent", SqlPlatform.ManagedInstance));
        Assert.Null(MonitorQueries.Get("fleetAgent", SqlPlatform.AzureDb));
    }

    [Theory]
    [InlineData("fleetCore", SqlPlatform.AzureDb, "master", "fleetCoreMaster")]
    [InlineData("fleetExtras", SqlPlatform.AzureDb, "MASTER", "fleetExtrasMaster")]
    [InlineData("fleetVolumes", SqlPlatform.AzureDb, "Master", "fleetVolumesMaster")]
    [InlineData("fleetDbs", SqlPlatform.AzureDb, "master", "fleetDbsMaster")]
    [InlineData("fleetCore", SqlPlatform.AzureDb, "SalesDb", "fleetCore")]        // a real database: the per-database queries
    [InlineData("fleetCore", SqlPlatform.AzureDb, "", "fleetCore")]
    [InlineData("fleetCore", SqlPlatform.AzureDb, null, "fleetCore")]
    [InlineData("fleetCore", SqlPlatform.OnPrem, "master", "fleetCore")]           // SQL Server's master is just the default database
    [InlineData("fleetCore", SqlPlatform.ManagedInstance, "master", "fleetCore")]
    [InlineData("fleetSessions", SqlPlatform.AzureDb, "master", "fleetSessions")]  // no server-level variant needed
    [InlineData("fleetPerf", SqlPlatform.AzureDb, "master", "fleetPerf")]
    public void An_azure_connection_to_master_polls_the_whole_server_with_server_level_queries(string key, SqlPlatform platform, string? database, string expected) =>
        Assert.Equal(expected, MonitorQueries.FleetKey(key, platform, database));

    [Fact]
    public void Server_level_queries_exist_only_on_azure_and_read_only_views_that_exist_in_master()
    {
        foreach (var k in new[] { "fleetCoreMaster", "fleetExtrasMaster", "fleetVolumesMaster", "fleetDbsMaster" })
        {
            Assert.Null(MonitorQueries.Get(k, SqlPlatform.OnPrem)); Assert.Null(MonitorQueries.Get(k, SqlPlatform.ManagedInstance));
            var sql = MonitorQueries.Get(k, SqlPlatform.AzureDb, "ReportServer*")!;
            Assert.Contains("sys.resource_stats", sql);
            Assert.DoesNotContain("dm_db_resource_stats", sql);      // not available in master
            Assert.DoesNotContain("database_files", sql);
            Assert.Contains("N'ReportServer%'", sql);                // the ignore list applies here too
        }
    }

    [Fact]
    public void The_ignore_token_is_always_replaced_so_no_query_leaves_it_behind()
    {
        foreach (var pl in new[] { SqlPlatform.OnPrem, SqlPlatform.ManagedInstance, SqlPlatform.AzureDb })
            foreach (var k in AllKeys()) Assert.DoesNotContain("__", MonitorQueries.Get(k, pl, "ReportServer*") ?? "");
        Assert.Contains("N'ReportServer%'", MonitorQueries.Get("fleetExtras", SqlPlatform.OnPrem, "ReportServer*"));
        Assert.DoesNotContain("UNION ALL SELECT N'", MonitorQueries.Get("fleetExtras", SqlPlatform.OnPrem, null)!);
    }

    internal static IEnumerable<string> AllKeys() => MonitorQueries.Panels.Select(p => p.Key)
        .Concat(new[] { "identity", "fleetSessions", "fleetTran", "fleetCore", "fleetExtras", "fleetPerf", "fleetVolumes", "fleetDbs", "fleetAgent",
                        "fleetCoreMaster", "fleetExtrasMaster", "fleetVolumesMaster", "fleetDbsMaster" });
}

// ======================================================================= real SQL Server (LocalDB)

[Collection("LocalDb")]   // one at a time: they share one SQL Server and starve each other when parallel
public class MonitoringDepthLocalDbTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly MonitorSettingsService _settings;
    private readonly IOptions<MonitorOptions> _opt = Options.Create(new MonitorOptions());
    private readonly MonitorTarget _master = new(1, "LocalDB", "Test", new SqlConnectionStringBuilder(LocalDbAudit.Master + ";Initial Catalog=master"), false, false);

    public MonitoringDepthLocalDbTests()
    {
        var store = Guid.NewGuid().ToString();
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(store)).BuildServiceProvider();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var scopes = _sp.GetRequiredService<IServiceScopeFactory>();
        _targets = new MonitorTargets(scopes, new ConnectionProtector(new EphemeralDataProtectionProvider()), cfg, _opt);
        _monitor = new MonitorService(_targets, _opt);
        _settings = new MonitorSettingsService(scopes, _opt);
    }
    public void Dispose() => _sp.Dispose();

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 }; await cmd.ExecuteNonQueryAsync();
    }

    // The real runner passes these as SqlParameters (MonitorQueries.BuildParameters); a parse-only check must declare them itself.
    private const string Declares = "DECLARE @top int, @sort nvarchar(20), @hours int, @minPages int, @includeSleeping int, @fullHours int, @logMinutes int, @search nvarchar(100);\n";

    [LocalDbFact]
    public async Task Every_query_in_the_library_parses_on_every_platform()
    {
        // SET PARSEONLY checks the T-SQL grammar without resolving objects, so Azure-only views can be checked on a local server too.
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        var failures = new List<string>();
        foreach (var pl in new[] { SqlPlatform.OnPrem, SqlPlatform.ManagedInstance, SqlPlatform.AzureDb })
            foreach (var key in QueryLibraryPlatformTests.AllKeys())
            {
                var sql = MonitorQueries.Get(key, pl, "ReportServer*, Test_*");
                if (sql is null) continue;
                try
                {
                    await using (var on = new SqlCommand("SET PARSEONLY ON;\n" + Declares + sql, c)) await on.ExecuteNonQueryAsync();
                }
                catch (SqlException ex) { failures.Add($"{key} on {pl}: {ex.Message}"); }
                finally { await using var off = new SqlCommand("SET PARSEONLY OFF;", c); await off.ExecuteNonQueryAsync(); }
            }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [LocalDbFact]
    public async Task The_ignore_table_filters_database_names_on_a_real_server_and_hostile_input_is_harmless()
    {
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        async Task<List<string>> Names(string ignore)
        {
            var list = new List<string>();
            await using var cmd = new SqlCommand($"SELECT d.name FROM sys.databases d WHERE NOT EXISTS (SELECT 1 FROM {MonitorQueries.IgnoreTable(ignore)} WHERE d.name LIKE ig.p) ORDER BY d.name", c);
            await using var r = await cmd.ExecuteReaderAsync(); while (await r.ReadAsync()) list.Add(r.GetString(0)); return list;
        }
        var all = await Names("");
        Assert.Contains("master", all); Assert.Contains("model", all);
        var some = await Names("mast*, MODEL");
        Assert.DoesNotContain("master", some); Assert.DoesNotContain("model", some); Assert.Contains("msdb", some);
        Assert.Equal(all.Count, (await Names("x'; DROP DATABASE master;--")).Count);          // sanitized text matches nothing and breaks nothing
        Assert.Contains("master", await Names("a'); DELETE FROM sys.x; --"));
    }

    [LocalDbFact]
    public async Task A_real_poll_reports_sizes_version_edition_and_agent_state()
    {
        var alerts = new AlertEngine(_sp.GetRequiredService<IServiceScopeFactory>(), _settings, NullLogger<AlertEngine>.Instance);
        var store = new MetricsStore(_sp.GetRequiredService<IServiceScopeFactory>(), _opt, NullLogger<MetricsStore>.Instance);
        var collector = new FleetCollector(_targets, _monitor, new FleetState(), _opt, _settings, alerts, store, NullLogger<FleetCollector>.Instance);
        var s = await collector.PollOneAsync(_master, default);
        Assert.True(Convert.ToDouble(s.Metrics["total_db_gb"]) > 0, "total size");
        Assert.False(string.IsNullOrEmpty(s.Metrics["largest_db"]?.ToString()));
        Assert.True(Convert.ToDouble(s.Metrics["largest_db_gb"]) > 0);
        Assert.Matches(@"^\d+\.\d+\.\d+", s.Metrics["product_version"]!.ToString());
        Assert.False(string.IsNullOrEmpty(s.Metrics["edition"]?.ToString()));
        Assert.True(Convert.ToInt32(s.Metrics["db_count"]) >= 4);
        // the agent step needs msdb; on a server where it is readable the counts are present
        if (!s.Metrics.ContainsKey("fleetAgent_error")) Assert.True(s.Metrics.ContainsKey("agent_jobs_total"));
    }

    [LocalDbFact]
    public async Task Database_health_lists_every_database_with_size_state_and_marks_ignored_ones()
    {
        var name = "ReportServerQA_" + Guid.NewGuid().ToString("N")[..8];
        await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{name}];");
        try
        {
            var svc = new DatabaseHealthService(_targets, _monitor, _settings, _opt);
            var r = await svc.GetAsync(_master, refresh: true, default);
            Assert.Null(r.Error); Assert.Equal("SQL Server", r.Platform); Assert.Equal("server", r.Scope);
            Assert.True(r.Items.Count >= 5); Assert.True(r.TotalMb > 0);
            var master = r.Items.Single(i => i.Name == "master");
            Assert.True(master.SizeMb > 0 && master.DataMb > 0 && master.LogMb > 0); Assert.Equal("ONLINE", master.State);
            Assert.Equal("SIMPLE", master.Recovery); Assert.True(master.CompatLevel >= 130);
            var rs = r.Items.Single(i => i.Name == name);
            Assert.True(rs.Ignored); Assert.Equal("ignored", rs.Health); Assert.Empty(rs.Findings);
            Assert.True(r.Items.Select(i => i.SizeMb ?? 0).SequenceEqual(r.Items.Select(i => i.SizeMb ?? 0).OrderByDescending(x => x)), "sorted by size");
            var again = await svc.GetAsync(_master, refresh: false, default);
            Assert.Same(r, again);                                                             // 30 s cache
        }
        finally { try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];"); } catch { /* best effort */ } }
    }

    [LocalDbFact]
    public async Task Database_health_reports_an_unreachable_server_as_an_error_not_an_exception()
    {
        var dead = new MonitorTarget(9, "Dead", "Test", new SqlConnectionStringBuilder("Server=tcp:127.0.0.1,1;Database=x;User ID=u;Password=p;Encrypt=False;Connect Timeout=2"), false, false);
        var r = await new DatabaseHealthService(_targets, _monitor, _settings, _opt).GetAsync(dead, true, default);
        Assert.False(string.IsNullOrEmpty(r.Error)); Assert.Empty(r.Items); Assert.DoesNotContain("Password", r.Error);
    }

    [LocalDbFact]
    public async Task Master_mode_fleet_queries_summarise_every_database_of_the_server_from_resource_stats()
    {
        // sys.resource_stats only exists on Azure, so the same queries run here against a stand-in table with known numbers.
        var db = "VishAiFakeRs_" + Guid.NewGuid().ToString("N")[..8];
        await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}];");
        try
        {
            var cs = LocalDbAudit.Master + ";Initial Catalog=" + db;
            await Exec(cs, """
                CREATE TABLE dbo.fake_rs (database_name sysname, end_time datetime, sku nvarchar(20), storage_in_megabytes float, avg_cpu_percent decimal(5,2), avg_data_io_percent decimal(5,2),
                  avg_log_write_percent decimal(5,2), max_worker_percent decimal(5,2), max_session_percent decimal(5,2), dtu_limit int, max_bytes bigint);
                INSERT dbo.fake_rs VALUES
                  (N'SalesDb',        DATEADD(MINUTE, -10, GETUTCDATE()), N'S3', 800,    40,  10,  5,   3,   2,   100, 1073741824),
                  (N'SalesDb',        DATEADD(HOUR,   -1,  GETUTCDATE()), N'S3', 700,    99,  99,  99,  99,  99,  100, 1073741824),
                  (N'BigDb',          DATEADD(MINUTE, -5,  GETUTCDATE()), N'P1', 102400, 90,  20,  10,  40,  30,  125, 536870912000),
                  (N'ReportServerQ',  DATEADD(MINUTE, -5,  GETUTCDATE()), N'S0', 50,     100, 100, 100, 100, 100, 10,  268435456),
                  (N'DroppedDb',      DATEADD(HOUR,   -5,  GETUTCDATE()), N'S0', 10,     100, 100, 100, 100, 100, 10,  268435456);
                """);
            await using var c = new SqlConnection(cs); await c.OpenAsync();
            async Task<ResultSetDto> Run(string key, string? ignore)
            {
                var sql = MonitorQueries.Get(key, SqlPlatform.AzureDb, ignore)!.Replace("sys.resource_stats", "dbo.fake_rs").Replace(MonitorQueries.AzureMaxBytes, "r.max_bytes");
                return (await SqlRunner.RunAsync(c, sql, null, 30, 100, default))[0];
            }
            object? Cell(ResultSetDto s, string col, int row = 0) => s.Rows[row][s.Columns.IndexOf(col)];

            var core = await Run("fleetCoreMaster", "ReportServer*");
            Assert.Equal(90m, Convert.ToDecimal(Cell(core, "cpu_pct")));            // BigDb; the older SalesDb sample, the ignored and the stale databases do not count
            Assert.Equal(20m, Convert.ToDecimal(Cell(core, "data_io_pct"))); Assert.Equal(10m, Convert.ToDecimal(Cell(core, "log_write_pct")));
            Assert.Equal(40m, Convert.ToDecimal(Cell(core, "worker_pct"))); Assert.Equal(30m, Convert.ToDecimal(Cell(core, "session_pct")));
            Assert.Equal("Logical server", Cell(core, "service_tier")); Assert.True(Convert.ToInt32(Cell(core, "db_count")) >= 1);
            Assert.Equal(0, Convert.ToInt32(Cell(core, "db_not_online")));

            var extras = await Run("fleetExtrasMaster", "ReportServer*");
            Assert.InRange(Convert.ToDouble(Cell(extras, "min_disk_free_pct")), 21.8, 22.0);   // SalesDb: 800 MB of 1 GB used
            Assert.Equal(0, Convert.ToInt32(Cell(extras, "dbs_missing_backup")));

            var vols = await Run("fleetVolumesMaster", "ReportServer*");
            Assert.Equal(2, vols.Rows.Count);
            Assert.Equal("SalesDb", Cell(vols, "mount", 0)); Assert.Equal("BigDb", Cell(vols, "mount", 1));      // fullest first
            Assert.InRange(Convert.ToDouble(Cell(vols, "free_pct", 0)), 21.8, 22.0); Assert.Equal(1.0m, Convert.ToDecimal(Cell(vols, "total_gb", 0)));
            Assert.Equal(80.0m, Convert.ToDecimal(Cell(vols, "free_pct", 1))); Assert.Equal(500.0m, Convert.ToDecimal(Cell(vols, "total_gb", 1)));

            var dbs = await Run("fleetDbsMaster", "ReportServer*");
            Assert.InRange(Convert.ToDouble(Cell(dbs, "total_db_gb")), 100.78, 100.79); Assert.Equal("BigDb", Cell(dbs, "largest_db"));
            Assert.InRange(Convert.ToDouble(Cell(dbs, "largest_db_gb")), 99.99, 100.01); Assert.Contains("server", Cell(dbs, "edition")!.ToString());

            // with nothing ignored the noisy database counts again
            Assert.Equal(100m, Convert.ToDecimal(Cell(await Run("fleetCoreMaster", ""), "cpu_pct")));
            Assert.Equal(3, (await Run("fleetVolumesMaster", "")).Rows.Count);
            // a server with no recent samples yields NULL numbers (one row), never an error
            await using (var del = new SqlCommand("DELETE dbo.fake_rs", c)) await del.ExecuteNonQueryAsync();
            var empty = await Run("fleetCoreMaster", "ReportServer*"); Assert.Single(empty.Rows); Assert.Null(Cell(empty, "cpu_pct"));
        }
        finally { try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];"); } catch { /* best effort */ } }
    }

    [LocalDbFact]
    public async Task The_built_in_tile_is_hidden_when_its_server_is_already_monitored()
    {
        var protector = new ConnectionProtector(new EphemeralDataProtectionProvider());
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=PRODSQL01;Database=app;User ID=u;Password=p;" }).Build();
        var scopes = _sp.GetRequiredService<IServiceScopeFactory>();
        var targets = new MonitorTargets(scopes, protector, cfg, _opt);
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.TargetDatabases.Add(new TargetDatabase { Id = 5, Name = "Other", MonitorEnabled = true, ConnectionStringProtected = protector.Protect("Server=OTHER01;Database=master;User ID=u;Password=p;") });
            await db.SaveChangesAsync();
        }
        Assert.Contains(await targets.ListMonitoredAsync(default), t => t.IsBuiltIn);                     // different server: built-in stays
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.TargetDatabases.Add(new TargetDatabase { Id = 6, Name = "Same server", MonitorEnabled = true, ConnectionStringProtected = protector.Protect("Server=prodsql01;Database=master;User ID=u;Password=p;") });
            await db.SaveChangesAsync();
        }
        var list = await targets.ListMonitoredAsync(default);
        Assert.DoesNotContain(list, t => t.IsBuiltIn);                                                   // same server (any case): one tile only
        Assert.Equal(2, list.Count);
    }
}
