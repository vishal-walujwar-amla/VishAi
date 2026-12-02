using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.AzureStorage;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Folder scope of dry runs and the "how to release" text of protected files (pure).</summary>
public class AzureStorageScopeTests
{
    [Fact]
    public void Prefixes_drop_folders_inside_another_and_empty_means_the_whole_container()
    {
        Assert.Equal(new string?[] { null }, AzsLogic.Prefixes(null));
        Assert.Equal(new string?[] { null }, AzsLogic.Prefixes(" \n "));
        Assert.Equal(new[] { "SRV/LOG/", "SRV2/" }, AzsLogic.Prefixes("SRV/LOG/\nSRV/LOG/2026/\nSRV2/\nSRV2/").OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void Joining_folders_validates_and_keeps_within_the_column()
    {
        Assert.Equal((null, null), AzsLogic.JoinPrefixes(null));
        Assert.Equal("a/\nb/", AzsLogic.JoinPrefixes(new[] { "/a/", "b/", "a/x/" }).Field);
        Assert.NotNull(AzsLogic.JoinPrefixes(new[] { "bad\u0001name/" }).Error);
        Assert.Contains("parent folder", AzsLogic.JoinPrefixes(Enumerable.Range(0, 40).Select(i => $"folder-number-{i:000}/")).Error);
    }

    [Theory]
    [InlineData("leased (an Azure lease is held on it)", "Leased", "az storage blob lease break")]
    [InlineData("legal hold (Azure)", "Legal hold", "az storage blob set-legal-hold --legal-hold false")]
    [InlineData("container legal hold (Azure)", "Container legal hold", "az storage container legal-hold clear")]
    [InlineData("immutable until 2027-01-01 00:00 UTC (Unlocked, Azure)", "Immutable (time-based retention)", null)]
    public void Each_protection_says_how_an_Azure_administrator_releases_it(string reason, string kind, string? cli)
    {
        var (k, portal, c) = AzsLogic.Release(reason, "prodacct", "backups", "SRV/FULL/a \"b\".bak", new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(kind, k);
        Assert.Contains("backups", portal);
        if (cli is null) { Assert.Null(c); Assert.Contains("2027-01-01", portal); }
        else { Assert.StartsWith(cli, c); Assert.Contains("--account-name \"prodacct\"", c); }
        if (kind is "Leased" or "Legal hold") Assert.Contains("--blob-name \"SRV/FULL/a \\\"b\\\".bak\"", c);   // quoted, quotes escaped
    }

    [Fact]
    public void Portal_link_only_with_a_real_subscription_id()
    {
        Assert.Null(AzsJobService.PortalUrl(new AzsAccount { AccountName = "acct", ResourceGroup = "rg", Subscription = "Production" }));
        var url = AzsJobService.PortalUrl(new AzsAccount { AccountName = "acct", ResourceGroup = "rg-1", Subscription = "11111111-2222-3333-4444-555555555555" });
        Assert.Equal("https://portal.azure.com/#@/resource/subscriptions/11111111-2222-3333-4444-555555555555/resourceGroups/rg-1/providers/Microsoft.Storage/storageAccounts/acct/containersList", url);
    }
}

[Collection("LocalDb")]
public class AzureStorageScopeLocalDbTests : IAsyncLifetime
{
    private readonly AzsKit _k = new();
    public Task InitializeAsync() => _k.InitializeAsync();
    public Task DisposeAsync() => _k.DisposeAsync();
    private async Task<T> Use<T>(Func<IServiceProvider, Task<T>> f) { using var scope = _k.Sp.CreateScope(); return await f(scope.ServiceProvider); }
    private static DateTime Ago(double d) => DateTime.UtcNow.AddDays(-d);

    [Fact]
    public async Task A_bulk_dry_run_lists_only_the_chosen_folders_of_each_container()
    {
        if (!LocalDbAudit.Available) return;
        var s = _k.Stores.Store;
        for (var i = 0; i < 5; i++) { s.Put("big", $"SRV/LOG/l{i}.trn", 10, Ago(60)); s.Put("big", $"SRV/FULL/f{i}.bak", 10, Ago(60)); s.Put("big", $"other/x{i}.bak", 10, Ago(60)); }
        for (var i = 0; i < 3; i++) s.Put("small", $"a{i}.bak", 10, Ago(60));
        var crit = new AzsCriteria(OlderThanDays: 30, BackupsOnly: true, UsePolicies: false);
        var batch = await Use(sp => sp.GetRequiredService<AzsJobService>().PreviewBulkAsync(new AzsBulkPreviewBody(new()
        {
            new(_k.AccountId, "big", new() { "SRV/LOG/", "SRV/LOG/old/" }),     // a folder inside a chosen one adds nothing
            new(_k.AccountId, "small")                                           // no folder chosen: the whole container
        }, null, crit), _k.Admin, default));
        await _k.RunQueuedAsync();
        var runs = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().Where(r => r.BatchId == batch).ToListAsync());
        var big = runs.Single(r => r.Container == "big");
        Assert.True(big.Status == "Succeeded" && big.Scanned == 5, $"{big.Status}: {big.Error} prefix=[{big.Prefix}] scanned={big.Scanned} scans={string.Join(";", s.Scans)}");
        Assert.Equal("SRV/LOG/", big.Prefix);
        Assert.Equal(5, big.Scanned);                                                      // only SRV/LOG, never SRV/FULL or other
        Assert.Equal(5, big.Eligible);
        Assert.Equal(3, runs.Single(r => r.Container == "small").Scanned);
        Assert.Contains(s.Scans, x => x == ("big", "SRV/LOG/"));
        Assert.DoesNotContain(s.Scans, x => x.Container == "big" && x.Prefix is null);    // the big container was never listed whole
        Assert.Contains("SRV/LOG/", big.SummaryJson);
    }

    [Fact]
    public async Task Protected_files_are_listed_with_the_reason_and_how_to_release_them()
    {
        if (!LocalDbAudit.Available) return;
        var s = _k.Stores.Store;
        s.Put("dbs", "SRV/FULL/held.bak", 10, Ago(60), legalHold: true);
        s.Put("dbs", "SRV/FULL/leased.bak", 10, Ago(60), lease: "leased");
        s.Put("dbs", "SRV/FULL/free.bak", 10, Ago(60));
        s.Put("frozen", "x.bak", 10, Ago(60)); s.Put("frozen", "y.bak", 10, Ago(60));
        s.HeldContainers.Add("frozen");                                                     // a container-level legal hold blocks every delete in it
        var batch = await Use(sp => sp.GetRequiredService<AzsJobService>().PreviewBulkAsync(new AzsBulkPreviewBody(new() { new(_k.AccountId, "dbs"), new(_k.AccountId, "frozen") }, null, new AzsCriteria(OlderThanDays: 30, UsePolicies: false)), _k.Admin, default));
        await _k.RunQueuedAsync();
        var runs = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().Where(r => r.BatchId == batch).ToListAsync());
        Assert.Equal(2, runs.Single(r => r.Container == "dbs").Protected);   // free.bak is the newest full of its set, so "age only" keeps it
        var frozen = runs.Single(r => r.Container == "frozen");
        Assert.Equal(2, frozen.Protected); Assert.Equal(0, frozen.Eligible);
        Assert.Contains("\"containerLegalHold\":true", frozen.SummaryJson);

        var list = (await Use(sp => sp.GetRequiredService<AzsJobService>().ProtectedAsync(batch, _k.Admin, 100, default)))
            .Select(x => System.Text.Json.JsonSerializer.SerializeToElement(x, AzsLogic.Json)).ToList();
        Assert.Equal(4, list.Count);
        var kinds = list.ToDictionary(x => x.GetProperty("blob").GetString()!, x => x.GetProperty("kind").GetString());
        Assert.Equal("Legal hold", kinds["SRV/FULL/held.bak"]);
        Assert.Equal("Leased", kinds["SRV/FULL/leased.bak"]);
        Assert.Equal("Container legal hold", kinds["x.bak"]);
        Assert.Contains("lease break", list.Single(x => x.GetProperty("blob").GetString() == "SRV/FULL/leased.bak").GetProperty("cli").GetString());
        Assert.DoesNotContain(list, x => x.GetProperty("blob").GetString() == "SRV/FULL/free.bak");
        // the app itself never released anything
        Assert.True(s.C["dbs"]["SRV/FULL/held.bak"].LegalHold); Assert.Equal("leased", s.C["dbs"]["SRV/FULL/leased.bak"].Lease);
    }
}
