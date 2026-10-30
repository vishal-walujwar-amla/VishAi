using ClosedXML.Excel;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Audit;

namespace ReportScheduler.Tests;

/// <summary>These need a real SQL Server (LocalDB on Windows). Without one they are skipped, never silently passed.</summary>
public sealed class LocalDbFactAttribute : FactAttribute
{
    public LocalDbFactAttribute() { if (!LocalDbAudit.Available) Skip = "SQL Server LocalDB is not available on this machine."; }
}

internal static class LocalDbAudit
{
    public const string Master = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=20";

    public static readonly bool Available = Probe();

    private static bool Probe()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var c = new SqlConnection(Master); c.Open();
            using var cmd = new SqlCommand("SELECT IS_SRVROLEMEMBER('sysadmin')", c);
            return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
        }
        catch { return false; }
    }
}

/// <summary>Builds a scratch database with a known history of deletes, updates, DDL and a SQL Audit file, once for all tests in the class.</summary>
public sealed class AuditDbFixture : IAsyncLifetime
{
    public string Db { get; } = "VishAiAuditTest_" + Guid.NewGuid().ToString("N")[..8];
    public string Login { get; } = "qa_audit_" + Guid.NewGuid().ToString("N")[..8];
    public string AuditName { get; } = "VishAiQa_" + Guid.NewGuid().ToString("N")[..8];
    public string AuditDir { get; } = Path.Combine(Path.GetTempPath(), "vishai-audit-" + Guid.NewGuid().ToString("N")[..8]);
    public string WindowsUser { get; private set; } = "";
    public string DbCs => LocalDbAudit.Master + ";Initial Catalog=" + Db;

