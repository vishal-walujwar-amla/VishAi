using System.Text;
using Hangfire;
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
using ReportScheduler.Services.Toolkit;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Pure rules of "retry from the failed point": the status a person sees and the actions offered.</summary>
public sealed class MigrationRecoveryPureTests
{
    private static readonly DateTime Now = new(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc);
    private static RecoveryTable T(string name, string state, int batches, int? inFlight = null, int? failed = null, string? kind = null) => new(name, state, batches, inFlight, failed, kind, kind is null ? null : "boom", Now.AddMinutes(-1), Now.AddMinutes(-1));
    private static readonly RecoveryTable[] Tables = { T("dbo.A", "done", 1), T("dbo.B", "done", 1), T("dbo.C", "failed", 3, 4, 4, ErrorKinds.Data), T("dbo.D", "skipped", 0) };

    [Fact]
    public void A_failed_run_names_the_table_and_batch_and_offers_retry()
    {
        var a = MigrationRecovery.Assess("failed", null, Now.AddMinutes(-2), Now.AddMinutes(-9), false, null, null, Tables, Now);
        Assert.Equal("failed", a.Status);
        Assert.Equal("Migration paused at dbo.C, batch 4. Completed data is saved. Resolve the issue and select Retry Failed Step to continue.", a.Message);
        Assert.Equal(new[] { "retry-failed", "view-error" }, a.Actions);
        Assert.Equal(("dbo.C", 4, ErrorKinds.Data), (a.Table, a.Batch, a.ErrorKind));
        Assert.Contains("2 of 4 table(s) completed", a.Checkpoint);
        Assert.Contains("constraint", a.Advice);
    }

    [Fact]
    public void Heartbeat_and_progress_are_judged_separately_so_a_long_batch_is_not_a_failure()
    {
        var running = new[] { T("dbo.A", "done", 1), T("dbo.C", "running", 3, 4) };
        // alive and recently committed
        Assert.Equal("running", MigrationRecovery.Assess("running", Now.AddSeconds(-10), Now.AddMinutes(-1), Now.AddMinutes(-5), false, null, null, running, Now).Status);
        // alive, but nothing committed for a long time: stuck, never "failed", only Stop is offered
        var stuck = MigrationRecovery.Assess("running", Now.AddSeconds(-10), Now.AddMinutes(-30), Now.AddMinutes(-40), false, null, null, new[] { running[0] with { LastProgressUtc = Now.AddMinutes(-30) }, running[1] with { LastProgressUtc = Now.AddMinutes(-30) } }, Now);
        Assert.Equal("stuck", stuck.Status); Assert.Equal(new[] { "stop" }, stuck.Actions); Assert.Contains("not treated as a failure", stuck.Message);
        // the worker stopped reporting: another attempt may take over
        var gone = MigrationRecovery.Assess("running", Now.AddMinutes(-10), Now.AddMinutes(-11), Now.AddMinutes(-20), false, null, null, running, Now);
        Assert.Equal("interrupted", gone.Status); Assert.Equal(new[] { "resume" }, gone.Actions); Assert.Contains("dbo.C, batch 4", gone.Message);
        Assert.Equal("interrupted", MigrationRecovery.Assess("running", null, null, Now.AddMinutes(-1), false, null, null, running, Now).Status);   // clean host shutdown
        // Stop pressed long ago and the worker still runs: force take-over
        Assert.Equal(new[] { "force" }, MigrationRecovery.Assess("running", Now.AddSeconds(-5), Now.AddMinutes(-1), Now.AddMinutes(-9), true, Now.AddMinutes(-5), null, running, Now).Actions);
        Assert.Equal(new[] { "stop" }, MigrationRecovery.Assess("running", Now.AddSeconds(-5), Now.AddMinutes(-1), Now.AddMinutes(-9), true, Now.AddSeconds(-30), null, running, Now).Actions);
    }

