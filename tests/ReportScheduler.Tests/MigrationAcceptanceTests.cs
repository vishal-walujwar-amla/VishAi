using System.Diagnostics;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Migration;
using Xunit;
using Xunit.Abstractions;

namespace ReportScheduler.Tests;

/// <summary>
/// Ten related tables with identity columns, foreign keys, reference tables, a ModifiedDate, a rowversion, Change Tracking, large JSON and binary values, copied from one SQL Server database to others on LocalDB.
/// Normal test runs use a small data set so the suite stays fast. Set VISHAI_ACCEPTANCE=full to run the full-size data set (more than one million rows in total).
/// </summary>
public sealed class AcceptanceFixture : IAsyncLifetime
{
    public static readonly double Scale = string.Equals(Environment.GetEnvironmentVariable("VISHAI_ACCEPTANCE"), "full", StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.03;
    public string Src { get; } = "VishAiAccSrc_" + Guid.NewGuid().ToString("N")[..8];
    public string DstA { get; } = "VishAiAccA_" + Guid.NewGuid().ToString("N")[..8];
    public string DstB { get; } = "VishAiAccB_" + Guid.NewGuid().ToString("N")[..8];
    public string DstC { get; } = "VishAiAccC_" + Guid.NewGuid().ToString("N")[..8];
    public string Cs(string db) => LocalDbAudit.Master + ";Initial Catalog=" + db;

    public int Customers => Math.Max(300, (int)(100_000 * Scale));
    public int Addresses => Math.Max(450, (int)(150_000 * Scale));
    public int Products => Math.Max(200, (int)(50_000 * Scale));
    public int Orders => Math.Max(600, (int)(200_000 * Scale));
    public int Lines => Math.Max(1200, (int)(400_000 * Scale));
    public int Payments => Math.Max(300, (int)(100_000 * Scale));
    public int Audits => Math.Max(150, (int)(50_000 * Scale));

    public static async Task Exec(string cs, string sql, int timeout = 1800)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = timeout }; await cmd.ExecuteNonQueryAsync();
    }
    public static async Task<long> Scalar(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 1800 }; var v = await cmd.ExecuteScalarAsync(); return v is null or DBNull ? 0 : Convert.ToInt64(v);
    }

    public static string Ddl(bool renamedAudit) => $"""
        CREATE TABLE dbo.RefCountry (CountryId int NOT NULL PRIMARY KEY, Name nvarchar(100) NOT NULL);
        CREATE TABLE dbo.RefStatus (StatusId smallint NOT NULL PRIMARY KEY, Name nvarchar(50) NOT NULL);
        CREATE TABLE dbo.RefCategory (CategoryId int IDENTITY(1,1) PRIMARY KEY, Code nvarchar(20) NOT NULL, Name nvarchar(100) NOT NULL, CONSTRAINT UQ_RefCategory_Code UNIQUE (Code));
        CREATE TABLE dbo.Customer (CustomerId int IDENTITY(1,1) PRIMARY KEY, Email nvarchar(200) NOT NULL, Name nvarchar(100) NOT NULL, CountryId int NOT NULL REFERENCES dbo.RefCountry (CountryId), StatusId smallint NOT NULL REFERENCES dbo.RefStatus (StatusId), Profile nvarchar(max) NULL, ModifiedDate datetime2(3) NOT NULL, RowVer rowversion);
        CREATE TABLE dbo.Product (ProductId int IDENTITY(1,1) PRIMARY KEY, Sku nvarchar(40) NOT NULL, Name nvarchar(100) NOT NULL, CategoryId int NOT NULL REFERENCES dbo.RefCategory (CategoryId), Price decimal(18,2) NOT NULL, Attributes nvarchar(max) NULL, ModifiedDate datetime2(3) NOT NULL, CONSTRAINT UQ_Product_Sku UNIQUE (Sku));
        CREATE TABLE dbo.Address (AddressId bigint IDENTITY(1,1) PRIMARY KEY, CustomerId int NOT NULL REFERENCES dbo.Customer (CustomerId), Line nvarchar(200) NULL, City nvarchar(100) NULL, CountryId int NOT NULL REFERENCES dbo.RefCountry (CountryId), ModifiedDate datetime2(3) NOT NULL);
        CREATE TABLE dbo.Orders (OrderId bigint IDENTITY(1,1) PRIMARY KEY, CustomerId int NOT NULL REFERENCES dbo.Customer (CustomerId), StatusId smallint NOT NULL REFERENCES dbo.RefStatus (StatusId), OrderDate datetime2(3) NOT NULL, Total decimal(18,2) NOT NULL, ModifiedDate datetime2(3) NOT NULL);
        CREATE TABLE dbo.OrderLine (OrderLineId bigint IDENTITY(1,1) PRIMARY KEY, OrderId bigint NOT NULL REFERENCES dbo.Orders (OrderId), ProductId int NOT NULL REFERENCES dbo.Product (ProductId), Qty int NOT NULL, UnitPrice decimal(18,2) NOT NULL, Notes nvarchar(500) NULL);
        CREATE TABLE dbo.Payment (PaymentId bigint IDENTITY(1,1) PRIMARY KEY, OrderId bigint NOT NULL REFERENCES dbo.Orders (OrderId), Amount decimal(18,2) NOT NULL, Method nvarchar(20) NOT NULL, Ref uniqueidentifier NOT NULL, Raw varbinary(max) NULL, ModifiedDate datetime2(3) NOT NULL);
        CREATE TABLE dbo.{(renamedAudit ? "AuditEvents" : "AuditEvent")} (EventId bigint IDENTITY(1,1) PRIMARY KEY, CustomerId int NULL REFERENCES dbo.Customer (CustomerId), EventType nvarchar(40) NOT NULL, {(renamedAudit ? "PayloadJson" : "Payload")} nvarchar(max) NULL, CreatedAt datetime2(3) NOT NULL);
        """;

    private static string Numbers(long n) => $";WITH n AS (SELECT TOP ({n}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b CROSS JOIN sys.all_columns c) ";

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        foreach (var db in new[] { Src, DstA, DstB, DstC }) { await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}]; ALTER DATABASE [{db}] SET RECOVERY SIMPLE;"); }
        await Exec(Cs(Src), Ddl(false)); foreach (var db in new[] { DstA, DstB }) await Exec(Cs(db), Ddl(true)); await Exec(Cs(DstC), Ddl(false));
        var s = Cs(Src); int c = Customers, p = Products, o = Orders;
        await Exec(s, Numbers(250) + "INSERT dbo.RefCountry SELECT i, CONCAT(N'Country ', i) FROM n;");
        await Exec(s, Numbers(12) + "INSERT dbo.RefStatus SELECT i, CONCAT(N'Status ', i) FROM n;");
        await Exec(s, Numbers(200) + "INSERT dbo.RefCategory (Code, Name) SELECT CONCAT(N'CAT', RIGHT(CONCAT('0000', i), 4)), CONCAT(N'Category ', i) FROM n;");
        // the first 20 customers carry a 1 MB JSON value, the rest a small one with Unicode and quotes
        await Exec(s, Numbers(c) + $"INSERT dbo.Customer (Email, Name, CountryId, StatusId, Profile, ModifiedDate) SELECT CONCAT(N'user', i, N'@example.com'), CONCAT(N'Name ', i), ((i-1) % 250) + 1, ((i-1) % 12) + 1, " +
            "CASE WHEN i <= 20 THEN CONCAT(N'{\"id\":', i, N',\"blob\":\"', REPLICATE(CAST(N'ÅÄö€' AS nvarchar(max)), 125000), N'\"}') ELSE CONCAT(N'{\"id\":', i, N',\"tags\":[\"a\",\"b\"],\"note\":\"', REPLICATE(N'lorem ipsum ', 12), N'\",\"unicode\":\"日本語 ✓ ''quoted''\"}') END, DATEADD(SECOND, i, '2024-01-01') FROM n;");
        await Exec(s, Numbers(p) + "INSERT dbo.Product (Sku, Name, CategoryId, Price, Attributes, ModifiedDate) SELECT CONCAT(N'SKU-', RIGHT(CONCAT('000000', i), 6)), CONCAT(N'Product ', i), ((i-1) % 200) + 1, CAST((i % 1000) + 0.99 AS decimal(18,2)), CONCAT(N'{\"sku\":', i, N',\"w\":', i % 50, N'}'), DATEADD(SECOND, i, '2024-01-01') FROM n;");
        await Exec(s, "INSERT dbo.Product (Sku, Name, CategoryId, Price, Attributes, ModifiedDate) VALUES (N'DEL-1', N'Doomed 1', 1, 1.00, NULL, '2024-01-01'), (N'DEL-2', N'Doomed 2', 1, 1.00, NULL, '2024-01-01'), (N'DEL-3', N'Doomed 3', 1, 1.00, NULL, '2024-01-01'), (N'DEL-4', N'Doomed 4', 1, 1.00, NULL, '2024-01-01'), (N'DEL-5', N'Doomed 5', 1, 1.00, NULL, '2024-01-01');");
        await Exec(s, Numbers(Addresses) + $"INSERT dbo.Address (CustomerId, Line, City, CountryId, ModifiedDate) SELECT ((i-1) % {c}) + 1, CONCAT(i, N' Main Street'), CONCAT(N'City ', i % 97), ((i-1) % 250) + 1, DATEADD(SECOND, i, '2024-01-01') FROM n;");
        await Exec(s, Numbers(o) + $"INSERT dbo.Orders (CustomerId, StatusId, OrderDate, Total, ModifiedDate) SELECT ((i-1) % {c}) + 1, ((i-1) % 12) + 1, DATEADD(MINUTE, i, '2024-01-01'), CAST((i % 500) + 0.5 AS decimal(18,2)), DATEADD(SECOND, i, '2024-01-01') FROM n;");
        await Exec(s, Numbers(Lines) + $"INSERT dbo.OrderLine (OrderId, ProductId, Qty, UnitPrice, Notes) SELECT ((i-1) % {o}) + 1, ((i*7) % {p}) + 1, (i % 5) + 1, CAST((i % 300) + 0.25 AS decimal(18,2)), CASE WHEN i % 10 = 0 THEN NULL ELSE CONCAT(N'note ', i) END FROM n;");
        await Exec(s, Numbers(Payments) + $"INSERT dbo.Payment (OrderId, Amount, Method, Ref, Raw, ModifiedDate) SELECT ((i-1) % {o}) + 1, CAST((i % 400) + 0.1 AS decimal(18,2)), CASE i % 3 WHEN 0 THEN N'card' WHEN 1 THEN N'cash' ELSE N'wire' END, NEWID(), CASE WHEN i % 7 = 0 THEN NULL ELSE CAST(i AS varbinary(8)) END, DATEADD(SECOND, i, '2024-01-01') FROM n;");
        await Exec(s, Numbers(Audits) + $"INSERT dbo.AuditEvent (CustomerId, EventType, Payload, CreatedAt) SELECT CASE WHEN i % 5 = 0 THEN NULL ELSE ((i-1) % {c}) + 1 END, N'login', CONCAT(N'{{\"n\":', i, N',\"ok\":true}}'), DATEADD(SECOND, i, '2024-01-01') FROM n;");
        await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{Src}] SET CHANGE_TRACKING = ON (CHANGE_RETENTION = 7 DAYS, AUTO_CLEANUP = ON);");
        await Exec(s, "ALTER TABLE dbo.Product ENABLE CHANGE_TRACKING WITH (TRACK_COLUMNS_UPDATED = OFF);");
        // the destinations already hold categories under different ids, so remapping has something to prove
        var junk = "INSERT dbo.RefCategory (Code, Name) VALUES (N'JUNK1', N'x'), (N'JUNK2', N'x'), (N'CAT0010', N'old name'), (N'CAT0009', N'old name'), (N'JUNK3', N'x');";
        await Exec(Cs(DstA), junk); await Exec(Cs(DstB), junk);
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        foreach (var db in new[] { Src, DstA, DstB, DstC }) try { await Exec(LocalDbAudit.Master, $"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}];", 120); } catch { /* best effort */ }
    }
}

