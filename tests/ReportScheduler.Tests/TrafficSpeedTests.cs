using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;
using Xunit;

namespace ReportScheduler.Tests;

public class TrafficSpeedTests
{
    private static readonly DateTime H0 = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Plan_reads_hourly_rows_inside_the_covered_span_and_five_minute_rows_around_it()
    {
        var covered = new TrafficRollup.Span(H0.AddHours(-48), H0);
        var (hourly, raw) = TrafficRollup.Plan(H0.AddHours(-24), 60, covered);
        Assert.Equal(new TrafficRollup.Span(H0.AddHours(-24), H0), hourly);
        Assert.Equal(new[] { new TrafficRollup.Span(H0, DateTime.MaxValue) }, raw);

        // Period starts before the covered span: the older part comes from the 5-minute rows.
        (hourly, raw) = TrafficRollup.Plan(H0.AddHours(-72), 360, covered);
        Assert.Equal(covered, hourly);
        Assert.Equal(new[] { new TrafficRollup.Span(H0.AddHours(-72), H0.AddHours(-48)), new TrafficRollup.Span(H0, DateTime.MaxValue) }, raw);
    }

    [Fact]
    public void Plan_never_uses_hourly_rows_for_steps_shorter_than_an_hour_or_periods_off_the_hour()
    {
        var covered = new TrafficRollup.Span(H0.AddHours(-48), H0);
        Assert.Null(TrafficRollup.Plan(H0.AddHours(-6), 15, covered).Hourly);
        Assert.Null(TrafficRollup.Plan(H0.AddHours(-6).AddMinutes(5), 60, covered).Hourly);
        Assert.Null(TrafficRollup.Plan(H0.AddHours(-6), 60, null).Hourly);
        Assert.Null(TrafficRollup.Plan(H0.AddHours(-6), 60, new TrafficRollup.Span(H0, H0)).Hourly);
        Assert.Null(TrafficRollup.Plan(H0.AddHours(1), 60, covered).Hourly);
    }

    [Fact]
    public void An_hour_is_summed_only_after_its_buckets_have_settled()
    {
        Assert.Equal(H0, TrafficRollup.SettledUntil(H0.AddMinutes(TrafficRollup.Settle.TotalMinutes)));
        Assert.Equal(H0.AddHours(-1), TrafficRollup.SettledUntil(H0.AddMinutes(TrafficRollup.Settle.TotalMinutes - 1)));
    }

