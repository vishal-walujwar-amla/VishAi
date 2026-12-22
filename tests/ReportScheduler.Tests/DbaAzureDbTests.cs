using ReportScheduler.Data;
using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

/// <summary>DBA Intelligence on Azure SQL Database: the pure rules (no Azure server is available to the tests; the statements are syntax-checked in AzureSqlSyntaxTests).</summary>
public class DbaAzureDbTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private static BackupFacts Db(string name = "Sales", bool system = false) => new(name, "ONLINE", "FULL", null, null, new DateTime(2026, 1, 1), null, false, system, false, false, null, true);
    private static DbaBackupObservation B(string type, DateTime finish) => new() { DatabaseName = "Sales", Type = type, StartUtc = finish.AddMinutes(-2), FinishUtc = finish };

    [Fact]
    public void Recent_automated_backups_are_healthy_and_managed_by_azure()
    {
        var obs = new[] { B("D", Now.AddDays(-2)), B("I", Now.AddHours(-8)), B("L", Now.AddMinutes(-7)) };
        var r = AzureBackupEngine.Evaluate(Db(), new BackupPolicy(), PlatformClass.AzureSqlDatabase, obs, Now, true);
        Assert.True(r.Applicable);
        Assert.Equal(DbaStatus.Healthy, r.Verdict);
        Assert.Empty(r.Issues);
        Assert.Equal("Managed by Azure", r.ScheduleCompliance);
        Assert.Equal(7, r.Freshness.Single(f => f.Kind == BackupKind.Log).AgeMinutes);
    }

    [Theory]
    [InlineData(90, DbaSeverity.Warning)]
    [InlineData(420, DbaSeverity.Critical)]
    public void An_old_log_backup_is_reported_by_its_age(int minutes, string severity)
    {
        var obs = new[] { B("D", Now.AddDays(-2)), B("L", Now.AddMinutes(-minutes)) };
        var issue = Assert.Single(AzureBackupEngine.Evaluate(Db(), new BackupPolicy(), PlatformClass.AzureSqlDatabase, obs, Now, true).Issues);
        Assert.Equal(RuleIds.BackupFreshness, issue.RuleId);
        Assert.Equal(BackupKind.Log, issue.Kind);
        Assert.Equal(severity, issue.Severity);
    }

    [Fact]
    public void A_full_backup_older_than_eight_days_is_reported()
    {
        var obs = new[] { B("D", Now.AddDays(-9)), B("L", Now.AddMinutes(-5)) };
        var issue = Assert.Single(AzureBackupEngine.Evaluate(Db(), new BackupPolicy(), PlatformClass.AzureSqlDatabase, obs, Now, true).Issues);
        Assert.Equal(BackupKind.Full, issue.Kind);
    }

    [Fact]
    public void No_listed_backups_is_unknown_never_an_alarm_and_master_is_not_checked()
    {
        var none = AzureBackupEngine.Evaluate(Db(), new BackupPolicy(), PlatformClass.AzureSqlDatabase, Array.Empty<DbaBackupObservation>(), Now, true);
        Assert.Equal(DbaStatus.Unknown, none.Verdict);
        Assert.Equal(DbaSeverity.Info, Assert.Single(none.Issues).Severity);
        var master = AzureBackupEngine.Evaluate(Db("master", system: true), new BackupPolicy(), PlatformClass.AzureSqlDatabase, Array.Empty<DbaBackupObservation>(), Now, true);
        Assert.False(master.Applicable);
    }

    [Fact]
    public void Hyperscale_snapshots_are_not_held_to_the_log_backup_cadence()
    {
        var r = AzureBackupEngine.Evaluate(Db(), new BackupPolicy(), PlatformClass.Hyperscale, new[] { B("D", Now.AddDays(-1)) }, Now, true);
        Assert.Equal(DbaStatus.Healthy, r.Verdict);
        Assert.Empty(r.Issues);
    }

    [Fact]
    public void Azure_database_scoped_deadlock_events_are_parsed()
    {
        const string xml = "<RingBufferTarget><event name=\"database_xml_deadlock_report\" package=\"sqlserver\" timestamp=\"2026-12-22T10:00:00.000Z\"><data name=\"xml_report\"><value><deadlock><victim-list><victimProcess id=\"p1\"/></victim-list>" +
            "<process-list><process id=\"p1\" spid=\"55\" currentdbname=\"Sales\"><inputbuf>UPDATE dbo.Orders SET Qty = 1 WHERE Id = 5</inputbuf></process><process id=\"p2\" spid=\"60\" currentdbname=\"Sales\"><inputbuf>UPDATE dbo.Lines SET Qty = 2</inputbuf></process></process-list>" +
            "<resource-list/></deadlock></value></data></event></RingBufferTarget>";
        var d = Assert.Single(DbaCollectionService.ParseRingBufferDeadlocks(xml));
        Assert.Equal(2, d.Processes.Count);
        Assert.Equal(1, d.VictimCount);
    }

    [Fact]
    public void The_same_statement_in_two_databases_is_two_series()
    {
        var t0 = Now.AddMinutes(-5);
        var snaps = new[]
        {
            new QuerySnap("0xAA", "Sales", 10, 100, 100, 1000, 0, 10, null, null, t0, "SELECT 1"),
            new QuerySnap("0xAA", "Sales", 20, 200, 200, 2000, 0, 20, null, null, Now, "SELECT 1"),
            new QuerySnap("0xAA", "Billing", 500, 9000, 9000, 90000, 0, 500, null, null, t0, "SELECT 1"),
            new QuerySnap("0xAA", "Billing", 510, 9100, 9100, 91000, 0, 510, null, null, Now, "SELECT 1"),
        };
        var deltas = QueryAnalyzer.Deltas(snaps);
        Assert.Equal(2, deltas.Count);
        Assert.Equal(10, deltas.Single(d => d.Database == "Sales").Exec);
        Assert.Equal(10, deltas.Single(d => d.Database == "Billing").Exec);
    }

    [Fact]
    public void Azure_space_ignores_absolute_free_space_rules()
    {
        var p = DbaEvaluationService.AzureSpacePolicy(new DiskPolicy());
        Assert.Equal(0, p.WarningFreeGb); Assert.Equal(0, p.CriticalFreeGb); Assert.Equal(0, p.EmergencyFreeGb);
        Assert.Empty(DiskEvaluator.Evaluate(new VolumeSample("Small", 2, 1, Now), Array.Empty<VolumeSample>(), p).Issues);
    }
}