[Collection("LocalDb")]
public class MigrationAcceptanceTests : IClassFixture<AcceptanceFixture>
{
    private readonly AcceptanceFixture _f; private readonly ITestOutputHelper _out;
    public MigrationAcceptanceTests(AcceptanceFixture f, ITestOutputHelper o) { _f = f; _out = o; }

    private static ResolvedEndpoint Ep(string cs) => new("local", new SqlConnectionStringBuilder(cs));

    private static TablePlan T(string table, string strategy = Strategies.Insert, string identity = IdentityModes.Preserve, string mode = Incremental.Full, string? column = null, string[]? natural = null, string? dest = null, bool deletes = false) =>
        new() { Table = table, Strategy = strategy, Identity = identity, Mode = mode, Column = column, NaturalKey = natural ?? Array.Empty<string>(), DestTable = dest, ApplyDeletes = deletes };

    private static ColumnMap M(string s, string? d = null) => new() { Source = s, Dest = d ?? s };

    private MigrationPlan Plan(string name, string mode, string src, string dst, bool incremental, int batch = 5000)
    {
        var inc = incremental;
        var audit = T("dbo.AuditEvent", dest: "dbo.AuditEvents");
        audit.Columns = new() { M("EventId"), M("CustomerId"), M("EventType"), M("Payload", "PayloadJson"), M("CreatedAt") };
        var p = new MigrationPlan { Name = name, Mode = mode, Source = new() { Ref = "x", Database = src }, Destination = new() { Ref = "y", Database = dst }, Options = new() { BatchSize = batch, MinBatchSize = 200, MaxBatchSize = 100_000, MaxParallelTables = 3, WatchDestinationResources = false, Adaptive = true } };
        p.Tables.AddRange(new[]
        {
            T("dbo.RefCountry"), T("dbo.RefStatus"),
            T("dbo.RefCategory", Strategies.Upsert, IdentityModes.Remap, natural: new[] { "Code" }),
            T("dbo.Customer", inc ? Strategies.Upsert : Strategies.Insert, mode: inc ? Incremental.RowVersion : Incremental.Full, column: inc ? "RowVer" : null),
            T("dbo.Product", Strategies.Upsert, mode: inc ? Incremental.ChangeTracking : Incremental.Full, deletes: inc),
            T("dbo.Address"),
            T("dbo.Orders", inc ? Strategies.Upsert : Strategies.Insert, mode: inc ? Incremental.ModifiedDate : Incremental.Full, column: inc ? "ModifiedDate" : null),
            T("dbo.OrderLine", mode: inc ? Incremental.PkRange : Incremental.Full, column: inc ? "OrderLineId" : null),
            T("dbo.Payment"), audit
        });
        return p;
    }

