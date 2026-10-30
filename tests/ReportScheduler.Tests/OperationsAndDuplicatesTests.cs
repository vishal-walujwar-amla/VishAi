using ReportScheduler.Services.Insights;
using ReportScheduler.Services.Operations;
using Xunit;

namespace ReportScheduler.Tests;

public class EtaTests
{
    [Fact]
    public void With_only_a_typical_duration_the_time_left_is_that_duration_minus_the_time_spent()
    {
        var (rem, over) = Eta.Compute(10_000, 40_000, null);
        Assert.Equal(30_000, rem); Assert.False(over);
    }

    [Fact]
    public void Past_the_typical_duration_there_is_no_honest_time_left_and_the_work_is_marked_as_taking_longer()
    {
        Assert.Equal((null, true), Eta.Compute(60_000, 40_000, null));
        Assert.Equal((0L, false), Eta.Compute(41_000, 40_000, null));        // within 15%: nearly there, not yet "overrun"
    }

    [Fact]
    public void Real_progress_gives_the_time_left_from_the_rate_so_far()
    {
        var (rem, over) = Eta.Compute(30_000, null, 50);
        Assert.Equal(30_000, rem); Assert.False(over);                        // half done in 30 s: another 30 s
        var (rem2, _) = Eta.Compute(10_000, null, 25);
        Assert.Equal(30_000, rem2);
    }

    [Fact]
    public void Progress_and_a_typical_duration_are_blended_and_the_measured_rate_wins_as_the_work_advances()
    {
        var early = Eta.Compute(4_000, 100_000, 10).Remaining!.Value;         // rate says 36 s, typical says 96 s: mostly the typical
        var late = Eta.Compute(90_000, 100_000, 90).Remaining!.Value;         // rate says 10 s, typical says 10 s
        Assert.InRange(early, 80_000, 96_000); Assert.InRange(late, 9_000, 11_000);
    }

    [Fact]
    public void No_history_and_no_progress_means_no_estimate_rather_than_a_made_up_one()
    {
        Assert.Equal((null, false), Eta.Compute(5_000, null, null));
        Assert.Equal((29_500L, false), Eta.Compute(500, 30_000, 5));         // too early to trust a percentage: the typical duration applies
    }

    [Fact]
    public void The_typical_time_is_the_middle_value_so_one_odd_run_does_not_skew_it()
    {
        Assert.Equal(20_000, Eta.Median(new long[] { 19_000, 20_000, 21_000, 900_000, 1_000 }));
        Assert.Equal(15_000, Eta.Median(new long[] { 10_000, 20_000 }));
        Assert.Null(Eta.Median(Array.Empty<long>()));
        Assert.Null(Eta.Median(new long[] { 0, -5 }));
    }
}

public class OperationTrackerTests
{
    private static (OperationTracker T, Func<DateTime> Clock, Action<TimeSpan> Advance) Make()
    {
        var now = new DateTime(2026, 10, 26, 9, 0, 0, DateTimeKind.Utc);
        return (new OperationTracker(() => now), () => now, d => now += d);
    }

    [Fact]
    public void An_operation_reports_its_steps_and_the_percentage_follows()
    {
        var t = new OperationTracker();
        using (var op = t.Begin("op-1234567", "investigate", "Security investigation", "asha"))
        {
            op.Report(step: 3, total: 10, message: "Checking accounts…");
            var d = t.Find("op-1234567")!;
            Assert.Equal("running", d.State); Assert.Equal(30, d.Percent); Assert.Equal("Checking accounts…", d.Message); Assert.Equal(3, d.Step); Assert.Equal(10, d.Total);
        }
        Assert.Equal("done", t.Find("op-1234567")!.State);
    }

    [Fact]
    public void The_second_run_of_the_same_kind_knows_how_long_the_first_took()
    {
        var (t, _, advance) = Make();
        Assert.Null(t.Typical("scan"));
        using (t.Begin("op-aaaaaa", "scan", "Scan", "asha")) advance(TimeSpan.FromSeconds(42));
        Assert.Equal(42_000, t.Typical("scan"));
        using var again = t.Begin("op-bbbbbb", "scan", "Scan", "asha");
        advance(TimeSpan.FromSeconds(12));
        var d = t.Find("op-bbbbbb")!;
        Assert.Equal(42_000, d.ExpectedMs); Assert.Equal(30_000, d.RemainingMs); Assert.False(d.Overrun);
        advance(TimeSpan.FromSeconds(60));
        d = t.Find("op-bbbbbb")!; Assert.True(d.Overrun); Assert.Null(d.RemainingMs);
    }

