using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Actions;

namespace ReportScheduler.Tests;

public sealed class FakeJobs : IBackgroundJobClient
{
    public List<Job> Created { get; } = new();
    public List<IState> States { get; } = new();
    /// <summary>Runs at the moment a job is handed over, as a real worker could pick it up right then.</summary>
    public Action<Job>? OnCreate { get; set; }
    public string Create(Job job, IState state) { Created.Add(job); States.Add(state); OnCreate?.Invoke(job); return Created.Count.ToString(); }
    public bool ChangeState(string jobId, IState state, string expectedState) => true;
}

/// <summary>A scratch database with a fragmented table, a Znode-like schema and backups possible, on a real SQL Server (LocalDB).</summary>
public sealed class DbaDbFixture : IAsyncLifetime
{
    public string Db { get; } = "VishAiDba_" + Guid.NewGuid().ToString("N")[..8];
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "vishai-dba-" + Guid.NewGuid().ToString("N")[..8]);
    public string DbCs => LocalDbAudit.Master + ";Initial Catalog=" + Db;
    public ServiceProvider Services = null!;
    public const int TargetId = 7;

    public static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync();
    }
    public static async Task<object?> Scalar(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
        var v = await cmd.ExecuteScalarAsync(); return v is DBNull ? null : v;
    }

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        Directory.CreateDirectory(Dir);
        await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{Db}]; ALTER DATABASE [{Db}] SET RECOVERY FULL;");
        await Exec(DbCs, """
            CREATE TABLE dbo.Frag (Id int IDENTITY NOT NULL CONSTRAINT PK_Frag PRIMARY KEY, Pad varchar(400) NOT NULL DEFAULT 'x', N int NOT NULL);
            CREATE INDEX IX_Frag_N ON dbo.Frag (N);
            INSERT dbo.Frag (N) SELECT TOP (30000) ABS(CHECKSUM(NEWID())) % 100000 FROM sys.all_objects a CROSS JOIN sys.all_columns b;
            UPDATE dbo.Frag SET Pad = REPLICATE('y', 300) WHERE Id % 2 = 0;   -- rows grow, pages split, the index fragments
            CREATE TABLE dbo.Small (Id int PRIMARY KEY, Name nvarchar(50));
            INSERT dbo.Small VALUES (1, N'a'), (2, N'b');
            """);

        var name = Guid.NewGuid().ToString();
        Services = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
        using var s = Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
        var protector = new ConnectionProtector(new EphemeralDataProtectionProvider());
        db.TargetDatabases.Add(new TargetDatabase { Id = TargetId, Name = "LocalDB test", MonitorEnabled = true, AllowChanges = true, ConnectionStringProtected = protector.Protect(LocalDbAudit.Master + ";Initial Catalog=master") });
        await db.SaveChangesAsync();
        Protector = protector;
    }

    public ConnectionProtector Protector { get; private set; } = null!;

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{Db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; USE master; DROP DATABASE [{Db}];"); } catch { /* best effort */ }
        try { Directory.Delete(Dir, true); } catch { /* ignore */ }
        Services?.Dispose();
    }
}

[Collection("LocalDb")]   // one at a time: they share one SQL Server and starve each other when parallel
public class DbaActionsLocalDbTests : IClassFixture<DbaDbFixture>
{
    private readonly DbaDbFixture _f;
    public DbaActionsLocalDbTests(DbaDbFixture f) => _f = f;

    private sealed class Rig
    {
        public required DbaActionService Svc; public required AppDbContext Db; public required FakeJobs Jobs; public required MonitorService Monitor; public required MonitorTargets Targets; public required IServiceScope Scope;
    }

