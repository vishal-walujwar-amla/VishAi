using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Alerts;
using Xunit;

namespace ReportScheduler.Tests;

public class BackupAlertTests
{
    private static readonly AlertThresholds T = Make();
    private static AlertThresholds Make() { var t = new AlertThresholds(); t.Normalize(); return t; }
    private static readonly DateTime Now = new(2026, 10, 26, 12, 0, 0);
    private static AlertContext Ctx() => new() { Now = Now, BackupMaxHours = 26 };
    private static BackupGap Gap(string db, double? hoursAgo, string recovery = "SIMPLE", double createdDaysAgo = 400, DateTime? lastLog = null) =>
        new(db, recovery, Now.AddDays(-createdDaysAgo), hoursAgo is null ? null : Now.AddHours(-hoursAgo.Value), null, lastLog, hoursAgo is null ? null : Now.AddHours(-hoursAgo.Value), 12.5);

    [Fact]
    public void The_alert_names_the_databases_instead_of_a_count()
    {
        var c = AlertEvidenceRules.Backup(new[] { Gap("Sales", 60), Gap("Reporting", 30) }, T, Ctx())!;
        Assert.Equal("backup", c.Kind); Assert.Equal(1, c.Severity);
        Assert.Equal("No recent full or differential backup: Sales, Reporting", c.Title);                 // oldest first
        Assert.Contains("2 database(s)", c.Detail); Assert.Equal(2, c.Evidence!.Rows.Count); Assert.Equal(new[] { "db:Sales", "db:Reporting" }, c.Evidence.RowTargets);
    }

    [Fact]
    public void One_database_is_named_alone_and_many_are_shortened()
    {
        Assert.Equal("No recent full or differential backup of Sales", AlertEvidenceRules.Backup(new[] { Gap("Sales", 40) }, T, Ctx())!.Title);
        var many = AlertEvidenceRules.Backup(Enumerable.Range(1, 5).Select(i => Gap("Db" + i, 30 + i)).ToList(), T, Ctx())!;
        Assert.Equal("No recent full or differential backup: Db5, Db4, Db3 (+2 more)", many.Title); Assert.Equal(5, many.Evidence!.Rows.Count);
    }

    [Fact]
    public void A_database_never_backed_up_or_not_for_a_week_makes_it_critical()
    {
        Assert.Equal(2, AlertEvidenceRules.Backup(new[] { Gap("Old", 24 * 8) }, T, Ctx())!.Severity);
        var never = AlertEvidenceRules.Backup(new[] { Gap("Never", null, createdDaysAgo: 30) }, T, Ctx())!;
        Assert.Equal(2, never.Severity); Assert.Contains("No backup on record", never.Evidence!.Rows[0][7]);
        Assert.Equal(1, AlertEvidenceRules.Backup(new[] { Gap("Late", 30) }, T, Ctx())!.Severity);
    }

    [Fact]
    public void The_system_databases_alone_are_a_warning_never_critical_and_the_note_explains_them()
    {
        var sysOnly = AlertEvidenceRules.Backup(new[] { Gap("master", null, createdDaysAgo: 3000), Gap("model", 24 * 30), Gap("msdb", null, createdDaysAgo: 3000) }, T, Ctx())!;
        Assert.Equal(1, sysOnly.Severity); Assert.Equal("No recent full or differential backup: master, msdb, model", sysOnly.Title);
        Assert.Contains("system databases", sysOnly.Evidence!.Note); Assert.Contains("Ignored databases", sysOnly.Evidence.Note);
        Assert.Equal(2, AlertEvidenceRules.Backup(new[] { Gap("master", 90), Gap("Sales", 24 * 9) }, T, Ctx())!.Severity);        // a user database a week without a backup is critical
        Assert.DoesNotContain("system database", AlertEvidenceRules.Backup(new[] { Gap("Sales", 40) }, T, Ctx())!.Evidence!.Note);
    }

    [Fact]
    public void A_failed_read_of_the_database_list_says_so_instead_of_staying_vague()
    {
        var m = new Dictionary<string, object?> { ["dbs_missing_backup"] = 7, ["fleetBackupGaps_error"] = "The query took too long and was stopped (timeout)." };
        var c = Assert.Single(AlertRules.Evaluate(m, null, T, false), x => x.Kind == "backup");
        Assert.Contains("could not be listed", c.Detail); Assert.Contains("timeout", c.Detail);
    }

