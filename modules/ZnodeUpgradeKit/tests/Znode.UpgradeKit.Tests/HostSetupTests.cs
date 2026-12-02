using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Configuration;
using Xunit;
using Znode.UpgradeKit.Host.Setup;

namespace Znode.UpgradeKit.Tests;

/// <summary>The standalone host's first-run setup and Configuration: settings file, precedence, database names, uploaded zips.</summary>
public class HostSetupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "zuk-host-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void Settings_keep_passwords_encrypted_and_read_back()
    {
        var store = new HostSettingsStore(_root);
        var s = new HostSettings { Database = new() { Server = "sql01", Database = "Kit", Auth = "sql", User = "kit", PasswordProtected = store.Protect("Db-Secret-123") } };
        s.Smtp.Host = "smtp.example.com"; s.Smtp.PasswordProtected = store.Protect("Smtp-Secret-456");
        store.Save(s);
        var text = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain("Db-Secret-123", text); Assert.DoesNotContain("Smtp-Secret-456", text);
        var again = new HostSettingsStore(_root).Load();   // a new store (as after a restart) reads it with the same keys
        Assert.Equal("Db-Secret-123", store.Unprotect(again.Database!.PasswordProtected));
        var cs = store.ConnectionString(again)!;
        Assert.Contains("Initial Catalog=Kit", cs); Assert.Contains("Db-Secret-123", cs); Assert.Contains("ZnodeUpgradeKit", cs);
        Assert.Null(store.Unprotect("not-protected-text"));
    }

    [Fact]
    public void Configuration_from_appsettings_or_environment_wins_over_the_settings_file()
    {
        var store = new HostSettingsStore(_root);
        var s = new HostSettings { Database = new() { Server = "(localdb)\\MSSQLLocalDB", Database = "Kit", Auth = "windows", TrustServerCertificate = true }, ProductName = "From file", HangfireWorkers = 7 };
        var empty = new ConfigurationBuilder().Build();
        var d = store.ConfigurationFor(s, empty);
        Assert.Equal("From file", d["ZnodeUpgradeKit:ProductName"]); Assert.Equal("7", d["ZnodeUpgradeKit:HangfireWorkers"]);
        Assert.Contains("Initial Catalog=Kit", d["ConnectionStrings:ZnodeUpgradeKit"]);
        var set = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ZnodeUpgradeKit:ProductName"] = "From env", ["ConnectionStrings:ZnodeUpgradeKit"] = "Server=x" }).Build();
        var d2 = store.ConfigurationFor(s, set);
        Assert.False(d2.ContainsKey("ZnodeUpgradeKit:ProductName")); Assert.False(d2.ContainsKey("ConnectionStrings:ZnodeUpgradeKit"));
        Assert.Empty(store.ConfigurationFor(new HostSettings(), empty));   // nothing saved: setup mode
    }

    [Fact]
    public void Database_names_are_plain()
    {
        Assert.Null(SetupDb.CheckDatabaseName("ZnodeUpgradeKit"));
        Assert.Null(SetupDb.CheckDatabaseName("Kit Prod-2"));
        foreach (var bad in new[] { "", "a]; DROP DATABASE x;--", "x'y", new string('a', 121), "tab\tname" })
            Assert.NotNull(SetupDb.CheckDatabaseName(bad));
    }

    private static MemoryStream Zip(params (string Name, string Text)[] files)
    {
        var ms = new MemoryStream();
        using (var a = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (n, t) in files) { using var w = new StreamWriter(a.CreateEntry(n).Open(), Encoding.UTF8); w.Write(t); }
        ms.Position = 0; return ms;
    }

    [Fact]
    public void An_uploaded_setup_zip_gives_its_bundle_folder_and_skips_the_app()
    {
        var into = Path.Combine(_root, "u1");
        var folder = SetupDb.ExtractBundle(Zip(("app/Znode.UpgradeKit.Host.dll", "x"), ("bundle/manifest.json", "{}"), ("bundle/library/001_a.sql", "PRINT 1;")), into);
        Assert.Equal(Path.Combine(into, "bundle"), folder);
        Assert.True(File.Exists(Path.Combine(folder, "library", "001_a.sql")));
        Assert.False(Directory.Exists(Path.Combine(into, "app")));
    }

    [Fact]
    public void A_zip_cannot_write_outside_its_folder_and_must_hold_a_manifest()
    {
        Assert.Throws<InvalidOperationException>(() => SetupDb.ExtractBundle(Zip(("../evil.sql", "x"), ("manifest.json", "{}")), Path.Combine(_root, "u2")));
        Assert.False(File.Exists(Path.Combine(_root, "evil.sql")));
        Assert.Throws<InvalidOperationException>(() => SetupDb.ExtractBundle(Zip(("library/a.sql", "x")), Path.Combine(_root, "u3")));
    }

    [Fact]
    public void Bundles_next_to_the_application_are_found()
    {
        var app = Path.Combine(_root, "setup", "app"); Directory.CreateDirectory(app);
        Directory.CreateDirectory(Path.Combine(_root, "setup", "bundle"));
        File.WriteAllText(Path.Combine(_root, "setup", "bundle", "manifest.json"), "{}");
        var found = SetupDb.FindBundles(app, new ConfigurationBuilder().Build());
        Assert.Single(found);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "setup", "bundle")), found[0]);
        Assert.Empty(SetupDb.FindBundles(Path.Combine(_root, "nowhere"), new ConfigurationBuilder().Build()));
    }
}
