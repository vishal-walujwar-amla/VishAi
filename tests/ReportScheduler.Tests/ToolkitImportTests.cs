using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Toolkit;
using Xunit;

namespace ReportScheduler.Tests;

public class ToolkitImportScrubTests
{
    // Synthetic values in the shape of real keys; split so secret scanners do not flag the test data.
    internal const string FakeSendGridKey = "S" + "G.FakeKeyAAAAbbbbCCCCdd." + "FakeSecretAAAAbbbbCCCCddddEEEEffffGGGGhhhh123";
    internal const string FakeStorageKey = "FAKEkeyAAAA" + "bbbbCCCCddddEEEEffffGGGGhhhhIIIIjjjjKKKKllllMMMMnnnnOOOOppppQQQQrrrrSSSSttttUUUUvv" + "==";

    [Theory]
    [InlineData("CREATE LOGIN [x] WITH PASSWORD=N'qwPlmZx8Kt', DEFAULT_DATABASE=[master]", "qwPlmZx8Kt")]
    [InlineData("CREATE LOGIN supp WITH PASSWORD = 'Fake-Pass@123';", "Fake-Pass@123")]
    [InlineData("UPDATE s SET Password = 'demo98765x'", "demo98765x")]
    [InlineData("CREATE CREDENTIAL c WITH IDENTITY='acct', SECRET = '" + FakeStorageKey + "'", "FAKEkeyAAAA")]
    [InlineData("xp_cmdshell 'SQLCMD -S srv -d db -U sa -P Xq7FakePw9Zt2Lm -Q \"SELECT 1\"'", "Xq7FakePw9Zt2Lm")]
    [InlineData("apikey " + FakeSendGridKey, "FakeKeyAAAA")]
    [InlineData("sv=2018-03-28&sr=c&sig=FakeSigAAAAbbbbCCCCddddEEEEffffGGGGhhhhIII%3D&se=2055", "FakeSigAAAAbbbb")]
    [InlineData("Server=x;Database=y;User Id=u;Password=Sup3rS3cret;Encrypt=true", "Sup3rS3cret")]
    [InlineData("update a set [PasswordHash] =N'AQAAAAFakeHashBBBBccccDDDDeeeeFFFFggggHHHHiiiiJJJJkkkkLLLLmmmmNA==', [SecurityStamp]= N'FakeStampAAAAbbbbCCCCd'", "AQAAAAFakeHash")]
    [InlineData("select 1 -- Fk!#Demo$P4ss!%Q-X9zz", "Fk!#Demo$P4ss!%Q-X9zz")]
    public void Secrets_are_removed_and_the_rest_of_the_script_is_kept(string text, string secret)
    {
        var clean = ToolkitImporter.Scrub(text, out var n);
        Assert.DoesNotContain(secret, clean); Assert.True(n >= 1, "nothing was counted as removed");
        Assert.Contains("<<", clean);
    }

    [Theory]
    [InlineData("SELECT TOP (10) * FROM sys.objects WHERE name LIKE 'x%' -- list objects")]
    [InlineData("ALTER INDEX ALL ON dbo.T REBUILD; -- a normal comment here")]
    [InlineData("SELECT HASHBYTES('SHA2_256', 'abc'), NEWID() -- see https://learn.microsoft.com/sql")]
    public void Ordinary_scripts_pass_through_unchanged(string text) { Assert.Equal(text, ToolkitImporter.Scrub(text, out var n)); Assert.Equal(0, n); }

    [Fact]
    public void A_hostile_cell_can_not_hang_the_import()
    {
        var evil = new string('A', 150_000) + "='" + new string('x', 100_000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _ = ToolkitImporter.Scrub(evil, out _);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), sw.Elapsed.ToString());
    }
}

public class ToolkitImportPlanTests
{
    private static ImportRow Row(string sheet, params string[] cells) => new(sheet, cells);

