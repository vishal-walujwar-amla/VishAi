using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Pages;
using ReportScheduler.Services;
using ReportScheduler.Services.Insights;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Tests;

// ======================================================================= pure unit tests

public class QueryAssistantGuardTests
{
    [Theory]
    [InlineData("SELECT TOP (10) * FROM [dbo].[Orders]")]
    [InlineData("select count(*) from dbo.Orders;")]
    [InlineData("WITH x AS (SELECT 1 AS n) SELECT n FROM x")]
    [InlineData("SELECT [Update Date], 'DROP TABLE x' AS note FROM dbo.T -- delete everything")]
    public void Read_only_selects_are_accepted(string sql) => Assert.True(QueryAssistant.CheckReadOnly(sql).Ok);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("DELETE FROM dbo.Orders")]
    [InlineData("UPDATE dbo.Orders SET Total = 0")]
    [InlineData("SELECT * INTO dbo.Copy FROM dbo.Orders")]
    [InlineData("EXEC sp_who")]
    [InlineData("SELECT 1; DROP TABLE dbo.Orders")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT 1\nGO\nSELECT 2")]
    [InlineData("DECLARE @x int = 1; SELECT @x")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI','x','select 1')")]
    [InlineData("SELECT 1; EXEC xp_cmdshell 'dir'")]
    [InlineData("TRUNCATE TABLE dbo.Orders")]
    public void Anything_that_could_change_data_or_run_more_than_one_statement_is_refused(string sql)
    {
        var (ok, reason) = QueryAssistant.CheckReadOnly(sql);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void Parse_reads_json_wrapped_in_text_and_fences_and_never_trusts_the_models_safety_fields()
    {
        var r = QueryAssistant.Parse("Here you go:\n```json\n{\"sql\":\"```sql\\nSELECT 1\\n```\",\"explanation\":\"x\",\"confidence\":\"HIGH?\",\"safe\":true,\"valid\":true,\"columns\":[\"evil\"]}\n```");
        Assert.Equal("SELECT 1", r.Sql);
        Assert.Equal("medium", r.Confidence);          // unknown value normalised
        Assert.False(r.Safe); Assert.Null(r.Valid); Assert.Empty(r.Columns);   // decided by the app only
    }

    [Theory]
    [InlineData("no json here")]
    [InlineData("{ not valid json }")]
    public void Parse_rejects_replies_without_usable_json(string text) => Assert.Throws<JsonException>(() => QueryAssistant.Parse(text));

    [Fact]
    public void Classify_marks_a_destructive_reply_as_unsafe_even_if_it_is_confident()
    {
        var r = QueryAssistant.Parse("{\"sql\":\"DELETE FROM dbo.Orders WHERE 1=1\",\"explanation\":\"cleanup\",\"confidence\":\"high\"}");
        QueryAssistant.Classify(r);
        Assert.False(r.Safe);
        Assert.Contains("DELETE", r.SafetyNote);
    }

    [Fact]
    public void The_prompt_carries_the_schema_and_the_task_for_each_mode()
    {
        Assert.Contains("REQUEST\nlast month", QueryAssistant.BuildUserMessage("generate", "last month", null, null, "SCHEMA-X"));
        var fix = QueryAssistant.BuildUserMessage("fix", null, "SELECT bad", "Invalid column name 'bad'", "SCHEMA-X");
        Assert.Contains("Invalid column name", fix); Assert.Contains("SELECT bad", fix); Assert.Contains("SCHEMA-X", fix);
        Assert.Contains("CHANGE REQUESTED", QueryAssistant.BuildUserMessage("refine", "only 2024", "SELECT 1", null, "S"));
        Assert.Contains("EXPLAIN", QueryAssistant.BuildUserMessage("explain", null, "SELECT 1", null, "S"));
    }
}

public class SchemaCatalogTests
{
    [Fact]
    public void Identifiers_are_bracket_quoted_with_closing_brackets_doubled()
    {
        Assert.Equal("[Orders]", SqlIdent.Quote("Orders"));
        Assert.Equal("[We]]ird]", SqlIdent.Quote("We]ird"));
        Assert.Equal("[a b]", SqlIdent.Quote("a b"));
    }

    [Theory]
    [InlineData("nvarchar", 100, 0, 0, "nvarchar(50)")]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("varchar", 20, 0, 0, "varchar(20)")]
    [InlineData("decimal", 9, 18, 4, "decimal(18,4)")]
    [InlineData("int", 4, 10, 0, "int")]
    public void Types_are_formatted_like_sql_server_shows_them(string name, int len, int prec, int scale, string expected) =>
        Assert.Equal(expected, SchemaCatalog.FormatType(name, len, prec, scale));

    [Fact]
    public void The_prompt_text_lists_tables_columns_keys_and_respects_the_size_limit()
    {
        var s = new SchemaSnapshot();
        s.Tables.Add(new TableInfo("dbo", "Orders", 1200, new() { new ColumnInfo("OrderId", "int", false, true, true), new ColumnInfo("Note", "nvarchar(50)", true, false, false) }));
        s.Tables.Add(new TableInfo("dbo", "Customers", 50, new() { new ColumnInfo("CustomerId", "int", false, true, false) }));
        s.ForeignKeys.Add(new ForeignKeyInfo("FK", "dbo", "Orders", new() { "CustomerId" }, "dbo", "Customers", new() { "CustomerId" }));
        var text = SchemaCatalog.ToPromptText(s, 10_000);
        Assert.Contains("dbo.Orders(OrderId int PK, Note nvarchar(50) NULL) ~1200", text);
        Assert.Contains("dbo.Orders(CustomerId) -> dbo.Customers(CustomerId)", text);
        var cut = SchemaCatalog.ToPromptText(s, 120);
        Assert.Contains("omitted", cut);
    }
}

public class DataQualityUnitTests
{
    private static TableInfo T(string name, long rows, params ColumnInfo[] cols) => new("dbo", name, rows, cols.ToList());
    private static ColumnInfo C(string n, string type = "int", bool pk = false, bool nullable = true) => new(n, type, nullable, pk, false);

    [Fact]
    public void Implied_relationships_are_found_by_matching_key_names_and_types_but_skip_generic_names_and_declared_keys()
    {
        var snap = new SchemaSnapshot();
        snap.Tables.Add(T("ZnodeUser", 100, C("ZnodeUserId", "int", true, false), C("Id2")));
        snap.Tables.Add(T("ZnodeOrder", 500, C("ZnodeOrderId", "int", true, false), C("ZnodeUserId"), C("Status")));
        snap.Tables.Add(T("ZnodeNote", 500, C("NoteId", "int", true, false), C("ZnodeUserId", "nvarchar(20)")));   // type differs: not implied
        snap.Tables.Add(T("Lookup", 5, C("Id", "int", true, false)));
        snap.Tables.Add(T("Thing", 5, C("ThingId", "int", true, false), C("Id")));                                   // "Id" is generic

        var rels = DataQualityService.FindRelations(snap, new HashSet<string>());
        var r = Assert.Single(rels);
        Assert.True(r.Implied);
        Assert.Equal("ZnodeOrder", r.Child.Name); Assert.Equal("ZnodeUser", r.Parent.Name);

        // once a real key exists for that column it is no longer "implied"
        snap.ForeignKeys.Add(new ForeignKeyInfo("FK_o_u", "dbo", "ZnodeOrder", new() { "ZnodeUserId" }, "dbo", "ZnodeUser", new() { "ZnodeUserId" }));
        Assert.Empty(DataQualityService.FindRelations(snap, new HashSet<string>()));
    }

    [Fact]
    public void Trusted_keys_are_not_scanned_but_untrusted_ones_are()
    {
        var snap = new SchemaSnapshot();
        snap.Tables.Add(T("Parent", 10, C("Pid", "int", true, false)));
        snap.Tables.Add(T("Child", 10, C("Cid", "int", true, false), C("ParentRef")));
        snap.ForeignKeys.Add(new ForeignKeyInfo("FK_c_p", "dbo", "Child", new() { "ParentRef" }, "dbo", "Parent", new() { "Pid" }));
        Assert.Empty(DataQualityService.FindRelations(snap, new HashSet<string>()));
        var rel = Assert.Single(DataQualityService.FindRelations(snap, new HashSet<string> { "dbo.Child|FK_c_p" }));
        Assert.False(rel.Implied);
    }

    [Fact]
    public void Profile_sql_quotes_identifiers_skips_unsupported_types_and_probes_by_column_kind()
    {
        var t = T("We]ird", 1000, C("Id", "int", true, false), C("Name", "nvarchar(50)"), C("CreatedDate", "datetime2"), C("UnitPrice", "decimal(10,2)"), C("Body", "ntext"), C("Doc", "xml"), C("Qty", "int"));
        var (sql, probes, count) = DataQualityService.BuildProfileSql(t, 5000);
        Assert.Contains("[dbo].[We]]ird]", sql);
        Assert.Contains("TOP (5000)", sql);
        Assert.DoesNotContain("[Body]", sql); Assert.DoesNotContain("[Doc]", sql);
        Assert.Equal(5, count);   // Id, Name, CreatedDate, UnitPrice, Qty
        Assert.Contains(probes, p => p.Kind == "blank" && p.Column.Name == "Name");
        Assert.Contains(probes, p => p.Kind == "future" && p.Column.Name == "CreatedDate");
        Assert.Contains(probes, p => p.Kind == "ancient" && p.Column.Name == "CreatedDate");
        Assert.Contains(probes, p => p.Kind == "negative" && p.Column.Name == "UnitPrice");
        Assert.DoesNotContain(probes, p => p.Kind == "negative" && p.Column.Name == "Qty" && false);   // Qty is amount-like: probed
        Assert.Contains(probes, p => p.Kind == "negative" && p.Column.Name == "Qty");
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM dbo.T WHERE x IS NULL", true)]
    [InlineData("SELECT * FROM dbo.T WHERE x IS NULL", true)]
    [InlineData("DELETE FROM dbo.T", false)]
    [InlineData("SELECT 1; SELECT 2", false)]
    [InlineData("EXEC dbo.Check", false)]
    [InlineData("", false)]
    public void Custom_rules_must_be_one_read_only_select(string sql, bool ok) => Assert.Equal(ok, DataQualityService.ValidateRuleSql(sql).Ok);

    [Fact]
    public void Violation_count_is_the_single_number_or_else_the_row_count()
    {
        Assert.Equal(7, DataQualityService.CountViolations(new ResultSetDto { Columns = { "n" }, Rows = { new object?[] { 7L } } }));
        Assert.Equal(0, DataQualityService.CountViolations(new ResultSetDto { Columns = { "n" }, Rows = { new object?[] { 0 } } }));
        Assert.Equal(3, DataQualityService.CountViolations(new ResultSetDto { Columns = { "a" }, Rows = { new object?[] { "x" }, new object?[] { "y" }, new object?[] { "z" } } }));
        Assert.Equal(2, DataQualityService.CountViolations(new ResultSetDto { Columns = { "a", "b" }, Rows = { new object?[] { 1, 2 }, new object?[] { 3, 4 } } }));
        Assert.Equal(0, DataQualityService.CountViolations(null));
    }

    [Fact]
    public void Scoring_is_bounded_ordered_and_capped_per_category()
    {
        var clean = new QualityReport(); DataQualityService.Finish(clean);
        Assert.Equal(100, clean.Score); Assert.Equal("A", clean.Grade);

        var r = new QualityReport { TablesTotal = 3 };
        for (var i = 0; i < 50; i++) r.Findings.Add(new QualityFinding { Category = "integrity", Severity = "crit", Title = "x" });
        r.Findings.Add(new QualityFinding { Category = "validity", Severity = "info", Title = "y", Count = 5 });
        r.Findings.Add(new QualityFinding { Category = "validity", Severity = "warn", Title = "z", Count = 1 });
        DataQualityService.Finish(r);
        Assert.InRange(r.Score, 0, 100);
        Assert.True(r.Score >= 100 - 40 - 3.5 - 1, "a category is capped at 40 points");
        Assert.Equal("crit", r.Findings[0].Severity);
        Assert.Equal("warn", r.Findings[50].Severity);     // crit first, then warn, then info
        Assert.Equal(0, r.CategoryScores["integrity"]);
        Assert.Contains("Score", r.Summary);
    }
}

public class PerformanceAdvisorUnitTests
{
    [Theory]
    [InlineData("[sales].[dbo].[Orders]", "[dbo].[Orders]")]
    [InlineData("[dbo].[Orders]", "[dbo].[Orders]")]
    [InlineData("plain", "plain")]
    public void Missing_index_table_names_lose_the_database_part(string input, string expected) => Assert.Equal(expected, PerformanceAdvisor.TwoPart(input));

    [Theory]
    [InlineData("SELECT vs.volume_mount_point FROM sys.master_files mf CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs", true)]
    [InlineData("SELECT COUNT(*) FROM msdb.dbo.backupset", true)]
    [InlineData("select * from SYS.DM_EXEC_REQUESTS", true)]
    [InlineData("SELECT i.name FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id", true)]
    [InlineData("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES", true)]
    [InlineData("SELECT o.OrderId FROM dbo.Orders o WHERE o.Total > 10", false)]
    [InlineData("SELECT * FROM dbo.SystemSettings", false)]
    [InlineData("", false)]
    public void Engine_catalog_queries_are_not_reported_as_heavy_application_queries(string text, bool isSystem) => Assert.Equal(isSystem, PerformanceAdvisor.IsSystemQuery(text));

    [Fact]
    public void Advisor_scoring_ranks_criticals_first_and_stays_within_bounds()
    {
        var r = new AdvisorReport();
        r.Findings.Add(new AdvisorFinding { Category = "index", Severity = "info", Title = "a" });
        r.Findings.Add(new AdvisorFinding { Category = "io", Severity = "crit", Title = "b" });
        for (var i = 0; i < 30; i++) r.Findings.Add(new AdvisorFinding { Category = "maintenance", Severity = "warn", Title = "c" + i });
        PerformanceAdvisor.Finish(r);
        Assert.Equal("io", r.Findings[0].Category);
        Assert.InRange(r.Score, 0, 100);
        Assert.Equal(0, r.CategoryScores["maintenance"]);
        Assert.Equal(100, r.CategoryScores["blocking"]);
        Assert.Contains("1 critical", r.Summary);
    }
}

public class NavigationTests
{
    private static string RepoPages()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "ReportScheduler", "Pages"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "ReportScheduler", "Pages");
    }

    [Fact]
    public void Every_internal_tile_points_at_a_real_page_and_urls_are_unique()
    {
        var pages = RepoPages();
        Assert.Equal(NavCatalog.All.Length, NavCatalog.All.Select(t => t.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var t in NavCatalog.All.Where(t => !t.External))
        {
            var rel = t.Url.Trim('/');
            var file = Path.Combine(pages, rel + ".cshtml");
            var index = Path.Combine(pages, rel, "Index.cshtml");
            Assert.True(File.Exists(file) || File.Exists(index), $"Tile '{t.Title}' points at {t.Url}, but no Razor page exists for it.");
        }
    }

    [Fact]
    public void Every_group_is_ordered_and_the_three_new_tools_are_tiles()
    {
        Assert.All(NavCatalog.All, t => Assert.Contains(t.Group, NavCatalog.GroupOrder));
        Assert.All(NavCatalog.GroupOrder, g => Assert.True(NavCatalog.GroupBlurb.ContainsKey(g)));
        var intel = NavCatalog.In(NavCatalog.Intelligence).Select(t => t.Url).ToList();
        Assert.Contains("/Insights/Assistant", intel); Assert.Contains("/Insights/Quality", intel); Assert.Contains("/Insights/Advisor", intel);
    }

    [Fact]
    public void The_root_page_shows_nothing_and_only_redirects_to_sign_in_or_the_dashboard()
    {
        var html = File.ReadAllText(Path.Combine(RepoPages(), "Index.cshtml"));
        var code = File.ReadAllText(Path.Combine(RepoPages(), "Index.cshtml.cs"));
        Assert.DoesNotContain("NavCatalog", html);                                   // no tool list before sign-in
        Assert.Contains("RedirectToPage(\"/Dashboard\")", code); Assert.Contains("RedirectToPage(\"/Login\")", code);
    }

    [Fact]
    public void Navigation_menus_use_the_tile_partial()
    {
        var layout = File.ReadAllText(Path.Combine(RepoPages(), "Shared", "_Layout.cshtml"));
        Assert.Contains("NavCatalog.SidebarFor(User)", layout);                      // the left menu is built from the catalog
        Assert.Contains("NavCatalog.Locate(path)", layout);                          // and so are the breadcrumbs
        Assert.Contains("_ToolTiles", File.ReadAllText(Path.Combine(RepoPages(), "Dashboard.cshtml")));
        Assert.Contains("_ToolTiles", File.ReadAllText(Path.Combine(RepoPages(), "Monitor", "Index.cshtml")));
    }
}

// ======================================================================= real SQL Server (LocalDB)

public sealed class InsightsDbFixture : IAsyncLifetime
{
    public string Db { get; } = "VishAiInsights_" + Guid.NewGuid().ToString("N")[..10];
    public string Cs => LocalDbAudit.Master + ";Initial Catalog=" + Db;

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 }; await cmd.ExecuteNonQueryAsync();
    }

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{Db}];");
        await Exec(Cs, """
            CREATE TABLE dbo.Customers (CustomerId int IDENTITY PRIMARY KEY, Email nvarchar(100) NULL, FullName nvarchar(100) NULL, CreatedDate datetime2 NULL, Unused nvarchar(20) NULL);
            CREATE TABLE dbo.Orders (OrderId int IDENTITY PRIMARY KEY, CustomerId int NULL, Total decimal(10,2) NULL, CreatedDate datetime2 NULL);
            CREATE TABLE dbo.OrderLines (LineId int IDENTITY PRIMARY KEY, OrderId int NULL, Quantity int NULL);
            CREATE TABLE dbo.AuditTrail (Message nvarchar(50) NULL);
            CREATE TABLE dbo.EmptyTable (Id int PRIMARY KEY);

            ;WITH n AS (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.Customers (Email, FullName, CreatedDate)
            SELECT CASE WHEN i <= 12 THEN N'same@example.com' ELSE CONCAT(N'user', i, N'@example.com') END,
                   CASE WHEN i % 10 = 0 THEN N'' WHEN i % 25 = 0 THEN N'  padded  ' ELSE CONCAT(N'Customer ', i) END,
                   DATEADD(DAY, -i, SYSDATETIME()) FROM n;

            ;WITH n AS (SELECT TOP (10500) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.Orders (CustomerId, Total, CreatedDate)
            SELECT CASE WHEN i % 350 = 0 THEN 99999 ELSE (i % 300) + 1 END,
                   CASE WHEN i % 1500 = 7 THEN -5.00 ELSE i % 100 END,
                   CASE WHEN i % 2500 = 3 THEN DATEADD(YEAR, 5, SYSDATETIME()) WHEN i % 3500 = 5 THEN '0001-01-01' ELSE DATEADD(MINUTE, -i, SYSDATETIME()) END FROM n;

            ;WITH n AS (SELECT TOP (800) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.OrderLines (OrderId, Quantity) SELECT CASE WHEN i % 40 = 0 THEN 888888 ELSE (i % 500) + 1 END, i % 7 FROM n;

            ;WITH n AS (SELECT TOP (12000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.AuditTrail (Message) SELECT CONCAT(N'event ', i) FROM n;

            ALTER TABLE dbo.Orders WITH NOCHECK ADD CONSTRAINT FK_Orders_Customers FOREIGN KEY (CustomerId) REFERENCES dbo.Customers (CustomerId);
            CREATE INDEX IX_Orders_Created_A ON dbo.Orders (CreatedDate);
            CREATE INDEX IX_Orders_Created_B ON dbo.Orders (CreatedDate);
            """);
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{Db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; USE master; DROP DATABASE [{Db}];"); } catch { /* best effort */ }
    }
}

