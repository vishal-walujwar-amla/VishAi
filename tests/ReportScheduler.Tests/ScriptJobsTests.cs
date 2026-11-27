using Hangfire;
using Hangfire.Common;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Operations;
using ReportScheduler.Services.ScriptJobs;
using ReportScheduler.Services.Toolkit;
using ReportScheduler.Services.Users;
using ReportScheduler.Services.ZnodeUpgrade;
using Xunit;

namespace ReportScheduler.Tests;

public sealed class ScriptJobsTests
{
    private static SjStepDef Step(int seq, string sql, string db = "Sales", string? onFailure = "stop", bool enabled = true, string? reference = "m:3") =>
        new(seq, "Step " + seq, reference, db, sql, onFailure, 0, 60, 3600, enabled);

    [Fact]
    public void A_valid_job_has_no_blocking_problem()
    {
        var issues = SjLogic.Validate("Nightly", "30 2 * * *", "UTC", "never", null, new[] { Step(1, "EXEC dbo.usp_Load;"), Step(2, "UPDATE dbo.T SET x = 1;", "Azure1") });
        Assert.DoesNotContain(issues, i => i.Blocking);
    }

    [Theory]
    [InlineData("SHUTDOWN WITH NOWAIT;", "SHUTDOWN")]
    [InlineData("EXEC master..xp_cmdshell 'dir';", "XP_CMDSHELL")]
    [InlineData("DROP DATABASE Sales;", "DROP DATABASE")]
    [InlineData("USE Other;\nGO\nSELECT 1;", "USE Other")]
    [InlineData("   ", "no script")]
    public void Dangerous_or_misdirected_scripts_are_refused(string sql, string expected)
    {
        var issues = SjLogic.Validate("Job", null, "UTC", "never", null, new[] { Step(1, sql) });
        Assert.Contains(issues, i => i.Blocking && i.Step == 1 && i.Text.Contains(expected, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Use_of_the_steps_own_database_is_allowed()
    {
        var issues = SjLogic.Validate("Job", null, "UTC", "never", null, new[] { Step(1, "USE [Sales];\nGO\nEXEC dbo.p;") });
        Assert.DoesNotContain(issues, i => i.Blocking);
    }

    [Fact]
    public void Job_level_settings_are_checked()
    {
        var issues = SjLogic.Validate("", "every night", "Mars/Olympus", "sometimes", "not-an-email", new[] { Step(1, "SELECT 1;") with { RetryCount = 50, TimeoutSeconds = 1 } });
        Assert.Contains(issues, i => i.Blocking && i.Text.Contains("name"));
        Assert.Contains(issues, i => i.Blocking && i.Text.Contains("five fields"));
        Assert.Contains(issues, i => i.Blocking && i.Text.Contains("time zone"));
        Assert.Contains(issues, i => i.Blocking && i.Text.Contains("e-mail"));
        Assert.Contains(issues, i => i.Blocking && i.Text.Contains("not-an-email"));
        Assert.Contains(issues, i => i.Blocking && i.Text.Contains("Retries"));
        Assert.Contains(issues, i => i.Blocking && i.Text.Contains("timeout"));
    }

    [Fact]
    public void No_step_or_only_disabled_steps_is_refused()
    {
        Assert.Contains(SjLogic.Validate("Job", null, "UTC", "never", null, Array.Empty<SjStepDef>()), i => i.Blocking);
        Assert.Contains(SjLogic.Validate("Job", null, "UTC", "never", null, new[] { Step(1, "SELECT 1;", enabled: false) }), i => i.Blocking && i.Text.Contains("disabled"));
    }

    [Fact]
    public void The_approval_hash_changes_with_steps_targets_and_scripts_but_not_line_endings()
    {
        var a = SjLogic.Hash(new[] { Step(1, "EXEC a;\r\nEXEC b;"), Step(2, "EXEC c;") });
        Assert.Equal(a, SjLogic.Hash(new[] { Step(1, "EXEC a;\nEXEC b;"), Step(2, "EXEC c;") }));
        Assert.NotEqual(a, SjLogic.Hash(new[] { Step(1, "EXEC a;\nEXEC b;"), Step(2, "EXEC c2;") }));
        Assert.NotEqual(a, SjLogic.Hash(new[] { Step(1, "EXEC a;\nEXEC b;"), Step(2, "EXEC c;", "OtherDb") }));
        Assert.NotEqual(a, SjLogic.Hash(new[] { Step(1, "EXEC a;\nEXEC b;"), Step(2, "EXEC c;", reference: "m:4") }));
        Assert.NotEqual(a, SjLogic.Hash(new[] { Step(1, "EXEC a;\nEXEC b;"), Step(2, "EXEC c;", onFailure: "continue") }));
        Assert.NotEqual(a, SjLogic.Hash(new[] { Step(1, "EXEC c;"), Step(2, "EXEC a;\nEXEC b;") }));
    }

    [Theory]
    [InlineData(null, "On demand only")]
    [InlineData("*/15 * * * *", "Every 15 minutes")]
    [InlineData("5 * * * *", "Every hour at :05")]
    [InlineData("0 */2 * * *", "Every 2 hours at :00")]
    [InlineData("30 2 * * *", "Daily at 02:30 (UTC)")]
    [InlineData("0 6 * * 1-5", "Weekdays at 06:00 (UTC)")]
    [InlineData("0 6 * * 1,3,5", "Weekly on Mon, Wed, Fri at 06:00 (UTC)")]
    [InlineData("15 1 10 * *", "Monthly on day 10 at 01:15 (UTC)")]
    [InlineData("0 0 1 1 *", "cron 0 0 1 1 * (UTC)")]
    public void Schedules_are_described_in_words(string? cron, string expected) => Assert.Equal(expected, SjLogic.Describe(cron, "UTC"));

    [Fact]
    public void Next_fire_times_follow_the_cron_in_its_time_zone()
    {
        var from = new DateTime(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);
        var next = SjLogic.Occurrences("0 2 * * *", "UTC", from, from.AddDays(3));
        Assert.Equal(new[] { new DateTime(2026, 11, 19, 2, 0, 0), new DateTime(2026, 11, 20, 2, 0, 0), new DateTime(2026, 11, 21, 2, 0, 0) }, next);
        var india = SjLogic.Next("0 2 * * *", "Asia/Kolkata", from);
        Assert.Equal(new DateTime(2026, 11, 18, 20, 30, 0), india);   // 02:00 IST = 20:30 UTC the day before
        Assert.Null(SjLogic.Next(null, "UTC", from));
        Assert.Empty(SjLogic.Occurrences("bad", "UTC", from, from.AddDays(1)));
    }

    [Fact]
    public void The_outcome_of_a_run_follows_the_failure_handling_of_its_steps()
    {
        Assert.Equal("Succeeded", SjLogic.Outcome(new[] { ("Succeeded", "stop"), ("Skipped", "stop") }, false));
        Assert.Equal("CompletedWithErrors", SjLogic.Outcome(new[] { ("Failed", "continue"), ("Succeeded", "stop") }, false));
        Assert.Equal("Failed", SjLogic.Outcome(new[] { ("Succeeded", "stop"), ("Failed", "stop"), ("Cancelled", "stop") }, false));
        Assert.Equal("Stopped", SjLogic.Outcome(new[] { ("Cancelled", "stop") }, true));
        Assert.Equal(2, SjLogic.RetryFrom(new[] { (1, "Succeeded"), (2, "Failed"), (3, "Cancelled") }));
        Assert.Null(SjLogic.RetryFrom(new[] { (1, "Succeeded") }));
        Assert.True(SjLogic.Retryable("sql")); Assert.False(SjLogic.Retryable("check")); Assert.False(SjLogic.Retryable("stopped"));
    }

    [Fact]
    public void Platforms_come_from_the_engine_edition()
    {
        Assert.Equal("AzureSqlDatabase", SjLogic.PlatformOf(5));
        Assert.Equal("ManagedInstance", SjLogic.PlatformOf(8));
        Assert.Equal("SqlServer", SjLogic.PlatformOf(3));
    }

    [Theory]
    [InlineData("INSERT INTO AzureSQLGSWBatch3.GSW.dbo.FlatOrders SELECT * FROM dbo.Orders;", "AzureSQLGSWBatch3")]
    [InlineData("INSERT [Azure SQL 3].[GSW]..[FlatOrders] (Id) VALUES (1);", "Azure SQL 3")]
    [InlineData("SELECT * FROM OPENQUERY(AzureLink, 'SELECT 1');", "AzureLink")]
    [InlineData("EXEC ('EXEC dbo.p') AT [AzureLink];", "AzureLink")]
    [InlineData("SELECT * FROM OPENROWSET('MSOLEDBSQL', 'Server=x;', 'SELECT 1');", "OPENROWSET")]
    public void Linked_server_use_is_detected(string sql, string expected) => Assert.Contains(expected, SjLogic.LinkedServerRefs(sql));

    [Theory]
    [InlineData("UPDATE dbo.Orders SET Synced = 1;")]
    [InlineData("SELECT d.x FROM Sales.dbo.Orders d;")]                              // three-part name: same server
    [InlineData("-- INSERT Azure.GSW.dbo.T VALUES (1)\nSELECT 'A.B.C.D';")]          // comment and string
    [InlineData("SELECT t.c.value('(a)[1]', 'int') FROM dbo.T t;")]                  // xml method call
    public void Ordinary_scripts_are_not_reported_as_linked(string sql) => Assert.Empty(SjLogic.LinkedServerRefs(sql));

    [Fact]
    public void The_linked_server_check_stays_linear_on_hostile_input()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var evil in new[] { "a.b." + new string(' ', 200_000) + "x", "a." + new string(' ', 200_000) + ".", new string('[', 100_000), "OPENQUERY(" + new string(' ', 200_000), ")" + new string(' ', 200_000) + "AT" })
            SjLogic.LinkedServerRefs(evil, new[] { "AZLINK", "Other" });
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");
    }

    [Fact]
    public void A_linked_server_from_the_servers_own_list_is_found_by_name()
    {
        Assert.Equal(new[] { "AZLINK" }, SjLogic.LinkedServerRefs("EXEC AZLINK.GSW.dbo.usp_Load;", new[] { "AZLINK" }));
        Assert.Empty(SjLogic.LinkedServerRefs("EXEC dbo.usp_AZLINK;", new[] { "AZLINK" }));
    }

    [Fact]
    public void Linked_server_steps_get_a_warning_and_the_option_keeps_old_approvals_valid()
    {
        var issues = SjLogic.Validate("Job", null, "UTC", "never", null, new[] { Step(1, "INSERT AzureSQLGSWBatch3.GSW.dbo.T SELECT 1;") });
        Assert.Contains(issues, i => !i.Blocking && i.Text.Contains("linked server AzureSQLGSWBatch3"));
        Assert.DoesNotContain(issues, i => i.Blocking);
        var on = SjLogic.Hash(new[] { Step(1, "EXEC a;") });
        Assert.Equal(on, SjLogic.Hash(new[] { Step(1, "EXEC a;") }, null, "UTC", ""));                       // on demand, nobody e-mailed: as before
        Assert.NotEqual(on, SjLogic.Hash(new[] { Step(1, "EXEC a;") }, "* * * * *", "UTC", null));          // a schedule needs approval
        Assert.NotEqual(on, SjLogic.Hash(new[] { Step(1, "EXEC a;") }, null, "UTC", "x@evil.example"));     // so do new recipients
        Assert.Equal(SjLogic.Hash(new[] { Step(1, "EXEC a;") }, "0 2 * * *", "UTC", "a@x.com; B@y.com"), SjLogic.Hash(new[] { Step(1, "EXEC a;") }, "0 2 * * *", "UTC", "b@y.com,a@x.com"));
        Assert.Equal(on, SjLogic.Hash(new[] { Step(1, "EXEC a;") with { UseTransaction = true } }));
        Assert.NotEqual(on, SjLogic.Hash(new[] { Step(1, "EXEC a;") with { UseTransaction = false } }));
        Assert.True(SjLogic.IsDistributedTransactionError(new[] { 7399, 7391 }));
        Assert.False(SjLogic.IsDistributedTransactionError(new[] { 2627 }));
    }

    [Fact]
    public void Email_lists_are_parsed_and_checked()
    {
        var (list, err) = SjLogic.ParseEmails("a@x.com; b@y.org,a@x.com");
        Assert.Null(err); Assert.Equal(new[] { "a@x.com", "b@y.org" }, list);
        Assert.NotNull(SjLogic.ParseEmails("a@x.com; nope").Error);
    }
}

public sealed class ScriptJobsRightsTests
{
    private static System.Security.Claims.ClaimsPrincipal User(string role, string? perms = null)
    {
        var claims = new List<System.Security.Claims.Claim> { new(System.Security.Claims.ClaimTypes.Name, "u"), new(System.Security.Claims.ClaimTypes.Role, role) };
        if (perms is not null) { claims.Add(new("kind", "custom")); claims.Add(new("perm", perms)); }
        return new(new System.Security.Claims.ClaimsIdentity(claims, "test"));
    }

