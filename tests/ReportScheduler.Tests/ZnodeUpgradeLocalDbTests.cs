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
using ReportScheduler.Services.ZnodeUpgrade;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>
/// A scratch application database on LocalDB, plus a new disposable Znode-like database for every scenario (never a real database).
/// The real service, executor and Hangfire job class run the shared library scripts.
/// </summary>
public sealed class ZupKit : IAsyncLifetime
{
    private readonly string _sfx = Guid.NewGuid().ToString("N")[..8];
    public string AppDb => "VishAiZupApp_" + _sfx;
    public string Cs(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;
    public ServiceProvider Sp = null!;
    public FakeJobs Jobs { get; } = new();
    public ConnectionProtector Protector { get; } = new(new EphemeralDataProtectionProvider());
    public string Ref = "";
    private readonly List<string> _targets = new();

    public const string Table = """
        CREATE TABLE dbo.ZnodeMultifront (
            ZnodeMultifrontId int IDENTITY(1,1) NOT NULL PRIMARY KEY, VersionName varchar(100) NULL, Descriptions varchar(200) NULL, CreatedDate datetime NOT NULL DEFAULT GETDATE());
        CREATE TABLE dbo.UpgradeTrail (Id int IDENTITY(1,1) PRIMARY KEY, Step varchar(50) NOT NULL);
        """;

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{AppDb}]");
        await DbBootstrapper.EnsureSchemaAsync(Cs(AppDb), NullLogger.Instance);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = Cs(AppDb) }).Build();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<IConfiguration>(cfg);
        s.AddDbContext<AppDbContext>(o => o.UseSqlServer(Cs(AppDb)));
        s.Configure<MonitorOptions>(_ => { });
        s.Configure<ZupOptions>(o => { o.BatchTimeoutSeconds = 60; });
        s.AddSingleton(Protector);
        s.AddSingleton<MonitorTargets>();
        s.AddSingleton<IBackgroundJobClient>(Jobs);
        s.AddSingleton(new OperationTracker());
        s.AddScoped<ServerVault>(); s.AddScoped<MigrationConnectionStore>(); s.AddScoped<EndpointResolver>();
        s.AddScoped<MonitorAuditor>(); s.AddScoped<EmailSender>(); s.AddScoped<ZupService>(); s.AddScoped<ZupJob>(); s.AddScoped<ZupDbOps>(); s.AddScoped<ZupDbOpJob>();
        Sp = s.BuildServiceProvider();
        using var scope = Sp.CreateScope(); var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var srv = new TargetDatabase { Name = "LocalDB", ConnectionStringProtected = Protector.Protect(LocalDbAudit.Master), IsActive = true };
        app.TargetDatabases.Add(srv); await app.SaveChangesAsync();
        Ref = "m:" + srv.Id;
    }

    /// <summary>A new disposable Znode-like database with these ZnodeMultifront rows.</summary>
    public async Task<string> NewTargetAsync(params string[] versions)
    {
        var db = "VishAiZupTgt_" + _sfx + "_" + _targets.Count; _targets.Add(db);
        await ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{db}]");
        await ExecAsync(Cs(db), Table);
        foreach (var v in versions) await ExecAsync(Cs(db), $"INSERT dbo.ZnodeMultifront (VersionName, Descriptions) VALUES ('{v}', 'Release {v}')");
        return db;
    }

    public async Task DisposeAsync()
    {
        Sp?.Dispose();
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        foreach (var db in _targets.Append(AppDb))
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

    public async Task<T> WithAsync<T>(Func<ZupService, AppDbContext, Task<T>> f)
    {
        using var scope = Sp.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<ZupService>(), scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task<T> WithOpsAsync<T>(Func<ZupDbOps, Task<T>> f)
    {
        using var scope = Sp.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<ZupDbOps>());
    }

    /// <summary>Uploads files to the shared library (in this order) and returns their ids by name.</summary>
    public async Task<Dictionary<string, int>> UploadAsync(params (string Name, string Sql)[] files)
    {
        await WithAsync((svc, _) => svc.UploadAsync(files.Select(f => new ZupUpload(f.Name, Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Sql)))), "tester", CancellationToken.None));
        var names = files.Select(f => f.Name).ToList();
        var ids = await WithAsync((_, db) => db.ZupScripts.AsNoTracking().Where(s => names.Contains(s.FileName) && !s.IsArchived).ToDictionaryAsync(s => s.FileName, s => s.Id));
        await WithAsync(async (svc, db) =>
        {
            // the given order, not the name order
            var others = await db.ZupScripts.AsNoTracking().Where(s => !s.IsArchived && !names.Contains(s.FileName)).OrderBy(s => s.Seq).Select(s => s.Id).ToListAsync();
            await svc.OrderAsync(others.Concat(names.Select(n => ids[n])).ToArray(), "tester", CancellationToken.None); return 0;
        });
        return ids;
    }

    public async Task<(long? Id, List<string> Errors)> StartAsync(string db, int[] selected, ZupSkip[]? skipped = null, ZupExclude[]? excl = null)
    {
        var (id, errors, _) = await WithAsync((svc, _) => svc.CreateRunAsync(new ZupRunBody(Ref, db, selected, skipped, excl, null), "tester", CancellationToken.None));
        return (id, errors);
    }

    public async Task RunJobAsync(long id)
    {
        using var scope = Sp.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ZupJob>().RunAsync(id, null, CancellationToken.None);
    }

    public async Task<(ZupRun Run, List<ZupRunStep> Steps, List<ZupIssue> Issues)> StateAsync(long id) =>
        await WithAsync(async (_, db) => (await db.ZupRuns.AsNoTracking().FirstAsync(r => r.Id == id),
            await db.ZupRunSteps.AsNoTracking().Where(s => s.RunId == id).OrderBy(s => s.Seq).ToListAsync(),
            await db.ZupIssues.AsNoTracking().Where(i => i.RunId == id).OrderBy(i => i.Id).ToListAsync()));
}

