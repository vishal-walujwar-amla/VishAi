using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Actions;
using ReportScheduler.Services.Monitoring.Alerts;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>
/// A weekly full backup with differentials every few hours and log backups every few minutes is a complete strategy: no "last full backup" warning on any day.
/// </summary>
public sealed class BackupCadenceTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0);

    [Theory]
    [InlineData(2)] [InlineData(5 * 24)] [InlineData(7 * 24 + 6)] [InlineData(8 * 24 - 1)]
    public void A_weekly_full_with_three_hourly_differentials_is_never_reported(int fullHoursAgo) =>
        Assert.Empty(BackupCadence.Judge(Now.AddHours(-fullHoursAgo), Now.AddHours(-Math.Min(fullHoursAgo, 3)), Now.AddMinutes(-5), Now, 7, 26));

    [Fact]
    public void A_missed_weekly_full_is_a_warning_while_differentials_continue_and_critical_when_they_stop()
    {
        var warn = Assert.Single(BackupCadence.Judge(Now.AddDays(-9), Now.AddHours(-2), Now.AddMinutes(-5), Now, 7, 26));
        Assert.Equal(1, warn.Severity); Assert.Contains("9 days ago, later than the weekly full backup (differential and log backups are current)", warn.Text);
        var crit = Assert.Single(BackupCadence.Judge(Now.AddDays(-9), Now.AddDays(-8), Now.AddDays(-8), Now, 7, 26));
        Assert.Equal(2, crit.Severity);
    }

    [Fact]
    public void An_on_time_full_without_differentials_for_too_long_says_so()
    {
        var f = Assert.Single(BackupCadence.Judge(Now.AddDays(-3), null, Now.AddMinutes(-5), Now, 7, 26));
        Assert.Equal(1, f.Severity); Assert.Contains("No full or differential backup for 72 h", f.Text);
        Assert.Equal(2, Assert.Single(BackupCadence.Judge(null, null, null, Now, 7, 26)).Severity);
    }

    [Fact]
    public void A_differential_older_than_the_full_does_not_count()
    {
        // the differential belongs to an older chain: only the full's own age matters
        var f = Assert.Single(BackupCadence.Judge(Now.AddDays(-2), Now.AddDays(-3), null, Now, 7, 26));
        Assert.Contains("48 h", f.Text);
    }

    [Fact]
    public void The_health_check_fills_in_the_interval_from_the_settings()
    {
        var sql = HealthCheckService.ServerChecks.Single(x => x.Name == "Backups").Sql;
        var weekly = HealthCheckService.Prepare(sql);
        Assert.DoesNotContain("__", weekly);
        Assert.Contains("DATEADD(HOUR, -192, GETDATE())", weekly);                 // 7 days + 1 day of grace
        Assert.Contains("a full backup is expected every 7 days", weekly);
        var t = new AlertThresholds { FullBackupDays = 1, BackupMaxHours = 12 }; t.Normalize();
        var daily = HealthCheckService.Prepare(sql, t);
        Assert.Contains("DATEADD(HOUR, -48, GETDATE())", daily); Assert.Contains("DATEADD(HOUR, -12, GETDATE())", daily);
    }
    // ------------------------------------------------------------------ system databases (owner's rule, 2026-12-30)
    [Theory]
    [InlineData("master")] [InlineData("MODEL")] [InlineData("msdb")] [InlineData("tempdb")]
    public void System_databases_are_recognised(string name) => Assert.True(BackupCadence.IsSystemDatabase(name));

    [Fact]
    public void A_user_database_is_not_a_system_database() => Assert.False(BackupCadence.IsSystemDatabase("Sales"));

    [Fact]
    public void A_system_database_without_any_backup_is_not_reported() => Assert.Empty(BackupCadence.JudgeSystem(null, null, Now, 30));

    [Fact]
    public void A_system_database_backed_up_within_the_month_is_fine() => Assert.Empty(BackupCadence.JudgeSystem(Now.AddDays(-29), null, Now, 30));

    [Fact]
    public void A_system_database_backed_up_more_than_a_month_ago_is_a_warning_never_critical()
    {
        var f = Assert.Single(BackupCadence.JudgeSystem(Now.AddDays(-45), null, Now, 30));
        Assert.Equal(1, f.Severity);
        Assert.Contains("45 days", f.Text);
    }

    [Fact]
    public void The_database_list_uses_the_system_rule_for_master()
    {
        var i = new DbHealthItem { Name = "master", State = "ONLINE", Recovery = "SIMPLE", BackupKnown = true, LastCheckDb = Now };
        DatabaseHealthService.Assess(i, SqlPlatform.OnPrem, new AlertThresholds(), Now);
        Assert.Equal("ok", i.Health);   // never backed up: not a warning
        i.LastFull = Now.AddDays(-40);
        DatabaseHealthService.Assess(i, SqlPlatform.OnPrem, new AlertThresholds(), Now);
        Assert.Equal("warn", i.Health);
        Assert.Contains(i.Findings, x => x.StartsWith("System database"));
    }
}