    [Fact]
    public void The_row_says_why_it_is_flagged_and_warns_about_a_full_recovery_database_without_log_backups()
    {
        var c = AlertEvidenceRules.Backup(new[] { Gap("Sales", 50, "FULL", lastLog: null) }, T, Ctx())!;
        var why = c.Evidence!.Rows[0][7];
        Assert.Contains("2 d 2 h", why); Assert.Contains("limit is 26 h", why); Assert.Contains("FULL recovery with no log backup", why);
        Assert.DoesNotContain("log backup in 24 h", AlertEvidenceRules.Backup(new[] { Gap("Sales", 50, "FULL", lastLog: Now.AddHours(-1)) }, T, Ctx())!.Evidence!.Rows[0][7]);
    }

    [Fact]
    public void The_steps_give_the_command_for_the_database_and_say_how_to_stop_the_alert_when_nothing_is_wrong()
    {
        var c = AlertEvidenceRules.Backup(new[] { Gap("Sales", 60) }, T, Ctx())!;
        Assert.Contains(c.Evidence!.Steps, s => s.Sql is not null && s.Sql.Contains("BACKUP DATABASE [Sales]") && s.Sql.Contains("COPY_ONLY"));
        Assert.Contains(c.Evidence.Steps, s => s.Text.Contains("Ignored databases"));
        Assert.Contains("availability-group", c.Evidence.Note);
    }

    [Fact]
    public void No_gaps_means_no_alert_and_a_failed_read_falls_back_to_the_old_summary_rule()
    {
        Assert.Null(AlertEvidenceRules.Backup(Array.Empty<BackupGap>(), T, Ctx()));
        var m = new Dictionary<string, object?> { ["dbs_missing_backup"] = 3 };
        var legacy = Assert.Single(AlertRules.Evaluate(m, null, T, false), c => c.Kind == "backup");
        Assert.Contains("3 database(s)", legacy.Title); Assert.Null(legacy.Evidence);
        Assert.DoesNotContain(AlertRules.Evaluate(m, null, T, false, new AlertContext { Now = Now, BackupGaps = new List<BackupGap>() }), c => c.Kind == "backup");   // the list says: none left
    }
}

public class LogAlertTests
{
    private static readonly AlertThresholds T = Make();
    private static AlertThresholds Make() { var t = new AlertThresholds(); t.Normalize(); return t; }
    private static LogInfo Log(string db, double sizeMb, double usedPct, string wait = "NOTHING", double room = 500_000, string recovery = "SIMPLE") =>
        new(db, recovery, wait, sizeMb, sizeMb * usedPct / 100, usedPct, room);

    [Fact]
    public void A_nearly_full_tiny_msdb_log_that_can_grow_is_not_an_alert()
    {
        Assert.Null(AlertEvidenceRules.LogRisk(Log("msdb", 2, 96, room: 500_000), T));
        Assert.Empty(AlertEvidenceRules.Logs(new[] { Log("msdb", 2, 96), Log("model", 8, 91), Log("master", 5, 88) }, T));
    }

    [Fact]
    public void The_same_log_is_an_alert_once_it_cannot_grow()
    {
        var r = AlertEvidenceRules.LogRisk(Log("msdb", 100, 95, room: 0), T);
        Assert.NotNull(r); Assert.Contains("room is left", r!.Value.Reason); Assert.Equal(2, r.Value.Severity);
        Assert.Equal(1, AlertEvidenceRules.LogRisk(Log("Sales", 100, 85, room: 0), T)!.Value.Severity);
    }

    [Fact]
    public void A_big_log_that_cannot_be_reused_is_a_warning_even_with_room_to_grow()
    {
        var r = AlertEvidenceRules.LogRisk(Log("Sales", 20_000, 88, "LOG_BACKUP", room: 200_000, recovery: "FULL"), T)!.Value;
        Assert.Equal(1, r.Severity); Assert.Contains("waiting for a log backup", r.Reason); Assert.Contains("19.5 GB", r.Reason);
    }

    [Fact]
    public void A_big_log_with_nothing_holding_it_and_room_to_grow_is_left_alone()
    {
        Assert.Null(AlertEvidenceRules.LogRisk(Log("Sales", 20_000, 88, "NOTHING", room: 200_000), T));
        Assert.Null(AlertEvidenceRules.LogRisk(Log("Sales", 20_000, 88, "CHECKPOINT", room: 200_000), T));
        Assert.Null(AlertEvidenceRules.LogRisk(Log("Sales", 800, 90, "LOG_BACKUP", room: 200_000), T));    // held, but small: it will be reused at the next log backup
        Assert.Null(AlertEvidenceRules.LogRisk(Log("Sales", 20_000, 40, "LOG_BACKUP", room: 0), T));       // not full
    }

