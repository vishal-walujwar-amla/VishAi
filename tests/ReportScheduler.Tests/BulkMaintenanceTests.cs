using System.Text.Json;
using Microsoft.Data.SqlClient;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Actions;
using ReportScheduler.Services.Monitoring.Audit;
using ReportScheduler.Services.Monitoring.Maintenance;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Bulk DBA actions, the create-index action, the maintenance scan rules and the e-mailed investigation report.</summary>
public sealed class BulkMaintenanceTests
{
    [Fact]
    public void Bulk_catalog_offers_backup_index_and_statistics_work_but_never_disruptive_or_login_actions()
    {
        var keys = BulkActions.Catalog.Select(a => a.Key).ToHashSet();
        Assert.Contains("backup", keys);
        Assert.Contains("index_maintenance", keys);
        Assert.Contains("update_stats_all", keys);
        Assert.Contains("checkdb", keys);
        Assert.All(BulkActions.Catalog, a => Assert.False(a.Destructive));
        Assert.DoesNotContain(BulkActions.Catalog, a => a.Category == DbaActions.UsersCategory);
        Assert.DoesNotContain(BulkActions.Catalog, a => a.Params.Any(p => p.Type is ParamType.Secret or ParamType.Sql));
    }

    [Fact]
    public void Placeholders_are_filled_with_file_safe_text_and_the_database_is_always_the_target()
    {
        var now = new DateTime(2026, 12, 28, 9, 5, 7, DateTimeKind.Utc);
        var v = BulkActions.Expand(new Dictionary<string, string?> { ["target"] = @"D:\Bk\{server}_{database}_FULL_{time}.bak", ["database"] = "evil", ["type"] = "Full" },
            @"SQL01\PROD", "Shop'; DROP--", now);
        Assert.Equal(@"D:\Bk\SQL01_PROD_Shop___DROP--_FULL_20261228_090507.bak", v["target"]);
        Assert.Equal("Shop'; DROP--", v["database"]);   // the real name; the action quotes it
        Assert.Equal("Full", v["type"]);
    }

    [Fact]
    public void A_bulk_run_needs_the_number_of_databases_typed_and_refuses_duplicates_and_disruptive_actions()
    {
        var two = new[] { new BulkTarget(1, "A"), new BulkTarget(2, "B") };
        Assert.Null(BulkActions.Validate(new("backup", null, two), run: false));
        Assert.Contains("number of databases (2)", BulkActions.Validate(new("backup", null, two, true, "3"), run: true));
        Assert.Null(BulkActions.Validate(new("backup", null, two, true, "2"), run: true));
        Assert.Contains("twice", BulkActions.Validate(new("backup", null, new[] { new BulkTarget(1, "A"), new BulkTarget(1, "a") }), run: false));
        Assert.Contains("one database at a time", BulkActions.Validate(new(DbaActions.Catalog.First(a => a.Destructive && a.NeedsDatabase).Key, null, two), run: false));
        Assert.Contains("At most", BulkActions.Validate(new("backup", null, Enumerable.Range(1, 201).Select(i => new BulkTarget(i, "D")).ToArray()), run: false));
    }

    private static ActionPlan Plan(string key, Dictionary<string, string?> values) =>
        DbaActions.Find(key)!.Plan(new ActionInput { Platform = SqlPlatform.OnPrem, ContextDatabase = values.GetValueOrDefault("database"), Values = values });