    [Fact]
    public async Task Shared_cache_runs_one_calculation_for_callers_that_arrive_together()
    {
        var now = H0;
        var cache = new SharedResultCache<string>(TimeSpan.FromMinutes(1), () => now);
        var runs = 0; var gate = new TaskCompletionSource();
        async Task<string> Work() { Interlocked.Increment(ref runs); await gate.Task; return "r"; }
        var a = cache.GetAsync("k", false, Work, CancellationToken.None);
        var b = cache.GetAsync("k", false, Work, CancellationToken.None);
        gate.SetResult();
        Assert.Equal("r", (await a).Value);
        Assert.Equal("r", (await b).Value);
        await cache.GetAsync("k", false, Work, CancellationToken.None);
        Assert.Equal(1, runs);
        // "Refresh now" asks for a new calculation, but not more often than every few seconds.
        await cache.GetAsync("k", true, Work, CancellationToken.None);
        Assert.Equal(1, runs);
        now = now + SharedResultCache<string>.MinFresh;
        await cache.GetAsync("k", true, Work, CancellationToken.None);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Shared_cache_forgets_a_failure_and_expires_old_results()
    {
        var now = H0;
        var cache = new SharedResultCache<string>(TimeSpan.FromMinutes(1), () => now);
        await Assert.ThrowsAsync<TimeoutException>(() => cache.GetAsync("k", false, () => throw new TimeoutException(), CancellationToken.None));
        var runs = 0;
        Task<string> Work() { runs++; return Task.FromResult("ok"); }
        Assert.Equal("ok", (await cache.GetAsync("k", false, Work, CancellationToken.None)).Value);
        now = now.AddSeconds(59);
        await cache.GetAsync("k", false, Work, CancellationToken.None);
        Assert.Equal(1, runs);
        now = now.AddSeconds(2);
        await cache.GetAsync("k", false, Work, CancellationToken.None);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_cancel_the_shared_calculation()
    {
        var cache = new SharedResultCache<string>(TimeSpan.FromMinutes(1));
        var gate = new TaskCompletionSource();
        var runs = 0;
        async Task<string> Work() { Interlocked.Increment(ref runs); await gate.Task; return "done"; }
        using var cts = new CancellationTokenSource();
        var first = cache.GetAsync("k", false, Work, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var second = cache.GetAsync("k", false, Work, CancellationToken.None);
        gate.SetResult();
        Assert.Equal("done", (await second).Value);
        Assert.Equal(1, runs);
    }

    private static TrafficRow Row(int target, string db, long req, long resp) =>
        new(target, new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc), "10.0.0.5", "app1", "App", "app", db, req, resp, 0, 0, 0, 0, 0, 0, 1, 0);

    [Fact]
    public void Unticked_servers_and_databases_are_left_out()
    {
        var rows = new List<TrafficRow> { Row(1, "Sales", 10, 20), Row(1, "HR", 5, 6), Row(2, "Sales", 7, 8), Row(3, "Ops", 1, 1) };
        var hide = TrafficHide.Parse(new[] { "2", "1:hr", "  ", "x", "4:" });
        var kept = TrafficReport.Without(rows, hide);
        Assert.Equal(new[] { (1, "Sales"), (3, "Ops") }, kept.Select(r => (r.TargetId, r.Database)));
        Assert.True(hide.HidesServer(2));
        Assert.False(hide.HidesServer(1));
        Assert.True(hide.Hides(4, ""));
        Assert.Same(rows, TrafficReport.Without(rows, TrafficHide.Parse(null)));
    }

    [Fact]
    public void A_long_view_reads_at_most_a_day_of_five_minute_rows_beyond_the_hourly_sums()
    {
        var now = H0.AddDays(30);
        var from = TrafficRollup.HourOf(now.AddDays(-30));
        // Just upgraded: nothing summed yet, so only the last day is read and the view says so.
        var p = TrafficRollup.Plan(from, 1440, new TrafficRollup.Span(now, now), now);
        Assert.Null(p.Hourly);
        Assert.Equal(TrafficRollup.HourOf(now - TrafficRollup.MaxRawCatchUp), p.PartialFromUtc);
        Assert.Equal(p.PartialFromUtc, p.Raw.Single().From);
        // Summed back 3 days: hourly for those, one more day of 5-minute rows before them.
        var covered = new TrafficRollup.Span(TrafficRollup.HourOf(now).AddDays(-3), TrafficRollup.HourOf(now));
        p = TrafficRollup.Plan(from, 1440, covered, now);
        Assert.Equal(covered.From, p.Hourly!.From);
        Assert.Equal(covered.From - TrafficRollup.MaxRawCatchUp, p.Raw[0].From);
        Assert.Equal(p.Raw[0].From, p.PartialFromUtc);
        // Everything summed: nothing left out.
        Assert.Null(TrafficRollup.Plan(from, 1440, new TrafficRollup.Span(from.AddDays(-1), covered.To), now).PartialFromUtc);
        // Short views are never cut.
        Assert.Null(TrafficRollup.Plan(now.AddHours(-6), 15, null, now).PartialFromUtc);
    }

    [Fact]
    public void An_ip_table_that_unpacks_to_an_endless_line_is_refused()
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            var chunk = System.Text.Encoding.ASCII.GetBytes(new string('1', 1 << 16));
            for (var i = 0; i < 8; i++) gz.Write(chunk);
        }
        var ex = Assert.Throws<InvalidDataException>(() => GeoIpTable.Load(ms.ToArray()));
        Assert.Contains("longer than", ex.Message);
    }

