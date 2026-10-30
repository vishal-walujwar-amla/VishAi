using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

public class DiskEvaluatorTests
{
    private static readonly DateTime Now = new(2026, 10, 26, 10, 0, 0, DateTimeKind.Utc);
    private static VolumeSample V(double usedPct, double total = 1000, string vol = "D:\\") => new(vol, total, total * (100 - usedPct) / 100, Now);
    private static DiskPolicy P => new() { WarningFreeGb = 0, CriticalFreeGb = 0, EmergencyFreeGb = 0 };   // percentage only

    [Theory]
    [InlineData(50, "Info")]
    [InlineData(70, "Info")]        // strictly greater than 70
    [InlineData(70.5, "Warning")]
    [InlineData(71, "Warning")]
    [InlineData(85, "Warning")]
    [InlineData(85.5, "Critical")]
    [InlineData(95, "Critical")]
    [InlineData(96, "Emergency")]
    public void Percent_thresholds(double used, string expected) =>
        Assert.Equal(expected, DiskEvaluator.Evaluate(V(used), new List<VolumeSample>(), P).Severity);

    [Fact]
    public void Seventy_one_percent_is_a_warning_status()
    {
        var r = DiskEvaluator.Evaluate(V(71), new List<VolumeSample>(), P);
        Assert.Equal(DbaStatus.Warning, r.Status);
        Assert.Single(r.Issues.Where(i => i.RuleId == RuleIds.DiskUtilization));
    }

    [Fact]
    public void One_volume_gives_one_result_regardless_of_database_count()
    {
        // the evaluator works per volume; many databases on the volume cannot multiply the issue
        var r = DiskEvaluator.Evaluate(V(90), new List<VolumeSample>(), P);
        Assert.Single(r.Issues);
    }

    [Fact]
    public void Absolute_free_space_catches_a_large_volume_that_looks_fine_by_percent()
    {
        // 10 TB volume 98% free is fine; 10 TB volume with 4 GB free is 99.96% used (caught either way). A 2 TB volume at 60% used with 3 GB free cannot exist; use a custom policy.
        var p = new DiskPolicy { WarningFreeGb = 300, CriticalFreeGb = 100, EmergencyFreeGb = 20 };
        var r = DiskEvaluator.Evaluate(new VolumeSample("E:\\", 20000, 250, Now), new List<VolumeSample>(), p);   // 98.75% used -> Emergency by percent anyway
        Assert.Equal(DbaSeverity.Emergency, r.Severity);
        var r2 = DiskEvaluator.Evaluate(new VolumeSample("F:\\", 50000, 90, Now), new List<VolumeSample>(), new DiskPolicy { WarningUsedPct = 99.95, CriticalUsedPct = 99.97, EmergencyUsedPct = 99.99, WarningFreeGb = 300, CriticalFreeGb = 100, EmergencyFreeGb = 20 });
        Assert.Equal(DbaSeverity.Critical, r2.Severity);
        Assert.Equal(RuleIds.DiskFreeSpace, r2.Issues[0].RuleId);
    }

    [Fact]
    public void Hysteresis_keeps_the_level_until_usage_clears_the_margin()
    {
        var p = P;   // clear margin 2
        Assert.Equal("Warning", DiskEvaluator.Evaluate(V(69), new List<VolumeSample>(), p, previousSeverity: "Warning").Severity);   // 69 > 70 - 2: still held
        Assert.Equal("Info", DiskEvaluator.Evaluate(V(67), new List<VolumeSample>(), p, previousSeverity: "Warning").Severity);      // cleared
        Assert.Equal("Critical", DiskEvaluator.Evaluate(V(84), new List<VolumeSample>(), p, previousSeverity: "Critical").Severity); // 84 > 85 - 2: held
        Assert.Equal("Warning", DiskEvaluator.Evaluate(V(82), new List<VolumeSample>(), p, previousSeverity: "Critical").Severity);  // drops to the lower level
    }

    [Fact]
    public void Zero_size_volume_is_unknown_never_healthy()
    {
        var r = DiskEvaluator.Evaluate(new VolumeSample("X:\\", 0, 0, Now), new List<VolumeSample>(), P);
        Assert.Equal(DbaStatus.Unknown, r.Status);
    }

    private static List<VolumeSample> Linear(double startUsed, double perDay, int days, double total = 1000) =>
        Enumerable.Range(0, days * 4).Select(i => { var at = Now.AddDays(-days).AddHours(i * 6); var used = startUsed + perDay * (i * 6 / 24.0); return new VolumeSample("D:\\", total, total - used, at); }).ToList();

    [Fact]
    public void Forecast_estimates_days_to_full_from_a_rising_trend()
    {
        var hist = Linear(500, 10, 10);                       // 10 GB/day for 10 days -> 600 GB used now
        var cur = new VolumeSample("D:\\", 1000, 400, Now);
        var f = DiskEvaluator.Forecast(cur, hist, new DiskPolicy());
        Assert.InRange(f.GrowthGbPerDay!.Value, 9.5, 10.5);
        Assert.InRange(f.DaysToFull!.Value, 38, 42);
    }

    [Fact]
    public void Forecast_raises_a_finding_when_the_volume_fills_soon()
    {
        var hist = Linear(500, 40, 5);                         // 700 GB used now, 300 free, 40 GB/day -> ~7.5 days
        var cur = new VolumeSample("D:\\", 1000, 300, Now);
        var r = DiskEvaluator.Evaluate(cur, hist, new DiskPolicy { WarningFreeGb = 0, CriticalFreeGb = 0, EmergencyFreeGb = 0 });
        Assert.Contains(r.Issues, i => i.RuleId == RuleIds.DiskForecast);
    }

    [Fact]
    public void Forecast_needs_enough_history_and_says_so()
    {
        var f = DiskEvaluator.Forecast(new VolumeSample("D:\\", 1000, 400, Now), new List<VolumeSample> { new("D:\\", 1000, 410, Now.AddHours(-1)) }, new DiskPolicy());
        Assert.Null(f.DaysToFull);
        Assert.Contains("not enough", f.Note);
        var short1 = Linear(500, 10, 1).Take(3).ToList();
        Assert.Null(DiskEvaluator.Forecast(new VolumeSample("D:\\", 1000, 400, Now), short1, new DiskPolicy { ForecastMinHistoryHours = 48 }).DaysToFull);
    }

    [Fact]
    public void Flat_or_shrinking_volume_has_no_days_to_full()
    {
        var hist = Linear(500, 0, 5);
        Assert.Null(DiskEvaluator.Forecast(new VolumeSample("D:\\", 1000, 500, Now), hist, new DiskPolicy()).DaysToFull);
        var shrinking = Linear(500, -5, 5);
        Assert.Null(DiskEvaluator.Forecast(new VolumeSample("D:\\", 1000, 525, Now), shrinking, new DiskPolicy()).DaysToFull);
    }

    [Fact]
    public void Exclusion_patterns_and_wildcards()
    {
        Assert.True(DiskEvaluator.IsExcluded("C:\\", "C:*"));
        Assert.False(DiskEvaluator.IsExcluded("D:\\", "C:*"));
        Assert.True(Wildcard.IsMatch("rsvr_main", "RSVR_*"));
        Assert.True(Wildcard.AnyMatch("ReportServer", "foo, ReportServer*"));
        Assert.False(Wildcard.AnyMatch("Sales", ""));
    }
}