    public DateTime TStart, TMid, TEnd;
    public ServiceProvider Services = null!;
    public ChangeAuditService Audit = null!;
    public MonitorTarget Target = null!;

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<DateTime> Now(string cs)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT SYSDATETIME()", c);
        return (DateTime)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        Directory.CreateDirectory(AuditDir);
        await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{Db}]; ALTER DATABASE [{Db}] SET RECOVERY FULL; BACKUP DATABASE [{Db}] TO DISK = 'NUL';");
        await using (var c = new SqlConnection(LocalDbAudit.Master)) { await c.OpenAsync(); await using var cmd = new SqlCommand("SELECT SUSER_SNAME()", c); WindowsUser = (string)(await cmd.ExecuteScalarAsync())!; }

        await Exec(LocalDbAudit.Master, $"CREATE LOGIN [{Login}] WITH PASSWORD = 'Qa!{Guid.NewGuid():N}aA1', CHECK_POLICY = OFF;");
        await Exec(DbCs, $"CREATE USER [{Login}] FOR LOGIN [{Login}]; ALTER ROLE db_datareader ADD MEMBER [{Login}]; ALTER ROLE db_datawriter ADD MEMBER [{Login}];");
        await Exec(DbCs, $"ALTER DATABASE [{Db}] SET QUERY_STORE = ON (QUERY_CAPTURE_MODE = ALL);");

        await Exec(DbCs, """
            CREATE TABLE dbo.AllTypes (Id int NOT NULL PRIMARY KEY, Flag bit NOT NULL, Name nvarchar(50) NULL, Amount decimal(9,2) NULL, At datetime NULL);
            CREATE TABLE dbo.ZnodeProduct (ProductId int NOT NULL PRIMARY KEY, Name nvarchar(100) NOT NULL, Price decimal(10,2) NOT NULL,
                CreatedBy int NOT NULL, CreatedDate datetime NOT NULL, ModifiedBy int NOT NULL, ModifiedDate datetime NOT NULL);
            CREATE INDEX IX_ZnodeProduct_ModifiedDate ON dbo.ZnodeProduct (ModifiedDate);
            CREATE INDEX IX_ZnodeProduct_CreatedDate ON dbo.ZnodeProduct (CreatedDate);
            CREATE TABLE dbo.ZnodeUser (UserId int NOT NULL PRIMARY KEY, FirstName nvarchar(50), LastName nvarchar(50), Email nvarchar(100));
            INSERT dbo.ZnodeUser VALUES (7, N'Asha', N'Rao', N'asha@store.test'), (9, N'Vik', N'Shah', N'vik@store.test');
            CREATE TABLE dbo.BigNoIndex (Id int NOT NULL PRIMARY KEY, ModifiedDate datetime NOT NULL, ModifiedBy int NULL);
            INSERT dbo.BigNoIndex SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), GETDATE(), 7 FROM sys.all_objects a CROSS JOIN sys.all_columns b;
            INSERT dbo.AllTypes VALUES (1, 1, N'one', 12.50, '2024-01-02T03:04:05'), (2, 0, NULL, NULL, NULL);
            INSERT dbo.ZnodeProduct SELECT n, N'Product ' + CAST(n AS nvarchar(5)), n * 10 + 0.5, 7, GETDATE(), 7, GETDATE() FROM (VALUES (1),(2),(3),(4),(5),(6)) v(n);
            """);

        // SQL Server Audit to a file: this is the same function (sys.fn_get_audit_file) Azure SQL Auditing files are read with.
        await Exec(LocalDbAudit.Master, $"CREATE SERVER AUDIT [{AuditName}] TO FILE (FILEPATH = N'{AuditDir}\\') WITH (ON_FAILURE = CONTINUE); ALTER SERVER AUDIT [{AuditName}] WITH (STATE = ON);");
        await Exec(DbCs, $"CREATE DATABASE AUDIT SPECIFICATION [Spec_{AuditName}] FOR SERVER AUDIT [{AuditName}] ADD (DELETE ON SCHEMA::dbo BY public), ADD (UPDATE ON SCHEMA::dbo BY public), ADD (SCHEMA_OBJECT_CHANGE_GROUP) WITH (STATE = ON);");

        await Task.Delay(1500);
        TStart = await Now(DbCs);

        // Phase 1: a user deletes three products (autocommit).
        await Exec(DbCs, $"EXECUTE AS LOGIN = '{Login}'; DELETE dbo.ZnodeProduct WHERE ProductId IN (1, 2, 3); REVERT;");
        // Phase 2: the same user starts to delete another one, then rolls back.
        await Exec(DbCs, $"EXECUTE AS LOGIN = '{Login}'; BEGIN TRAN; DELETE dbo.ZnodeProduct WHERE ProductId = 4; ROLLBACK; REVERT;");
        // Phase 3: the admin updates, deletes, creates a table and adds products.
        await Exec(DbCs, """
            UPDATE dbo.ZnodeProduct SET Price = Price + 1, ModifiedBy = 9, ModifiedDate = GETDATE() WHERE ProductId IN (5, 6);
            DELETE dbo.AllTypes WHERE Id IN (1, 2);
            CREATE TABLE dbo.QaDdl (a int);
            INSERT dbo.ZnodeProduct VALUES (7, N'New one', 5, 9, GETDATE(), 9, GETDATE()), (8, N'New two', 6, 9, GETDATE(), 9, GETDATE());
            """);
        await Task.Delay(1500);
        TMid = await Now(DbCs);
        await Task.Delay(1500);
        // Phase 4: the user deletes one more, later.
        await Exec(DbCs, $"EXECUTE AS LOGIN = '{Login}'; DELETE dbo.ZnodeProduct WHERE ProductId = 5; REVERT;");
        TEnd = await Now(DbCs);
        await Exec(DbCs, "EXEC sys.sp_query_store_flush_db;");
        await Task.Delay(1500);   // let the audit file flush

        var name = Guid.NewGuid().ToString();
        Services = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var opt = Options.Create(new MonitorOptions { AuditActivityScanRowLimit = 100 });
        var targets = new MonitorTargets(Services.GetRequiredService<IServiceScopeFactory>(), new ConnectionProtector(new EphemeralDataProtectionProvider()), cfg, opt);
        Audit = new ChangeAuditService(targets, new MonitorService(targets, opt), opt, NullLogger<ChangeAuditService>.Instance);
        Target = new MonitorTarget(1, "LocalDB", "Test", new SqlConnectionStringBuilder(LocalDbAudit.Master + ";Initial Catalog=" + Db), AllowChanges: false, IsBuiltIn: false);
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        async Task Try(string sql) { try { await Exec(LocalDbAudit.Master, sql); } catch { /* best-effort cleanup */ } }
        await Try($"ALTER DATABASE [{Db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; USE master; DROP DATABASE [{Db}];");
        await Try($"ALTER SERVER AUDIT [{AuditName}] WITH (STATE = OFF); DROP SERVER AUDIT [{AuditName}];");
        await Try($"DROP LOGIN [{Login}];");
        try { Directory.Delete(AuditDir, true); } catch { /* ignore */ }
        Services?.Dispose();
    }
}

