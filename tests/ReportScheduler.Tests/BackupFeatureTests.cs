using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Tests;

/// <summary>Database picker, storage-account selection, one-time jobs and the Running state.</summary>
public class BackupFeatureTests : IDisposable
{
    private readonly FakeAzure _azure = new();
    private readonly FakeSmtp _smtp = new();
    private readonly DbContextOptions<AppDbContext> _dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector = new(new EphemeralDataProtectionProvider());

    public BackupFeatureTests() { _db = new AppDbContext(_dbOptions); }
    public void Dispose() { _azure.Dispose(); _smtp.Dispose(); _db.Dispose(); }

    private BackupJob NewJob(AppDbContext? db = null)
    {
        var ctx = db ?? _db;
        return new BackupJob(ctx, _protector, new EmailSender(ctx, _protector, NullLogger<EmailSender>.Instance), new FakeSqlRunner(_azure),
            Options.Create(new BackupOptions { ArmEndpoint = _azure.Root, LoginEndpoint = _azure.Root, PollSeconds = 0.1, ProbeDatabaseSize = false }),
            NullLogger<BackupJob>.Instance);
    }

    private async Task<BackupJobDefinition> SeedAsync(Action<BackupJobDefinition>? tweak = null, bool twoAccounts = false)
    {
        _db.SmtpConfigurations.Add(new SmtpConfiguration { Id = 1, Provider = "Smtp", Host = "127.0.0.1", Port = _smtp.Port, Security = "None", FromAddress = "noreply@vishai.test", FromName = "VishAi" });
        _db.TargetDatabases.Add(new TargetDatabase { Id = 1, Name = "Server1", ConnectionStringProtected = _protector.Protect("Server=tcp:srv1.database.windows.net,1433;Database=defaultdb;User ID=sa;Password=pw;") });
        _db.BackupStorageAccounts.Add(new BackupStorageAccount { Id = 1, Name = "Primary", ConnectionProtected = _protector.Protect(_azure.StorageConnection), Container = "first", LinkExpiryHours = 24 });
        if (twoAccounts)
            _db.BackupStorageAccounts.Add(new BackupStorageAccount { Id = 2, Name = "Secondary", ConnectionProtected = _protector.Protect(_azure.StorageConnection), Container = "second", LinkExpiryHours = 24 });
        _db.BackupSettings.Add(new BackupSettings { Id = 1, Container = "unused", TenantId = "t", ClientId = "c", ClientSecretProtected = _protector.Protect("s"), SubscriptionId = "sub", ResourceGroup = "rg" });
        var job = new BackupJobDefinition
        {
            Name = "J", TargetDatabaseId = 1, Mode = BackupModes.Bacpac, CronExpression = "0 2 * * *", TimeZoneId = "UTC",
            Recipients = "a@x.test", Subject = "Done {Database}"
        };
        tweak?.Invoke(job);
        _db.BackupJobs.Add(job);
        await _db.SaveChangesAsync();
        return job;
    }

    [Fact]
    public async Task Chosen_database_overrides_the_connections_default()
    {
        var job = await SeedAsync(j => j.DatabaseName = "otherdb");
        await NewJob().RunAsync(job.Id, "manual:qa", CancellationToken.None);

        var run = await _db.BackupRuns.SingleAsync();
        Assert.Equal("Success", run.Status);
        Assert.Equal("otherdb", run.DatabaseName);
        Assert.Matches(@"^otherdb_\d{8}_\d{6}\.bacpac$", run.BlobName);
        Assert.Contains("/databases/otherdb/export", Assert.Single(_azure.ExportUrls));
        Assert.Contains("otherdb", Mime().Subject);
    }

    [Fact]
    public async Task Without_a_chosen_database_the_connections_database_is_used()
    {
        var job = await SeedAsync();
        await NewJob().RunAsync(job.Id, "manual:qa", CancellationToken.None);
        Assert.Equal("defaultdb", (await _db.BackupRuns.SingleAsync()).DatabaseName);
        Assert.Contains("/databases/defaultdb/export", Assert.Single(_azure.ExportUrls));
    }

    [Fact]
    public async Task Database_names_with_spaces_are_url_escaped_for_the_azure_call()
    {
        var job = await SeedAsync(j => j.DatabaseName = "my db");
        await NewJob().RunAsync(job.Id, "manual:qa", CancellationToken.None);
        Assert.Contains("/databases/my%20db/export", Assert.Single(_azure.ExportUrls));
        Assert.Matches(@"^my_db_\d{8}_\d{6}\.bacpac$", (await _db.BackupRuns.SingleAsync()).BlobName);
    }

    [Fact]
    public async Task Job_uses_its_selected_storage_account()
    {
        var job = await SeedAsync(j => j.StorageAccountId = 2, twoAccounts: true);
        await NewJob().RunAsync(job.Id, "manual:qa", CancellationToken.None);

        var run = await _db.BackupRuns.SingleAsync();
        Assert.Contains($"second/{run.BlobName}", _azure.Blobs.Keys);
        Assert.DoesNotContain(_azure.Blobs.Keys, k => k.StartsWith("first/"));
        Assert.Contains("/second/", Mime().HtmlBody);
    }

    [Fact]
    public async Task Job_without_a_selected_account_uses_the_first_one()
    {
        var job = await SeedAsync(twoAccounts: true);
        await NewJob().RunAsync(job.Id, "manual:qa", CancellationToken.None);
        var run = await _db.BackupRuns.SingleAsync();
        Assert.Contains($"first/{run.BlobName}", _azure.Blobs.Keys);
    }