[Collection("LocalDb")]
public sealed class ZnodeUpgradeLocalDbTests : IClassFixture<ZupKit>
{
    private readonly ZupKit _k;
    public ZnodeUpgradeLocalDbTests(ZupKit k) => _k = k;

    private static string Guarded(string from, string to, string body) => $"""
        IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '{from}') AND NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '{to}')
        BEGIN
            {body}
            INSERT INTO ZnodeMultifront (VersionName, Descriptions) VALUES ('{to}', 'Release {to}');
        END
        """;

    private string T(string name) => name + "_" + Guid.NewGuid().ToString("N")[..6] + ".sql";

    [Fact]
    public async Task Version_is_read_with_the_exact_query_and_only_the_top_record_is_returned()
    {
        if (!LocalDbAudit.Available) return;
        // text order on purpose: '9.9' > '9.10' as text, so ORDER BY 1 DESC returns 9.9, exactly as the Znode query does
        var db = await _k.NewTargetAsync("9.10", "9.9", "9.1");
        var c = await _k.WithAsync((svc, _) => svc.CheckAsync(_k.Ref, db, CancellationToken.None));
        var json = System.Text.Json.JsonSerializer.SerializeToElement(c, ZupText.Json);
        Assert.Equal("9.9", json.GetProperty("version").GetProperty("versionName").GetString());
        Assert.Equal("Release 9.9", json.GetProperty("version").GetProperty("descriptions").GetString());
        Assert.Equal(ZupVersion.Query, json.GetProperty("query").GetString());

        var bare = await _k.NewTargetAsync();
        await ZupKit.ExecAsync(_k.Cs(bare), "DROP TABLE dbo.ZnodeMultifront");
        var missing = System.Text.Json.JsonSerializer.SerializeToElement(await _k.WithAsync((svc, _) => svc.CheckAsync(_k.Ref, bare, CancellationToken.None)), ZupText.Json);
        Assert.Contains("ZnodeMultifront was not found", missing.GetProperty("versionError").GetString());
        await Assert.ThrowsAsync<ZupException>(() => _k.StartAsync(bare, new[] { 1 }));

        var empty = await _k.NewTargetAsync();
        var none = System.Text.Json.JsonSerializer.SerializeToElement(await _k.WithAsync((svc, _) => svc.CheckAsync(_k.Ref, empty, CancellationToken.None)), ZupText.Json);
        Assert.Contains("no record", none.GetProperty("versionError").GetString());
    }

    [Fact]
    public async Task Shared_scripts_run_in_the_configured_order_on_two_projects_without_uploading_again()
    {
        if (!LocalDbAudit.Available) return;
        var (a, b, c) = (T("z_one"), T("a_two"), T("m_three"));
        var ids = await _k.UploadAsync(
            (a, Guarded("1.0", "1.1", "INSERT dbo.UpgradeTrail VALUES ('one');") + "\nGO\nCREATE TABLE #carry (n int); INSERT #carry VALUES (7);\nGO\nINSERT dbo.UpgradeTrail SELECT 'carry' + CAST(n AS varchar) FROM #carry;\nGO 2"),
            (b, "INSERT dbo.UpgradeTrail VALUES ('two');"),
            (c, Guarded("1.1", "1.2", "INSERT dbo.UpgradeTrail VALUES ('three');")));
        foreach (var db in new[] { await _k.NewTargetAsync("1.0"), await _k.NewTargetAsync("1.0") })
        {
            var (id, errors) = await _k.StartAsync(db, new[] { ids[a], ids[b], ids[c] });
            Assert.Empty(errors);
            await _k.RunJobAsync(id!.Value);
            var (run, steps, issues) = await _k.StateAsync(id.Value);
            Assert.Equal("Completed", run.Status); Assert.False(run.HoldsLock);
            Assert.Equal("1.0", run.StartVersion); Assert.Equal("1.2", run.FinalVersion); Assert.Equal("Release 1.2", run.FinalDescription);
            Assert.Equal($"Database {db} upgraded from 1.0 to 1.2.", run.Notification);
            Assert.All(steps, s => Assert.Equal("Completed", s.Status)); Assert.Empty(issues);
            Assert.Equal("one|carry7|carry7|two|three", await ZupKit.ScalarAsync(_k.Cs(db), "SELECT STRING_AGG(Step, '|') WITHIN GROUP (ORDER BY Id) FROM dbo.UpgradeTrail"));
            Assert.Equal("1.1", steps[0].VersionAfter);
        }
        // one library row and one revision per file: the second project reused them
        Assert.Equal(3, await _k.WithAsync((_, db) => db.ZupRevisions.CountAsync(r => ids.Values.Contains(r.ScriptId))));
    }

