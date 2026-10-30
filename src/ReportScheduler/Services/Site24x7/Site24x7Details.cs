using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Site24x7;

/// <summary>One report read live from Site24x7 for the detail views. <see cref="Data"/> is the "data" part of the answer as Site24x7 sent it.</summary>
public sealed record Site24x7Section(string Key, string Title, string Path, bool Ok, string? Error, JsonElement? Data);

/// <summary>
/// Everything Site24x7 offers about one monitor, and about the whole account, read live and read-only. Each report is fetched on its own: a report the
/// account does not have (plan, scope or monitor type) shows its error and the others still load. The data is passed on as Site24x7 sent it, so no field
/// is dropped by mapping.
/// </summary>
public sealed partial class Site24x7Service
{
    [GeneratedRegex(@"^[0-9]{1,30}$")] private static partial Regex MonitorIdRx();

    public static bool IsMonitorId(string? id) => id is not null && MonitorIdRx().IsMatch(id);

    /// <summary>The reports of one monitor for a period.</summary>
    public static IReadOnlyList<(string Key, string Title, string Path)> MonitorReports(string id, int period, DateTime todayUtc)
    {
        var m = Uri.EscapeDataString(id);
        return new List<(string, string, string)>
        {
            ("config", "Configuration", $"/api/monitors/{m}"),
            ("status", "Current status by location", $"/api/current_status/{m}"),
            ("summary", "Summary", $"/api/reports/summary/{m}?period={period}"),
            ("availability", "Availability", $"/api/reports/availability_summary/{m}?period={period}"),
            ("performance", "Performance (response time)", $"/api/reports/performance/{m}?period={period}"),
            ("outages", "Outages", $"/api/reports/outage/{m}?period={period}"),
            ("logs", "Poll logs (today, UTC)", $"/api/reports/log_reports/{m}?date={todayUtc:yyyy-MM-dd}"),
        };
    }

    /// <summary>The account-wide reports.</summary>
    public static IReadOnlyList<(string Key, string Title, string Path)> AccountReports(int period, DateTime todayUtc) => new List<(string, string, string)>
    {
        ("outages", "Outages of every monitor", $"/api/reports/outage?period={period}"),
        ("groups", "Monitor groups", "/api/monitor_groups"),
        ("maintenance", "Maintenance windows", "/api/maintenance"),
        ("alerts", "Alert logs (today, UTC)", $"/api/alert_logs?date={todayUtc:yyyy-MM-dd}"),
        ("thresholds", "Threshold profiles", "/api/threshold_profiles"),
        ("locations", "Location profiles", "/api/location_profiles"),
        ("notifications", "Notification profiles", "/api/notification_profiles"),
    };

    public async Task<List<Site24x7Section>> MonitorDetailAsync(string monitorId, int? period, CancellationToken ct)
    {
        if (!IsMonitorId(monitorId)) throw new InvalidOperationException("Unknown monitor.");
        var s = await GetSettingsAsync(ct);
        if (!IsConfigured(s)) throw new InvalidOperationException("Site24x7 is not configured yet.");
        return await ReadAllAsync(s, MonitorReports(monitorId, Periods.All.Any(p => p.Id == period) ? period!.Value : s.Period, DateTime.UtcNow), ct);
    }

    public async Task<List<Site24x7Section>> AccountOverviewAsync(int? period, CancellationToken ct)
    {
        var s = await GetSettingsAsync(ct);
        if (!IsConfigured(s)) throw new InvalidOperationException("Site24x7 is not configured yet.");
        return await ReadAllAsync(s, AccountReports(Periods.All.Any(p => p.Id == period) ? period!.Value : s.Period, DateTime.UtcNow), ct);
    }

    private async Task<List<Site24x7Section>> ReadAllAsync(Data.Site24x7Settings s, IReadOnlyList<(string Key, string Title, string Path)> reports, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(3);
        var tasks = reports.Select(async r =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var doc = await GetAsync(s, r.Path, ct);
                var data = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("data", out var d) ? d.Clone() : doc.RootElement.Clone();
                return new Site24x7Section(r.Key, r.Title, r.Path.Split('?')[0], true, null, data);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return new Site24x7Section(r.Key, r.Title, r.Path.Split('?')[0], false, ex.GetBaseException().Message, null); }
            finally { gate.Release(); }
        }).ToList();
        return (await Task.WhenAll(tasks)).ToList();
    }
}