    [Fact]
    public void Cancelled_and_changed_runs_offer_the_right_way_back()
    {
        var c = MigrationRecovery.Assess("cancelled", null, null, null, false, null, null, new[] { T("dbo.A", "done", 1), T("dbo.C", "pending", 3) }, Now);
        Assert.Equal(new[] { "resume" }, c.Actions); Assert.Contains("Resume Remaining Migration", c.Message);
        var p = MigrationRecovery.Assess("failed", null, null, null, false, null, null, new[] { T("dbo.C", "failed", 3, null, null, ErrorKinds.PlanChanged) }, Now);
        Assert.Equal("plan-changed", p.Status); Assert.Equal(new[] { "restart-table", "view-error" }, p.Actions);
        Assert.Empty(MigrationRecovery.Assess("completed", null, null, null, false, null, null, Tables, Now).Actions);
        var early = MigrationRecovery.Assess("failed", null, null, null, false, null, "A server of this plan is no longer available.", Array.Empty<RecoveryTable>(), Now);
        Assert.Contains("no longer available", early.Message); Assert.Contains("retry-failed", early.Actions);
    }

    [Fact]
    public void Errors_are_sorted_into_kinds_a_person_can_act_on()
    {
        Assert.Equal(ErrorKinds.Timeout, ErrorKinds.Of(new TimeoutException()));
        Assert.Equal(ErrorKinds.Connection, ErrorKinds.Of(new IOException("reset")));
        Assert.Equal(ErrorKinds.Connection, ErrorKinds.Of(new AggregateException(new System.Net.Sockets.SocketException())));
        Assert.Equal(ErrorKinds.Other, ErrorKinds.Of(new InvalidOperationException("something else")));
        foreach (var k in new[] { ErrorKinds.Timeout, ErrorKinds.Connection, ErrorKinds.Permission, ErrorKinds.Data, ErrorKinds.Schema, ErrorKinds.PlanChanged, ErrorKinds.Other }) Assert.False(string.IsNullOrWhiteSpace(ErrorKinds.Advice(k)));
    }
}

/// <summary>A small related source (A parent with a natural key, B, C child of both, D child of C) on LocalDB; each test copies it into a new destination.</summary>
public sealed class RecoveryFixture : IAsyncLifetime
{
    private readonly string _sfx = Guid.NewGuid().ToString("N")[..8];
    public string Src => "VishAiRecSrc_" + _sfx;
    public string Cs(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;
    private readonly List<string> _dbs = new();

    public const string Ddl = """
        CREATE TABLE dbo.A (AId int IDENTITY(1,1) PRIMARY KEY, Code nvarchar(20) NOT NULL CONSTRAINT UQ_A_Code UNIQUE, Name nvarchar(50) NOT NULL);
        CREATE TABLE dbo.B (BId int NOT NULL PRIMARY KEY, Name nvarchar(50) NOT NULL);
        CREATE TABLE dbo.C (CId int NOT NULL PRIMARY KEY, AId int NOT NULL REFERENCES dbo.A (AId), BId int NOT NULL REFERENCES dbo.B (BId), Qty int NOT NULL);
        CREATE TABLE dbo.D (DId int NOT NULL PRIMARY KEY, CId int NOT NULL REFERENCES dbo.C (CId));
        """;

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await AcceptanceFixture.Exec(LocalDbAudit.Master, $"CREATE DATABASE [{Src}]"); _dbs.Add(Src);
        await AcceptanceFixture.Exec(Cs(Src), Ddl);
        var n = ";WITH n AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b) ";
        await AcceptanceFixture.Exec(Cs(Src), n + "INSERT dbo.A (Code, Name) SELECT CONCAT(N'A', RIGHT(CONCAT('000', i), 3)), CONCAT(N'Parent ', i) FROM n WHERE i <= 50;");
        await AcceptanceFixture.Exec(Cs(Src), n + "INSERT dbo.B (BId, Name) SELECT i, CONCAT(N'B ', i) FROM n WHERE i <= 20;");
        await AcceptanceFixture.Exec(Cs(Src), n + "INSERT dbo.C (CId, AId, BId, Qty) SELECT i, ((i * 7) % 50) + 1, (i % 20) + 1, i FROM n;");
        await AcceptanceFixture.Exec(Cs(Src), n + "INSERT dbo.D (DId, CId) SELECT i, (i * 2) FROM n WHERE i <= 500;");
    }