    [Theory]
    [InlineData("GET", "/api/script-jobs/overview", SjRights.View)]
    [InlineData("POST", "/api/script-jobs/validate", SjRights.Edit)]
    [InlineData("POST", "/api/script-jobs", SjRights.Edit)]
    [InlineData("PUT", "/api/script-jobs/4", SjRights.Edit)]
    [InlineData("DELETE", "/api/script-jobs/4", SjRights.Edit)]
    [InlineData("POST", "/api/script-jobs/4/enabled", SjRights.Edit)]
    [InlineData("POST", "/api/script-jobs/test", SjRights.Edit)]
    [InlineData("POST", "/api/script-jobs/4/approve", SjRights.Approve)]
    [InlineData("POST", "/api/script-jobs/4/run", SjRights.Run)]
    [InlineData("POST", "/api/script-jobs/runs/9/stop", SjRights.Run)]
    [InlineData("POST", "/api/script-jobs/runs/9/retry", SjRights.Run)]
    public void Every_request_needs_the_right_permission(string method, string path, string expected) => Assert.Equal(expected, SjRights.Required(method, path));

    [Fact]
    public void Approval_is_for_administrators_only_and_the_rest_can_be_granted()
    {
        Assert.True(SjRights.Has(User("Admin"), SjRights.Approve));
        Assert.False(SjRights.Has(User("custom", "view.scriptjobs,scriptjobs.edit,scriptjobs.run"), SjRights.Approve));
        Assert.False(SjRights.Has(User("Viewer"), SjRights.View));
        Assert.False(SjRights.Has(User("Operator"), SjRights.View));
        var dev = User("custom", "scriptjobs.edit");
        Assert.True(SjRights.Has(dev, SjRights.View)); Assert.True(SjRights.Has(dev, SjRights.Edit)); Assert.False(SjRights.Has(dev, SjRights.Run));
        Assert.False(SjRights.Has(User("custom", "view.znode"), SjRights.View));
        Assert.False(Permissions.Exists(SjRights.Approve));   // never offered on the role editor
    }

