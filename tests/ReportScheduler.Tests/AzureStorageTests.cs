using System.Runtime.CompilerServices;
using System.Security.Claims;
using Hangfire;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.AzureStorage;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Pure rules of the Azure Storage Command Center: classification, wildcards, retention, cleanup selection, approval hash, validation, rights.</summary>
public class AzureStorageLogicTests
{
    private static readonly DateTime Now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    private static AzsFile F(string name, double daysAgo, long size = 100, string container = "db-backups", string? prot = null) =>
        new(container, name, size, Now.AddDays(-daysAgo), Now.AddDays(-daysAgo), "etag-" + name, prot);

    [Theory]
    [InlineData("SRV$SQL01/Sales/FULL/SRV$SQL01_Sales_FULL_20261124_010000.bak", AzsCategories.Full)]
    [InlineData("SRV$SQL01/Sales/DIFF/SRV$SQL01_Sales_DIFF_20261124_010000.bak", AzsCategories.Differential)]
    [InlineData("SRV$SQL01/Sales/LOG/SRV$SQL01_Sales_LOG_20261124_011500.trn", AzsCategories.Log)]
    [InlineData("Sales_20261124.bak", AzsCategories.Full)]
    [InlineData("Sales_20261124.dif", AzsCategories.Differential)]
    [InlineData("exports/Sales-2026-11-24.bacpac", AzsCategories.Export)]
    [InlineData("site/www-backup-2026-11-24.zip", AzsCategories.App)]
    [InlineData("Sales_FULL_20261124.bak.gz", AzsCategories.Full)]
    [InlineData("dump.sql", AzsCategories.App)]
    public void Classifies_backups_by_extension_and_name(string name, string expected) =>
        Assert.Equal(expected, AzsLogic.Classify("db-backups", name).Category);

    [Theory]
    [InlineData("images/logo.png")]
    [InlineData("reports/q3.xlsx")]
    [InlineData("noextension")]
    public void Other_files_are_not_backups(string name) => Assert.Null(AzsLogic.Classify("c", name).Category);

    [Fact]
    public void Copies_of_one_database_share_a_set_across_dates_and_type_folders()
    {
        var a = AzsLogic.Classify("c", "SRV/Sales/FULL/SRV_Sales_FULL_20261124_010000.bak");
        var b = AzsLogic.Classify("c", "SRV/Sales/FULL/SRV_Sales_FULL_20261123_010000.bak");
        var log = AzsLogic.Classify("c", "SRV/Sales/LOG/SRV_Sales_LOG_20261123_011500.trn");
        var other = AzsLogic.Classify("c", "SRV/Hr/FULL/SRV_Hr_FULL_20261123_010000.bak");
        Assert.Equal(a.SetKey, b.SetKey);
        Assert.Equal(a.SetKey, log.SetKey);
        Assert.NotEqual(a.SetKey, other.SetKey);
        Assert.Equal("SRV_Sales", a.Database);
    }

    [Fact]
    public void Administrator_rules_come_first_and_can_exclude()
    {
        var rules = new[]
        {
            new AzsClassRule { Id = 1, Seq = 10, Name = "templates", PathPattern = "templates/*", Category = AzsCategories.NotBackup },
            new AzsClassRule { Id = 2, Seq = 20, Name = "weekly", PathPattern = "*/weekly/*", Category = AzsCategories.Custom },
            new AzsClassRule { Id = 3, Seq = 30, Name = "other account", AccountId = 99, Extensions = "bak", Category = AzsCategories.App },
        };
        Assert.Null(AzsLogic.Classify("c", "templates/empty.bak", rules, 1).Category);
        Assert.Equal(AzsCategories.Custom, AzsLogic.Classify("c", "x/weekly/a.bak", rules, 1).Category);
        Assert.Equal(AzsCategories.Full, AzsLogic.Classify("c", "a.bak", rules, 1).Category);      // rule 3 is for account 99 only
        Assert.Equal(AzsCategories.App, AzsLogic.Classify("c", "a.bak", rules, 99).Category);
    }

    [Theory]
    [InlineData("*.bak", "a.bak", true)]
    [InlineData("*.bak", "a.BAK", true)]
    [InlineData("*.bak", "a.bak.gz", false)]
    [InlineData("db-?", "db-1", true)]
    [InlineData("a.b", "aXb", false)]   // the dot is literal
    [InlineData("", "anything", true)]
    public void Wildcards(string pattern, string value, bool match) => Assert.Equal(match, AzsLogic.Like(pattern, value));