/// <summary>Runs the Health check's backup query against real backups on LocalDB, then ages the history to see each case.</summary>
[Collection("LocalDb")]
public sealed class BackupCadenceLocalDbTests
{
    private static async Task Exec(string sql)
    {
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 }; await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<List<HealthFinding>> FindingsFor(string db)
    {
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        var sql = HealthCheckService.Prepare(HealthCheckService.ServerChecks.Single(x => x.Name == "Backups").Sql);
        var sets = await SqlRunner.RunAsync(c, sql, null, 60, 5000, default);
        return sets.First().Rows.Select(HealthCheckService.ToFinding).Where(f => f.FixParams.TryGetValue("database", out var d) && d == db).ToList();
    }

    [LocalDbFact]
    public async Task Weekly_full_differential_and_log_backups_raise_no_health_check_finding()
    {
        var db = "VishAiBkCad_" + Guid.NewGuid().ToString("N")[..8];
        var dir = Path.GetTempPath();
        var files = new[] { "full", "diff", "log" }.Select(k => Path.Combine(dir, $"{db}_{k}.bak")).ToArray();
        try
        {
            await Exec($"CREATE DATABASE [{db}]; ALTER DATABASE [{db}] SET RECOVERY FULL;");
            await Exec($"BACKUP DATABASE [{db}] TO DISK = N'{files[0]}' WITH INIT; BACKUP DATABASE [{db}] TO DISK = N'{files[1]}' WITH DIFFERENTIAL, INIT; BACKUP LOG [{db}] TO DISK = N'{files[2]}' WITH INIT;");
            string Age(string type, int hours) => $"UPDATE msdb.dbo.backupset SET backup_finish_date = DATEADD(HOUR, -{hours}, GETDATE()) WHERE database_name = N'{db}' AND type = '{type}';";

            // Saturday evening: the full is six and a half days old, the differential 2 h, the log 5 min
            await Exec(Age("D", 6 * 24 + 12) + Age("I", 2) + Age("L", 0));
            Assert.Empty(await FindingsFor(db));

            // the Sunday full did not run: a warning while differentials continue
            await Exec(Age("D", 10 * 24));
            var warn = Assert.Single(await FindingsFor(db));
            Assert.Equal(2, warn.Severity); Assert.Contains("10 days old", warn.Title); Assert.Contains("Differential and log backups are current", warn.Detail);

            // and critical once nothing has been backed up for days
            await Exec(Age("I", 9 * 24) + Age("L", 9 * 24));
            Assert.Contains(await FindingsFor(db), f => f.Severity == 3 && f.Title.Contains("Last full backup"));

            // an on-time full without any differential for two days
            await Exec(Age("D", 48) + $"UPDATE msdb.dbo.backupset SET type = 'L' WHERE database_name = N'{db}' AND type = 'I';");   // no differential at all
            Assert.Contains(await FindingsFor(db), f => f.Title.StartsWith("No full or differential backup of " + db + " for 48"));
        }
        finally
        {
            try { await Exec($"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END; EXEC msdb.dbo.sp_delete_database_backuphistory @database_name = N'{db}';"); } catch { /* best effort */ }
            foreach (var f in files) try { File.Delete(f); } catch { /* LocalDB may still hold it */ }
        }
    }

}