    private (MigrationContext X, MigrationPlan P) Ctx(MigrationPlan plan, InMemoryRunStore store, Guid run, TestFaults? faults = null, bool dryRun = false, bool deletes = false) =>
        (new MigrationContext { RunId = run, Source = Ep(_f.Cs(plan.Source.Database!)), Destination = Ep(_f.Cs(plan.Destination.Database!)), Options = plan.Options, Store = store, Scope = plan.Scope(), DryRun = dryRun, AllowDeletes = deletes, Faults = faults, Delay = (t, ct) => Task.CompletedTask }, plan);

    private async Task<long> Count(string db, string table) => await AcceptanceFixture.Scalar(_f.Cs(db), $"SELECT COUNT_BIG(*) FROM {table}");

    private async Task<long> SourceTotal() { long n = 0; foreach (var t in new[] { "RefCountry", "RefStatus", "RefCategory", "Customer", "Product", "Address", "Orders", "OrderLine", "Payment", "AuditEvent" }) n += await Count(_f.Src, "dbo." + t); return n; }

    [LocalDbFact]
    public async Task Direct_transfer_survives_a_transient_failure_and_a_crash_then_incremental_runs_carry_only_the_changes()
    {
        var sw = Stopwatch.StartNew(); var store = new InMemoryRunStore(); var run = Guid.NewGuid();
        _out.WriteLine($"scale {AcceptanceFixture.Scale}, source rows {await SourceTotal():N0}");
        if (AcceptanceFixture.Scale >= 1.0) Assert.True(await SourceTotal() >= 1_000_000, "the full-size data set must hold at least one million rows");

        // ---- 1. first load, with a transient failure on the 2nd batch of Orders and a crash right after OrderLine's 3rd batch committed
        var plan = Plan("acceptance-direct", ExecModes.Direct, _f.Src, _f.DstA, incremental: true, batch: Math.Max(1000, _f.Lines / 12));
        var faults = new TestFaults
        {
            Before = (t, b, a) => t == "dbo.Orders" && b == 2 && a == 1 ? new IOException("injected transient network failure") : null,
            After = (t, b) => t == "dbo.OrderLine" && b == 3 ? new InjectedCrash("process died after the commit, before the checkpoint was saved") : null
        };
        var (x, _) = Ctx(plan, store, run, faults);
        var exec = new MigrationExecutor();
        await Assert.ThrowsAsync<InjectedCrash>(() => exec.RunAsync(plan, x, null, reconcile: true, default));
        Assert.True(faults.Injected >= 2);
        var half = await Count(_f.DstA, "dbo.OrderLine");
        Assert.True(half >= 3L * (long)Math.Max(1000, _f.Lines / 12) && half < _f.Lines, $"OrderLine was part-way when the process died ({half:N0} of {_f.Lines:N0})");
        var cp = await store.GetTableAsync(run, "dbo.OrderLine", default);
        Assert.Equal(2, cp.Batches);                                                         // batch 3 was committed on the destination but its checkpoint was never saved

        // ---- 2. restart the same run: finished tables are skipped, OrderLine resumes and re-applies batch 3 without duplicating it
        faults.After = null; faults.Before = null;
        var report = await exec.RunAsync(plan, x, null, reconcile: true, default);
        _out.WriteLine(string.Join("\n", report.Tables.Select(t => $"{t.Table}: read {t.RowsRead:N0} ins {t.RowsInserted:N0} upd {t.RowsUpdated:N0} skip {t.RowsSkipped:N0} batches {t.Batches} retries {t.Retries} final batch {t.FinalBatchSize}")));
        Assert.Equal("completed", report.State);
        Assert.All(report.Tables, t => Assert.Equal("done", t.State));
        var line = report.Tables.Single(t => t.Table == "dbo.OrderLine");
        Assert.True(line.RowsSkipped > 0, "the batch that was committed before the crash was found already present and skipped");
        Assert.True(report.Tables.Single(t => t.Table == "dbo.Orders").Retries >= 1, "the transient failure was retried");
        Assert.True(store.Logs.Any(l => l.Contains("temporary error") && l.Contains("idempotent")));

        // ---- 3. what arrived: counts, mapping, identity, dependency order (the foreign keys were enforced, never disabled), no duplicates
        foreach (var t in new[] { "RefCountry", "RefStatus", "Customer", "Address", "Orders", "OrderLine", "Payment" }) Assert.Equal(await Count(_f.Src, "dbo." + t), await Count(_f.DstA, "dbo." + t));
        Assert.Equal(await Count(_f.Src, "dbo.AuditEvent"), await Count(_f.DstA, "dbo.AuditEvents"));         // renamed table
        Assert.Equal(await Count(_f.Src, "dbo.Product"), await Count(_f.DstA, "dbo.Product"));
        Assert.Equal(await AcceptanceFixture.Scalar(_f.Cs(_f.Src), "SELECT SUM(CAST(OrderId AS decimal(38,0)) * 31 + CAST(CustomerId AS decimal(38,0))) FROM dbo.Orders"), await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT SUM(CAST(OrderId AS decimal(38,0)) * 31 + CAST(CustomerId AS decimal(38,0))) FROM dbo.Orders"));   // ids preserved
        Assert.Equal(0, await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT COUNT_BIG(*) FROM (SELECT OrderLineId FROM dbo.OrderLine GROUP BY OrderLineId HAVING COUNT(*) > 1) d"));
        Assert.Equal(0, await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT COUNT_BIG(*) FROM (SELECT Code FROM dbo.RefCategory GROUP BY Code HAVING COUNT(*) > 1) d"));
        Assert.Equal(await AcceptanceFixture.Scalar(_f.Cs(_f.Src), "SELECT MAX(LEN(Profile)) FROM dbo.Customer"), await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT MAX(LEN(Profile)) FROM dbo.Customer"));          // the 1 MB JSON arrived whole
        Assert.Equal(1, await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT COUNT_BIG(*) FROM dbo.Customer WHERE Profile LIKE N'%日本語 ✓ ''quoted''%' AND CustomerId = 21"));
        // remapped ids: the destination's category ids differ from the source's, and every product still points at the category with the same code
        Assert.NotEqual(await AcceptanceFixture.Scalar(_f.Cs(_f.Src), "SELECT SUM(CAST(CategoryId AS bigint)) FROM dbo.RefCategory"), await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT SUM(CAST(CategoryId AS bigint)) FROM dbo.RefCategory WHERE Code LIKE N'CAT%'"));
        await using (var sc = new SqlConnection(_f.Cs(_f.Src))) await using (var dc = new SqlConnection(_f.Cs(_f.DstA)))
        {
            await sc.OpenAsync(); await dc.OpenAsync();
            var srcMap = new Dictionary<string, string>(); var dstMap = new Dictionary<string, string>();
            await using (var r = await new SqlCommand("SELECT p.Sku, c.Code FROM dbo.Product p JOIN dbo.RefCategory c ON c.CategoryId = p.CategoryId", sc).ExecuteReaderAsync()) while (await r.ReadAsync()) srcMap[r.GetString(0)] = r.GetString(1);
            await using (var r = await new SqlCommand("SELECT p.Sku, c.Code FROM dbo.Product p JOIN dbo.RefCategory c ON c.CategoryId = p.CategoryId", dc).ExecuteReaderAsync()) while (await r.ReadAsync()) dstMap[r.GetString(0)] = r.GetString(1);
            Assert.Equal(srcMap.Count, dstMap.Count); Assert.All(srcMap, kv => Assert.Equal(kv.Value, dstMap[kv.Key]));
        }
        Assert.Equal("Category 10", await Name(_f.DstA, "CAT0010"));                          // an existing destination row was updated, not duplicated

        // ---- 4. reconciliation: scoped row counts and primary-key plus column-level hashes matched
        Assert.True(report.Reconcile.Count == 10 && report.Reconcile.All(r => r.Ok), string.Join("; ", report.Reconcile.Where(r => !r.Ok).Select(r => $"{r.Table}: missing {r.MissingOnDestination}, different {r.Different}, {r.Error}")));
        Assert.All(report.Reconcile, r => Assert.Equal(r.SourceRowsInScope, r.DestinationMatched));
        _out.WriteLine($"first load done in {sw.Elapsed.TotalSeconds:0} s");

        // ---- 5. changes on the source since the first load
        var s = _f.Cs(_f.Src);
        await AcceptanceFixture.Exec(s, "UPDATE TOP (1000) dbo.Orders SET Total = Total + 1, ModifiedDate = SYSDATETIME() WHERE OrderId % 3 = 0;");
        await AcceptanceFixture.Exec(s, $"INSERT dbo.Orders (CustomerId, StatusId, OrderDate, Total, ModifiedDate) SELECT TOP (500) ((OrderId - 1) % {_f.Customers}) + 1, 1, SYSDATETIME(), 9.99, SYSDATETIME() FROM dbo.Orders ORDER BY OrderId;");
        await AcceptanceFixture.Exec(s, $"INSERT dbo.OrderLine (OrderId, ProductId, Qty, UnitPrice, Notes) SELECT TOP (100) (SELECT MAX(OrderId) FROM dbo.Orders) - (ROW_NUMBER() OVER (ORDER BY OrderLineId)) + 1, 1, 1, 1.00, N'late line' FROM dbo.OrderLine;");
        await AcceptanceFixture.Exec(s, "UPDATE TOP (100) dbo.Customer SET Name = Name + N' (renamed)' WHERE CustomerId > 50;");
        await AcceptanceFixture.Exec(s, "UPDATE TOP (10) dbo.Product SET Price = Price + 5 WHERE Sku LIKE N'SKU-%'; INSERT dbo.Product (Sku, Name, CategoryId, Price, Attributes, ModifiedDate) VALUES (N'NEW-1', N'n1', 2, 1, NULL, SYSDATETIME()), (N'NEW-2', N'n2', 3, 2, NULL, SYSDATETIME()), (N'NEW-3', N'n3', 4, 3, NULL, SYSDATETIME()); DELETE dbo.Product WHERE Sku LIKE N'DEL-%';");

        // ---- 6. incremental run: each table selects its changes the way the plan says, and deletes are carried over only because the run authorises them
        var run2 = Guid.NewGuid(); var (x2, _) = Ctx(plan, store, run2, null, false, deletes: true);
        var inc = await exec.RunAsync(plan, x2, null, true, default);
        _out.WriteLine(string.Join("\n", inc.Tables.Select(t => $"{t.Table}: read {t.RowsRead:N0} ins {t.RowsInserted:N0} upd {t.RowsUpdated:N0} del {t.RowsDeleted:N0} skip {t.RowsSkipped:N0}")));
        Assert.Equal("completed", inc.State);
        T2 Row(string t) { var o = inc.Tables.Single(r => r.Table == t); return new T2(o.RowsRead, o.RowsInserted, o.RowsUpdated, o.RowsDeleted, o.RowsSkipped); }
        Assert.Equal(100, Row("dbo.Customer").Read);  Assert.Equal(100, Row("dbo.Customer").Upd);                    // rowversion: exactly the changed rows
        Assert.Equal(13, Row("dbo.Product").Read);    Assert.Equal(3, Row("dbo.Product").Ins); Assert.Equal(10, Row("dbo.Product").Upd); Assert.Equal(5, Row("dbo.Product").Del);   // change tracking: inserts, updates and the 5 deletes
        Assert.Equal(500, Row("dbo.Orders").Ins);     Assert.Equal(1000, Row("dbo.Orders").Upd); Assert.True(Row("dbo.Orders").Read >= 1500 && Row("dbo.Orders").Read < _f.Orders / 2);    // modified date, with a few minutes of overlap
        Assert.Equal(100, Row("dbo.OrderLine").Ins);  Assert.True(Row("dbo.OrderLine").Read <= 101);                 // key range from the saved point
        Assert.Equal(0, Row("dbo.Address").Ins);      Assert.Equal(_f.Addresses, Row("dbo.Address").Read);            // a table with no change tracking is read whole and finds nothing new
        Assert.True(inc.Reconcile.All(r => r.Ok), string.Join("; ", inc.Reconcile.Where(r => !r.Ok).Select(r => $"{r.Table}: missing {r.MissingOnDestination}, different {r.Different}, {r.Error}")));
        Assert.Equal(await Count(_f.Src, "dbo.Product"), await Count(_f.DstA, "dbo.Product"));
        Assert.Equal(0, await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT COUNT_BIG(*) FROM dbo.Product WHERE Sku LIKE N'DEL-%'"));
        Assert.Equal(await AcceptanceFixture.Scalar(s, "SELECT SUM(Total) FROM dbo.Orders"), await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT SUM(Total) FROM dbo.Orders"));
        Assert.Equal(await Count(_f.Src, "dbo.Orders"), await Count(_f.DstA, "dbo.Orders"));

        // ---- 7. running the same incremental plan again is a no-op (idempotent), and a dry run changes nothing
        var again = await exec.RunAsync(plan, Ctx(plan, store, Guid.NewGuid(), null, false, true).X, null, false, default);
        Assert.Equal(0, again.TotalInserted); Assert.Equal(0, again.TotalDeleted); Assert.Equal(0, again.TotalUpdated);
        await AcceptanceFixture.Exec(s, "UPDATE TOP (50) dbo.Orders SET Total = Total + 1, ModifiedDate = SYSDATETIME();");
        var before = await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT SUM(Total) FROM dbo.Orders");
        var dry = await exec.RunAsync(plan, Ctx(plan, store, Guid.NewGuid(), null, true, true).X, null, false, default);
        Assert.Equal("completed", dry.State); Assert.Equal(50, dry.Tables.Single(t => t.Table == "dbo.Orders").RowsUpdated);       // it says what it would do ...
        Assert.Equal(before, await AcceptanceFixture.Scalar(_f.Cs(_f.DstA), "SELECT SUM(Total) FROM dbo.Orders"));                // ... and does not do it
        _out.WriteLine($"direct scenario done in {sw.Elapsed.TotalSeconds:0} s");
    }

    private sealed record T2(long Read, long Ins, long Upd, long Del, long Skip);
    private async Task<string> Name(string db, string code) { await using var c = new SqlConnection(_f.Cs(db)); await c.OpenAsync(); await using var cmd = new SqlCommand("SELECT Name FROM dbo.RefCategory WHERE Code = @c", c); cmd.Parameters.AddWithValue("@c", code); return (string)(await cmd.ExecuteScalarAsync())!; }

    [LocalDbFact]
    public async Task Generated_scripts_carry_every_row_run_again_without_duplicates_and_reconcile()
    {
        var sw = Stopwatch.StartNew(); var store = new InMemoryRunStore(); var run = Guid.NewGuid();
        var dir = Path.Combine(Path.GetTempPath(), "vishai-acc-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var plan = Plan("acceptance-script", ExecModes.Script, _f.Src, _f.DstB, incremental: false, batch: Math.Max(1000, _f.Lines / 8));
            plan.Options.ScriptRowsPerStatement = 500;
            var (x, _) = Ctx(plan, store, run);
            var report = await new MigrationExecutor().RunAsync(plan, x, dir, false, default);
            Assert.Equal("completed", report.State);
            var manifest = ScriptManifest.FromJson(await File.ReadAllTextAsync(Path.Combine(dir, "manifest.json")))!;
            Assert.Equal(await SourceTotal(), manifest.TotalRows);                           // the manifest's expected rows equal the source
            Assert.True(manifest.TotalFiles >= 10); Assert.All(manifest.Tables.SelectMany(t => t.Files), f => { Assert.Equal(64, f.Sha256.Length); Assert.True(f.Rows > 0 && f.Bytes > 0); });
            Assert.Equal(1, manifest.Tables.Count(t => t.Table == "dbo.AuditEvent" && t.DestTable == "dbo.AuditEvents"));
            var order = manifest.Tables.OrderBy(t => t.Order).Select(t => t.Table).ToList();
            Assert.True(order.IndexOf("dbo.Customer") < order.IndexOf("dbo.Orders") && order.IndexOf("dbo.Orders") < order.IndexOf("dbo.OrderLine") && order.IndexOf("dbo.RefCategory") < order.IndexOf("dbo.Product"));
            Assert.True(File.Exists(Path.Combine(dir, "run-all.sqlcmd")) && File.Exists(Path.Combine(dir, "verify.sql")) && File.Exists(Path.Combine(dir, "README.txt")));
            var runAll = await File.ReadAllTextAsync(Path.Combine(dir, "run-all.sqlcmd")); Assert.Contains(":on error exit", runAll); Assert.Contains(":r ", runAll);
            Assert.Equal(0, await AcceptanceFixture.Scalar(_f.Cs(_f.DstB), "SELECT COUNT_BIG(*) FROM dbo.Orders"));        // generating wrote nothing to the destination
            var first = await File.ReadAllTextAsync(Path.Combine(dir, manifest.Tables[0].Files[0].Name));
            Assert.DoesNotContain("Password", first, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("User ID", first, StringComparison.OrdinalIgnoreCase);
            _out.WriteLine($"{manifest.TotalFiles} files, {manifest.TotalRows:N0} rows, {Directory.GetFiles(dir).Sum(f => new FileInfo(f).Length) / 1048576.0:0} MB, generated in {sw.Elapsed.TotalSeconds:0} s");

            // a person runs the package by hand: each file, in order, as one batch (what sqlcmd does after :r and GO)
            foreach (var f in manifest.Tables.OrderBy(t => t.Order).SelectMany(t => t.Files)) await AcceptanceFixture.Exec(_f.Cs(_f.DstB), await File.ReadAllTextAsync(Path.Combine(dir, f.Name)));
            foreach (var t in new[] { "RefCountry", "RefStatus", "Customer", "Product", "Address", "Orders", "OrderLine", "Payment" }) Assert.Equal(await Count(_f.Src, "dbo." + t), await Count(_f.DstB, "dbo." + t));
            Assert.Equal(await Count(_f.Src, "dbo.AuditEvent"), await Count(_f.DstB, "dbo.AuditEvents"));
            // the whole package again: nothing is duplicated
            foreach (var f in manifest.Tables.OrderBy(t => t.Order).SelectMany(t => t.Files)) await AcceptanceFixture.Exec(_f.Cs(_f.DstB), await File.ReadAllTextAsync(Path.Combine(dir, f.Name)));
            foreach (var t in new[] { "Customer", "Orders", "OrderLine", "Payment" }) Assert.Equal(await Count(_f.Src, "dbo." + t), await Count(_f.DstB, "dbo." + t));
            Assert.Equal(await Count(_f.Src, "dbo.RefCategory") + 3, await Count(_f.DstB, "dbo.RefCategory"));        // the 200 source categories plus the 3 junk rows that were already there; the 2 that shared a code were matched, not duplicated
            Assert.Equal(0, await AcceptanceFixture.Scalar(_f.Cs(_f.DstB), "SELECT COUNT_BIG(*) FROM (SELECT Code FROM dbo.RefCategory GROUP BY Code HAVING COUNT(*) > 1) d"));

            // column-level proof on the migrated copy
            var jobs = await Jobs(plan, _f.Src, _f.DstB);
            foreach (var j in jobs)
            {
                var r = await Reconciler.RunAsync(j, x, null, null, default);
                Assert.True(r.Ok, $"{r.Table}: missing {r.MissingOnDestination}, different {r.Different}, duplicates {r.DestinationDuplicates}, {r.Error}");
                Assert.Equal(await Count(_f.Src, j.Src.Full), r.DestinationMatched);
            }
            // tampering is caught before anything runs
            var victim = Path.Combine(dir, manifest.Tables[2].Files[0].Name); await File.AppendAllTextAsync(victim, "\n-- tampered");
            var problems = await new ScriptExecutor(x, dir).VerifyFilesAsync(manifest, default); Assert.Contains(problems, p => p.Contains("changed after"));
            _out.WriteLine($"script scenario done in {sw.Elapsed.TotalSeconds:0} s");
        }
        finally { try { Directory.Delete(dir, true); } catch { /* temp folder */ } }
    }

    private async Task<List<TableJob>> Jobs(MigrationPlan plan, string srcDb, string dstDb)
    {
        await using var sc = new SqlConnection(_f.Cs(srcDb)); await using var dc = new SqlConnection(_f.Cs(dstDb)); await sc.OpenAsync(); await dc.OpenAsync();
        var s = await SchemaSnapshot.ReadAsync(sc, false, default); var d = await SchemaSnapshot.ReadAsync(dc, false, default);
        var by = plan.Tables.ToDictionary(t => s.Find(t.Table)!.Full, StringComparer.OrdinalIgnoreCase);
        return plan.Tables.Select(t => { var r = JobBuilder.Build(t, s, d, by); Assert.True(r.Job is not null, r.Error); return r.Job!; }).ToList();
    }

    [LocalDbFact]
    public async Task Hybrid_mode_runs_the_audited_scripts_resumes_after_a_failure_and_the_other_direction_works_too()
    {
        var store = new InMemoryRunStore(); var run = Guid.NewGuid(); var dir = Path.Combine(Path.GetTempPath(), "vishai-hyb-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // the destination of the first scenario is now a full copy: copy it onward to a third database (the other direction: destination -> a fresh database), as a hybrid run
            var plan = Plan("acceptance-hybrid", ExecModes.Hybrid, _f.Src, _f.DstC, incremental: false, batch: Math.Max(500, _f.Orders / 10));
            plan.Tables.RemoveAll(t => t.Table is "dbo.AuditEvent");                           // the third database has the original audit table name; keep this run simple
            foreach (var t in plan.Tables) t.Strategy = t.Strategy == Strategies.Upsert ? Strategies.Insert : t.Strategy;
            plan.Tables.First(t => t.Table == "dbo.RefCategory").Strategy = Strategies.Upsert;
            var faults = new TestFaults { Before = null, After = (t, b) => t == "dbo.Orders" && b == 2 ? new InjectedCrash("died while executing the package") : null };
            var (x, _) = Ctx(plan, store, run, faults);
            var exec = new MigrationExecutor();
            await Assert.ThrowsAsync<InjectedCrash>(() => exec.RunAsync(plan, x, dir, true, default));
            Assert.True(File.Exists(Path.Combine(dir, "manifest.json")));
            faults.After = null;
            var report = await exec.RunAsync(plan, x, dir, true, default);                // resumes with the same package, after the last finished file
            Assert.Equal("completed", report.State); Assert.True(report.Reconcile.All(r => r.Ok), string.Join("; ", report.Reconcile.Where(r => !r.Ok).Select(r => r.Table + ": " + r.Error)));
            foreach (var t in new[] { "Customer", "Orders", "OrderLine", "Payment", "Product" }) Assert.Equal(await Count(_f.Src, "dbo." + t), await Count(_f.DstC, "dbo." + t));
            Assert.True(report.Tables.Single(t => t.Table == "dbo.Orders").Batches > 2);

            // a dry run of the same package against another empty database rolls everything back
            var plan2 = Plan("acceptance-dry", ExecModes.Hybrid, _f.Src, _f.DstC, incremental: false);
            plan2.Tables.RemoveAll(t => t.Table is "dbo.AuditEvent" or "dbo.Payment" or "dbo.Address");
            foreach (var t in plan2.Tables) t.Strategy = Strategies.Upsert;
            await AcceptanceFixture.Exec(_f.Cs(_f.DstC), "UPDATE TOP (5) dbo.Customer SET Name = N'changed on the destination';");
            var dry = await exec.RunAsync(plan2, Ctx(plan2, store, Guid.NewGuid(), null, dryRun: true).X, Path.Combine(dir, "dry"), false, default);
            Assert.Equal("completed", dry.State); Assert.Equal(5, dry.Tables.Single(t => t.Table == "dbo.Customer").RowsUpdated);
            Assert.Equal(5, await AcceptanceFixture.Scalar(_f.Cs(_f.DstC), "SELECT COUNT_BIG(*) FROM dbo.Customer WHERE Name = N'changed on the destination'"));         // still changed: the dry run rolled back
        }
        finally { try { Directory.Delete(dir, true); } catch { /* temp folder */ } }
    }
}
