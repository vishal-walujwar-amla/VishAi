using System.Security.Claims;
using System.Text;
using Hangfire;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReportScheduler.Data;
using ReportScheduler.Pages;
using ReportScheduler.Services;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Operations;
using ReportScheduler.Services.PostMigration;
using ReportScheduler.Services.Toolkit;
using ReportScheduler.Services.Users;
using ReportScheduler.Services.ZnodeUpgrade;
using Xunit;

namespace ReportScheduler.Tests;

public sealed class PostMigrationTests
{
    private static readonly PmSide Tgt = new("SQL1", "Znode10", 2), Src = new("SQL1", "Znode9", 2);
    private static PmPlanScript S(string name, string sql, string on = "Target", bool enabled = true) => new(1, name, on, sql, enabled);

    [Fact]
    public void Variables_are_replaced_by_the_chosen_database_names_escaped_for_brackets()
    {
        var sql = "INSERT INTO dbo.ZnodeUser SELECT * FROM [$(SourceDb)].dbo.ZNodeUser; -- into $(TargetDb)\nSELECT DB_NAME() AS [$(targetdb)]";
        Assert.Equal("INSERT INTO dbo.ZnodeUser SELECT * FROM [Old]]9].dbo.ZNodeUser; -- into Znode10\nSELECT DB_NAME() AS [Znode10]", PmLogic.Substitute(sql, "Znode10", "Old]9"));
        Assert.Equal((false, true), PmLogic.VariablesUsed("SELECT 1 FROM [$(SourceDb)].dbo.T"));
        Assert.Equal((false, false), PmLogic.VariablesUsed("SELECT '$(Other)'"));
        // without a source the reference stays, so the splitter reports it instead of running against a wrong name
        Assert.Contains("$(SourceDb)", PmLogic.Substitute("SELECT 1 FROM [$(SourceDb)].dbo.T", "Znode10", null));
    }

    [Fact]
    public void A_run_needs_scripts_a_source_when_a_script_uses_it_and_one_server_for_cross_database_names()
    {
        Assert.Contains(PmLogic.Validate(new List<PmPlanScript>(), Tgt, null), i => i.Blocking && i.Text.Contains("at least one"));
        Assert.Empty(PmLogic.Validate(new[] { S("a.sql", "UPDATE dbo.T SET x = 1") }, Tgt, null));
        Assert.Contains(PmLogic.Validate(new[] { S("b.sql", "SELECT 1", "Source") }, Tgt, null), i => i.Blocking && i.Text.Contains("source database"));
        Assert.Contains(PmLogic.Validate(new[] { S("c.sql", "INSERT dbo.T SELECT * FROM [$(SourceDb)].dbo.T") }, Tgt, null), i => i.Blocking && i.Text.Contains("$(SourceDb)"));
        Assert.Empty(PmLogic.Validate(new[] { S("c.sql", "INSERT dbo.T SELECT * FROM [$(SourceDb)].dbo.T") }, Tgt, Src));
        Assert.Contains(PmLogic.Validate(new[] { S("c.sql", "INSERT dbo.T SELECT * FROM [$(SourceDb)].dbo.T") }, Tgt, Src with { Server = "SQL2" }), i => i.Blocking && i.Text.Contains("different servers"));
        Assert.Contains(PmLogic.Validate(new[] { S("c.sql", "INSERT dbo.T SELECT * FROM [$(SourceDb)].dbo.T") }, Tgt with { EngineEdition = 5 }, Src), i => i.Blocking && i.Text.Contains("Azure SQL Database"));
        // a script on the source that does not name the target needs no shared server
        Assert.Empty(PmLogic.Validate(new[] { S("d.sql", "UPDATE dbo.Legacy SET Done = 1", "Source") }, Tgt, Src with { Server = "SQL2", EngineEdition = 5 }));
        Assert.Contains(PmLogic.Validate(new[] { S("e.sql", "SELECT 1") }, Tgt, Tgt), i => i.Blocking && i.Text.Contains("same database"));
        Assert.Contains(PmLogic.Validate(new[] { S("f.sql", "SELECT 1", enabled: false) }, Tgt, null), i => i.Blocking && i.Text.Contains("disabled"));
        Assert.Contains(PmLogic.Validate(new[] { S("g.sql", "USE master;\nGO\nSELECT 1") }, Tgt, null), i => i.Blocking && i.Text.Contains("USE master"));
        Assert.Empty(PmLogic.Validate(new[] { S("h.sql", "USE [$(TargetDb)];\nGO\nSELECT 1") }, Tgt, null));
        Assert.Contains(PmLogic.Validate(new[] { S("i.sql", ":r other.sql\nSELECT 1") }, Tgt, null), i => i.Blocking);
        Assert.Contains(PmLogic.Validate(new[] { S("j.sql", "-- nothing\n") }, Tgt, null), i => i.Blocking);
    }