    /// <summary>An empty destination with the same tables, holding a few rows in A already so remapped ids differ from the source's.</summary>
    public async Task<string> NewDestinationAsync(string? extra = null)
    {
        var db = "VishAiRecDst_" + _sfx + "_" + _dbs.Count; _dbs.Add(db);
        await AcceptanceFixture.Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}]");
        await AcceptanceFixture.Exec(Cs(db), Ddl + "\nINSERT dbo.A (Code, Name) VALUES (N'JUNK1', N'x'), (N'JUNK2', N'x'), (N'A010', N'old name');" + (extra is null ? "" : "\n" + extra));
        return db;
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        foreach (var db in _dbs) try { await AcceptanceFixture.Exec(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];", 120); } catch { }
    }

    public static MigrationPlan Plan(string src, string dst, string? srcRef = null, string? dstRef = null, int timeout = 5) => new()
    {
        Name = "recovery-" + Guid.NewGuid().ToString("N")[..6], Mode = ExecModes.Direct,
        Source = new() { Ref = srcRef ?? "x", Database = src }, Destination = new() { Ref = dstRef ?? "y", Database = dst },
        Options = new() { BatchSize = 100, MinBatchSize = 100, MaxBatchSize = 100, Adaptive = false, MaxRetries = 0, MaxParallelTables = 1, WatchDestinationResources = false, CommandTimeoutSeconds = timeout },
        Tables =
        {
            new() { Table = "dbo.A", Strategy = Strategies.Upsert, Identity = IdentityModes.Remap, Mode = Incremental.Full, NaturalKey = new[] { "Code" } },
            new() { Table = "dbo.B", Strategy = Strategies.Insert, Identity = IdentityModes.Preserve, Mode = Incremental.Full },
            new() { Table = "dbo.C", Strategy = Strategies.Insert, Identity = IdentityModes.Preserve, Mode = Incremental.Full },
            new() { Table = "dbo.D", Strategy = Strategies.Insert, Identity = IdentityModes.Preserve, Mode = Incremental.Full },
        }
    };

    /// <summary>Everything arrived once: exact counts, no duplicate keys, and every C row still points at the parent with the same business key (A was remapped).</summary>
    public async Task AssertCompleteAsync(string dst)
    {
        foreach (var t in new[] { "B", "C", "D" }) Assert.Equal(await AcceptanceFixture.Scalar(Cs(Src), $"SELECT COUNT_BIG(*) FROM dbo.{t}"), await AcceptanceFixture.Scalar(Cs(dst), $"SELECT COUNT_BIG(*) FROM dbo.{t}"));
        Assert.Equal(50, await AcceptanceFixture.Scalar(Cs(dst), "SELECT COUNT_BIG(*) FROM dbo.A WHERE Code LIKE N'A%'"));
        Assert.Equal(0, await AcceptanceFixture.Scalar(Cs(dst), "SELECT COUNT_BIG(*) FROM (SELECT Code FROM dbo.A GROUP BY Code HAVING COUNT(*) > 1) x"));
        Assert.NotEqual(await AcceptanceFixture.Scalar(Cs(Src), "SELECT SUM(CAST(AId AS bigint)) FROM dbo.A"), await AcceptanceFixture.Scalar(Cs(dst), "SELECT SUM(CAST(AId AS bigint)) FROM dbo.A WHERE Code LIKE N'A%'"));
        async Task<Dictionary<int, string>> Refs(string db)
        {
            await using var c = new SqlConnection(Cs(db)); await c.OpenAsync();
            await using var r = await new SqlCommand("SELECT c.CId, a.Code FROM dbo.C c JOIN dbo.A a ON a.AId = c.AId", c).ExecuteReaderAsync();
            var d = new Dictionary<int, string>(); while (await r.ReadAsync()) d[r.GetInt32(0)] = r.GetString(1); return d;
        }
        var s = await Refs(Src); var d = await Refs(dst);
        Assert.Equal(s.Count, d.Count); Assert.All(s, kv => Assert.Equal(kv.Value, d[kv.Key]));
        Assert.Equal("Parent 10", await Name(dst));          // the row that already existed was updated, not duplicated
    }

    private async Task<string> Name(string dst) { await using var c = new SqlConnection(Cs(dst)); await c.OpenAsync(); return (string)(await new SqlCommand("SELECT Name FROM dbo.A WHERE Code = N'A010'", c).ExecuteScalarAsync())!; }
}

/// <summary>Recovery of the engine after a database timeout, network loss, an application crash, a worker crash, a failed batch, and a crash between commit and checkpoint.</summary>
[Collection("LocalDb")]
public sealed class MigrationRecoveryAcceptanceTests : IClassFixture<RecoveryFixture>
{
    private readonly RecoveryFixture _f;
    public MigrationRecoveryAcceptanceTests(RecoveryFixture f) { _f = f; }