[Collection("LocalDb")]   // one at a time: they share one SQL Server and starve each other when parallel
public class ChangeAuditLocalDbTests : IClassFixture<AuditDbFixture>
{
    private readonly AuditDbFixture _f;
    public ChangeAuditLocalDbTests(AuditDbFixture f) => _f = f;

    private AuditOptions Full(Action<AuditOptions>? tweak = null)
    {
        var o = new AuditOptions { From = _f.TStart.AddSeconds(-1), To = _f.TEnd.AddSeconds(1), SchemaChanges = true, Statements = true };
        tweak?.Invoke(o);
        return o;
    }

    private Task<ChangeAuditReport> Run(AuditOptions o) => _f.Audit.RunAsync(_f.Target, _f.Db, o, CancellationToken.None);

    [LocalDbFact]
    public async Task The_probe_reports_a_readable_log_with_its_coverage()
    {
        var p = await _f.Audit.ProbeAsync(_f.Target, _f.Db, CancellationToken.None);
        Assert.True(p.CanReadLog, p.LogMessage);
        Assert.Equal("SQL Server", p.Platform);
        Assert.Equal("FULL", p.Coverage!.RecoveryModel);
        Assert.NotNull(p.Coverage.Earliest);
        Assert.True(p.QueryStore);
        Assert.True(p.DefaultTrace);
    }

    [LocalDbFact]
    public async Task Who_deleted_what_is_consolidated_from_the_transaction_log()
    {
        var r = await Run(Full());
        Assert.True(r.LogAvailable, r.LogMessage);

        var userDeletes = r.Summary.Single(s => s.User == _f.Login && s.Table == "dbo.ZnodeProduct" && s.Operation == "DELETE");
        Assert.Equal(4, userDeletes.Rows);               // 3 in phase 1 + 1 in phase 4; the rolled-back one is NOT counted
        Assert.Equal(2, userDeletes.Transactions);
        var adminDeletes = r.Summary.Single(s => s.User == _f.WindowsUser && s.Table == "dbo.AllTypes" && s.Operation == "DELETE");
        Assert.Equal(2, adminDeletes.Rows);
        Assert.Equal(6, r.DeletedRowCount);
        Assert.True(r.RolledBackTransactions >= 1);
        Assert.Equal(0, r.InsertedRowCount);             // inserts are off by default
    }