    [Fact]
    public void Menu_names_and_icons_are_checked()
    {
        Assert.Null(PmLogic.CheckMenuName("User migration"));
        Assert.NotNull(PmLogic.CheckMenuName(" "));
        Assert.NotNull(PmLogic.CheckMenuName(new string('x', 61)));
        Assert.NotNull(PmLogic.CheckMenuName("<script>"));
        Assert.Equal("👤", PmLogic.CleanIcon("👤"));
        Assert.Equal("🧩", PmLogic.CleanIcon("abc"));
        Assert.Equal("🧩", PmLogic.CleanIcon("<b>"));
        Assert.Equal("Source", PmLogic.NormalSide("source"));
        Assert.Equal("Target", PmLogic.NormalSide("anything"));
    }

    [Fact]
    public void A_run_continues_from_the_first_unfinished_script_only_when_it_stopped()
    {
        Assert.Equal(2, PmLogic.NextSeq(new[] { (1, "Completed"), (2, "Failed"), (3, "Pending") }));
        Assert.Equal(3, PmLogic.NextSeq(new[] { (1, "Completed"), (2, "Skipped"), (3, "Pending") }));
        Assert.Null(PmLogic.NextSeq(new[] { (1, "Completed"), (2, "Skipped") }));
        Assert.Null(PmLogic.CanContinue("Failed", 2, false));
        Assert.Null(PmLogic.CanContinue("Stopped", 2, false));
        Assert.NotNull(PmLogic.CanContinue("Stopped", 2, true));
        Assert.NotNull(PmLogic.CanContinue("Stopped", null, false));
        Assert.NotNull(PmLogic.CanContinue("Running", 2, false));
        Assert.NotNull(PmLogic.CanContinue("Completed", null, false));
    }

