using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Insights;
using ReportScheduler.Services.Monitoring;
using Xunit;

namespace ReportScheduler.Tests;

// ======================================================================= duplicate checks against a real SQL Server (LocalDB)

public sealed class DuplicatesDbFixture : IAsyncLifetime
{
    public string Db { get; } = "VishAiDupes_" + Guid.NewGuid().ToString("N")[..10];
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
            CREATE TABLE dbo.PriceList (PriceListId int IDENTITY PRIMARY KEY, ListName nvarchar(50) NOT NULL);
            INSERT dbo.PriceList (ListName) VALUES (N'Retail'), (N'Wholesale'), (N'Staff');

            -- the same SKU in every price list at a different price: NOT a duplicate
            CREATE TABLE dbo.PriceListItem (ItemId int IDENTITY PRIMARY KEY, Sku nvarchar(50) NOT NULL, PriceListId int NOT NULL REFERENCES dbo.PriceList (PriceListId), Price decimal(10,2) NOT NULL);
            INSERT dbo.PriceListItem (Sku, PriceListId, Price) VALUES (N'A-1', 1, 10), (N'A-1', 2, 8), (N'A-1', 3, 7), (N'B-2', 1, 20), (N'B-2', 2, 18), (N'C-3', 1, 5);

            -- the same SKU twice in ONE price list with different prices: a real, conflicting duplicate
            CREATE TABLE dbo.PriceListItemBad (ItemId int IDENTITY PRIMARY KEY, Sku nvarchar(50) NOT NULL, PriceListId int NOT NULL REFERENCES dbo.PriceList (PriceListId), Price decimal(10,2) NOT NULL);
            INSERT dbo.PriceListItemBad (Sku, PriceListId, Price) VALUES (N'A-1', 1, 10), (N'A-1', 1, 12.5), (N'A-1', 2, 8), (N'B-2', 1, 20), (N'B-2', 2, 18);

            -- a unique index over (Sku, CatalogId): the repeat is guaranteed to be harmless
            CREATE TABLE dbo.CatalogItem (ItemId int IDENTITY PRIMARY KEY, Sku nvarchar(50) NOT NULL, CatalogId int NOT NULL);
            CREATE UNIQUE INDEX UX_CatalogItem_Sku_Catalog ON dbo.CatalogItem (Sku, CatalogId);
            INSERT dbo.CatalogItem (Sku, CatalogId) VALUES (N'S-1', 1), (N'S-1', 2), (N'S-2', 1);

            -- a coupon code reused after the old one was deleted: history
            CREATE TABLE dbo.Coupon (CouponId int IDENTITY PRIMARY KEY, Code nvarchar(30) NOT NULL, IsDeleted bit NOT NULL DEFAULT 0, Note nvarchar(50) NULL);
            INSERT dbo.Coupon (Code, IsDeleted) VALUES (N'SAVE10', 1), (N'SAVE10', 0), (N'FREESHIP', 0);

            -- an email column with real duplicates, plus empty and NULL values that must be ignored
            CREATE TABLE dbo.Member (MemberId int IDENTITY PRIMARY KEY, Email nvarchar(100) NULL, FullName nvarchar(100) NULL);
            INSERT dbo.Member (Email, FullName) VALUES (N'dup@x.test', N'First'), (N'dup@x.test', N'Second'), (N'dup@x.test', N'Third'), (N'one@x.test', N'Fourth'), (NULL, N'N1'), (NULL, N'N2'), (N'', N'E1'), (N'', N'E2');

            -- a unique index that someone switched off while the data broke it
            CREATE TABLE dbo.Slug (SlugId int IDENTITY PRIMARY KEY, Slug nvarchar(100) NOT NULL);
            CREATE UNIQUE INDEX UX_Slug ON dbo.Slug (Slug);
            INSERT dbo.Slug (Slug) VALUES (N'home'), (N'about');
            ALTER INDEX UX_Slug ON dbo.Slug DISABLE;
            INSERT dbo.Slug (Slug) VALUES (N'home');

            -- a classification that is meant to repeat: must never be reported
            CREATE TABLE dbo.Address (AddressId int IDENTITY PRIMARY KEY, CountryCode nvarchar(2) NOT NULL, City nvarchar(50) NOT NULL);
            INSERT dbo.Address (CountryCode, City) VALUES (N'US', N'A'), (N'US', N'B'), (N'US', N'C'), (N'IN', N'D');