    [Fact]
    public void Csv_cells_starting_with_tab_or_return_cannot_become_formulas()
    {
        Assert.StartsWith("'", TrafficApi.Csv("\t=HYPERLINK(\"http://x\")").TrimStart('"'));
        Assert.StartsWith("'", TrafficApi.Csv("\r=1+1").TrimStart('"'));
        Assert.Equal("-5", TrafficApi.Csv("-5"));
    }

    [Fact]
    public void The_hide_key_does_not_depend_on_order_or_case()
    {
        Assert.Equal(TrafficHide.Parse(new[] { "1:Sales", "2" }).Key, TrafficHide.Parse(new[] { "2", "1:SALES", "1:sales" }).Key);
        Assert.NotEqual(TrafficHide.Parse(new[] { "1:Sales" }).Key, TrafficHide.Parse(new[] { "1" }).Key);
        Assert.Equal(TrafficHide.MaxItems, TrafficHide.Parse(Enumerable.Range(1, 2000).Select(i => i.ToString())).Items.Count);
    }

    [Fact]
    public void Database_totals_carry_requests_and_responses_per_database()
    {
        var dbs = TrafficReport.DatabasesOf(new[] { Row(1, "Sales", 10, 20), Row(1, "Sales", 3, 4), Row(1, "HR", 50, 1) });
        Assert.Equal("HR", dbs[0].Database);
        var sales = dbs.Single(d => d.Database == "Sales");
        Assert.Equal(13, sales.Totals.Req);
        Assert.Equal(24, sales.Totals.Resp);
    }
}