    [Fact]
    public void The_steps_depend_on_what_holds_the_log()
    {
        string Sql(string wait) => string.Join("\n", AlertEvidenceRules.Logs(new[] { Log("Sales", 20_000, 95, wait, room: 0, recovery: "FULL") }, T)[0].Evidence!.Steps.Select(s => s.Sql));
        Assert.Contains("BACKUP LOG [Sales]", Sql("LOG_BACKUP")); Assert.Contains("RECOVERY SIMPLE", Sql("LOG_BACKUP"));
        Assert.Contains("DBCC OPENTRAN([Sales])", Sql("ACTIVE_TRANSACTION"));
        Assert.Contains("sys.master_files", Sql("NOTHING"));
        var ev = AlertEvidenceRules.Logs(new[] { Log("Sales", 20_000, 95, "REPLICATION", room: 0) }, T)[0].Evidence!;
        Assert.Contains(ev.Steps, s => s.Text.Contains("Log Reader"));
    }

    [Fact]
    public void The_alert_names_the_database_and_the_numbers()
    {
        var c = Assert.Single(AlertEvidenceRules.Logs(new[] { Log("Sales", 100, 95, room: 0) }, T));
        Assert.Equal("log:Sales", c.Key); Assert.StartsWith("The log of Sales is 95% full", c.Title);
        Assert.Contains("95 MB of 100 MB", c.Evidence!.What); Assert.Equal("db:Sales", c.Evidence.RowTargets[0]); Assert.Contains("cannot grow", c.Evidence.Rows[0][4]);
    }

    [Fact]
    public void Evaluate_uses_the_per_database_list_when_it_has_one_and_the_old_rule_otherwise()
    {
        var m = new Dictionary<string, object?> { ["log_used_pct"] = 96, ["log_used_db"] = "msdb" };
        Assert.Contains(AlertRules.Evaluate(m, null, T, false), c => c.Kind == "log" && c.Key == "log:msdb");                                             // the old behaviour, without the list
        Assert.DoesNotContain(AlertRules.Evaluate(m, null, T, false, new AlertContext { Logs = new List<LogInfo> { Log("msdb", 2, 96) } }), c => c.Kind == "log");   // with the list: noise gone
        Assert.Contains(AlertRules.Evaluate(m, null, T, false, new AlertContext { Logs = new List<LogInfo> { Log("Sales", 100, 96, room: 0) } }), c => c.Key == "log:Sales");
    }
}

public class OpenTransactionAlertTests
{
    private static readonly AlertThresholds T = Make();
    private static AlertThresholds Make() { var t = new AlertThresholds(); t.Normalize(); return t; }
    private static OpenTran Tran(int session = 87, long sec = 2400, string status = "sleeping", string? command = null, int blocking = 0, string? program = "Znode API", string? sql = "UPDATE Orders SET Total = 99.5 WHERE Email = 'a@b.com'") =>
        new(session, "svc_web", "WEB01", program, "Znode_Prod", status, sec, 85.3, 1204, blocking, command, null, new DateTime(2026, 10, 26, 10, 12, 0), sql);

    [Fact]
    public void The_alert_names_the_session_the_login_the_database_and_the_time()
    {
        var c = AlertEvidenceRules.OpenTransaction(new[] { Tran() }, T)!;
        Assert.Equal("opentran", c.Kind); Assert.Equal(1, c.Severity);
        Assert.Equal("Session 87 (svc_web) has had a transaction open for 40 min in Znode_Prod", c.Title);
        var ev = c.Evidence!;
        Assert.Contains("idle (sleeping)", ev.What); Assert.Contains("never committed", ev.What); Assert.Contains("1,204 lock", ev.What); Assert.Contains("85.3 MB", ev.What);
        Assert.Equal("session:87", ev.RowTargets[0]); Assert.Equal("WEB01", ev.Rows[0][2]); Assert.Equal("Znode API", ev.Rows[0][3]);
    }

    [Fact]
    public void A_running_session_is_described_as_busy_not_forgotten()
    {
        var c = AlertEvidenceRules.OpenTransaction(new[] { Tran(status: "running", command: "UPDATE") with { WaitType = "LCK_M_X" } }, T)!;
        Assert.Contains("still running UPDATE", c.Evidence!.What); Assert.Contains("LCK_M_X", c.Evidence.What); Assert.DoesNotContain("never committed", c.Evidence.What);
    }