    [Fact]
    public void Wildcard_matching_stays_fast_on_hostile_input() // ReDoS guard: escaped pattern + timeout
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(AzsLogic.Like(string.Concat(Enumerable.Repeat("*a", 40)) + "b", new string('a', 1024)));
        Assert.True(AzsLogic.Like("*a*a*a*a*a*a*a*b", new string('a', 1000) + "b"));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), sw.Elapsed.ToString());
    }

    private static AzsPolicy Daily(int days = 7, int latest = 1, string? cats = null) => new() { Id = 1, Name = "daily", Priority = 100, KeepDays = days, KeepLatest = latest, Categories = cats };

    [Fact]
    public void Nothing_is_deleted_without_a_policy()
    {
        var plan = AzsLogic.Plan(new[] { F("Sales_20200101.bak", 2000) }, Array.Empty<AzsPolicy>(), 1, Now);
        Assert.Equal("Keep", plan.Items[0].Decision);
        Assert.Contains("no retention policy", plan.Items[0].Reason);
    }

    [Fact]
    public void Keep_days_and_the_newest_copy()
    {
        var files = new[] { F("Sales_20261124.bak", 1), F("Sales_20261120.bak", 5), F("Sales_20261110.bak", 15), F("Sales_20261101.bak", 24) };
        var plan = AzsLogic.Plan(files, new[] { Daily(7) }, 1, Now);
        Assert.Equal(new[] { "Keep", "Keep", "Delete", "Delete" }, plan.Items.Select(i => i.Decision));
        Assert.Equal(200, plan.Bytes("Delete"));
    }

    [Fact]
    public void The_newest_copy_is_kept_even_when_everything_is_old()
    {
        var files = new[] { F("Sales_20250101.bak", 330), F("Sales_20241201.bak", 360) };
        var plan = AzsLogic.Plan(files, new[] { Daily(7) }, 1, Now);
        Assert.Equal("Keep", plan.Items[0].Decision);
        Assert.Equal("Delete", plan.Items[1].Decision);
    }

    [Fact]
    public void Weekly_and_monthly_copies_are_kept()
    {
        // One full backup per day for 120 days; keep 7 days, 4 weekly, 3 monthly.
        var files = Enumerable.Range(0, 120).Select(d => F($"Sales_{Now.AddDays(-d):yyyyMMdd}.bak", d + 0.1)).ToList();
        var p = new AzsPolicy { Id = 1, Name = "gfs", KeepDays = 7, KeepWeeks = 4, KeepMonths = 3, KeepLatest = 1 };
        var plan = AzsLogic.Plan(files, new[] { p }, 1, Now);
        var kept = plan.Items.Where(i => i.Decision == "Keep").ToList();
        Assert.All(kept.Where(k => k.Reason.StartsWith("weekly")), k => Assert.True(Now - k.File.When <= TimeSpan.FromDays(35)));
        Assert.InRange(kept.Count, 7 + 3, 7 + 4 + 4);           // days + some weeks + some months (weeks/months may overlap the daily copies)
        Assert.Contains(kept, k => k.Reason.StartsWith("monthly"));
        Assert.Contains(plan.Items, i => i.Decision == "Delete" && Now - i.File.When > TimeSpan.FromDays(100));
    }

    [Fact]
    public void Protect_and_keep_win_over_delete_and_conflicts_are_reported()
    {
        var files = new[] { F("Sales_20200101.bak", 2000), F("Sales_20261124.bak", 1), F("legal/Hr_20200101.bak", 2000) };
        var shortP = new AzsPolicy { Id = 1, Name = "short", Priority = 1, KeepDays = 7, KeepLatest = 1 };
        var longP = new AzsPolicy { Id = 2, Name = "long", Priority = 2, KeepYears = 10, KeepLatest = 1 };
        var legal = new AzsPolicy { Id = 3, Name = "legal", Priority = 3, PathPattern = "legal/*", Protect = true };
        var plan = AzsLogic.Plan(files, new[] { shortP, longP, legal }, 1, Now);
        Assert.Equal("Keep", plan.Items[0].Decision);             // long keeps a yearly copy for 2020
        Assert.Single(plan.Conflicts);
        Assert.Equal("Protected", plan.Items[2].Decision);
    }

    [Fact]
    public void Azure_protection_is_never_overridden()
    {
        var plan = AzsLogic.Plan(new[] { F("Sales_20200101.bak", 2000, prot: "legal hold (Azure)"), F("Sales_20261124.bak", 1) }, new[] { Daily(7) }, 1, Now);
        Assert.Equal("Protected", plan.Items[0].Decision);
        Assert.Equal("legal hold (Azure)", plan.Items[0].Reason);
    }

    [Fact]
    public void Logs_and_differentials_needed_by_a_kept_full_backup_are_kept()
    {
        var files = new[]
        {
            F("SRV/Sales/FULL/Sales_FULL_20261115.bak", 10), F("SRV/Sales/FULL/Sales_FULL_20261105.bak", 20),
            F("SRV/Sales/LOG/Sales_LOG_20261116.trn", 9), F("SRV/Sales/LOG/Sales_LOG_20261106.trn", 19),
            F("SRV/Sales/DIFF/Sales_DIFF_20261112.bak", 13),
        };
        var fulls = new AzsPolicy { Id = 1, Name = "fulls 30d", KeepDays = 30, Categories = "Full", KeepLatest = 1 };
        var logs = new AzsPolicy { Id = 2, Name = "logs 3d", KeepDays = 3, Categories = "TransactionLog,Differential", KeepLatest = 1 };
        var plan = AzsLogic.Plan(files, new[] { fulls, logs }, 1, Now);
        var log19 = plan.Items.Single(i => i.File.Name.EndsWith("20261106.trn"));
        Assert.Equal("Keep", log19.Decision);
        Assert.Contains("restore chain", log19.Reason);
        Assert.Equal("Keep", plan.Items.Single(i => i.File.Name.Contains("DIFF")).Decision);
    }

    [Fact]
    public void A_log_older_than_every_kept_full_can_go()
    {
        var files = new[] { F("Sales_FULL_20261124.bak", 1), F("Sales_LOG_20261101.trn", 24), F("Sales_LOG_20261123.trn", 2) };
        var full = new AzsPolicy { Id = 1, Name = "f", KeepDays = 7, Categories = "Full" };
        var log = new AzsPolicy { Id = 2, Name = "l", KeepDays = 7, Categories = "TransactionLog" };
        var plan = AzsLogic.Plan(files, new[] { full, log }, 1, Now);
        Assert.Equal("Delete", plan.Items[1].Decision);
    }

    [Fact]
    public void Age_only_cleanup_still_keeps_the_newest_full_backup_and_young_files()
    {
        var files = new[] { F("Sales_20250101.bak", 330), F("Sales_20241201.bak", 360), F("Sales_LOG_20261124.trn", 1), F("readme.txt", 500) };
        var d = AzsLogic.Cleanup(new AzsCriteria(OlderThanDays: 30, UsePolicies: false), files, Array.Empty<AzsPolicy>(), 1, Now);
        Assert.Equal(3, d.Count);                                    // readme.txt is not a backup
        Assert.Equal("Keep", d.Single(x => x.File.Name == "Sales_20250101.bak").Decision);
        Assert.Equal("Delete", d.Single(x => x.File.Name == "Sales_20241201.bak").Decision);
        Assert.Equal("Keep", d.Single(x => x.File.Name.EndsWith(".trn")).Decision);
    }

    [Fact]
    public void Policy_cleanup_with_selection_and_age()
    {
        var files = new[] { F("Sales_LOG_20261101.trn", 24), F("Sales_LOG_20261120.trn", 5), F("Sales_20261101.bak", 24) };
        var d = AzsLogic.Cleanup(new AzsCriteria(Extensions: "trn", UsePolicies: true), files, new[] { Daily(3, 1, "TransactionLog") }, 1, Now);
        Assert.Equal(2, d.Count);
        Assert.Equal("Delete", d.Single(x => x.File.Name.Contains("1101")).Decision);
    }

    [Fact]
    public void Cleanup_validation()
    {
        Assert.Contains(AzsLogic.ValidateCleanup(null, new AzsCriteria(), "DryRun", 10, 0), e => e.Contains("container"));
        Assert.Contains(AzsLogic.ValidateCleanup("c", new AzsCriteria(UsePolicies: false), "DryRun", 10, 0), e => e.Contains("age"));
        Assert.Contains(AzsLogic.ValidateCleanup("c", new AzsCriteria(BackupsOnly: false), "DryRun", 10, 0), e => e.Contains("backup files only"));
        Assert.Contains(AzsLogic.ValidateCleanup("c", new AzsCriteria(), "Delete", 0, 0), e => e.Contains("limit"));
        Assert.Empty(AzsLogic.ValidateCleanup("c", new AzsCriteria(), "Delete", 100, 24));
    }

    [Fact]
    public void Policy_validation()
    {
        Assert.NotEmpty(AzsLogic.ValidatePolicy(new AzsPolicy { Name = "x", KeepDays = 0 }));
        Assert.NotEmpty(AzsLogic.ValidatePolicy(new AzsPolicy { Name = "x", KeepDays = 7, KeepLatest = 0 }));
        Assert.NotEmpty(AzsLogic.ValidatePolicy(new AzsPolicy { Name = "x", KeepDays = 7, Categories = "Nonsense" }));
        Assert.Empty(AzsLogic.ValidatePolicy(new AzsPolicy { Name = "x", Protect = true, KeepDays = 0 }));
    }

    [Fact]
    public void The_approval_hash_covers_everything_that_decides_a_deletion()
    {
        AzsJob J() => new() { Kind = "Cleanup", AccountId = 1, Container = "c", CriteriaJson = new AzsCriteria(OlderThanDays: 7).ToJson(), Mode = "Delete", MaxDeletes = 100, GraceHours = 24, Cron = "0 2 * * *", TimeZoneId = "UTC", NotifyEmails = "a@x.com" };
        const string S = "stamp";
        var h = AzsLogic.Hash(J(), S);
        Assert.Equal(h, AzsLogic.Hash(J(), S));
        Assert.NotEqual(h, AzsLogic.Hash(J(), "other policies"));          // policies and rules are part of the approval
        var changes = new Action<AzsJob>[]
        {
            j => j.AccountId = 2, j => j.Container = "d", j => j.Prefix = "p/", j => j.CriteriaJson = new AzsCriteria(OlderThanDays: 1).ToJson(), j => j.Mode = "DryRun", j => j.MaxDeletes = 101,
            j => j.GraceHours = 0, j => j.Cron = "* * * * *", j => j.TimeZoneId = "Europe/Berlin", j => j.NotifyEmails = "b@x.com",
        };
        foreach (var c in changes) { var j = J(); c(j); Assert.NotEqual(h, AzsLogic.Hash(j, S)); }
        var named = J(); named.Name = "renamed"; named.Description = "d";
        Assert.Equal(h, AzsLogic.Hash(named, S));
    }

    [Fact]
    public void The_rules_stamp_follows_every_policy_and_rule_change()
    {
        var p = new AzsPolicy { Id = 1, Name = "a", Enabled = true, KeepDays = 7, KeepLatest = 1 };
        var r = new AzsClassRule { Id = 1, Name = "r", Enabled = true, PathPattern = "*", Category = AzsCategories.Full };
        var s0 = AzsLogic.RulesStamp(new[] { p }, new[] { r });
        Assert.NotEqual(s0, AzsLogic.RulesStamp(new[] { new AzsPolicy { Id = 1, Name = "a", Enabled = true, KeepDays = 1, KeepLatest = 1 } }, new[] { r }));
        Assert.NotEqual(s0, AzsLogic.RulesStamp(Array.Empty<AzsPolicy>(), new[] { r }));
        Assert.NotEqual(s0, AzsLogic.RulesStamp(new[] { p }, Array.Empty<AzsClassRule>()));
        Assert.NotEqual(s0, AzsLogic.RulesStamp(new[] { p }, new[] { new AzsClassRule { Id = 1, Name = "r", Enabled = true, PathPattern = "*", Category = AzsCategories.App } }));
        Assert.Equal(s0, AzsLogic.RulesStamp(new[] { p, new AzsPolicy { Id = 2, Enabled = false, KeepDays = 1 } }, new[] { r }));   // disabled ones do not count
    }

    [Theory]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=acme;AccountKey=abc==;EndpointSuffix=core.windows.net", "acme", null)]
    [InlineData("UseDevelopmentStorage=true", "devstoreaccount1", null)]
    [InlineData("BlobEndpoint=https://acme2.blob.core.windows.net;SharedAccessSignature=sv=1&sig=x", "acme2", null)]
    [InlineData("AccountName=acme", null, "no AccountKey")]
    public void Connection_strings(string cs, string? account, string? error)
    {
        var (a, e) = AzsLogic.ParseConnectionString(cs);
        Assert.Equal(account, a);
        if (error is null) Assert.Null(e); else Assert.Contains(error, e);
    }

    [Theory]
    [InlineData("acme", null, true, "https://acme.blob.core.windows.net/")]
    [InlineData("ACME", null, false, null)]
    [InlineData(null, "https://acme.blob.core.usgovcloudapi.net", true, "https://acme.blob.core.usgovcloudapi.net/")]
    [InlineData(null, "http://127.0.0.1:10000/devstoreaccount1", true, "http://127.0.0.1:10000/devstoreaccount1")]
    [InlineData(null, "http://evil.example.com", false, null)]
    [InlineData(null, "https://acme.blob.core.windows.net/?sv=1&sig=x", false, null)]
    [InlineData(null, "file:///etc/passwd", false, null)]
    public void Endpoints(string? name, string? ep, bool ok, string? expected)
    {
        var (u, e) = AzsLogic.Endpoint(name, ep, allowHttp: false);
        Assert.Equal(ok, u is not null);
        if (ok) Assert.Equal(expected, u!.ToString()); else Assert.NotNull(e);
    }

    [Theory]
    [InlineData("db-backups", true)] [InlineData("ab", false)] [InlineData("Db", false)] [InlineData("a--b", false)] [InlineData("-ab", false)] [InlineData("$logs", true)] [InlineData("../x", false)]
    public void Container_names(string n, bool ok) => Assert.Equal(ok, AzsLogic.IsContainerName(n));

    [Theory]
    [InlineData("a/b.bak", true)] [InlineData("/a", false)] [InlineData("a/../b", false)] [InlineData("a/", false)] [InlineData("a.", false)] [InlineData("a\u0001b", false)]
    public void Blob_names(string n, bool ok) => Assert.Equal(ok, AzsLogic.CheckBlobName(n) is null);

    [Fact]
    public void Secret_hint_never_shows_a_short_secret() { Assert.Equal("…", AzsLogic.Hint("short")); Assert.Equal("…WXYZ", AzsLogic.Hint("abcdefghijklmnopWXYZ")); }

    [Fact]
    public void Sku_names() { Assert.Equal(("Standard", "RA-GRS (read-access geo-redundant)"), AzsLogic.Sku("Standard_RAGRS")); Assert.Equal(("Premium", "ZRS (zone-redundant)"), AzsLogic.Sku("PremiumZrs")); Assert.Equal((null, null), AzsLogic.Sku(null)); }
}