            -- a link table with the same pair linked twice
            CREATE TABLE dbo.Product (ProductId int IDENTITY PRIMARY KEY, Title nvarchar(50) NOT NULL);
            CREATE TABLE dbo.Category (CategoryId int IDENTITY PRIMARY KEY, Title nvarchar(50) NOT NULL);
            INSERT dbo.Product (Title) VALUES (N'p1'), (N'p2'); INSERT dbo.Category (Title) VALUES (N'c1'), (N'c2');
            CREATE TABLE dbo.ProductCategory (LinkId int IDENTITY PRIMARY KEY, ProductId int NOT NULL REFERENCES dbo.Product (ProductId), CategoryId int NOT NULL REFERENCES dbo.Category (CategoryId), CreatedDate datetime2 NOT NULL DEFAULT SYSDATETIME());
            INSERT dbo.ProductCategory (ProductId, CategoryId) VALUES (1, 1), (1, 1), (1, 2), (2, 2);

            -- identical rows imported twice into a table with only an identity key
            CREATE TABLE dbo.ImportedStock (RowId int IDENTITY PRIMARY KEY, Warehouse nvarchar(20), Product nvarchar(30), Quantity int, Bin nvarchar(10));
            INSERT dbo.ImportedStock (Warehouse, Product, Quantity, Bin) VALUES (N'W1', N'bolt', 5, N'a'), (N'W1', N'bolt', 5, N'a'), (N'W1', N'nut', 7, N'b'), (N'W2', N'bolt', 5, N'a');