    private static ResolvedEndpoint Ep(string cs) => new("local", new SqlConnectionStringBuilder(cs));
    private MigrationContext Ctx(MigrationPlan p, InMemoryRunStore store, Guid run, TestFaults? faults = null, Func<CancellationToken, Task>? fence = null, string? lockRes = null) =>
        new() { RunId = run, Source = Ep(_f.Cs(p.Source.Database!)), Destination = Ep(_f.Cs(p.Destination.Database!)), Options = p.Options, Store = store, Scope = p.Scope(), Faults = faults, Delay = (_, _) => Task.CompletedTask, Fence = fence, LockResource = lockRes };
    private static RunTableState St(InMemoryRunStore s, Guid run, string t) => s.Tables[run + "|" + t];
    private async Task<long> Count(string db, string t) => await AcceptanceFixture.Scalar(_f.Cs(db), $"SELECT COUNT_BIG(*) FROM {t}");

    [LocalDbFact]
    public async Task A_failed_batch_keeps_completed_tables_and_committed_batches_and_retry_continues_in_dependency_order()
    {
        var dst = await _f.NewDestinationAsync(); var plan = RecoveryFixture.Plan(_f.Src, dst); var store = new InMemoryRunStore(); var run = Guid.NewGuid();
        var faults = new TestFaults { Before = (t, b, _) => t == "dbo.C" && b == 4 ? new InvalidOperationException("injected: batch 4 rejected") : null };
        var first = await new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run, faults), null, true, default);

        Assert.Equal("failed", first.State);
        Assert.Equal(("done", "done"), (St(store, run, "dbo.A").State, St(store, run, "dbo.B").State));
        var c = St(store, run, "dbo.C");
        Assert.Equal(("failed", 3, 4, 4), (c.State, c.Batches, c.FailedBatch, c.InFlightBatch));
        Assert.Equal("skipped", St(store, run, "dbo.D").State);
        Assert.Equal(300, await Count(dst, "dbo.C"));          // batches 1-3 stay committed, batch 4 was rolled back as one transaction
        Assert.Equal(0, await Count(dst, "dbo.D"));

        // the cause is fixed: retry the same run
        var second = await new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run), null, true, default);
        Assert.Equal("completed", second.State);
        Assert.Contains(store.Logs, l => l.Contains("dbo.A already finished in an earlier attempt"));
        Assert.Contains(store.Logs, l => l.Contains("dbo.B already finished in an earlier attempt"));
        Assert.Contains(store.Logs, l => l.Contains("Batch 4 of dbo.C reconciled") && l.Contains("0 row(s) were already on the destination") && l.Contains("100 inserted"));
        var c2 = second.Tables.Single(t => t.Table == "dbo.C");
        Assert.Equal((10, 1000L, 0L), (c2.Batches, c2.RowsInserted, c2.RowsSkipped));
        Assert.True(second.Reconcile.All(r => r.Ok));
        await _f.AssertCompleteAsync(dst);
    }

    [LocalDbFact]
    public async Task A_database_timeout_pauses_the_run_and_the_retry_finishes_once_the_blocking_lock_is_gone()
    {
        var dst = await _f.NewDestinationAsync(); var plan = RecoveryFixture.Plan(_f.Src, dst); var store = new InMemoryRunStore(); var run = Guid.NewGuid();
        await using (var blocker = new SqlConnection(_f.Cs(dst)))
        {
            await blocker.OpenAsync();
            await using var tx = (SqlTransaction)await blocker.BeginTransactionAsync();
            await using (var hold = new SqlCommand("SELECT COUNT(*) FROM dbo.C WITH (TABLOCKX, HOLDLOCK)", blocker, tx)) await hold.ExecuteScalarAsync();
            var first = await new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run), null, true, default);
            Assert.Equal("failed", first.State);
            var c = St(store, run, "dbo.C");
            Assert.Equal((ErrorKinds.Timeout, 0, 1), (c.ErrorKind, c.Batches, c.FailedBatch));
            Assert.Equal("done", St(store, run, "dbo.B").State);
            await tx.RollbackAsync();
        }
        var second = await new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run), null, true, default);
        Assert.Equal("completed", second.State);
        await _f.AssertCompleteAsync(dst);
    }

    [LocalDbFact]
    public async Task Network_loss_before_or_after_a_commit_is_settled_from_the_destination_never_assumed()
    {
        var dst = await _f.NewDestinationAsync(); var plan = RecoveryFixture.Plan(_f.Src, dst); var store = new InMemoryRunStore(); var run = Guid.NewGuid();
        // the connection drops right after batch 4 committed: the worker cannot know it committed
        var faults = new TestFaults { After = (t, b) => t == "dbo.C" && b == 4 ? new IOException("injected: connection reset by peer") : null };
        var first = await new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run, faults), null, true, default);
        Assert.Equal("failed", first.State);
        var c = St(store, run, "dbo.C");
        Assert.Equal((ErrorKinds.Connection, 3, 4), (c.ErrorKind, c.Batches, c.InFlightBatch));
        Assert.Equal(400, await Count(dst, "dbo.C"));          // it did commit

        // and on the retry the connection drops before batch 6 commits
        faults = new TestFaults { Before = (t, b, _) => t == "dbo.C" && b == 6 ? new IOException("injected: network unreachable") : null };
        var second = await new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run, faults), null, true, default);
        Assert.Equal("failed", second.State);
        Assert.Contains(store.Logs, l => l.Contains("Batch 4 of dbo.C reconciled") && l.Contains("100 row(s) were already on the destination") && l.Contains("0 inserted"));
        Assert.Equal(500, await Count(dst, "dbo.C"));

        var third = await new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run), null, true, default);
        Assert.Equal("completed", third.State);
        Assert.Contains(store.Logs, l => l.Contains("Batch 6 of dbo.C reconciled") && l.Contains("0 row(s) were already"));
        await _f.AssertCompleteAsync(dst);
    }

    [LocalDbFact]
    public async Task An_application_crash_after_the_commit_but_before_the_checkpoint_writes_nothing_twice()
    {
        var dst = await _f.NewDestinationAsync(); var plan = RecoveryFixture.Plan(_f.Src, dst); var store = new InMemoryRunStore(); var run = Guid.NewGuid();
        var faults = new TestFaults { After = (t, b) => t == "dbo.C" && b == 6 ? new InjectedCrash("process died after the commit, before the checkpoint") : null };
        await Assert.ThrowsAsync<InjectedCrash>(() => new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run, faults), null, true, default));
        var c = St(store, run, "dbo.C");
        Assert.Equal((5, 6), (c.Batches, c.InFlightBatch));
        Assert.Equal(600, await Count(dst, "dbo.C"));

        var again = await new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run), null, true, default);
        Assert.Equal("completed", again.State);
        Assert.Contains(store.Logs, l => l.Contains("Batch 6 of dbo.C reconciled") && l.Contains("100 row(s) were already on the destination"));
        Assert.Equal(100, again.Tables.Single(t => t.Table == "dbo.C").RowsSkipped);
        await _f.AssertCompleteAsync(dst);
    }

    [LocalDbFact]
    public async Task A_frozen_worker_is_taken_over_fenced_off_and_never_commits_next_to_the_new_attempt()
    {
        var dst = await _f.NewDestinationAsync(); var plan = RecoveryFixture.Plan(_f.Src, dst, timeout: 60); var store = new InMemoryRunStore(); var run = Guid.NewGuid();
        var owner = 1; var lockRes = "VishAi_Migration_" + run.ToString("N");
        Func<int, Func<CancellationToken, Task>> fence = me => _ => owner == me ? Task.CompletedTask : Task.FromException(new FencedOffException());
        using var reached = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        // worker 1 freezes inside batch 4 of C: applied, lock held, not committed (a hung process)
        var f1 = new TestFaults { Before = (t, b, _) => { if (t == "dbo.C" && b == 4) { reached.Set(); release.Wait(TimeSpan.FromSeconds(90)); } return null; } };
        var w1 = Task.Run(() => new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run, f1, fence(1), lockRes), null, false, default));
        Assert.True(reached.Wait(TimeSpan.FromSeconds(60)), "worker 1 reached batch 4");

        // take-over: a new attempt owns the run from now on
        owner = 2;
        var w2 = Task.Run(() => new MigrationExecutor().RunAsync(plan, Ctx(plan, store, run, null, fence(2), lockRes), null, true, default));
        await Task.Delay(2500);
        Assert.False(w2.IsCompleted, "the new attempt waits for the destination lock instead of writing next to the old worker");
        Assert.Equal(3, St(store, run, "dbo.C").Batches);

        // the old worker wakes up: its commit is refused (fenced) and rolled back, which releases the lock
        release.Set();
        await Assert.ThrowsAsync<FencedOffException>(() => w1);
        var report = await w2;
        Assert.Equal("completed", report.State);
        Assert.True(report.Reconcile.All(r => r.Ok));
        await _f.AssertCompleteAsync(dst);
    }
}