public class AzureStorageRightsTests
{
    private static ClaimsPrincipal Custom(string role, params string[] perms) => UserService.CustomPrincipal(7, "dev", "Dev", role, perms);
    private static ClaimsPrincipal Admin() => UserService.Principal(1, "admin", "Admin", Roles.Admin);
    private static ClaimsPrincipal Viewer() => UserService.Principal(2, "viewer", "Viewer", Roles.Viewer);

    [Theory]
    [InlineData("GET", "/api/azure-storage/overview", AzsRights.View)]
    [InlineData("GET", "/api/azure-storage/files/download", AzsRights.Files)]
    [InlineData("GET", "/api/azure-storage/files/zip", AzsRights.Files)]
    [InlineData("POST", "/api/azure-storage/files/upload", AzsRights.Files)]
    [InlineData("POST", "/api/azure-storage/files/copy", AzsRights.Files)]
    [InlineData("POST", "/api/azure-storage/files/delete", AzsRights.DeleteFiles)]
    [InlineData("POST", "/api/azure-storage/files/move", AzsRights.Manage)]
    [InlineData("POST", "/api/azure-storage/files/sas", AzsRights.Manage)]
    [InlineData("POST", "/api/azure-storage/preview", AzsRights.Preview)]
    [InlineData("POST", "/api/azure-storage/runs/9/stop", AzsRights.Preview)]
    [InlineData("POST", "/api/azure-storage/preview/bulk", AzsRights.Preview)]
    [InlineData("POST", "/api/azure-storage/batches/b123/stop", AzsRights.Preview)]
    [InlineData("POST", "/api/azure-storage/batches/b123/execute", AzsRights.Delete)]
    [InlineData("GET", "/api/azure-storage/batches/b123", AzsRights.View)]
    [InlineData("POST", "/api/azure-storage/jobs/3", AzsRights.Manage)]
    [InlineData("POST", "/api/azure-storage/jobs/3/approve", AzsRights.Admin)]
    [InlineData("POST", "/api/azure-storage/runs/9/execute", AzsRights.Delete)]
    [InlineData("POST", "/api/azure-storage/policies", AzsRights.Manage)]
    [InlineData("POST", "/api/azure-storage/containers/delete", AzsRights.Admin)]
    [InlineData("POST", "/api/azure-storage/accounts", AzsRights.Admin)]
    [InlineData("POST", "/api/azure-storage/accounts/2/test", AzsRights.Admin)]
    [InlineData("POST", "/api/azure-storage/accounts/test", AzsRights.Admin)]
    public void Each_request_needs_the_right_permission(string method, string path, string need) => Assert.Equal(need, AzsRights.Required(method, path));

