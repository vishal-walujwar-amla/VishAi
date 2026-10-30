using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

public class RoleAccessTests
{
    private static bool Ok(string[] perms, string method, string path) => RoleAccess.IsAllowed(perms, method, path);

    [Fact]
    public void A_role_only_opens_the_areas_it_was_given()
    {
        var p = new[] { "view.reports" };
        Assert.True(Ok(p, "GET", "/Reports"));
        Assert.True(Ok(p, "GET", "/Reports/History"));
        Assert.True(Ok(p, "GET", "/Dashboard"));
        Assert.False(Ok(p, "GET", "/Monitor"));
        Assert.False(Ok(p, "GET", "/api/monitor/fleet"));
        Assert.False(Ok(p, "GET", "/Backups"));
        Assert.False(Ok(p, "GET", "/Dba/Incidents"));
    }

    [Fact]
    public void Without_a_change_permission_the_role_is_read_only()
    {
        var p = new[] { "view.reports", "view.monitor" };
        Assert.False(Ok(p, "GET", "/Reports/Edit"));
        Assert.False(Ok(p, "POST", "/Reports/Edit"));
        Assert.False(Ok(p, "GET", "/Monitor/Console"));
        Assert.False(Ok(p, "POST", "/api/monitor/console"));
        Assert.False(Ok(p, "POST", "/api/monitor/actions/run"));
        Assert.False(Ok(p, "POST", "/api/monitor/kill"));
        Assert.False(Ok(p, "GET", "/api/monitor/fix/1"));
    }

    [Fact]
    public void A_change_permission_lifts_only_its_own_paths()
    {
        var p = new[] { "view.monitor", "monitor.actions" };
        Assert.True(Ok(p, "POST", "/api/monitor/actions/run"));
        Assert.True(Ok(p, "GET", "/api/monitor/fix/7"));
        Assert.True(Ok(p, "POST", "/api/monitor/kill"));
        Assert.False(Ok(p, "POST", "/api/monitor/console"));
        Assert.False(Ok(p, "GET", "/Monitor/Audit"));
        Assert.False(Ok(p, "GET", "/Monitor/Settings"));
    }

    [Fact]
    public void A_change_permission_also_opens_its_area()
    {
        Assert.True(Ok(new[] { "reports.manage" }, "GET", "/Reports/Edit"));
        Assert.True(Ok(new[] { "backups.manage" }, "POST", "/Backups/RunNow"));
    }

    [Theory]
    [InlineData("/Admin/Users")]
    [InlineData("/Admin/Roles")]
    [InlineData("/hangfire")]
    [InlineData("/hangfire/jobs")]
    [InlineData("/Account/Admin")]
    public void Administration_can_never_be_granted(string path)
    {
        var everything = Permissions.All.Select(x => x.Key).ToArray();
        Assert.False(Ok(everything, "GET", path));
        Assert.False(Ok(everything, "POST", path));
    }

    [Fact]
    public void Path_tricks_do_not_help()
    {
        var p = new[] { "view.reports" };
        Assert.False(Ok(p, "GET", "/monitor"));       // case does not matter: still the monitor area
        Assert.False(Ok(p, "GET", "/MONITOR/"));
        Assert.False(Ok(p, "POST", "/Reports/Edit/"));
    }

    [Fact]
    public void Permission_keys_are_cleaned()
    {
        Assert.Equal(new[] { "view.reports" }, Permissions.Clean(new[] { "view.reports", "VIEW.REPORTS", "made.up", "" }));
        Assert.Empty(Permissions.Split("nonsense"));
    }

    [Fact]
    public void Every_permission_has_a_view_permission_for_its_area()
    {
        foreach (var p in Permissions.All.Where(x => x.Area is not null))
            Assert.Contains(Permissions.All, v => v.Key == "view." + p.Area);
    }
}

