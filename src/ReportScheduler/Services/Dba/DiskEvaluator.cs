using System.Globalization;

namespace ReportScheduler.Services.Dba;

/// <summary>One sample of one volume.</summary>
public sealed record VolumeSample(string Volume, double TotalGb, double FreeGb, DateTime AtUtc)
{
    public double UsedPct => TotalGb <= 0 ? 0 : Math.Round((TotalGb - FreeGb) / TotalGb * 100, 2);
}

public sealed record DiskIssue(string RuleId, string Volume, string Severity, string Status, string Title, string Summary, Dictionary<string, string> Observed);

public sealed class DiskResult
{
    public string Volume { get; init; } = "";
    public double TotalGb { get; init; }
    public double FreeGb { get; init; }
    public double UsedPct { get; init; }
    /// <summary>Healthy | Warning | Critical (Emergency shows as Critical with severity Emergency).</summary>
    public string Status { get; set; } = DbaStatus.Healthy;
    public string Severity { get; set; } = DbaSeverity.Info;
    public double? GrowthGbPerDay { get; set; }
    public double? DaysToFull { get; set; }
    public string ForecastNote { get; set; } = "";
    public List<DiskIssue> Issues { get; } = new();
}

/// <summary>
/// Deterministic disk rules. One result (and so one incident) per volume, whatever the number of databases on it.
/// The level is the worst of the percentage rule and the absolute-free-space rule; hysteresis keeps a level until usage falls clearly below it.
/// </summary>
public static class DiskEvaluator
{
    /// <param name="history">Earlier samples of the same volume, oldest first, newest last (excluding <paramref name="current"/>).</param>
    /// <param name="previousSeverity">The severity currently reported for this volume, used for hysteresis. Null when none.</param>
    public static DiskResult Evaluate(VolumeSample current, IReadOnlyList<VolumeSample> history, DiskPolicy p, string? previousSeverity = null)
    {
        var r = new DiskResult { Volume = current.Volume, TotalGb = current.TotalGb, FreeGb = current.FreeGb, UsedPct = current.UsedPct };
        if (current.TotalGb <= 0) { r.Status = DbaStatus.Unknown; r.ForecastNote = "Volume size is not available."; return r; }

        var pctLevel = LevelByPercent(current.UsedPct, p, 0);
        var freeLevel = LevelByFree(current.FreeGb, p);
        var level = DbaSeverity.Max(pctLevel, freeLevel);

        // Hysteresis: a level that was already reported is kept until usage is below its threshold by the clear margin.
        if (DbaSeverity.Rank(previousSeverity) > DbaSeverity.Rank(level) && DbaSeverity.Rank(previousSeverity) > 0)
        {
            var held = LevelByPercent(current.UsedPct, p, p.ClearMarginPct);
            held = DbaSeverity.Max(held, freeLevel);
            level = DbaSeverity.Rank(held) >= DbaSeverity.Rank(previousSeverity) ? previousSeverity! : DbaSeverity.Max(level, held);
        }

        r.Severity = level;
        r.Status = DbaSeverity.ToStatus(level);

        var forecast = Forecast(current, history, p);
        r.GrowthGbPerDay = forecast.GrowthGbPerDay; r.DaysToFull = forecast.DaysToFull; r.ForecastNote = forecast.Note;

        var observed = new Dictionary<string, string>
        {
            ["Volume"] = current.Volume, ["Used"] = current.UsedPct.ToString("0.0", CultureInfo.InvariantCulture) + "%",
            ["Free"] = current.FreeGb.ToString("0.0", CultureInfo.InvariantCulture) + " GB", ["Total"] = current.TotalGb.ToString("0.0", CultureInfo.InvariantCulture) + " GB"
        };
        if (level != DbaSeverity.Info)
        {
            var pctOnly = DbaSeverity.Rank(pctLevel) >= DbaSeverity.Rank(freeLevel);
            r.Issues.Add(new DiskIssue(pctOnly ? RuleIds.DiskUtilization : RuleIds.DiskFreeSpace, current.Volume, level, DbaSeverity.ToStatus(level),
                $"Volume {current.Volume} is {current.UsedPct:0}% full ({level})",
                pctOnly ? $"{current.UsedPct:0.0}% used ({current.FreeGb:0.0} GB free of {current.TotalGb:0.0} GB). Thresholds: Warning > {p.WarningUsedPct:0}%, Critical > {p.CriticalUsedPct:0}%, Emergency > {p.EmergencyUsedPct:0}%."
                        : $"Only {current.FreeGb:0.0} GB free of {current.TotalGb:0.0} GB. Absolute thresholds: Warning < {p.WarningFreeGb:0} GB, Critical < {p.CriticalFreeGb:0} GB, Emergency < {p.EmergencyFreeGb:0} GB.",
                observed));
        }
        if (forecast.DaysToFull is { } d && p.ForecastEnabled)
        {
            var fs = d <= p.ForecastCriticalDays ? DbaSeverity.Critical : d <= p.ForecastWarningDays ? DbaSeverity.Warning : DbaSeverity.Info;
            if (fs != DbaSeverity.Info)
            {
                var o2 = new Dictionary<string, string>(observed) { ["Growth"] = $"{forecast.GrowthGbPerDay:0.00} GB/day", ["Days to full"] = d.ToString("0", CultureInfo.InvariantCulture) };
                r.Issues.Add(new DiskIssue(RuleIds.DiskForecast, current.Volume, fs, DbaSeverity.ToStatus(fs), $"Volume {current.Volume} is forecast to fill in about {d:0} days",
                    $"At the observed growth of {forecast.GrowthGbPerDay:0.00} GB/day (linear trend over {forecast.Note}), the {current.FreeGb:0.0} GB free will be used in about {d:0} days. This is a trend estimate, not a guarantee.", o2));
            }
        }
        return r;
    }

