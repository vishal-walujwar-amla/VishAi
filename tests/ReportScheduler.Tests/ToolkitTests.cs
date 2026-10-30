using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Toolkit;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

public class ToolkitCatalogTests
{
    [Fact]
    public void Every_library_query_is_a_single_read_only_statement_the_console_accepts()
    {
        Assert.NotEmpty(QueryToolkitCatalog.All);
        foreach (var q in QueryToolkitCatalog.All)
        {
            Assert.Null(ConsoleGuard.FindForbidden(q.Sql));
            Assert.True(ConsoleGuard.FindWriteKeyword(q.Sql) is null, $"'{q.Id}' contains the write keyword '{ConsoleGuard.FindWriteKeyword(q.Sql)}'");
            Assert.Single(ConsoleGuard.SplitBatches(q.Sql));
            Assert.StartsWith("SELECT", q.Sql.TrimStart(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(q.Scope, new[] { "any", "server", "database" });
        }
    }

    [Fact]
    public void Ids_and_titles_are_unique_and_every_entry_is_described()
    {
        Assert.Equal(QueryToolkitCatalog.All.Count, QueryToolkitCatalog.All.Select(q => q.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(QueryToolkitCatalog.All.Count, QueryToolkitCatalog.All.Select(q => q.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(QueryToolkitCatalog.All, q => { Assert.False(string.IsNullOrWhiteSpace(q.Description)); Assert.False(string.IsNullOrWhiteSpace(q.Category)); });
        Assert.NotNull(QueryToolkitCatalog.Find("TOP-CPU-QUERIES"));
    }
}

public class ServerVaultTests
{
    private static (ServerVault Vault, AppDbContext Db, ConnectionProtector P) Make()
    {
        var store = Guid.NewGuid().ToString();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(store).Options);
        var p = new ConnectionProtector(new EphemeralDataProtectionProvider());
        return (new ServerVault(db, p), db, p);
    }

    private static VaultSaveBody Body(string sheet = "9x", string name = "Shop DB", string host = @"sql01\PROD", string? pw = "S3cret!") =>
        new(null, sheet, name, host, "Znode", "sa_reader", pw, "Production", "note", false, true);

    [Fact]
    public void Administrators_can_do_everything_and_strangers_nothing()
    {
        var admin = VaultRights.Resolve(true, null);
        Assert.True(admin.CanOpen && admin.CanRun && admin.CanReveal && admin.SeesSheet("anything"));
        Assert.False(VaultRights.Resolve(false, null).CanOpen);
        Assert.False(VaultRights.None.SeesSheet("9x"));
    }

    [Fact]
    public void A_grant_limits_the_person_to_the_chosen_sheets_and_actions()
    {
        var r = VaultRights.Resolve(false, new VaultGrant { UserName = "asha", CanRun = true, CanReveal = false, Sheets = "9x, bad;sheet" });
        Assert.True(r.CanOpen && r.CanRun && !r.CanReveal);
        Assert.True(r.SeesSheet("9X")); Assert.False(r.SeesSheet("10x"));
        Assert.True(VaultRights.Resolve(false, new VaultGrant { UserName = "bo", Sheets = null }).SeesSheet("10x"));   // no sheets listed = all
    }

    [Fact]
    public async Task Saving_encrypts_the_password_and_listing_never_returns_it()
    {
        var (v, db, _) = Make();
        var (err, id) = await v.SaveAsync(Body(), "admin", default);
        Assert.Null(err);
        var row = await db.VaultServers.SingleAsync();
        Assert.NotEqual("S3cret!", row.PasswordProtected); Assert.DoesNotContain("S3cret", row.PasswordProtected!);
        Assert.Equal("S3cret!", v.RevealPassword(row));
        var list = await v.ListAsync(VaultRights.Resolve(true, null), default);
        Assert.True(list.Single().HasPassword);
        Assert.DoesNotContain("S3cret", System.Text.Json.JsonSerializer.Serialize(list));
        Assert.True(id > 0);
    }

    [Fact]
    public async Task A_blank_password_on_edit_keeps_the_saved_one()
    {
        var (v, db, _) = Make();
        var (_, id) = await v.SaveAsync(Body(), "admin", default);
        var (err, _) = await v.SaveAsync(Body(name: "Renamed", pw: "") with { Id = id }, "admin", default);
        Assert.Null(err);
        var row = await db.VaultServers.SingleAsync();
        Assert.Equal("Renamed", row.Name); Assert.Equal("S3cret!", v.RevealPassword(row));
    }

    [Theory]
    [InlineData("sql01;Password=x")]
    [InlineData("sql01;TrustServerCertificate=true")]
    [InlineData("host=evil")]
    [InlineData("")]
    public async Task A_host_that_could_smuggle_connection_string_options_is_refused(string host)
    {
        var (v, db, _) = Make();
        var (err, _) = await v.SaveAsync(Body(host: host), "admin", default);
        Assert.NotNull(err); Assert.Empty(db.VaultServers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a;b")]
    [InlineData("<script>")]
    public async Task Odd_sheet_names_are_refused(string sheet)
    {
        var (v, _, _) = Make();
        Assert.NotNull((await v.SaveAsync(Body(sheet: sheet), "admin", default)).Error);
    }

    [Fact]
    public async Task A_login_is_required_so_the_app_never_signs_in_with_its_own_windows_identity()
    {
        var (v, _, _) = Make();
        var b = Body() with { UserName = "" };
        Assert.NotNull((await v.SaveAsync(b, "admin", default)).Error);
    }

    [Fact]
    public async Task The_target_is_built_from_separate_fields_with_encryption_on_and_a_negative_id()
    {
        var (v, db, _) = Make();
        await v.SaveAsync(Body(host: "10.0.0.5,1433") with { AllowChanges = true, TrustCert = false }, "admin", default);
        var t = v.ToTarget(await db.VaultServers.SingleAsync());
        Assert.True(t.Id < 0); Assert.True(t.AllowChanges); Assert.Equal("Vault · 9x", t.Group);
        Assert.Equal("10.0.0.5,1433", t.Connection.DataSource); Assert.Equal("Znode", t.Connection.InitialCatalog);
        Assert.Equal("sa_reader", t.Connection.UserID); Assert.Equal("S3cret!", t.Connection.Password);
        Assert.False(t.Connection.IntegratedSecurity); Assert.False(t.Connection.TrustServerCertificate);
    }

    [Fact]
    public async Task Rights_come_from_the_grant_row_and_removing_it_removes_access()
    {
        var (v, _, _) = Make();
        Assert.False((await v.RightsAsync("asha", false, default)).CanOpen);
        Assert.Null(await v.SaveGrantAsync(new VaultGrantBody("asha", true, false, "10x"), "admin", default));
        var r = await v.RightsAsync("asha", false, default);
        Assert.True(r.CanOpen && r.CanRun && !r.CanReveal && r.SeesSheet("10x") && !r.SeesSheet("9x"));
        await v.RemoveGrantAsync("asha", default);
        Assert.False((await v.RightsAsync("asha", false, default)).CanOpen);
        Assert.True((await v.RightsAsync("anyone", true, default)).CanReveal);
    }

    [Fact]
    public async Task People_only_see_the_sheets_they_were_given()
    {
        var (v, _, _) = Make();
        await v.SaveAsync(Body(sheet: "9x", name: "A"), "admin", default);
        await v.SaveAsync(Body(sheet: "10x", name: "B"), "admin", default);
        var only10 = VaultRights.Resolve(false, new VaultGrant { UserName = "x", Sheets = "10x" });
        Assert.Equal(new[] { "B" }, (await v.ListAsync(only10, default)).Select(s => s.Name));
        Assert.Empty(await v.ListAsync(VaultRights.None, default));
        Assert.Equal(2, (await v.ListAsync(VaultRights.Resolve(true, null), default)).Count);
    }

    [Fact]
    public void The_toolkit_tile_is_admin_only_and_its_api_is_reachable_for_granted_non_admins()
    {
        Assert.True(ReportScheduler.Pages.NavCatalog.All.Single(t => t.Url == "/Tools/Toolkit").AdminOnly);
        // the endpoints check the grant themselves, so a granted Viewer must get past the role middleware
        Assert.True(ViewerAccess.IsAllowed("POST", "/api/toolkit/run"));
        Assert.True(ViewerAccess.IsAllowed("GET", "/api/toolkit/vault"));
    }
}