public class AccountLinksTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly IMemoryCache _cache = new MemoryCache(new MemoryCacheOptions());

    public AccountLinksTests()
    {
        var store = Guid.NewGuid().ToString();
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(store)).BuildServiceProvider();
    }
    public void Dispose() { _sp.Dispose(); _cache.Dispose(); }

    private AppDbContext NewDb() => _sp.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();
    private UserService Users(AppDbContext db) => new(db, _cache);
    private AccountLinks Links(AppDbContext db) => new(db, null!, _cache, new ConfigurationBuilder().Build());

    [Fact]
    public async Task An_invitation_without_a_password_needs_an_email_and_cannot_be_used_to_sign_in()
    {
        var db = NewDb(); var s = Users(db);
        var (u0, e0) = await s.CreateAsync("admin", "newbie", "New B", null, Roles.Viewer, null);
        Assert.Null(u0); Assert.Contains("e-mail", e0);
        var (u, e) = await s.CreateAsync("admin", "newbie", "New B", "n@corp.test", Roles.Viewer, null);
        Assert.Null(e); Assert.NotNull(u);
        Assert.False((await s.SignInAsync("newbie", "")).Ok);
        Assert.False((await s.SignInAsync("newbie", "anything12345")).Ok);
    }

    [Fact]
    public async Task A_link_sets_the_password_once_and_then_stops_working()
    {
        var db = NewDb(); var s = Users(db);
        var (u, _) = await s.CreateAsync("admin", "newbie", "New B", "n@corp.test", Roles.Viewer, null);
        var links = Links(db);
        var (token, _) = await links.CreateAsync(u!, "invite", default);

        Assert.NotNull(await links.FindAsync(token, default));
        Assert.Equal("The password must be at least 10 characters.", await links.CompleteAsync(token, "short1", default));
        Assert.Null(await links.CompleteAsync(token, "My-new-pass-42", default));
        Assert.True((await s.SignInAsync("newbie", "My-new-pass-42")).Ok);
        Assert.Null(await links.FindAsync(token, default));
        Assert.NotNull(await links.CompleteAsync(token, "Another-pass-43", default));   // second use is refused
    }

    [Fact]
    public async Task A_new_link_cancels_the_older_one_and_an_expired_link_is_refused()
    {
        var db = NewDb(); var s = Users(db);
        var (u, _) = await s.CreateAsync("admin", "newbie", "New B", "n@corp.test", Roles.Viewer, null);
        var links = Links(db);
        var (first, _) = await links.CreateAsync(u!, "reset", default);
        var (second, _) = await links.CreateAsync(u!, "reset", default);
        Assert.Null(await links.FindAsync(first, default));
        Assert.NotNull(await links.FindAsync(second, default));

        var row = db.AppUserTokens.Single(t => t.UsedUtc == null); row.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1); await db.SaveChangesAsync();
        Assert.Null(await links.FindAsync(second, default));
        Assert.Null(await links.FindAsync("garbage", default));
        Assert.Null(await links.FindAsync(null, default));
    }

    [Fact]
    public async Task The_database_holds_only_a_hash_of_the_token()
    {
        var db = NewDb(); var s = Users(db);
        var (u, _) = await s.CreateAsync("admin", "newbie", "New B", "n@corp.test", Roles.Viewer, null);
        var (token, _) = await Links(db).CreateAsync(u!, "reset", default);
        Assert.DoesNotContain(db.AppUserTokens.ToList(), t => t.TokenHash.Contains(token));
        Assert.All(db.AppUserTokens.ToList(), t => Assert.Equal(64, t.TokenHash.Length));
    }

    [Fact]
    public async Task A_custom_role_can_be_assigned_and_signs_in_with_its_permissions()
    {
        var db = NewDb(); var s = Users(db);
        db.AppRoles.Add(new AppRole { Name = "Report author", Permissions = "view.reports,reports.manage" }); await db.SaveChangesAsync();
        var (bad, err) = await s.CreateAsync("admin", "carol", "Carol", "c@corp.test", "No such role", "Correct-horse9");
        Assert.Null(bad); Assert.Equal("Choose a role.", err);
        var (u, e) = await s.CreateAsync("admin", "carol", "Carol", "c@corp.test", "Report author", "Correct-horse9");
        Assert.Null(e);
        var r = await s.SignInAsync("carol", "Correct-horse9");
        Assert.True(r.Ok);
        Assert.Equal("custom", r.Principal!.FindFirst("kind")!.Value);
        Assert.Equal("view.reports,reports.manage", r.Principal.FindFirst("perm")!.Value);
        Assert.False(r.Principal.IsInRole(Roles.Admin));
        Assert.True(await s.IsStillValidAsync(u!.Id, "Report author", r.Principal.FindFirst("stamp")!.Value));
    }

    [Fact]
    public async Task A_dba_operate_role_also_carries_the_operator_role_claim()
    {
        var p = UserService.CustomPrincipal(5, "dan", "Dan", "Night shift", new[] { "view.dba", "dba.operate" });
        Assert.True(p.IsInRole(Roles.Operator));
        Assert.Equal("Night shift", p.FindFirst(System.Security.Claims.ClaimTypes.Role)!.Value);   // the first role claim is the custom name
        await Task.CompletedTask;
    }
}
