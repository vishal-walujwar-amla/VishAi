using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Tests;

/// <summary>End-to-end backup job tests: BACPAC export → blob verified → email with download link, against in-process fakes.</summary>
public class BackupFlowTests : IDisposable
{
    private readonly FakeAzure _azure = new();
    private readonly FakeSmtp _smtp = new();
    private readonly AppDbContext _db;
    private readonly DbContextOptions<AppDbContext> _dbOptions;
    private readonly ConnectionProtector _protector = new(new EphemeralDataProtectionProvider());

    public BackupFlowTests()
    {
        _dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new AppDbContext(_dbOptions);
    }

    public void Dispose() { _azure.Dispose(); _smtp.Dispose(); _db.Dispose(); }

    private BackupJob NewJob() => new(_db, _protector,
        new EmailSender(_db, _protector, NullLogger<EmailSender>.Instance), new FakeSqlRunner(_azure),
        Options.Create(new BackupOptions { ArmEndpoint = _azure.Root, LoginEndpoint = _azure.Root, PollSeconds = 0.1, ProbeDatabaseSize = false }),
        NullLogger<BackupJob>.Instance);

    private async Task<int> SeedAsync(bool storage = true, bool arm = true, string? failureEmail = null, string folder = "sales")
    {
        _db.SmtpConfigurations.Add(new SmtpConfiguration
        {
            Id = 1, Provider = "Smtp", Host = "127.0.0.1", Port = _smtp.Port, Security = "None",
            FromAddress = "noreply@vishai.test", FromName = "VishAi", FailureNotificationEmail = failureEmail
        });
        _db.TargetDatabases.Add(new TargetDatabase
        {
            Id = 1, Name = "Sales",
            ConnectionStringProtected = _protector.Protect("Server=tcp:myserver.database.windows.net,1433;Database=salesdb;User ID=sqladmin;Password=p@ss;Encrypt=True;")
        });
        if (storage)
            _db.BackupStorageAccounts.Add(new BackupStorageAccount
            {
                Id = 1, Name = "Primary", ConnectionProtected = _protector.Protect(_azure.StorageConnection),
                Container = _azure.Container, LinkExpiryHours = 48
            });
        _db.BackupSettings.Add(new BackupSettings
        {
            Id = 1, Container = "unused",
            TenantId = arm ? "tenant-1" : null, ClientId = arm ? "client-1" : null,
            ClientSecretProtected = arm ? _protector.Protect("s3cret") : null,
            SubscriptionId = arm ? "sub-1" : null, ResourceGroup = arm ? "rg-1" : null
        });
        var job = new BackupJobDefinition
        {
            Name = "Nightly Sales", TargetDatabaseId = 1, Mode = BackupModes.Bacpac, BlobFolder = folder,
            CronExpression = "0 2 * * *", TimeZoneId = "UTC", Recipients = "dba@company.test; ops@company.test",
            Cc = "boss@company.test", Subject = "Backup of {Database} ({JobName}) {Date}"
        };
        _db.BackupJobs.Add(job);
        await _db.SaveChangesAsync();
        return job.Id;
    }