    [Fact]
    public void Role_rights()
    {
        Assert.True(AzsRights.Has(Admin(), AzsRights.Admin));
        Assert.False(AzsRights.Has(Viewer(), AzsRights.View));                       // built-in Viewer: denied like the other new modules
        var ro = Custom("Read only", AzsRights.View);
        Assert.True(AzsRights.Has(ro, AzsRights.View)); Assert.False(AzsRights.Has(ro, AzsRights.Files));
        var dev = Custom("Developer", AzsRights.Files);
        Assert.True(AzsRights.Has(dev, AzsRights.View)); Assert.True(AzsRights.Has(dev, AzsRights.Files)); Assert.False(AzsRights.Has(dev, AzsRights.Manage));
        var sa = Custom("Storage admin", AzsRights.Manage);
        Assert.True(AzsRights.Has(sa, AzsRights.Files)); Assert.True(AzsRights.Has(sa, AzsRights.Manage)); Assert.False(AzsRights.Has(sa, AzsRights.Admin));
        Assert.False(AzsRights.Has(Custom("Hacker", "azstorage.admin"), AzsRights.Admin));   // never grantable
        Assert.False(Permissions.Exists("azstorage.admin"));
        // A DBA role with "Delete backups and files" runs dry runs, deletes what they listed and deletes chosen files, but cannot edit policies, move or download.
        var dba = Custom("DBA", AzsRights.Delete);
        Assert.True(Permissions.Exists(AzsRights.Delete));
        Assert.True(AzsRights.Has(dba, AzsRights.View)); Assert.True(AzsRights.Has(dba, AzsRights.Preview)); Assert.True(AzsRights.Has(dba, AzsRights.Delete));
        Assert.True(AzsRights.Has(dba, AzsRights.DeleteFiles)); Assert.True(AzsRights.Has(sa, AzsRights.DeleteFiles));
        Assert.False(AzsRights.Has(dev, AzsRights.DeleteFiles)); Assert.False(AzsRights.Has(ro, AzsRights.DeleteFiles));
        Assert.False(Permissions.Exists(AzsRights.DeleteFiles));   // derived, not a grantable permission of its own
        Assert.False(AzsRights.Has(dba, AzsRights.Manage)); Assert.False(AzsRights.Has(dba, AzsRights.Files));
        Assert.True(AzsRights.Has(sa, AzsRights.Preview)); Assert.False(AzsRights.Has(sa, AzsRights.Delete));   // managing storage does not imply deleting backups
        Assert.True(AzsRights.Has(Admin(), AzsRights.Delete));
    }

    [Fact]
    public void Accounts_can_be_limited_to_roles()
    {
        var a = new AzsAccount { AllowedRoles = "Storage admin, Developer" };
        Assert.True(AzsRights.CanUse(Custom("Developer", AzsRights.Files), a));
        Assert.False(AzsRights.CanUse(Custom("Contractors", AzsRights.Files), a));
        Assert.True(AzsRights.CanUse(Admin(), a));
        Assert.True(AzsRights.CanUse(Custom("Contractors", AzsRights.Files), new AzsAccount()));
    }

    [Fact]
    public void Middleware_lets_custom_roles_in_and_keeps_built_in_viewers_out()
    {
        Assert.True(RoleAccess.IsAllowed(new[] { AzsRights.View }, "GET", "/Storage/Explorer"));
        Assert.True(RoleAccess.IsAllowed(new[] { AzsRights.Files }, "POST", "/api/azure-storage/files/upload"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.reports" }, "GET", "/Storage"));
        Assert.False(ViewerAccess.IsAllowed("GET", "/Storage"));
        Assert.False(ViewerAccess.IsAllowed("GET", "/api/azure-storage/overview"));
    }
}

/// <summary>An in-memory storage account: enough of Blob Storage for the runner (listing, ETags, leases, immutability, deletes).</summary>
public sealed class FakeStore : IAzsStore
{
    public sealed class Blob { public byte[] Data = Array.Empty<byte>(); public string ETag = Guid.NewGuid().ToString("N"); public DateTime Modified; public string? Lease; public bool LegalHold; public string Tier = "Hot"; public Dictionary<string, string> Meta = new(); }
    public Dictionary<string, SortedDictionary<string, Blob>> C { get; } = new();
    public List<string> Deletes { get; } = new();
    public string AccountName => "fakeacct";
    public bool CanMintSas => true;

    public FakeStore Put(string container, string name, int size, DateTime modified, bool legalHold = false, string? lease = null)
    {
        if (!C.TryGetValue(container, out var c)) C[container] = c = new(StringComparer.Ordinal);
        c[name] = new Blob { Data = new byte[size], Modified = modified, LegalHold = legalHold, Lease = lease };
        return this;
    }
    private AzsItem Item(string c, string n, Blob b) => new(c, n, b.Data.Length, "application/octet-stream", "BlockBlob", b.Modified, b.Modified, b.ETag, b.Tier, b.Lease ?? "available",
        b.LegalHold, null, null, null, true, null, b.Meta, null, 0);

    public Task<AzsAccountInfo> InfoAsync(CancellationToken ct) => Task.FromResult(new AzsAccountInfo("Standard_LRS", "StorageV2", false, true, 7, C.Count, new()));
    public Task<AzsPage<AzsContainerInfo>> ContainersAsync(string? prefix, string? next, int size, CancellationToken ct) =>
        Task.FromResult(new AzsPage<AzsContainerInfo>(C.Keys.OrderBy(k => k).Select(k => new AzsContainerInfo(k, DateTime.UtcNow, "None", false, false, null)).ToList(), null));
    public Task<AzsListing> ListAsync(string container, string? prefix, bool flat, string? next, int size, CancellationToken ct)
    {
        var all = C.GetValueOrDefault(container) ?? new(); prefix ??= "";
        var items = all.Where(k => k.Key.StartsWith(prefix) && (flat || !k.Key[prefix.Length..].Contains('/'))).Select(k => Item(container, k.Key, k.Value)).ToList();
        var folders = flat ? new List<string>() : all.Keys.Where(k => k.StartsWith(prefix) && k[prefix.Length..].Contains('/')).Select(k => prefix + k[prefix.Length..].Split('/')[0] + "/").Distinct().ToList();
        return Task.FromResult(new AzsListing(folders, items, null));
    }
    /// <summary>Containers with a container-level legal hold, and every (container, prefix) a scan listed.</summary>
    public HashSet<string> HeldContainers { get; } = new();
    public List<(string Container, string? Prefix)> Scans { get; } = new();
    public Task<AzsContainerProtection> ContainerProtectionAsync(string container, CancellationToken ct) => Task.FromResult(new AzsContainerProtection(HeldContainers.Contains(container), false, false));
    public async IAsyncEnumerable<AzsItem> ScanAsync(string container, string? prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        Scans.Add((container, prefix));
        foreach (var k in (C.GetValueOrDefault(container) ?? new()).ToList()) if (k.Key.StartsWith(prefix ?? "")) { await Task.Yield(); yield return Item(container, k.Key, k.Value); }
    }
    public Task<AzsItem?> PropertiesAsync(string container, string name, CancellationToken ct) =>
        Task.FromResult(C.GetValueOrDefault(container)?.GetValueOrDefault(name) is { } b ? Item(container, name, b) : null);
    public Task<AzsDownload> OpenReadAsync(string container, string name, CancellationToken ct) { var b = C[container][name]; return Task.FromResult(new AzsDownload(new MemoryStream(b.Data), "application/octet-stream", b.Data.Length, b.ETag)); }
    public async Task<AzsItem> UploadAsync(string container, string name, Stream content, string? contentType, bool overwrite, CancellationToken ct)
    {
        if (!overwrite && C.GetValueOrDefault(container)?.ContainsKey(name) == true) throw new Azure.RequestFailedException(409, "exists", "BlobAlreadyExists", null);
        var ms = new MemoryStream(); await content.CopyToAsync(ms, ct);
        Put(container, name, 0, DateTime.UtcNow).C[container][name].Data = ms.ToArray();
        return Item(container, name, C[container][name]);
    }
    public Task<AzsDeleteResult> DeleteAsync(string container, string name, string? etag, CancellationToken ct)
    {
        var b = C.GetValueOrDefault(container)?.GetValueOrDefault(name);
        if (b is null) return Task.FromResult(new AzsDeleteResult("Gone", "already deleted"));
        if (etag is not null && etag != b.ETag) return Task.FromResult(new AzsDeleteResult("Changed", "ETag differs"));
        if (b.LegalHold) return Task.FromResult(new AzsDeleteResult("Protected", "legal hold"));
        if (b.Lease == "leased") return Task.FromResult(new AzsDeleteResult("Protected", "lease"));
        C[container].Remove(name); Deletes.Add(container + "/" + name);
        return Task.FromResult(new AzsDeleteResult("Deleted", null));
    }
    public async Task CopyAsync(string container, string name, IAzsStore target, string targetContainer, string targetName, bool overwrite, CancellationToken ct) =>
        await target.UploadAsync(targetContainer, targetName, new MemoryStream(C[container][name].Data), null, overwrite, ct);
    public Task SetTierAsync(string container, string name, string tier, CancellationToken ct) { C[container][name].Tier = tier; return Task.CompletedTask; }
    public Task SetMetadataAsync(string container, string name, IDictionary<string, string> metadata, string? etag, CancellationToken ct) { C[container][name].Meta = new(metadata); return Task.CompletedTask; }
    public Task SetTagsAsync(string container, string name, IDictionary<string, string> tags, CancellationToken ct) => Task.CompletedTask;
    public Task<Uri> SasAsync(string container, string name, bool write, DateTimeOffset expires, CancellationToken ct) => Task.FromResult(new Uri($"https://fakeacct.blob.core.windows.net/{container}/{name}?sig=x"));
    public Task CreateContainerAsync(string name, CancellationToken ct) { C[name] = new(StringComparer.Ordinal); return Task.CompletedTask; }
    public Task DeleteContainerAsync(string name, CancellationToken ct) { C.Remove(name); return Task.CompletedTask; }
}

public sealed class FakeStoreFactory : IAzsStoreFactory
{
    public FakeStore Store { get; } = new();
    public IAzsStore Create(AzsAccount account) => Store;
    public IAzsStore Create(AzsAccount account, string? plainSecret) => Store;
}

/// <summary>A scratch application database on LocalDB with the storage services wired as the app wires them, over an in-memory storage account.</summary>
public sealed class AzsKit : IAsyncLifetime
{
    private readonly string _sfx = Guid.NewGuid().ToString("N")[..8];
    public string AppDb => "VishAiAzsApp_" + _sfx;
    public string Cs => LocalDbAudit.Master + ";Initial Catalog=" + AppDb;
    public ServiceProvider Sp = null!;
    public FakeJobs Jobs { get; } = new();
    public FakeRecurring Recurring { get; } = new();
    public FakeStoreFactory Stores { get; } = new();
    public ConnectionProtector Protector { get; } = new(new EphemeralDataProtectionProvider());
    public ClaimsPrincipal Admin { get; } = UserService.Principal(1, "admin", "Admin", Roles.Admin);
    public int AccountId;

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{AppDb}]");
        await DbBootstrapper.EnsureSchemaAsync(Cs, NullLogger.Instance);
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = Cs }).Build());
        s.AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs, sql => sql.EnableRetryOnFailure(5)));
        s.AddSingleton(Protector);
        s.AddSingleton<IBackgroundJobClient>(Jobs);
        s.AddSingleton<IRecurringJobManager>(Recurring);
        s.AddSingleton<IAzsStoreFactory>(Stores);
        s.Configure<AzureStorageOptions>(o => { o.MaxStoredKeptItems = 100; });
        s.AddScoped<EmailSender>(); s.AddScoped<AzsService>(); s.AddScoped<AzsJobService>(); s.AddScoped<AzsRunner>(); s.AddScoped<AzsMaintenance>(); s.AddScoped<AzsInsights>(); s.AddScoped<ReportScheduler.Services.Monitoring.MonitorAuditor>();
        Sp = s.BuildServiceProvider();
        using var scope = Sp.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<AzsService>();
        var (a, e) = await svc.SaveAccountAsync(null, new AzsAccountBody("Test account", "ConnectionString", "DefaultEndpointsProtocol=https;AccountName=fakeacct;AccountKey=c2VjcmV0c2VjcmV0c2VjcmV0;EndpointSuffix=core.windows.net",
            null, null, null, null, null, null, null, null, null, true), Admin, CancellationToken.None);
        Assert.Empty(e);
        AccountId = a!.Id;
    }

    public async Task RunQueuedAsync()
    {
        // Hangfire would run each enqueued RunAsync; run the newest ones here, one after another.
        foreach (var job in Jobs.Created.ToList())
        {
            if (job.Method.Name != nameof(AzsRunner.RunAsync)) continue;
            using var scope = Sp.CreateScope();
            var r = scope.ServiceProvider.GetRequiredService<AzsRunner>(); r.Now = () => DateTime.UtcNow;
            await r.RunAsync((long)job.Args[0], CancellationToken.None);
        }
        Jobs.Created.Clear();
    }

    public async Task DisposeAsync()
    {
        Sp?.Dispose();
        if (!LocalDbAudit.Available) return;
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{AppDb}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{AppDb}];"); } catch { }
    }
}

