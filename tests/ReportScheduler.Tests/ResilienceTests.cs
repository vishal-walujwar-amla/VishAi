using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Tests;

/// <summary>Closing the browser, restarting the host, or deploying a new version must not turn a backup into a failure (or lose it).</summary>
public class ResilienceTests : IDisposable
{
    private readonly FakeAzure _azure = new();
    private readonly FakeSmtp _smtp = new();
    private readonly FakeSqlRunner _sql;
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "vishai-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public ResilienceTests()
    {
        _sql = new FakeSqlRunner(_azure);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    }

    public void Dispose()
    {
        _azure.Dispose(); _smtp.Dispose(); _db.Dispose();
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    private BackupJob NewJob(string? tempPath = null) => new(_db, _protector, new EmailSender(_db, _protector, NullLogger<EmailSender>.Instance), _sql,
        Options.Create(new BackupOptions { ArmEndpoint = _azure.Root, LoginEndpoint = _azure.Root, PollSeconds = 0.1, ProbeDatabaseSize = false, TempPath = tempPath }),
        NullLogger<BackupJob>.Instance);

    private async Task<int> SeedAsync()
    {
        _db.SmtpConfigurations.Add(new SmtpConfiguration { Id = 1, Provider = "Smtp", Host = "127.0.0.1", Port = _smtp.Port, Security = "None", FromAddress = "n@x.test", FromName = "V", FailureNotificationEmail = "alerts@x.test" });
        _db.TargetDatabases.Add(new TargetDatabase { Id = 1, Name = "S", ConnectionStringProtected = _protector.Protect("Server=tcp:srv.database.windows.net,1433;Database=salesdb;User ID=a;Password=b;") });
        _db.BackupStorageAccounts.Add(new BackupStorageAccount { Id = 1, Name = "P", ConnectionProtected = _protector.Protect(_azure.StorageConnection), Container = "db-backups", LinkExpiryHours = 24 });
        var job = new BackupJobDefinition { Name = "J", TargetDatabaseId = 1, Mode = BackupModes.BacpacDirect, CronExpression = "0 2 * * *", TimeZoneId = "UTC", Recipients = "a@x.test", Subject = "s" };
        _db.BackupJobs.Add(job);
        await _db.SaveChangesAsync();
        return job.Id;
    }

    private async Task WaitForExportAsync()
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!_sql.Calls.Contains("export:salesdb") && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.Contains("export:salesdb", _sql.Calls);
    }

    [Fact]
    public async Task Host_shutdown_marks_the_run_Interrupted_not_Failed_sends_no_alert_and_lets_hangfire_requeue()
    {
        var id = await SeedAsync();
        using var shutdown = new CancellationTokenSource();
        var task = Task.Run(() => NewJob().RunAsync(id, "schedule", shutdown.Token));
        await WaitForExportAsync();                 // the export is genuinely in progress
        shutdown.Cancel();                          // = the host is stopping / a new version is deploying

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);   // rethrown: Hangfire re-queues the job when shutdown cancels it

        var run = await _db.BackupRuns.AsNoTracking().SingleAsync();
        Assert.Equal("Interrupted", run.Status);
        Assert.Contains("restarts automatically", run.Phase);
        Assert.Empty(_smtp.Messages);                                      // no "[BACKUP FAILED]" alert, no success mail
        Assert.Empty(_azure.Blobs.Keys);                                   // nothing half-uploaded
        Assert.False(File.Exists(_sql.ExportedPath!));                     // temp file cleaned up
    }

    [Fact]
    public async Task The_requeued_attempt_runs_to_completion_after_an_interruption()
    {
        var id = await SeedAsync();
        using (var shutdown = new CancellationTokenSource())
        {
            var first = Task.Run(() => NewJob().RunAsync(id, "schedule", shutdown.Token));
            await WaitForExportAsync(); shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }

        await NewJob().RunAsync(id, "schedule", CancellationToken.None);    // what Hangfire does after the restart

        var runs = await _db.BackupRuns.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        Assert.Equal(new[] { "Interrupted", "Success" }, runs.Select(r => r.Status));
        Assert.Single(_smtp.Messages);                                     // exactly one download email, for the successful attempt
        Assert.Single(_azure.Blobs.Keys);
    }

    [Fact]
    public async Task A_run_left_Running_by_a_crashed_process_is_marked_Interrupted_when_the_job_next_runs()
    {
        var id = await SeedAsync();
        _db.BackupRuns.Add(new BackupRun { JobId = id, StartedUtc = DateTime.UtcNow.AddDays(-2), Status = "Running", Phase = "Azure is exporting" });
        await _db.SaveChangesAsync();

        await NewJob().RunAsync(id, "schedule", CancellationToken.None);

        var runs = await _db.BackupRuns.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        Assert.Equal("Interrupted", runs[0].Status);
        Assert.Equal("Success", runs[1].Status);
    }

    [Fact]
    public async Task A_recent_Running_row_is_left_alone()
    {
        var id = await SeedAsync();
        _db.BackupRuns.Add(new BackupRun { JobId = id, StartedUtc = DateTime.UtcNow.AddMinutes(-10), Status = "Running" });
        await _db.SaveChangesAsync();
        await NewJob().RunAsync(id, "manual:qa", CancellationToken.None);
        Assert.Equal("Running", (await _db.BackupRuns.AsNoTracking().OrderBy(r => r.Id).FirstAsync()).Status);
    }

    [Fact]
    public async Task Temp_files_go_to_the_configured_folder()
    {
        var id = await SeedAsync();
        await NewJob(_tempDir).RunAsync(id, "manual:qa", CancellationToken.None);
        Assert.StartsWith(_tempDir, _sql.ExportedPath);
        Assert.True(Directory.Exists(_tempDir));
        Assert.Empty(Directory.GetFiles(_tempDir));                         // and it is emptied afterwards
    }
}

public class LoginThrottleTests
{
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private LoginThrottle Make(int max = 3) => new(max, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15), () => _now);

    [Fact]
    public void Locks_after_the_configured_number_of_failures_and_reports_the_wait()
    {
        var t = Make();
        t.RecordFailure("1.2.3.4"); t.RecordFailure("1.2.3.4");
        Assert.Null(t.RemainingLockout("1.2.3.4"));
        t.RecordFailure("1.2.3.4");
        Assert.InRange(t.RemainingLockout("1.2.3.4")!.Value.TotalMinutes, 14.9, 15.1);
    }

    [Fact]
    public void Other_addresses_are_not_affected()
    {
        var t = Make(2);
        t.RecordFailure("a"); t.RecordFailure("a");
        Assert.NotNull(t.RemainingLockout("a"));
        Assert.Null(t.RemainingLockout("b"));
    }

    [Fact]
    public void Lockout_expires()
    {
        var t = Make(1);
        t.RecordFailure("a");
        Assert.NotNull(t.RemainingLockout("a"));
        _now = _now.AddMinutes(16);
        Assert.Null(t.RemainingLockout("a"));
    }

    [Fact]
    public void A_success_clears_the_failure_count()
    {
        var t = Make();
        t.RecordFailure("a"); t.RecordFailure("a"); t.RecordSuccess("a");
        t.RecordFailure("a"); t.RecordFailure("a");
        Assert.Null(t.RemainingLockout("a"));
    }

    [Fact]
    public void Old_failures_age_out_of_the_window()
    {
        var t = Make();
        t.RecordFailure("a"); t.RecordFailure("a");
        _now = _now.AddMinutes(11);                 // window is 10 minutes
        t.RecordFailure("a");
        Assert.Null(t.RemainingLockout("a"));
    }
}

