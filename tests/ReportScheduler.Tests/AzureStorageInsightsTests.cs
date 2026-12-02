using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.AzureStorage;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Blob insights: portal links and protection kinds (pure).</summary>
public class AzureStorageInsightsTests
{
    private const string Sub = "11111111-2222-3333-4444-555555555555";

    [Fact]
    public void Resource_id_needs_a_real_subscription_id_a_resource_group_and_the_account_name()
    {
        Assert.Null(AzsLogic.ResourceId("Production", "rg", "acct"));
        Assert.Null(AzsLogic.ResourceId(Sub, " ", "acct"));
        Assert.Null(AzsLogic.ResourceId(Sub, "rg", null));
        Assert.Equal($"/subscriptions/{Sub}/resourceGroups/rg-1/providers/Microsoft.Storage/storageAccounts/acct", AzsLogic.ResourceId(Sub, " rg-1 ", "acct"));
    }

    [Fact]
    public void Portal_links_open_the_file_and_the_container_with_each_part_encoded_once()
    {
        var id = AzsLogic.ResourceId(Sub, "rg", "acct");
        Assert.Null(AzsLogic.PortalBlobUrl(null, "c", "b"));
        var blob = AzsLogic.PortalBlobUrl(id, "backups", "SRV/FULL/db 1#.bak")!;
        Assert.StartsWith("https://portal.azure.com/#view/Microsoft_Azure_Storage/BlobPropertiesBladeV2/storageAccountId/%2Fsubscriptions%2F" + Sub + "%2FresourceGroups%2Frg%2Fproviders%2FMicrosoft.Storage%2FstorageAccounts%2Facct/path/", blob);
        Assert.Contains("/path/backups%2FSRV%2FFULL%2Fdb%201%23.bak/isDeleted~/false/tabToload~/0", blob);
        Assert.Equal("https://portal.azure.com/#view/Microsoft_Azure_Storage/ContainerMenuBlade/~/overview/storageAccountId/%2Fsubscriptions%2F" + Sub + "%2FresourceGroups%2Frg%2Fproviders%2FMicrosoft.Storage%2FstorageAccounts%2Facct/path/backups",
            AzsLogic.PortalContainerUrl(id, "backups"));
    }

    [Theory]
    [InlineData("leased (an Azure lease is held on it)", "leased")]
    [InlineData("legal hold (Azure)", "hold")]
    [InlineData("container legal hold (Azure)", "hold")]
    [InlineData("immutable until 2027-01-01 00:00 UTC (Unlocked, Azure)", "immutable")]
    [InlineData(null, "other")]
    public void Protection_kind_of_a_stored_reason(string? reason, string kind) => Assert.Equal(kind, AzsLogic.ProtectionKind(reason));

    [Fact]
    public void Scanning_all_accounts_needs_manage_rights_and_reading_the_lists_only_view()
    {
        Assert.Equal(AzsRights.View, AzsRights.Required("GET", "/api/azure-storage/insights"));
        Assert.Equal(AzsRights.View, AzsRights.Required("GET", "/api/azure-storage/insights.csv"));
        Assert.Equal(AzsRights.Manage, AzsRights.Required("POST", "/api/azure-storage/insights/scan"));
    }
}

[Collection("LocalDb")]
public class AzureStorageInsightsLocalDbTests : IAsyncLifetime
{
    private readonly AzsKit _k = new();
    public Task InitializeAsync() => _k.InitializeAsync();
    public Task DisposeAsync() => _k.DisposeAsync();
    private async Task<T> Use<T>(Func<IServiceProvider, Task<T>> f) { using var scope = _k.Sp.CreateScope(); return await f(scope.ServiceProvider); }
    private static DateTime Ago(double d) => DateTime.UtcNow.AddDays(-d);
    private Task<JsonElement> Query(AzsInsightQuery q, System.Security.Claims.ClaimsPrincipal? user = null) =>
        Use(async sp => JsonSerializer.SerializeToElement(await sp.GetRequiredService<AzsInsights>().QueryAsync(q, user ?? _k.Admin, default), AzsLogic.Json));