/// <summary>The real job, lease, run store, attempt history and recovery service on a scratch application database (LocalDB).</summary>
public sealed class MigRecoveryKit : IAsyncLifetime
{
    private readonly string _sfx = Guid.NewGuid().ToString("N")[..8];
    public string AppDb => "VishAiRecApp_" + _sfx;
    public string Cs(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;
    public ServiceProvider Sp = null!;
    public FakeJobs Jobs { get; } = new();
    public string Ref = "";

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await AcceptanceFixture.Exec(LocalDbAudit.Master, $"CREATE DATABASE [{AppDb}]");
        await DbBootstrapper.EnsureSchemaAsync(Cs(AppDb), NullLogger.Instance);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = Cs(AppDb) }).Build();
        var s = new ServiceCollection();
        s.AddLogging(); s.AddSingleton<IConfiguration>(cfg);
        s.AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs(AppDb), sql => sql.EnableRetryOnFailure(5)));
        s.Configure<MonitorOptions>(_ => { }); s.Configure<MigrationOptions>(o => o.ScriptPath = Path.Combine(Path.GetTempPath(), "vishai-rec-" + _sfx));
        var protector = new ConnectionProtector(new EphemeralDataProtectionProvider());
        s.AddSingleton(protector); s.AddSingleton<MonitorTargets>(); s.AddSingleton<IBackgroundJobClient>(Jobs); s.AddSingleton(new OperationTracker());
        s.AddScoped<ServerVault>(); s.AddScoped<MigrationConnectionStore>(); s.AddScoped<EndpointResolver>(); s.AddScoped<MonitorAuditor>();
        s.AddScoped<MigrationService>(); s.AddScoped<MigrationRecoveryService>(); s.AddScoped<MigrationJob>();
        Sp = s.BuildServiceProvider();
        using var scope = Sp.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var srv = new TargetDatabase { Name = "LocalDB", ConnectionStringProtected = protector.Protect(LocalDbAudit.Master), IsActive = true };
        db.TargetDatabases.Add(srv); await db.SaveChangesAsync(); Ref = "m:" + srv.Id;
    }

    public async Task DisposeAsync()
    {
        Sp?.Dispose();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        try { await AcceptanceFixture.Exec(LocalDbAudit.Master, $"ALTER DATABASE [{AppDb}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{AppDb}];", 120); } catch { }
    }

    public async Task<T> With<T>(Func<IServiceProvider, Task<T>> f) { using var scope = Sp.CreateScope(); return await f(scope.ServiceProvider); }
    public Task RunJob(Guid id) => With(async sp => { await sp.GetRequiredService<MigrationJob>().RunAsync(id, null, CancellationToken.None); return 0; });
    public Task<MigrationRun> Run(Guid id) => With(sp => sp.GetRequiredService<AppDbContext>().MigrationRuns.AsNoTracking().FirstAsync(r => r.Id == id));
    public Task<List<MigrationRunAttempt>> Attempts(Guid id) => With(sp => sp.GetRequiredService<AppDbContext>().MigrationRunAttempts.AsNoTracking().Where(a => a.RunId == id).OrderBy(a => a.AttemptNo).ToListAsync());
    public async Task<RecoveryAssessment> Assess(Guid id)
    {
        var info = await With(sp => sp.GetRequiredService<MigrationRecoveryService>().InfoAsync(id, CancellationToken.None));
        return (RecoveryAssessment)info!.GetType().GetProperty("assessment")!.GetValue(info)!;
    }
    public Task<ServiceResult> Retry(Guid id, string kind) => With(sp => sp.GetRequiredService<MigrationRecoveryService>().RetryAsync(id, kind, "tester", CancellationToken.None));

    /// <summary>Creates, preflights, approves and starts a run of the plan (the job is queued, not run).</summary>
    public async Task<Guid> StartedRunAsync(MigrationPlan plan)
    {
        var id = await With(async sp =>
        {
            var svc = sp.GetRequiredService<MigrationService>();
            var created = await svc.CreateRunAsync(plan, false, "tester", CancellationToken.None); Assert.Null(created.Error);
            var rid = (Guid)created.Data!.GetType().GetProperty("id")!.GetValue(created.Data)!;
            var pf = await svc.PreflightAsync(rid, "tester", CancellationToken.None); Assert.Null(pf.Error);
            var ap = await svc.ApproveAsync(rid, "tester", plan.Destination.Database, false, CancellationToken.None); Assert.True(ap.Error is null, ap.Error);
            var st = await svc.StartAsync(rid, "tester", CancellationToken.None); Assert.Null(st.Error);
            return rid;
        });
        return id;
    }
}