    [Fact]
    public void Create_index_quotes_every_name_and_accepts_the_missing_index_column_lists()
    {
        var p = Plan("index_create", new() { ["database"] = "Shop", ["schema"] = "dbo", ["table"] = "Orders", ["columns"] = "[CustomerId], [Status]", ["include"] = "[Total]" });
        Assert.StartsWith("CREATE NONCLUSTERED INDEX [IX_Orders_CustomerId_", p.Sql);
        Assert.EndsWith("ON [dbo].[Orders] ([CustomerId], [Status]) INCLUDE ([Total]);", p.Sql);

        var evil = Plan("index_create", new() { ["database"] = "Shop", ["schema"] = "dbo", ["table"] = "Orders", ["columns"] = "a]) ; DROP TABLE x --", ["name"] = "IX_]x" });
        Assert.Contains("[a]]) ; DROP TABLE x --]", evil.Sql);
        Assert.Contains("[IX_]]x]", evil.Sql);
        Assert.StartsWith("CREATE NONCLUSTERED INDEX [IX_]]x] ON [dbo].[Orders] ([a]]) ; DROP TABLE x --]);", evil.Sql);

        Assert.Throws<ActionValidationException>(() => Plan("index_create", new() { ["database"] = "Shop", ["schema"] = "dbo", ["table"] = "T", ["columns"] = "A", ["include"] = "a" }));
        Assert.Throws<ActionValidationException>(() => Plan("index_create", new() { ["database"] = "Shop", ["schema"] = "dbo", ["table"] = "T", ["columns"] = "A, A" }));
    }

    [Fact]
    public void Scan_rules_match_the_index_maintenance_thresholds()
    {
        Assert.Equal("REBUILD", MaintenanceScanner.ActionFor(30));
        Assert.Equal("REORGANIZE", MaintenanceScanner.ActionFor(29.9));
        Assert.Equal("[A], [B], [C]", MaintenanceScanner.KeysOf("[A], [B]", "[C]"));
        Assert.Equal("[C]", MaintenanceScanner.KeysOf(null, "[C]"));
        Assert.Equal(new List<int> { 3, 7 }, MaintenanceScanApi.ParseScope("3, x, 7,3,-1"));
    }

    [Fact]
    public void Recipients_are_checked_one_by_one()
    {
        Assert.Equal(new List<string> { "a@x.com", "b@y.org" }, InvestigationRuns.Recipients("a@x.com; b@y.org, A@x.com"));
        Assert.Empty(InvestigationRuns.Recipients(null));
        Assert.Throws<ArgumentException>(() => InvestigationRuns.Recipients("not-an-address"));
        Assert.Throws<ArgumentException>(() => InvestigationRuns.Recipients("Bad <a@x.com>"));
        Assert.Throws<ArgumentException>(() => InvestigationRuns.Recipients(string.Join(";", Enumerable.Range(1, 11).Select(i => $"u{i}@x.com"))));
    }

    [Fact]
    public void An_investigation_needs_databases_a_range_and_valid_addresses()
    {
        var from = new DateTime(2026, 12, 27); var to = from.AddDays(1);
        Assert.Contains("at least one", InvestigationRuns.Validate(new(null, from, to, null, true, null)));
        Assert.Null(InvestigationRuns.Validate(new(new[] { new BulkTarget(1, "Shop") }, from, to, null, true, "dba@x.com")));
        Assert.NotNull(InvestigationRuns.Validate(new(new[] { new BulkTarget(1, "Shop") }, to, from, null, true, null)));
        Assert.NotNull(InvestigationRuns.Validate(new(new[] { new BulkTarget(1, "Shop") }, from, to, null, true, "nope")));
        Assert.Contains("At most", InvestigationRuns.Validate(new(Enumerable.Range(1, 51).Select(i => new BulkTarget(i, "D")).ToArray(), from, to, null, true, null)));
    }

    [Fact]
    public void The_emailed_report_escapes_everything_and_never_carries_statement_text()
    {
        var finding = new SecFinding { Title = "Injection <script>", Severity = "Critical", Count = 1, Columns = new[] { "Statement" },
            Rows = new() { new SecRow { Cells = new[] { "SELECT 1 <b>" }, Severity = "Critical", Script = "SELECT * FROM Users WHERE name = 'x' OR 1=1 --SECRET-PAYLOAD" } } };
        var parts = new List<InvestigationPart>
        {
            new() { TargetId = 1, Server = "S1", Database = "Shop", Report = new SecReport { Verdict = "Critical", Headline = "bad <i>", Findings = new() { finding }, Counts = new() { ["Critical"] = 1 } } },
            new() { TargetId = 2, Server = "S2", Database = "Crm", Error = "Login failed <x>" },
        };
        var run = new InvestigationRun { Id = 5, CreatedBy = "dba", FromTime = new DateTime(2026, 12, 27), ToTime = new DateTime(2026, 12, 28) };
        foreach (var full in new[] { false, true })
        {
            var html = InvestigationRuns.Html(run, parts, "https://vishai.example", full);
            Assert.DoesNotContain("SECRET-PAYLOAD", html);
            Assert.DoesNotContain("<script>", html);
            Assert.Contains("Injection &lt;script&gt;", html);
            Assert.Contains("Not investigated: Login failed &lt;x&gt;", html);
            Assert.Contains("/Monitor/Investigate?run=5", html);
        }
        Assert.Equal("Critical", InvestigationRuns.Worst(parts));
        Assert.Contains("not investigated", InvestigationRuns.SummaryLine(parts[1]));
    }
}