    private MimeMessage Mail(int index = 0)
    {
        var raw = _smtp.Messages.ToArray()[index].Data;
        return MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(raw)));
    }

    [Fact]
    public async Task Bacpac_backup_writes_blob_and_emails_download_link()
    {
        var id = await SeedAsync();
        await NewJob().RunAsync(id, "manual:qa", CancellationToken.None);

        var run = await _db.BackupRuns.SingleAsync();
        Assert.Equal("Success", run.Status);
        Assert.Null(run.Error);
        Assert.Equal(4096, run.SizeBytes);
        Assert.Matches(@"^sales/salesdb_\d{8}_\d{6}\.bacpac$", run.BlobName);
        Assert.Contains($"db-backups/{run.BlobName}", _azure.Blobs.Keys);
        Assert.Equal("Success", (await _db.BackupJobs.SingleAsync()).LastStatus);

        // ARM request was built from the saved settings and the target connection string
        var url = Assert.Single(_azure.ExportUrls);
        Assert.Contains("/subscriptions/sub-1/resourceGroups/rg-1/providers/Microsoft.Sql/servers/myserver/databases/salesdb/export", url);
        Assert.Contains("api-version=", url);
        Assert.Equal("Bearer tok-123", Assert.Single(_azure.AuthHeaders));
        var body = System.Text.Json.JsonDocument.Parse(Assert.Single(_azure.ExportBodies)).RootElement;
        Assert.Equal("sqladmin", body.GetProperty("administratorLogin").GetString());
        Assert.Equal("p@ss", body.GetProperty("administratorLoginPassword").GetString());
        Assert.Equal("StorageAccessKey", body.GetProperty("storageKeyType").GetString());
        Assert.EndsWith(run.BlobName!, body.GetProperty("storageUri").GetString());

        // Exactly one email, to everyone, with a working-looking SAS download link for THIS blob
        var msg = Assert.Single(_smtp.Messages);
        Assert.Equal(3, msg.To.Count);   // 2 To + 1 Cc
        var mime = Mail();
        Assert.Contains("salesdb", mime.Subject);
        Assert.Contains("Nightly Sales", mime.Subject);
        Assert.Single(mime.Cc);
        var html = mime.HtmlBody;
        Assert.Contains("Download backup", html);
        var href = System.Text.RegularExpressions.Regex.Match(html, "href=\"([^\"]+)\"").Groups[1].Value.Replace("&amp;", "&");
        Assert.StartsWith($"{_azure.BlobEndpoint}/db-backups/{run.BlobName}?", href);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(href).Query);
        Assert.Equal("r", query["sp"]);               // read-only
        Assert.False(string.IsNullOrEmpty(query["sig"]));
        var expiry = DateTimeOffset.Parse(query["se"]!);
        Assert.InRange((expiry - DateTimeOffset.UtcNow).TotalHours, 47, 48.1);   // LinkExpiryHours = 48
        Assert.Contains("4 KB", html);
        Assert.Empty(mime.Attachments);                // link, never a multi-GB attachment
    }

    [Fact]
    public async Task Failed_export_is_recorded_and_failure_alert_is_sent()
    {
        _azure.Outcome = "Failed";
        var id = await SeedAsync(failureEmail: "alerts@company.test");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "schedule", CancellationToken.None));
        Assert.Contains("Export blew up", ex.Message);

        var run = await _db.BackupRuns.SingleAsync();
        Assert.Equal("Failed", run.Status);
        Assert.Contains("Export blew up", run.Error);
        Assert.StartsWith("Failed during:", run.Phase);
        Assert.Contains("Azure is exporting", run.Phase);
        Assert.Null(run.BlobName);
        Assert.Equal("Failed", (await _db.BackupJobs.SingleAsync()).LastStatus);

        var msg = Assert.Single(_smtp.Messages);      // only the alert, no "download" mail
        Assert.Contains("alerts@company.test", msg.To[0]);
        Assert.Contains("[BACKUP FAILED]", Mail().Subject);
    }

    [Fact]
    public async Task Rejected_export_request_surfaces_azure_error()
    {
        _azure.Outcome = "RejectExport";
        var id = await SeedAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Contains("403", ex.Message);
        Assert.Contains("AuthorizationFailed", ex.Message);
        Assert.Equal("Failed", (await _db.BackupRuns.SingleAsync()).Status);
        Assert.Empty(_smtp.Messages);
    }

    [Fact]
    public async Task Missing_storage_settings_fail_with_a_clear_message()
    {
        var id = await SeedAsync(storage: false);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Contains("storage", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Failed", (await _db.BackupRuns.SingleAsync()).Status);
    }

    [Fact]
    public async Task Missing_azure_credentials_fail_with_a_clear_message()
    {
        var id = await SeedAsync(arm: false);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Contains("tenant", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_azure.ExportUrls);
    }

    [Fact]
    public async Task Entra_only_connection_string_is_rejected_for_bacpac()
    {
        var id = await SeedAsync();
        var t = await _db.TargetDatabases.SingleAsync();
        t.ConnectionStringProtected = _protector.Protect("Server=tcp:myserver.database.windows.net,1433;Database=salesdb;Authentication=Active Directory Default;");
        await _db.SaveChangesAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Contains("SQL login", ex.Message);
    }

    [Fact]
    public async Task Scheduled_run_of_a_paused_job_is_skipped_but_manual_run_works()
    {
        var id = await SeedAsync();
        var job = await _db.BackupJobs.SingleAsync(); job.IsEnabled = false; await _db.SaveChangesAsync();

        await NewJob().RunAsync(id, "schedule", CancellationToken.None);
        Assert.Empty(_db.BackupRuns);
        Assert.Empty(_smtp.Messages);

        await NewJob().RunAsync(id, "manual:qa", CancellationToken.None);
        Assert.Equal("Success", (await _db.BackupRuns.SingleAsync()).Status);
    }

    [Fact]
    public async Task Deleted_job_is_skipped_quietly()
    {
        await NewJob().RunAsync(999, "schedule", CancellationToken.None);
        Assert.Empty(_db.BackupRuns);
    }

    [Fact]
    public async Task Inactive_target_database_fails()
    {
        var id = await SeedAsync();
        (await _db.TargetDatabases.SingleAsync()).IsActive = false; await _db.SaveChangesAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Contains("inactive", ex.Message);
    }

    [Fact]
    public async Task Storage_test_succeeds_against_reachable_storage_and_fails_fast_otherwise()
    {
        var msg = await BackupJob.TestStorageAsync(_azure.StorageConnection, "db-backups", CancellationToken.None);
        Assert.Contains("db-backups", msg);
        Assert.Contains("download links: OK", msg);

        var dead = $"DefaultEndpointsProtocol=http;AccountName=x;AccountKey={Convert.ToBase64String(new byte[] { 1, 2, 3 })};BlobEndpoint=http://127.0.0.1:{FakeAzure.FreePort()}/x;";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<Exception>(() => BackupJob.TestStorageAsync(dead, "db-backups", CancellationToken.None));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(40), $"took {sw.Elapsed}");
    }
}