    [Fact]
    public void A_title_with_a_script_becomes_a_query_and_the_header_row_is_skipped()
    {
        var plan = ToolkitImporter.Plan(new[]
        {
            Row("ZnodeScript", "Script", "Link", "Remark", "Old Link"),
            Row("ZnodeScript", "Admin Users Without Roles", "SELECT a.UserName FROM AspNetZnodeUser a WHERE NOT EXISTS (SELECT 1 FROM AspNetUserRoles r WHERE r.UserId = a.AspNetZnodeUserId)", "run on any Znode DB"),
        });
        var i = Assert.Single(plan.Items);
        Assert.Equal("Admin Users Without Roles", i.Title); Assert.Equal("ZnodeScript", i.Tab); Assert.StartsWith("SELECT", i.Sql); Assert.Null(i.Url);
        Assert.Equal("run on any Znode DB", i.Description); Assert.False(i.ChangesData); Assert.Equal("Read-only checks and reports", i.Category);
    }

    [Fact]
    public void A_script_that_changes_data_is_marked_so()
    {
        var i = Assert.Single(ToolkitImporter.Plan(new[] { Row("S", "Delete old carts", "DELETE FROM ZnodeOmsSavedCart WHERE CreatedDate < DATEADD(DAY, -30, GETDATE())") }).Items);
        Assert.True(i.ChangesData); Assert.StartsWith("Changes data", i.Category);
    }

    [Fact]
    public void A_link_is_kept_as_a_link_and_other_schemes_are_refused()
    {
        var plan = ToolkitImporter.Plan(new[]
        {
            Row("L", "Deadlock tracing", "https://drive.google.com/open?id=abc", "turns on the trace flag", "https://old.example/x"),
            Row("L", "Evil", "javascript:alert(1)"),
            Row("L", "File", "ftp://host/file.sql"),
        });
        var i = Assert.Single(plan.Items);
        Assert.Equal("https://drive.google.com/open?id=abc", i.Url); Assert.Null(i.Sql); Assert.Contains("Older link", i.Description); Assert.Equal(2, plan.Skipped.Count);
    }

    [Fact]
    public void A_row_that_is_only_a_login_is_not_imported()
    {
        var plan = ToolkitImporter.Plan(new[]
        {
            Row("DBA", "Azure Portal", "dba.ops@example.com  ::  Portal-Pass@345"),
            Row("DBA", "DB Email Configuration", "Port 25 or 587 SMTP Server smtp.sendgrid.net SMTP Server User Name apikey " + ToolkitImportScrubTests.FakeSendGridKey + " From Email noreply@znode.com"),
            Row("DBA", "Znodedbback- credential", "sv=2024-05-04&si=BackupPolicy_&sr=c&sig=FakeSig0000%2Bs%2BAAAAbbbbCCCCddddEEEEfff%3D"),
            Row("DBA", "Drop database Forcefully", "Drop database Forcefully"),
        });
        Assert.Empty(plan.Items); Assert.Equal(4, plan.Skipped.Count);
    }

    [Fact]
    public void Redacted_scripts_say_so_at_the_top_and_count_the_removals()
    {
        var i = Assert.Single(ToolkitImporter.Plan(new[] { Row("D", "Readonly user", "CREATE LOGIN supp WITH PASSWORD = N'Fake-Pass@123'; GO CREATE USER supp FOR LOGIN supp;") }).Items);
        Assert.Equal(1, i.Redactions); Assert.StartsWith("-- NOTE: 1 secret", i.Sql); Assert.DoesNotContain("Fake-Pass@123", i.Sql); Assert.Contains("<<password>>", i.Sql);
    }

    [Fact]
    public void A_remark_with_an_email_and_a_login_is_left_out()
    {
        var i = Assert.Single(ToolkitImporter.Plan(new[] { Row("Z", "download.znode.com", "https://docs.google.com/document/d/abc/edit", "someone.else@example.org Test@123") }).Items);
        Assert.DoesNotContain("Test@123", i.Description); Assert.DoesNotContain("example.org", i.Description);
    }

