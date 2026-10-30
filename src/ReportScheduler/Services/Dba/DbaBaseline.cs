using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

public sealed record BaselineBucket(int Bucket, int N, double P50, double P90, double P95, double Mad);
public sealed record BaselineDeviation(string Direction, double Latest, double Threshold, BaselineBucket Bucket);

/// <summary>
/// What is normal for a metric at this time of day or week, from its own history. Needs days of data before it says anything (fewer than three days: no baseline).
/// Percentiles and the median absolute deviation are used because they are not thrown off by the odd spike the way an average is.
/// </summary>
public static class BaselineEngine
{
    public const int MinSamplesPerBucket = 5;
    public static string KindFor(double spanDays, int minDays = 3) => spanDays >= 14 ? "HourOfWeek" : spanDays >= minDays ? "HourOfDay" : "None";
    public static int BucketOf(DateTime local, string kind) => kind == "HourOfWeek" ? (int)local.DayOfWeek * 24 + local.Hour : local.Hour;
    public static string BucketLabel(int bucket, string kind) => kind == "HourOfWeek" ? $"{(DayOfWeek)(bucket / 24)} {bucket % 24:00}:00" : $"{bucket:00}:00";

    public static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        if (sorted.Count == 1) return sorted[0];
        var rank = p * (sorted.Count - 1); var lo = (int)Math.Floor(rank); var hi = (int)Math.Ceiling(rank);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
    }

    public static (string Kind, List<BaselineBucket> Buckets) Compute(IReadOnlyList<(DateTime Local, double Value)> points, double spanDays, int minDays = 3)
    {
        var kind = KindFor(spanDays, minDays);
        if (kind == "None" || points.Count == 0) return ("None", new List<BaselineBucket>());
        var list = new List<BaselineBucket>();
        foreach (var g in points.GroupBy(p => BucketOf(p.Local, kind)))
        {
            if (g.Count() < MinSamplesPerBucket) continue;
            var v = g.Select(x => x.Value).OrderBy(x => x).ToList();
            var med = Percentile(v, 0.5);
            var mad = Percentile(v.Select(x => Math.Abs(x - med)).OrderBy(x => x).ToList(), 0.5);
            list.Add(new BaselineBucket(g.Key, v.Count, Math.Round(med, 3), Math.Round(Percentile(v, 0.9), 3), Math.Round(Percentile(v, 0.95), 3), Math.Round(mad, 3)));
        }
        return (kind, list.OrderBy(b => b.Bucket).ToList());
    }

    /// <summary>
    /// "Unusually high": every one of the last <paramref name="needed"/> values is at or above both the 95th percentile times <paramref name="factor"/> and the median plus five robust deviations,
    /// and above an absolute floor (a metric that doubles from 2% to 4% is not news). "Unusually low" is only judged when asked for: a busy server that falls silent.
    /// </summary>
    public static BaselineDeviation? Evaluate(IReadOnlyList<double> recent, BaselineBucket? b, int needed, double factor, double floor, bool checkLow = false)
    {
        if (b is null || b.N < MinSamplesPerBucket || recent.Count < needed || needed < 1) return null;
        var tail = recent.Skip(recent.Count - needed).ToList();
        var high = Math.Max(b.P95 * factor, b.P50 + 5 * 1.4826 * b.Mad);
        if (tail.All(v => v >= high && v >= floor)) return new BaselineDeviation("High", tail[^1], high, b);
        if (checkLow && b.P50 >= 5 && tail.All(v => v <= b.P50 * 0.1)) return new BaselineDeviation("Low", tail[^1], b.P50 * 0.1, b);
        return null;
    }
}

public sealed partial class DbaCollectionService
{
    public static readonly (string Metric, string Scope, string Label, string Unit)[] BaselinedFixed =
    {
        ("cpu.sql_pct", "", "SQL Server CPU", "%"), ("perf.batch_requests_per_sec", "", "Batch requests per second", "/s"), ("conn.user", "", "User connections", "")
    };

    /// <summary>Computes baselines from the history already stored in the application database. It never connects to the monitored server.</summary>
    private async Task<CollectorOutcome> BaselineAsync(DbaCollectContext ctx, CancellationToken ct)
    {
        var tid = ctx.Target.Id; var now = DateTime.UtcNow;
        var p = (await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, tid, ctx.Profile.Environment, ct))(null);
        var from = now.AddDays(-28);
        var samples = await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == tid && m.CollectedUtc >= from && (m.Metric == "cpu.sql_pct" || m.Metric == "perf.batch_requests_per_sec" || m.Metric == "conn.user" || m.Metric == "az.db" || m.Metric == "az.pool" || m.Metric == "az.mi"))
            .Select(m => new { m.Metric, m.Scope, m.CollectedUtc, m.Value }).ToListAsync(ct);
        var zone = DbaTime.FindZone(ctx.Profile.ServerTimeZoneId) ?? DbaTime.FindZone(ctx.Profile.ScheduleTimeZoneId);
        var offset = ctx.Info?.ServerUtcOffsetMinutes ?? 0;
        var existing = await _db.DbaBaselines.Where(b => b.TargetId == tid).ToListAsync(ct);
        var rows = 0;
        foreach (var g in samples.GroupBy(s => (s.Metric, s.Scope)))
        {
            var span = (g.Max(x => x.CollectedUtc) - g.Min(x => x.CollectedUtc)).TotalDays;
            var (kind, buckets) = p.BaselineEnabled ? BaselineEngine.Compute(g.Select(x => (DbaTime.UtcToLocal(x.CollectedUtc, zone, offset), x.Value)).ToList(), span, p.BaselineMinHistoryDays) : ("None", new List<BaselineBucket>());
            _db.DbaBaselines.RemoveRange(existing.Where(e => e.Metric == g.Key.Metric && e.Scope == g.Key.Scope));
            foreach (var b in buckets) { _db.DbaBaselines.Add(new DbaBaseline { TargetId = tid, Metric = g.Key.Metric, Scope = g.Key.Scope, Kind = kind, Bucket = b.Bucket, N = b.N, P50 = b.P50, P90 = b.P90, P95 = b.P95, Mad = b.Mad, ComputedUtc = now }); rows++; }
        }
        await _db.SaveChangesAsync(ct);
        return CollectorOutcome.Ok(rows, now);
    }
}