    private static ClaimsPrincipal User(string role, string? perms = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "u"), new(ClaimTypes.Role, role) };
        if (perms is not null) { claims.Add(new("kind", "custom")); claims.Add(new("perm", perms)); }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "t"));
    }

    [Fact]
    public void Menus_and_scripts_are_administrators_only_running_needs_its_permission()
    {
        Assert.Equal(PmRights.View, PmRights.Required("GET", "/api/post-migration/menus/3"));
        Assert.Equal(PmRights.View, PmRights.Required("POST", "/api/post-migration/connections/test"));
        Assert.Equal(PmRights.Run, PmRights.Required("PUT", "/api/post-migration/menus/3/connections"));
        Assert.Equal(PmRights.Run, PmRights.Required("POST", "/api/post-migration/runs/5/continue"));
        Assert.Equal(PmRights.Manage, PmRights.Required("POST", "/api/post-migration/menus"));
        Assert.Equal(PmRights.Manage, PmRights.Required("POST", "/api/post-migration/menus/3/scripts/upload"));
        Assert.Equal(PmRights.Manage, PmRights.Required("DELETE", "/api/post-migration/scripts/9"));

        Assert.True(PmRights.Has(User(Roles.Admin), PmRights.Manage));
        Assert.False(PmRights.Has(User(Roles.Viewer), PmRights.View));
        Assert.False(PmRights.Has(User(Roles.Operator), PmRights.View));
        Assert.True(PmRights.Has(User("custom", "postmig.run"), PmRights.View));
        Assert.True(PmRights.Has(User("custom", "postmig.run"), PmRights.Run));
        Assert.False(PmRights.Has(User("custom", "postmig.run"), PmRights.Manage));
        Assert.False(PmRights.Has(User("custom", "view.postmig"), PmRights.Run));

        // the request middleware: built-in viewers and operators never reach it, a custom role opens the area with its permissions
        Assert.False(ViewerAccess.IsAllowed("GET", "/PostMigration"));
        Assert.False(ViewerAccess.IsAllowed("GET", "/api/post-migration/menus"));
        Assert.False(ViewerAccess.IsAllowedForOperator("GET", "/PostMigration/3"));
        Assert.True(RoleAccess.IsAllowed(new[] { "view.postmig" }, "GET", "/PostMigration/3"));
        Assert.True(RoleAccess.IsAllowed(new[] { "postmig.run" }, "POST", "/api/post-migration/runs"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.znode" }, "GET", "/PostMigration"));
    }

    [Fact]
    public void Post_migration_is_a_sub_menu_of_the_ZnodeUpgrade_master_menu()
    {
        var menu = NavCatalog.In(NavCatalog.ZnodeUpgrade).Where(t => t.Sidebar).Select(t => t.Url).ToList();
        Assert.Equal(new[] { "/UpgradeCenter", "/ZnodeUpgrade", "/PostMigration", "/ScriptJobs" }, menu);   // hub, then 1-2-3 of the journey
        Assert.Contains(NavCatalog.In(NavCatalog.ZnodeUpgrade), t => t.Url == "/PostMigration" && t.Title == "Post Migration Scripts" && t.AdminOnly);
        Assert.False(NavCatalog.IsTopLevel(NavCatalog.ZnodeUpgrade));
        Assert.Equal(NavCatalog.ZnodeUpgrade, NavCatalog.Locate("/PostMigration/12")?.Group);
        Assert.Equal(NavCatalog.ZnodeUpgrade, NavCatalog.Locate("/ScriptJobs/Run/4")?.Group);
        Assert.Equal(1, Array.IndexOf(NavCatalog.GroupOrder, NavCatalog.ZnodeUpgrade));   // right after the SQL Profiler entry
        Assert.DoesNotContain(NavCatalog.In(NavCatalog.Migrate), t => t.Url.Contains("Jobs"));
    }
}

/// <summary>A scratch application database plus target and source databases on LocalDB (never a real database). The real service and job run the scripts.</summary>
public sealed class PmKit : IAsyncLifetime
{
    private readonly string _sfx = Guid.NewGuid().ToString("N")[..8];
    public string AppDb => "VishAiPmApp_" + _sfx;
    public string Cs(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;
    public ServiceProvider Sp = null!;
    public FakeJobs Jobs { get; } = new();
    public ConnectionProtector Protector { get; } = new(new EphemeralDataProtectionProvider());
    public string Ref = "";
    private readonly List<string> _dbs = new();

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{AppDb}]");
        await DbBootstrapper.EnsureSchemaAsync(Cs(AppDb), NullLogger.Instance);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = Cs(AppDb) }).Build();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<IConfiguration>(cfg);
        s.AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs(AppDb), sql => sql.EnableRetryOnFailure(5)));
        s.Configure<MonitorOptions>(_ => { });
        s.Configure<ZupOptions>(o => { o.BatchTimeoutSeconds = 60; });
        s.AddSingleton(Protector);
        s.AddSingleton<MonitorTargets>();
        s.AddSingleton<IBackgroundJobClient>(Jobs);
        s.AddSingleton(new OperationTracker());
        s.AddSingleton<PmMenuCache>();
        s.AddScoped<ServerVault>(); s.AddScoped<MigrationConnectionStore>(); s.AddScoped<EndpointResolver>();
        s.AddScoped<MonitorAuditor>(); s.AddScoped<PmService>(); s.AddScoped<PmJob>();
        Sp = s.BuildServiceProvider();
        using var scope = Sp.CreateScope(); var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var srv = new TargetDatabase { Name = "LocalDB", ConnectionStringProtected = Protector.Protect(LocalDbAudit.Master), IsActive = true };
        app.TargetDatabases.Add(srv); await app.SaveChangesAsync();
        Ref = "m:" + srv.Id;
    }

    public async Task<string> NewDbAsync(string kind, string sql)
    {
        var db = "VishAiPm" + kind + "_" + _sfx + "_" + _dbs.Count; _dbs.Add(db);
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{db}]");
        await ZupKit.ExecAsync(Cs(db), sql);
        return db;
    }

    public async Task DisposeAsync()
    {
        Sp?.Dispose();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        foreach (var db in _dbs.Append(AppDb))
            try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];"); } catch { }
    }

    public async Task<T> WithAsync<T>(Func<PmService, AppDbContext, Task<T>> f)
    {
        using var scope = Sp.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<PmService>(), scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task RunJobAsync(long id)
    {
        using var scope = Sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PmJob>().RunAsync(id, CancellationToken.None);
    }

    /// <summary>A menu with these scripts (in this order); returns the menu id and the script ids by name.</summary>
    public async Task<(int Menu, Dictionary<string, int> Ids)> MenuAsync(string name, params (string Name, string Sql, string On)[] files)
    {
        var id = await WithAsync((svc, _) => svc.CreateMenuAsync(new PmMenuBody(name, "👤", null), "tester", CancellationToken.None));
        foreach (var f in files) await WithAsync((svc, _) => svc.UploadAsync(id, new[] { new ZupUpload(f.Name, Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Sql))) }, "tester", CancellationToken.None));
        var ids = await WithAsync((_, db) => db.PmScripts.AsNoTracking().Where(s => s.MenuId == id).ToDictionaryAsync(s => s.FileName, s => s.Id));
        foreach (var f in files) await WithAsync(async (svc, _) => { await svc.UpdateScriptAsync(ids[f.Name], new PmScriptSettings(null, f.On, null), CancellationToken.None); return 0; });
        await WithAsync(async (svc, _) => { await svc.OrderScriptsAsync(id, files.Select(f => ids[f.Name]).ToArray(), CancellationToken.None); return 0; });
        return (id, ids);
    }

    public Task<long> StartAsync(int menu, IEnumerable<int> scripts, string target, string? source = null) =>
        WithAsync((svc, _) => svc.StartAsync(new PmRunBody(menu, scripts.ToArray(), Ref, target, source is null ? null : Ref, source, target), "tester", CancellationToken.None));

    public Task<List<PmRunStep>> StepsAsync(long run) => WithAsync((_, db) => db.PmRunSteps.AsNoTracking().Where(s => s.RunId == run).OrderBy(s => s.Seq).ToListAsync());
    public Task<PmRun> RunAsync(long run) => WithAsync((_, db) => db.PmRuns.AsNoTracking().FirstAsync(r => r.Id == run));
}