    [LocalDbFact]
    public async Task Deleted_row_values_are_decoded_and_rolled_back_deletes_are_flagged()
    {
        var r = await Run(Full());
        var products = r.DeletedRows.Where(d => d.Table == "dbo.ZnodeProduct").ToList();
        Assert.Equal(5, products.Count);                 // 3 + 1 rolled back + 1
        var one = products.Single(d => d.Values.Any(v => v.Name == "ProductId" && v.Value == "1"));
        Assert.Equal(_f.Login, one.User);
        Assert.Equal("Product 1", one.Values.Single(v => v.Name == "Name").Value);
        Assert.Equal("10.50", one.Values.Single(v => v.Name == "Price").Value);
        Assert.Equal("7", one.Values.Single(v => v.Name == "CreatedBy").Value);
        Assert.Null(one.Note);

        var rolledBack = products.Single(d => d.Values.Any(v => v.Name == "ProductId" && v.Value == "4"));
        Assert.Contains("Rolled back", rolledBack.Note);

        var allTypes = r.DeletedRows.Single(d => d.Table == "dbo.AllTypes" && d.Values.Any(v => v.Name == "Id" && v.Value == "1"));
        Assert.Equal("one", allTypes.Values.Single(v => v.Name == "Name").Value);
        Assert.Equal("12.50", allTypes.Values.Single(v => v.Name == "Amount").Value);
        Assert.Equal("2024-01-02 03:04:05.000", allTypes.Values.Single(v => v.Name == "At").Value);
        var nulls = r.DeletedRows.Single(d => d.Table == "dbo.AllTypes" && d.Values.Any(v => v.Name == "Id" && v.Value == "2"));
        Assert.Null(nulls.Values.Single(v => v.Name == "Name").Value);
    }

    [LocalDbFact]
    public async Task The_date_range_limits_the_audit_to_that_period()
    {
        var narrow = await Run(new AuditOptions { From = _f.TMid, To = _f.TEnd.AddSeconds(1) });
        var line = Assert.Single(narrow.Summary, s => s.Operation == "DELETE");
        Assert.Equal(_f.Login, line.User); Assert.Equal(1, line.Rows);
        Assert.Equal(1, narrow.DeletedRowCount);
        Assert.Equal("5", narrow.DeletedRows.Single().Values.Single(v => v.Name == "ProductId").Value);

        var early = await Run(new AuditOptions { From = _f.TStart.AddSeconds(-1), To = _f.TMid });
        Assert.Equal(5, early.DeletedRowCount);          // phases 1 and 3 (3 + 2); the later delete is outside
        Assert.DoesNotContain(early.DeletedRows, d => d.Values.Any(v => v.Name == "ProductId" && v.Value == "5"));

        var none = await Run(new AuditOptions { From = _f.TEnd.AddMinutes(5), To = _f.TEnd.AddMinutes(10) });
        Assert.Equal(0, none.DeletedRowCount); Assert.Empty(none.Summary);
    }

    [LocalDbFact]
    public async Task Filters_narrow_by_user_and_by_table()
    {
        var byUser = await Run(Full(o => o.UserLike = _f.Login.Substring(0, 9) + "%"));
        Assert.All(byUser.Summary, s => Assert.Equal(_f.Login, s.User));
        Assert.Equal(4, byUser.DeletedRowCount);

        var byTable = await Run(Full(o => o.TableLike = "dbo.AllTypes"));
        Assert.Equal(2, byTable.DeletedRowCount);
        Assert.All(byTable.Summary, s => Assert.Equal("dbo.AllTypes", s.Table));

        var znode = await Run(Full(o => o.TableLike = "Znode%"));        // matches the bare table name too, like a Znode prefix filter
        Assert.All(znode.Summary, s => Assert.StartsWith("dbo.Znode", s.Table));
        Assert.Equal(4, znode.DeletedRowCount);
    }

