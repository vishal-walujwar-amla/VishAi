using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

/// <summary>The real collectors against a real SQL Server (LocalDB), including a login that has only the documented least-privilege grants.</summary>
[Collection("LocalDb")]
public class DbaCollectorLocalDbTests : IAsyncLifetime
{
    private readonly DbaKit _k = new();
    private readonly string _scratch = "VishAiBk_" + Guid.NewGuid().ToString("N")[..8];
    public async Task InitializeAsync()
    {
        await _k.InitializeAsync();
        if (!LocalDbAudit.Available) return;
        await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{_scratch}]; ALTER DATABASE [{_scratch}] SET RECOVERY FULL; BACKUP DATABASE [{_scratch}] TO DISK = 'NUL';");
    }
    public async Task DisposeAsync()
    {
        await _k.DisposeAsync();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{_scratch}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_scratch}];"); } catch { }
    }

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<DbaCollectorRun> Run(int tid, string collector)
    {
        using var scope = _k.Scope();
        return await scope.ServiceProvider.GetRequiredService<DbaCollectionService>().RunAsync(tid, collector, default);
    }

    [LocalDbFact]
    public async Task Discovery_backup_and_disk_collectors_work_against_a_real_server()
    {
        var tid = await _k.SeedTargetAsync(connectionString: LocalDbAudit.Master + ";Initial Catalog=master");
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); db.DbaTargetInfos.RemoveRange(db.DbaTargetInfos); await db.SaveChangesAsync(); }

        var inv = await Run(tid, Collectors.Inventory);
        Assert.True(inv.Status == "Ok", "inventory: " + inv.Error);
        var info = await _k.Q(db => db.DbaTargetInfos.SingleAsync());
        Assert.Equal(PlatformClass.OnPrem, info.PlatformClass);
        Assert.True(info.ProductMajor >= 13);
        Assert.NotNull(info.ServerUtcOffsetMinutes);

        var caps = (await _k.Q(db => db.DbaCapabilities.ToListAsync())).ToDictionary(c => c.Key);
        foreach (var key in new[] { Cap.Connect, Cap.ServerState, Cap.BackupHistory, Cap.VolumeStats, Cap.RunningRequests })
            Assert.True(caps[key].Status == CapStatus.Supported, $"{key}: {caps[key].Status} {caps[key].Detail}");
        Assert.Equal(CapStatus.Unsupported, caps[Cap.AvailabilityGroups].Status);          // HADR is not enabled on LocalDB
        Assert.Equal(CapStatus.Unknown, caps[Cap.AzureApi].Status);

        var dbs = await _k.Q(db => db.DbaDatabases.ToListAsync());
        Assert.Contains(dbs, d => d.Name == "master" && d.IsSystem);
        var mine = Assert.Single(dbs, d => d.Name == _scratch);
        Assert.Equal("FULL", mine.RecoveryModel); Assert.Equal("ONLINE", mine.State); Assert.False(mine.IsSystem); Assert.True(mine.Included);

        var bk = await Run(tid, Collectors.BackupHistory);
        Assert.True(bk.Status is "Ok" or "Partial", "backup: " + bk.Error);
        var obs = await _k.Q(db => db.DbaBackupObservations.Where(o => o.DatabaseName == _scratch).ToListAsync());
        var full = Assert.Single(obs, o => o.Type == "D");
        Assert.InRange((DateTime.UtcNow - full.FinishUtc).TotalMinutes, -1, 10);        // server local time was converted to UTC correctly
        Assert.NotNull(full.CheckpointLsn); Assert.True(full.CheckpointLsn > 0);
        Assert.False(full.IsCopyOnly);
        Assert.NotEqual(DateTimeKind.Local, full.FinishUtc.Kind);

        var disk = await Run(tid, Collectors.Disk);
        Assert.True(disk.Status == "Ok", "disk: " + disk.Error);
        var vols = await _k.Q(db => db.DbaMetricSamples.Where(m => m.Metric == "disk.volume").ToListAsync());
        Assert.NotEmpty(vols);
        Assert.All(vols, v => { Assert.True(v.Value > 0); Assert.InRange(v.Value2 ?? -1, 0, v.Value); Assert.Contains("dataGb", v.Extra); });

        var av = await Run(tid, Collectors.Availability);
        Assert.Equal("Ok", av.Status);
        Assert.Contains(await _k.Q(db => db.DbaMetricSamples.ToListAsync()), m => m.Metric == "availability.latency_ms" && m.Value > 0);

        // The evidence flows through the rules without error. A brand-new database is inside its onboarding grace, so no full-backup finding.
        foreach (var f in new[] { "collectors", "backup", "disk" }) await _k.Eval(tid, f, DateTime.UtcNow);
        Assert.DoesNotContain(await _k.Q(db => db.DbaFindings.Where(x => x.DatabaseName == _scratch).ToListAsync()), x => x.RuleId is RuleIds.BackupFull or RuleIds.BackupNever);
    }

    [LocalDbFact]
    public async Task Unreachable_server_is_recorded_as_a_failed_run_without_exposing_the_connection_string()
    {
        var tid = await _k.SeedTargetAsync(connectionString: "Server=tcp:does-not-exist.invalid,1433;Database=master;User ID=u;Password=TopSecret123;Connect Timeout=3;Encrypt=False");
        var run = await Run(tid, Collectors.Availability);
        Assert.Equal("Failed", run.Status);
        Assert.NotNull(run.Error);
        Assert.DoesNotContain("TopSecret123", run.Error);
        Assert.DoesNotContain("Password", run.Error, StringComparison.OrdinalIgnoreCase);
    }

    [LocalDbFact]
    public async Task Collection_is_skipped_until_monitoring_is_enabled_for_the_connection()
    {
        var tid = await _k.SeedTargetAsync(enabled: false, connectionString: LocalDbAudit.Master + ";Initial Catalog=master");
        var run = await Run(tid, Collectors.Inventory);
        Assert.Equal("Skipped", run.Status);
        Assert.Empty(await _k.Q(db => db.DbaCapabilities.ToListAsync()));
        Assert.Empty(await _k.Q(db => db.DbaDatabases.ToListAsync()));
    }

    [LocalDbFact]
    public async Task The_least_privilege_script_is_enough_and_without_it_permissions_are_reported_with_the_fix()
    {
        var login = "vishai_dba_" + Guid.NewGuid().ToString("N")[..6];
        var pwd = "Qa!" + Guid.NewGuid().ToString("N") + "aA1";
        var scriptPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sql", "dba", "01-sqlserver-monitor-permissions.sql"));
        Assert.True(File.Exists(scriptPath), "script not found: " + scriptPath);
        var script = File.ReadAllText(scriptPath).Replace("vishai_dba_monitor", login).Replace("<strong password here>", pwd);
        var withoutCreateLogin = Regex.Replace(script, @"CREATE LOGIN .*?;", "", RegexOptions.Singleline);
        Assert.NotEqual(script, withoutCreateLogin);

        var cs = $@"Server=(localdb)\MSSQLLocalDB;User ID={login};Password={pwd};TrustServerCertificate=true;Connect Timeout=20;Initial Catalog=master";
        try
        {
            await Exec(LocalDbAudit.Master, $"CREATE LOGIN [{login}] WITH PASSWORD = '{pwd}', CHECK_POLICY = OFF;");
            var tid = await _k.SeedTargetAsync(connectionString: cs);
            await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); db.DbaTargetInfos.RemoveRange(db.DbaTargetInfos); await db.SaveChangesAsync(); }

            // 1) a login with no monitoring grants: the server is reachable, but the areas that need permissions say so, with the fix
            var inv = await Run(tid, Collectors.Inventory);
            Assert.True(inv.Status == "Ok", "inventory without grants: " + inv.Error);
            var caps = (await _k.Q(db => db.DbaCapabilities.ToListAsync())).ToDictionary(c => c.Key);
            Assert.Equal(CapStatus.Supported, caps[Cap.Connect].Status);
            foreach (var key in new[] { Cap.ServerState, Cap.VolumeStats, Cap.RunningRequests })
            {
                Assert.True(caps[key].Status == CapStatus.PermissionMissing, $"{key}: {caps[key].Status} {caps[key].Detail}");
                Assert.Contains("GRANT", caps[key].Remediation);
            }
            // Backup history in msdb is readable by public on a default install, but without VIEW SERVER STATE running backups cannot be seen: the result is Partial, never complete.
            var bk = await Run(tid, Collectors.BackupHistory);
            Assert.True(bk.Status is "Partial" or "PermissionMissing", "backup without grants: " + bk.Status);
            Assert.NotEqual("Full", bk.Completeness);
            var dk0 = await Run(tid, Collectors.Disk);
            Assert.Equal("PermissionMissing", dk0.Status);
            Assert.Contains("GRANT", dk0.Error);
            await _k.Eval(tid, "collectors", DateTime.UtcNow);
            var perm = (await _k.Q(db => db.DbaFindings.Where(f => f.RuleId == RuleIds.PermissionMissing && f.Active).ToListAsync()));
            Assert.NotEmpty(perm);
            Assert.All(perm, f => Assert.Equal(DbaStatus.PermissionMissing, f.Status));

            // 2) apply the documented script (minus CREATE LOGIN, which exists): everything works
            await Exec(LocalDbAudit.Master, withoutCreateLogin);
            inv = await Run(tid, Collectors.Inventory);
            Assert.True(inv.Status == "Ok", "inventory with grants: " + inv.Error);
            caps = (await _k.Q(db => db.DbaCapabilities.ToListAsync())).ToDictionary(c => c.Key);
            foreach (var key in new[] { Cap.ServerState, Cap.BackupHistory, Cap.AgentJobs, Cap.VolumeStats, Cap.RunningRequests })
                Assert.True(caps[key].Status == CapStatus.Supported, $"{key}: {caps[key].Status} {caps[key].Detail}");
            var bk2 = await Run(tid, Collectors.BackupHistory);
            Assert.True(bk2.Status is "Ok", "backup with grants: " + bk2.Status + " " + bk2.Error);
            Assert.Contains(await _k.Q(db => db.DbaBackupObservations.ToListAsync()), o => o.DatabaseName == _scratch);
            var dk = await Run(tid, Collectors.Disk);
            Assert.True(dk.Status == "Ok", "disk with grants: " + dk.Error);
            Assert.NotEmpty(await _k.Q(db => db.DbaMetricSamples.Where(m => m.Metric == "disk.volume").ToListAsync()));

            // 3) the monitoring login is read-only: it cannot create anything, anywhere it can reach
            await using var c = new SqlConnection(cs); await c.OpenAsync();
            foreach (var attempt in new[] { "CREATE TABLE dbo.vishai_probe (a int)", "USE msdb; CREATE TABLE dbo.vishai_probe (a int)", "DELETE FROM msdb.dbo.backupset WHERE 1 = 0", "BACKUP DATABASE master TO DISK = 'NUL'" })
            {
                await using var cmd = new SqlCommand(attempt, c);
                await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteNonQueryAsync());
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            try { await Exec(LocalDbAudit.Master, $"USE msdb; IF USER_ID(N'{login}') IS NOT NULL DROP USER [{login}]; USE master; IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];"); } catch { }
        }
    }

    [Fact]
    public void Include_and_exclude_patterns_decide_which_databases_are_monitored()
    {
        var p = new DbaTargetProfile { ExcludeDatabases = "ReportServer*, rsvr_*, tempdb" };
        Assert.False(DbaCollectionService.IsIncluded(p, "ReportServerTempDB"));
        Assert.False(DbaCollectionService.IsIncluded(p, "rsvr_main"));
        Assert.True(DbaCollectionService.IsIncluded(p, "Sales"));
        var only = new DbaTargetProfile { IncludeDatabases = "Sales*" };
        Assert.True(DbaCollectionService.IsIncluded(only, "SalesEU")); Assert.False(DbaCollectionService.IsIncluded(only, "HR"));
        Assert.True(DbaCollectionService.IsIncluded(new DbaTargetProfile(), "Anything"));
    }
}