[Collection("LocalDb")]
public sealed class PostMigrationLocalDbTests : IClassFixture<PmKit>
{
    private readonly PmKit _k;
    public PostMigrationLocalDbTests(PmKit k) { _k = k; }

    private const string TargetSchema = "CREATE TABLE dbo.ZnodeUser (Id int PRIMARY KEY, Email varchar(100) NOT NULL UNIQUE, Migrated bit NOT NULL DEFAULT 0);";
    private const string SourceSchema = "CREATE TABLE dbo.ZNodeUser (UserId int PRIMARY KEY, Email varchar(100) NOT NULL, Moved bit NOT NULL DEFAULT 0); INSERT dbo.ZNodeUser (UserId, Email) VALUES (1, 'a@x.test'), (2, 'b@x.test'), (3, 'c@x.test');";

    [Fact]
    public async Task Scripts_run_in_order_on_the_target_and_the_source_and_read_the_source_by_name()
    {
        if (!LocalDbAudit.Available) return;
        var tgt = await _k.NewDbAsync("Tgt", TargetSchema);
        var src = await _k.NewDbAsync("Src", SourceSchema);
        var (menu, ids) = await _k.MenuAsync("User migration " + Guid.NewGuid().ToString("N")[..4],
            ("01_copy_users.sql", "INSERT INTO dbo.ZnodeUser (Id, Email)\nSELECT UserId, Email FROM [$(SourceDb)].dbo.ZNodeUser;\nGO\nPRINT 'copied';", "Target"),
            ("02_flag_source.sql", "UPDATE dbo.ZNodeUser SET Moved = 1;", "Source"),
            ("03_mark.sql", "UPDATE dbo.ZnodeUser SET Migrated = 1 WHERE Email LIKE '%@x.test';", "Target"));

        // the cross-database script needs a source
        var refused = await Assert.ThrowsAsync<ZupException>(() => _k.StartAsync(menu, ids.Values, tgt));
        Assert.Contains("source", refused.Message, StringComparison.OrdinalIgnoreCase);
        // and the typed confirmation
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync((svc, _) => svc.StartAsync(new PmRunBody(menu, ids.Values.ToArray(), _k.Ref, tgt, _k.Ref, src, "wrong"), "tester", CancellationToken.None)));