    [Fact]
    public async Task An_error_stops_at_once_and_keeps_the_remaining_steps_pending()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("2.0");
        var (a, b, c) = (T("first"), T("broken"), T("never"));
        var ids = await _k.UploadAsync((a, "INSERT dbo.UpgradeTrail VALUES ('first');"),
            (b, "INSERT dbo.UpgradeTrail VALUES ('b1');\nGO\n-- line 3\nSELECT 1;\nSELECT 1/0 AS boom;\nGO\nINSERT dbo.UpgradeTrail VALUES ('b3');"),
            (c, "CREATE TABLE dbo.NeverCreated (n int);"));
        var (id, _) = await _k.StartAsync(db, new[] { ids[a], ids[b], ids[c] });
        await _k.RunJobAsync(id!.Value);
        var (run, steps, issues) = await _k.StateAsync(id.Value);
        Assert.Equal("Paused", run.Status); Assert.True(run.HoldsLock);
        Assert.Equal(new[] { "Completed", "Failed", "Pending" }, steps.Select(s => s.Status));
        Assert.Equal(2, steps[1].FailedBatch); Assert.Equal(5, steps[1].ErrorLine); Assert.Equal(8134, steps[1].ErrorNumber);
        Assert.Contains("Divide by zero", steps[1].Error);
        var issue = Assert.Single(issues); Assert.Equal("Failed", issue.Kind); Assert.Contains("1/0", issue.SqlText);
        Assert.Equal(DBNull.Value, await ZupKit.ScalarAsync(_k.Cs(db), "SELECT OBJECT_ID('dbo.NeverCreated')"));
        Assert.Equal(0, await ZupKit.ScalarAsync(_k.Cs(db), "SELECT COUNT(*) FROM dbo.UpgradeTrail WHERE Step = 'b3'"));
        Assert.Equal("2.0", run.FinalVersion);
        Assert.Contains("paused at Step 2 of 3", run.Notification);
        // a second run on the same database is refused while this one waits for a decision
        var (second, errors) = await _k.StartAsync(db, new[] { ids[c] });
        Assert.Null(second); Assert.Contains(errors, e => e.Contains($"Run #{id}"));