    [Fact]
    public void A_file_name_in_the_script_column_and_a_row_cut_short_are_skipped_with_a_reason()
    {
        var plan = ToolkitImporter.Plan(new[]
        {
            Row("T", "knox np password reset", "knox np password reset-user-order cleanup script.sql"),
            new ImportRow("T", new[] { "Big delete", "DELETE FROM Orders WHERE" }, Truncated: true),
        });
        Assert.Empty(plan.Items); Assert.Contains(plan.Skipped, s => s.Reason.Contains("file name")); Assert.Contains(plan.Skipped, s => s.Reason.Contains("cut short"));
    }

    [Fact]
    public void Duplicate_titles_in_a_tab_get_a_number_and_the_tab_name_can_be_changed()
    {
        var plan = ToolkitImporter.Plan(new[] { Row("ZnodeScript", "Export", "SELECT 1 AS a FROM sys.objects"), Row("ZnodeScript", "Export", "SELECT 2 AS a FROM sys.objects") }, s => s == "ZnodeScript" ? "Znode scripts" : s);
        Assert.Equal(new[] { "Export", "Export (2)" }, plan.Items.Select(i => i.Title)); Assert.All(plan.Items, i => Assert.Equal("Znode scripts", i.Tab));
    }

    [Fact]
    public void A_row_whose_script_sits_in_the_third_column_is_found_and_a_second_script_is_kept()
    {
        var one = Assert.Single(ToolkitImporter.Plan(new[] { Row("DB Script", "Script Name", "", "Query"), Row("DB Script", "Catalog", "", "SELECT c.CatalogCode FROM ZnodePimCatalog c") }).Items);
        Assert.Equal("Catalog", one.Title); Assert.StartsWith("SELECT", one.Sql);
        var two = Assert.Single(ToolkitImporter.Plan(new[] { Row("Z", "Register User", "select a.UserId from ZnodeUser a where a.UserId <> 2", "SELECT [Extent2].[UserId] FROM [dbo].[ZnodeUserPortal] AS [Extent1] RIGHT OUTER JOIN [dbo].[ZnodeUser] AS [Extent2] ON [Extent1].[UserId] = [Extent2].[UserId]", "User Verification") }).Items);
        Assert.Contains("second script in the same row", two.Sql); Assert.Contains("User Verification", two.Description);
    }

    [Fact]
    public void Csv_with_quotes_and_line_breaks_is_read()
    {
        var rows = ToolkitImporter.ReadCsv("Script,Query\r\n\"Two lines\",\"SELECT 1\r\nFROM sys.objects WHERE name = 'a,b'\"\r\nPlain,SELECT 2 FROM sys.objects\r\n", "mine");
        Assert.Equal(3, rows.Count); Assert.Contains("\n", rows[1].Cells[1]); Assert.Contains("'a,b'", rows[1].Cells[1]);
        Assert.Equal(2, ToolkitImporter.Plan(rows).Items.Count);
    }

    [Fact]
    public void An_xlsx_workbook_is_read_sheet_by_sheet_and_a_formula_is_not_run()
    {
        using var ms = new MemoryStream();
        using (var wb = new ClosedXML.Excel.XLWorkbook())
        {
            var a = wb.AddWorksheet("Znode scripts"); a.Cell(1, 1).Value = "Script"; a.Cell(1, 2).Value = "Query"; a.Cell(2, 1).Value = "Orders today"; a.Cell(2, 2).Value = "SELECT COUNT(*) FROM ZnodeOmsOrder WHERE CAST(CreatedDate AS date) = CAST(GETDATE() AS date)";
            var b = wb.AddWorksheet("Links"); b.Cell(1, 1).Value = "Best practice"; b.Cell(1, 2).Value = "https://example.test/doc"; b.Cell(2, 1).Value = "Calc"; b.Cell(2, 2).FormulaA1 = "=1+1";
            wb.SaveAs(ms);
        }
        ms.Position = 0;
        var plan = ToolkitImporter.Plan(ToolkitImporter.ReadXlsx(ms));
        Assert.Equal(2, plan.Items.Count); Assert.Equal(new[] { "Znode scripts", "Links" }, plan.Sheets.Keys);
        Assert.Contains(plan.Items, i => i.Title == "Orders today" && i.Sql!.StartsWith("SELECT COUNT"));
        Assert.Contains(plan.Items, i => i.Url == "https://example.test/doc");
    }
}

