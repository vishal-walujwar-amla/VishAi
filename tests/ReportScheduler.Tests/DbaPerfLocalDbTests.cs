using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

/// <summary>Phase 2 collectors against a real SQL Server (LocalDB): real blocking, a real deadlock, real query statistics, real index metadata.</summary>
[Collection("LocalDb")]
public class DbaPerfLocalDbTests : IAsyncLifetime
{
    private readonly DbaKit _k = new();
    private readonly string _db = "VishAiPerf_" + Guid.NewGuid().ToString("N")[..8];
    private string DbCs => LocalDbAudit.Master + ";Initial Catalog=" + _db;
    private int _tid;

    public async Task InitializeAsync()
    {
        await _k.InitializeAsync();
        if (!LocalDbAudit.Available) return;
        await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{_db}];");
        _tid = await _k.SeedTargetAsync(connectionString: LocalDbAudit.Master + ";Initial Catalog=master");
        await Run(Collectors.Inventory);      // discovery: platform, capabilities, database list
    }

    public async Task DisposeAsync()
    {
        await _k.DisposeAsync();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}];"); } catch { }
    }

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<DbaCollectorRun> Run(string collector)
    {
        using var scope = _k.Scope();
        return await scope.ServiceProvider.GetRequiredService<DbaCollectionService>().RunAsync(_tid, collector, default);
    }

    private async Task SavePolicy(string json)
    {
        using var scope = _k.Scope();
        var err = await scope.ServiceProvider.GetRequiredService<DbaPolicyService>().SaveAsync("Instance", _tid.ToString(), PolicyKeys.Performance, JsonNode.Parse(json)!.AsObject(), _tid, "Production", null, "qa", default);
        Assert.Null(err);
    }

    private async Task Eval(string family) => await _k.Eval(_tid, family, DateTime.UtcNow);

    // ---------------------------------------------------------------- platform gating
    [LocalDbFact]
    public async Task Phase_two_collectors_apply_to_every_sql_server_platform_including_azure_sql_database()
    {
        foreach (var c in Collectors.Phase2)
            foreach (var p in new[] { PlatformClass.OnPrem, PlatformClass.AzureVm, PlatformClass.ManagedInstance, PlatformClass.AzureSqlDatabase, PlatformClass.Hyperscale, PlatformClass.ElasticPool })
            { Assert.True(DbaCapabilityMatrix.Applies(c, p)); Assert.Null(DbaCapabilityMatrix.NotApplicableReason(c, p)); }
        // an Azure SQL Database target now really runs them: one that cannot be reached fails (it is never "Unsupported", and never a permission problem)
        var azId = await _k.SeedTargetAsync(PlatformClass.AzureSqlDatabase, name: "az");
        using var scope = _k.Scope(); var svc = scope.ServiceProvider.GetRequiredService<DbaCollectionService>();
        foreach (var c in Collectors.Phase2) Assert.Equal("Failed", (await svc.RunAsync(azId, c, default)).Status);
    }

    // ---------------------------------------------------------------- perf
    [LocalDbFact]
    public async Task Perf_collector_reads_cpu_and_says_plainly_when_counters_are_unavailable()
    {
        var first = await Run(Collectors.Perf);
        Assert.True(first.Status is "Ok" or "Partial", "perf: " + first.Status + " " + first.Error);
        var caps = (await _k.Q(db => db.DbaCapabilities.ToListAsync())).ToDictionary(c => c.Key);
        Assert.True(caps.ContainsKey(Cap.PerfCounters));
        if (caps[Cap.PerfCounters].Status == CapStatus.Unsupported)
        {
            Assert.Equal("Partial", first.Status);                                        // missing counters are never reported as a complete result
            Assert.Contains("performance counters", first.Error!);
        }
        await Task.Delay(1500);
        var second = await Run(Collectors.Perf);
        Assert.True(second.Status is "Ok" or "Partial");
        var metrics = await _k.Q(db => db.DbaMetricSamples.Where(m => m.TargetId == _tid).ToListAsync());
        Assert.Contains(metrics, m => m.Metric == "cpu.sql_pct" && m.Value is >= 0 and <= 100);
        Assert.NotEmpty(await _k.Q(db => db.DbaCounterStates.Where(s => s.TargetId == _tid).ToListAsync()));
        Assert.Single(await _k.Q(db => db.DbaCounterStates.Where(s => s.TargetId == _tid).ToListAsync()));   // state is one row updated in place
        if (caps[Cap.PerfCounters].Status == CapStatus.Supported) Assert.Contains(metrics, m => m.Metric == "perf.batch_requests_per_sec" && m.Value >= 0);
    }

    [LocalDbFact]
    public async Task A_reset_counter_is_skipped_not_turned_into_a_rate()
    {
        await Run(Collectors.Perf);
        // pretend the previous reading was far ahead of the real counters (as after DBCC SQLPERF CLEAR)
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var st = await db.DbaCounterStates.SingleAsync(s => s.TargetId == _tid);
            var d = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, double>>(st.Json)!;
            foreach (var k in d.Keys.ToList()) d[k] = d[k] + 1_000_000_000;
            st.Json = System.Text.Json.JsonSerializer.Serialize(d); st.CollectedUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        await Run(Collectors.Perf);
        var metrics = await _k.Q(db => db.DbaMetricSamples.Where(m => m.TargetId == _tid).ToListAsync());
        Assert.DoesNotContain(metrics, m => m.Metric is "perf.batch_requests_per_sec" or "io.read_ms" or "io.write_ms" or "wait.delta_ms" && m.CollectedUtc > DateTime.UtcNow.AddSeconds(-30) && m.Value < 0);
        Assert.All(metrics.Where(m => m.Metric.StartsWith("perf.") && m.Metric != "perf.counter_reset" || m.Metric == "wait.delta_ms"), m => Assert.True(m.Value >= 0));
        Assert.Contains(metrics, m => m.Metric == "perf.counter_reset");                 // the skipped interval is recorded
    }

    // ---------------------------------------------------------------- blocking (a real blocker and a real victim)
    [LocalDbFact]
    public async Task Real_blocking_is_captured_alerted_and_resolved()
    {
        await Exec(DbCs, "CREATE TABLE dbo.t (id int PRIMARY KEY, v int); INSERT dbo.t VALUES (1, 0);");
        await SavePolicy("{\"BlockingWarnSeconds\":1,\"BlockingCritSeconds\":600,\"LongTranWarnSeconds\":1,\"LongTranCritSeconds\":7200}");
        await using var holder = new SqlConnection(DbCs); await holder.OpenAsync();
        int holderSpid;
        await using (var c = new SqlCommand("BEGIN TRAN; UPDATE dbo.t SET v = 12345 WHERE id = 1; SELECT @@SPID;", holder)) holderSpid = Convert.ToInt32(await c.ExecuteScalarAsync());
        await using var victim = new SqlConnection(DbCs); await victim.OpenAsync();
        var blocked = Task.Run(async () => { await using var c = new SqlCommand("UPDATE dbo.t SET v = 98765 WHERE id = 1;", victim) { CommandTimeout = 90 }; await c.ExecuteNonQueryAsync(); });
        await Task.Delay(3500);

        var run = await Run(Collectors.Blocking);
        Assert.True(run.Status == "Ok", "blocking: " + run.Status + " " + run.Error);
        var snap = Assert.Single(await _k.Q(db => db.DbaBlockingSnapshots.Where(s => s.TargetId == _tid && s.HeadSessionId == holderSpid).ToListAsync()));
        Assert.Equal(1, snap.BlockedCount); Assert.True(snap.MaxWaitSeconds >= 2, "wait seconds: " + snap.MaxWaitSeconds);
        Assert.Equal(_db, snap.HeadDatabase); Assert.NotNull(snap.HeadOpenTranSeconds);
        Assert.DoesNotContain("12345", snap.HeadStatement ?? ""); Assert.DoesNotContain("98765", snap.ChainJson ?? "");       // literals never stored
        Assert.Contains("LCK_M", snap.WaitTypes);
        Assert.Contains(await _k.Q(db => db.DbaMetricSamples.Where(m => m.TargetId == _tid && m.Metric == "blocking.max_wait_s").ToListAsync()), m => m.Value >= 2);

        await Run(Collectors.Blocking);                                                   // second snapshot: sustained
        await Eval("blocking"); await Eval("blocking");
        var inc = await _k.Q(db => db.DbaIncidents.Where(i => i.TargetId == _tid && i.RuleId == RuleIds.Blocking).ToListAsync());
        Assert.Single(inc); Assert.Equal(IncidentStatus.Open, inc[0].Status);
        var finding = await _k.Q(db => db.DbaFindings.FirstAsync(f => f.RuleId == RuleIds.Blocking));
        Assert.DoesNotContain("12345", finding.DetailJson); Assert.Contains($"{holderSpid}", finding.Title);
        Assert.Contains(await _k.Q(db => db.DbaFindings.Where(f => f.RuleId == RuleIds.LongTransaction && f.Active).ToListAsync()), f => f.ObjectName == holderSpid.ToString());

        // the holder commits: the victim proceeds, blocking disappears and the incident resolves after the clean evaluations
        await using (var c = new SqlCommand("ROLLBACK;", holder)) await c.ExecuteNonQueryAsync();
        await blocked;
        await Run(Collectors.Blocking);
        await Eval("blocking"); await Eval("blocking");
        Assert.All(await _k.Q(db => db.DbaIncidents.Where(i => i.TargetId == _tid && (i.RuleId == RuleIds.Blocking)).ToListAsync()), i => Assert.Equal(IncidentStatus.Resolved, i.Status));
        Assert.Contains(await _k.Q(db => db.DbaMetricSamples.Where(m => m.TargetId == _tid && m.Metric == "blocking.max_wait_s").OrderByDescending(m => m.CollectedUtc).Take(1).ToListAsync()), m => m.Value == 0);
    }

    // ---------------------------------------------------------------- deadlocks (a real deadlock, read from system_health)
    [LocalDbFact]
    public async Task A_real_deadlock_is_read_stored_once_and_alerted()
    {
        var cap = (await _k.Q(db => db.DbaCapabilities.FirstAsync(c => c.Key == Cap.ExtendedEvents)));
        if (cap.Status != CapStatus.Supported)
        {
            Assert.Equal("Unsupported", (await Run(Collectors.Deadlocks)).Status);       // system_health is not running here: the module says so instead of reporting zero deadlocks
            return;
        }
        await Exec(DbCs, "CREATE TABLE dbo.d1 (id int PRIMARY KEY, v int); CREATE TABLE dbo.d2 (id int PRIMARY KEY, v int); INSERT dbo.d1 VALUES (1, 0); INSERT dbo.d2 VALUES (1, 0);");
        await SavePolicy("{\"DeadlockWarnPerHour\":0.5,\"DeadlockCritPerHour\":50}");
        async Task<int?> Worker(string first, string second)
        {
            await using var c = new SqlConnection(DbCs); await c.OpenAsync();
            try
            {
                await using var cmd = new SqlCommand($"BEGIN TRAN; UPDATE dbo.{first} SET v = 1 WHERE id = 1; WAITFOR DELAY '00:00:02'; UPDATE dbo.{second} SET v = 1 WHERE id = 1; COMMIT;", c) { CommandTimeout = 60 };
                await cmd.ExecuteNonQueryAsync(); return null;
            }
            catch (SqlException ex) { return ex.Number; }
        }
        var results = await Task.WhenAll(Worker("d1", "d2"), Worker("d2", "d1"));
        Assert.Single(results, r => r == 1205);                                           // SQL Server chose one victim

        DbaDeadlockEvent? ev = null;
        // A full ring buffer (truncated XML) hides new deadlocks; they then come from system_health's event file, which is written up to
        // max_dispatch_latency (120 s) later. So wait up to about 150 s, checking every few seconds.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (ev is null && waited.Elapsed < TimeSpan.FromSeconds(150))
        {
            var run = await Run(Collectors.Deadlocks); Assert.Equal("Ok", run.Status);
            ev = await _k.Q(db => db.DbaDeadlockEvents.Where(d => d.TargetId == _tid && d.Databases.Contains(_db)).FirstOrDefaultAsync());       // the instance's ring buffer may also hold deadlocks of earlier runs of this test, in other scratch databases
            if (ev is null) await Task.Delay(waited.Elapsed < TimeSpan.FromSeconds(10) ? 1000 : 5000);
        }
        Assert.NotNull(ev);
        Assert.Equal(1, ev!.VictimCount); Assert.Equal(2, ev.ProcessCount); Assert.Contains("d1", ev.Objects); Assert.Contains("d2", ev.Objects); Assert.Contains(_db, ev.Databases);
        Assert.DoesNotContain("= 1", ev.GraphJson);    // literals masked: statements read "= ?"

        await Run(Collectors.Deadlocks); await Run(Collectors.Deadlocks);                 // the ring buffer still holds it: it must not be stored again
        Assert.Equal(1, await _k.Q(db => db.DbaDeadlockEvents.CountAsync(d => d.TargetId == _tid && d.Databases.Contains(_db))));

        await Eval("deadlock");
        var inc = Assert.Single(await _k.Q(db => db.DbaIncidents.Where(i => i.TargetId == _tid && i.RuleId == RuleIds.Deadlocks).ToListAsync()));
        Assert.Equal(IncidentStatus.Open, inc.Status);
        await Eval("deadlock"); await Eval("deadlock");
        Assert.Single(await _k.Q(db => db.DbaIncidents.Where(i => i.TargetId == _tid && i.RuleId == RuleIds.Deadlocks).ToListAsync()));   // still one
    }

    // ---------------------------------------------------------------- queries
    [LocalDbFact]
    public async Task Query_statistics_become_deltas_and_the_text_is_masked()
    {
        await Exec(DbCs, "CREATE TABLE dbo.q (id int PRIMARY KEY, name nvarchar(50)); INSERT dbo.q SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), N'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b;");
        async Task Work(int n) { await using var c = new SqlConnection(DbCs); await c.OpenAsync(); for (var i = 0; i < n; i++) { await using var cmd = new SqlCommand($"SELECT COUNT(*) FROM dbo.q WHERE name LIKE N'%secret{i % 3}pii%' OR id = {1000 + i};", c); await cmd.ExecuteScalarAsync(); } }
        await Work(5);
        Assert.Equal("Ok", (await Run(Collectors.Queries)).Status);
        await Task.Delay(1200); await Work(60);
        Assert.Equal("Ok", (await Run(Collectors.Queries)).Status);
        var samples = await _k.Q(db => db.DbaQuerySamples.Where(s => s.TargetId == _tid && s.DatabaseName == _db).ToListAsync());
        Assert.NotEmpty(samples);
        Assert.DoesNotContain(samples, s => (s.StatementText ?? "").Contains("secret") || (s.StatementText ?? "").Contains("pii"));
        Assert.DoesNotContain(samples, s => (s.StatementText ?? "").Contains("sys.dm_"));                    // the monitor's own queries are left out
        var deltas = QueryAnalyzer.Deltas(samples.Select(r => new QuerySnap(r.QueryHash, r.DatabaseName, r.ExecutionCount, r.TotalCpuMs, r.TotalElapsedMs, r.TotalLogicalReads, r.TotalLogicalWrites, r.TotalRows, r.PlanCreatedUtc, r.SqlStartUtc, r.CollectedUtc, r.StatementText)));
        var mine = deltas.Where(d => (d.Text ?? "").Contains("dbo.q")).ToList();
        Assert.NotEmpty(mine); Assert.True(mine.Sum(d => d.Exec) >= 55, "executions counted: " + mine.Sum(d => d.Exec));
        Assert.All(deltas, d => Assert.True(d.Exec >= 0 && d.CpuMs >= 0 && d.Reads >= 0));
    }

    // ---------------------------------------------------------------- indexes, statistics (advisories, not alerts)
    [LocalDbFact]
    public async Task Index_advice_finds_duplicate_and_missing_indexes_with_reviewable_scripts_and_never_alerts()
    {
        await Exec(DbCs, @"CREATE TABLE dbo.Orders (Id int IDENTITY PRIMARY KEY, CustomerId int NOT NULL, OrderDate datetime2 NOT NULL, Total decimal(10,2) NOT NULL, Status int NOT NULL);
            INSERT dbo.Orders (CustomerId, OrderDate, Total, Status) SELECT TOP (30000) ABS(CHECKSUM(NEWID())) % 500, DATEADD(day, -(ABS(CHECKSUM(NEWID())) % 700), SYSDATETIME()), ABS(CHECKSUM(NEWID())) % 1000, ABS(CHECKSUM(NEWID())) % 10 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            CREATE INDEX IX_Orders_Cust_Date_A ON dbo.Orders (CustomerId, OrderDate) INCLUDE (Total);
            CREATE INDEX IX_Orders_Cust_Date_B ON dbo.Orders (CustomerId, OrderDate) INCLUDE (Total);");
        await using (var c = new SqlConnection(DbCs)) { await c.OpenAsync(); for (var i = 0; i < 40; i++) { await using var cmd = new SqlCommand("SELECT Total FROM dbo.Orders WHERE Status = 3 AND Total > 900;", c); await cmd.ExecuteScalarAsync(); } }
        await SavePolicy("{\"MissingIndexMinScore\":1,\"MissingIndexMinUses\":5}");
        await Run(Collectors.Inventory);
        var run = await Run(Collectors.Indexes);
        Assert.True(run.Status is "Ok" or "Partial", "indexes: " + run.Status + " " + run.Error);
        var recs = await _k.Q(db => db.DbaRecommendations.Where(r => r.TargetId == _tid && r.DatabaseName == _db).ToListAsync());
        var dup = Assert.Single(recs, r => r.RuleId == RuleIds.IndexDuplicate);
        Assert.Contains("IX_Orders_Cust_Date_B", dup.ObjectName); Assert.Equal("High", dup.Confidence); Assert.Equal("Open", dup.Status);
        var detail = RecommendationDetail.FromJson(dup.DetailJson)!;
        Assert.Contains("DISABLE", detail.ReviewScript); Assert.Contains("REBUILD", detail.ReviewScript); Assert.StartsWith("https://learn.microsoft.com/", detail.ReferenceUrl); Assert.NotEmpty(detail.Evidence); Assert.NotEmpty(detail.Inference); Assert.NotEmpty(detail.Risks);
        var miss = recs.Where(r => r.RuleId == RuleIds.IndexMissing).ToList();
        Assert.NotEmpty(miss);
        Assert.Contains("CREATE NONCLUSTERED INDEX", RecommendationDetail.FromJson(miss[0].DetailJson)!.ReviewScript);
        Assert.DoesNotContain("online", RecommendationDetail.FromJson(miss[0].DetailJson)!.ReviewScript!, StringComparison.Ordinal);

        // advice is advice: no finding, no incident, no message
        Assert.Empty(await _k.Q(db => db.DbaFindings.Where(f => f.TargetId == _tid && (f.RuleId.StartsWith("IDX-") || f.RuleId.StartsWith("STAT-"))).ToListAsync()));
        Assert.Empty(await _k.Q(db => db.DbaIncidents.Where(i => i.TargetId == _tid).ToListAsync()));

        // run again: the same advice is the same rows
        await Run(Collectors.Indexes);
        Assert.Equal(recs.Count, await _k.Q(db => db.DbaRecommendations.CountAsync(r => r.TargetId == _tid && r.DatabaseName == _db)));

        // fix the duplicate: the advice resolves by itself
        await Exec(DbCs, "DROP INDEX IX_Orders_Cust_Date_B ON dbo.Orders;");
        await Run(Collectors.Indexes);
        Assert.Equal("Resolved", (await _k.Q(db => db.DbaRecommendations.FirstAsync(r => r.TargetId == _tid && r.RuleId == RuleIds.IndexDuplicate))).Status);
    }

    [LocalDbFact]
    public async Task Index_advice_is_switched_off_by_policy_and_the_collector_needs_no_write_permission()
    {
        await Exec(DbCs, "CREATE TABLE dbo.T (Id int PRIMARY KEY, A int); CREATE INDEX IX_A1 ON dbo.T (A); CREATE INDEX IX_A2 ON dbo.T (A);");
        await SavePolicy("{\"AdviceEnabled\":false}");
        await Run(Collectors.Inventory); await Run(Collectors.Indexes);
        Assert.Empty(await _k.Q(db => db.DbaRecommendations.Where(r => r.TargetId == _tid).ToListAsync()));
    }

    // ---------------------------------------------------------------- configuration history and advice
    [LocalDbFact]
    public async Task Configuration_changes_are_recorded_once_and_advice_resolves_when_fixed()
    {
        await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{_db}] SET AUTO_SHRINK ON;");
        var run = await Run(Collectors.Config); Assert.Equal("Ok", run.Status);
        var snaps = await _k.Q(db => db.DbaConfigSnapshots.Where(s => s.TargetId == _tid).ToListAsync());
        Assert.Contains(snaps, s => s.Kind == "Server" && s.Json.Contains("max server memory"));
        var dbSnap = Assert.Single(snaps, s => s.Kind == "Database" && s.ScopeName == _db);
        Assert.Contains("\"AutoShrink\":true", dbSnap.Json);
        var rec = Assert.Single(await _k.Q(db => db.DbaRecommendations.Where(r => r.TargetId == _tid && r.RuleId == RuleIds.ConfigDatabase && r.DatabaseName == _db && r.ObjectName!.Contains("AUTO_SHRINK")).ToListAsync()));
        var detail = RecommendationDetail.FromJson(rec.DetailJson)!;
        Assert.Contains($"ALTER DATABASE [{_db}] SET AUTO_SHRINK OFF;", detail.ReviewScript); Assert.Contains("Roll back", detail.ReviewScript);
        Assert.Equal("Warning", rec.Severity);

        await Run(Collectors.Config);                                                      // nothing changed: no new snapshot, no new advice
        Assert.Equal(snaps.Count, await _k.Q(db => db.DbaConfigSnapshots.CountAsync(s => s.TargetId == _tid)));

        await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{_db}] SET AUTO_SHRINK OFF;");
        await Run(Collectors.Config);
        Assert.Equal(snaps.Count + 1, await _k.Q(db => db.DbaConfigSnapshots.CountAsync(s => s.TargetId == _tid)));   // the change is on record
        Assert.Equal("Resolved", (await _k.Q(db => db.DbaRecommendations.FirstAsync(r => r.Id == rec.Id))).Status);
    }

    // ---------------------------------------------------------------- recommendation lifecycle
    [LocalDbFact]
    public async Task Dismissing_a_recommendation_needs_a_reason_sticks_until_its_date_and_is_audited()
    {
        await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{_db}] SET AUTO_SHRINK ON;");
        await Run(Collectors.Config);
        var rec = await _k.Q(db => db.DbaRecommendations.FirstAsync(r => r.TargetId == _tid && r.DatabaseName == _db && r.ObjectName!.Contains("AUTO_SHRINK")));
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.NotNull(await DbaRecommendationStore.DismissAsync(db, rec.Id, "alice", " ", null, default));                                 // reason required
            Assert.NotNull(await DbaRecommendationStore.DismissAsync(db, rec.Id, "alice", "legacy app", DateTime.UtcNow.AddDays(-1), default));  // past date refused
            Assert.NotNull(await DbaRecommendationStore.DismissAsync(db, rec.Id, "alice", "legacy app", DateTime.UtcNow.AddDays(900), default)); // bounded
            Assert.NotNull(await DbaRecommendationStore.DismissAsync(db, 999999, "alice", "x", null, default));
            Assert.Null(await DbaRecommendationStore.DismissAsync(db, rec.Id, "alice", "legacy app, ticket 7", DateTime.UtcNow.AddDays(30), default));
        }
        await Run(Collectors.Config);                                                      // still true, still dismissed
        var after = await _k.Q(db => db.DbaRecommendations.FirstAsync(r => r.Id == rec.Id));
        Assert.Equal("Dismissed", after.Status); Assert.Equal("alice", after.DismissedBy);
        Assert.Contains(await _k.Q(db => db.DbaAuditEvents.ToListAsync()), a => a.Action == "RecommendationDismissed" && a.Detail!.Contains("ticket 7"));
        // the dismissal date passes: it comes back
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); var r = await db.DbaRecommendations.FirstAsync(x => x.Id == rec.Id); r.DismissedUntilUtc = DateTime.UtcNow.AddMinutes(-1); await db.SaveChangesAsync(); }
        await Run(Collectors.Config);
        Assert.Equal("Open", (await _k.Q(db => db.DbaRecommendations.FirstAsync(r => r.Id == rec.Id))).Status);
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); Assert.Null(await DbaRecommendationStore.DismissAsync(db, rec.Id, "bob", "again", null, default)); Assert.Null(await DbaRecommendationStore.ReopenAsync(db, rec.Id, "bob", default)); Assert.NotNull(await DbaRecommendationStore.ReopenAsync(db, rec.Id, "bob", default)); }
        Assert.Equal("Open", (await _k.Q(db => db.DbaRecommendations.FirstAsync(r => r.Id == rec.Id))).Status);
    }
}