    [Fact]
    public void A_failed_operation_is_not_remembered_as_a_typical_duration()
    {
        var (t, _, advance) = Make();
        using (var op = t.Begin("op-ccccccc", "scan", "Scan", "asha")) { advance(TimeSpan.FromSeconds(3)); op.Fail("boom"); }
        Assert.Null(t.Typical("scan")); Assert.Equal("failed", t.Find("op-ccccccc")!.State); Assert.Equal("boom", t.Find("op-ccccccc")!.Error);
    }

    [Fact]
    public void People_see_their_own_operations_and_administrators_see_all()
    {
        var t = new OperationTracker();
        using var a = t.Begin("op-asha-01", "x", "Asha's work", "asha");
        using var b = t.Begin("op-bo-0001", "x", "Bo's work", "bo");
        Assert.Equal(new[] { "op-asha-01" }, t.Active("asha", false).Select(o => o.Id));
        Assert.Equal(2, t.Active("someone-else-admin", true).Count);
        Assert.Empty(t.Active("carol", false));
    }

    [Fact]
    public void A_finished_operation_stays_visible_for_a_few_seconds_then_goes()
    {
        var (t, _, advance) = Make();
        using (t.Begin("op-dddddd", "x", "Done soon", "asha")) { }
        Assert.Single(t.Active("asha", false));
        advance(TimeSpan.FromSeconds(9));
        Assert.Empty(t.Active("asha", false));
    }

    [Theory]
    [InlineData("op-1234567", true)]
    [InlineData("3f2b9c1e-aaaa-4bbb-8ccc-0123456789ab", true)]
    [InlineData("short", false)]
    [InlineData("has space in it", false)]
    [InlineData("<script>alert(1)</script>", false)]
    [InlineData(null, false)]
    public void Only_plain_identifiers_are_accepted_from_the_browser(string? id, bool ok) => Assert.Equal(ok, OperationTracker.ValidId(id));

    [Fact]
    public void A_request_without_the_header_gets_a_harmless_empty_scope()
    {
        var t = new OperationTracker();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var none = t.BeginFor(http, "x", "x");
        none.Report(percent: 50); none.Fail("ignored");
        Assert.False(none.Active); Assert.Empty(t.Active(null, true));
        http.Request.Headers["X-VishAi-Op"] = "op-fromheader1";
        using var real = t.BeginFor(http, "x", "From header");
        Assert.True(real.Active); Assert.Equal("From header", t.Find("op-fromheader1")!.Label);
    }
}

/// <summary>A tiny in-memory table so the duplicate decision can be tested without a database: it counts repeats the way the SQL does.</summary>
internal sealed class FakeTable
{
    private readonly List<Dictionary<string, object?>> _rows = new();
    public int Queries { get; private set; }
    public FakeTable Add(params (string Col, object? Val)[] cells) { _rows.Add(cells.ToDictionary(c => c.Col, c => c.Val, StringComparer.OrdinalIgnoreCase)); return this; }

    public Task<(long Groups, long Extra)> Count(IReadOnlyList<string> cols, string? filter)
    {
        Queries++;
        IEnumerable<Dictionary<string, object?>> rows = _rows.Where(r => r.GetValueOrDefault(cols[0]) is { } v && v.ToString() != "");
        if (filter == "live") rows = rows.Where(r => !Equals(r.GetValueOrDefault("IsDeleted"), true));
        var groups = rows.GroupBy(r => string.Join("|", cols.Select(c => r.GetValueOrDefault(c)?.ToString() ?? "<null>"))).Where(g => g.Count() > 1).ToList();
        return Task.FromResult(((long)groups.Count, groups.Sum(g => (long)g.Count() - 1)));
    }
}

public class DuplicateDecisionTests
{
    private static readonly IReadOnlyList<(string, string)> NoStates = Array.Empty<(string, string)>();
    private static readonly IReadOnlyList<UniqueKeyInfo> NoKeys = Array.Empty<UniqueKeyInfo>();