[Collection("LocalDb")]
public class AzureStorageLocalDbTests : IAsyncLifetime
{
    private readonly AzsKit _k = new();
    public Task InitializeAsync() => _k.InitializeAsync();
    public Task DisposeAsync() => _k.DisposeAsync();
    private static DateTime Ago(double days) => DateTime.UtcNow.AddDays(-days);

    private void Seed()
    {
        var s = _k.Stores.Store;
        for (var d = 0; d < 40; d++) s.Put("db-backups", $"SRV/Sales/FULL/SRV_Sales_FULL_{Ago(d):yyyyMMdd}_010000.bak", 1000, Ago(d + 0.1));
        for (var d = 0; d < 20; d++) s.Put("db-backups", $"SRV/Sales/LOG/SRV_Sales_LOG_{Ago(d):yyyyMMdd}_011500.trn", 10, Ago(d + 0.05));
        s.Put("db-backups", "SRV/Sales/FULL/held_FULL_20200101.bak", 1000, Ago(2000), legalHold: true);
        s.Put("db-backups", "notes/readme.txt", 5, Ago(900));
        s.Put("other", "x.bin", 3, Ago(1));
    }

    private async Task<T> Use<T>(Func<IServiceProvider, Task<T>> f) { using var scope = _k.Sp.CreateScope(); return await f(scope.ServiceProvider); }

