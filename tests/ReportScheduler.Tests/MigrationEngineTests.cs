using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Migration;
using Xunit;
using Xunit.Abstractions;

namespace ReportScheduler.Tests;

public sealed class InMemoryRunStore : IRunStore
{
    public ConcurrentDictionary<string, RunTableState> Tables { get; } = new();
    public ConcurrentQueue<string> Logs { get; } = new();
    public ConcurrentDictionary<string, string> Watermarks { get; } = new();
    public volatile bool Cancel;

    private static RunTableState Clone(RunTableState s) => (RunTableState)typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(s, null)!;
    public Task<RunTableState> GetTableAsync(Guid run, string table, CancellationToken ct) => Task.FromResult(Clone(Tables.GetOrAdd(run + "|" + table, _ => new RunTableState { RunId = run, Table = table })));
    public Task SaveTableAsync(RunTableState s, CancellationToken ct) { Tables[s.RunId + "|" + s.Table] = Clone(s); return Task.CompletedTask; }
    public Task LogAsync(Guid run, string level, string? table, string message, CancellationToken ct) { Logs.Enqueue($"{level} {table}: {message}"); return Task.CompletedTask; }
    public Task<bool> CancelRequestedAsync(Guid run, CancellationToken ct) => Task.FromResult(Cancel);
    public Task<string?> GetWatermarkAsync(string scope, string table, CancellationToken ct) => Task.FromResult(Watermarks.TryGetValue(scope + "|" + table, out var v) ? v : null);
    public Task SetWatermarkAsync(string scope, string table, string kind, string value, CancellationToken ct) { Watermarks[scope + "|" + table] = value; return Task.CompletedTask; }
}

public sealed class TestFaults : IFaultInjector
{
    public Func<string, int, int, Exception?>? Before { get; set; }
    public Func<string, int, Exception?>? After { get; set; }
    public int Injected;
    public Task BeforeCommitAsync(string table, int batch, int attempt, CancellationToken ct) { var e = Before?.Invoke(table, batch, attempt); if (e is not null) { Interlocked.Increment(ref Injected); throw e; } return Task.CompletedTask; }
    public Task AfterCommitAsync(string table, int batch, CancellationToken ct) { var e = After?.Invoke(table, batch); if (e is not null) { Interlocked.Increment(ref Injected); throw e; } return Task.CompletedTask; }
}

public class MigrationEnginePureTests
{
    private static readonly PlanOptions O = new() { MinBatchSize = 100, MaxBatchSize = 10000, BatchSize = 1000, TargetBatchSeconds = 6 };

    [Fact]
    public void Batches_grow_when_quick_shrink_when_slow_or_throttled_and_stay_inside_the_limits()
    {
        Assert.Equal(1500, AdaptiveBatch.Next(1000, TimeSpan.FromSeconds(1), false, false, O));
        Assert.Equal(1000, AdaptiveBatch.Next(1000, TimeSpan.FromSeconds(5), false, false, O));
        Assert.Equal(600, AdaptiveBatch.Next(1000, TimeSpan.FromSeconds(10), false, false, O));
        Assert.Equal(500, AdaptiveBatch.Next(1000, TimeSpan.FromSeconds(1), true, false, O));
        Assert.Equal(500, AdaptiveBatch.Next(1000, TimeSpan.FromSeconds(1), false, true, O));
        Assert.Equal(100, AdaptiveBatch.Next(150, TimeSpan.FromSeconds(1), true, false, O));
        Assert.Equal(10000, AdaptiveBatch.Next(9000, TimeSpan.FromSeconds(1), false, false, O));
        Assert.Equal(1000, AdaptiveBatch.Next(1000, TimeSpan.FromSeconds(1), true, false, new PlanOptions { Adaptive = false }));
    }