    [Fact]
    public async Task A_value_that_never_repeats_costs_one_query_and_is_unique()
    {
        var t = new FakeTable().Add(("Sku", "A")).Add(("Sku", "B"));
        var v = await DuplicatePlanner.DecideAsync("Sku", new[] { "PriceListId" }, NoStates, NoKeys, t.Count);
        Assert.Equal(DupKind.Unique, v.Kind); Assert.Equal(1, t.Queries);
    }

    [Fact]
    public async Task A_sku_repeated_across_price_lists_is_not_a_duplicate_because_sku_plus_price_list_is_the_key()
    {
        var t = new FakeTable().Add(("Sku", "A"), ("PriceListId", 1), ("Price", 9.5)).Add(("Sku", "A"), ("PriceListId", 2), ("Price", 8.0)).Add(("Sku", "A"), ("PriceListId", 3), ("Price", 7.0)).Add(("Sku", "B"), ("PriceListId", 1), ("Price", 3.0));
        var v = await DuplicatePlanner.DecideAsync("Sku", new[] { "PriceListId" }, NoStates, NoKeys, t.Count);
        Assert.Equal(DupKind.ScopedBy, v.Kind); Assert.Equal(new[] { "Sku", "PriceListId" }, v.KeyColumns);
        Assert.Contains(v.Tried, s => s.Contains("PriceListId") && s.Contains("no repeats"));
    }

    [Fact]
    public async Task The_same_sku_twice_in_the_same_price_list_is_a_real_duplicate_even_though_other_rows_are_fine()
    {
        var t = new FakeTable().Add(("Sku", "A"), ("PriceListId", 1), ("Price", 9.5)).Add(("Sku", "A"), ("PriceListId", 1), ("Price", 9.9)).Add(("Sku", "A"), ("PriceListId", 2), ("Price", 8.0));
        var v = await DuplicatePlanner.DecideAsync("Sku", new[] { "PriceListId" }, NoStates, NoKeys, t.Count);
        Assert.Equal(DupKind.TrueDuplicate, v.Kind); Assert.Equal(1, v.Groups); Assert.Equal(1, v.ExtraRows); Assert.Equal(new[] { "Sku", "PriceListId" }, v.KeyColumns);
    }

    [Fact]
    public async Task Two_related_columns_together_can_make_the_rows_different()
    {
        var t = new FakeTable().Add(("Code", "X"), ("StoreId", 1), ("LocaleId", 1)).Add(("Code", "X"), ("StoreId", 1), ("LocaleId", 2)).Add(("Code", "X"), ("StoreId", 2), ("LocaleId", 1));
        var v = await DuplicatePlanner.DecideAsync("Code", new[] { "StoreId", "LocaleId" }, NoStates, NoKeys, t.Count);
        Assert.Equal(DupKind.ScopedBy, v.Kind); Assert.Equal(new[] { "Code", "StoreId", "LocaleId" }, v.KeyColumns);
    }

    [Fact]
    public async Task A_repeat_among_deleted_rows_only_is_history_not_a_defect()
    {
        var t = new FakeTable().Add(("Code", "SAVE10"), ("IsDeleted", true)).Add(("Code", "SAVE10"), ("IsDeleted", false));
        var v = await DuplicatePlanner.DecideAsync("Code", Array.Empty<string>(), new[] { ("IsDeleted", "live") }, NoKeys, t.Count);
        Assert.Equal(DupKind.InactiveOnly, v.Kind); Assert.Equal("live", v.StateFilter);
    }

    [Fact]
    public async Task A_repeat_that_remains_among_live_rows_is_a_real_duplicate()
    {
        var t = new FakeTable().Add(("Code", "SAVE10"), ("IsDeleted", false)).Add(("Code", "SAVE10"), ("IsDeleted", false));
        var v = await DuplicatePlanner.DecideAsync("Code", Array.Empty<string>(), new[] { ("IsDeleted", "live") }, NoKeys, t.Count);
        Assert.Equal(DupKind.TrueDuplicate, v.Kind); Assert.Equal(1, v.ExtraRows);
    }

