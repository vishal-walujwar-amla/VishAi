using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.SqlServer.Dac;
using MimeKit;
using ReportScheduler.Data;
using ReportScheduler.Pages.Backups;
using ReportScheduler.Services;

namespace ReportScheduler.Tests;

/// <summary>A real .bak from Azure SQL Database: BACPAC → staging server → native COPY_ONLY backup → emailed link.</summary>
public class BackupStagingTests : IDisposable
{
    private readonly FakeAzure _azure = new();
    private readonly FakeSmtp _smtp = new();
    private readonly FakeSqlRunner _sql;
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector = new(new EphemeralDataProtectionProvider());

    private readonly string _dbName = Guid.NewGuid().ToString();

    public BackupStagingTests()
    {
        _sql = new FakeSqlRunner(_azure);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);
    }
    public void Dispose() { _azure.Dispose(); _smtp.Dispose(); _db.Dispose(); }

    private BackupJob NewJob() => new(_db, _protector, new EmailSender(_db, _protector, NullLogger<EmailSender>.Instance), _sql,
        Options.Create(new BackupOptions { ArmEndpoint = _azure.Root, LoginEndpoint = _azure.Root, PollSeconds = 0.1, ProbeDatabaseSize = false }),
        NullLogger<BackupJob>.Instance);

    private async Task<int> SeedAsync(string mode, bool staging = true, string? folder = "bak")
    {
        _db.SmtpConfigurations.Add(new SmtpConfiguration { Id = 1, Provider = "Smtp", Host = "127.0.0.1", Port = _smtp.Port, Security = "None", FromAddress = "noreply@vishai.test", FromName = "VishAi" });
        _db.TargetDatabases.Add(new TargetDatabase { Id = 1, Name = "Azure", ConnectionStringProtected = _protector.Protect("Server=tcp:azsrv.database.windows.net,1433;Database=salesdb;User ID=admin;Password=pw;") });
        _db.BackupStorageAccounts.Add(new BackupStorageAccount { Id = 1, Name = "Primary", ConnectionProtected = _protector.Protect(_azure.StorageConnection), Container = "db-backups", LinkExpiryHours = 24 });
        _db.BackupSettings.Add(new BackupSettings
        {
            Id = 1, Container = "unused", TenantId = "t", ClientId = "c", ClientSecretProtected = _protector.Protect("s"), SubscriptionId = "sub", ResourceGroup = "rg",
            StagingConnectionProtected = staging ? _protector.Protect("Server=stagehost,1433;User ID=sa;Password=pw;TrustServerCertificate=True") : null
        });
        var job = new BackupJobDefinition
        {
            Name = "Bak job", TargetDatabaseId = 1, Mode = mode, BlobFolder = folder, CronExpression = "0 2 * * *", TimeZoneId = "UTC",
            Recipients = "dba@x.test", Subject = "Done {Database}"
        };
        _db.BackupJobs.Add(job);
        await _db.SaveChangesAsync();
        return job.Id;
    }

    private MimeMessage Mail() => MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(_smtp.Messages.Last().Data)));

    [Fact]
    public async Task Staging_flow_exports_imports_backs_up_cleans_up_and_emails_the_bak_link()
    {
        var id = await SeedAsync(BackupModes.BakViaStaging);
        await NewJob().RunAsync(id, "manual:qa", CancellationToken.None);

        var run = await _db.BackupRuns.SingleAsync();
        Assert.Equal("Success", run.Status);
        Assert.Matches(@"^bak/salesdb_\d{8}_\d{6}\.bak$", run.BlobName);
        Assert.Equal(8192, run.SizeBytes);

        // sequence: import → backup → drop, all against the same temporary database on the STAGING server
        Assert.Equal(3, _sql.Calls.Count);
        var tmp = _sql.Calls[0].Substring("import:".Length);
        Assert.StartsWith("vishai_stage_", tmp);
        Assert.Equal(new[] { "import:" + tmp, "backup:" + tmp, "drop:" + tmp }, _sql.Calls);
        var backup = Assert.Single(_sql.Backups);
        Assert.Equal("stagehost,1433", backup.Server);
        Assert.EndsWith(run.BlobName!, backup.Url);
        Assert.Equal($"{_azure.BlobEndpoint}/db-backups", backup.Credential);
        Assert.Contains("sig=", backup.Secret);

        // the BACPAC really came from Azure and was downloaded before the import
        Assert.Single(_azure.ExportUrls);
        Assert.Equal(4096, _sql.ImportedBytes);

        // nothing temporary is left behind
        Assert.False(File.Exists(_sql.ImportedPath!));
        Assert.DoesNotContain(_azure.Blobs.Keys, k => k.Contains(".staging/") || k.EndsWith(".bacpac"));
        Assert.Contains($"db-backups/{run.BlobName}", _azure.Blobs.Keys);

        // email links the .bak and says how it was made
        var html = Mail().HtmlBody;
        Assert.Contains(".bak", html);
        Assert.Contains("staging server", html);
        Assert.Contains($"/db-backups/{run.BlobName}?", html);
    }

    [Fact]
    public async Task Import_failure_still_drops_the_temp_database_and_removes_temp_files()
    {
        _sql.FailImport = true;
        var id = await SeedAsync(BackupModes.BakViaStaging);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Contains("import boom", ex.Message);

        Assert.Equal("Failed", (await _db.BackupRuns.SingleAsync()).Status);
        Assert.Contains(_sql.Calls, c => c.StartsWith("drop:vishai_stage_"));
        Assert.DoesNotContain(_sql.Calls, c => c.StartsWith("backup:"));
        Assert.False(File.Exists(_sql.ImportedPath!));
        Assert.Empty(_azure.Blobs.Keys);                       // temp BACPAC blob deleted, no .bak produced
        Assert.Empty(_smtp.Messages);
    }

    [Fact]
    public async Task Backup_failure_after_import_still_cleans_up()
    {
        _sql.FailBackup = true;
        var id = await SeedAsync(BackupModes.BakViaStaging);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Equal(new[] { "import", "backup", "drop" }, _sql.Calls.Select(c => c.Split(':')[0]));
        Assert.Empty(_azure.Blobs.Keys);
    }

    [Fact]
    public async Task Failed_azure_export_never_touches_the_staging_server()
    {
        _azure.Outcome = "Failed";
        var id = await SeedAsync(BackupModes.BakViaStaging);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Empty(_sql.Calls);
    }

    [Fact]
    public async Task Staging_mode_without_a_staging_server_explains_what_to_do()
    {
        var id = await SeedAsync(BackupModes.BakViaStaging, staging: false);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Contains("staging SQL Server", ex.Message);
        Assert.Empty(_azure.ExportUrls);
    }

    [Fact]
    public async Task Direct_bacpac_needs_no_azure_tenant_exports_locally_uploads_and_emails()
    {
        var id = await SeedAsync(BackupModes.BacpacDirect);
        var s = await _db.BackupSettings.SingleAsync();           // wipe every Azure management detail: only the SQL login + blob storage remain
        s.TenantId = s.ClientId = s.ClientSecretProtected = s.SubscriptionId = s.ResourceGroup = s.StagingConnectionProtected = null;
        await _db.SaveChangesAsync();

        await NewJob().RunAsync(id, "manual:qa", CancellationToken.None);

        var run = await _db.BackupRuns.SingleAsync();
        Assert.Equal("Success", run.Status);
        Assert.Matches(@"^bak/salesdb_\d{8}_\d{6}\.bacpac$", run.BlobName);
        Assert.Equal(4096, run.SizeBytes);
        Assert.Empty(_azure.ExportUrls);                                   // the Azure management API was never called
        Assert.Equal(new[] { "export:salesdb" }, _sql.Calls);
        Assert.Contains($"db-backups/{run.BlobName}", _azure.Blobs.Keys);   // uploaded to the customer's blob storage
        Assert.False(File.Exists(_sql.ExportedPath!));                       // temp file removed
        var html = Mail().HtmlBody;
        Assert.Contains($"/db-backups/{run.BlobName}?", html);
        Assert.Contains("directly from the database", html);
    }

    [Fact]
    public async Task Direct_bacpac_publishes_live_progress_from_the_export()
    {
        var id = await SeedAsync(BackupModes.BacpacDirect);
        var observer = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);
        var task = Task.Run(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        string? seen = null; var until = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < until)
        {
            seen = await observer.BackupRuns.AsNoTracking().Where(r => r.Phase != null && r.Phase.StartsWith("Exporting the BACPAC from the database:")).Select(r => r.Phase).FirstOrDefaultAsync();
            if (seen is not null) break;
            await Task.Delay(20);
        }
        await task;
        Assert.NotNull(seen);
        Assert.Contains("Extracting", seen);
    }

    [Fact]
    public async Task Direct_bacpac_failure_is_recorded_and_leaves_nothing_behind()
    {
        _sql.FailExport = true;
        var id = await SeedAsync(BackupModes.BacpacDirect);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(id, "manual:qa", CancellationToken.None));
        Assert.Contains("export boom", ex.Message);
        var run = await _db.BackupRuns.SingleAsync();
        Assert.Equal("Failed", run.Status);
        Assert.StartsWith("Failed during:", run.Phase);
        Assert.Empty(_azure.Blobs.Keys);
        Assert.False(File.Exists(_sql.ExportedPath!));
        Assert.Empty(_smtp.Messages);
    }

    [Fact]
    public async Task Staging_bak_without_azure_details_exports_directly_and_still_produces_a_bak()
    {
        var id = await SeedAsync(BackupModes.BakViaStaging);
        var s = await _db.BackupSettings.SingleAsync();
        s.TenantId = s.ClientId = s.ClientSecretProtected = s.SubscriptionId = s.ResourceGroup = null;   // keep only the staging server
        await _db.SaveChangesAsync();

        await NewJob().RunAsync(id, "manual:qa", CancellationToken.None);

        var run = await _db.BackupRuns.SingleAsync();
        Assert.Equal("Success", run.Status);
        Assert.EndsWith(".bak", run.BlobName);
        Assert.Empty(_azure.ExportUrls);                                    // no Azure management API
        var tmp = _sql.Calls[1].Substring("import:".Length);
        Assert.Equal(new[] { "export:salesdb", "import:" + tmp, "backup:" + tmp, "drop:" + tmp }, _sql.Calls);
        Assert.Equal(4096, _sql.ImportedBytes);                              // the locally exported file is what got imported
        Assert.False(File.Exists(_sql.ImportedPath!));
        Assert.DoesNotContain(_azure.Blobs.Keys, k => k.EndsWith(".bacpac") || k.Contains(".staging/"));
    }

    [Fact]
    public async Task Managed_instance_bak_goes_straight_to_blob_with_a_container_sas_credential()
    {
        var id = await SeedAsync(BackupModes.CopyOnlyBak);
        await NewJob().RunAsync(id, "manual:qa", CancellationToken.None);

        var run = await _db.BackupRuns.SingleAsync();
        Assert.Equal("Success", run.Status);
        Assert.EndsWith(".bak", run.BlobName);
        var b = Assert.Single(_sql.Backups);
        Assert.Equal("salesdb", b.Database);                          // backs up the real database, no temp copy
        Assert.Contains("azsrv.database.windows.net", b.Server);
        Assert.Equal($"{_azure.BlobEndpoint}/db-backups", b.Credential);
        Assert.Contains("sig=", b.Secret);
        Assert.Empty(_azure.ExportUrls);                              // no ARM export involved
        Assert.Equal(new[] { "backup:salesdb" }, _sql.Calls);
    }

    [Fact]
    public void Modes_have_labels_and_bak_detection()
    {
        Assert.True(BackupModes.IsBak(BackupModes.CopyOnlyBak));
        Assert.True(BackupModes.IsBak(BackupModes.BakViaStaging));
        Assert.False(BackupModes.IsBak(BackupModes.Bacpac));
        Assert.Contains("staging", BackupModes.Label(BackupModes.BakViaStaging));
    }

    [Fact]
    public void Staging_is_estimated_as_the_slowest_path()
    {
        const long gb = 1024L * 1024 * 1024;
        var staging = BackupEstimator.Estimate(BackupModes.BakViaStaging, 5 * gb).Typical;
        Assert.True(staging > BackupEstimator.Estimate(BackupModes.Bacpac, 5 * gb).Typical);
        Assert.True(staging > BackupEstimator.Estimate(BackupModes.CopyOnlyBak, 5 * gb).Typical);
    }

    [Theory]
    [InlineData("Server=myhost,1433;User ID=sa;Password=x;TrustServerCertificate=True", true)]
    [InlineData("Data Source=.;Integrated Security=true", true)]
    [InlineData("Database=x;User ID=sa", false)]      // no server
    [InlineData("just-a-password@123", false)]   // a bare password is not a connection string
    public void Staging_connection_strings_are_validated(string conn, bool ok) =>
        Assert.Equal(ok, SettingsModel.StagingConnectionError(conn) is null);
}