    public static string LevelByPercent(double usedPct, DiskPolicy p, double margin)
    {
        if (usedPct > p.EmergencyUsedPct - margin) return DbaSeverity.Emergency;
        if (usedPct > p.CriticalUsedPct - margin) return DbaSeverity.Critical;
        if (usedPct > p.WarningUsedPct - margin) return DbaSeverity.Warning;
        return DbaSeverity.Info;
    }

    public static string LevelByFree(double freeGb, DiskPolicy p)
    {
        if (p.EmergencyFreeGb > 0 && freeGb < p.EmergencyFreeGb) return DbaSeverity.Emergency;
        if (p.CriticalFreeGb > 0 && freeGb < p.CriticalFreeGb) return DbaSeverity.Critical;
        if (p.WarningFreeGb > 0 && freeGb < p.WarningFreeGb) return DbaSeverity.Warning;
        return DbaSeverity.Info;
    }

    /// <summary>Least-squares trend of used space over the history. Only reported when there is enough history and the trend is rising.</summary>
    public static (double? GrowthGbPerDay, double? DaysToFull, string Note) Forecast(VolumeSample current, IReadOnlyList<VolumeSample> history, DiskPolicy p)
    {
        if (!p.ForecastEnabled) return (null, null, "forecast switched off");
        var all = history.Append(current).Where(s => s.TotalGb > 0).OrderBy(s => s.AtUtc).ToList();
        if (all.Count < 3) return (null, null, "not enough samples yet");
        var span = (all[^1].AtUtc - all[0].AtUtc).TotalHours;
        if (span < p.ForecastMinHistoryHours) return (null, null, $"history is {span:0} h; {p.ForecastMinHistoryHours} h needed");
        var t0 = all[0].AtUtc;
        var xs = all.Select(s => (s.AtUtc - t0).TotalDays).ToArray();
        var ys = all.Select(s => s.TotalGb - s.FreeGb).ToArray();
        var mx = xs.Average(); var my = ys.Average();
        var den = xs.Sum(x => (x - mx) * (x - mx));
        if (den <= 0) return (null, null, "no time spread");
        var slope = xs.Zip(ys, (x, y) => (x - mx) * (y - my)).Sum() / den;   // GB per day
        var note = $"{span / 24:0.0} days, {all.Count} samples";
        if (slope <= 0.01) return (Math.Max(0, slope), null, note + ", not growing");
        return (slope, current.FreeGb / slope, note);
    }

    public static bool IsExcluded(string volume, string patterns)
    {
        if (string.IsNullOrWhiteSpace(patterns)) return false;
        foreach (var raw in patterns.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Wildcard.IsMatch(volume, raw)) return true;
        return false;
    }
}

/// <summary>Case-insensitive * and ? matching, used for database / volume / job patterns.</summary>
public static class Wildcard
{
    public static bool IsMatch(string text, string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return false;
        var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(text, rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    public static bool AnyMatch(string text, string? patterns) =>
        !string.IsNullOrWhiteSpace(patterns) && patterns.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(p => IsMatch(text, p));
}