[Collection("LocalDb")]
public class TrafficRollupLocalDbTests : IAsyncLifetime
{
    private readonly string _db = "VishAiTrafRoll_" + Guid.NewGuid().ToString("N")[..8];
    private string Cs => LocalDbAudit.Master + ";Initial Catalog=" + _db;

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{_db}]");
        await DbBootstrapper.EnsureSchemaAsync(Cs, NullLogger.Instance);
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}];"); } catch { }
    }

    private AppDbContext Ctx() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(Cs).Options);

    [Fact]
    public async Task Hourly_sums_give_the_same_report_as_the_five_minute_rows()
    {
        if (!LocalDbAudit.Available) return;
        var now = DateTime.UtcNow;
        var hour = TrafficRollup.HourOf(now);
        var start = hour.AddHours(-40);
        await using (var db = Ctx())
        {
            var rnd = new Random(7);
            for (var t = start; t < now.AddMinutes(-5); t = t.AddMinutes(5))
                foreach (var (target, addr, dbName) in new[] { (1, "10.0.0.5", "Shop"), (1, "81.2.69.160", "Shop"), (2, "81.2.69.160", "Erp") })
                {
                    db.TrafficBuckets.Add(new TrafficBucket
                    {
                        TargetId = target, BucketUtc = t, ClientAddr = addr, HostName = "h", ProgramName = "app", LoginName = "web", DatabaseName = dbName,
                        PacketsIn = rnd.Next(1, 500), PacketsOut = rnd.Next(1, 900), BytesIn = 4096, BytesOut = 8192, CpuMs = rnd.Next(0, 50), LogicalReads = 10, Writes = 1,
                        Connects = rnd.Next(0, 2), Sessions = rnd.Next(1, 9), Active = rnd.Next(0, 3), Samples = 10,
                    });
                }
            // A restart can leave two rows for one key and bucket: both are counted.
            db.TrafficBuckets.Add(new TrafficBucket { TargetId = 1, BucketUtc = start.AddHours(3), ClientAddr = "10.0.0.5", HostName = "h", ProgramName = "app", LoginName = "web", DatabaseName = "Shop", PacketsIn = 1000, Samples = 1 });
            await db.SaveChangesAsync();
        }

        var from = hour.AddHours(-24);
        List<TrafficRow> before, after;
        await using (var db = Ctx()) before = await TrafficReport.ReadAsync(db, Array.Empty<TrafficBucket>(), from, 60, null, null, CancellationToken.None);

        // Catch up completely: forward to the settled hour, then backwards a few hours per step.
        for (var i = 0; i < 20; i++) await using (var db = Ctx()) await TrafficRollup.StepAsync(db, now, CancellationToken.None);
        await using (var db = Ctx())
        {
            var conn = db.Database.GetDbConnection(); await conn.OpenAsync();
            var covered = await TrafficRollup.CoveredAsync(conn, CancellationToken.None);
            Assert.NotNull(covered);
            Assert.Equal(TrafficRollup.SettledUntil(now), covered!.To);
            Assert.True(covered.From <= start);
            Assert.NotNull(TrafficRollup.Plan(from, 60, covered).Hourly);
            after = await TrafficReport.ReadAsync(db, Array.Empty<TrafficBucket>(), from, 60, null, null, CancellationToken.None);
        }
        static string Key(TrafficRow r) => $"{r.TargetId}|{r.T:o}|{r.ClientAddr}|{r.Database}|{r.PacketsIn}|{r.PacketsOut}|{r.CpuMs}|{r.Connects}|{r.Sessions}|{r.Active}";
        Assert.Equal(before.Select(Key).OrderBy(k => k), after.Select(Key).OrderBy(k => k));

        // One server and one database: same filters on both paths.
        await using (var db = Ctx())
        {
            var one = await TrafficReport.ReadAsync(db, Array.Empty<TrafficBucket>(), from, 360, 2, "Erp", CancellationToken.None);
            Assert.All(one, r => Assert.Equal("Erp", r.Database));
            Assert.Equal(before.Where(r => r.TargetId == 2).Sum(r => r.PacketsIn), one.Sum(r => r.PacketsIn));
        }

        // A bucket saved late, inside the last summed hours, is picked up by the next forward step.
        await using (var db = Ctx())
        {
            db.TrafficBuckets.Add(new TrafficBucket { TargetId = 2, BucketUtc = TrafficRollup.SettledUntil(now).AddMinutes(-30), ClientAddr = "81.2.69.160", HostName = "h", ProgramName = "app", LoginName = "web", DatabaseName = "Erp", PacketsIn = 77777, Samples = 1 });
            await db.SaveChangesAsync();
        }
        await using (var db = Ctx()) await TrafficRollup.StepAsync(db, now.AddHours(1), CancellationToken.None);
        await using (var db = Ctx())
        {
            var later = await TrafficReport.ReadAsync(db, Array.Empty<TrafficBucket>(), from, 60, 2, null, CancellationToken.None);
            Assert.Equal(before.Where(r => r.TargetId == 2).Sum(r => r.PacketsIn) + 77777, later.Sum(r => r.PacketsIn));
        }

        // Addresses known before a period come from the hourly rows too.
        await using (var db = Ctx())
        {
            var known = await TrafficReport.ReadKnownBeforeAsync(db, hour.AddHours(-6), 30, null, CancellationToken.None);
            Assert.NotNull(known);
            Assert.Contains("10.0.0.5", known!);
            Assert.Contains("81.2.69.160", known!);
        }

        // Pruning drops old hourly rows and moves the start of the covered span.
        await using (var db = Ctx())
        {
            await TrafficRollup.PruneAsync(db, hour.AddHours(-10), CancellationToken.None);
            var conn = db.Database.GetDbConnection(); await conn.OpenAsync();
            var covered = await TrafficRollup.CoveredAsync(conn, CancellationToken.None);
            Assert.Equal(hour.AddHours(-10), covered!.From);
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM rpt.TrafficHourly WHERE HourUtc < {0}", hour.AddHours(-10)).SingleAsync());
        }
    }
}
