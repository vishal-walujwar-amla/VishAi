using System.Security.Claims;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.Host.Pages.Account;
using Znode.UpgradeKit.Host.Users;
using Znode.UpgradeKit.Integration;
using Znode.UpgradeKit.PostMigration;
using Znode.UpgradeKit.ScriptJobs;
using Znode.UpgradeKit.ZnodeUpgrade;

namespace Znode.UpgradeKit.Tests;

/// <summary>The parts that make the module a kit: rights from any host's claims, connections, schema, registration, the standalone host's accounts.</summary>
public class KitIntegrationTests
{
    private static ClaimsPrincipal User(string? role, params string[] perms)
    {
        var c = new List<Claim> { new(ClaimTypes.Name, "u") };
        if (role is not null) c.Add(new(ClaimTypes.Role, role));
        c.AddRange(perms.Select(p => new Claim("perm", p)));
        return new ClaimsPrincipal(new ClaimsIdentity(c, "t"));
    }

    [Fact]
    public void Rights_come_from_the_host_s_role_and_permission_claims()
    {
        Assert.True(ZupRights.Has(User("Admin"), ZupRights.Manage));
        Assert.True(SjRights.Has(User("Admin"), SjRights.Approve));
        Assert.False(ZupRights.Has(User("User", "znode.manage"), ZupRights.Manage));          // administrator-only, never granted by a claim
        Assert.False(SjRights.Has(User("User", "scriptjobs.approve"), SjRights.Approve));
        Assert.True(ZupRights.Has(User("User", "znode.run"), ZupRights.View));                // run implies view
        Assert.True(SjRights.Has(User("User", "scriptjobs.edit"), SjRights.View));
        Assert.True(PmRights.Has(User(null, "view.postmig,postmig.run"), PmRights.Run));      // one comma-separated claim works too
        Assert.False(PmRights.Has(User("User"), PmRights.View));
        Assert.False(ZupRights.Has(new ClaimsPrincipal(new ClaimsIdentity()), ZupRights.View)); // signed out
    }

    [Fact]
    public void A_host_can_decide_rights_itself()
    {
        try
        {
            ZukAccess.Resolver = (u, p) => p == ZupRights.Manage ? true : null;
            Assert.True(ZupRights.Has(User("Editor"), ZupRights.Manage));
            Assert.False(ZupRights.Has(User("Editor"), ZupRights.Run));   // null: the default rules decide
        }
        finally { ZukAccess.Resolver = null; }
    }

    [Fact]
    public void Connection_references_are_short_and_plain()
    {
        Assert.True(ZukConnections.IsValidRef("c:12")); Assert.True(ZukConnections.IsValidRef("s:qa-local")); Assert.True(ZupService.IsValidRef("m:3"));
        Assert.False(ZukConnections.IsValidRef("c:")); Assert.False(ZukConnections.IsValidRef("c:1;x")); Assert.False(ZukConnections.IsValidRef("s:a-very-long-key-name"));
        Assert.False(ZukConnections.IsValidRef(null)); Assert.False(ZukConnections.IsValidRef("x:../1"));
    }

    [Fact]
    public void Connections_are_built_from_fields_and_cannot_be_injected()
    {
        var (b, err) = ZukConnectionsApi.Build(new("n", null, "srv.database.windows.net", "sql", "u", "p;Database=master", true, false, false, null));
        Assert.Null(err);
        Assert.Equal("p;Database=master", b!.Password);          // a ';' in a value stays inside the value
        Assert.Equal("srv.database.windows.net", b.DataSource);
        Assert.NotNull(ZukConnectionsApi.Build(new("n", null, "srv;Initial Catalog=x", "sql", "u", "p", true, false, false, null)).Error);
        Assert.Contains("this machine", ZukConnectionsApi.Build(new("n", null, "remote.example.com", "windows", null, null, false, false, false, null)).Error);
        Assert.Null(ZukConnectionsApi.Build(new("n", null, @"(localdb)\MSSQLLocalDB", "windows", null, null, false, false, false, null)).Error);
        Assert.Contains("password", ZukConnectionsApi.Build(new("n", null, "srv", "sql", "u", null, true, false, false, null)).Error);
        Assert.Null(ZukConnectionsApi.Build(new("n", null, "srv", "sql", "u", null, true, false, false, null), keepPassword: "kept").Error);   // edit keeps the stored password
        Assert.DoesNotContain("p;Database", ZukConnectionsApi.Summary(b, "sql"));
    }