    [Fact]
    public void The_middleware_lets_granted_roles_into_the_area_and_keeps_built_in_viewers_out()
    {
        Assert.False(ViewerAccess.IsAllowed("GET", "/ScriptJobs"));
        Assert.False(ViewerAccess.IsAllowedForOperator("GET", "/api/script-jobs/overview"));
        Assert.False(ViewerAccess.IsAllowed("GET", "/UpgradeCenter"));
        Assert.True(RoleAccess.IsAllowed(new[] { "view.scriptjobs" }, "GET", "/ScriptJobs/Run/3"));
        Assert.True(RoleAccess.IsAllowed(new[] { "scriptjobs.run" }, "POST", "/api/script-jobs/runs/3/stop"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.reports" }, "GET", "/ScriptJobs"));
        // the hub opens with any of the three areas, never without one
        Assert.True(RoleAccess.IsAllowed(new[] { "view.znode" }, "GET", "/UpgradeCenter"));
        Assert.True(RoleAccess.IsAllowed(new[] { "scriptjobs.edit" }, "GET", "/UpgradeCenter"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.reports" }, "GET", "/UpgradeCenter"));
    }
}

public sealed class FakeRecurring : IRecurringJobManager
{
    public Dictionary<string, (Job Job, string Cron)> Jobs { get; } = new();
    public void AddOrUpdate(string recurringJobId, Job job, string cronExpression, RecurringJobOptions options) => Jobs[recurringJobId] = (job, cronExpression);
    public void Trigger(string recurringJobId) { }
    public void RemoveIfExists(string recurringJobId) => Jobs.Remove(recurringJobId);
}

/// <summary>A scratch application database plus target databases on LocalDB, with the script-job services wired as the app wires them.</summary>
public sealed class SjKit : IAsyncLifetime
{
    private readonly string _sfx = Guid.NewGuid().ToString("N")[..8];
    public string AppDb => "VishAiSjApp_" + _sfx;
    public string Cs(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;
    public ServiceProvider Sp = null!;
    public FakeJobs Jobs { get; } = new();
    public FakeRecurring Recurring { get; } = new();
    public ConnectionProtector Protector { get; } = new(new EphemeralDataProtectionProvider());
    public string Ref = "", LockedRef = "";
    private readonly List<string> _dbs = new();

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{AppDb}]");
        await DbBootstrapper.EnsureSchemaAsync(Cs(AppDb), NullLogger.Instance);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = Cs(AppDb) }).Build();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<IConfiguration>(cfg);
        s.AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs(AppDb), sql => sql.EnableRetryOnFailure(5)));
        s.Configure<MonitorOptions>(_ => { });
        s.AddSingleton(Protector);
        s.AddSingleton<MonitorTargets>();
        s.AddSingleton<IBackgroundJobClient>(Jobs);
        s.AddSingleton<IRecurringJobManager>(Recurring);
        s.AddSingleton(new OperationTracker());
        s.AddScoped<ServerVault>(); s.AddScoped<MigrationConnectionStore>(); s.AddScoped<EndpointResolver>();
        s.AddScoped<MonitorAuditor>(); s.AddScoped<SjService>(); s.AddScoped<SjRunner>();
        Sp = s.BuildServiceProvider();
        using var scope = Sp.CreateScope(); var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var open = new TargetDatabase { Name = "LocalDB", ConnectionStringProtected = Protector.Protect(LocalDbAudit.Master), IsActive = true, AllowChanges = true };
        var locked = new TargetDatabase { Name = "LocalDB read-only", ConnectionStringProtected = Protector.Protect(LocalDbAudit.Master), IsActive = true, AllowChanges = false };
        app.TargetDatabases.AddRange(open, locked); await app.SaveChangesAsync();
        Ref = "m:" + open.Id; LockedRef = "m:" + locked.Id;
    }