public sealed partial class DbaEvaluationService
{
    private static string BaselineLabel(string metric, string scope) => metric switch
    {
        "cpu.sql_pct" => "SQL Server CPU", "perf.batch_requests_per_sec" => "Batch requests per second", "conn.user" => "User connections",
        "az.db" => $"CPU of database {scope}", "az.pool" => $"CPU of pool {scope}", "az.mi" => "CPU of the managed instance", _ => metric
    };

    /// <summary>Deviation from the usual for this time. Info by default (visible, never pages anyone); the policy can raise it to Warning.</summary>
    private async Task<List<FindingCandidate>?> BaselineEvalAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var p = (await _policies.ResolverAsync<PerformancePolicy>(PolicyKeys.Performance, targetId, profile.Environment, ct))(null);
        var list = new List<FindingCandidate>();
        if (!p.BaselineEnabled || info is null) return list;
        var baselines = await _db.DbaBaselines.AsNoTracking().Where(b => b.TargetId == targetId).ToListAsync(ct);
        if (baselines.Count == 0) return list;
        var zone = DbaTime.FindZone(profile.ServerTimeZoneId) ?? DbaTime.FindZone(profile.ScheduleTimeZoneId);
        var local = DbaTime.UtcToLocal(now, zone, info.ServerUtcOffsetMinutes ?? 0);
        var since = now.AddMinutes(-60);
        var recent = await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == targetId && m.CollectedUtc >= since && (m.Metric == "cpu.sql_pct" || m.Metric == "perf.batch_requests_per_sec" || m.Metric == "conn.user" || m.Metric == "az.db" || m.Metric == "az.pool" || m.Metric == "az.mi")).OrderBy(m => m.CollectedUtc).ToListAsync(ct);
        var sev = p.BaselineSeverity == "Warning" ? Downgrade(DbaSeverity.Warning, profile, a) : DbaSeverity.Info;
        foreach (var g in recent.GroupBy(r => (r.Metric, r.Scope)))
        {
            if ((now - g.Max(x => x.CollectedUtc)).TotalMinutes > 15) continue;
            var rows = baselines.Where(b => b.Metric == g.Key.Metric && b.Scope == g.Key.Scope).ToList();
            if (rows.Count == 0) continue;
            var kind = rows[0].Kind; var bucket = BaselineEngine.BucketOf(local, kind);
            var row = rows.FirstOrDefault(b => b.Bucket == bucket); if (row is null) continue;
            var b = new BaselineBucket(row.Bucket, row.N, row.P50, row.P90, row.P95, row.Mad);
            var isCpu = g.Key.Metric is "cpu.sql_pct" or "az.db" or "az.pool" or "az.mi";
            var dev = BaselineEngine.Evaluate(g.Select(x => x.Value).ToList(), b, p.BaselineSustainedSamples, p.BaselineFactor, isCpu ? p.BaselineMinCpuPct : 0, checkLow: g.Key.Metric == "perf.batch_requests_per_sec");
            if (dev is null) continue;
            var label = BaselineLabel(g.Key.Metric, g.Key.Scope);
            var title = dev.Direction == "High" ? $"{label} is unusually high for this time" : $"{label} is unusually low for this time";
            var summary = dev.Direction == "High"
                ? $"{label} is {dev.Latest:0.#}, above what is usual for {BaselineEngine.BucketLabel(bucket, kind)} (typical {b.P50:0.#}, 95% of past readings were below {b.P95:0.#}) for {p.BaselineSustainedSamples} readings in a row."
                : $"{label} is {dev.Latest:0.#}, far below what is usual for {BaselineEngine.BucketLabel(bucket, kind)} (typical {b.P50:0.#}). A busy server that falls quiet can mean an application stopped connecting.";
            var observed = new Dictionary<string, string> { ["Metric"] = label, ["Latest"] = dev.Latest.ToString("0.##", CultureInfo.InvariantCulture), ["Typical (median)"] = b.P50.ToString("0.##", CultureInfo.InvariantCulture), ["95th percentile"] = b.P95.ToString("0.##", CultureInfo.InvariantCulture), ["Alert level"] = dev.Threshold.ToString("0.##", CultureInfo.InvariantCulture), ["Past readings in this slot"] = b.N.ToString(CultureInfo.InvariantCulture), ["Slot"] = BaselineEngine.BucketLabel(bucket, kind) };
            var detail = DbaRuleCatalog.Build(RuleIds.BaselineDeviation, label, sev, b.N >= 20 ? "Medium" : "Low", observed, "history of the same metric", "baseline from stored samples", "Full", null,
                new[] { summary }, new[] { "Unusual is not the same as wrong: a planned load, a release or a seasonal peak looks the same." });
            list.Add(new FindingCandidate(RuleIds.BaselineDeviation, null, $"{g.Key.Metric}:{g.Key.Scope}", sev, DbaSeverity.ToStatus(sev) == DbaStatus.Healthy ? DbaStatus.Unknown : DbaSeverity.ToStatus(sev), detail.Confidence, title, summary, detail, 1));
        }
        return list;
    }
}
