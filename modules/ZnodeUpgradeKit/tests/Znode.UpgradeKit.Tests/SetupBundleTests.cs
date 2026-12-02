using System.Text;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.Integration;
using Znode.UpgradeKit.PostMigration;
using Znode.UpgradeKit.ZnodeUpgrade;

namespace Znode.UpgradeKit.Tests;

public class SetupBundleUnitTests
{
    [Fact]
    public void File_and_folder_names_are_safe_everywhere()
    {
        Assert.Equal("a_b_c.sql", ZukSetup.SafeName("a/b\\c.sql"));
        Assert.Equal("Client_ X_", ZukSetup.SafeName("Client: X?"));
        Assert.Equal("unnamed", ZukSetup.SafeName(" .. "));
        Assert.Equal(80, ZukSetup.SafeName(new string('x', 200)).Length);
    }
}

/// <summary>Export from one scratch kit database and import into another: same order, content, versions, projects, plans and menus; a second import changes nothing.</summary>
[Collection("LocalDb")]
public sealed class SetupBundleLocalDbTests
{
    private static async Task<(ServiceProvider Sp, string Db)> NewKitAsync()
    {
        var db = "ZukSetup_" + Guid.NewGuid().ToString("N")[..8];
        var cs = LocalDbAudit.Master + ";Initial Catalog=" + db;
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{db}]");
        await ZukMigrations.ApplyAsync(cs, "zup", NullLogger.Instance);
        var s = KitServices.Base(cs, new FakeJobs(), KitServices.NewProtector());
        s.AddSingleton<IRecurringJobManager>(new FakeRecurring());
        s.Configure<ZupOptions>(_ => { });
        s.AddScoped<ZupService>(); s.AddScoped<ZupProjects>(); s.AddSingleton<PmMenuCache>(); s.AddScoped<PmService>();
        return (s.BuildServiceProvider(), db);
    }

    private static ZupUpload File(string name, string sql) => new(name, Convert.ToBase64String(Encoding.UTF8.GetBytes(sql)));

    [Fact]
    public async Task A_bundle_round_trips_and_a_second_import_changes_nothing()
    {
        if (!LocalDbAudit.Available) return;
        var (a, dbA) = await NewKitAsync(); var (b, dbB) = await NewKitAsync();
        var folder = Path.Combine(Path.GetTempPath(), "zuk-bundle-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // ---- source: three library files in a hand-set order (not name order), one disabled, one with manual versions; a project with a plan and a post script; a menu
            using (var scope = a.CreateScope())
            {
                var zup = scope.ServiceProvider.GetRequiredService<ZupService>(); var db = scope.ServiceProvider.GetRequiredService<ZukDbContext>();
                await zup.UploadAsync(new[] { File("b_second.sql", "PRINT 2;"), File("a_third.sql", "PRINT 3;"), File("c_first.sql", "PRINT 1; -- ünïcode") }, "t", default);
                var ids = await db.ZupScripts.ToDictionaryAsync(s => s.FileName, s => s.Id);
                await zup.OrderAsync(new[] { ids["c_first.sql"], ids["b_second.sql"], ids["a_third.sql"] }, "t", default);
                await zup.UpdateSettingsAsync(ids["a_third.sql"], new ZupScriptSettings(false, null, null, null, "off for now"), "t", default);
                await zup.UpdateSettingsAsync(ids["b_second.sql"], new ZupScriptSettings(null, "Znode_9_1", "Znode_9_2", null, null), "t", default);
                var projects = scope.ServiceProvider.GetRequiredService<ZupProjects>();
                var pid = await projects.CreateAsync(new ZupProjectBody("ACME: UAT", "client"), "t", default);
                await zup.UploadAsync(new[] { File("post_fix.sql", "PRINT 'post';") }, "t", default, pid);
                var post = await db.ZupScripts.Where(s => s.ProjectId == pid).Select(s => s.Id).SingleAsync();
                await projects.SavePlanAsync(pid, new ZupPlanBody(new[] { ids["c_first.sql"], ids["b_second.sql"] }, new[] { new ZupSkip(ids["a_third.sql"], "not needed") }, null, new[] { post }), "t", default);
                var pm = scope.ServiceProvider.GetRequiredService<PmService>();
                var menu = await pm.CreateMenuAsync(new PmMenuBody("User migration", "👤", null), "t", default);
                await pm.UploadAsync(menu, new[] { File("01_users.sql", "UPDATE dbo.T SET x = 1;") }, "t", default);
                var m = await ZukSetup.ExportAsync(db, folder, "test", default);
                Assert.Equal(new[] { "c_first.sql", "b_second.sql", "a_third.sql" }, m.Library.Select(x => x.FileName));
                Assert.True(System.IO.File.Exists(Path.Combine(folder, "library", "001_c_first.sql")));
                Assert.Contains("ünïcode", await System.IO.File.ReadAllTextAsync(Path.Combine(folder, "library", "001_c_first.sql")));
                await Assert.ThrowsAsync<InvalidOperationException>(() => ZukSetup.ExportAsync(db, folder, "test", default));   // never into a folder that has files
            }

            // ---- target: import twice
            for (var i = 0; i < 2; i++)
                using (var scope = b.CreateScope())
                {
                    var r = await ZukSetup.ImportAsync(scope.ServiceProvider, folder, "importer", true, true, default);
                    Assert.Equal(0, r.Errors);
                }
            using (var scope = b.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ZukDbContext>();
                var lib = await db.ZupScripts.AsNoTracking().Where(s => s.ProjectId == null).OrderBy(s => s.Seq).ToListAsync();
                Assert.Equal(new[] { "c_first.sql", "b_second.sql", "a_third.sql" }, lib.Select(s => s.FileName));
                Assert.All(lib, s => Assert.Equal(1, s.RevisionCount));                     // the second import added no revision
                Assert.False(lib[2].Enabled); Assert.Equal("off for now", lib[2].Notes);
                Assert.True(lib[1].VersionsManual); Assert.Equal("Znode_9_2", lib[1].ToVersion);
                var rev = await db.ZupRevisions.AsNoTracking().FirstAsync(r => r.Id == lib[0].CurrentRevisionId);
                Assert.Contains("ünïcode", rev.Content);
                var p = await db.ZupProjects.AsNoTracking().SingleAsync();
                Assert.Equal("ACME: UAT", p.ClientName);
                var plan = ZupProjectPlan.Parse(p.PlanJson)!;
                Assert.Equal(new[] { lib[0].Id, lib[1].Id }, plan.Selected);
                Assert.Equal("not needed", plan.Skipped[lib[2].Id]);
                Assert.Single(plan.Post);
                Assert.Equal("01_users.sql", (await db.PmScripts.AsNoTracking().SingleAsync()).FileName);
                Assert.Single(await db.PmMenus.AsNoTracking().ToListAsync());
            }
        }
        finally
        {
            a.Dispose(); b.Dispose(); SqlConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch { }
            foreach (var db in new[] { dbA, dbB })
                try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];"); } catch { }
        }
    }
}
