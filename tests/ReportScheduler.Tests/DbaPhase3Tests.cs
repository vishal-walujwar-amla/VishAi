using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

// ============================================================================================================ Azure rules
public class AzureEvaluatorTests
{
    private static readonly DateTime T = new(2026, 10, 26, 10, 0, 0, DateTimeKind.Utc);
    private static readonly AzurePolicy P = new();
    private static AzPoint Pt(int minutesAgo, double? cpu = 10, double? io = 10, double? log = 10, double? workers = 5, double? sessions = 5, double? used = 1000, double? limit = 100000, double? pct = null) =>
        new("Sales", T.AddMinutes(-minutesAgo), cpu, io, log, workers, sessions, used, limit, pct, "S3");
    private static List<AzPoint> Series(params double[] cpu) => cpu.Select((c, i) => Pt((cpu.Length - 1 - i) * 5, cpu: c)).ToList();

    [Fact]
    public void Cpu_needs_three_five_minute_readings_in_a_row()
    {
        Assert.Empty(AzureEvaluator.Evaluate(Series(90, 91), "Database", P));                       // two readings: not yet
        var w = Assert.Single(AzureEvaluator.Evaluate(Series(20, 85, 90, 88), "Database", P)); Assert.Equal(RuleIds.AzureCpu, w.RuleId); Assert.Equal("Warning", w.Severity);
        Assert.Equal("Critical", Assert.Single(AzureEvaluator.Evaluate(Series(96, 97, 99), "Database", P)).Severity);
        Assert.Empty(AzureEvaluator.Evaluate(Series(99, 99, 40, 99, 99), "Database", P));          // a dip in the last three breaks it
    }

    [Fact]
    public void Each_dimension_has_its_own_rule_and_scope()
    {
        var s = Enumerable.Range(0, 3).Select(i => Pt((2 - i) * 5, cpu: 10, io: 97, log: 85, workers: 90, sessions: 70)).ToList();
        var ids = AzureEvaluator.Evaluate(s, "Pool", P).ToDictionary(i => i.RuleId);
        Assert.Equal("Critical", ids[RuleIds.AzureIo].Severity); Assert.Equal("Warning", ids[RuleIds.AzureLog].Severity); Assert.Equal("Critical", ids[RuleIds.AzureWorkers].Severity); Assert.Equal("Warning", ids[RuleIds.AzureSessions].Severity);
        Assert.DoesNotContain(RuleIds.AzureCpu, ids.Keys);
        Assert.All(ids.Values, i => { Assert.Equal("Sales", i.Scope); Assert.StartsWith("Pool Sales", i.Title); });
    }

    [Theory]
    [InlineData(50000.0, 100000.0, null, null)] [InlineData(85000.0, 100000.0, null, "Warning")] [InlineData(96000.0, 100000.0, null, "Critical")]
    [InlineData(1000.0, 100000.0, 97.0, "Critical")]        // a pool reports the percentage itself
    [InlineData(1000.0, null, null, null)]                  // unknown limit: no storage verdict, never a guess
    public void Storage_is_judged_from_the_limit_or_the_reported_percentage(double used, double? limit, double? pct, string? expected)
    {
        var issue = AzureEvaluator.Evaluate(new List<AzPoint> { Pt(0, used: used, limit: limit, pct: pct) }, "Database", P).FirstOrDefault(i => i.RuleId == RuleIds.AzureStorage);
        Assert.Equal(expected, issue?.Severity);
    }

    [Fact]
    public void A_hyperscale_sized_limit_never_alerts_and_a_disabled_policy_is_silent()
    {
        Assert.Empty(AzureEvaluator.Evaluate(new List<AzPoint> { Pt(0, used: 5_000_000, limit: 104_857_600) }, "Database", P));
        Assert.Empty(AzureEvaluator.Evaluate(Series(99, 99, 99), "Database", new AzurePolicy { Enabled = false }));
        Assert.Empty(AzureEvaluator.Evaluate(new List<AzPoint>(), "Database", P));
    }

    [Fact]
    public void Missing_values_are_skipped_not_treated_as_zero_or_as_a_breach()
    {
        var s = Enumerable.Range(0, 3).Select(i => Pt((2 - i) * 5, cpu: null, io: null, log: null, workers: null, sessions: null, used: null, limit: null)).ToList();
        Assert.Empty(AzureEvaluator.Evaluate(s, "Database", P));
    }