[Collection("LocalDb")]
public sealed class MigrationRecoveryServiceLocalDbTests : IClassFixture<RecoveryFixture>, IClassFixture<MigRecoveryKit>
{
    private readonly RecoveryFixture _f; private readonly MigRecoveryKit _k;
    public MigrationRecoveryServiceLocalDbTests(RecoveryFixture f, MigRecoveryKit k) { _f = f; _k = k; }
    private const string RejectHighQty = "ALTER TABLE dbo.C ADD CONSTRAINT CK_C_Qty CHECK (Qty < 950);";

    [LocalDbFact]
    public async Task Invalid_data_pauses_the_run_and_Retry_Failed_Step_finishes_it_after_the_fix_with_a_full_attempt_history()
    {
        var dst = await _f.NewDestinationAsync(RejectHighQty);
        var id = await _k.StartedRunAsync(RecoveryFixture.Plan(_f.Src, dst, _k.Ref, _k.Ref));
        await _k.RunJob(id);

        Assert.Equal("failed", (await _k.Run(id)).State);
        var a = await _k.Assess(id);
        Assert.Equal("Migration paused at dbo.C, batch 10. Completed data is saved. Resolve the issue and select Retry Failed Step to continue.", a.Message);
        Assert.Equal((ErrorKinds.Data, 10), (a.ErrorKind, a.Batch));
        Assert.Contains("retry-failed", a.Actions); Assert.Contains("view-error", a.Actions);
        Assert.Equal(900, await AcceptanceFixture.Scalar(_f.Cs(dst), "SELECT COUNT_BIG(*) FROM dbo.C"));

        // retrying before the fix fails again, at the same point, and is recorded
        Assert.Null((await _k.Retry(id, "retry-failed")).Error);
        await _k.RunJob(id);
        Assert.Equal("failed", (await _k.Run(id)).State);

        // the fix, then the retry that finishes it
        await AcceptanceFixture.Exec(_f.Cs(dst), "ALTER TABLE dbo.C DROP CONSTRAINT CK_C_Qty;");
        Assert.Null((await _k.Retry(id, "retry-failed")).Error);
        await _k.RunJob(id);
        var run = await _k.Run(id);
        Assert.Equal("completed", run.State);
        Assert.Null(run.HeartbeatUtc);
        await _f.AssertCompleteAsync(dst);

        var attempts = await _k.Attempts(id);
        Assert.Equal(new[] { "start", "retry-failed", "retry-failed" }, attempts.Select(x => x.Kind));
        Assert.Equal(new[] { "failed", "failed", "completed" }, attempts.Select(x => x.Outcome));
        Assert.All(attempts.Take(2), x => Assert.Equal(("dbo.C", 10, ErrorKinds.Data), (x.FailedTable, x.FailedBatch, x.ErrorKind)));
        Assert.Contains("dbo.C after batch 9", attempts[1].Checkpoint);
        Assert.Equal(3, attempts.Select(x => x.LeaseId).Distinct().Count());
        Assert.NotNull((await _k.Retry(id, "retry-failed")).Error);          // nothing left to retry
    }