    [Fact]
    public void The_schema_name_is_checked_and_placed_into_every_statement()
    {
        Assert.Equal("zup", ZukMigrations.CheckSchema("zup"));
        Assert.Throws<InvalidOperationException>(() => ZukMigrations.CheckSchema("zup]; DROP TABLE x;--"));
        Assert.Throws<InvalidOperationException>(() => ZukMigrations.CheckSchema("1abc"));
        Assert.Equal(ZukMigrations.All.Length, ZukMigrations.All.Select(m => m.Id).Distinct().Count());
        Assert.All(ZukMigrations.All.SelectMany(m => m.Statements), s => Assert.DoesNotContain("rpt.", s));
        Assert.Contains("[upg].ZupLibScripts", ZukMigrations.All.SelectMany(m => m.Statements).Select(s => ZukMigrations.Sql(s, "upg")).First(s => s.Contains("ZupLibScripts")));
        // the same ids as VishAi, so a kit on a VishAi database (schema rpt) finds them applied
        Assert.Contains(ZukMigrations.All, m => m.Id == "zup-007-execution-time");
        Assert.Contains(ZukMigrations.All, m => m.Id == "sj-002-step-transaction");
    }

    [Fact]
    public void Never_allowed_statements_are_found_outside_comments_and_strings()
    {
        Assert.NotNull(ZukSql.FindForbidden("EXEC xp_cmdshell 'dir'"));
        Assert.NotNull(ZukSql.FindForbidden("drop   database Foo"));
        Assert.Null(ZukSql.FindForbidden("-- DROP DATABASE x\nSELECT 'SHUTDOWN', [xp_cmdshell] FROM t"));
    }

    [Fact]
    public void Registration_needs_a_database_and_wires_every_module()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddZnodeUpgradeKit(empty));

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ZnodeUpgradeKit"] = "Server=(localdb)\\MSSQLLocalDB;Database=ZukReg;Integrated Security=true",
            ["ZnodeUpgradeKit:Schema"] = "upg", ["ZnodeUpgradeKit:Hangfire"] = "Host",
        }).Build();
        var s = new ServiceCollection(); s.AddLogging();
        s.AddSingleton<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>(new FakeEnv());
        s.AddZnodeUpgradeKit(cfg, o => o.ProductName = "Admin console");
        using var sp = s.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var o = scope.ServiceProvider.GetRequiredService<IOptions<ZukOptions>>().Value;
        Assert.Equal("upg", o.Schema); Assert.Equal("Admin console", o.ProductName); Assert.Contains("ZukReg", o.ConnectionString);
        Assert.Equal("upg", scope.ServiceProvider.GetRequiredService<ZukDbContext>().Schema);
        Assert.IsType<ZukConnectionStore>(scope.ServiceProvider.GetRequiredService<IZukConnectionSource>());
        foreach (var t in new[] { typeof(ZupService), typeof(ZupJob), typeof(ZupDbOps), typeof(ZupProjects), typeof(PmService), typeof(PmJob), typeof(SjService), typeof(SjRunner) })
            Assert.Contains(s, d => d.ServiceType == t);
        Assert.DoesNotContain(s, d => d.ServiceType.FullName?.Contains("BackgroundJobServer") == true);   // Hangfire = Host: the host runs its own server
    }

    [Fact]
    public void A_host_s_own_connection_source_wins()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:ZnodeUpgradeKit"] = "Server=.;Database=x;Integrated Security=true", ["ZnodeUpgradeKit:Hangfire"] = "Host" }).Build();
        var s = new ServiceCollection(); s.AddLogging();
        s.AddScoped<IZukConnectionSource, TenantSource>();
        s.AddZnodeUpgradeKit(cfg);
        Assert.Single(s, d => d.ServiceType == typeof(IZukConnectionSource));
        Assert.Equal(typeof(TenantSource), s.Single(d => d.ServiceType == typeof(IZukConnectionSource)).ImplementationType);
    }

    [Fact]
    public void Sign_in_returns_only_to_plain_local_paths()
    {
        Assert.Equal("/ZnodeUpgrade/Upgrade?run=4", LoginModel.SafeReturn("/ZnodeUpgrade/Upgrade?run=4"));
        foreach (var bad in new[] { "//evil.example", "/\\evil.example", "https://evil.example", "/Account/Login", "/api/zuk/me", "/a/../b", "/%2F%2Fevil", null, "" })
            Assert.Equal("/ZnodeUpgrade", LoginModel.SafeReturn(bad));
    }

    [Fact]
    public void Host_accounts_need_strong_passwords_and_only_known_permissions()
    {
        Assert.NotNull(HostUserService.CheckPassword("short1"));
        Assert.NotNull(HostUserService.CheckPassword("onlyletterslong"));
        Assert.Null(HostUserService.CheckPassword("Letters1234"));
        Assert.Equal("znode.run,view.postmig", HostUserService.CleanPermissions(new[] { "znode.run", "znode.manage", " view.postmig ", "scriptjobs.approve", "ZNODE.RUN" }));
        var p = HostUserService.Principal(new HostUser { Id = 5, UserName = "ann", Role = "User", Permissions = "znode.run" }, "c");
        Assert.True(ZupRights.Has(p, ZupRights.Run)); Assert.False(ZupRights.Has(p, ZupRights.Manage));
    }

    private sealed class TenantSource : IZukConnectionSource
    {
        public Task<IReadOnlyList<ZukInstance>> ListAsync(ClaimsPrincipal user, CancellationToken ct) => Task.FromResult<IReadOnlyList<ZukInstance>>(Array.Empty<ZukInstance>());
        public Task<ResolvedEndpoint?> ResolveAsync(string reference, CancellationToken ct) => Task.FromResult<ResolvedEndpoint?>(null);
        public Task<string?> WriteGateAsync(string reference, CancellationToken ct) => Task.FromResult<string?>("no");
    }

    private sealed class FakeEnv : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string ApplicationName { get; set; } = typeof(KitIntegrationTests).Assembly.GetName().Name!;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Test";
    }
}