    [Fact]
    public async Task A_unique_key_that_covers_the_column_with_others_explains_the_repeat_without_further_queries()
    {
        var t = new FakeTable().Add(("Sku", "A"), ("CatalogId", 1)).Add(("Sku", "A"), ("CatalogId", 2));
        var key = new UniqueKeyInfo("dbo", "P", "UX_P_Sku_Catalog", new() { "Sku", "CatalogId" }, false, false, false);
        var v = await DuplicatePlanner.DecideAsync("Sku", new[] { "CatalogId" }, NoStates, new[] { key }, t.Count);
        Assert.Equal(DupKind.EnforcedByKey, v.Kind); Assert.Equal("UX_P_Sku_Catalog", v.KeyName); Assert.Equal(1, t.Queries);
    }

    [Fact]
    public async Task A_filtered_or_disabled_key_is_not_treated_as_protection()
    {
        var t = new FakeTable().Add(("Sku", "A"), ("CatalogId", 1)).Add(("Sku", "A"), ("CatalogId", 1));
        var filtered = new UniqueKeyInfo("dbo", "P", "UX_f", new() { "Sku", "CatalogId" }, false, true, false);
        Assert.Equal(DupKind.TrueDuplicate, (await DuplicatePlanner.DecideAsync("Sku", new[] { "CatalogId" }, NoStates, new[] { filtered }, t.Count)).Kind);
        var disabled = new UniqueKeyInfo("dbo", "P", "UX_sku", new() { "Sku" }, false, false, true);
        var v = await DuplicatePlanner.DecideAsync("Sku", Array.Empty<string>(), NoStates, new[] { disabled }, t.Count);
        Assert.Equal(DupKind.DisabledKeyViolated, v.Kind); Assert.Equal("UX_sku", v.KeyName);
    }
}

public class DuplicatePlannerRuleTests
{
    private static ColumnInfo C(string name, string type = "nvarchar(50)", bool pk = false, bool identity = false, bool nullable = true) => new(name, type, nullable, pk, identity);
    private static TableInfo T(string name, params ColumnInfo[] cols) => new("dbo", name, 1000, cols.ToList());

    [Theory]
    [InlineData("Sku", true, true)]
    [InlineData("Email", true, true)]
    [InlineData("UserName", true, true)]
    [InlineData("OrderNumber", true, true)]
    [InlineData("ExternalId", true, true)]
    [InlineData("Code", true, true)]
    [InlineData("CountryCode", false, false)]       // a classification that is supposed to repeat
    [InlineData("StatusCode", false, false)]
    [InlineData("PriceListId", false, false)]
    [InlineData("Quantity", false, false)]
    [InlineData("Description", false, false)]
    public void Business_key_names_are_recognised_and_classifications_are_not(string column, bool candidate, bool strong)
    {
        var (c, s) = DuplicatePlanner.KeyLike(T("ZnodeAddress", C(column), C("AddressId", "int", pk: true, identity: true)), C(column));
        Assert.Equal(candidate, c); Assert.Equal(strong, s);
    }

    [Fact]
    public void A_code_column_named_after_its_own_table_is_that_tables_key()
    {
        Assert.True(DuplicatePlanner.KeyLike(T("ZnodePimCatalog"), C("CatalogCode")).Candidate);
        Assert.False(DuplicatePlanner.KeyLike(T("ZnodeAddress"), C("CatalogCode")).Candidate);
    }

    [Fact]
    public void A_bare_name_is_only_a_weak_key_and_only_in_lookup_tables()
    {
        Assert.Equal((true, false), DuplicatePlanner.KeyLike(T("ZnodeBrand"), C("Name")));
        Assert.Equal((false, false), DuplicatePlanner.KeyLike(T("ZnodeCustomer"), C("Name")));
    }

    [Fact]
    public void Keys_must_be_columns_the_server_can_group_by()
    {
        Assert.False(DuplicatePlanner.KeyLike(T("X"), C("Sku", "nvarchar(max)")).Candidate);
        Assert.False(DuplicatePlanner.KeyLike(T("X"), C("Email", "xml")).Candidate);
        Assert.True(DuplicatePlanner.KeyLike(T("X"), C("Sku", "int")).Candidate);          // numeric SKUs exist
        Assert.False(DuplicatePlanner.KeyLike(T("X"), C("Email", "int")).Candidate);
    }