        var check = await _k.WithAsync((svc, _) => svc.ValidateAsync(new PmRunBody(menu, ids.Values.ToArray(), _k.Ref, tgt, _k.Ref, src, null), CancellationToken.None));
        Assert.True((bool)check.GetType().GetProperty("ok")!.GetValue(check)!);

        var run = await _k.StartAsync(menu, ids.Values, tgt, src);
        Assert.Single(_k.Jobs.Created.Where(j => j.Type == typeof(PmJob)), j => (long)j.Args[0] == run);
        await _k.RunJobAsync(run);

        Assert.Equal("Completed", (await _k.RunAsync(run)).Status);
        Assert.All(await _k.StepsAsync(run), s => { Assert.Equal("Completed", s.Status); Assert.True(s.Atomic); });
        Assert.Equal(3, Convert.ToInt32(await ZupKit.ScalarAsync(_k.Cs(tgt), "SELECT COUNT(*) FROM dbo.ZnodeUser WHERE Migrated = 1")));
        Assert.Equal(3, Convert.ToInt32(await ZupKit.ScalarAsync(_k.Cs(src), "SELECT COUNT(*) FROM dbo.ZNodeUser WHERE Moved = 1")));
        var logs = await _k.WithAsync((_, db) => db.PmRunLogs.AsNoTracking().Where(l => l.RunId == run).Select(l => l.Message).ToListAsync());
        Assert.Contains(logs, l => l == "copied");
        // the menu remembers the databases for next time
        var m = await _k.WithAsync((_, db) => db.PmMenus.AsNoTracking().FirstAsync(x => x.Id == menu));
        Assert.Equal((tgt, src), (m.TargetDb, m.SourceDb));
    }

    [Fact]
    public async Task A_failing_script_is_rolled_back_and_the_same_run_continues_or_skips_it()
    {
        if (!LocalDbAudit.Available) return;
        var tgt = await _k.NewDbAsync("Tgt", TargetSchema + " CREATE TABLE dbo.Trail (Step varchar(20) NOT NULL);");
        var (menu, ids) = await _k.MenuAsync("Order migration " + Guid.NewGuid().ToString("N")[..4],
            ("01_ok.sql", "INSERT dbo.Trail VALUES ('one');", "Target"),
            ("02_fails.sql", "INSERT dbo.Trail VALUES ('two-a');\nGO\nINSERT dbo.ZnodeUser (Id, Email) VALUES (1, NULL);", "Target"),
            ("03_after.sql", "INSERT dbo.Trail VALUES ('three');", "Target"));
        var run = await _k.StartAsync(menu, ids.Values, tgt);
        await _k.RunJobAsync(run);

        Assert.Equal("Failed", (await _k.RunAsync(run)).Status);
        var steps = await _k.StepsAsync(run);
        Assert.Equal(new[] { "Completed", "Failed", "Pending" }, steps.Select(s => s.Status));
        Assert.Equal("sql", steps[1].FailureKind);
        Assert.Equal(2, steps[1].ErrorBatch);
        Assert.Contains("rolled back", steps[1].Error);
        // all-or-nothing: the first batch of the failed script left nothing behind
        Assert.Equal("one", string.Join(",", await TrailAsync(tgt)));

        // fix the data the script needs, then continue the same run: the completed script is not run again
        await _k.WithAsync(async (_, db) => { var s = await db.PmRunSteps.FirstAsync(x => x.Id == steps[1].Id); s.Content = s.Content.Replace("NULL", "'z@x.test'"); await db.SaveChangesAsync(); return 0; });
        await _k.WithAsync(async (svc, _) => { await svc.ContinueAsync(run, "tester", CancellationToken.None); return 0; });
        Assert.Equal("Queued", (await _k.RunAsync(run)).Status);
        await _k.RunJobAsync(run);
        Assert.Equal("Completed", (await _k.RunAsync(run)).Status);
        Assert.Equal("one,two-a,three", string.Join(",", await TrailAsync(tgt)));
        Assert.Equal(new[] { 1, 2, 1 }, (await _k.StepsAsync(run)).Select(s => s.Attempts));
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync(async (svc, _) => { await svc.ContinueAsync(run, "tester", CancellationToken.None); return 0; }));

        // a second run uses the menu's script (still broken): skip it with a reason and the rest runs
        var run2 = await _k.StartAsync(menu, new[] { ids["02_fails.sql"], ids["03_after.sql"] }, tgt);
        await _k.RunJobAsync(run2);
        Assert.Equal("Failed", (await _k.RunAsync(run2)).Status);
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync(async (svc, _) => { await svc.SkipAsync(run2, "", "tester", CancellationToken.None); return 0; }));
        await _k.WithAsync(async (svc, _) => { await svc.SkipAsync(run2, "rows already there", "tester", CancellationToken.None); return 0; });
        await _k.RunJobAsync(run2);
        Assert.Equal("Completed", (await _k.RunAsync(run2)).Status);
        Assert.Equal(new[] { "Skipped", "Completed" }, (await _k.StepsAsync(run2)).Select(s => s.Status));
        // a finished run cannot be changed any more
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync(async (svc, _) => { await svc.SkipAsync(run, "x y z", "tester", CancellationToken.None); return 0; }));
    }

    [Fact]
    public async Task Stop_cancels_the_running_script_rolls_it_back_and_the_run_can_continue()
    {
        if (!LocalDbAudit.Available) return;
        var tgt = await _k.NewDbAsync("Tgt", "CREATE TABLE dbo.Trail (Step varchar(20) NOT NULL);");
        var (menu, ids) = await _k.MenuAsync("Long migration " + Guid.NewGuid().ToString("N")[..4],
            ("01_slow.sql", "INSERT dbo.Trail VALUES ('slow');\nWAITFOR DELAY '00:00:30';", "Target"),
            ("02_next.sql", "INSERT dbo.Trail VALUES ('next');", "Target"));
        var run = await _k.StartAsync(menu, ids.Values, tgt);
        // one database, one queued or running run
        Assert.Contains("already", (await Assert.ThrowsAsync<ZupException>(() => _k.StartAsync(menu, ids.Values, tgt))).Message);

        var job = _k.RunJobAsync(run);
        for (var i = 0; i < 50 && (await _k.StepsAsync(run))[0].Status != "Running"; i++) await Task.Delay(100);
        await Task.Delay(500);
        await _k.WithAsync(async (svc, _) => { await svc.StopAsync(run, "tester", CancellationToken.None); return 0; });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await job;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), "Stop should cancel the batch, not wait for it");

        Assert.Equal("Stopped", (await _k.RunAsync(run)).Status);
        var steps = await _k.StepsAsync(run);
        Assert.Equal(("Failed", "stopped"), (steps[0].Status, steps[0].FailureKind));
        Assert.Empty(await TrailAsync(tgt));

        await _k.WithAsync(async (svc, _) => { await svc.SkipAsync(run, "too slow for the test", "tester", CancellationToken.None); return 0; });
        await _k.RunJobAsync(run);
        Assert.Equal("Completed", (await _k.RunAsync(run)).Status);
        Assert.Equal("next", string.Join(",", await TrailAsync(tgt)));
    }

    [Fact]
    public async Task Menus_are_unique_ordered_and_removed_without_losing_history()
    {
        if (!LocalDbAudit.Available) return;
        var n = Guid.NewGuid().ToString("N")[..4];
        var a = await _k.WithAsync((svc, _) => svc.CreateMenuAsync(new PmMenuBody("A " + n, null, null), "tester", CancellationToken.None));
        var b = await _k.WithAsync((svc, _) => svc.CreateMenuAsync(new PmMenuBody("B " + n, "📦", "orders"), "tester", CancellationToken.None));
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync((svc, _) => svc.CreateMenuAsync(new PmMenuBody("a " + n, null, null), "tester", CancellationToken.None)));
        await _k.WithAsync(async (svc, _) => { await svc.OrderMenusAsync(new[] { b, a }, CancellationToken.None); return 0; });
        var cache = _k.Sp.GetRequiredService<PmMenuCache>();
        var names = (await cache.GetAsync()).Select(m => m.Name).Where(x => x.EndsWith(n)).ToList();
        Assert.Equal(new[] { "B " + n, "A " + n }, names);

        // replacing a script keeps its place and counts revisions; same content is refused
        var up = (string sql, bool replace) => _k.WithAsync((svc, _) => svc.UploadAsync(a, new[] { new ZupUpload("x.sql", Convert.ToBase64String(Encoding.UTF8.GetBytes(sql)), replace) }, "tester", CancellationToken.None));
        await up("SELECT 1", false); await up("SELECT 1", false); await up("SELECT 2", false); await up("SELECT 2", true);
        var s = await _k.WithAsync((_, db) => db.PmScripts.AsNoTracking().SingleAsync(x => x.MenuId == a));
        Assert.Equal((2, "SELECT 2"), (s.Revision, s.Content));

        await _k.WithAsync(async (svc, _) => { await svc.ArchiveMenuAsync(a, "tester", CancellationToken.None); return 0; });
        Assert.DoesNotContain(await cache.GetAsync(), m => m.Id == a);
        // the name is free again once removed
        await _k.WithAsync((svc, _) => svc.CreateMenuAsync(new PmMenuBody("A " + n, null, null), "tester", CancellationToken.None));
    }

    private async Task<List<string>> TrailAsync(string db)
    {
        await using var c = new SqlConnection(_k.Cs(db)); await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT Step FROM dbo.Trail ORDER BY CASE Step WHEN 'one' THEN 1 WHEN 'two-a' THEN 2 ELSE 3 END", c);
        await using var r = await cmd.ExecuteReaderAsync();
        var l = new List<string>(); while (await r.ReadAsync()) l.Add(r.GetString(0)); return l;
    }
}