/// <summary>Accounts of the standalone host on a scratch database: lockout, last administrator, cookie re-validation.</summary>
[Collection("LocalDb")]
public sealed class HostUsersLocalDbTests
{
    [Fact]
    public async Task Lockout_last_admin_and_stamp()
    {
        if (!LocalDbAudit.Available) return;
        var db = "ZukHostUsers_" + Guid.NewGuid().ToString("N")[..8];
        var cs = LocalDbAudit.Master + ";Initial Catalog=" + db;
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{db}]");
        try
        {
            await HostUserService.EnsureTableAsync(cs, "zup");
            await HostUserService.EnsureTableAsync(cs, "zup");   // idempotent
            var opt = new DbContextOptionsBuilder<HostDbContext>().UseSqlServer(cs).Options;
            await using var ctx = new HostDbContext(opt, Options.Create(new ZukOptions()));
            var users = new HostUserService(ctx);
            Assert.Null(await users.CreateAsync("Admin1", "Admin12345x", "Admin", null, null, default));
            Assert.NotNull(await users.CreateAsync("admin1", "Admin12345x", "Admin", null, null, default));   // names compare case-insensitively
            var (u, _) = await users.SignInAsync("ADMIN1", "Admin12345x", default);
            Assert.NotNull(u);
            var principal = HostUserService.Principal(u!, "c");
            Assert.True(await users.StillValidAsync(principal, default));
            Assert.NotNull(await users.UpdateAsync(u!.Id, "User", null, null, true, default));   // last administrator
            Assert.NotNull(await users.DeleteAsync(u.Id, default));
            for (var i = 0; i < HostUserService.MaxFailures; i++) await users.SignInAsync("admin1", "wrong-pass-1", default);
            var (locked, why) = await users.SignInAsync("admin1", "Admin12345x", default);
            Assert.Null(locked); Assert.Contains("Too many", why);
            Assert.Null(await users.SetPasswordAsync("admin1", "Another12345", default));   // also clears the lock
            Assert.False(await users.StillValidAsync(principal, default));                     // the old cookie stops working
            Assert.NotNull((await users.SignInAsync("admin1", "Another12345", default)).User);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];"); } catch { }
        }
    }
}