    [LocalDbFact]
    public async Task Updates_and_inserts_are_reported_when_asked_for_and_values_can_be_left_out()
    {
        var r = await Run(Full(o => { o.IncludeInserts = true; o.IncludeUpdates = true; o.DecodeValues = false; }));
        Assert.True(r.UpdatedRowCount >= 2, "two products were updated");
        Assert.True(r.InsertedRowCount >= 2, "two products were inserted");
        Assert.Contains(r.Summary, s => s.Operation == "UPDATE" && s.Table == "dbo.ZnodeProduct" && s.User == _f.WindowsUser);
        Assert.All(r.DeletedRows, d => { Assert.Empty(d.Values); Assert.Contains("not decoded", d.Note); });

        var noUpdates = await Run(Full(o => o.IncludeUpdates = false));
        Assert.Equal(0, noUpdates.UpdatedRowCount);
    }

    [LocalDbFact]
    public async Task Schema_changes_show_who_created_a_table_and_when()
    {
        var r = await Run(Full());
        Assert.True(r.Schema.Available);
        Assert.Contains(r.Schema.Rows, x => x.Source == "Transaction log" && x.Event == "CREATE TABLE" && x.User == _f.WindowsUser);
        Assert.Contains(r.Schema.Rows, x => x.Source == "Object dates" && x.ObjectName == "dbo.QaDdl" && x.Event == "Object created");
        Assert.Contains(r.Schema.Rows, x => x.Source == "Default trace" && x.ObjectName == "QaDdl" && x.User == _f.WindowsUser);
    }

    [LocalDbFact]
    public async Task Query_Store_lists_the_statements_that_ran_without_naming_a_user()
    {
        var r = await Run(Full());
        Assert.True(r.Statements.Available, r.Statements.Message);
        Assert.Contains(r.Statements.Rows, s => s.Kind == "DELETE" && s.Table is not null && s.Table.EndsWith("ZnodeProduct"));
        Assert.Contains(r.Statements.Rows, s => s.Kind == "UPDATE" && s.Table is not null && s.Table.EndsWith("ZnodeProduct"));
        Assert.All(r.Statements.Rows, s => Assert.Null(s.User));
    }

    [LocalDbFact]
    public async Task An_audit_file_names_the_user_host_and_statement()
    {
        var r = await Run(Full(o => o.AuditFilePath = Path.Combine(_f.AuditDir, "*.sqlaudit")));
        Assert.True(r.AuditFile.Available, r.AuditFile.Message);
        var del = r.AuditFile.Rows.Where(x => x.Kind == "DELETE" && x.Table == "dbo.ZnodeProduct").ToList();
        Assert.True(del.Count >= 3, "three deletes of ZnodeProduct were audited (two by the user, one rolled back)");
        Assert.Contains(del, x => x.User == _f.Login && x.Text.Contains("ProductId = 5"));
        Assert.Contains(r.AuditFile.Rows, x => x.Kind == "DELETE" && x.Table == "dbo.AllTypes" && x.User == _f.WindowsUser);
        Assert.Contains(r.AuditFile.Rows, x => x.Kind == "CREATE" && x.User == _f.WindowsUser);

        var byUser = await Run(Full(o => { o.AuditFilePath = Path.Combine(_f.AuditDir, "*.sqlaudit"); o.UserLike = _f.Login; }));
        Assert.All(byUser.AuditFile.Rows, x => Assert.Equal(_f.Login, x.User));
    }

    [LocalDbFact]
    public async Task A_bad_audit_file_location_is_reported_without_failing_the_audit()
    {
        var r = await Run(Full(o => o.AuditFilePath = Path.Combine(_f.AuditDir, "nothing-here", "*.sqlaudit")));
        Assert.True(r.LogAvailable);
        Assert.False(r.AuditFile.Available);
        Assert.False(string.IsNullOrWhiteSpace(r.AuditFile.Message));
    }