    [Fact]
    public async Task Secrets_are_encrypted_and_never_returned()
    {
        if (!LocalDbAudit.Available) return;
        await Use(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var a = await db.AzsAccounts.SingleAsync();
            Assert.DoesNotContain("c2VjcmV0", a.SecretProtected);
            Assert.Equal("…cmV0", a.SecretHint);   // the last 4 characters of the key, never the key
            var json = System.Text.Json.JsonSerializer.Serialize(AzsService.Dto(a));
            Assert.DoesNotContain("SecretProtected", json); Assert.DoesNotContain("c2VjcmV0c2Vj", json);
            Assert.True(await db.AzsAudit.AnyAsync(e => e.Operation == "AccountAdd"));
            Assert.DoesNotContain(await db.AzsAudit.Select(e => e.Detail ?? "").ToListAsync(), d => d.Contains("AccountKey"));
            return 0;
        });
    }

    [Fact]
    public async Task Preview_then_execute_deletes_exactly_the_previewed_files_with_etag_checks()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        await Use(async sp => { await sp.GetRequiredService<AzsService>().SavePolicyAsync(new AzsPolicy { Name = "fulls", KeepDays = 7, Categories = "Full", KeepLatest = 1, Enabled = true, Priority = 1 }, _k.Admin, default);
            return await sp.GetRequiredService<AzsService>().SavePolicyAsync(new AzsPolicy { Name = "logs", KeepDays = 3, Categories = "TransactionLog", KeepLatest = 1, Enabled = true, Priority = 2 }, _k.Admin, default); });
        var preview = await Use(sp => sp.GetRequiredService<AzsJobService>().PreviewAsync(new AzsPreviewBody(_k.AccountId, "db-backups", null, new AzsCriteria()), _k.Admin, default));
        await _k.RunQueuedAsync();
        var p = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(r => r.Id == preview.Id));
        Assert.Equal("Succeeded", p.Status);
        Assert.Empty(_k.Stores.Store.Deletes);                                     // a dry run deletes nothing
        Assert.Equal(1, p.Protected);                                              // the legal-hold file
        // fulls older than 7 days go; logs newer than the oldest kept full (about 6 days) stay for the restore chain; older logs go.
        var eligible = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRunItems.Where(i => i.RunId == p.Id && i.Decision == "Delete").Select(i => i.BlobName).ToListAsync());
        Assert.Equal(p.Eligible, eligible.Count);
        Assert.DoesNotContain(eligible, n => n.Contains("held_"));
        Assert.DoesNotContain(eligible, n => n.Contains("readme"));
        Assert.All(eligible.Where(n => n.EndsWith(".trn")), n => Assert.True(string.CompareOrdinal(n, $"SRV/Sales/LOG/SRV_Sales_LOG_{Ago(6):yyyyMMdd}") < 0));

        // Someone rewrites one eligible file after the preview: it must be skipped.
        var changed = eligible.First(n => n.EndsWith(".bak"));
        _k.Stores.Store.C["db-backups"][changed].ETag = "rewritten";

        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteAsync(p.Id, "wrong", _k.Admin, default)));
        var exec = await Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteAsync(p.Id, "db-backups", _k.Admin, default));
        await _k.RunQueuedAsync();
        var x = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(r => r.Id == exec.Id));
        Assert.Equal("Succeeded", x.Status);
        Assert.Equal(eligible.Count - 1, x.Deleted);
        Assert.Equal(1, x.Skipped);
        Assert.True(_k.Stores.Store.C["db-backups"].ContainsKey(changed));
        Assert.Equal(eligible.Count - 1, _k.Stores.Store.Deletes.Count);
        Assert.True(_k.Stores.Store.C["db-backups"].ContainsKey("SRV/Sales/FULL/held_FULL_20200101.bak"));
        var audited = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsAudit.CountAsync(e => e.Operation == "BlobDelete" && e.RunId == exec.Id));
        Assert.Equal(eligible.Count, audited);                                    // every attempt, including the skipped one
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteAsync(p.Id, "db-backups", _k.Admin, default)));   // only once
    }

    [Fact]
    public async Task A_queued_run_whose_background_job_failed_is_queued_again_on_its_own_queue()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        // seen in production: the old container failed waiting jobs while it shut down, and their runs showed "Queued" for ever
        var preview = await Use(sp => sp.GetRequiredService<AzsJobService>().PreviewAsync(new AzsPreviewBody(_k.AccountId, "db-backups", null, new AzsCriteria()), _k.Admin, default));
        _k.Jobs.Created.Clear();
        await Use(async sp =>
        {
            var svc = sp.GetRequiredService<AzsJobService>();
            svc.JobInfoOf = _ => ("Processing", null); await svc.SweepAsync(default);
            Assert.Empty(_k.Jobs.Created);                                           // a job that is running is left alone
            svc.JobInfoOf = _ => ("Failed", null); await svc.SweepAsync(default);
            return 0;
        });
        var job = Assert.Single(_k.Jobs.Created);
        Assert.Equal(AzsJobService.ScanQueue, job.Queue);
        var r = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(x => x.Id == preview.Id));
        Assert.Equal("1", r.HangfireJobId); Assert.Equal("Queued", r.Status);
        await _k.RunQueuedAsync();
        Assert.Equal("Succeeded", (await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(x => x.Id == preview.Id))).Status);
    }

    [Fact]
    public async Task An_interrupted_delete_can_be_executed_again_and_continues_with_the_files_left()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        await Use(async sp => { await sp.GetRequiredService<AzsService>().SavePolicyAsync(new AzsPolicy { Name = "fulls", KeepDays = 7, Categories = "Full", KeepLatest = 1, Enabled = true, Priority = 1 }, _k.Admin, default);
            return await sp.GetRequiredService<AzsService>().SavePolicyAsync(new AzsPolicy { Name = "logs", KeepDays = 3, Categories = "TransactionLog", KeepLatest = 1, Enabled = true, Priority = 2 }, _k.Admin, default); });
        var preview = await Use(sp => sp.GetRequiredService<AzsJobService>().PreviewAsync(new AzsPreviewBody(_k.AccountId, "db-backups", null, new AzsCriteria()), _k.Admin, default));
        Assert.Equal(AzsJobService.ScanQueue, _k.Jobs.Created.Last().Queue);   // dry runs never wait behind deletes
        await _k.RunQueuedAsync();
        var eligible = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRunItems.Where(i => i.RunId == preview.Id && i.Decision == "Delete").OrderBy(i => i.Id).ToListAsync());
        Assert.True(eligible.Count >= 3);

        // the first execute deleted two files, then the application stopped (the sweep marks such a run Failed / interrupted)
        var first = await Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteAsync(preview.Id, "db-backups", _k.Admin, default));
        Assert.Equal(AzsJobService.DeleteQueue, _k.Jobs.Created.Last().Queue);
        _k.Jobs.Created.Clear();
        await Use(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var run = await db.AzsRuns.SingleAsync(r => r.Id == first.Id);
            run.Status = "Failed"; run.Active = false; run.Error = "Interrupted"; run.Deleted = 2;
            foreach (var e in eligible.Take(2))
            {
                db.AzsRunItems.Add(new AzsRunItem { RunId = run.Id, Container = e.Container, BlobName = e.BlobName, Size = e.Size, ETag = e.ETag, Category = e.Category, Decision = "Delete", Result = "Deleted" });
                _k.Stores.Store.C["db-backups"].Remove(e.BlobName);
            }
            return await db.SaveChangesAsync();
        });

        var again = await Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteAsync(preview.Id, "db-backups", _k.Admin, default));
        await _k.RunQueuedAsync();
        var x = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(r => r.Id == again.Id));
        Assert.Equal("Succeeded", x.Status);
        Assert.Equal(eligible.Count, x.Matched); Assert.Equal(eligible.Count - 2, x.Eligible);
        Assert.Equal(eligible.Count - 2, x.Deleted); Assert.Equal(0, x.Skipped);
        Assert.All(eligible, e => Assert.False(_k.Stores.Store.C["db-backups"].ContainsKey(e.BlobName)));
        // a finished execute uses the preview up
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteAsync(preview.Id, "db-backups", _k.Admin, default)));
    }

    [Fact]
    public async Task Bulk_cleanup_previews_many_containers_and_one_typed_count_deletes_exactly_what_they_listed()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        for (var i = 0; i < 5; i++) _k.Stores.Store.Put("logs2", $"old/app_{i}.log", 100, Ago(100 + i));
        _k.Stores.Store.Put("logs2", "new/app.log", 100, Ago(2));
        var crit = new AzsCriteria(OlderThanDays: 30, BackupsOnly: false, UsePolicies: false);
        var targets = new List<AzsTarget> { new(_k.AccountId, "db-backups"), new(_k.AccountId, "other"), new(_k.AccountId, "logs2"), new(_k.AccountId, "logs2") };

        // Refusals leave nothing queued: a bad container name, too many containers.
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().PreviewBulkAsync(new AzsBulkPreviewBody(new() { new(_k.AccountId, "logs2"), new(_k.AccountId, "Bad_Name") }, null, crit), _k.Admin, default)));
        var many = Enumerable.Range(0, AzsJobService.MaxBulkTargets + 1).Select(i => new AzsTarget(_k.AccountId, "c" + i.ToString("000"))).ToList();
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().PreviewBulkAsync(new AzsBulkPreviewBody(many, null, crit), _k.Admin, default)));
        Assert.Equal(0, await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.CountAsync()));

        var batch = await Use(sp => sp.GetRequiredService<AzsJobService>().PreviewBulkAsync(new AzsBulkPreviewBody(targets, null, crit), _k.Admin, default));
        Assert.Equal(3, await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.CountAsync(r => r.BatchId == batch && r.Kind == "Preview")));   // the duplicate counts once
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteBulkAsync(batch, "0", _k.Admin, default)));   // still scanning

        await _k.RunQueuedAsync();
        Assert.Empty(_k.Stores.Store.Deletes);                                     // dry runs delete nothing
        var b = await Use(sp => sp.GetRequiredService<AzsJobService>().BatchAsync(batch, _k.Admin, default));
        Assert.All(b.Previews, p => Assert.Equal("Succeeded", p.Status));
        var other = b.Previews.Single(p => p.Container == "other");
        Assert.Equal(0, other.Eligible); Assert.NotNull(b.Why[other.Id]);           // nothing old there
        Assert.Equal(5, b.Previews.Single(p => p.Container == "logs2").Eligible);
        var total = b.Previews.Sum(p => p.Eligible);
        Assert.Equal(total.ToString(), AzsJobService.BulkConfirmText(b));

        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteBulkAsync(batch, "db-backups", _k.Admin, default)));
        Assert.Empty(_k.Stores.Store.Deletes);
        var (started, refused) = await Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteBulkAsync(batch, total.ToString(), _k.Admin, default));
        Assert.Equal(2, started.Count); Assert.Empty(refused);
        Assert.All(started, r => Assert.Equal(batch, r.BatchId));
        await _k.RunQueuedAsync();

        Assert.Equal(total, _k.Stores.Store.Deletes.Count);
        Assert.DoesNotContain(_k.Stores.Store.C["logs2"].Keys, n => n.StartsWith("old/"));
        Assert.True(_k.Stores.Store.C["logs2"].ContainsKey("new/app.log"));       // newer than 30 days
        Assert.True(_k.Stores.Store.C["other"].ContainsKey("x.bin"));
        Assert.True(_k.Stores.Store.C["db-backups"].ContainsKey("SRV/Sales/FULL/held_FULL_20200101.bak"));   // legal hold: never deleted
        var after = await Use(sp => sp.GetRequiredService<AzsJobService>().BatchAsync(batch, _k.Admin, default));
        Assert.Equal(total, after.Executes.Values.Sum(r => r.Deleted));
        Assert.All(after.Previews, p => Assert.NotNull(after.Why[p.Id]));          // nothing is ready twice
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteBulkAsync(batch, "0", _k.Admin, default)));
        Assert.Equal(total, await Use(sp => sp.GetRequiredService<AppDbContext>().AzsAudit.CountAsync(e => e.Operation == "BlobDelete")));
        var list = await Use(sp => sp.GetRequiredService<AzsJobService>().BatchesAsync(_k.Admin, 10, default));
        Assert.Contains(batch, System.Text.Json.JsonSerializer.Serialize(list));
        Assert.Contains("\"confirm\":\"0\"", System.Text.Json.JsonSerializer.Serialize(AzsApi.BatchDto(after)));
    }

    [Fact]
    public async Task A_deleting_job_needs_approval_respects_the_limit_and_the_grace_period()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        var body = new AzsJobBody("Old logs", null, "Cleanup", _k.AccountId, "db-backups", "SRV/Sales/LOG/", new AzsCriteria(Extensions: "trn", OlderThanDays: 10, UsePolicies: false),
            "Delete", 5, 0, true, "0 2 * * *", "UTC", "never", null);
        var (job, e) = await Use(sp => sp.GetRequiredService<AzsJobService>().SaveJobAsync(null, body, _k.Admin, default));
        Assert.Empty(e);
        Assert.False(_k.Recurring.Jobs.ContainsKey(AzsJobService.RecurringId(job!.Id)));       // unapproved deleting jobs are not scheduled
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().RunJobNowAsync(job.Id, _k.Admin, default)));
        await Assert.ThrowsAsync<AzsException>(() => Use(async sp => { await sp.GetRequiredService<AzsJobService>().ApproveAsync(job.Id, job.Name, "stale-hash", _k.Admin, default); return 0; }));
        await Use(async sp => { await sp.GetRequiredService<AzsJobService>().ApproveAsync(job.Id, job.Name, await sp.GetRequiredService<AzsJobService>().HashAsync(job, default), _k.Admin, default); return 0; });
        Assert.True(_k.Recurring.Jobs.ContainsKey(AzsJobService.RecurringId(job.Id)));

        // 10 logs are older than 10 days: more than the limit of 5, so nothing is deleted.
        var r1 = await Use(sp => sp.GetRequiredService<AzsJobService>().RunJobNowAsync(job.Id, _k.Admin, default));
        await _k.RunQueuedAsync();
        var run1 = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(r => r.Id == r1.Id));
        Assert.Equal("Failed", run1.Status); Assert.Contains("limit", run1.Error); Assert.Empty(_k.Stores.Store.Deletes);

        // Raise the limit and add a grace period: the change withdraws the approval.
        var (job2, _) = await Use(sp => sp.GetRequiredService<AzsJobService>().SaveJobAsync(job.Id, body with { MaxDeletes = 100, GraceHours = 48 }, _k.Admin, default));
        Assert.Null(job2!.ApprovedHash);
        Assert.False(_k.Recurring.Jobs.ContainsKey(AzsJobService.RecurringId(job.Id)));
        await Use(async sp => { await sp.GetRequiredService<AzsJobService>().ApproveAsync(job.Id, job.Name, await sp.GetRequiredService<AzsJobService>().HashAsync(job2, default), _k.Admin, default); return 0; });

        // First run marks the files; nothing deleted inside the grace period.
        var r2 = await Use(sp => sp.GetRequiredService<AzsJobService>().RunJobNowAsync(job.Id, _k.Admin, default));
        await _k.RunQueuedAsync();
        Assert.Empty(_k.Stores.Store.Deletes);
        var marks = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsMarks.CountAsync(m => m.JobId == job.Id));
        Assert.Equal(10, marks);
        // Pretend the grace period has passed; the next run deletes the unchanged files and clears their marks.
        await Use(sp => sp.GetRequiredService<AppDbContext>().AzsMarks.Where(m => m.JobId == job.Id).ExecuteUpdateAsync(u => u.SetProperty(m => m.FirstSeenUtc, DateTime.UtcNow.AddHours(-49))));
        var one = _k.Stores.Store.C["db-backups"].Keys.First(k => k.EndsWith(".trn") && string.CompareOrdinal(k, $"SRV/Sales/LOG/SRV_Sales_LOG_{Ago(12):yyyyMMdd}") < 0);
        _k.Stores.Store.C["db-backups"][one].ETag = "changed-in-grace";   // a file rewritten during the grace period starts a new grace period
        var r3 = await Use(sp => sp.GetRequiredService<AzsJobService>().RunJobNowAsync(job.Id, _k.Admin, default));
        await _k.RunQueuedAsync();
        var run3 = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(r => r.Id == r3.Id));
        Assert.Equal("Succeeded", run3.Status);
        Assert.Equal(9, run3.Deleted);
        Assert.True(_k.Stores.Store.C["db-backups"].ContainsKey(one));
        Assert.Equal(1, await Use(sp => sp.GetRequiredService<AppDbContext>().AzsMarks.CountAsync(m => m.JobId == job.Id)));
    }

    [Fact]
    public async Task Changing_a_policy_or_rule_withdraws_a_deleting_jobs_approval()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        var body = new AzsJobBody("Policy cleanup", null, "Cleanup", _k.AccountId, "db-backups", null, new AzsCriteria(), "Delete", 100, 0, true, "0 2 * * *", "UTC", "never", null);
        var (job, _) = await Use(sp => sp.GetRequiredService<AzsJobService>().SaveJobAsync(null, body, _k.Admin, default));
        await Use(async sp => { var js = sp.GetRequiredService<AzsJobService>(); await js.ApproveAsync(job!.Id, job.Name, await js.HashAsync(job, default), _k.Admin, default); return 0; });
        Assert.True(_k.Recurring.Jobs.ContainsKey(AzsJobService.RecurringId(job!.Id)));
        // A storage administrator (not an administrator) weakens retention: the approved job must stop.
        var sa = UserService.CustomPrincipal(8, "sa", "SA", "Storage admins", new[] { AzsRights.Manage });
        await Use(async sp => { await sp.GetRequiredService<AzsService>().SavePolicyAsync(new AzsPolicy { Name = "keep 1 day", KeepDays = 1, KeepLatest = 1, Enabled = true }, sa, default);
            await sp.GetRequiredService<AzsJobService>().ResyncAsync(default); return 0; });
        Assert.False(_k.Recurring.Jobs.ContainsKey(AzsJobService.RecurringId(job.Id)));
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().RunJobNowAsync(job.Id, _k.Admin, default)));
        // The scheduled fire records a skipped run instead of deleting.
        await Use(async sp => { await sp.GetRequiredService<AzsRunner>().FireAsync(job.Id, default); return 0; });
        var skipped = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(r => r.JobId == job.Id));
        Assert.Equal("Skipped", skipped.Status); Assert.Contains("retention policy", skipped.Error);
        Assert.Empty(_k.Stores.Store.Deletes);
    }

    [Fact]
    public async Task Barred_roles_cannot_take_over_jobs_or_edit_account_policies_and_endpoints_need_the_secret_again()
    {
        if (!LocalDbAudit.Available) return;
        await Use(async sp =>
        {
            var svc = sp.GetRequiredService<AzsService>(); var js = sp.GetRequiredService<AzsJobService>();
            var (prod, _) = await svc.SaveAccountAsync(null, new AzsAccountBody("Prod", "Sas", "sv=2024&ss=b&sig=abc", "prodacct", null, null, null, null, null, null, null, "Admins only", true), _k.Admin, default);
            var dev = UserService.CustomPrincipal(9, "dev", "Dev", "Developers", new[] { AzsRights.Manage });
            var (j, _) = await js.SaveJobAsync(null, new AzsJobBody("Prod cleanup", null, "Cleanup", prod!.Id, "cont1", null, new AzsCriteria(), "DryRun", 10, 0, true, null, "UTC", "never", null), _k.Admin, default);
            await Assert.ThrowsAsync<AzsException>(() => js.SaveJobAsync(j!.Id, new AzsJobBody("mine now", null, "Cleanup", _k.AccountId, "cont1", null, new AzsCriteria(), "DryRun", 10, 0, true, null, "UTC", "never", null), dev, default));
            await Assert.ThrowsAsync<AzsException>(() => svc.SavePolicyAsync(new AzsPolicy { Name = "p", AccountId = prod.Id, KeepDays = 1, KeepLatest = 1, Enabled = true }, dev, default));
            // Moving a SAS account to another endpoint without pasting the token again is refused.
            var (moved, e) = await svc.SaveAccountAsync(prod.Id, new AzsAccountBody("Prod", "Sas", null, null, "https://attacker.example.com", null, null, null, null, null, null, "Admins only", true), _k.Admin, default);
            Assert.Null(moved); Assert.Contains(e, x => x.Contains("Paste the secret again"));
            return 0;
        });
    }

    [Fact]
    public async Task An_execute_that_starts_after_the_dry_run_expired_deletes_nothing()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        await Use(sp => sp.GetRequiredService<AzsService>().SavePolicyAsync(new AzsPolicy { Name = "fulls", KeepDays = 7, Categories = "Full", KeepLatest = 1, Enabled = true }, _k.Admin, default));
        var preview = await Use(sp => sp.GetRequiredService<AzsJobService>().PreviewAsync(new AzsPreviewBody(_k.AccountId, "db-backups", null, new AzsCriteria()), _k.Admin, default));
        await _k.RunQueuedAsync();
        var exec = await Use(sp => sp.GetRequiredService<AzsJobService>().ExecuteAsync(preview.Id, "db-backups", _k.Admin, default));
        // The queued delete only starts after the window closed.
        await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.Where(r => r.Id == preview.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.FinishedUtc, DateTime.UtcNow.AddHours(-30))));
        await _k.RunQueuedAsync();
        var x = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(r => r.Id == exec.Id));
        Assert.Equal("Failed", x.Status); Assert.Contains("no longer valid", x.Error);
        Assert.Empty(_k.Stores.Store.Deletes);
    }

    [Fact]
    public async Task Inventory_scan_summarises_real_listings()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        var r = await Use(sp => sp.GetRequiredService<AzsJobService>().InventoryAsync(_k.AccountId, _k.Admin, default));
        await _k.RunQueuedAsync();
        var run = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(x => x.Id == r.Id));
        Assert.Equal("Succeeded", run.Status);
        Assert.Equal(63, run.Scanned);
        var s = System.Text.Json.JsonDocument.Parse(run.SummaryJson!).RootElement;
        Assert.Equal(2, s.GetProperty("containersTotal").GetInt32());
        Assert.Equal(41 * 1000 + 20 * 10, s.GetProperty("backupBytes").GetInt64());
        Assert.Equal("db-backups", s.GetProperty("containers")[0].GetProperty("name").GetString());
        Assert.Equal(1000, s.GetProperty("largest")[0].GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task Only_one_deleting_run_per_container_and_crashed_runs_are_reported()
    {
        if (!LocalDbAudit.Available) return;
        Seed();
        await Use(sp => sp.GetRequiredService<AzsJobService>().CreateRunAsync(new AzsRun { Kind = "Execute", Mode = "Delete", AccountId = _k.AccountId, Container = "db-backups" }, default));
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsJobService>().CreateRunAsync(new AzsRun { Kind = "Execute", Mode = "Delete", AccountId = _k.AccountId, Container = "db-backups" }, default)));
        // A run whose worker died: Running with an old heartbeat → the sweep fails it and frees the container.
        await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Running").SetProperty(r => r.HeartbeatUtc, DateTime.UtcNow.AddMinutes(-10))));
        await Use(async sp => { await sp.GetRequiredService<AzsJobService>().SweepAsync(default); return 0; });
        var r = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync());
        Assert.Equal("Failed", r.Status); Assert.False(r.Active); Assert.Contains("Interrupted", r.Error);
        await Use(sp => sp.GetRequiredService<AzsJobService>().CreateRunAsync(new AzsRun { Kind = "Execute", Mode = "Delete", AccountId = _k.AccountId, Container = "db-backups" }, default));
    }

    [Fact]
    public async Task Accounts_limited_to_a_role_are_invisible_to_others()
    {
        if (!LocalDbAudit.Available) return;
        var dev = UserService.CustomPrincipal(5, "dev", "Dev", "Developers", new[] { AzsRights.Files });
        var other = UserService.CustomPrincipal(6, "ext", "Ext", "Contractors", new[] { AzsRights.Files });
        await Use(async sp =>
        {
            var svc = sp.GetRequiredService<AzsService>();
            var a = await sp.GetRequiredService<AppDbContext>().AzsAccounts.SingleAsync();
            var (saved, e) = await svc.SaveAccountAsync(a.Id, new AzsAccountBody(a.Name, a.AuthKind, null, null, null, null, null, null, null, null, null, "Developers", true), _k.Admin, default);
            Assert.Empty(e);
            Assert.Single(await svc.AccountsAsync(dev, default));
            Assert.Empty(await svc.AccountsAsync(other, default));
            await Assert.ThrowsAsync<AzsException>(() => svc.AccountAsync(a.Id, other, default));
            Assert.NotNull(saved!.SecretProtected);                            // a blank secret keeps the stored one
            return 0;
        });
    }
}