    [Fact]
    public void Related_columns_are_found_from_foreign_keys_then_key_like_names_and_never_include_the_key_audit_or_primary_key()
    {
        var plp = T("PriceListProduct", C("Id", "int", pk: true, identity: true), C("Sku"), C("PriceListId", "int"), C("CatalogId", "int"), C("LocaleId", "int"), C("Price", "decimal(10,2)"), C("CreatedDate", "datetime2"), C("ModifiedBy", "int"));
        var priceList = T("PriceList", C("PriceListId", "int", pk: true, identity: true), C("Name"));
        var fks = new List<ForeignKeyInfo> { new("FK_plp_pl", "dbo", "PriceListProduct", new() { "PriceListId" }, "dbo", "PriceList", new() { "PriceListId" }) };
        var scope = DuplicatePlanner.ScopeColumns(plp, C("Sku"), fks, new[] { plp, priceList });
        Assert.Equal("PriceListId", scope[0]);                                     // the declared key comes first
        Assert.Contains("CatalogId", scope); Assert.Contains("LocaleId", scope);
        Assert.DoesNotContain("Sku", scope); Assert.DoesNotContain("Id", scope); Assert.DoesNotContain("CreatedDate", scope); Assert.DoesNotContain("ModifiedBy", scope); Assert.DoesNotContain("Price", scope);
    }

    [Fact]
    public void A_column_named_like_another_tables_key_counts_even_without_a_declared_foreign_key()
    {
        var child = T("Offer", C("OfferId", "int", pk: true, identity: true), C("Sku"), C("WarehouseNumberId", "int"));
        var parent = T("Warehouse", C("WarehouseNumberId", "int", pk: true));
        Assert.Contains("WarehouseNumberId", DuplicatePlanner.ScopeColumns(child, C("Sku"), Array.Empty<ForeignKeyInfo>(), new[] { child, parent }));
    }

    [Fact]
    public void Soft_delete_and_active_flags_become_live_row_filters()
    {
        var t = T("Coupon", C("Code"), C("IsDeleted", "bit"), C("IsActive", "bit"), C("DeletedDate", "datetime2"), C("Note"));
        var f = DuplicatePlanner.StateFilters(t);
        Assert.Contains(f, x => x.Column == "IsDeleted" && x.Predicate.Contains("= 0")); Assert.Contains(f, x => x.Column == "IsActive" && x.Predicate.Contains("= 1")); Assert.Contains(f, x => x.Column == "DeletedDate" && x.Predicate.Contains("IS NULL"));
        Assert.Equal(3, f.Count);
    }

    [Fact]
    public void A_table_that_only_links_two_others_is_recognised_as_a_link_table()
    {
        var link = T("ProductCategory", C("Id", "int", pk: true, identity: true), C("ProductId", "int"), C("CategoryId", "int"), C("DisplayOrder", "int"), C("CreatedDate", "datetime2"));
        var fks = new List<ForeignKeyInfo> { new("a", "dbo", "ProductCategory", new() { "ProductId" }, "dbo", "Product", new() { "ProductId" }), new("b", "dbo", "ProductCategory", new() { "CategoryId" }, "dbo", "Category", new() { "CategoryId" }) };
        Assert.Equal(new[] { "ProductId", "CategoryId" }, DuplicatePlanner.AssociationColumns(link, fks));
        var wide = T("Order", C("Id", "int", pk: true, identity: true), C("CustomerId", "int"), C("ShipperId", "int"), C("Total", "decimal(10,2)"), C("Notes"), C("Reference"));
        Assert.Null(DuplicatePlanner.AssociationColumns(wide, new List<ForeignKeyInfo> { new("c", "dbo", "Order", new() { "CustomerId" }, "dbo", "Customer", new() { "Id" }), new("d", "dbo", "Order", new() { "ShipperId" }, "dbo", "Shipper", new() { "Id" }) }));
    }

    [Fact]
    public void The_exact_copy_check_compares_everything_except_the_identity_key()
    {
        var t = T("Imported", C("Id", "int", pk: true, identity: true), C("A"), C("B"), C("C"), C("Doc", "nvarchar(max)"), C("RowVer", "rowversion"));
        Assert.Equal(new[] { "A", "B", "C" }, DuplicatePlanner.CompareColumns(t));
    }
}
