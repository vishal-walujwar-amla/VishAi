using System.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Profiler;
using ReportScheduler.Services.Toolkit;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>
/// A scratch application database plus two scratch target databases on LocalDB: "Src" (labelled Production) and "Tst" (a copy, labelled Test).
/// The real services run against them: Extended Events capture, diagnostics, candidates, tests, review, apply, verification and rollback.
/// </summary>
public sealed class ProfilerKit : IAsyncLifetime
{
    private readonly string _sfx = Guid.NewGuid().ToString("N")[..8];
    public string AppDb => "VishAiProfApp_" + _sfx;
    public string SrcDb => "VishAiProfSrc_" + _sfx;
    public string TstDb => "VishAiProfTst_" + _sfx;
    public string Cs(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;
    public ServiceProvider Sp = null!;
    public ConnectionProtector Protector { get; } = new(new EphemeralDataProtectionProvider());
    public int SrcTarget, TstTarget;

    public const string Schema = """
        CREATE TABLE dbo.Customers (CustomerId int NOT NULL PRIMARY KEY, Code varchar(20) NOT NULL, Name nvarchar(100) NOT NULL);
        CREATE TABLE dbo.Orders (OrderId int NOT NULL PRIMARY KEY, CustomerId int NOT NULL, OrderDate datetime2 NOT NULL, Total decimal(10,2) NOT NULL);
        CREATE INDEX IX_Orders_Date ON dbo.Orders (OrderDate);
        INSERT dbo.Customers VALUES (1, 'C1', N'Ana'), (2, 'C2', N'Bo');
        INSERT dbo.Orders SELECT n, 1 + n % 2, DATEADD(day, n, '2024-12-01'), n FROM (SELECT TOP (600) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects) x;
        """;

    public static readonly string[] Procs =
    {
        "CREATE PROCEDURE dbo.usp_inner @x int AS SELECT @x AS v;",
        "CREATE PROCEDURE dbo.usp_outer @x int AS BEGIN EXEC dbo.usp_inner @x; SELECT 1 AS done; END",
        "CREATE PROCEDURE dbo.usp_unrelated AS SELECT 1 AS u;",
        "CREATE PROCEDURE dbo.usp_fail AS BEGIN SET NOCOUNT ON; RAISERROR('planned failure', 16, 1); END",
        "CREATE PROCEDURE dbo.usp_slow AS BEGIN SET NOCOUNT ON; WAITFOR DELAY '00:00:05'; SELECT 1; END",
        """
        CREATE PROCEDURE dbo.usp_orders_by_year @Year int
        AS
        BEGIN
            SELECT o.OrderId, o.Total FROM dbo.Orders o WHERE YEAR(o.OrderDate) = @Year ORDER BY o.OrderId;
        END
        """,
        """
        CREATE PROCEDURE dbo.usp_count_by_year @Year int
        AS
        BEGIN
            SELECT COUNT(*) AS n FROM dbo.Orders o WHERE YEAR(o.OrderDate) = @Year;
        END
        """,
        """
        CREATE PROCEDURE dbo.usp_customer_by_code @Code nvarchar(20)
        AS
        BEGIN
            SET NOCOUNT ON;
            SELECT c.CustomerId, c.Name FROM dbo.Customers c WHERE c.Code = @Code;
        END
        """,
    };

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        foreach (var db in new[] { AppDb, SrcDb, TstDb }) await ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{db}]");
        foreach (var db in new[] { SrcDb, TstDb }) { await ExecAsync(Cs(db), Schema); foreach (var p in Procs) await ExecAsync(Cs(db), p); }
        await DbBootstrapper.EnsureSchemaAsync(Cs(AppDb), NullLogger.Instance);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = Cs(AppDb) }).Build();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<IConfiguration>(cfg);
        s.AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs(AppDb)));
        s.Configure<MonitorOptions>(_ => { });
        s.Configure<ProfilerOptions>(o => { o.TestRuns = 3; o.PollMinSeconds = 1; o.MaxDurationRegressionPct = 400; o.MaxCpuRegressionPct = 400; o.MaxReadsRegressionPct = 400; });
        s.AddSingleton(Protector);
        s.AddSingleton<MonitorTargets>();
        s.AddScoped<ServerVault>(); s.AddScoped<MigrationConnectionStore>(); s.AddScoped<EndpointResolver>();
        s.AddScoped<ProfilerConnections>(); s.AddScoped<CaptureService>(); s.AddScoped<DiagnosticsService>(); s.AddScoped<FixService>(); s.AddScoped<FixTestRunner>();
        Sp = s.BuildServiceProvider();
        using var scope = Sp.CreateScope(); var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var srv = new TargetDatabase { Name = "LocalDB", ConnectionStringProtected = Protector.Protect(LocalDbAudit.Master), IsActive = true };
        app.TargetDatabases.Add(srv); await app.SaveChangesAsync();
        var a = new ProfilerTarget { ConnRef = "m:" + srv.Id, DatabaseName = SrcDb, Environment = "Production", CreatedUtc = DateTime.UtcNow };
        var b = new ProfilerTarget { ConnRef = "m:" + srv.Id, DatabaseName = TstDb, Environment = "Test", CreatedUtc = DateTime.UtcNow };
        app.ProfilerTargets.AddRange(a, b); await app.SaveChangesAsync();
        SrcTarget = a.Id; TstTarget = b.Id;
    }

    public async Task DisposeAsync()
    {
        Sp?.Dispose();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        try
        {
            // never leave a capture session behind on the instance
            await ExecAsync(LocalDbAudit.Master, "DECLARE @s nvarchar(max) = N''; SELECT @s += N'DROP EVENT SESSION ' + QUOTENAME(name) + N' ON SERVER; ' FROM sys.server_event_sessions WHERE name LIKE N'VishAi[_]Prof[_]%' AND name IN (SELECT name FROM sys.server_event_sessions); EXEC (@s);");
        }
        catch { }
        foreach (var db in new[] { AppDb, SrcDb, TstDb })
            try { await ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];"); } catch { }
    }

    public static async Task ExecAsync(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 }; await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<object?> ScalarAsync(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c); return await cmd.ExecuteScalarAsync();
    }

    public async Task<string> LiveHashAsync(string db, string proc) => SpModule.Hash((string?)await ScalarAsync(Cs(db), $"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{proc}'))"));
}