    [Fact]
    public void Resource_pressure_on_the_destination_pauses_and_shrinks()
    {
        Assert.Equal(0, ResourceGuard.Decide(new(20, 10, 5, 30, null, "x")).PauseMs);
        var warn = ResourceGuard.Decide(new(20, 10, 85, 30, null, "x")); Assert.True(warn.PauseMs > 0); Assert.False(warn.Shrink); Assert.Contains("log write", warn.Reason!, StringComparison.OrdinalIgnoreCase);
        var hard = ResourceGuard.Decide(new(97, 10, 5, 30, null, "x")); Assert.True(hard.Shrink); Assert.Contains("CPU", hard.Reason);
        var log = ResourceGuard.Decide(new(null, null, null, null, 93, "x")); Assert.True(log.Shrink); Assert.Contains("log", log.Reason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Transient_errors_are_retried_with_back_off_and_real_errors_are_not()
    {
        var waits = new List<TimeSpan>(); var calls = 0;
        var p = new RetryPolicy(3, (t, ct) => { waits.Add(t); return Task.CompletedTask; });
        var r = await p.RunAsync(a => { calls++; if (a < 3) throw new IOException("network"); return Task.FromResult("ok"); }, null, default);
        Assert.Equal("ok", r); Assert.Equal(3, calls); Assert.Equal(2, waits.Count); Assert.True(waits[1] > waits[0]);

        calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.RunAsync<int>(a => { calls++; throw new InvalidOperationException("constraint"); }, null, default));
        Assert.Equal(1, calls);

        calls = 0;
        await Assert.ThrowsAsync<IOException>(() => p.RunAsync<int>(a => { calls++; throw new IOException("still down"); }, null, default));
        Assert.Equal(4, calls);                                                              // the first try plus three retries
        Assert.True(TransientErrors.IsTransient(new IOException()));
        Assert.False(TransientErrors.IsTransient(new ArgumentException()));
    }

    [Fact]
    public void Plans_are_validated_before_anything_runs()
    {
        var ok = new MigrationPlan { Name = "p", Source = new() { Ref = "m:1", Database = "A" }, Destination = new() { Ref = "m:2", Database = "B" }, Tables = { new() { Table = "dbo.T" } } };
        Assert.Empty(PlanValidation.Validate(ok));
        var same = new MigrationPlan { Name = "p", Source = new() { Ref = "m:1", Database = "A" }, Destination = new() { Ref = "m:1", Database = "a" }, Tables = { new() { Table = "dbo.T" } } };
        Assert.Contains(PlanValidation.Validate(same), e => e.Contains("same database"));
        var bad = new MigrationPlan { Name = "p", Source = ok.Source, Destination = ok.Destination, Tables = { new() { Table = "dbo.T", Identity = "remap" }, new() { Table = "dbo.T" }, new() { Table = "dbo.U", Mode = "modified-date" }, new() { Table = "dbo.V", ApplyDeletes = true, Mode = "rowversion", Column = "rv" } } };
        var e = PlanValidation.Validate(bad);
        Assert.Contains(e, x => x.Contains("natural key")); Assert.Contains(e, x => x.Contains("listed twice")); Assert.Contains(e, x => x.Contains("change date")); Assert.Contains(e, x => x.Contains("Change Tracking"));
        Assert.Contains(PlanValidation.Validate(new MigrationPlan { Name = "p", Source = ok.Source, Destination = ok.Destination, Options = new() { BatchSize = 0 }, Tables = { new() { Table = "x" } } }), x => x.Contains("Batch size"));
        Assert.Equal(ok.Hash(), MigrationPlan.FromJson(ok.ToJson())!.Hash());
        ok.Tables[0].Strategy = "update"; Assert.NotEqual(ok.Hash(), MigrationPlan.FromJson(new MigrationPlan { Name = "p", Source = ok.Source, Destination = ok.Destination, Tables = { new() { Table = "dbo.T" } } }.ToJson())!.Hash());
    }

    [Fact]
    public void Dependencies_are_ordered_parents_first_cycles_and_self_references_are_reported()
    {
        var fks = new[]
        {
            new ForeignKeyInfo("f1", "dbo.OrderLine", new[] { "OrderId" }, "dbo.Orders", new[] { "Id" }), new ForeignKeyInfo("f2", "dbo.OrderLine", new[] { "ProductId" }, "dbo.Product", new[] { "Id" }),
            new ForeignKeyInfo("f3", "dbo.Orders", new[] { "CustomerId" }, "dbo.Customer", new[] { "Id" }), new ForeignKeyInfo("f4", "dbo.Tree", new[] { "ParentId" }, "dbo.Tree", new[] { "Id" }),
            new ForeignKeyInfo("f5", "dbo.Outside", new[] { "X" }, "dbo.NotSelected", new[] { "Id" })
        };
        var r = DependencyOrder.Sort(new[] { "dbo.OrderLine", "dbo.Orders", "dbo.Product", "dbo.Customer", "dbo.Tree", "dbo.Outside" }, fks);
        Assert.Empty(r.Cycles); Assert.Contains("dbo.Tree", r.SelfReferencing);
        int Level(string t) => r.Levels.FindIndex(l => l.Contains(t));
        Assert.True(Level("dbo.Customer") < Level("dbo.Orders") && Level("dbo.Orders") < Level("dbo.OrderLine") && Level("dbo.Product") < Level("dbo.OrderLine"));
        Assert.Equal(Level("dbo.Customer"), Level("dbo.Product"));                           // independent tables share a level and can run in parallel
        var cyc = DependencyOrder.Sort(new[] { "dbo.A", "dbo.B", "dbo.C" }, new[] { new ForeignKeyInfo("x", "dbo.A", new[] { "b" }, "dbo.B", new[] { "i" }), new ForeignKeyInfo("y", "dbo.B", new[] { "a" }, "dbo.A", new[] { "i" }) });
        Assert.Equal(new[] { "dbo.A", "dbo.B" }, cyc.Cycles[0].ToArray()); Assert.Contains("dbo.C", cyc.Levels[0]);
    }

    [Fact]
    public void The_safest_selection_method_is_recommended_from_what_the_source_offers_and_its_limits_are_stated()
    {
        TableInfo Table(params ColumnInfo[] cols) { var t = new TableInfo { Schema = "dbo", Name = "T", PrimaryKey = new[] { "Id" } }; t.Columns.AddRange(cols); return t; }
        ColumnInfo C(string n, string ty, bool nullable = false, bool ident = false) => new(n, ty, 8, 10, 0, nullable, ident, false, 1);
        var plain = Table(C("Id", "int", false, true), C("ModifiedDate", "datetime"));
        var rec = IncrementalAdvisor.Recommend(plain, null, Array.Empty<IndexInfo>(), false);
        Assert.Equal(Incremental.ModifiedDate, rec[0].Mode); Assert.True(rec[0].Recommended); Assert.Contains(rec[0].Limits, l => l.Contains("Deleted rows are invisible")); Assert.Contains(rec[0].Limits, l => l.Contains("history"));

        var nullable = Table(C("Id", "int", false, true), C("ModifiedDate", "datetime", true));
        var rec2 = IncrementalAdvisor.Recommend(nullable, null, Array.Empty<IndexInfo>(), false);
        Assert.Equal(Incremental.PkRange, rec2[0].Mode); Assert.Contains(rec2, o => o.Mode == Incremental.ModifiedDate && !o.Recommended && o.Why.Contains("NULL"));

        var rv = Table(C("Id", "int", false, true), C("ModifiedDate", "datetime"), C("RowVer", "timestamp"));
        Assert.Equal(Incremental.RowVersion, IncrementalAdvisor.Recommend(rv, null, Array.Empty<IndexInfo>(), false)[0].Mode);

        var ct = IncrementalAdvisor.Recommend(rv, new TableTracking { ChangeTracking = true, CtMinValidVersion = 7 }, Array.Empty<IndexInfo>(), true);
        Assert.Equal(Incremental.ChangeTracking, ct[0].Mode); Assert.Contains(ct[0].Limits, l => l.Contains("7"));

        var cdc = IncrementalAdvisor.Recommend(plain, new TableTracking { CdcInstance = "dbo_T", CdcColumns = { "Id", "ModifiedDate" } }, Array.Empty<IndexInfo>(), false);
        Assert.Equal(Incremental.Cdc, cdc[0].Mode);

        var bare = Table(C("Id", "uniqueidentifier"), C("Name", "nvarchar"));
        Assert.Equal(Incremental.Full, IncrementalAdvisor.Recommend(bare, null, Array.Empty<IndexInfo>(), false)[0].Mode);
    }

    [Fact]
    public void Type_compatibility_flags_narrowing_and_impossible_conversions()
    {
        ColumnInfo C(string ty, int len = 4, int p = 10, int s = 0, bool n = false) => new("c", ty, len, p, s, n, false, false, 1);
        Assert.Null(TypeCompatibility.Check(C("int"), C("bigint"))); Assert.Equal("warning", TypeCompatibility.Check(C("bigint"), C("int"))!.Level);
        Assert.Equal("warning", TypeCompatibility.Check(C("nvarchar", 200), C("nvarchar", 100))!.Level); Assert.Null(TypeCompatibility.Check(C("nvarchar", 100), C("nvarchar", 200)));
        Assert.Null(TypeCompatibility.Check(C("nvarchar", -1), C("nvarchar", -1)));
        Assert.Equal("warning", TypeCompatibility.Check(C("decimal", 9, 18, 4), C("decimal", 9, 18, 2))!.Level);
        Assert.Null(TypeCompatibility.Check(C("datetime"), C("datetime2"))); Assert.Equal("warning", TypeCompatibility.Check(C("datetime2"), C("datetime"))!.Level);
        Assert.Equal("error", TypeCompatibility.Check(C("int"), C("uniqueidentifier"))!.Level); Assert.Equal("error", TypeCompatibility.Check(C("geography"), C("geography"))!.Level);
        Assert.Equal("warning", TypeCompatibility.Check(C("int", n: true), new ColumnInfo("c", "int", 4, 10, 0, false, false, false, 1))!.Level);
    }

    [Fact]
    public void Connection_forms_cannot_smuggle_in_other_settings_and_advice_is_given_for_common_failures()
    {
        Assert.NotNull(new ConnectionSpec { Host = "x;Server=evil", User = "u", Password = "p" }.Build(true).Error);
        Assert.NotNull(new ConnectionSpec { Host = "ok.database.windows.net", Database = "db;Pooling=false", User = "u", Password = "p" }.Build(true).Error);
        Assert.NotNull(new ConnectionSpec { Host = "ok", User = "u" }.Build(true).Error);
        var (b, e) = new ConnectionSpec { Host = "tcp:srv.database.windows.net", Port = 1433, Database = "d", User = "me", Password = "p;w=1" }.Build(true);
        Assert.Null(e); Assert.Equal("srv.database.windows.net,1433", b!.DataSource); Assert.Equal(SqlConnectionEncryptOption.Mandatory, b.Encrypt); Assert.False(b.TrustServerCertificate); Assert.Equal("p;w=1", b.Password);
        Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryDefault, new ConnectionSpec { Host = "h", Auth = "entra-default" }.Build(false).Builder!.Authentication);
        Assert.True(ConnectivityTester.Advise(40615, "Client with IP address '203.0.113.9' is not allowed", "h").Any(a => a.Contains("203.0.113.9") && a.Contains("firewall")));
        Assert.Contains(ConnectivityTester.Advise(18456, "Login failed", "h"), a => a.Contains("Login failed"));
        Assert.Contains(ConnectivityTester.Advise(10928, "", "h"), a => a.Contains("throttling"));
        Assert.True(ConnectivityTester.IsPrivate(System.Net.IPAddress.Parse("10.1.2.3"))); Assert.False(ConnectivityTester.IsPrivate(System.Net.IPAddress.Parse("20.40.60.80")));
    }