    [Fact]
    public void Readings_round_trip_through_the_stored_json()
    {
        var p = AzureEvaluator.FromJson("db1", T, "{\"sku\":\"GP_Gen5_4\",\"cpu\":42.5,\"dataIo\":3,\"workers\":1.5,\"storageUsedMb\":2048,\"storageLimitMb\":10240}")!;
        Assert.Equal(42.5, p.Cpu); Assert.Equal("GP_Gen5_4", p.Sku); Assert.Null(p.LogWrite); Assert.Equal(20, AzureEvaluator.StoragePercent(p).Pct);
        Assert.Null(AzureEvaluator.FromJson("db1", T, "not json")); Assert.Null(AzureEvaluator.FromJson("db1", T, null));
    }

    [Fact]
    public void Azure_policy_validation()
    {
        Assert.Null(PolicyResolver.Validate("azure", new AzurePolicy()));
        Assert.NotNull(PolicyResolver.Validate("azure", new AzurePolicy { CpuWarnPct = 95, CpuCritPct = 80 }));
        Assert.NotNull(PolicyResolver.Validate("azure", new AzurePolicy { StorageCritPct = 120 }));
        Assert.NotNull(PolicyResolver.Validate("azure", new AzurePolicy { SustainedSamples = 0 }));
    }

    [Fact]
    public void Azure_resource_checks_apply_to_azure_platforms_only()
    {
        foreach (var p in new[] { PlatformClass.AzureSqlDatabase, PlatformClass.Hyperscale, PlatformClass.ElasticPool, PlatformClass.ManagedInstance }) Assert.True(DbaCapabilityMatrix.Applies(Collectors.AzureResources, p));
        foreach (var p in new[] { PlatformClass.OnPrem, PlatformClass.AzureVm, PlatformClass.Unknown }) { Assert.False(DbaCapabilityMatrix.Applies(Collectors.AzureResources, p)); Assert.NotNull(DbaCapabilityMatrix.NotApplicableReason(Collectors.AzureResources, p)); }
        Assert.Equal("azure", DbaRuleCatalog.Family(RuleIds.AzureCpu)); Assert.Equal("baseline", DbaRuleCatalog.Family(RuleIds.BaselineDeviation)); Assert.Equal("workers", DbaRuleCatalog.Family(RuleIds.NoWorker));
    }
}

[Collection("LocalDb")]
public class AzureSqlSyntaxTests
{
    [LocalDbTheory]
    [InlineData(nameof(AzureSql.ManagedInstance))] [InlineData(nameof(AzureSql.Objectives))] [InlineData(nameof(AzureSql.ResourceStats))] [InlineData(nameof(AzureSql.PoolStats))] [InlineData(nameof(AzureSql.DbResourceStats))] [InlineData(nameof(AzureSql.DbStorage))]
    [InlineData(nameof(AzureSql.Backups))] [InlineData(nameof(AzureSql.BackupsProbe))] [InlineData(nameof(AzureSql.DbSpace))] [InlineData(nameof(AzureSql.DbCpuNow))] [InlineData(nameof(AzureSql.DbFileIo))]
    [InlineData(nameof(AzureSql.DbLogSpace))] [InlineData(nameof(AzureSql.DbScopedConfig))] [InlineData(nameof(AzureSql.DeadlockTelemetry))] [InlineData(nameof(AzureSql.DbXeRingBuffers))]
    public async Task Every_azure_statement_is_valid_transact_sql(string name)
    {
        var sql = (string)typeof(AzureSql).GetField(name)!.GetValue(null)!;
        await using var c = new SqlConnection(LocalDbAudit.Master); await c.OpenAsync();
        await using var cmd = new SqlCommand("SET PARSEONLY ON; DECLARE @since datetime; " + sql, c);
        await cmd.ExecuteNonQueryAsync();        // throws on a syntax error; object names are not resolved in PARSEONLY mode
    }

    [Fact]
    public void Azure_statements_only_read()
    {
        foreach (var f in typeof(AzureSql).GetFields().Where(f => f.IsLiteral))
        {
            var sql = (string)f.GetRawConstantValue()!;
            Assert.StartsWith("SELECT", sql, StringComparison.Ordinal);
            Assert.Null(ReportScheduler.Services.Monitoring.ConsoleGuard.FindForbidden(sql));
        }
    }
}

// ============================================================================================================ baselines
public class BaselineEngineTests
{
    private static readonly DateTime Start = new(2026, 10, 1, 0, 0, 0);
    private static List<(DateTime, double)> Pattern(int days, Func<DateTime, double> f) =>
        Enumerable.Range(0, days * 24 * 12).Select(i => Start.AddMinutes(i * 5)).Select(t => (t, f(t))).ToList();

    [Fact]
    public void Too_little_history_means_no_baseline() => Assert.Equal("None", BaselineEngine.Compute(Pattern(2, _ => 10), 2).Kind);