internal sealed class InsightsFakeClaude : IClaudeClient
{
    public Func<string, string> Reply { get; set; } = _ => "{}";
    public List<string> Users { get; } = new();
    public Task<string> CompleteAsync(string apiKey, string model, string system, string user, int maxTokens, CancellationToken ct)
    {
        Users.Add(user);
        return Task.FromResult(Reply(user));
    }
}

[Collection("LocalDb")]   // one at a time: they share one SQL Server and starve each other when parallel
public class InsightsLocalDbTests : IClassFixture<InsightsDbFixture>, IDisposable
{
    private readonly InsightsDbFixture _f;
    private readonly ServiceProvider _sp;
    private readonly MonitorTargets _targets;
    private readonly MonitorTarget _target;
    private readonly MonitorOptions _optValue = new();
    private readonly IOptions<MonitorOptions> _opt;
    private readonly ConnectionProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly IConfiguration _cfg;

    public InsightsLocalDbTests(InsightsDbFixture f)
    {
        _f = f;
        var store = Guid.NewGuid().ToString();   // one in-memory database per test class instance (the lambda runs for every context)
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(store)).BuildServiceProvider();
        _opt = Options.Create(_optValue);
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;", ["Ai:ApiKey"] = "test-key" }).Build();
        _targets = new MonitorTargets(_sp.GetRequiredService<IServiceScopeFactory>(), _protector, _cfg, _opt);
        _target = new MonitorTarget(1, "LocalDB", "Test", new SqlConnectionStringBuilder(f.Cs), false, false);
    }

    private AppDbContext NewDb() => _sp.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();

    /// <summary>Registers a database the way the Databases page does, so MonitorTargets can resolve it by id.</summary>
    private void Register(int id, string name, string connectionString)
    {
        var db = NewDb();
        if (db.TargetDatabases.Any(t => t.Id == id)) return;
        db.TargetDatabases.Add(new TargetDatabase { Id = id, Name = name, ConnectionStringProtected = _protector.Protect(connectionString) });
        db.SaveChanges();
    }

    public void Dispose() => _sp.Dispose();

    private (DataQualityService Svc, AppDbContext Db) Quality()
    {
        var db = NewDb();
        return (new DataQualityService(db, _targets, new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), _opt, NullLogger<DataQualityService>.Instance), db);
    }

    // ---------------------------------------------------------------- data quality

    [LocalDbFact]
    public async Task The_scan_finds_every_planted_problem_and_scores_the_database_down()
    {
        var (svc, _) = Quality();
        var rep = await svc.ScanAsync(_target, _f.Db, Array.Empty<DataQualityRule>(), default);

        // orphan rows behind an untrusted declared foreign key: critical
        var fk = Assert.Single(rep.Findings, f => f.Category == "integrity" && f.Table == "dbo.Orders" && f.Column == "CustomerId");
        Assert.Equal("crit", fk.Severity); Assert.Equal(30, fk.Count);       // 10500 / 350 = 30 orders point at customer 99999
        Assert.StartsWith("SELECT TOP (100)", fk.Sql);

        // implied relationship (no key declared): OrderLines.OrderId -> Orders.OrderId
        var implied = Assert.Single(rep.Findings, f => f.Table == "dbo.OrderLines" && f.Column == "OrderId");
        Assert.Equal(20, implied.Count);                                       // 800 / 40
        Assert.Equal("warn", implied.Severity);

        Assert.Contains(rep.Findings, f => f.Category == "integrity" && f.Title.Contains("not trusted"));       // the NOCHECK key itself
        Assert.Contains(rep.Findings, f => f.Category == "structure" && f.Title.Contains("no primary key") && f.Detail.Contains("dbo.AuditTrail"));
        Assert.Contains(rep.Findings, f => f.Category == "structure" && f.Title.Contains("empty") && f.Detail.Contains("dbo.EmptyTable"));
        Assert.Contains(rep.Findings, f => f.Column == "FullName" && f.Title.Contains("empty strings"));
        Assert.Contains(rep.Findings, f => f.Column == "FullName" && f.Title.Contains("leading/trailing"));
        Assert.Contains(rep.Findings, f => f.Table == "dbo.Orders" && f.Column == "CreatedDate" && f.Title.Contains("future"));
        Assert.Contains(rep.Findings, f => f.Table == "dbo.Orders" && f.Column == "CreatedDate" && f.Title.Contains("before 1900"));
        Assert.Contains(rep.Findings, f => f.Table == "dbo.Orders" && f.Column == "Total" && f.Title.Contains("negative"));
        Assert.Contains(rep.Findings, f => f.Table == "dbo.Customers" && f.Category == "completeness" && f.Title.Contains("always NULL") && f.Detail.Contains("Unused"));
        var dup = Assert.Single(rep.Findings, f => f.Category == "uniqueness" && f.Column == "Email");
        Assert.Equal(11, dup.Count);                                           // 12 rows share one address

        Assert.True(rep.Score < 85, $"score {rep.Score} should reflect the problems");
        Assert.InRange(rep.Score, 0, 100);
        Assert.True(rep.TablesProfiled >= 4); Assert.True(rep.ColumnsProfiled > 8);
        Assert.Equal("crit", rep.Findings[0].Severity);
        Assert.All(rep.Findings.Where(f => f.Sql is not null && f.Category != "custom"), f => Assert.True(QueryAssistant.CheckReadOnly(f.Sql).Ok, "generated inspection query must be read-only: " + f.Sql));
    }

    [LocalDbFact]
    public async Task Custom_rules_run_read_only_raise_findings_over_the_threshold_and_record_their_last_result()
    {
        var (svc, _) = Quality();
        var rules = new[]
        {
            new DataQualityRule { Id = 1, Name = "Orders without lines", Severity = "crit", MaxViolations = 0, Sql = "SELECT COUNT(*) FROM dbo.Orders o WHERE NOT EXISTS (SELECT 1 FROM dbo.OrderLines l WHERE l.OrderId = o.OrderId)" },
            new DataQualityRule { Id = 2, Name = "Tolerated", Severity = "warn", MaxViolations = 100000, Sql = "SELECT COUNT(*) FROM dbo.Orders WHERE Total < 0" },
            new DataQualityRule { Id = 3, Name = "Broken", Severity = "warn", Sql = "SELECT COUNT(*) FROM dbo.DoesNotExist" },
            new DataQualityRule { Id = 4, Name = "Sneaky", Severity = "warn", Sql = "DELETE FROM dbo.Orders" },
            new DataQualityRule { Id = 5, Name = "Rows", Severity = "info", MaxViolations = 0, Sql = "SELECT CustomerId FROM dbo.Customers WHERE Email = N'same@example.com'" },
        };
        var rep = await svc.ScanAsync(_target, _f.Db, rules, default);

        var raised = Assert.Single(rep.Findings, f => f.Title.Contains("Orders without lines"));
        Assert.Equal("crit", raised.Severity); Assert.True(raised.Count > 0);
        Assert.DoesNotContain(rep.Findings, f => f.Title.Contains("Tolerated") && f.Title.Contains("violation"));   // under its allowed number
        Assert.Contains(rep.Findings, f => f.Title.Contains("'Broken' could not run"));
        Assert.Contains(rep.Findings, f => f.Title.Contains("'Sneaky' could not run") && f.Detail.Contains("DELETE"));
        Assert.Equal(12, rules[4].LastViolations);                                                                  // row count when the result is not a single number
        Assert.Equal(5, rep.RulesRun); Assert.Equal(2, rep.RulesFailed);
        Assert.NotNull(rules[0].LastRunUtc); Assert.Null(rules[2].LastViolations); Assert.NotNull(rules[2].LastError);

        // nothing was changed: the guard refused the DELETE and everything else is rolled back
        await using var c = new SqlConnection(_f.Cs); await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM dbo.Orders", c);
        Assert.Equal(10500, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
    }

    [LocalDbFact]
    public async Task Testing_a_rule_returns_the_count_and_a_sample_and_refuses_writes()
    {
        var (svc, _) = Quality();
        var ok = await svc.TestRuleAsync(_target, _f.Db, "SELECT CustomerId, Email FROM dbo.Customers WHERE Email = N'same@example.com'", default);
        Assert.Null(ok.Error); Assert.Equal(12, ok.Violations); Assert.Equal(12, ok.Sample!.Rows.Count);
        var big = await svc.TestRuleAsync(_target, _f.Db, "SELECT OrderId FROM dbo.Orders", default);
        Assert.Equal(10500, big.Violations); Assert.Equal(20, big.Sample!.Rows.Count); Assert.True(big.Sample.Truncated);
        Assert.NotNull((await svc.TestRuleAsync(_target, _f.Db, "UPDATE dbo.Orders SET Total = 0", default)).Error);
        Assert.NotNull((await svc.TestRuleAsync(_target, _f.Db, "SELECT * FROM nope.nope", default)).Error);
    }

    [LocalDbFact]
    public async Task A_queued_run_is_stored_with_its_score_and_can_be_read_back()
    {
        Register(1, "LocalDB", _f.Cs);
        var (svc, db) = Quality();
        var run = await svc.CreateRunAsync("tester", _target, _f.Db, default);
        Assert.Equal("Queued", run.Status);
        await svc.ExecuteRunAsync(run.Id, default);

        var saved = await db.InsightRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
        Assert.Equal("Completed", saved.Status);
        Assert.NotNull(saved.Score); Assert.NotNull(saved.ResultJson);
        var report = DataQualityService.ReadReport(saved)!;
        Assert.Equal(saved.Score, report.Score);
        Assert.NotEmpty(report.Findings);
        Assert.Contains(db.MonitorAudit, a => a.Action == "QualityScan" && a.Success);
    }

    [LocalDbFact]
    public async Task Rules_saved_for_a_database_run_with_its_scan_and_their_last_result_is_stored()
    {
        Register(1, "LocalDB", _f.Cs);
        var (svc, db) = Quality();
        db.DataQualityRules.Add(new DataQualityRule { TargetId = 1, DatabaseName = _f.Db, Name = "No negative totals", Severity = "crit", MaxViolations = 0, Sql = "SELECT COUNT(*) FROM dbo.Orders WHERE Total < 0" });
        db.DataQualityRules.Add(new DataQualityRule { TargetId = 1, DatabaseName = _f.Db, Name = "Disabled", Enabled = false, Sql = "SELECT COUNT(*) FROM dbo.Orders" });
        db.DataQualityRules.Add(new DataQualityRule { TargetId = 1, DatabaseName = "someOtherDb", Name = "Other database", Sql = "SELECT 1" });
        await db.SaveChangesAsync();
        var run = await svc.CreateRunAsync("tester", _target, _f.Db, default);
        await svc.ExecuteRunAsync(run.Id, default);

        var report = DataQualityService.ReadReport(await db.InsightRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id))!;
        Assert.Equal(1, report.RulesRun);                                     // only the enabled rule for this database
        Assert.Contains(report.Findings, f => f.Category == "custom" && f.Title.Contains("No negative totals"));
        var rule = await db.DataQualityRules.AsNoTracking().FirstAsync(r => r.Name == "No negative totals");
        Assert.True(rule.LastViolations > 0); Assert.NotNull(rule.LastRunUtc);
        Assert.Null((await db.DataQualityRules.AsNoTracking().FirstAsync(r => r.Name == "Disabled")).LastRunUtc);
    }

    [LocalDbFact]
    public async Task A_run_against_an_unreachable_server_fails_cleanly_instead_of_hanging()
    {
        Register(7, "Dead", "Server=tcp:127.0.0.1,1;Database=x;User ID=u;Password=secret-pw;Encrypt=False;Connect Timeout=2;");
        var (svc, db) = Quality();
        var dead = (await _targets.GetAsync(7, default))!;
        var run = await svc.CreateRunAsync("t", dead, null, default);
        await svc.ExecuteRunAsync(run.Id, default);
        var saved = await db.InsightRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
        Assert.Equal("Failed", saved.Status);
        Assert.False(string.IsNullOrWhiteSpace(saved.Error));
        Assert.DoesNotContain("secret-pw", saved.Error);
    }

    // ---------------------------------------------------------------- performance advisor

    private PerformanceAdvisor Advisor()
    {
        var db = NewDb();
        var monitor = new MonitorService(_targets, _opt);
        return new PerformanceAdvisor(db, _targets, monitor, new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), _opt, NullLogger<PerformanceAdvisor>.Instance);
    }

    [LocalDbFact]
    public async Task The_advisor_flags_duplicate_indexes_heaps_and_foreign_keys_without_an_index_with_review_scripts()
    {
        var rep = await Advisor().AnalyzeAsync(_target, _f.Db, default);
        Assert.Equal("SQL Server", rep.Platform);

        var dup = Assert.Single(rep.Findings, f => f.Title.Contains("duplicate index"));
        Assert.Equal("warn", dup.Severity);
        Assert.Contains("DROP INDEX [IX_Orders_Created_B] ON [dbo].[Orders]", dup.Script);

        var heap = Assert.Single(rep.Findings, f => f.Title.Contains("heaps"));
        Assert.Contains("dbo.AuditTrail", heap.Evidence);

        var fk = Assert.Single(rep.Findings, f => f.Title.Contains("foreign key") && f.Title.Contains("no supporting index"));
        Assert.Contains("CREATE NONCLUSTERED INDEX", fk.Script);
        Assert.Contains("[dbo].[Orders] ([CustomerId])", fk.Script);

        Assert.InRange(rep.Score, 0, 100);
        Assert.NotEmpty(rep.Metrics);
        Assert.DoesNotContain(rep.Findings, f => f.Category == "query" && (f.Evidence ?? "").Contains("sys.", StringComparison.OrdinalIgnoreCase));   // no self-reported monitoring noise
        Assert.DoesNotContain(rep.Findings, f => f.Title.Contains("(0 MB)"));
        Assert.All(rep.Findings, f => { Assert.False(string.IsNullOrWhiteSpace(f.Id)); Assert.Contains(f.Severity, new[] { "crit", "warn", "info" }); });
        // the advisor only ever proposes scripts: nothing was dropped or created
        await using var c = new SqlConnection(_f.Cs); await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Orders') AND name LIKE 'IX_Orders_Created_%'", c);
        Assert.Equal(2, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
    }

    [LocalDbFact]
    public async Task Advisor_results_never_contain_literal_values_from_query_text_and_survive_a_json_round_trip()
    {
        var advisor = Advisor();
        var rep = await advisor.AnalyzeAsync(_target, _f.Db, default);
        var json = JsonSerializer.Serialize(rep);
        Assert.DoesNotContain("same@example.com", json);
        var back = JsonSerializer.Deserialize<AdvisorReport>(json)!;
        Assert.Equal(rep.Score, back.Score); Assert.Equal(rep.Findings.Count, back.Findings.Count);
    }

    // ---------------------------------------------------------------- AI query assistant (Claude replaced by a fake)

    private (QueryAssistant Assistant, InsightsFakeClaude Claude) Assistant()
    {
        Register(1, "LocalDB", _f.Cs);   // the assistant resolves its server through MonitorTargets, like the real app
        var db = NewDb();
        var claude = new InsightsFakeClaude();
        return (new QueryAssistant(_targets, new AiConfig(db, _protector, _cfg), claude, new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), _opt), claude);
    }

    [LocalDbFact]
    public async Task A_good_question_returns_a_read_only_query_that_compiles_with_its_columns_and_only_schema_names_reach_the_model()
    {
        var (assistant, claude) = Assistant();
        claude.Reply = _ => """{"sql":"SELECT TOP (5) c.CustomerId, c.Email FROM [dbo].[Customers] AS c ORDER BY c.CreatedDate DESC","explanation":"Five newest customers.","assumptions":["newest = CreatedDate"],"warnings":[],"confidence":"high","tablesUsed":["dbo.Customers"]}""";
        var r = await assistant.AskAsync("tester", 1, _f.Db, "generate", "five newest customers", null, null, default);
        Assert.True(r.Safe); Assert.True(r.Valid); Assert.Equal(2, r.Columns.Count);
        Assert.StartsWith("CustomerId", r.Columns[0]);
        Assert.Equal(5, r.TablesSeen);

        var prompt = Assert.Single(claude.Users);
        Assert.Contains("dbo.Customers(CustomerId int PK", prompt);
        Assert.Contains("FOREIGN KEYS", prompt);
        Assert.DoesNotContain("same@example.com", prompt);          // schema only, never row data
        Assert.DoesNotContain("Customer 17", prompt);
    }

    [LocalDbFact]
    public async Task A_query_with_a_wrong_column_is_flagged_as_not_compiling_and_a_destructive_one_is_not_runnable()
    {
        var (assistant, claude) = Assistant();
        claude.Reply = _ => """{"sql":"SELECT c.NoSuchColumn FROM [dbo].[Customers] AS c","explanation":"x","confidence":"high"}""";
        var bad = await assistant.AskAsync("t", 1, _f.Db, "generate", "anything", null, null, default);
        Assert.True(bad.Safe); Assert.False(bad.Valid); Assert.Contains("NoSuchColumn", bad.ValidationMessage);

        claude.Reply = _ => """{"sql":"DELETE FROM [dbo].[Customers]","explanation":"clean up","confidence":"high"}""";
        var evil = await assistant.AskAsync("t", 1, _f.Db, "generate", "remove customers", null, null, default);
        Assert.False(evil.Safe); Assert.Null(evil.Valid); Assert.Contains("DELETE", evil.SafetyNote);
        await using var c = new SqlConnection(_f.Cs); await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM dbo.Customers", c);
        Assert.Equal(300, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
    }

    [LocalDbFact]
    public async Task Refine_and_fix_send_the_current_query_and_the_error_and_requests_are_validated()
    {
        var (assistant, claude) = Assistant();
        claude.Reply = _ => """{"sql":"SELECT 1 AS one","explanation":"ok","confidence":"low"}""";
        await assistant.AskAsync("t", 1, _f.Db, "fix", null, "SELECT bad", "Invalid column name 'bad'.", default);
        Assert.Contains("SELECT bad", claude.Users[0]); Assert.Contains("Invalid column name", claude.Users[0]);
        await assistant.AskAsync("t", 1, _f.Db, "refine", "only this year", "SELECT 1 AS one", null, default);
        Assert.Contains("only this year", claude.Users[1]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => assistant.AskAsync("t", 1, _f.Db, "generate", "  ", null, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => assistant.AskAsync("t", 1, _f.Db, "refine", "x", null, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => assistant.AskAsync("t", 1, _f.Db, "hack", "x", null, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => assistant.AskAsync("t", 1, _f.Db, "generate", new string('x', 4001), null, null, default));
    }

    [LocalDbFact]
    public async Task Without_an_api_key_the_assistant_says_so_instead_of_calling_out()
    {
        Register(1, "LocalDB", _f.Cs);
        var db = NewDb();
        var claude = new InsightsFakeClaude();
        var assistant = new QueryAssistant(_targets, new AiConfig(db, _protector, new ConfigurationBuilder().Build()), claude, new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), _opt);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => assistant.AskAsync("t", 1, _f.Db, "generate", "anything", null, null, default));
        Assert.Contains("API key", ex.Message);
        Assert.Empty(claude.Users);
    }
}
