using System.Security.Claims;
using Hangfire;
using Hangfire.SqlServer;
using Hangfire.States;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.AzureStorage;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Operations;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Rights of the maintenance features (pure).</summary>
public class MaintenanceRightsTests
{
    [Theory]
    [InlineData("GET", "/api/azure-storage/maintenance")]
    [InlineData("POST", "/api/azure-storage/maintenance/queue/reset")]
    [InlineData("POST", "/api/azure-storage/maintenance/counters/reset")]
    [InlineData("POST", "/api/azure-storage/maintenance/history/clear")]
    public void Storage_maintenance_is_for_administrators_only(string method, string path) => Assert.Equal(AzsRights.Admin, AzsRights.Required(method, path));

    [Theory]
    [InlineData(Roles.Viewer, "GET")] [InlineData(Roles.Viewer, "POST")] [InlineData(Roles.Operator, "GET")] [InlineData(Roles.Operator, "POST")]
    public void Background_job_maintenance_is_refused_to_viewers_and_operators(string role, string method) =>
        Assert.False(role == Roles.Operator ? ViewerAccess.IsAllowedForOperator(method, "/api/admin/jobs/queue/reset") : ViewerAccess.IsAllowed(method, "/api/admin/jobs/queue/reset"));
}

/// <summary>Azure Storage maintenance and background job maintenance against a scratch LocalDB database (Hangfire's real SQL storage for the latter).</summary>
[Collection("LocalDb")]
public class MaintenanceLocalDbTests : IAsyncLifetime
{
    private readonly AzsKit _k = new();
    public Task InitializeAsync() => _k.InitializeAsync();
    public Task DisposeAsync() => _k.DisposeAsync();

    private async Task<T> Use<T>(Func<IServiceProvider, Task<T>> f) { using var scope = _k.Sp.CreateScope(); return await f(scope.ServiceProvider); }