    [Fact]
    public void Transforms_are_a_closed_list_and_literals_are_escaped()
    {
        Assert.True(TransformSql.IsValid(null)); Assert.True(TransformSql.IsValid("trim")); Assert.True(TransformSql.IsValid("default:N/A")); Assert.False(TransformSql.IsValid("drop table x")); Assert.False(TransformSql.IsValid("default:"));
        var d = new ColumnInfo("c", "nvarchar", 100, 0, 0, true, false, false, 1);
        Assert.Equal("ISNULL(t.[c], CAST(N'it''s' AS nvarchar(50)))", TransformSql.Apply("default:it's", "t.[c]", d with { MaxLength = 100 }));
        Assert.Equal("CAST(5 AS int)", TransformSql.Apply("constant:5", "t.[c]", new ColumnInfo("c", "int", 4, 10, 0, true, false, false, 1)));
        Assert.Equal("LTRIM(RTRIM(t.[c]))", TransformSql.Apply("trim", "t.[c]", d));
    }

    [Fact]
    public void Key_values_survive_a_checkpoint_round_trip_as_the_right_sql_type()
    {
        ColumnInfo C(string ty, int p = 10, int s = 0) => new("k", ty, 8, p, s, false, false, false, 1);
        var g = Guid.NewGuid(); var d = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Unspecified).AddTicks(1234567);
        var json = KeyCodec.Encode(new object?[] { 42L, g, d, 12.50m, "abc" }, new[] { C("bigint"), C("uniqueidentifier"), C("datetime2", 27, 7), C("decimal", 18, 2), C("nvarchar") });
        var parts = KeyCodec.Decode(json)!;
        Assert.Equal(42L, KeyCodec.Param("@p", parts[0], C("bigint")).Value); Assert.Equal(g, KeyCodec.Param("@p", parts[1], C("uniqueidentifier")).Value);
        Assert.Equal(d, KeyCodec.Param("@p", parts[2], C("datetime2", 27, 7)).Value); Assert.Equal(12.50m, KeyCodec.Param("@p", parts[3], C("decimal", 18, 2)).Value); Assert.Equal("abc", KeyCodec.Param("@p", parts[4], C("nvarchar")).Value);
        Assert.Equal(new byte[] { 1, 255 }, KeyCodec.Param("@p", "0x01FF", C("varbinary")).Value);
    }
}