    private Rig Make(bool allowChanges = true)
    {
        var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var t = db.TargetDatabases.Find(DbaDbFixture.TargetId)!; t.AllowChanges = allowChanges; db.SaveChanges();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var opt = Options.Create(new MonitorOptions { IncludeSchedulerDatabase = false });
        var targets = new MonitorTargets(_f.Services.GetRequiredService<IServiceScopeFactory>(), _f.Protector, cfg, opt);
        var monitor = new MonitorService(targets, opt);
        var jobs = new FakeJobs();
        return new Rig { Svc = new DbaActionService(db, targets, monitor, new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), jobs, NullLogger<DbaActionService>.Instance, _f.Protector), Db = db, Jobs = jobs, Monitor = monitor, Targets = targets, Scope = scope };
    }

    /// <summary>Queue then execute, the way Hangfire would.</summary>
    private async Task<DbaActionRun> Do(Rig r, string key, Dictionary<string, string?> values, string? db = null, bool confirm = true, string? confirmName = "LocalDB test")
    {
        var req = new ActionRequest(DbaDbFixture.TargetId, key, values, db ?? _f.Db, confirm, confirmName);
        var (id, error, blocked) = await r.Svc.EnqueueAsync("tester", req, default);
        Assert.True(id is not null, $"not queued: error={error} blocked={blocked}");
        await r.Svc.ExecuteAsync(id!.Value, key, values, db ?? _f.Db, default);
        return (await r.Db.DbaActionRuns.AsNoTracking().FirstAsync(x => x.Id == id));
    }

    private static Dictionary<string, string?> V(params (string, string?)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);
    private async Task<double> Frag() => Convert.ToDouble(await DbaDbFixture.Scalar(_f.DbCs, "SELECT MAX(avg_fragmentation_in_percent) FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID('dbo.Frag'), NULL, NULL, 'LIMITED') WHERE index_id > 0"));

    // ------------------------------------------------------------------ gates

    [LocalDbFact]
    public async Task Nothing_runs_when_the_server_does_not_allow_changes_and_the_refusal_is_audited()
    {
        var r = Make(allowChanges: false);
        var runsBefore = await r.Db.DbaActionRuns.CountAsync(); var auditBefore = await r.Db.MonitorAudit.Select(x => (long?)x.Id).MaxAsync() ?? 0;
        var (id, error, blocked) = await r.Svc.EnqueueAsync("tester", new ActionRequest(DbaDbFixture.TargetId, "update_stats_all", V(), _f.Db, true, null), default);
        Assert.Null(id); Assert.Contains("switched off", blocked);
        Assert.Empty(r.Jobs.Created); Assert.Equal(runsBefore, await r.Db.DbaActionRuns.CountAsync());
        var a = await r.Db.MonitorAudit.Where(x => x.Id > auditBefore).SingleAsync(); Assert.Equal("DbaAction", a.Action); Assert.False(a.Success); Assert.Contains("sp_updatestats", a.Statement);

        var preview = await r.Svc.PreviewAsync(new ActionRequest(DbaDbFixture.TargetId, "update_stats_all", V(), _f.Db, false, null), default);   // previewing is always allowed
        Assert.Null(preview.Error); Assert.Equal("EXEC sys.sp_updatestats;", preview.Sql); Assert.False(preview.AllowChanges);
    }

    [LocalDbFact]
    public async Task A_review_confirmation_is_required_and_disruptive_actions_need_the_server_name_typed()
    {
        var r = Make();
        var failedBefore = await r.Db.MonitorAudit.CountAsync(a => !a.Success);
        var noConfirm = await r.Svc.EnqueueAsync("tester", new ActionRequest(DbaDbFixture.TargetId, "update_stats_all", V(), _f.Db, false, null), default);
        Assert.Null(noConfirm.RunId); Assert.Contains("Confirm", noConfirm.Error);

        var shrink = V(("file", "x"), ("target_mb", "10"));
        var wrongName = await r.Svc.EnqueueAsync("tester", new ActionRequest(DbaDbFixture.TargetId, "shrink_file", shrink, _f.Db, true, "wrong"), default);
        Assert.Null(wrongName.RunId); Assert.Contains("Type the server name", wrongName.Blocked);
        var rightName = await r.Svc.EnqueueAsync("tester", new ActionRequest(DbaDbFixture.TargetId, "shrink_file", shrink, _f.Db, true, "LocalDB test"), default);
        Assert.NotNull(rightName.RunId);
        Assert.Single(r.Jobs.Created); Assert.Equal(typeof(DbaActionJob), r.Jobs.Created[0].Type);
        Assert.Equal(failedBefore + 1, await r.Db.MonitorAudit.CountAsync(a => !a.Success));        // the missing-confirmation case is a validation message; the wrong server name is audited                    // both refusals are on record
    }

    [LocalDbFact]
    public async Task Bad_input_is_reported_before_anything_is_queued()
    {
        var r = Make();
        var (id, error, _) = await r.Svc.EnqueueAsync("tester", new ActionRequest(DbaDbFixture.TargetId, "index_rebuild", V(("schema", "dbo"), ("table", "T"), ("maxdop", "999")), _f.Db, true, null), default);
        Assert.Null(id); Assert.Contains("maxdop", error);
        Assert.Equal("Unknown action.", (await r.Svc.EnqueueAsync("tester", new ActionRequest(DbaDbFixture.TargetId, "drop_everything", V(), _f.Db, true, null), default)).Error);
        Assert.Equal("Server not found.", (await r.Svc.EnqueueAsync("tester", new ActionRequest(999, "checkdb", V(), _f.Db, true, null), default)).Error);
        Assert.Empty(r.Jobs.Created);
    }

    [LocalDbFact]
    public async Task A_finished_run_is_never_touched_by_a_second_delivery_and_a_crashed_one_is_not_repeated()
    {
        var r = Make();
        var run = await Do(r, "update_stats_all", V());
        Assert.Equal("Succeeded", run.Status);
        await r.Svc.ExecuteAsync(run.Id, "update_stats_all", V(), _f.Db, default);                 // Hangfire delivers it again
        Assert.Equal("Succeeded", (await r.Db.DbaActionRuns.AsNoTracking().FirstAsync(x => x.Id == run.Id)).Status);

        var crashed = new DbaActionRun { TargetId = DbaDbFixture.TargetId, TargetName = "LocalDB test", ActionKey = "checkdb", Summary = "x", Sql = "DBCC CHECKDB", Status = "Running" };
        r.Db.DbaActionRuns.Add(crashed); await r.Db.SaveChangesAsync();
        await r.Svc.ExecuteAsync(crashed.Id, "checkdb", V(), _f.Db, default);
        var after = await r.Db.DbaActionRuns.AsNoTracking().FirstAsync(x => x.Id == crashed.Id);
        Assert.Equal("Failed", after.Status); Assert.Contains("not started again", after.Error);
    }

    [LocalDbFact]
    public async Task A_backup_runs_even_when_the_server_does_not_allow_changes()
    {
        var r = Make(allowChanges: false);
        var file = Path.Combine(Path.GetTempPath(), "VishAiBackupTest_" + Guid.NewGuid().ToString("N")[..8] + ".bak");
        try
        {
            var run = await Do(r, "backup", V(("type", "Full"), ("target", file)));
            Assert.True(run.Status == "Succeeded", run.Error);
            Assert.True(File.Exists(file), "the backup file was written");
            var verify = await Do(r, "restore_verify", V(("target", file)), db: "");
            Assert.True(verify.Status == "Succeeded", verify.Error);
            var (id, _, blocked) = await r.Svc.EnqueueAsync("tester", new ActionRequest(DbaDbFixture.TargetId, "update_stats_all", V(), _f.Db, true, null), default);
            Assert.Null(id); Assert.Contains("switched off", blocked);                                   // anything that changes data is still refused
        }
        finally { try { File.Delete(file); } catch { /* LocalDB may still hold it */ } }
    }

    [LocalDbFact]
    public async Task The_gate_is_checked_again_when_the_job_starts_and_the_audit_records_every_run()
    {
        var r = Make();
        var req = new ActionRequest(DbaDbFixture.TargetId, "update_stats_all", V(), _f.Db, true, null);
        var (id, _, _) = await r.Svc.EnqueueAsync("tester", req, default);
        var other = Make(allowChanges: false);                                                       // an admin switched changes off while it waited in the queue
        await other.Svc.ExecuteAsync(id!.Value, "update_stats_all", V(), _f.Db, default);
        var run = await other.Db.DbaActionRuns.AsNoTracking().FirstAsync(x => x.Id == id);
        Assert.Equal("Failed", run.Status); Assert.Contains("switched off", run.Error);

        var ok = await Do(Make(), "update_stats_all", V());
        Assert.Equal("Succeeded", ok.Status);
        var audits = await r.Db.MonitorAudit.Where(a => a.Action == "DbaAction").ToListAsync();
        Assert.Contains(audits, a => a.Success && a.Statement == "EXEC sys.sp_updatestats;" && a.UserName == "tester");
        Assert.Contains(audits, a => !a.Success);
    }

    // ------------------------------------------------------------------ real execution

    [LocalDbFact]
    public async Task CheckDB_and_statistics_and_recompile_run_for_real()
    {
        var r = Make();
        Assert.Equal("Succeeded", (await Do(r, "checkdb", V(("mode", "PHYSICAL_ONLY")))).Status);
        Assert.Equal("Succeeded", (await Do(r, "checkdb", V(("mode", "FULL")))).Status);
        var stats = await Do(r, "update_statistics", V(("schema", "dbo"), ("table", "Frag"), ("mode", "FULLSCAN")));
        Assert.Equal("Succeeded", stats.Status); Assert.True(stats.DurationMs >= 0); Assert.NotNull(stats.FinishedUtc);
        Assert.Equal("Succeeded", (await Do(r, "update_stats_all", V())).Status);
        Assert.Equal("Succeeded", (await Do(r, "recompile", V(("schema", "dbo"), ("table", "Small")))).Status);
    }

    [LocalDbFact]
    public async Task Index_maintenance_measurably_reduces_fragmentation_and_reports_each_index()
    {
        var r = Make();
        var before = await Frag();
        Assert.True(before > 30, $"the fixture should be fragmented (was {before:0.#}%)");
        var run = await Do(r, "index_maintenance", V(("min_pages", "100"), ("max_indexes", "10")));
        Assert.Equal("Succeeded", run.Status);
        Assert.Contains("OK    [dbo].[Frag]", run.Messages);
        Assert.Contains("Done:", run.Messages);
        Assert.True(await Frag() < before / 2, "fragmentation should drop sharply");
    }

    [LocalDbFact]
    public async Task Single_index_rebuild_and_reorganize_work_and_a_wrong_name_fails_cleanly()
    {
        var r = Make();
        Assert.Equal("Succeeded", (await Do(r, "index_rebuild", V(("schema", "dbo"), ("table", "Frag"), ("index", "IX_Frag_N"), ("sort_in_tempdb", "true")))).Status);
        Assert.Equal("Succeeded", (await Do(r, "index_reorganize", V(("schema", "dbo"), ("table", "Frag"), ("index", "PK_Frag")))).Status);
        Assert.Equal("Succeeded", (await Do(r, "index_rebuild", V(("schema", "dbo"), ("table", "Frag")))).Status);
        var bad = await Do(r, "index_rebuild", V(("schema", "dbo"), ("table", "Frag"), ("index", "IX_Nope")));
        Assert.Equal("Failed", bad.Status); Assert.Contains("IX_Nope", bad.Error);
        Assert.Equal(1, await r.Db.MonitorAudit.CountAsync(a => a.Action == "DbaAction" && !a.Success && a.Statement!.Contains("IX_Nope")));
    }

    [LocalDbFact]
    public async Task Backup_to_disk_writes_a_verified_file_that_shows_in_history_and_verifies_again()
    {
        var r = Make();
        var bak = Path.Combine(_f.Dir, "full.bak");
        var full = await Do(r, "backup", V(("type", "Full"), ("target", bak), ("copy_only", "false"), ("compression", "false"), ("verify", "true")));
        Assert.True(full.Status == "Succeeded", full.Error);
        Assert.True(File.Exists(bak) && new FileInfo(bak).Length > 100_000);
        Assert.Contains("successfully", full.Messages, StringComparison.OrdinalIgnoreCase);
        var diff = Path.Combine(_f.Dir, "diff.bak"); var trn = Path.Combine(_f.Dir, "log.trn");
        await DbaDbFixture.Exec(_f.DbCs, "INSERT dbo.Small VALUES (3, N'c');");
        Assert.Equal("Succeeded", (await Do(r, "backup", V(("type", "Differential"), ("target", diff), ("copy_only", "false"), ("compression", "false")))).Status);
        Assert.Equal("Succeeded", (await Do(r, "backup", V(("type", "Log"), ("target", trn), ("copy_only", "false"), ("compression", "false")))).Status);
        Assert.True(File.Exists(diff) && File.Exists(trn));
        Assert.Equal("Succeeded", (await Do(r, "restore_verify", V(("target", bak)))).Status);

        var hist = await r.Monitor.RunPanelAsync((await r.Targets.GetAsync(DbaDbFixture.TargetId, default))!, "backupHistory", null, new Dictionary<string, string?>(), default);
        Assert.Null(hist.Error);
        Assert.Contains(hist.Data.Rows, row => row[0]?.ToString() == _f.Db && row[1]?.ToString() == "Full");
        Assert.Contains(hist.Data.Rows, row => row[0]?.ToString() == _f.Db && row[1]?.ToString() == "Log");

        var missing = await Do(r, "restore_verify", V(("target", Path.Combine(_f.Dir, "nope.bak"))));
        Assert.Equal("Failed", missing.Status); Assert.False(string.IsNullOrWhiteSpace(missing.Error));
    }

    [LocalDbFact]
    public async Task Database_options_recovery_model_compatibility_and_scoped_settings_change_for_real()
    {
        var r = Make();
        Assert.Equal("Succeeded", (await Do(r, "set_option", V(("option", "AUTO_SHRINK"), ("value", "ON")))).Status);
        Assert.Equal(1, Convert.ToInt32(await DbaDbFixture.Scalar(_f.DbCs, "SELECT is_auto_shrink_on FROM sys.databases WHERE name = DB_NAME()")));
        Assert.Equal("Succeeded", (await Do(r, "set_option", V(("option", "AUTO_SHRINK"), ("value", "OFF")))).Status);
        Assert.Equal(0, Convert.ToInt32(await DbaDbFixture.Scalar(_f.DbCs, "SELECT is_auto_shrink_on FROM sys.databases WHERE name = DB_NAME()")));

        Assert.Equal("Succeeded", (await Do(r, "set_recovery", V(("model", "SIMPLE")))).Status);
        Assert.Equal("SIMPLE", await DbaDbFixture.Scalar(_f.DbCs, "SELECT recovery_model_desc FROM sys.databases WHERE name = DB_NAME()"));
        Assert.Equal("Succeeded", (await Do(r, "set_recovery", V(("model", "FULL")))).Status);

        Assert.Equal("Succeeded", (await Do(r, "set_compat", V(("level", "140")))).Status);
        Assert.Equal(140, Convert.ToInt32(await DbaDbFixture.Scalar(_f.DbCs, "SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()")));

        Assert.Equal("Succeeded", (await Do(r, "scoped_config", V(("option", "MAXDOP"), ("value", "2")))).Status);
        Assert.Equal("2", Convert.ToString(await DbaDbFixture.Scalar(_f.DbCs, "SELECT CAST(value AS nvarchar(10)) FROM sys.database_scoped_configurations WHERE name = N'MAXDOP'")));
        Assert.Equal("Succeeded", (await Do(r, "scoped_config", V(("option", "PARAMETER_SNIFFING"), ("value", "OFF")))).Status);
        Assert.Equal("Succeeded", (await Do(r, "flush_plan_cache", V())).Status);
    }

    [LocalDbFact]
    public async Task Query_Store_actions_toggle_capture_modes()
    {
        var r = Make();
        Assert.Equal("Succeeded", (await Do(r, "query_store", V(("mode", "ON (capture ALL)")))).Status);
        Assert.Equal("ALL", await DbaDbFixture.Scalar(_f.DbCs, "SELECT query_capture_mode_desc FROM sys.database_query_store_options"));
        Assert.Equal("Succeeded", (await Do(r, "query_store", V(("mode", "ON (capture AUTO)")))).Status);
        Assert.Equal("AUTO", await DbaDbFixture.Scalar(_f.DbCs, "SELECT query_capture_mode_desc FROM sys.database_query_store_options"));
        Assert.Equal("Succeeded", (await Do(r, "query_store", V(("mode", "CLEAR (delete all history)")))).Status);
        Assert.Equal("Succeeded", (await Do(r, "query_store", V(("mode", "OFF")))).Status);
        Assert.Equal("OFF", await DbaDbFixture.Scalar(_f.DbCs, "SELECT actual_state_desc FROM sys.database_query_store_options"));
        var force = await Do(r, "qs_force_plan", V(("query_id", "99999"), ("plan_id", "99999"), ("mode", "Force")));
        Assert.Equal("Failed", force.Status);                                                            // ids that do not exist fail with the server's reason
    }

    [LocalDbFact]
    public async Task File_actions_grow_set_autogrowth_and_shrink_for_real()
    {
        var r = Make();
        var log = (string)(await DbaDbFixture.Scalar(_f.DbCs, "SELECT name FROM sys.database_files WHERE type = 1"))!;
        var sizeMb = Convert.ToInt32(await DbaDbFixture.Scalar(_f.DbCs, "SELECT size * 8 / 1024 FROM sys.database_files WHERE type = 1"));
        Assert.Equal("Succeeded", (await Do(r, "grow_file", V(("file", log), ("size_mb", (sizeMb + 16).ToString())))).Status);
        Assert.True(Convert.ToInt32(await DbaDbFixture.Scalar(_f.DbCs, "SELECT size * 8 / 1024 FROM sys.database_files WHERE type = 1")) >= sizeMb + 16);
        Assert.Equal("Succeeded", (await Do(r, "autogrowth", V(("file", log), ("growth_mb", "64")))).Status);
        Assert.Equal(64, Convert.ToInt32(await DbaDbFixture.Scalar(_f.DbCs, "SELECT growth * 8 / 1024 FROM sys.database_files WHERE type = 1")));
        Assert.Equal("Succeeded", (await Do(r, "shrink_file", V(("file", log), ("target_mb", "2")))).Status);
    }

    [LocalDbFact]
    public async Task Server_settings_are_changed_and_restored_and_waits_and_the_error_log_can_be_reset()
    {
        var r = Make();
        var original = Convert.ToInt32(await DbaDbFixture.Scalar(LocalDbAudit.Master, "SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'cost threshold for parallelism'"));
        try
        {
            var run = await Do(r, "server_config", V(("name", "cost threshold for parallelism"), ("value", "37")), "master");
            Assert.Equal("Succeeded", run.Status);
            Assert.Equal(37, Convert.ToInt32(await DbaDbFixture.Scalar(LocalDbAudit.Master, "SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'cost threshold for parallelism'")));
        }
        finally { await Do(r, "server_config", V(("name", "cost threshold for parallelism"), ("value", original.ToString())), "master"); }
        Assert.Equal(original, Convert.ToInt32(await DbaDbFixture.Scalar(LocalDbAudit.Master, "SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = N'cost threshold for parallelism'")));
        Assert.Equal("Succeeded", (await Do(r, "clear_waits", V(), "master")).Status);
        Assert.Equal("Succeeded", (await Do(r, "cycle_errorlog", V(), "master")).Status);
    }

    [LocalDbFact]
    public async Task Agent_job_actions_report_the_servers_reason_when_the_job_does_not_exist()
    {
        var r = Make();
        foreach (var key in new[] { "job_start", "job_stop", "job_enable", "job_disable" })
        {
            var run = await Do(r, key, V(("job", "No such job " + Guid.NewGuid().ToString("N")[..6])), "master", confirmName: "LocalDB test");
            Assert.Equal("Failed", run.Status);
            Assert.False(string.IsNullOrWhiteSpace(run.Error));
            Assert.DoesNotContain("Exception", run.Error);                                                   // a readable reason, not a stack trace
        }
    }

    [LocalDbFact]
    public async Task Logins_can_be_disabled_and_enabled_and_orphaned_users_are_found_and_fixed()
    {
        var r = Make();
        var login = "qa_dba_" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            await DbaDbFixture.Exec(LocalDbAudit.Master, $"CREATE LOGIN [{login}] WITH PASSWORD = 'Qa!{Guid.NewGuid():N}aA1', CHECK_POLICY = OFF;");
            Assert.Equal("Succeeded", (await Do(r, "login_state", V(("login", login), ("state", "DISABLE")), "master")).Status);
            Assert.Equal(1, Convert.ToInt32(await DbaDbFixture.Scalar(LocalDbAudit.Master, $"SELECT is_disabled FROM sys.server_principals WHERE name = N'{login}'")));
            var panel = await r.Monitor.RunPanelAsync((await r.Targets.GetAsync(DbaDbFixture.TargetId, default))!, "logins", null, new Dictionary<string, string?>(), default);
            Assert.Null(panel.Error);
            Assert.Contains(panel.Data.Rows, row => row[0]?.ToString() == login && Convert.ToInt32(row[2]) == 1);
            Assert.Equal("Succeeded", (await Do(r, "login_state", V(("login", login), ("state", "ENABLE")), "master")).Status);
            Assert.Equal(0, Convert.ToInt32(await DbaDbFixture.Scalar(LocalDbAudit.Master, $"SELECT is_disabled FROM sys.server_principals WHERE name = N'{login}'")));

            // orphan the user: drop the login, create a new one with the same name (new SID)
            await DbaDbFixture.Exec(_f.DbCs, $"CREATE USER [{login}] FOR LOGIN [{login}];");
            await DbaDbFixture.Exec(LocalDbAudit.Master, $"DROP LOGIN [{login}]; CREATE LOGIN [{login}] WITH PASSWORD = 'Qa!{Guid.NewGuid():N}aA1', CHECK_POLICY = OFF;");
            var users = await r.Monitor.RunPanelAsync((await r.Targets.GetAsync(DbaDbFixture.TargetId, default))!, "dbUsers", _f.Db, new Dictionary<string, string?>(), default);
            Assert.Null(users.Error);
            var orphanIdx = users.Data.Columns.IndexOf("orphaned");
            Assert.Contains(users.Data.Rows, row => row[0]?.ToString() == login && Convert.ToInt32(row[orphanIdx]) == 1);
            Assert.Equal("Succeeded", (await Do(r, "fix_orphan", V(("user", login)))).Status);
            users = await r.Monitor.RunPanelAsync((await r.Targets.GetAsync(DbaDbFixture.TargetId, default))!, "dbUsers", _f.Db, new Dictionary<string, string?>(), default);
            Assert.Contains(users.Data.Rows, row => row[0]?.ToString() == login && Convert.ToInt32(row[orphanIdx]) == 0);
        }
        finally
        {
            try { await DbaDbFixture.Exec(_f.DbCs, $"IF USER_ID(N'{login}') IS NOT NULL DROP USER [{login}];"); } catch { /* ignore */ }
            try { await DbaDbFixture.Exec(LocalDbAudit.Master, $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];"); } catch { /* ignore */ }
        }
    }

    // ------------------------------------------------------------------ panels + health check

    [LocalDbFact]
    public async Task All_the_new_configuration_security_and_history_panels_run_on_a_real_server()
    {
        var r = Make();
        var t = (await r.Targets.GetAsync(DbaDbFixture.TargetId, default))!;
        foreach (var key in new[] { "serverConfig", "databaseOptions", "scopedConfig", "vlfs", "memoryClerks", "logins", "dbUsers", "backupHistory", "restoreHistory", "jobHistory", "availabilityGroups" })
        {
            var p = await r.Monitor.RunPanelAsync(t, key, _f.Db, new Dictionary<string, string?>(), default);
            Assert.True(p.Error is null, $"{key}: {p.Error}");
            Assert.Null(p.NotApplicable);
        }
        var cfg = await r.Monitor.RunPanelAsync(t, "serverConfig", null, new Dictionary<string, string?>(), default);
        Assert.Contains(cfg.Data.Rows, row => row[0]?.ToString() == "max degree of parallelism");
        var vlf = await r.Monitor.RunPanelAsync(t, "vlfs", _f.Db, new Dictionary<string, string?>(), default);
        Assert.True(Convert.ToInt32(vlf.Data.Rows[0][0]) >= 1);
        var opts = await r.Monitor.RunPanelAsync(t, "databaseOptions", null, new Dictionary<string, string?>(), default);
        Assert.Contains(opts.Data.Rows, row => row[0]?.ToString() == _f.Db);
    }

    [LocalDbFact]
    public async Task The_health_check_finds_real_problems_and_every_suggested_fix_is_a_valid_action()
    {
        var r = Make();
        var hdb = "VishAiHealth_" + Guid.NewGuid().ToString("N")[..8];           // fresh: never backed up, never checked, so the findings are predictable
        var hcs = LocalDbAudit.Master + ";Initial Catalog=" + hdb;
        await DbaDbFixture.Exec(LocalDbAudit.Master, $"CREATE DATABASE [{hdb}]; ALTER DATABASE [{hdb}] SET RECOVERY FULL; ALTER DATABASE [{hdb}] SET AUTO_SHRINK ON; ALTER DATABASE [{hdb}] SET AUTO_UPDATE_STATISTICS OFF;");
        try
        {
            var health = new HealthCheckService(r.Targets, r.Monitor);
            var report = await health.RunAsync((await r.Targets.GetAsync(DbaDbFixture.TargetId, default))!, null, default);
            Assert.Equal("SQL Server", report.Platform);
            Assert.True(report.ChecksRun >= 5, string.Join("; ", report.Skipped));
            Assert.Empty(report.Skipped);

            var mine = report.Findings.Where(f => f.Title.Contains(hdb)).ToList();
            Assert.Contains(mine, f => f.Title.StartsWith("Auto-shrink is ON") && f.FixKey == "set_option" && f.FixParams["option"] == "AUTO_SHRINK" && f.FixParams["value"] == "OFF" && f.FixParams["database"] == hdb);
            Assert.Contains(mine, f => f.Title.StartsWith("Auto-update statistics is OFF") && f.FixKey == "set_option");
            Assert.Contains(mine, f => f.Title.Contains("full backup") && f.Severity == 3 && f.FixKey == "backup" && f.FixParams["type"] == "Full");
            Assert.DoesNotContain(mine, f => f.Title.Contains("CHECKDB"));            // a new database counts as checked on the day it was created
            Assert.Contains(mine, f => f.Title.StartsWith("Query Store is off") && f.FixKey == "query_store");
            Assert.Contains(report.Findings, f => f.Title.StartsWith("Max server memory") && f.Severity == 3 && f.FixKey == "server_config" && f.FixParams["name"] == "max server memory (MB)" && int.Parse(f.FixParams["value"]!) > 0);
            Assert.True(report.Findings.Zip(report.Findings.Skip(1), (a, b) => a.Severity >= b.Severity).All(x => x), "worst first");

            // The loop that matters: click "Fix" on any finding and the toolbox accepts it (the backup one only lacks the file path the user must choose).
            foreach (var f in report.Findings.Where(f => f.FixKey is not null))
            {
                var values = new Dictionary<string, string?>(f.FixParams);
                if (f.FixKey == "backup") values["target"] = Path.Combine(_f.Dir, "fix.bak");
                var preview = await r.Svc.PreviewAsync(new ActionRequest(DbaDbFixture.TargetId, f.FixKey!, values, f.FixParams.GetValueOrDefault("database"), false, null), default);
                Assert.True(preview.Error is null, $"{f.Title}: {preview.Error}");
                Assert.False(string.IsNullOrWhiteSpace(preview.Sql));
            }

            // Fix two for real, run the check again: those findings are gone, the others remain.
            foreach (var title in new[] { "Auto-shrink is ON", "Query Store is off" })
            {
                var fix = mine.First(f => f.Title.StartsWith(title));
                var run = await Do(r, fix.FixKey!, new Dictionary<string, string?>(fix.FixParams), hdb);
                Assert.True(run.Status == "Succeeded", run.Error);
            }
            var again = (await health.RunAsync((await r.Targets.GetAsync(DbaDbFixture.TargetId, default))!, null, default)).Findings.Where(f => f.Title.Contains(hdb)).ToList();
            Assert.DoesNotContain(again, f => f.Title.StartsWith("Auto-shrink is ON"));
            Assert.DoesNotContain(again, f => f.Title.StartsWith("Query Store is off"));
            Assert.Contains(again, f => f.Title.StartsWith("Auto-update statistics is OFF"));

            // Backing up clears the "no full backup" finding.
            var bak = await Do(r, "backup", V(("type", "Full"), ("target", Path.Combine(_f.Dir, "health.bak")), ("copy_only", "false"), ("compression", "false"), ("verify", "false")), hdb);
            Assert.True(bak.Status == "Succeeded", bak.Error);
            var afterBackup = (await health.RunAsync((await r.Targets.GetAsync(DbaDbFixture.TargetId, default))!, null, default)).Findings.Where(f => f.Title.Contains(hdb)).ToList();
            Assert.DoesNotContain(afterBackup, f => f.Title.Contains("full backup"));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            try { await DbaDbFixture.Exec(LocalDbAudit.Master, $"ALTER DATABASE [{hdb}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{hdb}];"); } catch { /* best effort */ }
        }
    }
    [LocalDbFact]
    public async Task Action_run_history_lists_runs_newest_first_and_marks_abandoned_ones()
    {
        var r = Make();
        await Do(r, "update_stats_all", V());
        await Do(r, "recompile", V(("schema", "dbo"), ("table", "Small")));
        r.Db.DbaActionRuns.Add(new DbaActionRun { TargetId = DbaDbFixture.TargetId, TargetName = "x", ActionKey = "checkdb", Summary = "old", Sql = "x", Status = "Running", CreatedUtc = DateTime.UtcNow.AddDays(-2) });
        await r.Db.SaveChangesAsync();
        var runs = await r.Svc.RunsAsync(DbaDbFixture.TargetId, 50, default);
        Assert.Equal(runs.OrderByDescending(x => x.Id).Select(x => x.Id), runs.Select(x => x.Id));
        var old = runs.Single(x => x.Summary == "old");
        Assert.Equal("Failed", old.Status); Assert.Contains("restarted", old.Error);
    }
}