    public async Task<string> NewDbAsync(string sql)
    {
        var db = "VishAiSj_" + _sfx + "_" + _dbs.Count; _dbs.Add(db);
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{db}]");
        await ZupKit.ExecAsync(Cs(db), sql);
        return db;
    }

    public async Task<object?> ScalarAsync(string db, string sql)
    {
        await using var c = new SqlConnection(Cs(db)); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c); return await cmd.ExecuteScalarAsync();
    }

    public async Task DisposeAsync()
    {
        Sp?.Dispose();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        foreach (var db in _dbs.Append(AppDb))
            try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];"); } catch { }
    }

    public async Task<T> WithAsync<T>(Func<SjService, AppDbContext, Task<T>> f)
    {
        using var scope = Sp.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<SjService>(), scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task RunAsync(long runId)
    {
        using var scope = Sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SjRunner>().RunAsync(runId, CancellationToken.None);
    }

    public async Task FireAsync(int jobId)
    {
        using var scope = Sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SjRunner>().FireAsync(jobId, CancellationToken.None);
    }

    /// <summary>The hash of the job as it is stored: what an approver who just opened the page was shown.</summary>
    public static async Task<string> HashOf(AppDbContext db, int jobId) =>
        SjService.JobHash(await db.SjJobs.AsNoTracking().FirstAsync(j => j.Id == jobId), await db.SjSteps.AsNoTracking().Where(s => s.JobId == jobId).OrderBy(s => s.Seq).ToListAsync());

    public Task<List<SjRunStep>> StepsAsync(long run) => WithAsync((_, db) => db.SjRunSteps.AsNoTracking().Where(s => s.RunId == run).OrderBy(s => s.Seq).ToListAsync());
    public Task<SjRun> RunRowAsync(long run) => WithAsync((_, db) => db.SjRuns.AsNoTracking().FirstAsync(r => r.Id == run));

    public static SjStepBody S(string name, string reference, string db, string sql, string onFailure = "stop", int retries = 0) =>
        new(null, name, reference, db, sql, onFailure, retries, 0, 60, true);
}