    [Fact]
    public async Task No_storage_account_gives_a_clear_error()
    {
        var job = await SeedAsync();
        _db.BackupStorageAccounts.RemoveRange(_db.BackupStorageAccounts); await _db.SaveChangesAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => NewJob().RunAsync(job.Id, "manual:qa", CancellationToken.None));
        Assert.Contains("storage account", ex.Message);
    }

    [Fact]
    public async Task One_time_jobs_run_even_though_they_are_disabled_and_report_history()
    {
        var job = await SeedAsync(j => { j.IsOneTime = true; j.IsEnabled = false; });
        await NewJob().RunAsync(job.Id, "manual:qa", CancellationToken.None);
        Assert.Equal("Success", (await _db.BackupRuns.SingleAsync()).Status);
        Assert.Single(_smtp.Messages);
    }

    [Fact]
    public async Task Run_is_visible_as_Running_while_in_progress_then_completes()
    {
        _azure.InProgressPolls = 6;                                  // ~0.6 s of "InProgress"
        var job = await SeedAsync();
        using var observer = new AppDbContext(_dbOptions);           // second context = what the web page would read

        var task = Task.Run(() => NewJob().RunAsync(job.Id, "manual:qa", CancellationToken.None));
        var sawRunning = false; string? livePhase = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            var live = await observer.BackupRuns.AsNoTracking().Where(r => r.Status == "Running" && r.Phase != null && r.Phase.Contains("Azure is exporting")).Select(r => r.Phase).FirstOrDefaultAsync();
            if (live is not null) { sawRunning = true; livePhase = live; break; }
            await Task.Delay(20);
        }
        await task;

        Assert.True(sawRunning, "the run should be recorded as Running, with a live phase, before it finishes");
        Assert.Contains("Azure is exporting the BACPAC", livePhase);
        var run = await observer.BackupRuns.AsNoTracking().SingleAsync();
        Assert.Equal("Success", run.Status);
        Assert.Equal("Completed", run.Phase);
        Assert.True(run.DurationMs > 0);
    }

    private MimeMessage Mime() =>
        MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(_smtp.Messages.Last().Data)));
}

public class BackupEstimatorTests
{
    private const long GB = 1024L * 1024 * 1024;

    [Fact]
    public void Bigger_databases_take_longer()
    {
        Assert.True(BackupEstimator.Estimate(BackupModes.Bacpac, 10 * GB).Typical > BackupEstimator.Estimate(BackupModes.Bacpac, 1 * GB).Typical);
        Assert.True(BackupEstimator.Estimate(BackupModes.CopyOnlyBak, 10 * GB).Typical > BackupEstimator.Estimate(BackupModes.CopyOnlyBak, 1 * GB).Typical);
    }

    [Fact]
    public void Bacpac_is_estimated_slower_than_native_bak_for_the_same_size() =>
        Assert.True(BackupEstimator.Estimate(BackupModes.Bacpac, 5 * GB).Typical > BackupEstimator.Estimate(BackupModes.CopyOnlyBak, 5 * GB).Typical);

    [Fact]
    public void Range_brackets_the_typical_value_and_empty_database_still_has_a_minimum()
    {
        var e = BackupEstimator.Estimate(BackupModes.Bacpac, 0);
        Assert.True(e.Low < e.Typical && e.Typical < e.High);
        Assert.True(e.Typical > TimeSpan.Zero);
        Assert.False(e.FromHistory);
    }

    [Fact]
    public void History_of_the_same_type_replaces_the_built_in_guess()
    {
        // Past runs: 2 GB took 4 minutes => 2 min/GB, much faster than the 10 min/GB default.
        var history = new[] { new BackupSample(BackupModes.Bacpac, 2 * GB, (long)TimeSpan.FromMinutes(4).TotalMilliseconds) };
        var e = BackupEstimator.Estimate(BackupModes.Bacpac, 6 * GB, history);
        Assert.True(e.FromHistory);
        Assert.Equal(1, e.SamplesUsed);
        Assert.InRange(e.Typical.TotalMinutes, 11.9, 12.1);          // 6 GB × 2 min/GB
        Assert.True(e.Typical < BackupEstimator.Estimate(BackupModes.Bacpac, 6 * GB).Typical);
    }

    [Fact]
    public void History_of_a_different_type_is_ignored()
    {
        var history = new[] { new BackupSample(BackupModes.CopyOnlyBak, 2 * GB, 1000) };
        var e = BackupEstimator.Estimate(BackupModes.Bacpac, 2 * GB, history);
        Assert.False(e.FromHistory);
    }

    [Theory]
    [InlineData(10, "under a minute")] [InlineData(60, "1 min")] [InlineData(600, "10 min")]
    [InlineData(5400, "1 h 30 min")] [InlineData(7200, "2 h")] [InlineData(8100, "2 h 15 min")]
    public void Durations_are_human_readable(int seconds, string expected) =>
        Assert.Equal(expected, BackupEstimator.Humanize(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Description_tells_the_user_where_the_number_comes_from()
    {
        Assert.Contains("rough estimate", BackupEstimator.Estimate(BackupModes.Bacpac, GB).Describe());
        var h = new[] { new BackupSample(BackupModes.Bacpac, GB, 120000) };
        Assert.Contains("based on 1 earlier run", BackupEstimator.Estimate(BackupModes.Bacpac, GB, h).Describe());
    }
}