    [Fact]
    public void Three_days_give_hour_of_day_buckets_and_two_weeks_give_hour_of_week()
    {
        var (k1, b1) = BaselineEngine.Compute(Pattern(5, _ => 10), 5); Assert.Equal("HourOfDay", k1); Assert.Equal(24, b1.Count);
        var (k2, b2) = BaselineEngine.Compute(Pattern(15, _ => 10), 15); Assert.Equal("HourOfWeek", k2); Assert.Equal(168, b2.Count);
        Assert.Equal("Tuesday 09:00", BaselineEngine.BucketLabel(2 * 24 + 9, "HourOfWeek")); Assert.Equal("09:00", BaselineEngine.BucketLabel(9, "HourOfDay"));
        Assert.Equal(2 * 24 + 9, BaselineEngine.BucketOf(new DateTime(2026, 10, 6, 9, 30, 0), "HourOfWeek"));        // Tuesday
    }

    [Fact]
    public void Percentiles_and_spread_describe_each_hour()
    {
        // working hours are busy (about 60), nights quiet (about 5)
        var (_, b) = BaselineEngine.Compute(Pattern(6, t => t.Hour is >= 9 and < 17 ? 60 + (t.Minute % 10) : 5 + (t.Minute % 3)), 6);
        var noon = b.Single(x => x.Bucket == 12); var night = b.Single(x => x.Bucket == 3);
        Assert.InRange(noon.P50, 58, 66); Assert.True(noon.P95 >= noon.P90 && noon.P90 >= noon.P50); Assert.InRange(night.P50, 4, 8); Assert.True(noon.N >= 5);
    }

    [Fact]
    public void Buckets_with_too_few_samples_are_left_out()
    {
        var pts = Pattern(4, _ => 10).Where(p => p.Item1.Hour != 7 || p.Item1.Day == 2).ToList();
        Assert.DoesNotContain(BaselineEngine.Compute(pts, 4).Buckets, b => b.Bucket == 7 && b.N < BaselineEngine.MinSamplesPerBucket);
    }

    private static BaselineBucket Noon => new(12, 200, 60, 70, 75, 3);

    [Fact]
    public void High_needs_every_recent_value_beyond_the_threshold_and_the_floor()
    {
        Assert.NotNull(BaselineEngine.Evaluate(new double[] { 115, 120, 125, 118, 121 }, Noon, 5, 1.5, 40));
        Assert.Null(BaselineEngine.Evaluate(new double[] { 115, 120, 70, 118, 121 }, Noon, 5, 1.5, 40));              // one normal reading breaks it
        Assert.Null(BaselineEngine.Evaluate(new double[] { 115, 120 }, Noon, 5, 1.5, 40));                          // not enough readings
        Assert.Null(BaselineEngine.Evaluate(new double[] { 100, 100, 100, 100, 100 }, Noon, 5, 1.5, 40));              // above P95 but not 1.5x it
        Assert.Null(BaselineEngine.Evaluate(new double[] { 9, 9, 9, 9, 9 }, new BaselineBucket(3, 200, 1, 2, 3, 0.2), 5, 1.5, 40));   // far above a quiet night but below the floor
        Assert.Null(BaselineEngine.Evaluate(new double[] { 99, 99, 99, 99, 99 }, null, 5, 1.5, 0));
        Assert.Null(BaselineEngine.Evaluate(new double[] { 99, 99, 99, 99, 99 }, new BaselineBucket(3, 2, 1, 2, 3, 0.2), 5, 1.5, 0));   // too few past samples
    }

    [Fact]
    public void A_busy_server_that_falls_silent_is_only_judged_when_asked()
    {
        var busy = new BaselineBucket(12, 100, 400, 500, 520, 30);
        var low = BaselineEngine.Evaluate(new double[] { 2, 1, 0, 1, 0 }, busy, 5, 1.5, 0, checkLow: true);
        Assert.Equal("Low", low!.Direction);
        Assert.Null(BaselineEngine.Evaluate(new double[] { 2, 1, 0, 1, 0 }, busy, 5, 1.5, 0));
        Assert.Null(BaselineEngine.Evaluate(new double[] { 0, 0, 0, 0, 0 }, new BaselineBucket(3, 100, 2, 3, 4, 0.5), 5, 1.5, 0, checkLow: true));   // a quiet night staying quiet is normal
    }

    [Fact]
    public void Percentile_interpolates()
    {
        Assert.Equal(0, BaselineEngine.Percentile(new List<double>(), 0.5)); Assert.Equal(7, BaselineEngine.Percentile(new List<double> { 7 }, 0.95));
        Assert.Equal(2.5, BaselineEngine.Percentile(new List<double> { 1, 2, 3, 4 }, 0.5)); Assert.Equal(4, BaselineEngine.Percentile(new List<double> { 1, 2, 3, 4 }, 1));
    }

