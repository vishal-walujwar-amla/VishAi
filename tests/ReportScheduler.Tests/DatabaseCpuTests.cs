using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;
using Xunit;

namespace ReportScheduler.Tests;

public sealed class DatabaseCpuTests
{
    private static DatabaseCpuService.Facts F(double? now = 20, double? peak = 30, int running = 0, long runCpu = 0, double? topShare = null, int plans = 1,
        string? wait = null, bool azure = true, double? dbShare = null, int blocked = 0) =>
        new("Shop", azure, now, peak, now, running, runCpu, running > 0 ? "77" : null, running > 0 ? "dbo.GetOrders" : null, running > 0 ? runCpu : null,
            blocked, topShare, topShare is null ? null : "dbo.Search", plans, wait, wait is null ? null : 60, dbShare, now is not null);

    [Fact]
    public void High_cpu_with_a_busy_request_points_at_the_session()
    {
        var v = DbCpuAdvice.Explain(F(now: 92, peak: 98, running: 3, runCpu: 45000, wait: "(running on CPU)"));
        Assert.Equal("crit", v.Level);
        Assert.Contains("session 77", v.Headline);
        Assert.Contains(v.Steps, s => s.Contains("session 77") && s.Contains("Kill"));
        Assert.Contains(v.Facts, f => f.Contains("3 request(s) running now"));
    }

    [Fact]
    public void One_dominant_query_with_two_plans_suggests_plan_forcing()
    {
        var v = DbCpuAdvice.Explain(F(now: 85, peak: 90, topShare: 72, plans: 2));
        Assert.Equal("crit", v.Level);
        Assert.Contains("72%", v.Headline);
        Assert.Contains(v.Steps, s => s.Contains("force the good one"));
        Assert.Contains(v.Steps, s => s.Contains("scale"));   // Azure
    }

    [Fact]
    public void Load_that_has_passed_says_so()
    {
        var v = DbCpuAdvice.Explain(F(now: 85, peak: 95, running: 0, topShare: 10));
        Assert.Contains("load has passed", v.Headline);
        Assert.Contains(v.Facts, f => f.Contains("Nothing is running"));
    }

    [Fact]
    public void Quiet_database_needs_nothing()
    {
        var v = DbCpuAdvice.Explain(F(now: 12, peak: 25));
        Assert.Equal("ok", v.Level);
        Assert.Equal("CPU is fine.", v.Headline);
        Assert.Single(v.Steps);
    }

    [Fact]
    public void Server_cpu_mostly_from_other_databases_is_called_out()
    {
        var v = DbCpuAdvice.Explain(F(now: 90, peak: 95, azure: false, dbShare: 8, wait: "CXPACKET"));
        Assert.Contains(v.Facts, f => f.Contains("8%") && f.Contains("plan cache"));
        Assert.Contains(v.Steps, s => s.Contains("other databases"));
        Assert.Contains(v.Steps, s => s.Contains("MAXDOP"));
    }

    [Fact]
    public void Waits_of_running_requests_are_grouped()
    {
        var running = new DbCpuPart { Data = new ResultSetDto { Columns = new() { "session_id", "wait_type", "wait_ms" },
            Rows = new() { new object?[] { 51, null, 0 }, new object?[] { 52, "LCK_M_X", 4000 }, new object?[] { 53, "LCK_M_X", 1000 } } } };
        var w = DatabaseCpuService.WaitsOfRunning(running);
        Assert.Equal("LCK_M_X", w.Data!.Rows[0][0]);
        Assert.Equal(2, w.Data.Rows[0][1]);
        Assert.Equal(5000L, w.Data.Rows[0][2]);
        Assert.Equal("(running on CPU)", w.Data.Rows[1][0]);
    }

    [Fact]
    public void Facts_read_the_report_columns()
    {
        var rep = new DbCpuReport
        {
            History = new DbCpuPart { Data = new ResultSetDto { Columns = new() { "end_time", "cpu_percent" }, Rows = new() { new object?[] { DateTime.UtcNow.AddMinutes(-1), 40m }, new object?[] { DateTime.UtcNow, 88m } } } },
            Running = new DbCpuPart { Data = new ResultSetDto { Columns = new() { "session_id", "blocking_session_id", "cpu_ms", "object_name", "statement_text", "command" },
                Rows = new() { new object?[] { 61, 0, 9000, null, "SELECT  *\n FROM dbo.Orders", "SELECT" }, new object?[] { 62, 61, 10, null, "UPDATE x", "UPDATE" } } } },
            TopQueries = new DbCpuPart { Data = new ResultSetDto { Columns = new() { "cpu_share_percent", "plan_count", "object_name", "query_text" }, Rows = new() { new object?[] { 55.5m, 3, "dbo.Search", "x" } } } },
        };
        var f = DatabaseCpuService.Facts.From(rep, "Shop", azure: true);
        Assert.Equal(88, f.CpuNow);
        Assert.Equal(64, f.CpuAvg);
        Assert.Equal(2, f.Running);
        Assert.Equal(1, f.Blocked);
        Assert.Equal("61", f.BusiestSession);
        Assert.Equal("SELECT * FROM dbo.Orders", f.BusiestWhat);
        Assert.Equal(55.5, f.TopShare);
        Assert.Equal(3, f.TopPlans);
    }
}