    private async Task<AzsRun> Add(string kind, string status, bool active, DateTime created, long? source = null, int items = 0, string mode = "DryRun")
    {
        return await Use(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var r = new AzsRun { Kind = kind, Mode = kind == "Execute" ? "Delete" : mode, AccountId = _k.AccountId, AccountName = "Test account", Container = "c" + Guid.NewGuid().ToString("N")[..6], Status = status, Active = active,
                CreatedUtc = created, FinishedUtc = active ? null : created.AddMinutes(5), SourceRunId = source, HangfireJobId = status == "Queued" ? "hf-" + Guid.NewGuid().ToString("N")[..6] : null };
            db.AzsRuns.Add(r); await db.SaveChangesAsync();
            for (var i = 0; i < items; i++) db.AzsRunItems.Add(new AzsRunItem { RunId = r.Id, Container = r.Container!, BlobName = "f" + i, Decision = "Delete" });
            await db.SaveChangesAsync();
            return r;
        });
    }
    private Task<AzsRun> Get(long id) => Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.AsNoTracking().SingleAsync(r => r.Id == id));

    // ---------------------------------------------------------------- storage: queue reset

    [Fact]
    public async Task Storage_queue_reset_stops_only_the_chosen_queue_and_needs_the_typed_word()
    {
        if (!LocalDbAudit.Available) return;
        var preview = await Add("Preview", "Queued", true, DateTime.UtcNow);
        var inventory = await Add("Inventory", "Queued", true, DateTime.UtcNow);
        var exec = await Add("Execute", "Queued", true, DateTime.UtcNow);
        var running = await Add("Preview", "Running", true, DateTime.UtcNow);

        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsMaintenance>().ResetQueueAsync(new AzsQueueResetBody("scan", false, "reset"), _k.Admin, default)));   // case matters
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsMaintenance>().ResetQueueAsync(new AzsQueueResetBody("everything", false, "RESET"), _k.Admin, default)));
        Assert.Equal("Queued", (await Get(preview.Id)).Status);

        var (stopped, stopping) = await Use(sp => sp.GetRequiredService<AzsMaintenance>().ResetQueueAsync(new AzsQueueResetBody("scan", false, "RESET"), _k.Admin, default));
        Assert.Equal(2, stopped); Assert.Equal(0, stopping);
        var p = await Get(preview.Id);
        Assert.Equal("Stopped", p.Status); Assert.False(p.Active); Assert.Contains("queue reset", p.Error); Assert.NotNull(p.FinishedUtc);
        Assert.Equal("Stopped", (await Get(inventory.Id)).Status);
        Assert.Equal("Queued", (await Get(exec.Id)).Status);                           // the delete queue was not chosen
        var r = await Get(running.Id); Assert.Equal("Running", r.Status); Assert.False(r.StopRequested);   // running ones left alone unless ticked

        (stopped, stopping) = await Use(sp => sp.GetRequiredService<AzsMaintenance>().ResetQueueAsync(new AzsQueueResetBody("all", true, "RESET"), _k.Admin, default));
        Assert.Equal(1, stopped); Assert.Equal(1, stopping);
        Assert.Equal("Stopped", (await Get(exec.Id)).Status);
        Assert.True((await Get(running.Id)).StopRequested);
        var audit = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsAudit.Where(e => e.Operation == "QueueReset").ToListAsync());
        Assert.Equal(2, audit.Count);

        // a stopped queued run is not queued again by the sweep (its Hangfire job was deleted)
        await Use(async sp => { var svc = sp.GetRequiredService<AzsJobService>(); svc.JobInfoOf = _ => ("Deleted", null); await svc.SweepAsync(default); return 0; });
        Assert.Equal("Stopped", (await Get(preview.Id)).Status);
        Assert.DoesNotContain(_k.Jobs.Created, j => j.Method.Name == nameof(AzsRunner.RunAsync));
    }

    // ---------------------------------------------------------------- storage: counters

    [Fact]
    public async Task Storage_counters_reset_moves_the_overview_window_and_is_audited()
    {
        if (!LocalDbAudit.Available) return;
        var now = DateTime.UtcNow;
        var before = await Use(sp => sp.GetRequiredService<AzsMaintenance>().CountWindowStartAsync(now, default));
        Assert.True(Math.Abs((before - now.AddDays(-7)).TotalSeconds) < 1);         // never reset: the last 7 days
        Assert.Null(await Use(sp => sp.GetRequiredService<AzsMaintenance>().CountersSinceAsync(default)));

        var since = await Use(sp => sp.GetRequiredService<AzsMaintenance>().ResetCountersAsync(_k.Admin, default));
        var after = await Use(sp => sp.GetRequiredService<AzsMaintenance>().CountWindowStartAsync(DateTime.UtcNow, default));
        Assert.Equal(since, after);
        Assert.True(after > now.AddMinutes(-1));
        Assert.True(await Use(sp => sp.GetRequiredService<AppDbContext>().AzsAudit.AnyAsync(e => e.Operation == AzsMaintenance.CountersResetOp && e.UserName == "admin")));
        // a reset older than the 7 days no longer narrows the window
        // audit rows are protected by a trigger (guardrails): the test backdates the reset the way only a database owner could
        await Use(async sp => await sp.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync("DISABLE TRIGGER rpt.TR_AzsAudit_Protect ON rpt.AzsAudit; UPDATE rpt.AzsAudit SET WhenUtc = DATEADD(DAY, -10, SYSUTCDATETIME()) WHERE Operation = N'CountersReset'; ENABLE TRIGGER rpt.TR_AzsAudit_Protect ON rpt.AzsAudit;"));
        var old = await Use(sp => sp.GetRequiredService<AzsMaintenance>().CountWindowStartAsync(DateTime.UtcNow, default));
        Assert.True(old > DateTime.UtcNow.AddDays(-7).AddMinutes(-1) && old < DateTime.UtcNow.AddDays(-7).AddMinutes(1));
    }

    // ---------------------------------------------------------------- storage: history cleanup

    [Fact]
    public async Task Storage_history_cleanup_deletes_only_old_finished_runs_and_keeps_the_audit()
    {
        if (!LocalDbAudit.Available) return;
        var oldDone = await Add("Inventory", "Succeeded", false, DateTime.UtcNow.AddDays(-40), items: 5);
        var oldFailed = await Add("Execute", "Failed", false, DateTime.UtcNow.AddDays(-35), items: 3);
        var young = await Add("Preview", "Succeeded", false, DateTime.UtcNow.AddHours(-2), items: 4);
        var oldActive = await Add("Inventory", "Running", true, DateTime.UtcNow.AddDays(-40));
        var oldPreviewInUse = await Add("Preview", "Succeeded", false, DateTime.UtcNow.AddDays(-40), items: 2);
        var activeExec = await Add("Execute", "Running", true, DateTime.UtcNow, source: oldPreviewInUse.Id);
        await Use(async sp => { await sp.GetRequiredService<AzsService>().AuditAsync(_k.Admin, null, null, null, "SomethingEarlier", true); return 0; });
        var auditBefore = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsAudit.CountAsync());

        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsMaintenance>().ClearHistoryAsync(new AzsHistoryClearBody(30, null, "yes"), _k.Admin, default)));
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsMaintenance>().ClearHistoryAsync(new AzsHistoryClearBody(0, null, "DELETE"), _k.Admin, default)));
        await Assert.ThrowsAsync<AzsException>(() => Use(sp => sp.GetRequiredService<AzsMaintenance>().ClearHistoryAsync(new AzsHistoryClearBody(30, "Bogus", "DELETE"), _k.Admin, default)));

        // one kind only
        var (runs, items) = await Use(sp => sp.GetRequiredService<AzsMaintenance>().ClearHistoryAsync(new AzsHistoryClearBody(30, "Execute", "DELETE"), _k.Admin, default));
        Assert.Equal(1, runs); Assert.Equal(3, items);
        Assert.NotNull(await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.FirstOrDefaultAsync(r => r.Id == oldDone.Id)));

        (runs, items) = await Use(sp => sp.GetRequiredService<AzsMaintenance>().ClearHistoryAsync(new AzsHistoryClearBody(30, "all", "DELETE"), _k.Admin, default));
        Assert.Equal(1, runs); Assert.Equal(5, items);                                   // only the old finished inventory is left to delete
        var left = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRuns.Select(r => r.Id).ToListAsync());
        Assert.DoesNotContain(oldDone.Id, left); Assert.DoesNotContain(oldFailed.Id, left);
        Assert.Contains(young.Id, left);                                                  // younger than the cutoff
        Assert.Contains(oldActive.Id, left);                                              // still active
        Assert.Contains(oldPreviewInUse.Id, left);                                        // an active delete works from it
        Assert.Contains(activeExec.Id, left);
        Assert.Equal(4, await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRunItems.CountAsync(i => i.RunId == young.Id)));
        Assert.Equal(0, await Use(sp => sp.GetRequiredService<AppDbContext>().AzsRunItems.CountAsync(i => i.RunId == oldDone.Id)));
        var auditAfter = await Use(sp => sp.GetRequiredService<AppDbContext>().AzsAudit.CountAsync());
        Assert.Equal(auditBefore + 2, auditAfter);                                         // nothing removed, the two cleanups added
        Assert.True(await Use(sp => sp.GetRequiredService<AppDbContext>().AzsAudit.AnyAsync(e => e.Operation == "SomethingEarlier")));

        // "1 day" never reaches a run younger than a day, whatever its age setting
        (runs, _) = await Use(sp => sp.GetRequiredService<AzsMaintenance>().ClearHistoryAsync(new AzsHistoryClearBody(1, null, "DELETE"), _k.Admin, default));
        Assert.Equal(0, runs);
    }

    [Fact]
    public async Task Storage_maintenance_status_counts_each_queue_and_the_history()
    {
        if (!LocalDbAudit.Available) return;
        await Add("Preview", "Queued", true, DateTime.UtcNow.AddMinutes(-3));
        await Add("Execute", "Queued", true, DateTime.UtcNow.AddMinutes(-9));
        await Add("Execute", "Running", true, DateTime.UtcNow);
        await Add("Inventory", "Failed", false, DateTime.UtcNow.AddDays(-2), items: 2);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(await Use(sp => sp.GetRequiredService<AzsMaintenance>().StatusAsync(default)), ReportScheduler.Services.ZnodeUpgrade.ZupText.Json);
        Assert.Equal(1, json.GetProperty("scan").GetProperty("queued").GetInt32());
        Assert.Equal(1, json.GetProperty("delete").GetProperty("queued").GetInt32());
        Assert.Equal(1, json.GetProperty("delete").GetProperty("running").GetInt32());
        Assert.Equal(1, json.GetProperty("history").GetProperty("finishedRuns").GetInt32());
        Assert.Equal(1, json.GetProperty("history").GetProperty("failed").GetInt32());
        Assert.Equal(2, json.GetProperty("history").GetProperty("items").GetInt32());
    }

    // ---------------------------------------------------------------- background jobs (real Hangfire SQL storage in the scratch database)

    public static void Noop(string tag) { }
    public static void Boom() => throw new InvalidOperationException("boom");

    private (JobStorage Storage, BackgroundJobClient Client, JobMaintenance M, IServiceScope Scope) Jobs()
    {
        var storage = new SqlServerStorage(_k.Cs, new SqlServerStorageOptions { SchemaName = "HangFire", PrepareSchemaIfNecessary = true, QueuePollInterval = TimeSpan.FromSeconds(1) });
        var client = new BackgroundJobClient(storage);
        var scope = _k.Sp.CreateScope();
        var m = new JobMaintenance(storage, client, scope.ServiceProvider.GetRequiredService<AzsMaintenance>(), scope.ServiceProvider.GetRequiredService<MonitorAuditor>(), scope.ServiceProvider.GetRequiredService<IConfiguration>());
        return (storage, client, m, scope);
    }

    [Fact]
    public async Task Background_queue_reset_deletes_only_waiting_jobs_of_that_queue()
    {
        if (!LocalDbAudit.Available) return;
        var (storage, client, m, scope) = Jobs();
        using var _ = scope;
        for (var i = 0; i < 3; i++) client.Create(Hangfire.Common.Job.FromExpression(() => Noop("a")), new EnqueuedState("default"));
        for (var i = 0; i < 2; i++) client.Create(Hangfire.Common.Job.FromExpression(() => Noop("b")), new EnqueuedState(AzsJobService.ScanQueue));
        var scheduled = client.Create(Hangfire.Common.Job.FromExpression(() => Noop("later")), new ScheduledState(TimeSpan.FromHours(1)));

        var st = System.Text.Json.JsonSerializer.SerializeToElement(m.Status(), ReportScheduler.Services.ZnodeUpgrade.ZupText.Json);
        var queues = st.GetProperty("queues").EnumerateArray().ToDictionary(q => q.GetProperty("name").GetString()!, q => q);
        Assert.Equal(3, queues["default"].GetProperty("waiting").GetInt64());
        Assert.Equal(2, queues[AzsJobService.ScanQueue].GetProperty("waiting").GetInt64());
        Assert.Contains("Noop", queues["default"].GetProperty("jobs")[0].GetProperty("job").GetString());
        Assert.Contains(AzsJobService.DeleteQueue, queues.Keys);                          // every queue of the app is listed, even empty

        await Assert.ThrowsAsync<JobMaintenanceException>(() => m.ResetQueueAsync(new JobQueueResetBody("default", "nope"), _k.Admin, default));
        await Assert.ThrowsAsync<JobMaintenanceException>(() => m.ResetQueueAsync(new JobQueueResetBody("critical", "RESET"), _k.Admin, default));   // not one of ours

        var (deleted, _) = await m.ResetQueueAsync(new JobQueueResetBody("default", "RESET"), _k.Admin, default);
        Assert.Equal(3, deleted);
        var mon = storage.GetMonitoringApi();
        Assert.Equal(0, mon.EnqueuedCount("default"));
        Assert.Equal(2, mon.EnqueuedCount(AzsJobService.ScanQueue));                     // other queue untouched
        Assert.Equal("Scheduled", storage.GetConnection().GetJobData(scheduled)!.State); // scheduled jobs untouched
        Assert.True(await Use(sp => sp.GetRequiredService<AppDbContext>().MonitorAudit.AnyAsync(a => a.Action == "JobQueueReset")));
    }

    [Fact]
    public async Task Background_queue_reset_of_a_storage_queue_also_stops_its_runs()
    {
        if (!LocalDbAudit.Available) return;
        var (storage, client, m, scope) = Jobs();
        using var _ = scope;
        var preview = await Add("Preview", "Queued", true, DateTime.UtcNow);
        var exec = await Add("Execute", "Queued", true, DateTime.UtcNow);
        client.Create(Hangfire.Common.Job.FromExpression(() => Noop("scan")), new EnqueuedState(AzsJobService.ScanQueue));
        var (deleted, stopped) = await m.ResetQueueAsync(new JobQueueResetBody(AzsJobService.ScanQueue, "RESET"), _k.Admin, default);
        Assert.Equal(1, deleted); Assert.Equal(1, stopped);
        Assert.Equal("Stopped", (await Get(preview.Id)).Status);
        Assert.Equal("Queued", (await Get(exec.Id)).Status);                              // the delete queue is separate
    }

    [Fact]
    public async Task Background_counters_reset_and_history_cleanup()
    {
        if (!LocalDbAudit.Available) return;
        var (storage, client, m, scope) = Jobs();
        using var _ = scope;
        // a finished job of each kind: one succeeds and one fails on a real worker, one is deleted
        using (var server = new BackgroundJobServer(new BackgroundJobServerOptions { WorkerCount = 1, Queues = new[] { "default" }, SchedulePollingInterval = TimeSpan.FromSeconds(1) }, storage))
        {
            var ok = client.Create(Hangfire.Common.Job.FromExpression(() => Noop("ok")), new EnqueuedState());
            var bad = client.Create(Hangfire.Common.Job.FromExpression(() => Boom()), new EnqueuedState());
            for (var i = 0; i < 60; i++)
            {
                using var c = storage.GetConnection();
                if (c.GetJobData(ok)?.State == "Succeeded" && c.GetJobData(bad)?.State is "Failed" or "Scheduled") break;
                await Task.Delay(500);
            }
        }
        var gone = client.Create(Hangfire.Common.Job.FromExpression(() => Noop("gone")), new EnqueuedState("default"));
        client.Delete(gone);
        var stats = storage.GetMonitoringApi().GetStatistics();
        Assert.True(stats.Succeeded >= 1); Assert.True(stats.Deleted >= 1);

        await m.ResetCountersAsync(_k.Admin, default);
        stats = storage.GetMonitoringApi().GetStatistics();
        Assert.Equal(0, stats.Succeeded); Assert.Equal(0, stats.Deleted);

        // history cleanup: nothing is old enough yet
        await Assert.ThrowsAsync<JobMaintenanceException>(() => m.ClearHistoryAsync(new JobHistoryClearBody(7, false, false, false, "DELETE"), _k.Admin, default));
        await Assert.ThrowsAsync<JobMaintenanceException>(() => m.ClearHistoryAsync(new JobHistoryClearBody(7, true, true, true, "delete"), _k.Admin, default));
        Assert.Equal(0, await m.ClearHistoryAsync(new JobHistoryClearBody(7, true, true, true, "DELETE"), _k.Admin, default));

        // make them 10 days old, and add a waiting job of the same age that must survive
        var waiting = client.Create(Hangfire.Common.Job.FromExpression(() => Noop("wait")), new EnqueuedState("default"));
        await using (var c = new SqlConnection(_k.Cs)) { await c.OpenAsync(); await new SqlCommand("UPDATE [HangFire].[Job] SET CreatedAt = DATEADD(day, -10, GETUTCDATE())", c).ExecuteNonQueryAsync(); }
        var deletedOnly = await m.ClearHistoryAsync(new JobHistoryClearBody(7, false, true, false, "DELETE"), _k.Admin, default);
        Assert.Equal(1, deletedOnly);
        var rest = await m.ClearHistoryAsync(new JobHistoryClearBody(7, true, true, true, "DELETE"), _k.Admin, default);
        Assert.True(rest >= 1);
        using (var c = storage.GetConnection())
        {
            Assert.Null(c.GetJobData(gone));
            Assert.Equal("Enqueued", c.GetJobData(waiting)!.State);                       // a waiting job is never history
        }
        await using (var c = new SqlConnection(_k.Cs))
        {
            await c.OpenAsync();
            Assert.Equal(0, (int)(await new SqlCommand("SELECT COUNT(*) FROM [HangFire].[State] s WHERE NOT EXISTS (SELECT 1 FROM [HangFire].[Job] j WHERE j.Id = s.JobId)", c).ExecuteScalarAsync())!);   // state history went with the jobs
        }
        var actions = await Use(sp => sp.GetRequiredService<AppDbContext>().MonitorAudit.Select(a => a.Action).ToListAsync());
        Assert.Contains("JobCountersReset", actions); Assert.Contains("JobHistoryCleared", actions);
    }
}
