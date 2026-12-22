using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

public sealed class LocalDbTheoryAttribute : TheoryAttribute
{
    public LocalDbTheoryAttribute() { if (!LocalDbAudit.Available) Skip = "SQL Server LocalDB is not available on this machine."; }
}

/// <summary>End-to-end behaviour of the DBA pipeline against a real SQL Server: findings, incidents, outbox, leases, permissions, secrets.</summary>
[Collection("LocalDb")]
public class DbaPipelineScenarios : IAsyncLifetime
{
    private readonly DbaKit _k = new();
    private static DateTime Now => DbaKit.Now;
    public Task InitializeAsync() => _k.InitializeAsync();
    public Task DisposeAsync() => _k.DisposeAsync();

    private async Task<int> TargetWithMissedFullAsync(string env = "Production", DateTime? logsUntil = null)
    {
        var tid = await _k.SeedTargetAsync(env: env);
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, Now);
        await _k.SeedDatabaseAsync(tid);
        await _k.SeedBackupsAsync(tid, thisSundayFull: false, logsUntil: logsUntil);
        return tid;
    }

    private async Task SeedDiskSamples(int tid, string mount, double total, Func<int, double> free, int hours = 96)
    {
        await using var scope = _k.Scope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        for (var i = 0; i <= hours; i++)
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = mount, Value = total, Value2 = free(i), CollectedUtc = Now.AddHours(-hours + i) });
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- #1 missed Sunday full -> incident + notification
    [LocalDbFact]
    public async Task Missed_sunday_full_opens_one_critical_incident_and_queues_one_email()
    {
        var tid = await TargetWithMissedFullAsync();
        await _k.SeedRouteAsync();
        await _k.Eval(tid, "backup", Now);
        var one = Assert.Single(await _k.Q(db => db.DbaIncidents.Where(i => i.TargetId == tid).ToListAsync()));
        Assert.Equal(DbaSeverity.Critical, one.Severity);
        Assert.Equal(IncidentStatus.Open, one.Status);
        Assert.Equal(RuleIds.BackupFull, one.RuleId);
        Assert.Equal("Sales", one.DatabaseName);
        var msg = Assert.Single(await _k.Q(db => db.DbaOutbox.ToListAsync()));
        Assert.Equal("Opened", msg.Kind);
        Assert.Contains("Full backup", msg.Subject);
    }

    // ---------------------------------------------------------------- #8 no duplicate alerts
    [LocalDbFact]
    public async Task Repeated_evaluations_do_not_duplicate_incidents_or_messages()
    {
        var tid = await TargetWithMissedFullAsync();
        await _k.SeedRouteAsync();
        for (var i = 0; i < 4; i++) await _k.Eval(tid, "backup", Now.AddMinutes(i));
        Assert.Equal(1, await _k.Q(db => db.DbaIncidents.CountAsync(i => i.TargetId == tid)));
        Assert.Equal(1, await _k.Q(db => db.DbaOutbox.CountAsync()));
        Assert.Equal(1, await _k.Q(db => db.DbaFindings.CountAsync(f => f.TargetId == tid && f.RuleId == RuleIds.BackupFull)));
    }

    // ---------------------------------------------------------------- #7 one disk incident per volume
    [LocalDbFact]
    public async Task One_disk_incident_per_volume_even_with_several_findings()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.Disk, Now);
        // D: 90% used and growing fast (utilization and forecast findings); E: 92% used and flat; C: healthy at 40%.
        await SeedDiskSamples(tid, "D:\\", 1000, i => 200 - i * 1.0);
        await SeedDiskSamples(tid, "E:\\", 1000, _ => 80);
        await SeedDiskSamples(tid, "C:\\", 500, _ => 300);
        await _k.SeedRouteAsync();
        await _k.Eval(tid, "disk", Now); await _k.Eval(tid, "disk", Now.AddMinutes(10));
        var incidents = await _k.Q(db => db.DbaIncidents.Where(i => i.TargetId == tid).ToListAsync());
        Assert.Equal(2, incidents.Count);                                                  // D: and E:, not C:
        Assert.Equal(2, incidents.Select(i => i.DedupeKey).Distinct().Count());
        var dFindings = await _k.Q(db => db.DbaFindings.Where(f => f.TargetId == tid && f.ObjectName == "D:\\").ToListAsync());
        Assert.True(dFindings.Count >= 2, "D: should have both a utilization and a forecast finding");
        Assert.Equal(1, incidents.Count(i => i.DedupeKey.EndsWith("D:\\")));              // ...but only one incident
    }

    [LocalDbFact]
    public async Task Disk_seventy_one_percent_is_a_warning_after_two_samples()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.Disk, Now);
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = "D:\\", Value = 1000, Value2 = 290, CollectedUtc = Now.AddMinutes(-10) });
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = "D:\\", Value = 1000, Value2 = 290, CollectedUtc = Now });
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "disk", Now.AddMinutes(-10));
        Assert.Empty(await _k.Q(db => db.DbaIncidents.ToListAsync()));                     // sustained: one sample above the line is not enough
        await _k.Eval(tid, "disk", Now);
        Assert.Equal(DbaSeverity.Warning, Assert.Single(await _k.Q(db => db.DbaIncidents.ToListAsync())).Severity);
    }

    [LocalDbFact]
    public async Task Emergency_disk_level_opens_immediately_without_waiting_for_a_second_sample()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.Disk, Now);
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = "D:\\", Value = 1000, Value2 = 20, CollectedUtc = Now });   // 98% used
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "disk", Now);
        Assert.Equal(DbaSeverity.Emergency, Assert.Single(await _k.Q(db => db.DbaIncidents.ToListAsync())).Severity);
    }

    // ---------------------------------------------------------------- #9 escalation and resolution
    [LocalDbFact]
    public async Task Unacknowledged_incident_escalates_then_resolves_with_a_recovery_message()
    {
        var tid = await TargetWithMissedFullAsync(logsUntil: Now.AddMinutes(40));
        await _k.SeedRouteAsync(escalateAfter: 30);
        await _k.Eval(tid, "backup", Now);

        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaIncidentManager>().SweepAsync(Now.AddMinutes(31), default);
        var inc = Assert.Single(await _k.Q(db => db.DbaIncidents.ToListAsync()));
        Assert.Equal(IncidentStatus.Escalated, inc.Status);
        Assert.Equal(1, inc.EscalationLevel);
        Assert.Equal("oncall@example.test", Assert.Single(await _k.Q(db => db.DbaOutbox.Where(o => o.Kind == "Escalated").ToListAsync())).Recipients);

        // The full backup finally completes: two clean evaluations (the default hysteresis) resolve the incident.
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaBackupObservations.Add(new DbaBackupObservation { TargetId = tid, DatabaseName = "Sales", BackupSetId = 9999, Type = "D", StartUtc = Now.AddMinutes(-5), FinishUtc = Now.AddMinutes(-1), FirstLsn = 100, LastLsn = 200, CheckpointLsn = 190, DatabaseBackupLsn = 190 });
            await db.SaveChangesAsync();
        }
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, Now.AddMinutes(32));         // fresh evidence, as the scheduler would have collected
        await _k.Eval(tid, "backup", Now.AddMinutes(32));
        var mid = await _k.Q(db => db.DbaIncidents.ToListAsync());
        Assert.True(mid.Count == 1, "incidents: " + string.Join("; ", mid.Select(i => $"{i.DedupeKey} {i.RuleId} {i.Severity} {i.Status}: {i.Title}")));
        Assert.Equal(IncidentStatus.Escalated, mid[0].Status);   // one clean pass is not enough
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, Now.AddMinutes(33));
        await _k.Eval(tid, "backup", Now.AddMinutes(33));
        var resolved = await _k.Q(db => db.DbaIncidents.SingleAsync());
        var stillActive = string.Join("; ", (await _k.Q(db => db.DbaFindings.Where(f => f.Active).ToListAsync())).Select(f => $"{f.RuleId}/{f.ObjectName}/{f.Severity} hits={f.ConsecutiveHits} clears={f.ConsecutiveClears}: {f.Summary}"));
        Assert.True(resolved.Status == IncidentStatus.Resolved, "still active: " + stillActive);
        Assert.NotNull(resolved.ResolvedUtc);
        Assert.Contains(await _k.Q(db => db.DbaOutbox.ToListAsync()), o => o.Kind == "Recovered");
        Assert.Contains(await _k.Q(db => db.DbaIncidentEvents.ToListAsync()), e => e.Kind == "Resolved");
    }

    [LocalDbFact]
    public async Task Acknowledged_incident_gets_no_reminders_or_escalation()
    {
        var tid = await TargetWithMissedFullAsync();
        await _k.SeedRouteAsync(escalateAfter: 30);
        await _k.Eval(tid, "backup", Now);
        var id = (await _k.Q(db => db.DbaIncidents.SingleAsync())).Id;
        using (var scope = _k.Scope()) Assert.Null(await scope.ServiceProvider.GetRequiredService<DbaIncidentManager>().AcknowledgeAsync(id, "alice", "looking", default));
        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaIncidentManager>().SweepAsync(Now.AddHours(5), default);
        Assert.Equal(IncidentStatus.Acknowledged, (await _k.Q(db => db.DbaIncidents.SingleAsync())).Status);
        Assert.Equal(1, await _k.Q(db => db.DbaOutbox.CountAsync()));                       // only the original Opened message
        Assert.Contains(await _k.Q(db => db.DbaAuditEvents.ToListAsync()), a => a.Action == "IncidentAcknowledged" && a.UserName == "alice");
    }

    [LocalDbFact]
    public async Task Open_incident_sends_reminders_on_schedule()
    {
        var tid = await TargetWithMissedFullAsync();
        await _k.SeedRouteAsync(escalateAfter: 600);
        await _k.Eval(tid, "backup", Now);
        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaIncidentManager>().SweepAsync(Now.AddMinutes(59), default);
        Assert.Equal(0, await _k.Q(db => db.DbaOutbox.CountAsync(o => o.Kind == "Reminder")));
        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaIncidentManager>().SweepAsync(Now.AddMinutes(61), default);
        Assert.Equal(1, await _k.Q(db => db.DbaOutbox.CountAsync(o => o.Kind == "Reminder")));
    }

    [LocalDbFact]
    public async Task A_problem_returning_inside_the_cooldown_reopens_the_same_incident_quietly()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.Disk, Now);
        await _k.SeedRouteAsync();
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = "D:\\", Value = 1000, Value2 = 20, CollectedUtc = Now });
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "disk", Now);                                                    // opens (Emergency, immediate)
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = "D:\\", Value = 1000, Value2 = 600, CollectedUtc = Now.AddMinutes(5) });
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "disk", Now.AddMinutes(5)); await _k.Eval(tid, "disk", Now.AddMinutes(6));   // clears: resolved
        Assert.Equal(IncidentStatus.Resolved, (await _k.Q(db => db.DbaIncidents.SingleAsync())).Status);
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = "D:\\", Value = 1000, Value2 = 20, CollectedUtc = Now.AddMinutes(10) });
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "disk", Now.AddMinutes(10));
        var inc = Assert.Single(await _k.Q(db => db.DbaIncidents.ToListAsync()));          // still one incident
        Assert.Equal(IncidentStatus.Open, inc.Status);
        Assert.Contains(await _k.Q(db => db.DbaIncidentEvents.ToListAsync()), e => e.Kind == "Reopened");
        Assert.Equal(0, await _k.Q(db => db.DbaOutbox.CountAsync(o => o.CreatedUtc > Now.AddMinutes(7) && o.Kind == "Opened")));
    }

    // ---------------------------------------------------------------- #10 collector failure -> Unknown / Stale, never Healthy
    [LocalDbFact]
    public async Task Stale_backup_data_holds_findings_and_reports_a_stale_collector()
    {
        var tid = await TargetWithMissedFullAsync();
        await _k.SeedRouteAsync();
        await _k.Eval(tid, "backup", Now);
        Assert.Single(await _k.Q(db => db.DbaIncidents.ToListAsync()));

        // Two hours later nothing new has been collected (interval 180 s, stale after 3 intervals): findings stay, staleness is reported.
        var later = Now.AddHours(2);
        await _k.Eval(tid, "backup", later);
        Assert.Single(await _k.Q(db => db.DbaFindings.Where(f => f.RuleId == RuleIds.BackupFull && f.Active).ToListAsync()));   // held, not cleared
        await _k.Eval(tid, "collectors", later);
        var f = Assert.Single(await _k.Q(db => db.DbaFindings.Where(x => x.RuleId == RuleIds.CollectorFailed && x.Active).ToListAsync()));
        Assert.Equal(DbaStatus.Stale, f.Status);
        Assert.Equal(Collectors.BackupHistory, f.ObjectName);
    }

    [LocalDbFact]
    public async Task Repeated_collector_failures_report_unknown_with_the_error()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.Disk, Now, "Failed", "The wait operation timed out.");
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaCollectorSchedules.Add(new DbaCollectorSchedule { TargetId = tid, Collector = Collectors.Disk, ConsecutiveFailures = 3, NextDueUtc = Now });
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "collectors", Now);
        var f = Assert.Single(await _k.Q(db => db.DbaFindings.ToListAsync()));
        Assert.Equal(DbaStatus.Unknown, f.Status);
        Assert.Contains("timed out", f.Summary);
    }

    [LocalDbFact]
    public async Task Unreachable_server_is_critical_and_hides_downstream_noise()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.Availability, Now, "Failed", "A network-related error occurred.");
        await _k.SeedRunAsync(tid, Collectors.Disk, Now.AddDays(-2));                       // would be stale, but the cause is the outage
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaCollectorSchedules.Add(new DbaCollectorSchedule { TargetId = tid, Collector = Collectors.Availability, ConsecutiveFailures = 3, NextDueUtc = Now });
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "availability", Now); await _k.Eval(tid, "collectors", Now);
        var f = Assert.Single(await _k.Q(db => db.DbaFindings.ToListAsync()));
        Assert.Equal(RuleIds.Availability, f.RuleId);
        Assert.Equal(DbaStatus.Unreachable, f.Status);
        Assert.Equal(DbaSeverity.Critical, f.Severity);
    }

    [LocalDbFact]
    public async Task One_failed_availability_check_is_not_yet_unreachable()
    {
        var tid = await _k.SeedTargetAsync();
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaCollectorSchedules.Add(new DbaCollectorSchedule { TargetId = tid, Collector = Collectors.Availability, ConsecutiveFailures = 1, NextDueUtc = Now });
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "availability", Now);
        Assert.Empty(await _k.Q(db => db.DbaFindings.ToListAsync()));
    }

    // ---------------------------------------------------------------- #12 / #13 Managed Instance never runs the backup schedule or disk collectors
    [LocalDbTheory]
    [InlineData(PlatformClass.ManagedInstance)]
    public async Task Managed_instance_never_runs_backup_or_disk_collectors_and_produces_no_backup_findings(string platform)
    {
        var tid = await _k.SeedTargetAsync(platform);    // the connection string points nowhere: an attempt to connect would surface as Failed, not Unsupported
        using (var scope = _k.Scope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<DbaCollectionService>();
            Assert.Equal("Unsupported", (await svc.RunAsync(tid, Collectors.BackupHistory, default)).Status);
            Assert.Equal("Unsupported", (await svc.RunAsync(tid, Collectors.Disk, default)).Status);
        }
        await _k.SeedDatabaseAsync(tid, "Sales");
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, Now);
        await _k.Eval(tid, "backup", Now); await _k.Eval(tid, "disk", Now);
        Assert.DoesNotContain(await _k.Q(db => db.DbaFindings.ToListAsync()), f => f.RuleId.StartsWith("BKP-") || f.RuleId.StartsWith("DISK-"));
        Assert.Empty(await _k.Q(db => db.DbaBackupGaps.ToListAsync()));
    }

    [Fact]
    public void Capability_matrix_applies_backup_and_space_to_hosted_sql_server_and_azure_sql_database()
    {
        // Azure SQL Database: its automated backups and its database space are checked
        foreach (var p in new[] { PlatformClass.OnPrem, PlatformClass.AzureVm, PlatformClass.AzureSqlDatabase, PlatformClass.Hyperscale, PlatformClass.ElasticPool })
        { Assert.True(DbaCapabilityMatrix.Applies(Collectors.BackupHistory, p)); Assert.True(DbaCapabilityMatrix.Applies(Collectors.Disk, p)); }
        foreach (var p in new[] { PlatformClass.ManagedInstance, PlatformClass.Unknown })
        {
            Assert.False(DbaCapabilityMatrix.Applies(Collectors.BackupHistory, p));
            Assert.False(DbaCapabilityMatrix.Applies(Collectors.Disk, p));
            Assert.True(DbaCapabilityMatrix.Applies(Collectors.Availability, p));
            Assert.NotNull(DbaCapabilityMatrix.NotApplicableReason(Collectors.BackupHistory, p));
        }
    }

    [LocalDbFact]
    public async Task Azure_sql_database_backups_are_judged_on_recency_not_on_a_schedule()
    {
        var tid = await _k.SeedTargetAsync(PlatformClass.AzureSqlDatabase);
        await _k.SeedDatabaseAsync(tid, "Sales");
        using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var id = -1;
            void B(string type, DateTime finish) => db.DbaBackupObservations.Add(new DbaBackupObservation { TargetId = tid, BackupSetId = id--, DatabaseName = "Sales", Type = type, StartUtc = finish.AddMinutes(-1), FinishUtc = finish, StartLocal = finish, FinishLocal = finish, RecoveryModel = "FULL", DeviceType = "Azure automated backup", CollectedUtc = Now });
            B("D", Now.AddDays(-3)); B("I", Now.AddHours(-10));
            for (var m = 180; m < 600; m += 10) B("L", Now.AddMinutes(-m));     // the newest log backup is 3 hours old
            await db.SaveChangesAsync();
        }
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, Now);
        await _k.Eval(tid, "backup", Now);
        var f = await _k.Q(db => db.DbaFindings.Where(x => x.TargetId == tid && x.Active).ToListAsync());
        var stale = Assert.Single(f, x => x.RuleId.StartsWith("BKP-"));
        Assert.Equal(RuleIds.BackupFreshness, stale.RuleId);
        Assert.Contains("log backup", stale.Title);
        Assert.Empty(await _k.Q(db => db.DbaBackupGaps.ToListAsync()));      // no Sunday-schedule "missed" backups for a service that sets its own schedule
    }

    [LocalDbFact]
    public async Task Azure_sql_database_space_is_judged_by_percent_of_its_maximum_size_only()
    {
        var tid = await _k.SeedTargetAsync(PlatformClass.AzureSqlDatabase);
        using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // a 2 GB database half full has "less than 20 GB free" but is fine; a 10 GB one at 96% is not
            db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = "Small", Value = 2, Value2 = 1, CollectedUtc = Now.AddMinutes(-1) });
            foreach (var m in new[] { 20, 10, 1 }) db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "disk.volume", Scope = "Full", Value = 10, Value2 = 0.4, CollectedUtc = Now.AddMinutes(-m) });
            await db.SaveChangesAsync();
        }
        await _k.SeedRunAsync(tid, Collectors.Disk, Now);
        await _k.Eval(tid, "disk", Now);
        var f = await _k.Q(db => db.DbaFindings.Where(x => x.TargetId == tid && x.Active).ToListAsync());
        Assert.DoesNotContain(f, x => x.ObjectName == "Small");
        var full = Assert.Single(f, x => x.ObjectName == "Full");
        Assert.StartsWith("Database Full", full.Title);
    }

    // ---------------------------------------------------------------- #14 missing permissions are actionable
    [LocalDbFact]
    public async Task Missing_permission_is_reported_with_a_reviewable_grant_script()
    {
        var tid = await _k.SeedTargetAsync();
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaCapabilities.Add(new DbaCapability { TargetId = tid, Key = Cap.BackupHistory, Status = CapStatus.PermissionMissing, Detail = "Permission denied.", Remediation = "USE msdb; GRANT SELECT ON dbo.backupset TO [monitor_user];" });
            await db.SaveChangesAsync();
        }
        using (var scope = _k.Scope())
        {
            var run = await scope.ServiceProvider.GetRequiredService<DbaCollectionService>().RunAsync(tid, Collectors.BackupHistory, default);
            Assert.Equal("PermissionMissing", run.Status);
            Assert.Contains("GRANT SELECT", run.Error);
        }
        await _k.Eval(tid, "collectors", Now);
        var f = Assert.Single(await _k.Q(db => db.DbaFindings.ToListAsync()));
        Assert.Equal(DbaStatus.PermissionMissing, f.Status);
        Assert.Contains("GRANT SELECT", RecommendationDetail.FromJson(f.DetailJson)!.ReviewScript);
    }

    // ---------------------------------------------------------------- #16 notification retry visibility
    [LocalDbFact]
    public async Task Failed_notification_stays_visible_retries_with_backoff_then_dead_letters_and_can_be_retried_by_hand()
    {
        var tid = await TargetWithMissedFullAsync();
        await _k.SeedRouteAsync();
        await _k.Eval(tid, "backup", Now);
        _k.Fake.Behavior = _ => new SendResult(false, "550 mailbox unavailable");
        var t = Now;
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            using var scope = _k.Scope();
            await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync("w1", default, t);
            var m = await _k.Q(db => db.DbaOutbox.SingleAsync());
            Assert.Equal(attempt, m.Attempts);
            Assert.Contains("550", m.LastError);
            if (attempt < 6) { Assert.Equal("Failed", m.Status); Assert.True(m.NextAttemptUtc > t); t = m.NextAttemptUtc.AddSeconds(1); }
            else Assert.Equal("DeadLetter", m.Status);
        }
        Assert.Equal(6, await _k.Q(db => db.DbaDeliveryAttempts.CountAsync()));
        using (var scope = _k.Scope()) Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync("w1", default, t.AddHours(5)));   // a dead letter is not retried by itself

        _k.Fake.Behavior = _ => new SendResult(true);
        var id = (await _k.Q(db => db.DbaOutbox.SingleAsync())).Id;
        using (var scope = _k.Scope()) Assert.Null(await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RetryAsync(id, "alice", default));
        using (var scope = _k.Scope()) Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync("w1", default, DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal("Sent", (await _k.Q(db => db.DbaOutbox.SingleAsync())).Status);
        Assert.Contains(await _k.Q(db => db.DbaAuditEvents.ToListAsync()), a => a.Action == "NotificationRetried" && a.UserName == "alice");
    }

    [Fact]
    public void Backoff_grows_exponentially_with_a_cap()
    {
        var rnd = new Random(1);
        var b = Enumerable.Range(1, 10).Select(n => DbaOutboxDispatcher.Backoff(n, rnd).TotalSeconds).ToList();
        Assert.InRange(b[0], 27, 33); Assert.InRange(b[1], 54, 66); Assert.InRange(b[2], 108, 132);
        Assert.All(b, x => Assert.True(x <= 3600 * 1.1));
        Assert.InRange(b[9], 3240, 3960);
    }

    [LocalDbFact]
    public async Task Storm_protection_groups_excess_messages_into_a_digest()
    {
        await _k.SeedTargetAsync();
        var ch = await _k.SeedRouteAsync();
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var i = 0; i < 30; i++) db.DbaOutbox.Add(new DbaOutbox { ChannelId = ch, Kind = "Opened", Subject = $"alert {i}", Body = "x", Recipients = "dba@example.test", Status = "Pending", NextAttemptUtc = Now, CreatedUtc = Now, DedupeKey = "storm" + i });
            await db.SaveChangesAsync();
        }
        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync("w1", default, Now);
        Assert.Equal(10, _k.Fake.Sent.Count);                                               // the per-minute budget
        var rows = await _k.Q(db => db.DbaOutbox.ToListAsync());
        Assert.Contains(rows, r => r.Kind == "Digest");
        Assert.True(rows.Count(r => r.Status == "Digested") >= 20);
    }

    // ---------------------------------------------------------------- #17 maintenance suppression: audited and expiring
    [LocalDbFact]
    public async Task Maintenance_window_suppresses_audits_and_expires()
    {
        var tid = await TargetWithMissedFullAsync();
        await _k.SeedRouteAsync();
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DbaMaintenanceWindows.Add(new DbaMaintenanceWindow { Name = "Patching", Scope = "Instance", ScopeKey = tid.ToString(), Kind = "OneOff", StartUtc = Now.AddMinutes(-10), EndUtc = Now.AddMinutes(50), Reason = "Monthly patching", CreatedBy = "bob" });
            await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "backup", Now);
        var inc = await _k.Q(db => db.DbaIncidents.SingleAsync());
        Assert.Equal(IncidentStatus.Suppressed, inc.Status);
        Assert.Contains("Patching", inc.SuppressionReason);
        Assert.Equal(0, await _k.Q(db => db.DbaOutbox.CountAsync()));                       // no message while suppressed
        Assert.Contains(await _k.Q(db => db.DbaAuditEvents.ToListAsync()), a => a.Action == "IncidentSuppressed");

        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaIncidentManager>().SweepAsync(Now.AddMinutes(61), default);   // the window is over
        Assert.Equal(IncidentStatus.Open, (await _k.Q(db => db.DbaIncidents.SingleAsync())).Status);
        Assert.Equal(1, await _k.Q(db => db.DbaOutbox.CountAsync()));                       // the problem outlived the window: now it is announced
    }

    [Fact]
    public void Weekly_maintenance_window_matches_in_its_time_zone()
    {
        var w = new DbaMaintenanceWindow { Name = "Sun patch", Kind = "Weekly", WeeklyDays = "Sun", WeeklyStartLocal = "01:00", DurationMinutes = 120, TimeZoneId = "UTC", Enabled = true };
        Assert.NotNull(MaintenanceMatcher.ActiveUntil(w, new DateTime(2026, 10, 25, 2, 0, 0, DateTimeKind.Utc)));    // Sunday 02:00
        Assert.Null(MaintenanceMatcher.ActiveUntil(w, new DateTime(2026, 10, 25, 3, 30, 0, DateTimeKind.Utc)));      // after it ended
        Assert.Null(MaintenanceMatcher.ActiveUntil(w, new DateTime(2026, 10, 26, 2, 0, 0, DateTimeKind.Utc)));       // Monday
        w.Enabled = false;
        Assert.Null(MaintenanceMatcher.ActiveUntil(w, new DateTime(2026, 10, 25, 2, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Maintenance_window_scopes_match_the_right_objects()
    {
        var w = new DbaMaintenanceWindow { Scope = "Database", ScopeKey = "7|Sales" };
        Assert.True(MaintenanceMatcher.Applies(w, 7, "Production", "Sales"));
        Assert.False(MaintenanceMatcher.Applies(w, 7, "Production", "Other"));
        Assert.False(MaintenanceMatcher.Applies(w, 8, "Production", "Sales"));
        Assert.True(MaintenanceMatcher.Applies(new DbaMaintenanceWindow { Scope = "Environment", ScopeKey = "Test" }, 1, "test", null));
        Assert.False(MaintenanceMatcher.Applies(new DbaMaintenanceWindow { Scope = "Environment", ScopeKey = "Test" }, 1, "Production", null));
        Assert.True(MaintenanceMatcher.Applies(new DbaMaintenanceWindow { Scope = "All" }, 1, "x", null));
    }

    [LocalDbFact]
    public async Task Agreed_exception_requires_a_reason_expires_and_is_audited()
    {
        var tid = await TargetWithMissedFullAsync();
        await _k.SeedRouteAsync();
        await _k.Eval(tid, "backup", Now);
        var id = (await _k.Q(db => db.DbaIncidents.SingleAsync())).Id;
        using var scope = _k.Scope();
        var mgr = scope.ServiceProvider.GetRequiredService<DbaIncidentManager>();
        Assert.NotNull(await mgr.SuppressAsync(id, "alice", DateTime.UtcNow.AddDays(1), "  ", default));                  // reason required
        Assert.NotNull(await mgr.SuppressAsync(id, "alice", DateTime.UtcNow.AddDays(-1), "because", default));            // must end in the future
        Assert.NotNull(await mgr.SuppressAsync(id, "alice", DateTime.UtcNow.AddDays(400), "because", default));           // bounded
        Assert.Null(await mgr.SuppressAsync(id, "alice", DateTime.UtcNow.AddDays(2), "Known issue, ticket 123", default));
        Assert.Equal(IncidentStatus.Suppressed, (await _k.Q(db => db.DbaIncidents.SingleAsync())).Status);
        Assert.Contains(await _k.Q(db => db.DbaAuditEvents.ToListAsync()), a => a.Action == "SuppressionCreated" && a.Detail!.Contains("ticket 123"));
    }

    // ---------------------------------------------------------------- #19 multiple workers never duplicate work
    [LocalDbFact]
    public async Task Several_workers_claiming_at_once_never_get_the_same_collector_run()
    {
        for (var i = 0; i < 30; i++) await _k.SeedTargetAsync(name: "S" + i);
        await using (var scope = _k.Scope()) await DbaScheduler.EnsureScheduleRowsAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), Now.AddMinutes(-5), default);
        var total = await _k.Q(db => db.DbaCollectorSchedules.CountAsync());
        Assert.Equal(30 * 12, total);
        var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(async w =>
        {
            using var scope = _k.Scope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var got = new List<(int, string)>();
            for (var round = 0; round < 60; round++) { var c = await DbaScheduler.ClaimDueAsync(db, "worker" + w, Now.AddMinutes(1), 7, 300, default); if (c.Count == 0) break; got.AddRange(c); }
            return got;
        }));
        var all = claims.SelectMany(x => x).ToList();
        Assert.Equal(total, all.Count);
        Assert.Equal(total, all.Distinct().Count());                                         // no duplicates across workers
    }

    [LocalDbFact]
    public async Task An_expired_lease_is_taken_over_and_a_live_one_is_not()
    {
        await _k.SeedTargetAsync();
        await using (var scope = _k.Scope()) await DbaScheduler.EnsureScheduleRowsAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), Now.AddMinutes(-5), default);
        using var s1 = _k.Scope(); var d1 = s1.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(12, (await DbaScheduler.ClaimDueAsync(d1, "w1", Now, 100, 300, default)).Count);
        Assert.Empty(await DbaScheduler.ClaimDueAsync(d1, "w2", Now.AddSeconds(100), 100, 300, default));                // w1's lease is still valid
        Assert.Equal(12, (await DbaScheduler.ClaimDueAsync(d1, "w2", Now.AddSeconds(400), 100, 300, default)).Count);     // w1 died: the lease expired
    }

    [LocalDbFact]
    public async Task Schedule_rows_are_created_only_for_enabled_connections_and_discovery_is_claimed_first()
    {
        await _k.SeedTargetAsync(enabled: false, name: "off");
        await _k.SeedTargetAsync(enabled: true, name: "on");
        await using var scope = _k.Scope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await DbaScheduler.EnsureScheduleRowsAsync(db, Now.AddMinutes(-5), default);
        Assert.Equal(12, await db.DbaCollectorSchedules.CountAsync());
        var first = await DbaScheduler.ClaimDueAsync(db, "w", Now, 1, 300, default);
        Assert.Equal(Collectors.Inventory, Assert.Single(first).Item2);
    }

    [LocalDbFact]
    public async Task Concurrent_outbox_dispatchers_send_each_message_once()
    {
        await _k.SeedTargetAsync(); var ch = await _k.SeedRouteAsync();
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var i = 0; i < 8; i++) db.DbaOutbox.Add(new DbaOutbox { ChannelId = ch, Kind = "Opened", Subject = "m" + i, Body = "x", Recipients = "a@example.test", Status = "Pending", NextAttemptUtc = Now, CreatedUtc = Now, DedupeKey = "k" + i });
            await db.SaveChangesAsync();
        }
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async w => { using var scope = _k.Scope(); await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync("w" + w, default, Now); }));
        Assert.Equal(8, _k.Fake.Sent.Count);
        Assert.Equal(8, _k.Fake.Sent.Select(m => m.Subject).Distinct().Count());
    }

    [LocalDbFact]
    public async Task The_database_itself_refuses_a_duplicate_active_incident()
    {
        var tid = await _k.SeedTargetAsync();
        await using var scope = _k.Scope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.DbaIncidents.Add(new DbaIncident { DedupeKey = "k", TargetId = tid, RuleId = "R", Title = "t", Status = "Open" }); await db.SaveChangesAsync();
        db.DbaIncidents.Add(new DbaIncident { DedupeKey = "k", TargetId = tid, RuleId = "R", Title = "t", Status = "Open" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.DbaIncidents.Add(new DbaIncident { DedupeKey = "k", TargetId = tid, RuleId = "R", Title = "t", Status = "Resolved" });      // a resolved one with the same key is fine
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- #20 no secrets leaked
    [LocalDbFact]
    public async Task Notifications_audit_and_findings_never_contain_secrets_or_connection_strings()
    {
        const string secret = "Sup3r$ecret-Passw0rd!";
        var tid = await _k.SeedTargetAsync(connectionString: $"Server=nowhere.invalid;Database=master;User ID=svc;Password={secret};Connect Timeout=3");
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, Now);
        await _k.SeedDatabaseAsync(tid); await _k.SeedBackupsAsync(tid, thisSundayFull: false);
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ch = new DbaNotificationChannel { Kind = "Email", Name = "smtp", ConfigJson = "{\"UseAppSmtp\":false,\"Host\":\"smtp.example.test\",\"FromAddress\":\"a@example.test\"}", SecretProtected = _k.Protector.Protect(secret) };
            db.DbaNotificationChannels.Add(ch); await db.SaveChangesAsync();
            db.DbaRoutingRules.Add(new DbaRoutingRule { Name = "r", ChannelId = ch.Id, Recipients = "d@example.test" }); await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "backup", Now);
        _k.Fake.Behavior = _ => new SendResult(false, EmailNotificationProvider.Scrub("auth failed for " + secret, secret));
        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync("w", default, Now);

        var parts = new List<string?>();
        parts.AddRange((await _k.Q(db => db.DbaOutbox.ToListAsync())).Select(o => o.Subject + o.Body + o.Recipients + o.LastError));
        parts.AddRange((await _k.Q(db => db.DbaAuditEvents.ToListAsync())).Select(a => a.Detail));
        parts.AddRange((await _k.Q(db => db.DbaFindings.ToListAsync())).Select(f => f.Summary + f.DetailJson));
        parts.AddRange((await _k.Q(db => db.DbaIncidents.ToListAsync())).Select(i => i.DetailJson + i.Title));
        parts.AddRange((await _k.Q(db => db.DbaIncidentEvents.ToListAsync())).Select(e => e.Text));
        parts.AddRange((await _k.Q(db => db.DbaDeliveryAttempts.ToListAsync())).Select(a => a.Error));
        parts.AddRange((await _k.Q(db => db.DbaCollectorRuns.ToListAsync())).Select(r => r.Error));
        var haystack = string.Join("\n", parts);
        Assert.NotEmpty(haystack);
        Assert.DoesNotContain(secret, haystack);
        Assert.DoesNotContain("Password=", haystack, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("User ID=", haystack, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("D:\\Backup", haystack);                                       // physical backup paths stay out of messages
    }

    [Fact]
    public void Scrub_removes_secrets_and_bounds_length()
    {
        Assert.Equal("login failed for ***", EmailNotificationProvider.Scrub("login failed for hunter22", "hunter22"));
        Assert.Equal(500, EmailNotificationProvider.Scrub(new string('x', 2000), null).Length);
    }

    [Fact]
    public void Notification_text_carries_no_credentials_and_escapes_html()
    {
        var inc = new DbaIncident { Id = 5, TargetId = 1, DatabaseName = "Sales", RuleId = RuleIds.BackupFull, Title = "Full backup missed", Severity = "Critical", Status = "Open", OpenedUtc = Now };
        var d = DbaRuleCatalog.Build(RuleIds.BackupFull, "Sales (Full)", "Critical", "High", new Dictionary<string, string> { ["Scheduled (UTC)"] = "2026-10-25 02:00Z", ["Last error"] = "Password=abc" }, "14d", "msdb", "Full", null, new[] { "No completed backup." }, null);
        var (subject, html) = NotificationFormatter.Build(inc, "Opened", "ProdSql01", "Production", d, "https://dba.example.test", null);
        Assert.StartsWith("[CRITICAL]", subject);
        Assert.Contains("ProdSql01", subject);
        Assert.DoesNotContain("Password=", html);
        Assert.Contains("https://dba.example.test/Dba/Incident?id=5", html);
        var evil = new DbaIncident { Id = 6, TargetId = 1, DatabaseName = "<img src=x onerror=alert(1)>", RuleId = "R", Title = "<b>x</b>", Severity = "Warning", Status = "Open", OpenedUtc = Now };
        var (_, html2) = NotificationFormatter.Build(evil, "Opened", "S", "Test", null, "", null);
        Assert.DoesNotContain("<img", html2);
        Assert.DoesNotContain("<b>x</b>", html2);
    }

    // ---------------------------------------------------------------- severity and unknown handling
    [LocalDbFact]
    public async Task Non_production_critical_findings_are_routed_as_warnings()
    {
        var tid = await TargetWithMissedFullAsync("Development");
        await _k.Eval(tid, "backup", Now);
        Assert.Equal(DbaSeverity.Warning, (await _k.Q(db => db.DbaIncidents.SingleAsync())).Severity);
    }

    [LocalDbFact]
    public async Task Unknown_backup_status_does_not_open_an_incident()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, Now);
        await _k.SeedDatabaseAsync(tid, horizon: false);        // no history horizon recorded: every occurrence is Unknown
        await _k.Eval(tid, "backup", Now);
        Assert.All(await _k.Q(db => db.DbaFindings.ToListAsync()), x => Assert.Equal(DbaStatus.Unknown, x.Status));
        Assert.Empty(await _k.Q(db => db.DbaIncidents.ToListAsync()));
    }

    // ---------------------------------------------------------------- policy persistence
    [LocalDbFact]
    public async Task Policy_overrides_inherit_validate_and_are_audited()
    {
        var tid = await _k.SeedTargetAsync();
        using var scope = _k.Scope();
        var svc = scope.ServiceProvider.GetRequiredService<DbaPolicyService>();
        Assert.Null(await svc.SaveAsync("Global", "", PolicyKeys.Backup, JsonNode.Parse("{\"LogGraceMinutes\":4}")!.AsObject(), null, null, null, "alice", default));
        Assert.Null(await svc.SaveAsync("Instance", tid.ToString(), PolicyKeys.Backup, JsonNode.Parse("{\"DiffGraceMinutes\":25}")!.AsObject(), tid, "Production", null, "alice", default));
        Assert.Null(await svc.SaveAsync("Database", $"{tid}|Sales", PolicyKeys.Backup, JsonNode.Parse("{\"LogGraceMinutes\":9}")!.AsObject(), tid, "Production", "Sales", "alice", default));
        var inst = await svc.EffectiveAsync<BackupPolicy>(PolicyKeys.Backup, tid, "Production", null, default);
        var sales = await svc.EffectiveAsync<BackupPolicy>(PolicyKeys.Backup, tid, "Production", "Sales", default);
        var other = await svc.EffectiveAsync<BackupPolicy>(PolicyKeys.Backup, tid, "Production", "Other", default);
        Assert.Equal((4, 25), (inst.LogGraceMinutes, inst.DiffGraceMinutes));
        Assert.Equal((9, 25), (sales.LogGraceMinutes, sales.DiffGraceMinutes));
        Assert.Equal(4, other.LogGraceMinutes);
        var resolve = await svc.ResolverAsync<BackupPolicy>(PolicyKeys.Backup, tid, "Production", default);
        Assert.Equal(9, resolve("Sales").LogGraceMinutes); Assert.Equal(4, resolve("Other").LogGraceMinutes); Assert.Equal(4, resolve(null).LogGraceMinutes);
        Assert.NotNull(await svc.SaveAsync("Global", "", PolicyKeys.Backup, JsonNode.Parse("{\"FullTime\":\"99:99\"}")!.AsObject(), null, null, null, "alice", default));   // invalid is refused
        Assert.NotNull(await svc.SaveAsync("Global", "", "nonsense", new JsonObject(), null, null, null, "alice", default));
        Assert.Equal(3, await _k.Q(db => db.DbaAuditEvents.CountAsync(a => a.Action == "PolicyChanged" && a.UserName == "alice")));
        Assert.Null(await svc.SaveAsync("Database", $"{tid}|Sales", PolicyKeys.Backup, new JsonObject(), tid, "Production", "Sales", "alice", default));      // empty = remove the override
        Assert.Equal(4, (await svc.EffectiveAsync<BackupPolicy>(PolicyKeys.Backup, tid, "Production", "Sales", default)).LogGraceMinutes);
    }

    [LocalDbFact]
    public async Task Backup_gaps_are_persisted_and_survive_later_evaluations()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, Now); await _k.SeedDatabaseAsync(tid);
        await _k.SeedBackupsAsync(tid);
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var gone = await db.DbaBackupObservations.Where(o => o.Type == "L" && o.StartUtc >= new DateTime(2026, 10, 26, 6, 0, 0, DateTimeKind.Utc) && o.StartUtc < new DateTime(2026, 10, 26, 6, 30, 0, DateTimeKind.Utc)).ToListAsync();
            db.DbaBackupObservations.RemoveRange(gone); await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "backup", Now);
        var gaps = await _k.Q(db => db.DbaBackupGaps.Where(g => g.TargetId == tid && g.Kind == "Log").ToListAsync());
        Assert.True(gaps.Count >= 5, $"expected the missed log occurrences to be stored, got {gaps.Count}");
        Assert.All(gaps, g => Assert.Equal(OccStatus.Missed, g.Status));
        await _k.Eval(tid, "backup", Now.AddMinutes(1));
        Assert.Equal(gaps.Count, await _k.Q(db => db.DbaBackupGaps.CountAsync(g => g.TargetId == tid && g.Kind == "Log")));
    }
}
