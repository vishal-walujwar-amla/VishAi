using ReportScheduler.Pages.Backups;
using ReportScheduler.Services;

namespace ReportScheduler.Tests;

public class BackupHelperTests
{
    [Theory]
    [InlineData("sales", "Sales DB", "bak", "sales/Sales_DB_20260101_020304.bak")]
    [InlineData("/sales/", "x", "bacpac", "sales/x_20260101_020304.bacpac")]
    [InlineData(null, "x", "bak", "x_20260101_020304.bak")]
    [InlineData("  ", "x", "bak", "x_20260101_020304.bak")]
    [InlineData("a/b", "../evil", "bak", "a/b/evil_20260101_020304.bak")]
    public void Blob_names_are_safe_and_stable(string? folder, string db, string ext, string expected) =>
        Assert.Equal(expected, BackupJob.BuildBlobName(folder, db, new DateTime(2026, 1, 1, 2, 3, 4), ext));

    [Theory]
    [InlineData("tcp:myserver.database.windows.net,1433", "myserver")]
    [InlineData("myserver.database.windows.net", "myserver")]
    [InlineData("TCP:Srv1.database.windows.net", "Srv1")]
    [InlineData("localhost", "localhost")]
    public void Server_name_is_extracted(string dataSource, string expected) =>
        Assert.Equal(expected, BackupJob.ServerName(dataSource));

    [Fact]
    public void Storage_key_is_parsed() =>
        Assert.Equal("abc==", BackupJob.StorageKey("DefaultEndpointsProtocol=https;AccountName=a;AccountKey=abc==;EndpointSuffix=core.windows.net"));

    [Fact]
    public void Storage_key_missing_returns_null() => Assert.Null(BackupJob.StorageKey("AccountName=a;SharedAccessSignature=sv=1"));

    [Theory]
    [InlineData(0, "0 B")] [InlineData(1023, "1023 B")] [InlineData(1024, "1 KB")]
    [InlineData(5L * 1024 * 1024 * 1024, "5 GB")] [InlineData(1536, "1.5 KB")]
    public void Sizes_are_human_readable(long bytes, string expected) => Assert.Equal(expected, BackupJob.FormatSize(bytes));

    [Fact]
    public void Subject_tokens_are_replaced() =>
        Assert.Equal("Nightly | Sales | 05 Feb 2026 | 05 Feb 2026 03:04",
            BackupJob.ApplyTokens("{JobName} | {Database} | {Date} | {datetime}", "Nightly", "Sales", new DateTime(2026, 2, 5, 3, 4, 0)));

    [Fact]
    public void Backup_sql_escapes_quotes_and_brackets()
    {
        var sql = BackupJob.BuildBackupSql("https://a.blob.core.windows.net/it's", "sv=1&sig=a'b", "we]ird", "https://a.blob.core.windows.net/c/x.bak");
        Assert.Contains("COPY_ONLY", sql);
        Assert.Contains("[we]]ird]", sql);
        Assert.Contains("SECRET = 'sv=1&sig=a''b'", sql);
        Assert.Contains("N'https://a.blob.core.windows.net/it''s'", sql);
        Assert.Contains("TO URL = N'https://a.blob.core.windows.net/c/x.bak'", sql);
        Assert.Contains("DROP CREDENTIAL", sql);
    }

    [Theory]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=a;AccountKey=YWJj;EndpointSuffix=core.windows.net", true)]
    [InlineData("UseDevelopmentStorage=true", false)]       // no AccountKey in the string: links could not be created
    [InlineData("Fake-Pass@123", false)]                          // e.g. a browser auto-filled password
    [InlineData("DefaultEndpointsProtocol=https;AccountName=a;EndpointSuffix=core.windows.net", false)]
    [InlineData("https://a.blob.core.windows.net/?sv=2022&sig=x&se=2030-01-01&sp=rw&SharedAccessSignature=1", false)]
    public void Storage_connection_strings_are_validated(string conn, bool ok) =>
        Assert.Equal(ok, SettingsModel.StorageConnectionError(conn) is null);
}

public class ScheduleHelperTests
{
    [Theory]
    [InlineData("0 2 * * *")] [InlineData("0 1 * * 0")] [InlineData("0 */6 * * *")] [InlineData("0 3 1 * *")] [InlineData("*/5 * * * * *")]
    public void Valid_cron_is_accepted(string cron) => Assert.True(CronHelper.TryValidate(cron, out _));

    [Theory]
    [InlineData("")] [InlineData("nonsense")] [InlineData("61 * * * *")] [InlineData("* * *")]
    public void Invalid_cron_is_rejected(string cron)
    {
        Assert.False(CronHelper.TryValidate(cron, out var err));
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void Next_runs_are_in_the_future_and_ordered()
    {
        var runs = CronHelper.NextRuns("0 2 * * *", "UTC", 3);
        Assert.Equal(3, runs.Count);
        Assert.True(runs[0] < runs[1] && runs[1] < runs[2]);
        Assert.All(runs, r => Assert.Equal(2, r.Hour));
    }

    [Fact]
    public void Presets_are_all_valid() => Assert.All(CronHelper.Presets, p => Assert.True(CronHelper.TryValidate(p.Cron, out _), p.Label));

    [Theory]
    [InlineData("India Standard Time")] [InlineData("Asia/Kolkata")] [InlineData("UTC")]
    public void Time_zones_resolve_with_windows_or_iana_ids(string id) => Assert.True(TimeZoneHelper.IsValid(id));

    [Fact]
    public void Unknown_time_zone_is_invalid() => Assert.False(TimeZoneHelper.IsValid("Mars/Olympus"));

    [Fact]
    public void Email_lists_split_dedupe_and_validate()
    {
        Assert.Equal(new[] { "a@x.com", "b@x.com" }, EmailListHelper.Split("a@x.com; b@x.com,\nA@x.com"));
        Assert.Empty(EmailListHelper.Invalid("a@x.com; b@y.org"));
        Assert.Equal(new[] { "nope" }, EmailListHelper.Invalid("a@x.com; nope"));
        Assert.Empty(EmailListHelper.Split(null));
    }
}

public class SqlSafetyTests
{
    [Theory]
    [InlineData("SELECT * FROM dbo.T")]
    [InlineData("EXEC dbo.usp_Report @Days = 1")]
    [InlineData("SELECT 'DROP TABLE x' AS s -- DELETE FROM y")]
    [InlineData("SELECT [Update] FROM dbo.T")]
    public void Read_only_queries_are_allowed(string sql) => SqlSafety.EnsureAllowed(sql, null);

    [Theory]
    [InlineData("DELETE FROM dbo.T")]
    [InlineData("select 1; drop table dbo.T")]
    [InlineData("UPDATE dbo.T SET a = 1")]
    [InlineData("TRUNCATE TABLE dbo.T")]
    public void Write_statements_are_blocked(string sql) => Assert.Throws<ReportQueryBlockedException>(() => SqlSafety.EnsureAllowed(sql, null));
}