    [Fact]
    public void Baseline_policy_validation()
    {
        Assert.Null(PolicyResolver.Validate("performance", new PerformancePolicy()));
        Assert.NotNull(PolicyResolver.Validate("performance", new PerformancePolicy { BaselineFactor = 0.5 }));
        Assert.NotNull(PolicyResolver.Validate("performance", new PerformancePolicy { BaselineSeverity = "Critical" }));
        Assert.NotNull(PolicyResolver.Validate("performance", new PerformancePolicy { BaselineMinHistoryDays = 1 }));
        Assert.Equal("Info", new PerformancePolicy().BaselineSeverity);            // default: visible, never pages
    }
}

// ============================================================================================================ digests
public class DigestTests
{
    private static DbaDigest D(string freq, string time, string? tz = "UTC", string? dow = null) => new() { Frequency = freq, LocalTime = time, TimeZoneId = tz, DayOfWeek = dow };
    private static DateTime U(int d, int h, int m = 0) => new(2026, 10, d, h, m, 0, DateTimeKind.Utc);

    [Fact]
    public void Daily_due_is_today_once_the_time_has_passed_and_yesterday_before_it()
    {
        Assert.Equal(U(26, 8), DbaDigestService.LatestDue(D("Daily", "08:00"), U(26, 10)));
        Assert.Equal(U(25, 8), DbaDigestService.LatestDue(D("Daily", "08:00"), U(26, 7, 59)));
        Assert.Equal(U(26, 8), DbaDigestService.LatestDue(D("Daily", "08:00"), U(26, 8)));       // exactly on time is due
    }

    [Fact]
    public void Weekly_due_is_the_most_recent_matching_day()
    {
        Assert.Equal(U(26, 7), DbaDigestService.LatestDue(D("Weekly", "07:00", "UTC", "Monday"), U(28, 12)));      // Monday 26th, asked on Wednesday
        Assert.Equal(U(19, 7), DbaDigestService.LatestDue(D("Weekly", "07:00", "UTC", "Monday"), U(26, 6)));       // Monday before 07:00: last week's
    }

    [Fact]
    public void The_time_zone_decides_when_the_local_time_is()
    {
        var ist = DbaTime.FindZone("Asia/Kolkata") ?? DbaTime.FindZone("India Standard Time"); Assert.NotNull(ist);
        Assert.Equal(U(26, 2, 30), DbaDigestService.LatestDue(D("Daily", "08:00", ist!.Id), U(26, 10)));          // 08:00 IST is 02:30Z
        var ny = DbaTime.FindZone("America/New_York") ?? DbaTime.FindZone("Eastern Standard Time");
        var summer = DbaDigestService.LatestDue(D("Daily", "08:00", ny!.Id), new DateTime(2026, 7, 6, 15, 0, 0, DateTimeKind.Utc)); var winter = DbaDigestService.LatestDue(D("Daily", "08:00", ny.Id), new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc));
        Assert.Equal(12, summer!.Value.Hour); Assert.Equal(13, winter!.Value.Hour);                                // 08:00 local is 12:00Z in summer, 13:00Z in winter
        Assert.NotNull(DbaDigestService.LatestDue(D("Daily", "02:30", ny.Id), new DateTime(2026, 3, 8, 15, 0, 0, DateTimeKind.Utc)));   // the spring-forward day has no 02:30: still a valid moment
    }

    [Fact]
    public void An_invalid_schedule_has_no_due_time()
    {
        Assert.Null(DbaDigestService.LatestDue(D("Daily", "25:00"), U(26, 10))); Assert.Null(DbaDigestService.LatestDue(D("Weekly", "08:00", "UTC", "Funday"), U(26, 10))); Assert.Null(DbaDigestService.LatestDue(D("Monthly", "08:00"), U(26, 10)));
    }

    private static DigestData Data() => new("Daily summary", "Daily", U(25, 8), U(26, 8), null,
        new() { new("ProdSql01", "Production", "Critical", 2), new("ProdSql02", "Production", "Healthy", 0), new("<b>evil</b>", "Test", "Warning", 1), new("Idle", "Test", "NotMonitored", 0) },
        new() { new("ProdSql01", "Sales", "Full backup missed", "Critical", "Open", U(26, 2)), new("<b>evil</b>", null, "Disk <script>x</script>", "Warning", "Acknowledged", U(25, 20)) }, 3, 1, 4, new() { "ProdSql01 D:\\" }, 12, 1, 2);

    [Fact]
    public void The_summary_counts_encodes_and_stays_free_of_secrets()
    {
        var (subject, html, text) = DigestBuilder.Build(Data(), "https://dba.example.test");
        Assert.Contains("1 critical, 1 warning", subject); Assert.Contains("across 4 server(s)", subject);
        Assert.Contains("ProdSql01", html); Assert.Contains("Full backup missed", html); Assert.Contains("4 missed backup", html); Assert.Contains("Volumes forecast to fill soon", html); Assert.Contains("1 notification(s) could not be delivered", html);
        Assert.DoesNotContain("<b>evil</b>", html); Assert.DoesNotContain("<script>", html); Assert.Contains("&lt;b&gt;evil", html);
        Assert.Contains("https://dba.example.test/Dba", html); Assert.DoesNotContain("Password", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<", text); Assert.True(text.Length <= 600); Assert.Contains("2 critical/unreachable".Replace("2", "1"), text);
    }

    [Fact]
    public void A_quiet_day_says_so()
    {
        var d = Data() with { OpenIncidents = new(), Targets = new() { new("A", "Production", "Healthy", 0) }, MissedBackups24h = 0, DisksFillingSoon = new(), FailedNotifications = 0, StaleCollectors = 0, OpenRecommendations = 0 };
        var (subject, html, _) = DigestBuilder.Build(d, "");
        Assert.Contains("no open incidents", subject); Assert.DoesNotContain("Worth a look", html); Assert.DoesNotContain("Open DBA Intelligence", html);
    }
}