[Collection("LocalDb")]
public class MigrationConnectivityLocalDbTests
{
    [LocalDbFact]
    public async Task A_real_server_is_described_with_version_login_and_permissions_and_a_missing_one_gets_advice()
    {
        var ok = await ConnectivityTester.TestAsync(new ResolvedEndpoint("local", new SqlConnectionStringBuilder(LocalDbAudit.Master + ";Initial Catalog=master")), true, default);
        Assert.True(ok.Ok, ok.Error); Assert.Equal("SQL Server", ok.Platform); Assert.False(string.IsNullOrEmpty(ok.Version)); Assert.False(string.IsNullOrEmpty(ok.Login)); Assert.True(ok.CanRead); Assert.NotNull(ok.Collation);
        var bad = await ConnectivityTester.TestAsync(new ResolvedEndpoint("none", new SqlConnectionStringBuilder("Server=127.0.0.1,1;Connect Timeout=3;Encrypt=True;TrustServerCertificate=True;Initial Catalog=x;User ID=u;Password=p")), true, default);
        Assert.False(bad.Ok); Assert.NotEmpty(bad.Advice); Assert.Contains(bad.Advice, a => a.Contains("not reachable"));
    }
}

public sealed class DryRunFixture : IAsyncLifetime
{
    public string Src { get; } = "VishAiDry_S_" + Guid.NewGuid().ToString("N")[..8];
    public string Dst { get; } = "VishAiDry_D_" + Guid.NewGuid().ToString("N")[..8];
    public string Cs(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;
    private const string Ddl = "CREATE TABLE dbo.Parent (ParentId int IDENTITY PRIMARY KEY, Name nvarchar(50) NOT NULL); CREATE TABLE dbo.Child (ChildId int IDENTITY PRIMARY KEY, ParentId int NOT NULL REFERENCES dbo.Parent (ParentId), Note nvarchar(50) NULL); CREATE TABLE dbo.GrandChild (Id int IDENTITY PRIMARY KEY, ChildId int NOT NULL REFERENCES dbo.Child (ChildId));";
    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        foreach (var db in new[] { Src, Dst }) { await AcceptanceFixture.Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}];"); await AcceptanceFixture.Exec(Cs(db), Ddl); }
        await AcceptanceFixture.Exec(Cs(Src), "INSERT dbo.Parent (Name) VALUES (N'a'), (N'b'); INSERT dbo.Child (ParentId, Note) VALUES (1, N'x'), (1, N'y'), (2, NULL); INSERT dbo.GrandChild (ChildId) VALUES (1), (2), (3);");
    }
    public async Task DisposeAsync() { if (!LocalDbAudit.Available) return; foreach (var db in new[] { Src, Dst }) try { await AcceptanceFixture.Exec(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];", 60); } catch { } }
}

[Collection("LocalDb")]
public class MigrationDryRunTests : IClassFixture<DryRunFixture>
{
    private readonly DryRunFixture _f; public MigrationDryRunTests(DryRunFixture f) { _f = f; }

    [LocalDbTheory]
    [InlineData("direct")]
    [InlineData("hybrid")]
    public async Task A_dry_run_of_parents_and_children_into_an_empty_destination_succeeds_reports_the_counts_and_keeps_nothing(string mode)
    {
        var plan = new MigrationPlan { Name = "dry", Mode = mode, Source = new() { Ref = "x", Database = _f.Src }, Destination = new() { Ref = "y", Database = _f.Dst }, Options = new() { BatchSize = 2, MinBatchSize = 1, MaxBatchSize = 2, MaxParallelTables = 3, WatchDestinationResources = false } };
        foreach (var t in new[] { "dbo.Parent", "dbo.Child", "dbo.GrandChild" }) plan.Tables.Add(new TablePlan { Table = t });
        var store = new InMemoryRunStore(); var dir = Path.Combine(Path.GetTempPath(), "vishai-dry-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var x = new MigrationContext { RunId = Guid.NewGuid(), Source = new("s", new SqlConnectionStringBuilder(_f.Cs(_f.Src))), Destination = new("d", new SqlConnectionStringBuilder(_f.Cs(_f.Dst))), Options = plan.Options, Store = store, Scope = "dry", DryRun = true, Delay = (t, ct) => Task.CompletedTask };
            var rep = await new MigrationExecutor().RunAsync(plan, x, dir, reconcile: false, default);
            Assert.True(rep.State == "completed", string.Join(" | ", rep.Messages.Concat(rep.Tables.Where(t => t.Error is not null).Select(t => t.Table + ": " + t.Error))));
            Assert.Equal(2, rep.Tables.Single(t => t.Table == "dbo.Parent").RowsInserted); Assert.Equal(3, rep.Tables.Single(t => t.Table == "dbo.Child").RowsInserted); Assert.Equal(3, rep.Tables.Single(t => t.Table == "dbo.GrandChild").RowsInserted);
            foreach (var t in new[] { "Parent", "Child", "GrandChild" }) Assert.Equal(0, await AcceptanceFixture.Scalar(_f.Cs(_f.Dst), $"SELECT COUNT_BIG(*) FROM dbo.{t}"));       // the dry run rolled everything back
            Assert.Equal(0, await AcceptanceFixture.Scalar(_f.Cs(_f.Dst), "SELECT COUNT_BIG(*) FROM sys.dm_tran_active_transactions t JOIN sys.dm_tran_session_transactions s ON s.transaction_id = t.transaction_id JOIN sys.dm_exec_sessions e ON e.session_id = s.session_id WHERE e.program_name = N'VishAi Migration'"));    // and left no transaction open
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

[Collection("LocalDb")]
public class MigrationDateTimeSelectionTests : IClassFixture<DryRunFixture>
{
    private readonly DryRunFixture _f; public MigrationDateTimeSelectionTests(DryRunFixture f) { _f = f; }

    [LocalDbFact]
    public async Task Selecting_by_a_datetime_column_includes_rows_at_the_exact_maximum_and_picks_up_later_changes()
    {
        const string ddl = "CREATE TABLE dbo.Evt (Id int IDENTITY PRIMARY KEY, Name nvarchar(20) NOT NULL, ModifiedDate datetime NOT NULL DEFAULT GETDATE());";
        await AcceptanceFixture.Exec(_f.Cs(_f.Src), ddl); await AcceptanceFixture.Exec(_f.Cs(_f.Dst), ddl);
        // .393 is stored by datetime as 118/300 s = .3933333...: printed to seven decimals it is a hair below the real value, which used to hide the very row that set the bound
        await AcceptanceFixture.Exec(_f.Cs(_f.Src), "INSERT dbo.Evt (Name, ModifiedDate) VALUES (N'a', '2026-01-01T00:00:00.393'), (N'b', '2026-01-01T00:00:00.393'), (N'c', '2026-01-01T00:00:00.393');");
        var plan = new MigrationPlan { Name = "dt", Mode = "direct", Source = new() { Ref = "x", Database = _f.Src }, Destination = new() { Ref = "y", Database = _f.Dst }, Options = new() { BatchSize = 10, MinBatchSize = 1, MaxBatchSize = 10, WatchDestinationResources = false } };
        plan.Tables.Add(new TablePlan { Table = "dbo.Evt", Strategy = Strategies.Upsert, Mode = Incremental.ModifiedDate, Column = "ModifiedDate", OverlapMinutes = 0 });
        var store = new InMemoryRunStore();
        MigrationContext Ctx() => new() { RunId = Guid.NewGuid(), Source = new("s", new SqlConnectionStringBuilder(_f.Cs(_f.Src))), Destination = new("d", new SqlConnectionStringBuilder(_f.Cs(_f.Dst))), Options = plan.Options, Store = store, Scope = "dt", Delay = (t, ct) => Task.CompletedTask };
        var first = await new MigrationExecutor().RunAsync(plan, Ctx(), null, true, default);
        Assert.Equal("completed", first.State); Assert.Equal(3, first.Tables.Single().RowsInserted);
        await AcceptanceFixture.Exec(_f.Cs(_f.Src), "UPDATE dbo.Evt SET Name = N'changed', ModifiedDate = '2026-01-01T00:00:00.397' WHERE Id = 2; INSERT dbo.Evt (Name, ModifiedDate) VALUES (N'd', '2026-01-01T00:00:00.400');");
        var second = await new MigrationExecutor().RunAsync(plan, Ctx(), null, true, default);
        Assert.Equal("completed", second.State); var t = second.Tables.Single();
        Assert.Equal(2, t.RowsRead); Assert.Equal(1, t.RowsInserted); Assert.Equal(1, t.RowsUpdated);
        Assert.Equal(4, await AcceptanceFixture.Scalar(_f.Cs(_f.Dst), "SELECT COUNT_BIG(*) FROM dbo.Evt")); Assert.True(second.Reconciled);
    }
}