[Collection("LocalDb")]
public sealed class ScriptJobsLocalDbTests : IClassFixture<SjKit>
{
    private readonly SjKit _k;
    public ScriptJobsLocalDbTests(SjKit k) { _k = k; }

    private const string Schema = "CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Synced bit NOT NULL DEFAULT 0); INSERT dbo.Orders (Id) VALUES (1), (2), (3);" +
                                  "EXEC('CREATE PROCEDURE dbo.usp_Sync AS UPDATE dbo.Orders SET Synced = 1;');";

    [Fact]
    public async Task Steps_run_in_order_on_two_databases_only_after_approval_and_the_schedule_queues_runs()
    {
        if (!LocalDbAudit.Available) return;
        var a = await _k.NewDbAsync(Schema);
        var b = await _k.NewDbAsync("CREATE TABLE dbo.Log (Msg varchar(100));");
        var name = "Nightly " + Guid.NewGuid().ToString("N")[..4];
        var body = new SjJobBody(name, null, true, "0 2 * * *", "UTC", "never", null, new[]
        {
            SjKit.S("Sync orders", _k.Ref, a, "EXEC dbo.usp_Sync;\nGO\nPRINT 'synced';"),
            SjKit.S("Log it", _k.Ref, b, "INSERT dbo.Log VALUES ('done');"),
        });
        var (id, approved, _) = await _k.WithAsync((svc, _) => svc.SaveAsync(null, body, "tester", CancellationToken.None));
        Assert.False(approved);
        Assert.False(_k.Recurring.Jobs.ContainsKey(SjService.RecurringId(id)));   // not approved = not scheduled
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync((svc, _) => svc.RunNowAsync(id, "tester", CancellationToken.None)));
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync(async (svc, db) => { await svc.ApproveAsync(id, "wrong name", await SjKit.HashOf(db, id), "tester", CancellationToken.None); return 0; }));

        await _k.WithAsync(async (svc, db) => { await svc.ApproveAsync(id, name, await SjKit.HashOf(db, id), "approver", CancellationToken.None); return 0; });
        Assert.Equal("0 2 * * *", _k.Recurring.Jobs[SjService.RecurringId(id)].Cron);

        // the schedule fires: a run is queued and executed
        var before = _k.Jobs.Created.Count;
        await _k.FireAsync(id);
        Assert.Equal(before + 1, _k.Jobs.Created.Count);
        var runId = await _k.WithAsync((_, db) => db.SjRuns.Where(r => r.JobId == id).OrderByDescending(r => r.Id).Select(r => r.Id).FirstAsync());
        Assert.Equal("Schedule", (await _k.RunRowAsync(runId)).Trigger);
        // a second firing while the first is still queued is recorded as skipped, not run twice
        await _k.FireAsync(id);
        Assert.True(await _k.WithAsync((_, db) => db.SjRuns.AnyAsync(r => r.JobId == id && r.Status == "Skipped")));

        await _k.RunAsync(runId);
        Assert.Equal("Succeeded", (await _k.RunRowAsync(runId)).Status);
        var steps = await _k.StepsAsync(runId);
        Assert.All(steps, s => Assert.Equal("Succeeded", s.Status));
        Assert.All(steps, s => Assert.Equal("SqlServer", s.Platform));
        Assert.Equal(3, Convert.ToInt32(await _k.ScalarAsync(a, "SELECT COUNT(*) FROM dbo.Orders WHERE Synced = 1")));
        Assert.Equal(1, Convert.ToInt32(await _k.ScalarAsync(b, "SELECT COUNT(*) FROM dbo.Log")));
        Assert.True(await _k.WithAsync((_, db) => db.SjRunLogs.AnyAsync(l => l.RunId == runId && l.Level == "print" && l.Message == "synced")));

        // editing a script withdraws the approval and stops the schedule
        var changed = body with { Steps = new[] { body.Steps![0], SjKit.S("Log it", _k.Ref, b, "INSERT dbo.Log VALUES ('changed');") } };
        var detail = await _k.WithAsync((svc, _) => svc.SaveAsync(id, changed, "tester", CancellationToken.None));
        Assert.False(detail.Approved);
        Assert.False(_k.Recurring.Jobs.ContainsKey(SjService.RecurringId(id)));
    }

    [Fact]
    public async Task A_failed_step_rolls_back_stops_the_job_and_a_retry_starts_at_that_step()
    {
        if (!LocalDbAudit.Available) return;
        var a = await _k.NewDbAsync(Schema);
        var name = "Fragile " + Guid.NewGuid().ToString("N")[..4];
        var body = new SjJobBody(name, null, true, null, "UTC", "never", null, new[]
        {
            SjKit.S("First", _k.Ref, a, "UPDATE dbo.Orders SET Synced = 1 WHERE Id = 1;"),
            SjKit.S("Breaks", _k.Ref, a, "UPDATE dbo.Orders SET Synced = 1 WHERE Id = 2;\nGO\nINSERT dbo.Orders (Id) VALUES (1);", retries: 1),
            SjKit.S("Never reached", _k.Ref, a, "UPDATE dbo.Orders SET Synced = 1 WHERE Id = 3;"),
        });
        var (id, _, _) = await _k.WithAsync((svc, _) => svc.SaveAsync(null, body, "tester", CancellationToken.None));
        await _k.WithAsync(async (svc, db) => { await svc.ApproveAsync(id, name, await SjKit.HashOf(db, id), "tester", CancellationToken.None); return 0; });
        var runId = await _k.WithAsync((svc, _) => svc.RunNowAsync(id, "tester", CancellationToken.None));
        await _k.RunAsync(runId);

        Assert.Equal("Failed", (await _k.RunRowAsync(runId)).Status);
        var steps = await _k.StepsAsync(runId);
        Assert.Equal(new[] { "Succeeded", "Failed", "Cancelled" }, steps.Select(s => s.Status));
        Assert.Equal(2, steps[1].Attempts);                       // one retry
        Assert.True(steps[1].Atomic);
        Assert.Contains("PRIMARY KEY", steps[1].Error);
        Assert.Equal(0, Convert.ToInt32(await _k.ScalarAsync(a, "SELECT Synced FROM dbo.Orders WHERE Id = 2")));   // the whole step rolled back
        Assert.Equal(1, Convert.ToInt32(await _k.ScalarAsync(a, "SELECT Synced FROM dbo.Orders WHERE Id = 1")));

        // the step is fixed in place? no: the job is unchanged, so a retry reruns it from step 2 and fails again the same way
        var retry = await _k.WithAsync((svc, _) => svc.RetryAsync(runId, "tester", CancellationToken.None));
        var retrySteps = await _k.StepsAsync(retry);
        Assert.Equal(new[] { "Skipped", "Pending", "Pending" }, retrySteps.Select(s => s.Status));
        await _k.RunAsync(retry);
        Assert.Equal("Failed", (await _k.RunRowAsync(retry)).Status);
    }

    [Fact]
    public async Task Continue_on_failure_lets_later_steps_run_and_the_run_completes_with_errors()
    {
        if (!LocalDbAudit.Available) return;
        var a = await _k.NewDbAsync(Schema);
        var name = "Lenient " + Guid.NewGuid().ToString("N")[..4];
        var body = new SjJobBody(name, null, true, null, "UTC", "never", null, new[]
        {
            SjKit.S("Fails", _k.Ref, a, "SELECT 1/0;", "continue"),
            SjKit.S("Still runs", _k.Ref, a, "EXEC dbo.usp_Sync;"),
        });
        var (id, _, _) = await _k.WithAsync((svc, _) => svc.SaveAsync(null, body, "tester", CancellationToken.None));
        await _k.WithAsync(async (svc, db) => { await svc.ApproveAsync(id, name, await SjKit.HashOf(db, id), "tester", CancellationToken.None); return 0; });
        var runId = await _k.WithAsync((svc, _) => svc.RunNowAsync(id, "tester", CancellationToken.None));
        await _k.RunAsync(runId);
        Assert.Equal("CompletedWithErrors", (await _k.RunRowAsync(runId)).Status);
        Assert.Equal(new[] { "Failed", "Succeeded" }, (await _k.StepsAsync(runId)).Select(s => s.Status));
        Assert.Equal(3, Convert.ToInt32(await _k.ScalarAsync(a, "SELECT COUNT(*) FROM dbo.Orders WHERE Synced = 1")));
    }

    /// <summary>
    /// A write through a linked server inside the step's transaction is promoted to a distributed transaction (against Azure SQL Database: Msg 7391;
    /// through a loopback linked server on LocalDB: Msg 3910). A script naming the linked server runs without the wrapper from the start; one that
    /// hides it (a synonym, a procedure) fails wrapped, is rolled back, and runs again without the wrapper.
    /// </summary>
    [Fact]
    public async Task Writes_through_a_linked_server_run_without_a_wrapping_transaction()
    {
        if (!LocalDbAudit.Available) return;
        var link = "SJLOOP_" + Guid.NewGuid().ToString("N")[..6];
        var a = await _k.NewDbAsync("CREATE TABLE dbo.Flat (Id int);");
        // loopback linked server signed in with a throwaway SQL login: the Windows token of a SqlClient connection cannot be passed on
        var instance = Convert.ToString(await _k.ScalarAsync(a, "SELECT CAST(SERVERPROPERTY('InstanceName') AS nvarchar(128))"));
        var pw = "Sj!" + Guid.NewGuid().ToString("N");
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE LOGIN [{link}] WITH PASSWORD = N'{pw}', CHECK_POLICY = OFF; ALTER SERVER ROLE sysadmin ADD MEMBER [{link}];" +
            $"EXEC sp_addlinkedserver @server=N'{link}', @srvproduct=N'', @provider=N'MSOLEDBSQL', @datasrc=N'np:\\\\.\\pipe\\{instance}\\tsql\\query', @provstr=N'TrustServerCertificate=Yes';" +
            $"EXEC sp_addlinkedsrvlogin @rmtsrvname=N'{link}', @useself=N'False', @locallogin=NULL, @rmtuser=N'{link}', @rmtpassword=N'{pw}';" +
            $"EXEC sp_serveroption N'{link}', 'rpc out', 'true';");
        // the job connects with that SQL login too: a SqlClient Windows session on LocalDB cannot open the linked server's outbound connection
        var sqlRef = await _k.WithAsync(async (_, db) =>
        {
            var t = new TargetDatabase { Name = "LocalDB SQL login " + link, IsActive = true, AllowChanges = true,
                ConnectionStringProtected = _k.Protector.Protect($"Server=(localdb)\\MSSQLLocalDB;User ID={link};Password={pw};TrustServerCertificate=true") };
            db.TargetDatabases.Add(t); await db.SaveChangesAsync(); return "m:" + t.Id;
        });
        try
        {
            await ZupKit.ExecAsync(_k.Cs(a), $"CREATE SYNONYM dbo.RemoteFlat FOR [{link}].[{a}].dbo.Flat;");
            var name = "Linked " + Guid.NewGuid().ToString("N")[..4];
            var body = new SjJobBody(name, null, true, null, "UTC", "never", null, new[]
            {
                SjKit.S("Named", sqlRef, a, $"INSERT INTO [{link}].[{a}].dbo.Flat (Id) VALUES (1);"),
                SjKit.S("Hidden", sqlRef, a, "INSERT INTO dbo.RemoteFlat (Id) VALUES (2);"),
                // the shape used for migration sync-up: remote statements with EXEC ... AT, GO-separated
                SjKit.S("Exec at", sqlRef, a, $"EXEC ('INSERT INTO [{a}].dbo.Flat (Id) VALUES (3)') AT [{link}];\nGO\nEXEC ('DELETE FROM [{a}].dbo.Flat WHERE Id = 3') AT [{link}];\nGO\nEXEC ('INSERT INTO [{a}].dbo.Flat (Id) VALUES (3)') AT [{link}];"),
            });
            var (id, _, _) = await _k.WithAsync((svc, _) => svc.SaveAsync(null, body, "tester", CancellationToken.None));
            await _k.WithAsync(async (svc, db) => { await svc.ApproveAsync(id, name, await SjKit.HashOf(db, id), "tester", CancellationToken.None); return 0; });
            var runId = await _k.WithAsync((svc, _) => svc.RunNowAsync(id, "tester", CancellationToken.None));
            await _k.RunAsync(runId);

            var steps = await _k.StepsAsync(runId);
            var log = await _k.WithAsync((_, db) => db.SjRunLogs.AsNoTracking().Where(l => l.RunId == runId).OrderBy(l => l.Id).Select(l => l.Message).ToListAsync());
            Assert.True((await _k.RunRowAsync(runId)).Status == "Succeeded", string.Join("\n", log));
            Assert.All(steps, s => Assert.False(s.Atomic));
            Assert.Equal(1, steps[0].Attempts);                 // detected up front
            Assert.Equal(2, steps[1].Attempts);                 // wrapped attempt rolled back, then run without the wrapper
            Assert.Equal(1, steps[2].Attempts);                 // EXEC ... AT is detected up front
            Assert.Equal(3, Convert.ToInt32(await _k.ScalarAsync(a, "SELECT COUNT(*) FROM dbo.Flat")));   // each row exactly once
            Assert.True(await _k.WithAsync((_, db) => db.SjRunLogs.AnyAsync(l => l.RunId == runId && l.Message.Contains("needs a distributed transaction"))));
        }
        finally
        {
            try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"EXEC sp_dropserver N'{link}', 'droplogins';"); } catch { }
            try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"DROP LOGIN [{link}];"); } catch { }
        }
    }

    [Fact]
    public async Task An_approval_covers_what_the_approver_saw_and_the_schedule()
    {
        if (!LocalDbAudit.Available) return;
        var a = await _k.NewDbAsync(Schema);
        var name = "Reviewed " + Guid.NewGuid().ToString("N")[..4];
        var body = new SjJobBody(name, null, true, null, "UTC", "never", null, new[] { SjKit.S("Sync", _k.Ref, a, "EXEC dbo.usp_Sync;") });
        var (id, _, _) = await _k.WithAsync((svc, _) => svc.SaveAsync(null, body, "dev", CancellationToken.None));
        var seen = await _k.WithAsync((_, db) => SjKit.HashOf(db, id));
        // someone changes the script while the administrator is reading the page: the approval of the old view is refused
        await _k.WithAsync((svc, _) => svc.SaveAsync(id, body with { Steps = new[] { SjKit.S("Sync", _k.Ref, a, "DELETE dbo.Orders;") } }, "dev", CancellationToken.None));
        var stale = await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync(async (svc, _) => { await svc.ApproveAsync(id, name, seen, "admin", CancellationToken.None); return 0; }));
        Assert.Contains("changed after you opened it", stale.Message);
        await _k.WithAsync(async (svc, db) => { await svc.ApproveAsync(id, name, await SjKit.HashOf(db, id), "admin", CancellationToken.None); return 0; });
        // an approved on-demand job cannot be put on a schedule (or get new e-mail recipients) without a new approval
        var scheduled = await _k.WithAsync((svc, _) => svc.SaveAsync(id, body with { Cron = "* * * * *", Steps = new[] { SjKit.S("Sync", _k.Ref, a, "DELETE dbo.Orders;") } }, "dev", CancellationToken.None));
        Assert.False(scheduled.Approved);
        Assert.False(_k.Recurring.Jobs.ContainsKey(SjService.RecurringId(id)));
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync((svc, _) => svc.RunNowAsync(id, "dev", CancellationToken.None)));
    }

    [Fact]
    public async Task A_registered_server_without_allow_changes_cannot_be_approved()
    {
        if (!LocalDbAudit.Available) return;
        var a = await _k.NewDbAsync(Schema);
        var name = "Locked " + Guid.NewGuid().ToString("N")[..4];
        var (id, _, issues) = await _k.WithAsync((svc, _) => svc.SaveAsync(null, new SjJobBody(name, null, true, null, "UTC", "never", null, new[] { SjKit.S("x", _k.LockedRef, a, "EXEC dbo.usp_Sync;") }), "tester", CancellationToken.None));
        Assert.Contains(issues, i => i.Blocking && i.Text.Contains("Allow changes"));
        var refused = await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync(async (svc, db) => { await svc.ApproveAsync(id, name, await SjKit.HashOf(db, id), "tester", CancellationToken.None); return 0; }));
        Assert.Contains("Allow changes", refused.Message);
        // the application database is never a target
        Assert.NotNull(await _k.WithAsync((svc, _) => svc.GateAsync("m:0", CancellationToken.None)));
    }
}