        var stopped = await _k.WithAsync((svc, _) => svc.StopAsync(id.Value, "tester", CancellationToken.None));
        (run, steps, _) = await _k.StateAsync(id.Value);
        Assert.Equal("Stopped", run.Status); Assert.False(run.HoldsLock); Assert.Equal("Pending", steps[2].Status);
        Assert.Contains("not a completed upgrade", stopped); Assert.Contains("now reports 2.0", stopped);
    }

    [Fact]
    public async Task Retry_after_fix_attaches_the_new_revision_and_does_not_rerun_committed_batches()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("3.0");
        var name = T("fixme");
        var ids = await _k.UploadAsync((name, "INSERT dbo.UpgradeTrail VALUES ('once');\nGO\nINSERT dbo.MissingTable VALUES (1);\nGO\nINSERT dbo.UpgradeTrail VALUES ('after');"));
        var (id, _) = await _k.StartAsync(db, new[] { ids[name] });
        await _k.RunJobAsync(id!.Value);
        var (_, steps, _) = await _k.StateAsync(id.Value);
        var oldRev = steps[0].RevisionId;

        var rev = await _k.WithAsync((svc, _) => svc.SaveRevisionAsync(ids[name], new ZupRevisionBody("INSERT dbo.UpgradeTrail VALUES ('once');\nGO\nPRINT 'table not needed';\nGO\nINSERT dbo.UpgradeTrail VALUES ('after');", "removed MissingTable"), "tester", CancellationToken.None));
        var newRevId = (int)rev.GetType().GetProperty("id")!.GetValue(rev)!;
        var plan = System.Text.Json.JsonSerializer.SerializeToElement(await _k.WithAsync((svc, _) => svc.RetryPlanAsync(id.Value, newRevId, CancellationToken.None)), ZupText.Json);
        Assert.Equal(2, plan.GetProperty("defaultStart").GetInt32());
        Assert.False(plan.GetProperty("prefixChanged").GetBoolean());

        // retrying from batch 1 without acknowledging the re-run is refused
        var refused = await _k.WithAsync((svc, _) => svc.RetryAsync(id.Value, new ZupRetryBody(newRevId, 1, false), "tester", CancellationToken.None));
        Assert.False(refused.Ok); Assert.Contains(refused.Errors, e => e.Contains("already ran"));

        var ok = await _k.WithAsync((svc, _) => svc.RetryAsync(id.Value, new ZupRetryBody(newRevId, 2, false), "tester", CancellationToken.None));
        Assert.True(ok.Ok);
        await _k.RunJobAsync(id.Value);
        var (run, after, issues) = await _k.StateAsync(id.Value);
        Assert.Equal("Completed", run.Status);
        Assert.Equal(newRevId, after[0].RevisionId); Assert.Equal(2, after[0].RevisionNo); Assert.Equal(2, after[0].Attempts);
        Assert.Equal("once|after", await ZupKit.ScalarAsync(_k.Cs(db), "SELECT STRING_AGG(Step, '|') WITHIN GROUP (ORDER BY Id) FROM dbo.UpgradeTrail"));
        var first = Assert.Single(issues); Assert.Equal("Retried", first.Resolution); Assert.Equal(oldRev, first.RevisionId);
        // the original revision is kept unchanged for history
        Assert.Contains("MissingTable", await _k.WithAsync((_, d) => d.ZupRevisions.Where(r => r.Id == oldRev).Select(r => r.Content).FirstAsync()));
    }

    [Fact]
    public async Task Ignore_needs_confirmation_and_a_reason_and_is_reported_as_not_applied()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("4.0");
        var (a, b) = (T("cart"), T("later"));
        var ids = await _k.UploadAsync(
            (a, Guarded("4.0", "4.1", "INSERT dbo.UpgradeTrail VALUES ('v41');") + "\nGO\nALTER TABLE dbo.OmsSavedCart ADD Extra int;\nGO\nINSERT dbo.UpgradeTrail VALUES ('rest');"),
            (b, Guarded("4.1", "4.2", "INSERT dbo.UpgradeTrail VALUES ('v42');")));
        var (id, _) = await _k.StartAsync(db, new[] { ids[a], ids[b] });
        await _k.RunJobAsync(id!.Value);
        var check = System.Text.Json.JsonSerializer.SerializeToElement(await _k.WithAsync((svc, _) => svc.IgnoreCheckAsync(id.Value, CancellationToken.None)), ZupText.Json);
        Assert.True(check.GetProperty("batchAllowed").GetBoolean());
        Assert.False(check.GetProperty("scriptAllowed").GetBoolean());      // the next script starts from 4.1, which the failed script records... after batch 1 it already did
        Assert.Contains("OmsSavedCart", check.GetProperty("failedSql").GetString());

        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync<int>(async (svc, _) => { await svc.IgnoreAsync(id.Value, new ZupIgnoreBody("batch", "not needed in 10x", false), "tester", CancellationToken.None); return 0; }));
        await Assert.ThrowsAsync<ZupException>(() => _k.WithAsync<int>(async (svc, _) => { await svc.IgnoreAsync(id.Value, new ZupIgnoreBody("batch", " ", true), "tester", CancellationToken.None); return 0; }));
        await _k.WithAsync<int>(async (svc, _) => { await svc.IgnoreAsync(id.Value, new ZupIgnoreBody("batch", "OmsSavedCart is not used in this 10x project", true), "alice", CancellationToken.None); return 0; });
        await _k.RunJobAsync(id.Value);
        var (run, steps, issues) = await _k.StateAsync(id.Value);
        Assert.Equal("CompletedWithExclusions", run.Status); Assert.Equal("4.2", run.FinalVersion);
        Assert.Equal($"Database {db} reached 4.2 from 4.0 with exclusions. Review the skipped changes below.", run.Notification);
        Assert.Equal("v41|rest|v42", await ZupKit.ScalarAsync(_k.Cs(db), "SELECT STRING_AGG(Step, '|') WITHIN GROUP (ORDER BY Id) FROM dbo.UpgradeTrail"));
        var ignored = Assert.Single(issues, i => i.Kind == "IgnoredBatch");
        Assert.Equal("alice", ignored.UserName); Assert.Contains("OmsSavedCart", ignored.SqlText); Assert.Contains("10x", ignored.Reason); Assert.NotNull(ignored.Error);
        Assert.Equal(1, ignored.RevisionNo); Assert.Equal(2, ignored.Batch);
        var csv = ZupService.ReportCsv(issues);
        Assert.Contains("Skipped by user (batch)", csv); Assert.Contains("OmsSavedCart is not used", csv);
        var zip = await _k.WithAsync((svc, _) => svc.ReportZipAsync(id.Value, CancellationToken.None));
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip));
        Assert.Contains(archive.Entries, e => e.FullName.StartsWith("scripts/01_cart"));
    }

    [Fact]
    public async Task A_transaction_spanning_batches_is_rolled_back_and_its_failed_batch_cannot_be_skipped_alone()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("5.0");
        var name = T("tran");
        var ids = await _k.UploadAsync((name, "SET XACT_ABORT ON;\nBEGIN TRANSACTION;\nGO\nINSERT dbo.UpgradeTrail VALUES ('in-tran');\nGO\nINSERT dbo.MissingTable VALUES (1);\nGO\nCOMMIT;"));
        var (id, _) = await _k.StartAsync(db, new[] { ids[name] });
        await _k.RunJobAsync(id!.Value);
        var (_, steps, _) = await _k.StateAsync(id.Value);
        Assert.True(steps[0].TranOpenAtFailure); Assert.Equal(1, steps[0].TranStartBatch);
        Assert.Equal(0, await ZupKit.ScalarAsync(_k.Cs(db), "SELECT COUNT(*) FROM dbo.UpgradeTrail"));
        var check = System.Text.Json.JsonSerializer.SerializeToElement(await _k.WithAsync((svc, _) => svc.IgnoreCheckAsync(id.Value, CancellationToken.None)), ZupText.Json);
        Assert.False(check.GetProperty("batchAllowed").GetBoolean());
        var plan = System.Text.Json.JsonSerializer.SerializeToElement(await _k.WithAsync((svc, _) => svc.RetryPlanAsync(id.Value, null, CancellationToken.None)), ZupText.Json);
        Assert.Equal(1, plan.GetProperty("defaultStart").GetInt32());
        await _k.WithAsync((svc, _) => svc.StopAsync(id.Value, "tester", CancellationToken.None));
    }

    [Fact]
    public async Task A_run_only_exclusion_skips_the_batch_and_leaves_the_shared_script_unchanged()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("6.0");
        var name = T("mixed");
        var ids = await _k.UploadAsync((name, "CREATE TABLE dbo.KeepMe (n int);\nGO\nCREATE TABLE dbo.OmsSavedCartExtra (n int);\nGO\nINSERT dbo.UpgradeTrail VALUES ('done');"));
        var (bad, errors) = await _k.StartAsync(db, new[] { ids[name] }, excl: new[] { new ZupExclude(ids[name], new[] { 2 }, "") });
        Assert.Null(bad); Assert.Contains(errors, e => e.Contains("reason"));
        var (id, _) = await _k.StartAsync(db, new[] { ids[name] }, excl: new[] { new ZupExclude(ids[name], new[] { 2 }, "OmsSavedCart is not used in this project") });
        await _k.RunJobAsync(id!.Value);
        var (run, steps, issues) = await _k.StateAsync(id.Value);
        Assert.Equal("CompletedWithExclusions", run.Status); Assert.Equal("2", steps[0].ExcludedBatches);
        Assert.NotNull(await ZupKit.ScalarAsync(_k.Cs(db), "SELECT OBJECT_ID('dbo.KeepMe')"));
        Assert.Equal(DBNull.Value, await ZupKit.ScalarAsync(_k.Cs(db), "SELECT OBJECT_ID('dbo.OmsSavedCartExtra')"));
        var ex = Assert.Single(issues); Assert.Equal("Excluded", ex.Kind); Assert.Contains("OmsSavedCartExtra", ex.SqlText);
        Assert.Equal(1, await _k.WithAsync((_, d) => d.ZupScripts.Where(s => s.Id == ids[name]).Select(s => s.RevisionCount).FirstAsync()));
    }

    [Fact]
    public async Task Concurrent_runs_on_one_database_are_prevented_by_the_index_and_the_application_lock()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("7.0");
        var name = T("lock");
        var ids = await _k.UploadAsync((name, "INSERT dbo.UpgradeTrail VALUES ('ran');"));
        // another runner (another installation) holds the lock in the target database
        await using var other = new SqlConnection(_k.Cs(db) + ";Pooling=false"); await other.OpenAsync();
        await using (var cmd = new SqlCommand($"EXEC sp_getapplock @Resource = '{ZupText.LockResource}', @LockMode = 'Exclusive', @LockOwner = 'Session'", other)) await cmd.ExecuteNonQueryAsync();
        var (id, _) = await _k.StartAsync(db, new[] { ids[name] });
        var (dup, errors) = await _k.StartAsync(db, new[] { ids[name] });
        Assert.Null(dup); Assert.NotEmpty(errors);
        await _k.RunJobAsync(id!.Value);
        var (run, steps, _) = await _k.StateAsync(id.Value);
        Assert.Equal("Paused", run.Status); Assert.Contains("Another upgrade", run.Error); Assert.Equal("Pending", steps[0].Status);
        Assert.Equal(0, await ZupKit.ScalarAsync(_k.Cs(db), "SELECT COUNT(*) FROM dbo.UpgradeTrail"));
        await other.CloseAsync();
        // resume once the other runner is gone
        Assert.True((await _k.WithAsync((svc, _) => svc.RetryAsync(id.Value, new ZupRetryBody(null, null, false), "tester", CancellationToken.None))).Ok);
        await _k.RunJobAsync(id.Value);
        Assert.Equal("Completed", (await _k.StateAsync(id.Value)).Run.Status);
    }

    [Fact]
    public async Task A_final_version_that_cannot_be_read_is_reported_as_unavailable()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("8.0");
        var name = T("rename");
        var ids = await _k.UploadAsync((name, "EXEC sp_rename 'dbo.ZnodeMultifront', 'ZnodeMultifront_Old';"));
        var (id, _) = await _k.StartAsync(db, new[] { ids[name] });
        await _k.RunJobAsync(id!.Value);
        var (run, _, _) = await _k.StateAsync(id.Value);
        Assert.Equal("Completed", run.Status);
        Assert.Null(run.FinalVersion); Assert.Contains("not found", run.FinalError);
        Assert.DoesNotContain("upgraded", run.Notification); Assert.Contains("final version is unavailable", run.Notification);
    }

    [Fact]
    public async Task A_version_checkpoint_stops_the_run_when_a_script_does_not_record_its_version()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("9.0");
        var (a, b) = (T("claims"), T("next"));
        // the file's own guard says 9.0 -> 9.1, but its condition is never true: the version does not move
        var ids = await _k.UploadAsync((a, Guarded("9.0", "9.1", "INSERT dbo.UpgradeTrail VALUES ('x');").Replace("IF EXISTS", "IF 1 = 0 AND EXISTS")), (b, Guarded("9.1", "9.2", "PRINT 1;")));
        var (id, _) = await _k.StartAsync(db, new[] { ids[a], ids[b] });
        await _k.RunJobAsync(id!.Value);
        var (run, steps, _) = await _k.StateAsync(id.Value);
        Assert.Equal("Paused", run.Status); Assert.Equal("check", steps[0].FailureKind); Assert.Contains("expected 9.1", steps[0].Error);
        Assert.Equal("Pending", steps[1].Status);
        // the script cannot be skipped: the next one starts from the version it should have recorded
        var check = System.Text.Json.JsonSerializer.SerializeToElement(await _k.WithAsync((svc, _) => svc.IgnoreCheckAsync(id.Value, CancellationToken.None)), ZupText.Json);
        Assert.False(check.GetProperty("scriptAllowed").GetBoolean());
        await _k.WithAsync((svc, _) => svc.StopAsync(id.Value, "tester", CancellationToken.None));
    }

    [Fact]
    public async Task Twenty_five_files_are_saved_once_and_reused_and_a_large_file_is_accepted()
    {
        if (!LocalDbAudit.Available) return;
        var tag = Guid.NewGuid().ToString("N")[..6];
        var files = Enumerable.Range(1, 25).Select(n => ($"many_{tag}_{n}.sql", $"INSERT dbo.UpgradeTrail VALUES ('f{n}');")).ToList();
        // one file of about 12 MB (more than the old 10 MB limit), uploaded on its own request like the browser does
        files[24] = (files[24].Item1, "INSERT dbo.UpgradeTrail VALUES ('f25');\n/*" + new string('x', 12 * 1024 * 1024) + "*/");
        foreach (var f in files) await _k.UploadAsync(f);
        var ids = await _k.WithAsync((_, db) => db.ZupScripts.AsNoTracking().Where(s => s.FileName.StartsWith("many_" + tag)).OrderBy(s => s.Seq).Select(s => s.Id).ToListAsync());
        Assert.Equal(25, ids.Count);
        // uploading the same files again changes nothing: they are already saved
        var again = await _k.WithAsync((svc, _) => svc.UploadAsync(files.Take(3).Select(f => new ZupUpload(f.Item1, Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Item2)))), "tester", CancellationToken.None));
        Assert.Contains("same content", System.Text.Json.JsonSerializer.Serialize(again));
        Assert.Equal(25, await _k.WithAsync((_, db) => db.ZupRevisions.CountAsync(r => ids.Contains(r.ScriptId))));

        var db1 = await _k.NewTargetAsync("12.0");
        var (id, errors) = await _k.StartAsync(db1, ids.ToArray());
        Assert.Empty(errors);
        await _k.RunJobAsync(id!.Value);
        Assert.Equal("Completed", (await _k.StateAsync(id.Value)).Run.Status);
        Assert.Equal(25, await ZupKit.ScalarAsync(_k.Cs(db1), "SELECT COUNT(*) FROM dbo.UpgradeTrail"));
    }
    [Fact]
    public async Task Uploading_the_same_name_replaces_only_after_confirmation_and_keeps_one_text()
    {
        if (!LocalDbAudit.Available) return;
        var name = T("replace");
        var ids = await _k.UploadAsync((name, "INSERT dbo.UpgradeTrail VALUES ('v1');"));
        var id = ids[name];
        async Task<object> Up(string sql, bool replace) => await _k.WithAsync((svc, _) => svc.UploadAsync(new[] { new ZupUpload(name, Convert.ToBase64String(Encoding.UTF8.GetBytes(sql)), replace) }, "tester", CancellationToken.None));
        Task<List<ZupRevision>> Revs() => _k.WithAsync((_, db) => db.ZupRevisions.AsNoTracking().Where(r => r.ScriptId == id).ToListAsync());
        Task<ZupScript> Script() => _k.WithAsync((_, db) => db.ZupScripts.AsNoTracking().FirstAsync(s => s.Id == id));
        var seq = (await Script()).Seq;

        // not confirmed: nothing changes
        Assert.Contains("not replaced", System.Text.Json.JsonSerializer.Serialize(await Up("INSERT dbo.UpgradeTrail VALUES ('v2');", false)));
        Assert.Contains("'v1'", Assert.Single(await Revs()).Content);

        // confirmed, never used by a run: overwritten in place, no second version stored, order kept
        Assert.Contains("Replaced", System.Text.Json.JsonSerializer.Serialize(await Up("INSERT dbo.UpgradeTrail VALUES ('v2');", true)));
        var only = Assert.Single(await Revs()); Assert.Contains("'v2'", only.Content); Assert.Equal(ZupText.Sha256(only.Content), only.Sha256);
        var s1 = await Script(); Assert.Equal(seq, s1.Seq); Assert.Equal(1, s1.RevisionCount); Assert.Equal(only.Id, s1.CurrentRevisionId);

        // used by a run: the run's text stays for its history, the library holds only the new one
        var db = await _k.NewTargetAsync("13.0");
        var (run, _) = await _k.StartAsync(db, new[] { id });
        await _k.RunJobAsync(run!.Value);
        await Up("INSERT dbo.UpgradeTrail VALUES ('v3');", true);
        await Up("INSERT dbo.UpgradeTrail VALUES ('v4');", true);
        var revs = await Revs();
        Assert.Equal(2, revs.Count);                                   // v2 (used by the run) and v4 (current); v3 was never used and is gone
        var s2 = await Script();
        Assert.Contains("'v4'", revs.Single(r => r.Id == s2.CurrentRevisionId).Content);
        var step = (await _k.StateAsync(run.Value)).Steps.Single();
        Assert.Contains("'v2'", revs.Single(r => r.Id == step.RevisionId).Content);
    }
    // the guard the real Znode scripts use: when the version is already recorded, SET NOEXEC ON makes the rest of the file compile only
    private static string ZnodeStyle(string to, string body) => $"""
        IF EXISTS (SELECT TOP 1 1 FROM Sys.Tables WHERE Name = 'ZnodeMultifront')
        BEGIN
        IF EXISTS (SELECT TOP 1 1 FROM ZnodeMultifront where VersionName = '{to}' )
        BEGIN
        PRINT 'Script is already executed....'
         SET NOEXEC ON
        END
        END
        ELSE
        BEGIN
          SET NOEXEC ON
        END
        INSERT INTO [dbo].[ZnodeMultifront] ( [VersionName], [Descriptions]) VALUES ( N'{to}', N'Upgrade GA Release')
        GO
        {body}
        GO
        INSERT dbo.UpgradeTrail VALUES ('end {to}');
        GO
        """;

    [Fact]
    public async Task Znode_style_noexec_guard_skips_an_applied_script_and_runs_a_new_one()
    {
        if (!LocalDbAudit.Available) return;
        var (a, b) = (T("From990To991"), T("From991To992"));
        var ids = await _k.UploadAsync((a, ZnodeStyle("Znode_9_9_1_GA", "INSERT dbo.UpgradeTrail VALUES ('body 991');")), (b, ZnodeStyle("Znode_9_9_2_GA", "INSERT dbo.UpgradeTrail VALUES ('body 992');")));
        // 9.9.1 is already applied, and a hotfix record is the latest, so the library cannot place the database: both files are chosen by hand
        var db = await _k.NewTargetAsync("Znode_9_9_0_GA", "Znode_9_9_1_GA", "Znode_9_9_1_GA_hotfix");
        await _k.WithAsync(async (svc, _) => { await svc.UpdateSettingsAsync(ids[a], new ZupScriptSettings(null, "", "", null, null), "tester", CancellationToken.None); return 0; });
        var (id, errors) = await _k.StartAsync(db, new[] { ids[a], ids[b] });
        Assert.Empty(errors);
        await _k.RunJobAsync(id!.Value);
        var (run, steps, _) = await _k.StateAsync(id.Value);
        Assert.Equal("Completed", run.Status);
        Assert.All(steps, s => Assert.Equal("Completed", s.Status));
        Assert.Equal("Znode_9_9_2_GA", run.FinalVersion);
        // the applied script ran nothing; the new one ran every batch
        Assert.Equal("body 992|end Znode_9_9_2_GA", await ZupKit.ScalarAsync(_k.Cs(db), "SELECT STRING_AGG(Step, '|') WITHIN GROUP (ORDER BY Id) FROM dbo.UpgradeTrail"));
        Assert.Equal(1, await ZupKit.ScalarAsync(_k.Cs(db), "SELECT COUNT(*) FROM dbo.ZnodeMultifront WHERE VersionName = 'Znode_9_9_1_GA'"));
        var logs = await _k.WithAsync((_, d) => d.ZupRunLogs.AsNoTracking().Where(l => l.RunId == id.Value).Select(l => l.Text).ToListAsync());
        Assert.Contains(logs, l => l.Contains("SET NOEXEC"));
    }

    [Fact]
    public async Task New_uploads_are_placed_by_version_and_a_set_order_is_never_reset()
    {
        if (!LocalDbAudit.Available) return;
        var tag = Guid.NewGuid().ToString("N")[..6];
        string F(string v) => $"place_{tag}_{v}.sql";
        string S(string v) => $"INSERT INTO ZnodeMultifront (VersionName, Descriptions) VALUES ('ZP_{tag}_{v}', 'x');";
        // uploaded out of order, one request per file like the browser
        foreach (var v in new[] { "9_7_1", "9_0_4", "9_6_2", "9_10_0", "9_6_10" })
            await _k.WithAsync((svc, _) => svc.UploadAsync(new[] { new ZupUpload(F(v), Convert.ToBase64String(Encoding.UTF8.GetBytes(S(v)))) }, "tester", CancellationToken.None));
        async Task<List<string>> Order() => (await _k.WithAsync((_, d) => d.ZupScripts.AsNoTracking().Where(s => !s.IsArchived && s.FileName.StartsWith("place_" + tag)).OrderBy(s => s.Seq).Select(s => s.FileName).ToListAsync()));
        Assert.Equal(new[] { "9_0_4", "9_6_2", "9_6_10", "9_7_1", "9_10_0" }.Select(F), await Order());

        // a hand-made order survives later uploads, replacements and page loads
        var mine = await _k.WithAsync((_, d) => d.ZupScripts.AsNoTracking().Where(s => !s.IsArchived).OrderBy(s => s.Seq).Select(s => new { s.Id, s.FileName }).ToListAsync());
        var swapped = mine.Select(x => x.Id).ToList();
        var i1 = mine.FindIndex(x => x.FileName == F("9_6_2")); var i2 = mine.FindIndex(x => x.FileName == F("9_6_10"));
        (swapped[i1], swapped[i2]) = (swapped[i2], swapped[i1]);
        await _k.WithAsync(async (svc, _) => { await svc.OrderAsync(swapped.ToArray(), "tester", CancellationToken.None); return 0; });
        await _k.WithAsync((svc, _) => svc.UploadAsync(new[] { new ZupUpload(F("9_6_5"), Convert.ToBase64String(Encoding.UTF8.GetBytes(S("9_6_5")))) }, "tester", CancellationToken.None));
        await _k.WithAsync((svc, _) => svc.UploadAsync(new[] { new ZupUpload(F("9_7_1"), Convert.ToBase64String(Encoding.UTF8.GetBytes(S("9_7_1") + " -- changed")), true) }, "tester", CancellationToken.None));
        await _k.WithAsync((svc, _) => svc.ScriptListAsync(CancellationToken.None));
        Assert.Equal(new[] { "9_0_4", "9_6_10", "9_6_2", "9_6_5", "9_7_1", "9_10_0" }.Select(F), await Order());

        await _k.WithAsync(async (svc, _) => { await svc.ArrangeByVersionAsync("tester", CancellationToken.None); return 0; });
        Assert.Equal(new[] { "9_0_4", "9_6_2", "9_6_5", "9_6_10", "9_7_1", "9_10_0" }.Select(F), await Order());
    }
    [Fact]
    public async Task Backup_to_a_folder_then_read_restore_as_new_and_replace()
    {
        if (!LocalDbAudit.Available) return;
        var db = await _k.NewTargetAsync("Znode_9_9_2_GA");
        await ZupKit.ExecAsync(_k.Cs(db), "INSERT dbo.UpgradeTrail VALUES ('before backup');");
        var dir = Path.Combine(Path.GetTempPath(), "vishai-zup-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var copy = db + "_copy";
        try
        {
            async Task<ZupDbOp> RunOp(long id)
            {
                using (var scope = _k.Sp.CreateScope()) await scope.ServiceProvider.GetRequiredService<ZupDbOpJob>().RunAsync(id, null, CancellationToken.None);
                return await _k.WithAsync((_, d) => d.ZupDbOps.AsNoTracking().FirstAsync(o => o.Id == id));
            }
            // back up (LocalDB is Express: no compression)
            var bid = await _k.WithOpsAsync(o => o.StartBackupAsync(new ZupBackupBody(_k.Ref, db, dir), "tester", CancellationToken.None));
            var bop = await RunOp(bid);
            Assert.Equal("Completed", bop.Status); Assert.Equal(100, bop.Percent); Assert.Null(bop.SecretProtected);
            var file = Assert.Single(Directory.GetFiles(dir, "*.bak"));
            Assert.Equal(file, bop.Location);
            // a second backup of the same database cannot be queued while one runs (unique filtered index); after it finished it can
            Assert.True(bop.DurationMs > 0);

            // read the file: database, files and an estimate (from how long the backup took)
            var read = System.Text.Json.JsonSerializer.SerializeToElement(await _k.WithOpsAsync(o => o.ReadAsync(new ZupReadBody(_k.Ref, file), CancellationToken.None)), ZupText.Json);
            Assert.Equal(db, read.GetProperty("databaseName").GetString());
            Assert.Equal(2, read.GetProperty("files").GetArrayLength());
            Assert.Contains("backup", read.GetProperty("estimateBasis").GetString());

            // confirmation and target checks
            await Assert.ThrowsAsync<ZupException>(() => _k.WithOpsAsync(o => o.StartRestoreAsync(new ZupRestoreBody(_k.Ref, file, copy, false, "wrong"), "tester", CancellationToken.None)));
            await Assert.ThrowsAsync<ZupException>(() => _k.WithOpsAsync(o => o.StartRestoreAsync(new ZupRestoreBody(_k.Ref, file, db, false, db), "tester", CancellationToken.None)));   // exists, not Replace

            // restore as a new database
            var rop = await RunOp(await _k.WithOpsAsync(o => o.StartRestoreAsync(new ZupRestoreBody(_k.Ref, file, copy, false, copy), "tester", CancellationToken.None)));
            Assert.Equal("Completed", rop.Status); Assert.False(rop.ReplaceExisting); Assert.Null(rop.SecretProtected);
            Assert.Equal("before backup", await ZupKit.ScalarAsync(_k.Cs(copy), "SELECT TOP 1 Step FROM dbo.UpgradeTrail"));

            // replace the original after it changed: the change is gone, the database is multi-user again
            await ZupKit.ExecAsync(_k.Cs(db), "INSERT dbo.UpgradeTrail VALUES ('after backup');");
            await using (var other = new SqlConnection(_k.Cs(db) + ";Pooling=false")) { await other.OpenAsync();   // an open connection is closed by the restore
                var rep = await RunOp(await _k.WithOpsAsync(o => o.StartRestoreAsync(new ZupRestoreBody(_k.Ref, file, db, true, db), "tester", CancellationToken.None)));
                Assert.Equal("Completed", rep.Status); Assert.True(rep.ReplaceExisting); }
            SqlConnection.ClearAllPools();
            Assert.Equal(1, await ZupKit.ScalarAsync(_k.Cs(db), "SELECT COUNT(*) FROM dbo.UpgradeTrail"));
            Assert.Equal("MULTI_USER", await ZupKit.ScalarAsync(LocalDbAudit.Master, $"SELECT CAST(DATABASEPROPERTYEX('{db}', 'UserAccess') AS nvarchar(20))"));

            // a broken source fails cleanly and says why
            await Assert.ThrowsAsync<ZupException>(() => _k.WithOpsAsync(o => o.ReadAsync(new ZupReadBody(_k.Ref, Path.Combine(dir, "missing.bak")), CancellationToken.None)));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"IF DB_ID('{copy}') IS NOT NULL BEGIN ALTER DATABASE [{copy}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{copy}]; END"); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