            -- a table whose real key the engine can not guess (Market is not a name it knows): the DBA declares it
            CREATE TABLE dbo.Rate (RateId int IDENTITY PRIMARY KEY, Sku nvarchar(50) NOT NULL, Market nvarchar(20) NOT NULL, Rate decimal(6,2) NOT NULL);
            INSERT dbo.Rate (Sku, Market, Rate) VALUES (N'R-1', N'EU', 1), (N'R-1', N'US', 2), (N'R-2', N'EU', 3);
            CREATE TABLE dbo.RateBad (RateId int IDENTITY PRIMARY KEY, Sku nvarchar(50) NOT NULL, Market nvarchar(20) NOT NULL, Rate decimal(6,2) NOT NULL);
            INSERT dbo.RateBad (Sku, Market, Rate) VALUES (N'R-1', N'EU', 1), (N'R-1', N'US', 2), (N'R-1', N'EU', 3);
            """);
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{Db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; USE master; DROP DATABASE [{Db}];"); } catch { /* best effort */ }
    }
}

[Collection("LocalDb")]
public class DuplicateScanLocalDbTests : IClassFixture<DuplicatesDbFixture>
{
    private readonly DuplicatesDbFixture _f;
    public DuplicateScanLocalDbTests(DuplicatesDbFixture f) { _f = f; }

    private async Task<QualityReport> ScanAsync(IReadOnlyList<KeyHint>? hints = null)
    {
        var store = Guid.NewGuid().ToString();
        var sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(store)).BuildServiceProvider();
        var db = sp.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();
        var opt = Options.Create(new MonitorOptions());
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var targets = new MonitorTargets(sp.GetRequiredService<IServiceScopeFactory>(), new ConnectionProtector(new EphemeralDataProtectionProvider()), cfg, opt);
        var target = new MonitorTarget(1, "LocalDB", "Test", new SqlConnectionStringBuilder(_f.Cs), false, false);
        var svc = new DataQualityService(db, targets, new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), opt, NullLogger<DataQualityService>.Instance);
        return await svc.ScanAsync(target, _f.Db, Array.Empty<DataQualityRule>(), default, null, hints);
    }

    private static IEnumerable<QualityFinding> Uniq(QualityReport r, string table) => r.Findings.Where(f => f.Category == "uniqueness" && f.Table == table);

    [LocalDbFact]
    public async Task A_sku_repeated_across_price_lists_is_explained_not_reported_as_a_duplicate()
    {
        var r = await ScanAsync();
        var f = Assert.Single(Uniq(r, "dbo.PriceListItem"));
        Assert.Equal("info", f.Severity); Assert.Contains("unique per PriceListId", f.Title); Assert.Contains("not a duplicate", f.Title);
        Assert.Contains("CREATE UNIQUE INDEX", f.Suggestion); Assert.Contains("[Sku], [PriceListId]", f.Suggestion);
    }

    [LocalDbFact]
    public async Task The_same_sku_twice_in_one_price_list_is_a_real_duplicate_and_the_conflict_is_named()
    {
        var r = await ScanAsync();
        var f = Assert.Single(Uniq(r, "dbo.PriceListItemBad"), x => x.Severity != "info");
        Assert.Equal(1, f.Count); Assert.Equal("Sku", f.Column);
        Assert.Contains("PriceListId", f.Title); Assert.Contains("conflicting", f.Title); Assert.Contains("Price", f.Detail);
        Assert.Contains("still repeats", f.Detail);                                    // the reasoning is shown
        Assert.True(QueryAssistant.CheckReadOnly(f.Sql).Ok, f.Sql);
    }

    [LocalDbFact]
    public async Task A_repeat_covered_by_a_unique_key_with_other_columns_is_only_a_note()
    {
        var r = await ScanAsync();
        Assert.Empty(Uniq(r, "dbo.CatalogItem"));
        var note = Assert.Single(r.Findings, f => f.Category == "uniqueness" && f.Title.Contains("repeat by design"));
        Assert.Contains("dbo.CatalogItem.Sku", note.Detail); Assert.Contains("UX_CatalogItem_Sku_Catalog", note.Detail);
    }

    [LocalDbFact]
    public async Task A_reused_code_among_deleted_rows_is_history()
    {
        var f = Assert.Single(Uniq(await ScanAsync(), "dbo.Coupon"));
        Assert.Equal("info", f.Severity); Assert.Contains("deleted or inactive", f.Title); Assert.Contains("ISNULL([IsDeleted], 0) = 0", f.Suggestion);
    }

    [LocalDbFact]
    public async Task Email_duplicates_count_the_extra_rows_and_ignore_null_and_empty_values()
    {
        var f = Assert.Single(Uniq(await ScanAsync(), "dbo.Member"), x => x.Column == "Email");
        Assert.Equal(2, f.Count);                       // three rows share one address: two extra. NULLs and '' are not duplicates of each other
        Assert.Equal("warn", f.Severity); Assert.Contains("conflicting", f.Title); Assert.Contains("FullName", f.Detail);
    }

    [LocalDbFact]
    public async Task A_unique_key_that_was_switched_off_while_the_data_broke_it_is_critical()
    {
        var f = Assert.Single(Uniq(await ScanAsync(), "dbo.Slug"));
        Assert.Equal("crit", f.Severity); Assert.Contains("switched off", f.Title); Assert.Contains("UX_Slug", f.Detail); Assert.Equal(1, f.Count);
    }

    [LocalDbFact]
    public async Task A_classification_column_that_is_meant_to_repeat_is_never_reported() => Assert.Empty(Uniq(await ScanAsync(), "dbo.Address"));

    [LocalDbFact]
    public async Task The_same_pair_linked_twice_in_a_link_table_is_reported()
    {
        var f = Assert.Single(Uniq(await ScanAsync(), "dbo.ProductCategory"));
        Assert.Equal(1, f.Count); Assert.Contains("repeated link", f.Title); Assert.Contains("ProductId", f.Title); Assert.Contains("CategoryId", f.Title);
    }

    [LocalDbFact]
    public async Task Rows_that_are_copies_in_every_column_are_found_even_though_they_have_different_identity_keys()
    {
        var f = Assert.Single(Uniq(await ScanAsync(), "dbo.ImportedStock"));
        Assert.Equal(1, f.Count); Assert.Contains("exact copies", f.Title);
    }

    [LocalDbFact]
    public async Task A_key_the_dba_declares_removes_a_false_alarm_and_is_enforced_where_it_is_broken()
    {
        // without help the engine cannot know that Market tells the rows apart, so it reports the repeated Sku
        Assert.Contains(Uniq(await ScanAsync(), "dbo.Rate"), x => x.Column == "Sku" && x.Severity != "info");

        // declared key (Sku, Market): the table obeys it, so nothing is reported
        var key = new KeyHint("dbo.Rate", null, "key", new List<string> { "Sku", "Market" });
        Assert.Empty(Uniq(await ScanAsync(new[] { key }), "dbo.Rate"));

        // the same declaration on a table that breaks it is critical and counts the extra rows
        var bad = await ScanAsync(new[] { new KeyHint("dbo.RateBad", null, "key", new List<string> { "Sku", "Market" }) });
        var f = Assert.Single(Uniq(bad, "dbo.RateBad"));
        Assert.Equal("crit", f.Severity); Assert.Equal(1, f.Count); Assert.Contains("break the key you declared", f.Title);

        // a column or a whole table can also be marked as allowed to repeat
        Assert.DoesNotContain(Uniq(await ScanAsync(new[] { new KeyHint("dbo.Rate", "Sku", "ignore", new List<string>()) }), "dbo.Rate"), x => x.Column == "Sku");
        Assert.DoesNotContain(Uniq(await ScanAsync(new[] { new KeyHint("dbo.Member", "Email", "ignore", new List<string>()) }), "dbo.Member"), x => x.Column == "Email");
        Assert.Empty(Uniq(await ScanAsync(new[] { new KeyHint("dbo.ImportedStock", null, "ignore", new List<string>()) }), "dbo.ImportedStock"));
    }

    [LocalDbFact]
    public async Task Every_inspection_query_the_engine_writes_is_read_only()
    {
        var r = await ScanAsync();
        Assert.All(r.Findings.Where(f => f.Category == "uniqueness" && f.Sql is not null), f => Assert.True(QueryAssistant.CheckReadOnly(f.Sql).Ok, f.Sql));
    }
}
