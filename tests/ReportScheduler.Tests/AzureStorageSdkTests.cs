using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.AzureStorage;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>
/// The real Azure SDK gateway against the Azurite storage emulator (never a real account). Opt-in: set VISHAI_AZURITE=1 with Azurite
/// listening on 127.0.0.1:10000 (<c>npx azurite-blob --loose --skipApiVersionCheck</c>). Without it the tests return at once.
/// </summary>
public class AzureStorageSdkTests
{
    private static readonly bool On = Environment.GetEnvironmentVariable("VISHAI_AZURITE") == "1";

    private static IAzsStore Store()
    {
        var f = new AzsStoreFactory(new ConnectionProtector(new EphemeralDataProtectionProvider()), Options.Create(new AzureStorageOptions { Retries = 1 }));
        return f.Create(new AzsAccount { AuthKind = "ConnectionString" }, "UseDevelopmentStorage=true");
    }

    [Fact]
    public async Task Account_info_listing_upload_properties_and_paging()
    {
        if (!On) return;
        var s = Store(); var c = "it-" + Guid.NewGuid().ToString("N")[..10];
        await s.CreateContainerAsync(c, default);
        try
        {
            // container-level protection is read with the real SDK (a fresh container has none)
            Assert.Equal(new AzsContainerProtection(false, false, false), await s.ContainerProtectionAsync(c, default));
            var info = await s.InfoAsync(default);
            Assert.True(info.Containers >= 1);
            for (var i = 0; i < 5; i++) await s.UploadAsync(c, $"SRV/Sales/FULL/Sales_FULL_2026112{i}.bak", new MemoryStream(new byte[100 + i]), null, false, default);
            await s.UploadAsync(c, "readme.txt", new MemoryStream(Encoding.UTF8.GetBytes("hello")), "text/plain", false, default);
            await Assert.ThrowsAsync<Azure.RequestFailedException>(() => s.UploadAsync(c, "readme.txt", new MemoryStream(new byte[1]), null, false, default));   // no silent overwrite

            var top = await s.ListAsync(c, null, false, null, 100, default);
            Assert.Equal(new[] { "SRV/" }, top.Folders);
            Assert.Single(top.Items);
            var page1 = await s.ListAsync(c, "SRV/Sales/FULL/", true, null, 2, default);
            Assert.Equal(2, page1.Items.Count); Assert.NotNull(page1.Next);
            var page2 = await s.ListAsync(c, "SRV/Sales/FULL/", true, page1.Next, 2, default);
            Assert.DoesNotContain(page2.Items, i => page1.Items.Any(p => p.Name == i.Name));

            var scanned = new List<AzsItem>(); await foreach (var i in s.ScanAsync(c, null, default)) scanned.Add(i);
            Assert.Equal(6, scanned.Count);
            var p = await s.PropertiesAsync(c, "readme.txt", default);
            Assert.Equal(5, p!.Size); Assert.Equal("text/plain", p.ContentType); Assert.NotNull(p.ETag);
            Assert.Null(await s.PropertiesAsync(c, "missing.txt", default));
            Assert.Equal(p.ETag, scanned.Single(i => i.Name == "readme.txt").ETag);   // listing and properties agree (quoted form)

            var d = await s.OpenReadAsync(c, "readme.txt", default);
            using (var r = new StreamReader(d.Content)) Assert.Equal("hello", await r.ReadToEndAsync());

            await s.SetMetadataAsync(c, "readme.txt", new Dictionary<string, string> { ["owner"] = "dba" }, p.ETag, default);
            Assert.Equal("dba", (await s.PropertiesAsync(c, "readme.txt", default))!.Metadata!["owner"]);
        }
        finally { await s.DeleteContainerAsync(c, default); }
    }

    [Fact]
    public async Task Delete_checks_the_etag_copy_and_links()
    {
        if (!On) return;
        var s = Store(); var c = "it-" + Guid.NewGuid().ToString("N")[..10];
        await s.CreateContainerAsync(c, default);
        try
        {
            await s.UploadAsync(c, "a.bak", new MemoryStream(new byte[10]), null, false, default);
            var p = await s.PropertiesAsync(c, "a.bak", default);
            Assert.Equal("Changed", (await s.DeleteAsync(c, "a.bak", "\"0xDEADBEEF\"", default)).Result);   // a different version is never deleted
            Assert.True(s.CanMintSas);
            var link = await s.SasAsync(c, "a.bak", false, DateTimeOffset.UtcNow.AddHours(1), default);
            Assert.Contains("sig=", link.Query);
            await s.CopyAsync(c, "a.bak", s, c, "copy/a.bak", false, default);                            // server-side copy inside the account
            Assert.Equal(10, (await s.PropertiesAsync(c, "copy/a.bak", default))!.Size);
            Assert.Equal("Deleted", (await s.DeleteAsync(c, "a.bak", p!.ETag, default)).Result);
            Assert.Equal("Gone", (await s.DeleteAsync(c, "a.bak", null, default)).Result);
        }
        finally { await s.DeleteContainerAsync(c, default); }
    }
}