    [LocalDbFact]
    public async Task Znode_created_and_modified_by_activity_is_counted_with_names_and_big_unindexed_tables_are_skipped()
    {
        var r = await Run(Full(o => o.RowActivity = true));
        Assert.True(r.RowActivity.Available, r.RowActivity.Message);
        var modifiedBy9 = r.RowActivity.Rows.Single(x => x.Table == "dbo.ZnodeProduct" && x.Kind == "Modified" && x.ById == "9");
        Assert.Equal(3, modifiedBy9.Rows);               // product 6 (updated) + products 7 and 8 (inserted); product 5 was updated and then deleted, so it leaves nothing
        Assert.Equal("Vik Shah <vik@store.test>", modifiedBy9.ByName);
        Assert.Contains(r.RowActivity.Rows, x => x.Table == "dbo.ZnodeProduct" && x.Kind == "Created" && x.ById == "9" && x.Rows == 2);
        Assert.Contains("dbo.BigNoIndex", r.RowActivity.Message);           // 500 rows > the limit of 100 and no index on ModifiedDate
        Assert.DoesNotContain(r.RowActivity.Rows, x => x.Table == "dbo.BigNoIndex");

        var off = await Run(Full());
        Assert.False(off.RowActivity.Available);         // opt-in only
    }

    [LocalDbFact]
    public async Task The_excel_report_contains_every_section_and_keeps_formulas_as_text()
    {
        await using (var c = new SqlConnection(_f.DbCs))
        {
            await c.OpenAsync();
            await using var cmd = new SqlCommand("INSERT dbo.AllTypes VALUES (99, 1, N'=HYPERLINK(\"http://evil\",\"x\")', 1, GETDATE()); DELETE dbo.AllTypes WHERE Id = 99;", c);
            await cmd.ExecuteNonQueryAsync();
        }
        var r = await Run(new AuditOptions { From = _f.TStart.AddSeconds(-1), To = DateTime.Now.AddMinutes(1), RowActivity = true, AuditFilePath = Path.Combine(_f.AuditDir, "*.sqlaudit") });
        var bytes = ChangeAuditExporter.Build(r);
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        var names = wb.Worksheets.Select(w => w.Name).ToList();
        Assert.Contains("Summary", names); Assert.Contains("Deleted rows", names); Assert.Contains("Transactions", names);
        Assert.Contains("Schema changes", names); Assert.Contains("Row activity", names);
        Assert.Contains(names, n => n.StartsWith("Del dbo.ZnodeProduct")); Assert.Contains(names, n => n.StartsWith("Audit file"));

        var del = wb.Worksheet("Deleted rows");
        var cells = del.CellsUsed().Where(c => c.Value.IsText).Select(c => c.GetString()).ToList();
        Assert.Contains(cells, s => s.Contains("Name=Product 1"));
        var evil = del.CellsUsed().First(c => c.GetString().Contains("HYPERLINK"));
        Assert.False(evil.HasFormula);                   // customer data must never become an Excel formula
    }

    [LocalDbFact]
    public async Task Invalid_ranges_are_refused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new AuditOptions { From = _f.TEnd, To = _f.TStart }));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new AuditOptions { From = _f.TStart.AddDays(-200), To = _f.TEnd }));
    }
}