    private async Task LinkPortalAsync()
    {
        await Use(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var a = await db.AzsAccounts.SingleAsync(x => x.Id == _k.AccountId);
            a.Subscription = "11111111-2222-3333-4444-555555555555"; a.ResourceGroup = "rg-prod"; a.AccountName = "prodbackups";
            return await db.SaveChangesAsync();
        });
    }

    [Fact]
    public async Task An_inventory_lists_leased_held_and_immutable_files_largest_and_oldest_with_portal_links()
    {
        if (!LocalDbAudit.Available) return;
        await LinkPortalAsync();
        var s = _k.Stores.Store;
        s.Put("sql", "SRV/Znode_Prod/FULL/Znode_Prod_FULL_20261101.bak", 500, Ago(30), lease: "leased");   // a BACKUP TO URL that died
        s.Put("sql", "SRV/Znode_Prod/FULL/Znode_Prod_FULL_20261102.bak", 400, Ago(29), lease: "leased");
        s.Put("sql", "SRV/Znode_Prod/FULL/Znode_Prod_FULL_20261201.bak", 300, Ago(1));
        s.Put("sql", "SRV/Other/held.bak", 50, Ago(400), legalHold: true);
        s.Put("docs", "readme.txt", 5, Ago(900), lease: "leased");                                           // leased, but not a backup
        for (var i = 0; i < 250; i++) s.Put("bulk", $"f{i:000}.dat", 1000 + i, Ago(10 + i));
        s.HeldContainers.Add("docs");

        var (started, skipped) = await Use(sp => sp.GetRequiredService<AzsInsights>().ScanAllAsync(_k.Admin, default));
        Assert.Single(started); Assert.Empty(skipped);
        var (again, why) = await Use(sp => sp.GetRequiredService<AzsInsights>().ScanAllAsync(_k.Admin, default));   // a second click does not start a second scan
        Assert.Empty(again); Assert.Contains("already running", Assert.Single(why).Why);

        // while it runs the account says so
        var mid = await Query(new AzsInsightQuery());
        Assert.NotEqual(JsonValueKind.Null, mid.GetProperty("accounts")[0].GetProperty("scanning").ValueKind);
        await _k.RunQueuedAsync();

        var p = await Query(new AzsInsightQuery("protected"));
        var acc = p.GetProperty("accounts")[0];
        Assert.True(acc.GetProperty("portalReady").GetBoolean());
        var ins = acc.GetProperty("insights");
        Assert.Equal(4, ins.GetProperty("protected").GetInt64());
        Assert.Equal(3, ins.GetProperty("leased").GetInt64());
        Assert.Equal(2, ins.GetProperty("leasedBackups").GetInt64());
        Assert.Equal(1, ins.GetProperty("legalHold").GetInt64());
        Assert.Equal("docs", ins.GetProperty("heldContainers")[0].GetProperty("name").GetString());
        Assert.Equal(4, p.GetProperty("total").GetInt32());
        var first = p.GetProperty("rows")[0];                                                                  // largest first
        Assert.Equal("SRV/Znode_Prod/FULL/Znode_Prod_FULL_20261101.bak", first.GetProperty("blob").GetString());
        Assert.Equal("leased", first.GetProperty("protection").GetString());
        Assert.Equal("Full", first.GetProperty("category").GetString());
        Assert.Contains("az storage blob lease break", first.GetProperty("cli").GetString());
        Assert.Contains("BlobPropertiesBladeV2", first.GetProperty("portalBlob").GetString());
        Assert.Contains("prodbackups", first.GetProperty("portalBlob").GetString());
        Assert.Contains("rg-prod", first.GetProperty("portalContainer").GetString());

        // leased backups only, grouped by backup set
        var lb = await Query(new AzsInsightQuery("protected", Protection: "leased", Backups: true));
        Assert.Equal(2, lb.GetProperty("total").GetInt32());
        var set = Assert.Single(lb.GetProperty("leasedSets").EnumerateArray());
        Assert.Equal(2, set.GetProperty("files").GetInt32()); Assert.Equal(900, set.GetProperty("bytes").GetInt64());
        Assert.Equal(1, (await Query(new AzsInsightQuery("protected", Protection: "hold"))).GetProperty("total").GetInt32());
        Assert.Equal(1, (await Query(new AzsInsightQuery("protected", Q: "readme"))).GetProperty("total").GetInt32());

        // largest / oldest: 200 kept per account, paged, in order
        var big = await Query(new AzsInsightQuery("largest", Page: 2, Size: 50));
        Assert.Equal(AzsRunner.InsightTop, big.GetProperty("total").GetInt32());
        Assert.Equal(4, big.GetProperty("pages").GetInt32()); Assert.Equal(2, big.GetProperty("page").GetInt32());
        var sizes = big.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("size").GetInt64()).ToList();
        Assert.Equal(sizes.OrderByDescending(x => x), sizes);
        var old = await Query(new AzsInsightQuery("oldest", Size: 1));
        Assert.Equal("readme.txt", old.GetProperty("rows")[0].GetProperty("blob").GetString());
        Assert.Equal("oldest", old.GetProperty("sort").GetString());

        // nothing was released or deleted by the app
        Assert.Equal("leased", s.C["sql"]["SRV/Znode_Prod/FULL/Znode_Prod_FULL_20261101.bak"].Lease);
        Assert.Empty(s.Deletes);
    }

    [Fact]
    public async Task A_new_inventory_replaces_the_lists_of_the_previous_one_and_a_role_sees_only_its_accounts()
    {
        if (!LocalDbAudit.Available) return;
        var s = _k.Stores.Store;
        s.Put("sql", "a.bak", 10, Ago(5), lease: "leased");
        await Use(sp => sp.GetRequiredService<AzsJobService>().InventoryAsync(_k.AccountId, _k.Admin, default));
        await _k.RunQueuedAsync();
        s.C["sql"]["a.bak"].Lease = null;                                                     // the lease was broken in the portal
        await Use(sp => sp.GetRequiredService<AzsJobService>().InventoryAsync(_k.AccountId, _k.Admin, default));
        await _k.RunQueuedAsync();
        var p = await Query(new AzsInsightQuery("protected"));
        Assert.Equal(0, p.GetProperty("total").GetInt32());
        Assert.False(p.GetProperty("accounts")[0].GetProperty("portalReady").GetBoolean());   // no subscription/resource group: no portal link
        var items = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRunItems.AsNoTracking().Select(i => i.RunId).Distinct().CountAsync());
        Assert.Equal(1, items);                                                               // the older inventory's rows were removed

        await Use(async sp => { var db = sp.GetRequiredService<AppDbContext>(); (await db.AzsAccounts.SingleAsync()).AllowedRoles = "Storage team"; return await db.SaveChangesAsync(); });
        var other = UserService.Principal(9, "dev", "Developers", "Developers");
        Assert.Empty((await Query(new AzsInsightQuery("largest"), other)).GetProperty("rows").EnumerateArray());
        Assert.Empty((await Query(new AzsInsightQuery("largest"), other)).GetProperty("accounts").EnumerateArray());
    }
}