    [LocalDbFact]
    public async Task A_vanished_worker_is_taken_over_automatically_and_its_lease_can_no_longer_write()
    {
        var dst = await _f.NewDestinationAsync(RejectHighQty);
        var id = await _k.StartedRunAsync(RecoveryFixture.Plan(_f.Src, dst, _k.Ref, _k.Ref));
        await _k.RunJob(id);
        await AcceptanceFixture.Exec(_f.Cs(dst), "ALTER TABLE dbo.C DROP CONSTRAINT CK_C_Qty;");

        // imitate a worker that is mid-run: state running under an old lease
        var old = Guid.NewGuid();
        async Task SetRunning(DateTime? beat) => await _k.With(async sp => await sp.GetRequiredService<AppDbContext>().MigrationRuns.Where(r => r.Id == id)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, "running").SetProperty(r => r.LeaseId, old).SetProperty(r => r.HeartbeatUtc, beat)));
        await SetRunning(DateTime.UtcNow);
        // alive: a second job (Hangfire re-queue) must not touch it, and no recovery action except Stop is offered
        await _k.RunJob(id);
        Assert.Equal(old, (await _k.Run(id)).LeaseId);
        Assert.Equal(new[] { "stop" }, (await _k.Assess(id)).Actions);
        Assert.Contains("still going", (await _k.Retry(id, "resume")).Error);

        // the worker died: its heartbeat went stale
        await SetRunning(DateTime.UtcNow.AddMinutes(-10));
        var a = await _k.Assess(id);
        Assert.Equal("interrupted", a.Status); Assert.Contains("Resume Remaining Migration", a.Message);
        await _k.RunJob(id);                                                    // the re-queued job takes over
        var run = await _k.Run(id);
        Assert.Equal("completed", run.State); Assert.NotEqual(old, run.LeaseId);
        Assert.Equal("takeover", (await _k.Attempts(id)).Last().Kind);
        await _f.AssertCompleteAsync(dst);

        // the old worker is fenced off: no checkpoint, no commit
        var oldStore = new EfRunStore(_k.Sp.GetRequiredService<IServiceScopeFactory>(), old);
        await Assert.ThrowsAsync<FencedOffException>(() => oldStore.FenceAsync(id, default));
        await Assert.ThrowsAsync<FencedOffException>(() => oldStore.SaveTableAsync(new RunTableState { RunId = id, Table = "dbo.C", State = "pending" }, default));
        Assert.Equal("done", await _k.With(sp => sp.GetRequiredService<AppDbContext>().MigrationRunTables.Where(t => t.RunId == id && t.TableName == "dbo.C").Select(t => t.State).FirstAsync()));
    }

    [LocalDbFact]
    public async Task A_structure_change_is_found_before_resuming_and_Restart_table_finishes_without_duplicates()
    {
        var dst = await _f.NewDestinationAsync(RejectHighQty);
        var plan = RecoveryFixture.Plan(_f.Src, dst, _k.Ref, _k.Ref);
        var id = await _k.StartedRunAsync(plan);
        await _k.RunJob(id);
        await AcceptanceFixture.Exec(_f.Cs(dst), "ALTER TABLE dbo.C DROP CONSTRAINT CK_C_Qty;");
        // the fix also changed the table's shape on both sides
        await AcceptanceFixture.Exec(_f.Cs(_f.Src), "IF COL_LENGTH('dbo.C', 'Note') IS NULL ALTER TABLE dbo.C ADD Note nvarchar(20) NULL;");
        await AcceptanceFixture.Exec(_f.Cs(dst), "ALTER TABLE dbo.C ADD Note nvarchar(20) NULL;");
        try
        {
            var (ok, issues) = await _k.With(sp => sp.GetRequiredService<MigrationRecoveryService>().RevalidateAsync(id, CancellationToken.None));
            Assert.False(ok);
            Assert.Contains(issues, i => i.Table == "dbo.C" && i.Kind == ErrorKinds.PlanChanged);
            var refused = await _k.Retry(id, "retry-failed");
            Assert.Contains("Restart table", refused.Error);

            var restarted = await _k.With(sp => sp.GetRequiredService<MigrationRecoveryService>().RestartTableAsync(id, "dbo.C", "tester", CancellationToken.None));
            Assert.Null(restarted.Error);
            Assert.Equal(new[] { "resume" }, (await _k.Assess(id)).Actions);
            Assert.Null((await _k.Retry(id, "resume")).Error);
            await _k.RunJob(id);
            Assert.Equal("completed", (await _k.Run(id)).State);
            var c = await _k.With(sp => sp.GetRequiredService<AppDbContext>().MigrationRunTables.AsNoTracking().FirstAsync(t => t.RunId == id && t.TableName == "dbo.C"));
            Assert.Equal((900L, 100L), (c.RowsSkipped, c.RowsInserted));             // the 900 rows copied before were matched, not inserted again
            await _f.AssertCompleteAsync(dst);
        }
        finally { await AcceptanceFixture.Exec(_f.Cs(_f.Src), "IF COL_LENGTH('dbo.C', 'Note') IS NOT NULL ALTER TABLE dbo.C DROP COLUMN Note;"); }
    }
}