/// <summary>Runs the real DacFx import / drop code against SQL Server LocalDB when it is installed (skipped silently otherwise).</summary>
[Collection("LocalDb")]   // the real DacFx import is heavy: run it on its own, never alongside the other LocalDB tests
public class LocalDbIntegrationTests
{
    private static readonly SqlConnectionStringBuilder Server = new(@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=False;Connect Timeout=30");

    private static async Task<bool> LocalDbAvailableAsync()
    {
        try { await using var c = new SqlConnection(Server.ConnectionString); await c.OpenAsync(); return true; }
        catch { return false; }
    }

    private static async Task<object?> ScalarAsync(string db, string sql)
    {
        var b = new SqlConnectionStringBuilder(Server.ConnectionString) { InitialCatalog = db };
        await using var c = new SqlConnection(b.ConnectionString); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c); return await cmd.ExecuteScalarAsync();
    }

    [Fact]
    public async Task Real_bacpac_roundtrip_import_check_and_drop_on_localdb()
    {
        if (!await LocalDbAvailableAsync()) return;     // LocalDB not installed on this machine
        var src = "vishai_it_src_" + Guid.NewGuid().ToString("N")[..8];
        var dst = "vishai_it_dst_" + Guid.NewGuid().ToString("N")[..8];
        var file = Path.Combine(Path.GetTempPath(), src + ".bacpac");
        var runner = new SqlBackupRunner();
        try
        {
            await ScalarAsync("master", $"CREATE DATABASE [{src}]");
            await ScalarAsync(src, "CREATE TABLE dbo.T(Id INT PRIMARY KEY, Name NVARCHAR(50)); INSERT dbo.T VALUES (1,'a'),(2,'b'),(3,'c');");
            var msgs = new List<string>();
            await runner.ExportBacpacAsync(Server, src, file, TimeSpan.FromMinutes(3), CancellationToken.None, m => msgs.Add(m));   // the app's own direct export
            Assert.True(new FileInfo(file).Length > 0);
            Assert.NotEmpty(msgs);                                                                                               // DacFx progress reached the callback

            await runner.ImportBacpacAsync(Server, file, dst, TimeSpan.FromMinutes(3), CancellationToken.None);
            Assert.Equal(3, Convert.ToInt32(await ScalarAsync(dst, "SELECT COUNT(*) FROM dbo.T")));     // data really arrived

            await runner.DropDatabaseAsync(Server, dst, CancellationToken.None);
            var gone = await ScalarAsync("master", $"SELECT DB_ID('{dst}')");
            Assert.True(gone is null or DBNull, "the temporary database should be gone after DropDatabaseAsync");
            await runner.DropDatabaseAsync(Server, dst, CancellationToken.None);                        // dropping a missing DB is a no-op

            var summary = await SqlBackupRunner.CheckStagingAsync(Server.ConnectionString, CancellationToken.None);
            Assert.Contains("can create databases", summary);
        }
        finally
        {
            foreach (var d in new[] { src, dst })
                try { await runner.DropDatabaseAsync(Server, d, CancellationToken.None); } catch { }
            if (File.Exists(file)) File.Delete(file);
        }
    }

    [Fact]
    public async Task Import_of_a_corrupt_bacpac_fails_with_a_helpful_message()
    {
        if (!await LocalDbAvailableAsync()) return;
        var file = Path.Combine(Path.GetTempPath(), "vishai-corrupt-" + Guid.NewGuid().ToString("N") + ".bacpac");
        await File.WriteAllTextAsync(file, "this is not a bacpac");
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SqlBackupRunner().ImportBacpacAsync(Server, file, "vishai_it_bad", TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.Contains("staging", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(file); }
    }
}