/// <summary>The scan's queries run on a real database with a fragmented index, stale statistics and a missing-index suggestion.</summary>
[Collection("LocalDb")]
public sealed class MaintenanceScanLocalDbTests
{
    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 }; await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<List<object?[]>> Rows(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<object?[]>();
        while (await r.ReadAsync()) { var a = new object?[r.FieldCount]; r.GetValues(a!); list.Add(a); }
        return list;
    }

    [LocalDbFact]
    public async Task Scan_queries_find_fragmentation_stale_statistics_and_missing_indexes()
    {
        var db = "VishAiMaint_" + Guid.NewGuid().ToString("N")[..8];
        var cs = new SqlConnectionStringBuilder(LocalDbAudit.Master) { InitialCatalog = db }.ConnectionString;
        try
        {
            await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}]; ALTER DATABASE [{db}] SET AUTO_UPDATE_STATISTICS OFF;");   // else the test's own SELECT refreshes the statistics it wants to find stale
            // A random clustered key splits pages on every insert: a fragmented index of well over 1,000 pages.
            await Exec(cs, """
                CREATE TABLE dbo.Orders (Id uniqueidentifier NOT NULL CONSTRAINT PK_Orders PRIMARY KEY DEFAULT NEWID(), CustomerId int NOT NULL, Note char(400) NOT NULL);
                SET NOCOUNT ON;
                DECLARE @i int = 0;
                WHILE @i < 40000 BEGIN INSERT dbo.Orders (CustomerId, Note) VALUES (@i % 500, 'x'); SET @i += 1; END;
                CREATE STATISTICS st_cust ON dbo.Orders (CustomerId);
                UPDATE dbo.Orders SET CustomerId = CustomerId + 1 WHERE CustomerId < 300;   -- 60% of the rows change after the statistics
                """);
            await Exec(cs, "DECLARE @n int; SELECT @n = COUNT(*) FROM dbo.Orders WHERE CustomerId = 42; SELECT @n = COUNT(*) FROM dbo.Orders WHERE CustomerId = 43;");

            var frag = await Rows(cs, MaintenanceScanner.FragSql);
            var f = Assert.Single(frag);
            Assert.Equal("Orders", f[1]); Assert.Equal("PK_Orders", f[2]);
            Assert.True(Convert.ToDouble(f[3]) >= 30, "a random GUID key is badly fragmented");
            Assert.True(Convert.ToInt64(f[4]) >= 1000);

            var stats = await Rows(cs, MaintenanceScanner.StatsSql);
            Assert.Contains(stats, s => (s[2] as string) == "st_cust");

            var missing = await Rows(cs, MaintenanceScanner.MissingSql);
            Assert.Contains(missing, m => (m[1] as string) == "Orders" && ((m[2] as string) + (m[3] as string)).Contains("[CustomerId]"));

            // The databases and backups queries run too (LocalDB has msdb).
            Assert.Contains(await Rows(LocalDbAudit.Master, MaintenanceScanner.DatabasesSql), r => (r[0] as string) == db);
            Assert.Contains(await Rows(LocalDbAudit.Master, MaintenanceScanner.BackupsSql), r => (r[0] as string) == db && r[2] is DBNull);
        }
        finally
        {
            try { await Exec(LocalDbAudit.Master, $"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END"); } catch (SqlException) { }
        }
    }
}