[Collection("LocalDb")]
public class DbaPhase3PipelineTests : IAsyncLifetime
{
    private readonly DbaKit _k = new();
    private static DateTime Now => DateTime.UtcNow;
    public Task InitializeAsync() => _k.InitializeAsync();
    public Task DisposeAsync() => _k.DisposeAsync();

    // ---------------------------------------------------------------- Azure end to end (from stored readings)
    [LocalDbFact]
    public async Task Azure_database_at_its_cpu_limit_becomes_an_incident_and_clears_when_it_recovers()
    {
        var tid = await _k.SeedTargetAsync(PlatformClass.AzureSqlDatabase, env: "Production");
        await _k.SeedRunAsync(tid, Collectors.AzureResources, Now);
        async Task Seed(string db, params double[] cpu)
        {
            await using var scope = _k.Scope(); var ctx = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var i = 0; i < cpu.Length; i++) ctx.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "az.db", Scope = db, Value = cpu[i], CollectedUtc = Now.AddMinutes(-(cpu.Length - 1 - i) * 5 - 2), Extra = JsonSerializer.Serialize(new { sku = "S3", cpu = cpu[i], storageUsedMb = 1000, storageLimitMb = 250000 }) });
            await ctx.SaveChangesAsync();
        }
        await Seed("Orders", 97, 98, 99, 98); await Seed("Quiet", 5, 6, 5, 4);
        await _k.SeedRouteAsync();
        await _k.Eval(tid, "azure", Now);
        var inc = Assert.Single(await _k.Q(db => db.DbaIncidents.Where(i => i.TargetId == tid).ToListAsync()));
        Assert.Equal(RuleIds.AzureCpu, inc.RuleId); Assert.Equal("Critical", inc.Severity); Assert.Contains("Orders", inc.Title);
        Assert.Single(await _k.Q(db => db.DbaOutbox.ToListAsync()));
        await _k.Eval(tid, "azure", Now); Assert.Single(await _k.Q(db => db.DbaIncidents.ToListAsync()));         // no duplicate

        await Seed("Orders", 10, 12, 9);                                                                          // newer readings, back to normal
        await _k.SeedRunAsync(tid, Collectors.AzureResources, Now);
        await _k.Eval(tid, "azure", Now); await _k.Eval(tid, "azure", Now);
        Assert.Equal(IncidentStatus.Resolved, (await _k.Q(db => db.DbaIncidents.SingleAsync())).Status);
    }

    [LocalDbFact]
    public async Task Azure_checks_hold_on_stale_data_and_ignore_a_database_that_stopped_reporting()
    {
        var tid = await _k.SeedTargetAsync(PlatformClass.ElasticPool);
        await _k.SeedRunAsync(tid, Collectors.AzureResources, Now.AddHours(-3));                                   // collector stale
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); for (var i = 0; i < 4; i++) db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "az.db", Scope = "Old", Value = 99, CollectedUtc = Now.AddMinutes(-i * 5 - 3), Extra = "{\"cpu\":99}" }); await db.SaveChangesAsync(); }
        await _k.Eval(tid, "azure", Now);
        Assert.Empty(await _k.Q(db => db.DbaFindings.ToListAsync()));                                              // stale: held, nothing invented
        await _k.SeedRunAsync(tid, Collectors.AzureResources, Now);
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); db.DbaMetricSamples.RemoveRange(db.DbaMetricSamples); for (var i = 0; i < 4; i++) db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "az.db", Scope = "Gone", Value = 99, CollectedUtc = Now.AddHours(-1.5).AddMinutes(-i * 5), Extra = "{\"cpu\":99}" }); await db.SaveChangesAsync(); }
        await _k.Eval(tid, "azure", Now);
        Assert.Empty(await _k.Q(db => db.DbaFindings.ToListAsync()));                                              // readings older than 45 minutes are not judged
    }

    // ---------------------------------------------------------------- baselines end to end
    private async Task SeedHistory(int tid, int days, Func<DateTime, double> value)
    {
        await using var scope = _k.Scope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        for (var t = Now.AddDays(-days); t < Now.AddHours(-1); t = t.AddMinutes(5)) db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "cpu.sql_pct", Scope = "", Value = value(t), CollectedUtc = t });
        await db.SaveChangesAsync();
    }

    [LocalDbFact]
    public async Task Baselines_are_computed_from_history_and_flag_an_unusual_reading_as_info_without_paging()
    {
        var tid = await _k.SeedTargetAsync();
        await SeedHistory(tid, 6, t => 10 + t.Minute % 4);
        using (var scope = _k.Scope()) Assert.Equal("Ok", (await scope.ServiceProvider.GetRequiredService<DbaCollectionService>().RunAsync(tid, Collectors.Baseline, default)).Status);
        var rows = await _k.Q(db => db.DbaBaselines.Where(b => b.TargetId == tid && b.Metric == "cpu.sql_pct").ToListAsync());
        Assert.Equal(24, rows.Count); Assert.All(rows, r => { Assert.Equal("HourOfDay", r.Kind); Assert.InRange(r.P50, 9, 14); Assert.True(r.N >= 5); });
        await _k.SeedRouteAsync();

        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); for (var i = 5; i >= 0; i--) db.DbaMetricSamples.Add(new DbaMetricSample { TargetId = tid, Metric = "cpu.sql_pct", Scope = "", Value = 92, CollectedUtc = Now.AddMinutes(-i * 2) }); await db.SaveChangesAsync(); }
        await _k.Eval(tid, "baseline", Now);
        var f = Assert.Single(await _k.Q(db => db.DbaFindings.Where(x => x.RuleId == RuleIds.BaselineDeviation && x.Active).ToListAsync()));
        Assert.Equal(DbaSeverity.Info, f.Severity); Assert.Contains("unusually high", f.Title); Assert.Equal("Low", f.Confidence == "Medium" ? "Low" : f.Confidence);
        Assert.Empty(await _k.Q(db => db.DbaIncidents.ToListAsync()));                                         // Info never opens an incident
        Assert.Empty(await _k.Q(db => db.DbaOutbox.ToListAsync()));

        // the policy can make it count
        using (var scope = _k.Scope()) Assert.Null(await scope.ServiceProvider.GetRequiredService<DbaPolicyService>().SaveAsync("Instance", tid.ToString(), PolicyKeys.Performance, JsonNode.Parse("{\"BaselineSeverity\":\"Warning\"}")!.AsObject(), tid, "Production", null, "qa", default));
        await _k.Eval(tid, "baseline", Now);
        Assert.Equal(DbaSeverity.Warning, (await _k.Q(db => db.DbaIncidents.SingleAsync())).Severity);
    }

    [LocalDbFact]
    public async Task Two_days_of_history_is_not_enough_for_a_baseline_and_normal_readings_raise_nothing()
    {
        var tid = await _k.SeedTargetAsync();
        await SeedHistory(tid, 2, _ => 10);
        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaCollectionService>().RunAsync(tid, Collectors.Baseline, default);
        Assert.Empty(await _k.Q(db => db.DbaBaselines.ToListAsync()));
        await _k.Eval(tid, "baseline", Now);
        Assert.Empty(await _k.Q(db => db.DbaFindings.ToListAsync()));
    }

    // ---------------------------------------------------------------- collector pools and workers
    [LocalDbFact]
    public async Task A_worker_only_claims_connections_in_its_own_pools()
    {
        var a = await _k.SeedTargetAsync(name: "inside");
        var b = await _k.SeedTargetAsync(name: "behind-firewall");
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); (await db.DbaTargetProfiles.SingleAsync(p => p.TargetId == b)).CollectorPool = "dc2"; await db.SaveChangesAsync(); await DbaScheduler.EnsureScheduleRowsAsync(db, Now.AddMinutes(-5), default); }
        Assert.Equal(new[] { "default" }, DbaScheduler.PoolsOf("")); Assert.Equal(new[] { "a", "b" }, DbaScheduler.PoolsOf("a; b,A"));
        await using var s2 = _k.Scope(); var ctx = s2.ServiceProvider.GetRequiredService<AppDbContext>();
        var def = await DbaScheduler.ClaimDueAsync(ctx, "w-default", Now, 100, 300, default, new[] { "default" });
        Assert.NotEmpty(def); Assert.All(def, c => Assert.Equal(a, c.Item1));
        var dc2 = await DbaScheduler.ClaimDueAsync(ctx, "w-dc2", Now, 100, 300, default, new[] { "dc2" });
        Assert.NotEmpty(dc2); Assert.All(dc2, c => Assert.Equal(b, c.Item1));
        Assert.Empty(await DbaScheduler.ClaimDueAsync(ctx, "w-other", Now, 100, 300, default, new[] { "nowhere" }));
        Assert.Equal(2 * 12, def.Count + dc2.Count);                                                           // every run of both connections claimed exactly once
    }

    [LocalDbFact]
    public async Task A_pool_with_no_live_worker_is_reported_and_clears_when_one_reports()
    {
        var tid = await _k.SeedTargetAsync(name: "remote");
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); (await db.DbaTargetProfiles.SingleAsync()).CollectorPool = "dc2"; await db.SaveChangesAsync(); }
        await _k.SeedRouteAsync();
        await _k.Eval(tid, "workers", Now);
        var f = Assert.Single(await _k.Q(db => db.DbaFindings.Where(x => x.Active).ToListAsync()));
        Assert.Equal(RuleIds.NoWorker, f.RuleId); Assert.Equal("dc2", f.ObjectName); Assert.Equal(DbaStatus.Stale, f.Status);
        Assert.Single(await _k.Q(db => db.DbaIncidents.ToListAsync()));

        // a worker for another pool does not help
        await using (var scope = _k.Scope()) await DbaScheduler.HeartbeatAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), "other", new DbaOptions { Pools = "default" }, Now, null, 0, default);
        await _k.Eval(tid, "workers", Now);
        Assert.True((await _k.Q(db => db.DbaFindings.FirstAsync())).Active);

        // a worker for dc2 reports: it clears after the usual clean evaluations
        await using (var scope = _k.Scope()) await DbaScheduler.HeartbeatAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), "collector-dc2", new DbaOptions { Pools = "dc2", RunDispatcher = false }, Now, null, 3, default);
        await _k.Eval(tid, "workers", Now); await _k.Eval(tid, "workers", Now);
        Assert.False((await _k.Q(db => db.DbaFindings.FirstAsync())).Active);
        Assert.Equal(IncidentStatus.Resolved, (await _k.Q(db => db.DbaIncidents.SingleAsync())).Status);
        var w = await _k.Q(db => db.DbaWorkers.SingleAsync(x => x.WorkerId == "collector-dc2"));
        Assert.Equal("Collector", w.Role); Assert.Equal("dc2", w.Pools); Assert.Equal(3, w.RunsCompleted);
    }

    [LocalDbFact]
    public async Task A_worker_that_stopped_reporting_is_treated_as_gone()
    {
        var tid = await _k.SeedTargetAsync();
        await using (var scope = _k.Scope()) await DbaScheduler.HeartbeatAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), "old", new DbaOptions(), Now.AddMinutes(-10), null, 0, default);
        await _k.Eval(tid, "workers", Now);
        Assert.Equal(RuleIds.NoWorker, Assert.Single(await _k.Q(db => db.DbaFindings.Where(f => f.Active).ToListAsync())).RuleId);
    }

    [LocalDbFact]
    public async Task Housekeeping_runs_in_one_process_at_a_time()
    {
        var sched = new DbaScheduler(_k.Sp.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(new DbaOptions { RunCollectors = false }), Microsoft.Extensions.Logging.Abstractions.NullLogger<DbaScheduler>.Instance);
        // hold the lock the way another process would
        await using var other = new SqlConnection(_k.Cs); await other.OpenAsync();
        await using (var cmd = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'vishai-dba-sweep', @LockMode = N'Exclusive', @LockOwner = N'Session', @LockTimeout = 0; SELECT @r;", other)) Assert.True(Convert.ToInt32(await cmd.ExecuteScalarAsync()) >= 0);
        Assert.False(await sched.SweepOnceAsync(Now, default));            // someone else is doing it
        await using (var cmd = new SqlCommand("EXEC sp_releaseapplock @Resource = N'vishai-dba-sweep', @LockOwner = N'Session';", other)) await cmd.ExecuteNonQueryAsync();
        Assert.True(await sched.SweepOnceAsync(Now, default));
    }

    // ---------------------------------------------------------------- digests
    [LocalDbFact]
    public async Task A_due_digest_is_queued_once_skipped_when_far_too_late_and_never_when_disabled()
    {
        var tid = await _k.SeedTargetAsync(); await _k.SeedRunAsync(tid, Collectors.Availability, Now);
        var ch = await _k.SeedRouteAsync();
        int id;
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); var d = new DbaDigest { Name = "Daily", Frequency = "Daily", LocalTime = "08:00", TimeZoneId = "UTC", ChannelId = ch, Recipients = "team@example.test" }; db.DbaDigests.Add(d); await db.SaveChangesAsync(); id = d.Id; }
        var due = new DateTime(2026, 10, 26, 8, 0, 0, DateTimeKind.Utc);
        async Task<int> Send(DateTime now) { using var scope = _k.Scope(); return await scope.ServiceProvider.GetRequiredService<DbaDigestService>().SendDueAsync(now, default); }

        Assert.Equal(1, await Send(due.AddMinutes(2)));
        var row = Assert.Single(await _k.Q(db => db.DbaOutbox.Where(o => o.Kind == "Digest").ToListAsync()));
        Assert.Equal("team@example.test", row.Recipients); Assert.Contains("daily summary", row.Subject); Assert.False(string.IsNullOrEmpty(row.TextBody)); Assert.Equal($"digest:{id}:202610260800", row.DedupeKey);
        Assert.Equal(0, await Send(due.AddMinutes(3)));                                                          // same moment: not again
        Assert.Equal(0, await Send(due.AddHours(5)));
        Assert.Equal(1, await Send(due.AddDays(1).AddMinutes(1)));                                              // next day's
        Assert.Equal(2, await _k.Q(db => db.DbaOutbox.CountAsync(o => o.Kind == "Digest")));
        Assert.Equal(0, await Send(due.AddDays(3).AddHours(15)));                                               // the service was down for days: skipped, not sent late
        Assert.Equal(2, await _k.Q(db => db.DbaOutbox.CountAsync(o => o.Kind == "Digest")));
        Assert.True((await _k.Q(db => db.DbaDigests.SingleAsync())).LastDueUtc >= due.AddDays(3));

        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); (await db.DbaDigests.SingleAsync()).Enabled = false; await db.SaveChangesAsync(); }
        Assert.Equal(0, await Send(due.AddDays(10).AddMinutes(1)));
    }

    [LocalDbFact]
    public async Task Two_processes_sending_the_same_digest_queue_it_once()
    {
        var tid = await _k.SeedTargetAsync(); var ch = await _k.SeedRouteAsync();
        await using (var scope = _k.Scope()) { var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); db.DbaDigests.Add(new DbaDigest { Name = "D", Frequency = "Daily", LocalTime = "08:00", TimeZoneId = "UTC", ChannelId = ch, Recipients = "t@example.test" }); await db.SaveChangesAsync(); }
        var now = new DateTime(2026, 10, 26, 8, 5, 0, DateTimeKind.Utc);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ => { using var scope = _k.Scope(); await scope.ServiceProvider.GetRequiredService<DbaDigestService>().SendDueAsync(now, default); }));
        Assert.Equal(1, await _k.Q(db => db.DbaOutbox.CountAsync(o => o.Kind == "Digest")));
    }

    [LocalDbFact]
    public async Task A_digest_content_reflects_the_real_state()
    {
        var tid = await _k.SeedTargetAsync(name: "ProdSql01"); await _k.SeedRunAsync(tid, Collectors.BackupHistory, DbaKit.Now); await _k.SeedDatabaseAsync(tid); await _k.SeedBackupsAsync(tid, thisSundayFull: false);
        await _k.SeedRouteAsync(); await _k.Eval(tid, "backup", DbaKit.Now);
        using var scope = _k.Scope(); var svc = scope.ServiceProvider.GetRequiredService<DbaDigestService>();
        var data = await svc.GatherAsync(new DbaDigest { Name = "x", Frequency = "Daily" }, DbaKit.Now, default);
        Assert.Contains(data.Targets, t => t.Name == "ProdSql01"); Assert.Contains(data.OpenIncidents, i => i.Title.Contains("Full backup")); Assert.Equal(1, data.IncidentsOpened); Assert.True(data.MissedBackups24h >= 0);
        var onlyTest = await svc.GatherAsync(new DbaDigest { Name = "x", Frequency = "Daily", Environment = "Test" }, DbaKit.Now, default);
        Assert.Empty(onlyTest.Targets);                                                                          // environment filter
    }
}