[Collection("LocalDb")]
public sealed class ProfilerLocalDbTests : IClassFixture<ProfilerKit>
{
    private readonly ProfilerKit _k;
    public ProfilerLocalDbTests(ProfilerKit k) => _k = k;

    private string App(string name) => _k.Cs(_k.SrcDb) + ";Application Name=" + name + ";Pooling=false";

    private static async Task RpcAsync(string cs, string proc, int? x = null, int timeout = 30)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(proc, c) { CommandType = CommandType.StoredProcedure, CommandTimeout = timeout };
        if (x is not null) cmd.Parameters.AddWithValue("@x", x.Value);
        await using var r = await cmd.ExecuteReaderAsync(); while (await r.NextResultAsync() || await r.ReadAsync()) { }
    }

    private static async Task BatchAsync(string cs, string sql, params (string, object)[] p)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c); foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v);
        await using var r = await cmd.ExecuteReaderAsync(); do { while (await r.ReadAsync()) { } } while (await r.NextResultAsync());
    }

    [Fact]
    public async Task Capture_records_only_the_selected_workload_and_keeps_failures_cancellations_and_nesting_correct()
    {
        if (!LocalDbAudit.Available) return;
        using var scope = _k.Sp.CreateScope(); var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>(); var cap = sp.GetRequiredService<CaptureService>();
        var otherSessions = Convert.ToInt32(await ProfilerKit.ScalarAsync(LocalDbAudit.Master, "SELECT COUNT(*) FROM sys.server_event_sessions WHERE name NOT LIKE N'VishAi[_]Prof[_]%'"));
        var map = new ProfilerEntityMap { TargetId = _k.SrcTarget, Entity = "Order", Operation = "ByCustomer", Kind = "text", Pattern = "FROM dbo.Orders o WHERE o.CustomerId = @c", Enabled = true, CreatedUtc = DateTime.UtcNow };
        db.ProfilerEntityMaps.Add(map); await db.SaveChangesAsync();

        var (s, error, _) = await cap.StartAsync(_k.SrcTarget, "t1", new CaptureScope { Minutes = 5, EntityMapIds = new() { map.Id }, EntityTags = true },
            new[] { "dbo.usp_outer", "dbo.usp_inner", "dbo.usp_orders_by_year", "dbo.usp_fail", "dbo.usp_slow" }, "tester", default);
        Assert.Null(error); Assert.NotNull(s);
        Assert.Equal(1, Convert.ToInt32(await ProfilerKit.ScalarAsync(LocalDbAudit.Master, $"SELECT COUNT(*) FROM sys.dm_xe_sessions WHERE name = N'{s!.XeName}'")));

        var shop = App("ShopApp");
        await RpcAsync(shop, "dbo.usp_outer", 5);                                  // RPC, nests usp_inner
        await RpcAsync(shop, "dbo.usp_outer", 5);                                  // identical second call: must stay separate
        await BatchAsync(shop, "EXEC dbo.usp_orders_by_year @Year = 2025;");        // EXEC inside a batch
        await RpcAsync(shop, "dbo.usp_unrelated");                                 // not selected
        await RpcAsync(App("VishAi Monitor"), "dbo.usp_outer", 1);                 // this application's own call
        await BatchAsync(shop, "SELECT o.OrderId FROM dbo.Orders o WHERE o.CustomerId = @c", ("@c", 1));                           // mapped entity SQL (sp_executesql)
        await BatchAsync(shop, "/*vishai:entity=Customer;op=Load;corr=req-42*/ SELECT Name FROM dbo.Customers WHERE CustomerId = @id", ("@id", 2));   // instrumented
        await BatchAsync(shop, "SELECT COUNT(*) FROM dbo.Orders WHERE Total > @t", ("@t", 3));                                       // unmapped SQL
        await Assert.ThrowsAsync<SqlException>(() => RpcAsync(shop, "dbo.usp_fail"));
        await Assert.ThrowsAsync<SqlException>(() => RpcAsync(shop, "dbo.usp_slow", timeout: 1));                                    // client timeout → attention
        await using (var c = new SqlConnection(shop))                                                                                 // instrumented stored-procedure call (CONTEXT_INFO)
        {
            await c.OpenAsync();
            using (EntityTag.Begin("Order", "Recalc", "req-7"))
            {
                await using var cmd = new SqlCommand("dbo.usp_inner", c) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@x", 9); EntityTag.Apply(cmd); await cmd.ExecuteNonQueryAsync();
            }
        }
        await Task.Delay(4500);

        await cap.PollAsync(s, default);
        await cap.StopAsync(s, "test done", "tester", default);
        Assert.Equal("Stopped", s.State);
        Assert.Equal(0, Convert.ToInt32(await ProfilerKit.ScalarAsync(LocalDbAudit.Master, $"SELECT COUNT(*) FROM sys.server_event_sessions WHERE name = N'{s.XeName}'")));
        Assert.Equal(otherSessions, Convert.ToInt32(await ProfilerKit.ScalarAsync(LocalDbAudit.Master, "SELECT COUNT(*) FROM sys.server_event_sessions WHERE name NOT LIKE N'VishAi[_]Prof[_]%'")));

        var calls = await db.ProfilerCalls.AsNoTracking().Where(c => c.SessionId == s.Id).ToListAsync();
        var outer = calls.Where(c => c.ProcName == "usp_outer").ToList();
        Assert.Equal(2, outer.Count);                                                               // the VishAi call is excluded, the two real ones kept
        Assert.All(outer, c => { Assert.Equal(1, c.NestedCalls); Assert.Equal(CallStatus.Completed, c.Status); Assert.Equal("ShopApp", c.App); Assert.NotNull(c.CpuUs); Assert.StartsWith("rpc_completed", c.MetricBasis); });
        var inner = Assert.Single(calls, c => c.ProcName == "usp_inner");                          // nested calls are not second invocations; only the direct one is
        Assert.Equal(("Order", "Recalc", "req-7", "instrumented"), (inner.Entity, inner.Operation, inner.Correlation, inner.EntityBasis));
        Assert.DoesNotContain(calls, c => c.ProcName == "usp_unrelated");
        var year = Assert.Single(calls, c => c.ProcName == "usp_orders_by_year");
        Assert.Equal(CallStatus.Completed, year.Status); Assert.Contains("module_end", year.MetricBasis);
        var fail = Assert.Single(calls, c => c.ProcName == "usp_fail");
        Assert.True(fail.Status == CallStatus.Failed, fail.Status + " | " + fail.ErrorSummary + " | " + fail.MetricBasis + " | " + fail.DetailJson); Assert.Contains("planned failure", fail.ErrorSummary);
        var slow = Assert.Single(calls, c => c.ProcName == "usp_slow");
        Assert.Equal(CallStatus.Cancelled, slow.Status);
        var entity = calls.Where(c => c.Source == "entity-sql").ToList();
        Assert.Equal(2, entity.Count);
        Assert.Contains(entity, c => c.Entity == "Order" && c.Operation == "ByCustomer" && c.EntityBasis!.Contains("configured"));
        Assert.Contains(entity, c => c.Entity == "Customer" && c.Correlation == "req-42" && c.EntityBasis == "instrumented");
        Assert.DoesNotContain(await db.ProfilerEvents.AsNoTracking().Where(e => e.SessionId == s.Id).Select(e => e.Statement).ToListAsync(), t => t != null && t.Contains("Total >"));   // unmapped SQL is filtered on the server
        Assert.Equal(0, s.Lost);
        Assert.DoesNotContain(calls, c => c.ParamsRedacted is not null && c.ParamsRedacted.Contains("@x=5"));   // values redacted in the stored view
        Assert.All(await db.ProfilerEvents.AsNoTracking().Where(e => e.SessionId == s.Id).ToListAsync(), e => Assert.False(e.App?.StartsWith("VishAi") == true));
    }

    [Fact]
    public async Task A_supported_fix_is_generated_tested_reviewed_applied_verified_and_rolled_back()
    {
        if (!LocalDbAudit.Available) return;
        using var scope = _k.Sp.CreateScope(); var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>(); var diag = sp.GetRequiredService<DiagnosticsService>(); var fixes = sp.GetRequiredService<FixService>(); var runner = sp.GetRequiredService<FixTestRunner>();
        var original = await _k.LiveHashAsync(_k.SrcDb, "dbo.usp_orders_by_year");

        var (a, err) = await diag.AnalyzeAsync(_k.SrcTarget, "dbo.usp_orders_by_year", null, "dev", default);
        Assert.Null(err);
        var findings = await db.ProfilerFindings.Where(f => f.AnalysisId == a!.Id).ToListAsync();
        Assert.Contains(findings, f => f.RuleId == "SPD001" && f.FixSupport == "auto");
        Assert.Contains(findings, f => f.RuleId == "SPD002" && f.FixSupport == "auto");

        var (fix, e2, _) = await fixes.CreateAsync(a!.Id, findings.Where(f => f.FixSupport == "auto").Select(f => f.Id).ToArray(), "dev", default);
        Assert.Null(e2); Assert.Equal(FixState.CandidateReady, fix!.State);
        var cand = await db.ProfilerCandidates.AsNoTracking().SingleAsync(c => c.FixId == fix.Id);
        Assert.Contains("DATEFROMPARTS(@Year, 1, 1)", cand.ProposedDefinition); Assert.Contains("SET NOCOUNT ON;", cand.ProposedDefinition);
        Assert.Equal(original, cand.OriginalHash);
        Assert.Contains("ALTER PROCEDURE", cand.RollbackScript);

        // never on production, never without test cases
        Assert.NotNull((await fixes.StartTestAsync(fix.Id, _k.TstTarget, "dev", default)).Error);
        db.ProfilerTestCases.AddRange(
            new ProfilerTestCase { FixId = fix.Id, Name = "2025", ParamsJson = "{\"@Year\": 2025}", OrderSensitive = true, RollbackAfterRun = true, CreatedUtc = DateTime.UtcNow },
            new ProfilerTestCase { FixId = fix.Id, Name = "no rows", ParamsJson = "{\"@Year\": 1999}", CheckQuery = "SELECT COUNT(*) FROM dbo.Orders", RollbackAfterRun = true, CreatedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Assert.Contains("Production", (await fixes.StartTestAsync(fix.Id, _k.SrcTarget, "dev", default)).Error);

        var (runId, e3) = await fixes.StartTestAsync(fix.Id, _k.TstTarget, "dev", default);
        Assert.Null(e3);
        await runner.RunAsync(runId, default);
        var run = await db.ProfilerTestRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        Assert.True(run.Passed, run.Result);
        Assert.Contains("\"rollbackTested\":true", run.Result);
        Assert.Equal(original, await _k.LiveHashAsync(_k.TstDb, "dbo.usp_orders_by_year"));      // test copy restored
        Assert.Equal(original, await _k.LiveHashAsync(_k.SrcDb, "dbo.usp_orders_by_year"));      // production untouched by testing
        await db.Entry(fix).ReloadAsync(); Assert.Equal(FixState.AwaitingReview, fix.State);

        // review: production needs a reviewer other than the author; approval changes nothing
        Assert.Contains("someone other", await fixes.ReviewAsync(fix.Id, FixWorkflow.Approve, null, "dev", default));
        Assert.Null(await fixes.ReviewAsync(fix.Id, FixWorkflow.Approve, "looks right", "rev", default));
        Assert.Equal(original, await _k.LiveHashAsync(_k.SrcDb, "dbo.usp_orders_by_year"));

        // apply needs the exact database and environment
        Assert.False((await fixes.ApplyAsync(fix.Id, "wrong", "ops", default)).Ok);
        Assert.False((await fixes.ApplyAsync(fix.Id, null, "ops", default)).Ok);              // Production: the database name must be typed
        var (ok, msg) = await fixes.ApplyAsync(fix.Id, _k.SrcDb, "ops", default);
        Assert.True(ok, msg);
        await db.Entry(fix).ReloadAsync(); Assert.Equal(FixState.Verifying, fix.State);
        Assert.Equal(cand.ProposedHash, await _k.LiveHashAsync(_k.SrcDb, "dbo.usp_orders_by_year"));
        var dep = Assert.Single(await db.ProfilerDeployments.AsNoTracking().Where(d => d.FixId == fix.Id && d.Kind == "apply" && d.DefinitionBefore != null).ToListAsync());
        Assert.StartsWith("dbo.usp_orders_by_year__bak_", dep.BackupName);                      // backup copy of the old version in the same database
        var bakDef = await ProfilerKit.ScalarAsync(_k.Cs(_k.SrcDb), $"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{dep.BackupName}'))") as string;
        Assert.NotNull(bakDef); Assert.Contains("YEAR(o.OrderDate) = @Year", bakDef);

        Assert.Null(await fixes.AcceptAsync(fix.Id, null, "rev", default));
        await db.Entry(fix).ReloadAsync(); Assert.Equal(FixState.Done, fix.State);

        var (rok, rmsg) = await fixes.RollbackAsync(fix.Id, _k.SrcDb, "ops", default);
        Assert.True(rok, rmsg);
        await db.Entry(fix).ReloadAsync(); Assert.Equal(FixState.RolledBack, fix.State);
        Assert.Equal(original, await _k.LiveHashAsync(_k.SrcDb, "dbo.usp_orders_by_year"));

        var history = await db.ProfilerFixEvents.AsNoTracking().Where(x => x.FixId == fix.Id).Select(x => x.Action).ToListAsync();
        Assert.Equal(new[] { "detected", "investigate", "candidate", "test-start", "test-pass", "approve", "applied", "verify-checks-passed", "accept", "rolled-back" }, history);
    }

    [Fact]
    public async Task Stale_candidates_are_blocked_and_failed_verification_never_becomes_done()
    {
        if (!LocalDbAudit.Available) return;
        using var scope = _k.Sp.CreateScope(); var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>(); var diag = sp.GetRequiredService<DiagnosticsService>(); var fixes = sp.GetRequiredService<FixService>(); var runner = sp.GetRequiredService<FixTestRunner>();

        async Task<ProfilerFix> ApprovedFixAsync()
        {
            var (a, _) = await diag.AnalyzeAsync(_k.SrcTarget, "dbo.usp_count_by_year", null, "dev", default);
            var ids = await db.ProfilerFindings.Where(f => f.AnalysisId == a!.Id && f.FixSupport == "auto").Select(f => f.Id).ToArrayAsync();
            var (fix, _, _) = await fixes.CreateAsync(a!.Id, ids, "dev", default);
            db.ProfilerTestCases.Add(new ProfilerTestCase { FixId = fix!.Id, Name = "2025", ParamsJson = "{\"Year\": 2025}", RollbackAfterRun = true, CreatedUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
            var (runId, _) = await fixes.StartTestAsync(fix.Id, _k.TstTarget, "dev", default);
            await runner.RunAsync(runId, default);
            Assert.Null(await fixes.ReviewAsync(fix.Id, FixWorkflow.Approve, null, "rev", default));
            await db.Entry(fix).ReloadAsync();
            return fix;
        }

        // someone changes the procedure after testing: apply is blocked and the fix goes back to Investigating
        var f1 = await ApprovedFixAsync();
        var before = await ProfilerKit.ScalarAsync(_k.Cs(_k.SrcDb), "SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_count_by_year'))") as string;
        await ProfilerKit.ExecAsync(_k.Cs(_k.SrcDb), SpModule.AsAlter(before!)!.Replace("COUNT(*) AS n", "COUNT(*) AS n, 1 AS changed"));
        var (ok, msg) = await fixes.ApplyAsync(f1.Id, _k.SrcDb, "ops", default);
        Assert.False(ok); Assert.Contains("changed after testing", msg);
        await db.Entry(f1).ReloadAsync(); Assert.Equal(FixState.Investigating, f1.State);
        Assert.Contains("changed", await ProfilerKit.ScalarAsync(_k.Cs(_k.SrcDb), "SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_count_by_year'))") as string);   // untouched
        await ProfilerKit.ExecAsync(_k.Cs(_k.SrcDb), SpModule.AsAlter(before!)!);                                                                               // put it back

        // applied, then changed by someone else: verification fails, Done is refused, rollback refuses to overwrite the other change
        var f2 = await ApprovedFixAsync();
        Assert.True((await fixes.ApplyAsync(f2.Id, _k.SrcDb, "ops", default)).Ok);
        var applied = await ProfilerKit.ScalarAsync(_k.Cs(_k.SrcDb), "SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_count_by_year'))") as string;
        await ProfilerKit.ExecAsync(_k.Cs(_k.SrcDb), SpModule.AsAlter(applied!)!.Replace("AS n", "AS n2"));
        var (vok, _) = await fixes.ReverifyAsync(f2.Id, "rev", default);
        Assert.False(vok);
        await db.Entry(f2).ReloadAsync(); Assert.Equal(FixState.VerificationFailed, f2.State);
        Assert.NotNull(await fixes.AcceptAsync(f2.Id, null, "rev", default));
        var (rok, rmsg) = await fixes.RollbackAsync(f2.Id, _k.SrcDb, "ops", default);
        Assert.False(rok); Assert.Contains("changed after the fix was applied", rmsg);
        await ProfilerKit.ExecAsync(_k.Cs(_k.SrcDb), SpModule.AsAlter(applied!)!);
        Assert.True((await fixes.RollbackAsync(f2.Id, _k.SrcDb, "ops", default)).Ok);
        Assert.Equal(SpModule.Hash(before), await _k.LiveHashAsync(_k.SrcDb, "dbo.usp_count_by_year"));
    }

    [Fact]
    public async Task Unsupported_issues_need_a_manual_candidate_and_a_faster_but_different_one_fails_its_test()
    {
        if (!LocalDbAudit.Available) return;
        using var scope = _k.Sp.CreateScope(); var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>(); var diag = sp.GetRequiredService<DiagnosticsService>(); var fixes = sp.GetRequiredService<FixService>(); var runner = sp.GetRequiredService<FixTestRunner>();

        var (a, _) = await diag.AnalyzeAsync(_k.SrcTarget, "dbo.usp_customer_by_code", null, "dev", default);
        var conv = await db.ProfilerFindings.SingleAsync(f => f.AnalysisId == a!.Id && f.RuleId == "SPD004");   // nvarchar parameter vs varchar column
        Assert.Equal("Confirmed", conv.Confidence); Assert.Equal("manual", conv.FixSupport);
        var (fix, _, _) = await fixes.CreateAsync(a!.Id, new[] { conv.Id }, "dev", default);
        Assert.Equal(FixState.ManualFixRequired, fix!.State);
        Assert.Empty(await db.ProfilerCandidates.Where(c => c.FixId == fix.Id).ToListAsync());

        var def = await ProfilerKit.ScalarAsync(_k.Cs(_k.SrcDb), "SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.usp_customer_by_code'))") as string;
        // contract changes are refused
        var (c1, e1) = await fixes.SaveManualAsync(fix.Id, def!.Replace("@Code nvarchar(20)", "@Code varchar(20)"), "change the type", "dev", default);
        Assert.Null(c1); Assert.Contains("parameter contract", e1);
        // a candidate that is "faster" because it returns less must fail the comparison
        var (c2, e2) = await fixes.SaveManualAsync(fix.Id, def.Replace("WHERE c.Code = @Code", "WHERE c.Code = CAST(@Code AS varchar(20)) AND 1 = 0"), "convert the parameter", "dev", default);
        Assert.Null(e2); Assert.NotNull(c2);
        db.ProfilerTestCases.Add(new ProfilerTestCase { FixId = fix.Id, Name = "C1", ParamsJson = "{\"@Code\": \"C1\"}", RollbackAfterRun = true, CreatedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var (runId, _) = await fixes.StartTestAsync(fix.Id, _k.TstTarget, "dev", default);
        await runner.RunAsync(runId, default);
        var run = await db.ProfilerTestRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        Assert.False(run.Passed); Assert.Contains("results differ", run.Result);
        await db.Entry(fix).ReloadAsync(); Assert.Equal(FixState.TestFailed, fix.State);
        Assert.NotNull(await fixes.ReviewAsync(fix.Id, FixWorkflow.Approve, null, "rev", default));
        Assert.Equal(SpModule.Hash(def), await _k.LiveHashAsync(_k.TstDb, "dbo.usp_customer_by_code"));   // test copy restored after a failed test too

        // the correct manual candidate passes
        var (c3, e3) = await fixes.SaveManualAsync(fix.Id, def.Replace("WHERE c.Code = @Code", "WHERE c.Code = CAST(@Code AS varchar(20))"), "convert the parameter, not the column", "dev", default);
        Assert.Null(e3);
        var (run2, _) = await fixes.StartTestAsync(fix.Id, _k.TstTarget, "dev", default);
        await runner.RunAsync(run2, default);
        Assert.True((await db.ProfilerTestRuns.AsNoTracking().SingleAsync(r => r.Id == run2)).Passed);
        await db.Entry(fix).ReloadAsync(); Assert.Equal(FixState.AwaitingReview, fix.State);
    }

    [Fact]
    public async Task A_capture_whose_session_disappeared_is_recovered_and_marked_with_the_reason()
    {
        if (!LocalDbAudit.Available) return;
        long id;
        using (var scope = _k.Sp.CreateScope())
        {
            var (s, error, _) = await scope.ServiceProvider.GetRequiredService<CaptureService>().StartAsync(_k.SrcTarget, "gone", new CaptureScope { Minutes = 5 }, new[] { "dbo.usp_unrelated" }, "tester", default);
            Assert.Null(error); id = s!.Id;
            await ProfilerKit.ExecAsync(LocalDbAudit.Master, $"DROP EVENT SESSION [{s.XeName}] ON SERVER;");     // server restart / someone removed it
        }
        var collector = new ProfilerCollector(_k.Sp.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(new ProfilerOptions()), NullLogger<ProfilerCollector>.Instance);
        await collector.TickAsync(default);
        using (var scope = _k.Sp.CreateScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ProfilerSessions.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal("Interrupted", row.State); Assert.Contains("disappeared", row.Error);
        }
        await collector.TickAsync(default);
        using (var scope = _k.Sp.CreateScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ProfilerSessions.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal("Stopped", row.State); Assert.NotNull(row.Error); Assert.NotNull(row.StoppedUtc);   // finished, and the reason stays visible
        }
    }

    [Fact]
    public async Task Without_a_scope_every_procedure_of_the_database_is_traced_with_its_path_and_a_call_becomes_an_automatically_tested_fix()
    {
        if (!LocalDbAudit.Available) return;
        using var scope = _k.Sp.CreateScope(); var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>(); var cap = sp.GetRequiredService<CaptureService>(); var diag = sp.GetRequiredService<DiagnosticsService>(); var fixes = sp.GetRequiredService<FixService>();
        var (s, error, notes) = await cap.StartAsync(_k.TstTarget, "all", new CaptureScope { Minutes = 5, IncludeSql = true }, Array.Empty<string>(), "tester", default);
        Assert.Null(error); Assert.Contains(notes, n => n.Contains("every stored procedure"));
        Assert.True(CaptureService.ScopeOf(s!).AllProcedures);
        var shop = _k.Cs(_k.TstDb) + ";Application Name=ShopApp;Pooling=false";
        await RpcAsync(shop, "dbo.usp_outer", 3);
        await using (var c = new SqlConnection(shop)) { await c.OpenAsync(); await using var cmd = new SqlCommand("dbo.usp_count_by_year", c) { CommandType = CommandType.StoredProcedure }; cmd.Parameters.AddWithValue("@Year", 2025); await cmd.ExecuteScalarAsync(); }
        await BatchAsync(shop, "SELECT COUNT(*) FROM dbo.Orders WHERE Total > 5");
        await Task.Delay(4500);
        await cap.PollAsync(s!, default);
        var idWhileRunning = (await db.ProfilerCalls.AsNoTracking().SingleAsync(c => c.SessionId == s!.Id && c.ProcName == "usp_outer")).Id;
        await cap.StopAsync(s!, "done", "tester", default);
        Assert.Equal(idWhileRunning, (await db.ProfilerCalls.AsNoTracking().SingleAsync(c => c.SessionId == s!.Id && c.ProcName == "usp_outer")).Id);   // links to a call stay valid
        var calls = await db.ProfilerCalls.AsNoTracking().Where(c => c.SessionId == s!.Id).ToListAsync();
        var outer = Assert.Single(calls, c => c.ProcName == "usp_outer");
        Assert.Equal("dbo.usp_outer → dbo.usp_inner", outer.Path);                                  // the execution path
        Assert.DoesNotContain(calls, c => c.ProcName == "usp_inner");
        var count = Assert.Single(calls, c => c.ProcName == "usp_count_by_year");
        Assert.Contains(calls, c => c.Source == "sql" && c.ParamsRedacted!.Contains("Total > ?"));   // ad-hoc SQL included on request
        Assert.Equal(2, CaptureService.ScopeOf(await db.ProfilerSessions.AsNoTracking().SingleAsync(x => x.Id == s!.Id)).Procedures.Count(p => p.Name is "usp_outer" or "usp_inner"));

        // Analyze this call → fix: the captured parameter values become a test case and the test starts by itself (Tst is not Production)
        var (a, _) = await diag.AnalyzeAsync(_k.TstTarget, "dbo.usp_count_by_year", s!.Id, "dev", default);
        var ids = await db.ProfilerFindings.Where(f => f.AnalysisId == a!.Id && f.FixSupport == "auto").Select(f => f.Id).ToArrayAsync();
        var (fix, err, runId) = await fixes.CreateAsync(a!.Id, ids, "dev", default, count.Id, rawAllowed: true, protector: _k.Protector);
        Assert.Null(err); Assert.NotNull(runId);
        var tc = Assert.Single(await db.ProfilerTestCases.AsNoTracking().Where(t => t.FixId == fix!.Id).ToListAsync());
        Assert.Contains("\"@Year\":2025", tc.ParamsJson);
        Assert.Equal(count.Id, (await db.ProfilerFixes.AsNoTracking().SingleAsync(f => f.Id == fix!.Id)).CallId);
        await sp.GetRequiredService<FixTestRunner>().RunAsync(runId!.Value, default);
        Assert.Equal(FixState.AwaitingReview, (await db.ProfilerFixes.AsNoTracking().SingleAsync(f => f.Id == fix!.Id)).State);
        // without the right to see raw values no test case is made from the call
        var (fix2, _, run2) = await fixes.CreateAsync(a.Id, ids, "dev", default, count.Id, rawAllowed: false, protector: _k.Protector);
        Assert.Empty(await db.ProfilerTestCases.AsNoTracking().Where(t => t.FixId == fix2!.Id).ToListAsync()); Assert.Null(run2);
        // a non-production fix is applied without typing, and a backup procedure is created
        Assert.Null(await fixes.ReviewAsync(fix!.Id, FixWorkflow.Approve, null, "dev", default));      // Test environment: the author may approve
        var (ok, msg) = await fixes.ApplyAsync(fix.Id, null, "dev", default);
        Assert.True(ok, msg);
        var bak = (await db.ProfilerDeployments.AsNoTracking().SingleAsync(d => d.FixId == fix.Id)).BackupName;
        Assert.NotNull(await ProfilerKit.ScalarAsync(_k.Cs(_k.TstDb), $"SELECT OBJECT_ID(N'{bak}')") as int?);
        Assert.True((await fixes.RollbackAsync(fix.Id, _k.TstDb, "dev", default)).Ok);
    }

    [Fact]
    public async Task A_copy_procedure_is_created_next_to_the_original_compared_shared_and_dropped()
    {
        if (!LocalDbAudit.Available) return;
        using var scope = _k.Sp.CreateScope(); var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>(); var diag = sp.GetRequiredService<DiagnosticsService>(); var fixes = sp.GetRequiredService<FixService>();
        var original = await _k.LiveHashAsync(_k.TstDb, "dbo.usp_orders_by_year");
        var (a, _) = await diag.AnalyzeAsync(_k.TstTarget, "dbo.usp_orders_by_year", null, "dev", default);
        var ids = await db.ProfilerFindings.Where(f => f.AnalysisId == a!.Id && f.FixSupport == "auto").Select(f => f.Id).ToArrayAsync();
        var (fix, _, _) = await fixes.CreateAsync(a!.Id, ids, "dev", default);
        var cand = await db.ProfilerCandidates.AsNoTracking().SingleAsync(c => c.Id == fix!.CandidateId);

        var (ok, msg, name) = await fixes.CreateCopyAsync(fix!.Id, "dev", default);
        Assert.True(ok, msg); Assert.Equal("usp_orders_by_year__fix_v" + cand.Version, name);
        var copyDef = await ProfilerKit.ScalarAsync(_k.Cs(_k.TstDb), $"SELECT OBJECT_DEFINITION(OBJECT_ID(N'dbo.{name}'))") as string;
        Assert.NotNull(copyDef); Assert.Contains("DATEFROMPARTS(@Year, 1, 1)", copyDef); Assert.Contains($"[dbo].[{name}]", copyDef);
        Assert.Equal(original, await _k.LiveHashAsync(_k.TstDb, "dbo.usp_orders_by_year"));            // the original is untouched
        // both give the same rows
        var a1 = await ProfilerKit.ScalarAsync(_k.Cs(_k.TstDb), "DECLARE @t TABLE (OrderId int, Total decimal(10,2)); INSERT @t EXEC dbo.usp_orders_by_year 2025; SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM @t");
        var a2 = await ProfilerKit.ScalarAsync(_k.Cs(_k.TstDb), $"DECLARE @t TABLE (OrderId int, Total decimal(10,2)); INSERT @t EXEC dbo.{name} 2025; SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM @t");
        Assert.Equal(a1, a2);

        var cmp = await fixes.CompareAsync(fix.Id, default);
        Assert.True(cmp.CopyExists); Assert.NotNull(cmp.OriginalDefinition);
        Assert.Contains(cmp.Diff, d => d.Op == '-' && d.Line.Contains("YEAR(o.OrderDate)"));
        Assert.Contains(cmp.Diff, d => d.Op == '+' && d.Line.Contains("DATEFROMPARTS"));
        Assert.StartsWith("--- dbo.usp_orders_by_year\n+++ dbo." + name, cmp.Unified);
        var f2 = await db.ProfilerFixes.AsNoTracking().SingleAsync(x => x.Id == fix.Id);
        var t = await db.ProfilerTargets.AsNoTracking().SingleAsync(x => x.Id == f2.TargetId);
        var html = FixService.CompareHtml(f2, cand, t, cmp, Array.Empty<ProfilerFinding>());
        Assert.Contains("<td class=del>", html); Assert.Contains("<td class=add>", html); Assert.DoesNotContain("<script", html);
        var sql = FixService.ScriptsSql(f2, cand, t);
        Assert.Contains("-- 1) COPY", sql); Assert.Contains("-- 2) FORWARD", sql); Assert.Contains("-- 3) ROLLBACK", sql); Assert.Contains($"CREATE PROCEDURE [dbo].[{name}]", sql);

        Assert.True((await fixes.CreateCopyAsync(fix.Id, "dev", default)).Ok);                           // creating it again is harmless
        var (dok, dmsg) = await fixes.DropCopyAsync(fix.Id, "dev", default);
        Assert.True(dok, dmsg);
        Assert.Null(await ProfilerKit.ScalarAsync(_k.Cs(_k.TstDb), $"SELECT OBJECT_ID(N'dbo.{name}')") as int?);
        Assert.Equal(original, await _k.LiveHashAsync(_k.TstDb, "dbo.usp_orders_by_year"));
        Assert.Contains(await db.ProfilerFixEvents.AsNoTracking().Where(e => e.FixId == fix.Id).Select(e => e.Action).ToListAsync(), x => x == "copy-created");
    }

    [Fact]
    public async Task Leftover_sessions_of_this_application_are_cleaned_up_and_nothing_else_is_touched()
    {
        if (!LocalDbAudit.Available) return;
        using var scope = _k.Sp.CreateScope(); var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>(); var cap = sp.GetRequiredService<CaptureService>();
        await ProfilerKit.ExecAsync(LocalDbAudit.Master, "CREATE EVENT SESSION [VishAi_Prof_999_orphan] ON SERVER ADD EVENT sqlserver.attention ADD TARGET package0.ring_buffer;");
        await ProfilerKit.ExecAsync(LocalDbAudit.Master, "IF NOT EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'DbaTeam_keep') CREATE EVENT SESSION [DbaTeam_keep] ON SERVER ADD EVENT sqlserver.attention ADD TARGET package0.ring_buffer;");
        try
        {
            var t = await db.ProfilerTargets.AsNoTracking().SingleAsync(x => x.Id == _k.SrcTarget);
            var dropped = await cap.CleanupAsync(t, default);
            Assert.Contains("VishAi_Prof_999_orphan", dropped);
            Assert.Equal(1, Convert.ToInt32(await ProfilerKit.ScalarAsync(LocalDbAudit.Master, "SELECT COUNT(*) FROM sys.server_event_sessions WHERE name = N'DbaTeam_keep'")));
        }
        finally { await ProfilerKit.ExecAsync(LocalDbAudit.Master, "IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'DbaTeam_keep') DROP EVENT SESSION [DbaTeam_keep] ON SERVER;"); }
    }
}
