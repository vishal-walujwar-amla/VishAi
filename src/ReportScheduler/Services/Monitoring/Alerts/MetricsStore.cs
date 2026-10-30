using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Alerts;

/// <summary>One point of a chart: the average (and the peak) of the samples in a time bucket.</summary>
public sealed class HistoryPoint
{
    public DateTime T { get; set; }
    public double? Cpu { get; set; }
    public double? CpuMax { get; set; }
    public double? Memory { get; set; }
    public double? OsMemUsed { get; set; }
    public double? DataIo { get; set; }
    public double? LogWrite { get; set; }
    public double? Worker { get; set; }
    public double? MinDiskFree { get; set; }
    public double? LogUsed { get; set; }
    public double? BatchReqSec { get; set; }
    public int? Ple { get; set; }
    public int? Sessions { get; set; }
    public int? Active { get; set; }
    public int? Blocked { get; set; }
    public int? LongestSec { get; set; }
    public int? Connections { get; set; }
    public int? Deadlocks { get; set; }
    public byte State { get; set; }
}

/// <summary>Writes the health samples that drive the charts, serves them back (bucketed), and deletes old ones.</summary>
public sealed class MetricsStore
{
    private readonly IServiceScopeFactory _scopes;
    private readonly MonitorOptions _opt;
    private readonly ILogger<MetricsStore> _log;
    private DateTime _lastPurge = DateTime.MinValue;

    public MetricsStore(IServiceScopeFactory scopes, IOptions<MonitorOptions> opt, ILogger<MetricsStore> log)
    {
        _scopes = scopes; _opt = opt.Value; _log = log;
    }

    public async Task WriteAsync(IReadOnlyCollection<MonitorSample> samples, CancellationToken ct)
    {
        if (samples.Count == 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.MonitorSamples.AddRange(samples);
            await db.SaveChangesAsync(ct);

            if ((DateTime.UtcNow - _lastPurge).TotalMinutes >= 60)
            {
                _lastPurge = DateTime.UtcNow;
                var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _opt.RetentionDays));
                await db.MonitorSamples.Where(s => s.SampledUtc < cutoff).ExecuteDeleteAsync(ct);
                var alertCutoff = DateTime.UtcNow.AddDays(-Math.Max(30, _opt.RetentionDays * 3));
                await db.MonitorAlerts.Where(a => a.ClosedUtc != null && a.ClosedUtc < alertCutoff).ExecuteDeleteAsync(ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not store the monitoring samples.");   // charts lose a point; polling goes on
        }
    }

    /// <summary>Samples between <paramref name="from"/> and <paramref name="to"/>, averaged into at most <paramref name="maxPoints"/> buckets.</summary>
    public async Task<List<HistoryPoint>> HistoryAsync(int targetId, DateTime from, DateTime to, int maxPoints, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.MonitorSamples.AsNoTracking()
            .Where(s => s.TargetId == targetId && s.SampledUtc >= from && s.SampledUtc <= to)
            .OrderBy(s => s.SampledUtc).ToListAsync(ct);
        return Bucket(rows, from, to, maxPoints);
    }

    /// <summary>Pure bucketing, unit-tested: averages every metric per bucket, keeps the CPU peak and the worst state.</summary>
    public static List<HistoryPoint> Bucket(IReadOnlyList<MonitorSample> rows, DateTime from, DateTime to, int maxPoints)
    {
        maxPoints = Math.Clamp(maxPoints, 10, 1000);
        var span = Math.Max(1, (to - from).TotalSeconds);
        var step = Math.Max(1, (int)Math.Ceiling(span / maxPoints));
        var result = new List<HistoryPoint>();
        foreach (var g in rows.GroupBy(r => (long)((r.SampledUtc - from).TotalSeconds / step)).OrderBy(g => g.Key))
        {
            double? Avg(Func<MonitorSample, double?> f) { var v = g.Select(f).Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : Math.Round(v.Average(), 2); }
            int? AvgI(Func<MonitorSample, int?> f) { var v = g.Select(f).Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : (int)Math.Round(v.Average()); }
            int? MaxI(Func<MonitorSample, int?> f) { var v = g.Select(f).Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : v.Max(); }
            int? SumI(Func<MonitorSample, int?> f) { var v = g.Select(f).Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : v.Sum(); }
            result.Add(new HistoryPoint
            {
                T = DateTime.SpecifyKind(from.AddSeconds(g.Key * step + step / 2.0), DateTimeKind.Utc),
                Cpu = Avg(s => s.Cpu), CpuMax = g.Select(s => s.Cpu).Where(x => x.HasValue).Select(x => x!.Value).DefaultIfEmpty(double.NaN).Max() is var m && !double.IsNaN(m) ? m : null,
                Memory = Avg(s => s.Memory), OsMemUsed = Avg(s => s.OsMemUsed), DataIo = Avg(s => s.DataIo), LogWrite = Avg(s => s.LogWrite), Worker = Avg(s => s.Worker),
                MinDiskFree = Avg(s => s.MinDiskFree), LogUsed = Avg(s => s.LogUsed), BatchReqSec = Avg(s => s.BatchReqSec),
                Ple = AvgI(s => s.Ple), Sessions = AvgI(s => s.Sessions), Active = AvgI(s => s.Active), Blocked = MaxI(s => s.Blocked), LongestSec = MaxI(s => s.LongestSec),
                Connections = AvgI(s => s.Connections), Deadlocks = SumI(s => s.Deadlocks), State = g.Max(s => s.State)
            });
        }
        return result;
    }
}
