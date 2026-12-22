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
        var cache = new SharedResultCache<string>(TimeSpan.FromMinutes(1));
        var runs = 0; var gate = new TaskCompletionSource();
        async Task<string> Work() { Interlocked.Increment(ref runs); await gate.Task; return "r"; }
        var a = cache.GetAsync("k", false, Work, CancellationToken.None);
        var b = cache.GetAsync("k", false, Work, CancellationToken.None);
        gate.SetResult();
        Assert.Equal("r", (await a).Value);
        Assert.Equal("r", (await b).Value);
        await cache.GetAsync("k", false, Work, CancellationToken.None);
        Assert.Equal(1, runs);
        // "Refresh now" asks for a new calculation.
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