public class StatementClassifierTests
{
    [Theory]
    [InlineData("DELETE FROM dbo.Orders WHERE Id = 1", "DELETE", "dbo.Orders")]
    [InlineData("  delete top (100) from [dbo].[Order Line] where x = 1", "DELETE", "dbo.OrderLine")]
    [InlineData("(@p1 int,@p2 nvarchar(50))UPDATE [dbo].[Sku] SET Name=@p2 WHERE Id=@p1", "UPDATE", "dbo.Sku")]
    [InlineData("/* app */ INSERT INTO Znode.Price (A) VALUES (1)", "INSERT", "Znode.Price")]
    [InlineData("-- note\nTRUNCATE TABLE dbo.Staging", "TRUNCATE", "dbo.Staging")]
    [InlineData("MERGE INTO dbo.Target AS t USING s ON 1=1 WHEN MATCHED THEN DELETE;", "MERGE", "dbo.Target")]
    [InlineData("WITH c AS (SELECT 1 AS a) DELETE FROM dbo.Old", "DELETE", "dbo.Old")]
    [InlineData("DROP TABLE IF EXISTS dbo.Temp1", "DROP", "dbo.Temp1")]
    [InlineData("ALTER TABLE dbo.Orders ADD x int", "ALTER", "dbo.Orders")]
    public void Statements_are_classified_by_their_verb_and_table(string sql, string kind, string table)
    {
        Assert.Equal(kind, StatementClassifier.Kind(sql));
        Assert.Equal(table, StatementClassifier.Table(sql, kind));
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Orders WHERE Note = 'DELETE ME'")]
    [InlineData("SELECT 1 -- DELETE")]
    [InlineData("EXEC sp_who")]
    [InlineData("WITH c AS (SELECT 1 AS a) SELECT * FROM c")]
    [InlineData("")]
    public void Statements_that_only_mention_a_verb_are_not_changes(string sql) => Assert.Null(StatementClassifier.Kind(sql));

    [Theory]
    [InlineData("dbo.ZnodeOrder", "Znode%", true)]
    [InlineData("dbo.ZnodeOrder", "dbo.Znode%", true)]
    [InlineData("dbo.ZnodeOrder", "znodeorder", true)]
    [InlineData("dbo.Other", "Znode%", false)]
    [InlineData("dbo.ZnodeOrder", "%Order", true)]
    [InlineData("dbo.A_B", "dbo.A_B", true)]
    public void Like_matching_follows_sql_wildcards(string value, string pattern, bool expected) => Assert.Equal(expected, StatementClassifier.LikeMatch(value, pattern));

    [Fact]
    public void The_consolidated_summary_groups_by_user_table_and_operation_and_ignores_nothing_it_is_given()
    {
        var t1 = new AuditTransaction { Id = "1", User = "bob", Begin = new DateTime(2026, 1, 1, 10, 0, 0), Status = "Committed", Ops = { new AuditOp { Table = "dbo.A", Operation = "DELETE", Rows = 3 } } };
        var t2 = new AuditTransaction { Id = "2", User = "bob", Begin = new DateTime(2026, 1, 1, 11, 0, 0), Status = "Committed", Ops = { new AuditOp { Table = "dbo.A", Operation = "DELETE", Rows = 4 }, new AuditOp { Table = "dbo.B", Operation = "UPDATE", Rows = 9 } } };
        var t3 = new AuditTransaction { Id = "3", User = "amy", Begin = new DateTime(2026, 1, 1, 9, 0, 0), Status = "Committed", Ops = { new AuditOp { Table = "dbo.A", Operation = "DELETE", Rows = 10 } } };
        var s = ChangeAuditService.Summarise(new[] { t1, t2, t3 });
        Assert.Equal(3, s.Count);
        Assert.Equal(("amy", "dbo.A", "DELETE", 10L), (s[0].User, s[0].Table, s[0].Operation, s[0].Rows));          // deletes first, biggest first
        var bob = s.Single(x => x.User == "bob" && x.Operation == "DELETE");
        Assert.Equal(7, bob.Rows); Assert.Equal(2, bob.Transactions); Assert.Equal(t1.Begin, bob.First); Assert.Equal(t2.Begin, bob.Last);
        Assert.Equal("UPDATE", s[2].Operation);
    }

    [Fact]
    public void Options_are_validated()
    {
        var now = DateTime.Now;
        Assert.Throws<ArgumentException>(() => ChangeAuditService.Validate(new AuditOptions { From = now, To = now }));
        Assert.Throws<ArgumentException>(() => ChangeAuditService.Validate(new AuditOptions { From = now.AddDays(-100), To = now }));
        Assert.Throws<ArgumentException>(() => ChangeAuditService.Validate(new AuditOptions { From = now.AddDays(-1), To = now, TableLike = new string('x', 301) }));
        ChangeAuditService.Validate(new AuditOptions { From = now.AddDays(-92), To = now });
    }
}