public class ToolkitStoreTests
{
    private static (ToolkitStore Store, AppDbContext Db) Make()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        return (new ToolkitStore(db), db);
    }

    [Fact]
    public async Task The_library_tab_exists_can_be_renamed_and_never_removed()
    {
        var (s, _) = Make();
        var tabs = await s.TabsAsync(default);
        var lib = Assert.Single(tabs); Assert.Equal("library", lib.Kind); Assert.Equal(QueryToolkitCatalog.All.Count, lib.Count);
        Assert.Null(await s.RenameTabAsync(lib.Id, "Core queries", default));
        Assert.Equal("Core queries", (await s.TabsAsync(default))[0].Name);
        Assert.NotNull(await s.DeleteTabAsync(lib.Id, default));
    }

    [Fact]
    public async Task Tabs_are_added_renamed_and_removed_with_their_entries()
    {
        var (s, db) = Make();
        var (err, id) = await s.CreateTabAsync("Znode scripts", "admin", default); Assert.Null(err);
        Assert.NotNull((await s.CreateTabAsync("znode scripts", "admin", default)).Error is null ? null : "dup");   // names are unique
        Assert.NotNull((await s.CreateTabAsync("<b>x</b>", "admin", default)).Error);
        Assert.Null((await s.SaveAsync(new ToolkitSaveBody(null, id, "", "Row counts", "", "SELECT 1 AS n FROM sys.objects", null, null), "admin", default)).Error);
        Assert.Null(await s.RenameTabAsync(id, "Znode 9x", default));
        Assert.Equal(1, (await s.TabsAsync(default)).Single(t => t.Id == id).Count);
        Assert.Null(await s.DeleteTabAsync(id, default));
        Assert.Empty(db.ToolkitQueries);
    }

    [Theory]
    [InlineData("", "SELECT 1", null)]
    [InlineData("T", null, null)]
    [InlineData("T", "SELECT 1", "javascript:alert(1)")]
    public async Task An_entry_needs_a_title_and_a_script_or_a_safe_link(string title, string? sql, string? url)
    {
        var (s, _) = Make(); var lib = await s.EnsureLibraryTabAsync(default);
        Assert.NotNull((await s.SaveAsync(new ToolkitSaveBody(null, lib.Id, "", title, "", sql, url, null), "a", default)).Error);
    }

    [Fact]
    public async Task Importing_again_updates_by_title_instead_of_duplicating_and_the_listing_marks_data_changes()
    {
        var (s, db) = Make();
        var first = ToolkitImporter.Plan(new[] { new ImportRow("ZnodeScript", new[] { "Clean carts", "DELETE FROM ZnodeOmsSavedCart WHERE CreatedDate < GETDATE() - 30" }) }, _ => "Znode scripts");
        var o1 = await s.ApplyAsync(first, "a.xlsx", "admin", default); Assert.Equal(1, o1.Created); Assert.Equal(1, o1.TabsCreated);
        var second = ToolkitImporter.Plan(new[] { new ImportRow("ZnodeScript", new[] { "Clean carts", "DELETE FROM ZnodeOmsSavedCart WHERE CreatedDate < GETDATE() - 60" }) }, _ => "Znode scripts");
        var o2 = await s.ApplyAsync(second, "a.xlsx", "admin", default); Assert.Equal(0, o2.Created); Assert.Equal(1, o2.Updated);
        Assert.Single(db.ToolkitQueries); Assert.Contains("- 60", db.ToolkitQueries.Single().Sql);
        var all = await s.AllAsync(default);
        Assert.Contains(all, x => x.Custom && x.Title == "Clean carts" && x.Changes);
        Assert.Contains(all, x => !x.Custom && !x.Changes);                                         // the built-in ones are read-only
        var libId = (await s.EnsureLibraryTabAsync(default)).Id; Assert.All(all.Where(x => !x.Custom), x => Assert.Equal(libId, x.TabId));
    }
}