    [Fact]
    public void The_statement_is_shown_without_its_values()
    {
        var shown = AlertEvidenceRules.OpenTransaction(new[] { Tran() }, T)!.Evidence!.Rows[0][10];
        Assert.DoesNotContain("a@b.com", shown); Assert.DoesNotContain("99.5", shown); Assert.Contains("UPDATE Orders", shown);
    }

    [Fact]
    public void The_steps_include_how_to_see_what_it_did_and_how_to_end_it()
    {
        var sql = string.Join("\n", AlertEvidenceRules.OpenTransaction(new[] { Tran() }, T)!.Evidence!.Steps.Select(s => s.Sql));
        Assert.Contains("DBCC INPUTBUFFER(87)", sql); Assert.Contains("sys.dm_tran_locks", sql); Assert.Contains("KILL 87", sql); Assert.Contains("STATUSONLY", sql);
    }

    [Fact]
    public void Blocking_for_a_long_time_makes_it_critical()
    {
        Assert.Equal(1, AlertEvidenceRules.OpenTransaction(new[] { Tran(sec: 1200, blocking: 3) }, T)!.Severity);
        Assert.Equal(2, AlertEvidenceRules.OpenTransaction(new[] { Tran(sec: 2400, blocking: 3) }, T)!.Severity);          // 4x the 10-minute limit and blocking others
        Assert.Contains("blocking 3 other", AlertEvidenceRules.OpenTransaction(new[] { Tran(blocking: 3) }, T)!.Evidence!.What);
    }

    [Theory]
    [InlineData("BACKUP DATABASE")]
    [InlineData("RESTORE DATABASE")]
    [InlineData("DBCC")]
    [InlineData("ALTER INDEX")]
    public void Planned_maintenance_is_not_reported_until_it_runs_for_hours(string command)
    {
        Assert.Null(AlertEvidenceRules.OpenTransaction(new[] { Tran(status: "running", command: command, sec: 3 * 3600) }, T));
        Assert.NotNull(AlertEvidenceRules.OpenTransaction(new[] { Tran(status: "running", command: command, sec: 7 * 3600) }, T));
        Assert.NotNull(AlertEvidenceRules.OpenTransaction(new[] { Tran(status: "sleeping", command: command, sec: 3 * 3600) }, T));    // idle is never "maintenance"
    }

    [Fact]
    public void Sessions_below_the_limit_and_this_tools_own_sessions_are_ignored()
    {
        Assert.Null(AlertEvidenceRules.OpenTransaction(new[] { Tran(sec: 300) }, T));
        Assert.Null(AlertEvidenceRules.OpenTransaction(new[] { Tran(program: "VishAi Monitor") }, T));
    }

    [Fact]
    public void Several_sessions_are_listed_oldest_first_and_the_alert_is_about_the_oldest()
    {
        var c = AlertEvidenceRules.OpenTransaction(new[] { Tran(11, 1000), Tran(22, 5000), Tran(33, 3000) }, T)!;
        Assert.Contains("Session 22", c.Title); Assert.Equal(new[] { "session:22", "session:33", "session:11" }, c.Evidence!.RowTargets);
    }

    [Fact]
    public void Without_the_detail_the_old_one_line_rule_still_applies()
    {
        var m = new Dictionary<string, object?> { ["oldest_open_tran_sec"] = 2400 };
        Assert.Contains("Open transaction for 40 min", Assert.Single(AlertRules.Evaluate(m, null, T, false), c => c.Kind == "opentran").Title);
        Assert.DoesNotContain(AlertRules.Evaluate(m, null, T, false, new AlertContext { OpenTrans = new List<OpenTran>() }), c => c.Kind == "opentran");
    }
}

public class AlertEvidencePlumbingTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly MonitorSettingsService _settings;
    public AlertEvidencePlumbingTests()
    {
        var name = Guid.NewGuid().ToString();
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
        _settings = new MonitorSettingsService(_sp.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MonitorOptions()));
    }
    public void Dispose() => _sp.Dispose();

    [Fact]
    public async Task The_evidence_is_saved_with_the_alert_refreshed_on_every_poll_and_goes_into_the_e_mail()
    {
        var engine = new AlertEngine(_sp.GetRequiredService<IServiceScopeFactory>(), _settings, NullLogger<AlertEngine>.Instance);
        var t = new AlertThresholds(); t.Normalize();
        AlertCandidate Cand(string db) => AlertEvidenceRules.Backup(new[] { new BackupGap(db, "SIMPLE", DateTime.Now.AddDays(-90), DateTime.Now.AddHours(-60), null, null, DateTime.Now.AddHours(-60), 3) }, t, new AlertContext { Now = DateTime.Now })!;
        await engine.ProcessAsync(1, "Prod1", new[] { Cand("Sales") }, true, default);
        await engine.ProcessAsync(1, "Prod1", new[] { Cand("Sales") }, true, default);
        MonitorAlert a;
        using (var s = _sp.CreateScope()) a = await s.ServiceProvider.GetRequiredService<AppDbContext>().MonitorAlerts.AsNoTracking().SingleAsync();
        Assert.Contains("Sales", a.EvidenceJson); Assert.Contains("BACKUP DATABASE", a.EvidenceJson);

        await engine.ProcessAsync(1, "Prod1", new[] { Cand("Reporting") }, true, default);        // the list changed: the stored evidence follows
        using (var s = _sp.CreateScope()) a = await s.ServiceProvider.GetRequiredService<AppDbContext>().MonitorAlerts.AsNoTracking().SingleAsync();
        Assert.Contains("Reporting", a.EvidenceJson); Assert.DoesNotContain("\"Sales\"", a.EvidenceJson); Assert.Equal("No recent full or differential backup of Reporting", a.Title);

        var html = AlertNotifier.EvidenceHtml(a);
        Assert.Contains("Reporting", html); Assert.Contains("What to do", html); Assert.Contains("<code>", html);
        Assert.Equal("", AlertNotifier.EvidenceHtml(new MonitorAlert { EvidenceJson = "{ not json" }));
        Assert.Equal("", AlertNotifier.EvidenceHtml(new MonitorAlert()));
    }

    [Fact]
    public void A_fix_may_only_act_on_objects_the_alert_itself_named()
    {
        var c = AlertEvidenceRules.Backup(new[] { new BackupGap("Sales", "SIMPLE", DateTime.Now.AddDays(-90), null, null, null, null, 3) }, new AlertThresholds(), new AlertContext { Now = DateTime.Now })!;
        var a = new MonitorAlert { EvidenceJson = AlertEngine.EvidenceOf(c) };
        var named = AlertFixService.Named(a);
        Assert.Contains("db:Sales", named); Assert.DoesNotContain("db:master", named); Assert.Empty(AlertFixService.Named(new MonitorAlert()));
    }

    [Fact]
    public void The_result_sets_of_the_evidence_queries_are_read_into_records()
    {
        var gaps = new ResultSetDto { Columns = new() { "db", "recovery", "create_date", "last_full", "last_diff", "last_log", "last_any", "data_gb" } };
        gaps.Rows.Add(new object?[] { "Sales", "FULL", new DateTime(2025, 1, 1), null, null, null, null, 12.5m });
        var g = Assert.Single(AlertContextReader.BackupGaps(gaps)); Assert.Equal("Sales", g.Database); Assert.Null(g.LastAny); Assert.Equal(12.5, g.DataGb);
        var logs = new ResultSetDto { Columns = new() { "db", "recovery", "reuse_wait", "size_mb", "used_mb", "used_pct", "grow_room_mb" } };
        logs.Rows.Add(new object?[] { "msdb", "SIMPLE", "NOTHING", 2.5m, 2.3m, 92.0m, 500000.0 });
        var l = Assert.Single(AlertContextReader.Logs(logs)); Assert.Equal(92, l.UsedPct); Assert.Equal(500000, l.GrowRoomMb);
        var trans = new ResultSetDto { Columns = new() { "session_id", "login_name", "host_name", "program_name", "status", "last_request_end_time", "db", "tran_sec", "log_mb", "locks", "blocking", "command", "wait_type", "last_sql" } };
        trans.Rows.Add(new object?[] { (short)87, "svc", "WEB01", "api", "sleeping", new DateTime(2026, 10, 26, 10, 12, 0), "Znode", 2400, 85.3m, 5, 0, null, null, "SELECT 1" });
        var o = Assert.Single(AlertContextReader.OpenTrans(trans)); Assert.Equal(87, o.Session); Assert.Equal(2400, o.Seconds); Assert.Equal("Znode", o.Database);
        Assert.Empty(AlertContextReader.OpenTrans(new ResultSetDto { Columns = new() { "something_else" } }));                       // an unexpected shape never throws
    }
}