/// <summary>The CPU drill-down queries on a real database: a request burning CPU is found, Query Store and the plan cache list it, Azure texts parse.</summary>
[Collection("LocalDb")]
public sealed class DatabaseCpuLocalDbTests
{
    private static async Task<List<object?[]>> Rows(string cs, string sql, string db)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        cmd.Parameters.Add(new SqlParameter("@db", System.Data.SqlDbType.NVarChar, 128) { Value = db });
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<object?[]>();
        while (await r.ReadAsync()) { var row = new object?[r.FieldCount]; r.GetValues(row); list.Add(row.Select(v => v is DBNull ? null : v).ToArray()); }
        return list;
    }

    private static async Task Exec(string cs, string sql)
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 }; await cmd.ExecuteNonQueryAsync();
    }

    [LocalDbFact]
    public async Task Queries_find_the_busy_request_and_the_top_query()
    {
        var db = "VishAiCpu_" + Guid.NewGuid().ToString("N")[..8];
        var cs = new SqlConnectionStringBuilder(LocalDbAudit.Master) { InitialCatalog = db, ApplicationName = "QA cpu burner" }.ConnectionString;
        try
        {
            await Exec(LocalDbAudit.Master, $"CREATE DATABASE [{db}]; ALTER DATABASE [{db}] SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, INTERVAL_LENGTH_MINUTES = 1);");
            await Exec(cs, "CREATE TABLE dbo.N (I int NOT NULL); INSERT dbo.N SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_objects a CROSS JOIN sys.all_objects b;");

            // A query that keeps a CPU busy for a few seconds, started on its own connection.
            var burn = Task.Run(() => Exec(cs, "SELECT COUNT_BIG(*) FROM dbo.N a CROSS JOIN dbo.N b CROSS JOIN (SELECT TOP (3) I FROM dbo.N) c WHERE (a.I * 7 + b.I) % 13 = 5 OPTION (MAXDOP 1);"));
            List<object?[]> running = new();
            for (var i = 0; i < 40 && running.Count == 0 && !burn.IsCompleted; i++)
            {
                await Task.Delay(250);
                running = await Rows(LocalDbAudit.Master, DatabaseCpuService.RunningSql, db);
            }
            await burn;
            Assert.NotEmpty(running);   // the burner, seen from a master connection filtered to the database

            await Exec(cs, "EXEC sys.sp_query_store_flush_db;");
            var qs = await Rows(cs, DatabaseCpuService.QueryStoreTopSql, db);
            Assert.Contains(qs, r => (r[^1] as string ?? "").Contains("CROSS JOIN dbo.N b"));
            var pc = await Rows(LocalDbAudit.Master, DatabaseCpuService.PlanCacheTopSql, db);
            Assert.Contains(pc, r => (r[^1] as string ?? "").Contains("CROSS JOIN dbo.N b"));
            var share = await Rows(LocalDbAudit.Master, DatabaseCpuService.ShareSql, db);
            Assert.Contains(share, r => string.Equals(r[0] as string, db, StringComparison.OrdinalIgnoreCase));
            var hist = await Rows(LocalDbAudit.Master, DatabaseCpuService.ServerHistorySql, db);
            Assert.NotNull(hist);   // LocalDB may have no ring-buffer rows yet; the query itself must run

            // Azure-only views: parsed, not run (PARSEONLY must be switched off in a separate batch, or it applies to nothing).
            await using var pc2 = new SqlConnection(LocalDbAudit.Master); await pc2.OpenAsync();
            foreach (var sql in new[] { DatabaseCpuService.AzureHistorySql, DatabaseCpuService.AzureMasterHistorySql, DatabaseCpuService.AzureWaitsSql })
            {
                await using (var on = new SqlCommand("SET PARSEONLY ON;\nDECLARE @db nvarchar(128);\n" + sql, pc2)) await on.ExecuteNonQueryAsync();
                await using var off = new SqlCommand("SET PARSEONLY OFF;", pc2); await off.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            await Exec(LocalDbAudit.Master, $"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END");
        }
    }
}
