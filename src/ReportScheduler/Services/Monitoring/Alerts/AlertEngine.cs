using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Alerts;

/// <summary>Alert thresholds: appsettings defaults overridden by what is saved on the Monitoring settings page. Cached, so polling never waits on the database.</summary>
public sealed class MonitorSettingsService
{
    private const int RowId = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IServiceScopeFactory _scopes;
    private readonly MonitorOptions _opt;
    private AlertThresholds _cached;
    private DateTime _loadedUtc = DateTime.MinValue;
    private readonly object _gate = new();

    public MonitorSettingsService(IServiceScopeFactory scopes, IOptions<MonitorOptions> opt)
    {
        _scopes = scopes; _opt = opt.Value; _cached = Defaults();
    }

    public AlertThresholds Defaults() { var d = AlertThresholds.FromOptions(_opt); d.Normalize(); return d; }

    public async Task<AlertThresholds> GetAsync(CancellationToken ct, bool force = false)
    {
        lock (_gate) if (!force && (DateTime.UtcNow - _loadedUtc).TotalSeconds < 45) return _cached;
        AlertThresholds loaded;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.MonitorSettings.AsNoTracking().FirstOrDefaultAsync(r => r.Id == RowId, ct);
            loaded = row is null ? Defaults() : (JsonSerializer.Deserialize<AlertThresholds>(row.Json, Json) ?? Defaults());
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { lock (_gate) return _cached; }
        loaded.Normalize();
        lock (_gate) { _cached = loaded; _loadedUtc = DateTime.UtcNow; return _cached; }
    }

    public async Task SaveAsync(AlertThresholds t, CancellationToken ct)
    {
        t.Normalize();
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.MonitorSettings.FirstOrDefaultAsync(r => r.Id == RowId, ct);
        if (row is null) { row = new MonitorSettingRow { Id = RowId }; db.MonitorSettings.Add(row); }
        row.Json = JsonSerializer.Serialize(t, Json); row.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        lock (_gate) { _cached = t; _loadedUtc = DateTime.UtcNow; }
    }
}

/// <summary>Opens, updates and resolves alerts from the conditions found on each poll, and tells people about the important ones.</summary>
public sealed class AlertEngine
{
    private static readonly JsonSerializerOptions EvJson = new(JsonSerializerDefaults.Web);
    internal static string? EvidenceOf(AlertCandidate c)
    {
        if (c.Evidence is null) return null;
        var json = JsonSerializer.Serialize(c.Evidence, EvJson);
        return json.Length <= 60_000 ? json : null;      // far more than a person reads; never let one alert bloat the table
    }
    private sealed class Track { public int Hits; public int Misses; public int Severity; }

    private readonly IServiceScopeFactory _scopes;
    private readonly MonitorSettingsService _settings;
    private readonly ILogger<AlertEngine> _log;
    private readonly ConcurrentDictionary<(int Target, string Kind, string Key), Track> _tracks = new();

    public AlertEngine(IServiceScopeFactory scopes, MonitorSettingsService settings, ILogger<AlertEngine> log)
    {
        _scopes = scopes; _settings = settings; _log = log;
    }

    /// <summary>
    /// Feed one poll's conditions. <paramref name="reachable"/> false means "we could not read the server": the only thing we can say is that it is down,
    /// and existing alerts are neither confirmed nor cleared by silence.
    /// </summary>
    public async Task ProcessAsync(int targetId, string targetName, IReadOnlyList<AlertCandidate> candidates, bool reachable, CancellationToken ct)
    {
        var t = await _settings.GetAsync(ct);
        if (!t.AlertsEnabled) return;

        var now = DateTime.UtcNow;
        // one alert per kind and key: if a rule produced the same one twice (e.g. a volume listed twice), the most severe wins instead of failing the whole poll
        candidates = candidates.GroupBy(c => (c.Kind, c.Key)).Select(g => g.OrderByDescending(c => c.Severity).First()).ToList();
        var seen = candidates.ToDictionary(c => (c.Kind, c.Key));
        var opened = new List<MonitorAlert>();
        var resolved = new List<MonitorAlert>();

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var open = await db.MonitorAlerts.Where(a => a.TargetId == targetId && a.ClosedUtc == null).ToListAsync(ct);

        // Alerts still open from before a restart have no tracker yet: treat them as "seen once not firing" so a stale one can still resolve.
        foreach (var a in open)
            _tracks.GetOrAdd((targetId, a.Kind, a.AlertKey), _ => new Track { Hits = 0, Misses = 0, Severity = a.Severity == "crit" ? 2 : 1 });

        foreach (var c in candidates)
        {
            var tr = _tracks.GetOrAdd((targetId, c.Kind, c.Key), _ => new Track());
            tr.Hits++; tr.Misses = 0; tr.Severity = c.Severity;
            var needed = c.Kind == "offline" ? t.OfflinePolls : c.Kind == "cpu" ? t.CpuSustainPolls : t.SustainPolls;
            if (tr.Hits < needed) continue;

            var existing = open.FirstOrDefault(a => a.Kind == c.Kind && a.AlertKey == c.Key);
            if (existing is null)
            {
                var a = new MonitorAlert
                {
                    TargetId = targetId, TargetName = targetName, Kind = c.Kind, AlertKey = c.Key, Severity = c.SeverityName, Title = c.Title,
                    Detail = c.Detail, Value = c.Value, OpenedUtc = now, LastSeenUtc = now, EvidenceJson = EvidenceOf(c)
                };
                db.MonitorAlerts.Add(a); open.Add(a); opened.Add(a);
            }
            else
            {
                if (existing.Severity != c.SeverityName && c.Severity >= 2) { existing.Notified = false; existing.ClearedUtc = null; existing.ClearedBy = null; existing.AckedUtc = null; existing.AckedBy = null; opened.Add(existing); }   // escalated to critical: show it and tell people again
                existing.Severity = c.SeverityName; existing.Title = c.Title; existing.Detail = c.Detail; existing.Value = c.Value; existing.EvidenceJson = EvidenceOf(c);
                existing.LastSeenUtc = now; existing.Occurrences++;
            }
        }

        if (reachable)
        {
            foreach (var key in _tracks.Keys.Where(k => k.Target == targetId && !seen.ContainsKey((k.Kind, k.Key))).ToList())
            {
                var tr = _tracks[key];
                tr.Hits = 0; tr.Misses++;
                if (tr.Misses < t.ResolvePolls) continue;
                foreach (var a in open.Where(a => a.Kind == key.Kind && a.AlertKey == key.Key).ToList())
                {
                    a.ClosedUtc = now; open.Remove(a); resolved.Add(a);
                }
                _tracks.TryRemove(key, out _);
            }
        }
        else
        {
            // Server unreachable: keep trackers of other conditions untouched, but reset hit counters of conditions we could not observe.
            foreach (var key in _tracks.Keys.Where(k => k.Target == targetId && k.Kind != "offline" && !seen.ContainsKey((k.Kind, k.Key))).ToList())
                if (_tracks.TryGetValue(key, out var tr)) tr.Hits = 0;
        }

        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);

        // A resolved alert is cleared from the list after a day (the e-mail "resolved" notice has gone out by then).
        if (resolved.Count > 0 || now.Minute % 10 == 0)
        {
            var cutoff = now.AddHours(-24);
            var stale = await db.MonitorAlerts.Where(a => a.TargetId == targetId && a.ClosedUtc != null && a.ClosedUtc < cutoff && (a.ResolvedNotified || !a.Notified)).ToListAsync(ct);
            if (stale.Count > 0) { db.MonitorAlerts.RemoveRange(stale); await db.SaveChangesAsync(ct); }
        }

        // VISHAI_SUPPRESS_ALERT_EMAIL=1 keeps automated test runs from e-mailing real recipients.
        if (t.EmailEnabled && !string.IsNullOrWhiteSpace(t.Emails) && Environment.GetEnvironmentVariable("VISHAI_SUPPRESS_ALERT_EMAIL") != "1")
        {
            var notify = opened.Where(a => !a.Notified && a.ClearedUtc is null && (a.Severity == "crit" || t.EmailOnWarning)).ToList();
            var gone = resolved.Where(a => a.Notified && !a.ResolvedNotified).ToList();
            if (notify.Count > 0 || gone.Count > 0)
            {
                try
                {
                    var mail = scope.ServiceProvider.GetRequiredService<AlertNotifier>();
                    await mail.SendAsync(t, targetName, notify, gone, ct);
                    foreach (var a in notify) a.Notified = true;
                    foreach (var a in gone) a.ResolvedNotified = true;
                    await db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Could not send the alert e-mail for {Server}.", targetName);
                }
            }
        }
    }

    public void Forget(int targetId)
    {
        foreach (var k in _tracks.Keys.Where(k => k.Target == targetId).ToList()) _tracks.TryRemove(k, out _);
    }
}

/// <summary>Sends alert e-mails through the SMTP settings of the Configure page.</summary>
public class AlertNotifier
{
    private readonly EmailSender _email;
    public AlertNotifier(EmailSender email) => _email = email;

    public static string[] Recipients(string? emails) =>
        (emails ?? "").Split(new[] { ';', ',', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>The same facts the Alerts page shows (which databases, which session, what to do), so the e-mail alone is enough to start working.</summary>
    internal static string EvidenceHtml(MonitorAlert a)
    {
        if (string.IsNullOrEmpty(a.EvidenceJson)) return "";
        AlertEvidence? ev;
        try { ev = JsonSerializer.Deserialize<AlertEvidence>(a.EvidenceJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)); } catch (JsonException) { return ""; }
        if (ev is null) return "";
        static string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(ev.Why)) sb.Append($"<br><i>{E(ev.Why)}</i>");
        if (ev.Rows.Count > 0 && ev.Columns.Length > 0)
        {
            sb.Append("<table style=\"border-collapse:collapse;font-size:12px;margin:6px 0\" cellpadding=\"3\" border=\"1\"><tr>" + string.Concat(ev.Columns.Select(c => $"<th align=\"left\">{E(c)}</th>")) + "</tr>");
            foreach (var r in ev.Rows.Take(10)) sb.Append("<tr>" + string.Concat(r.Select(c => $"<td>{E(c)}</td>")) + "</tr>");
            sb.Append("</table>");
        }
        if (ev.Steps.Count > 0) sb.Append("<br><b>What to do</b><ol style=\"margin:2px 0\">" + string.Concat(ev.Steps.Select(st => $"<li>{E(st.Text)}{(string.IsNullOrWhiteSpace(st.Sql) ? "" : $"<br><code>{E(st.Sql)}</code>")}</li>")) + "</ol>");
        return sb.ToString();
    }

    public virtual async Task SendAsync(AlertThresholds t, string server, IReadOnlyList<MonitorAlert> opened, IReadOnlyList<MonitorAlert> resolved, CancellationToken ct)
    {
        var to = Recipients(t.Emails);
        if (to.Length == 0) return;
        var crit = opened.Any(a => a.Severity == "crit");
        var subject = opened.Count > 0
            ? $"[{(crit ? "CRITICAL" : "Warning")}] {server}: {opened[0].Title}" + (opened.Count > 1 ? $" (+{opened.Count - 1} more)" : "")
            : $"[Resolved] {server}: {resolved[0].Title}" + (resolved.Count > 1 ? $" (+{resolved.Count - 1} more)" : "");
        static string H(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        var body = new System.Text.StringBuilder($"<h3 style=\"font-family:Segoe UI,Arial\">{H(server)}</h3><table style=\"font-family:Segoe UI,Arial;font-size:14px\" cellpadding=\"4\">");
        foreach (var a in opened)
            body.Append($"<tr><td style=\"color:{(a.Severity == "crit" ? "#b91c1c" : "#b45309")};vertical-align:top\"><b>{(a.Severity == "crit" ? "CRITICAL" : "Warning")}</b></td><td><b>{H(a.Title)}</b><br>{H(a.Detail)}{EvidenceHtml(a)}<br><small>since {a.OpenedUtc:yyyy-MM-dd HH:mm} UTC</small></td></tr>");
        foreach (var a in resolved)
            body.Append($"<tr><td style=\"color:#15803d\"><b>Resolved</b></td><td>{H(a.Title)}<br><small>cleared at {a.ClosedUtc:yyyy-MM-dd HH:mm} UTC after {(a.ClosedUtc - a.OpenedUtc)?.TotalMinutes:0} min</small></td></tr>");
        body.Append("</table><p style=\"font-family:Segoe UI,Arial;color:#6b7280;font-size:12px\">Sent by the VishAi DBA tool. Change who gets these on Monitoring → Settings.</p>");
        await _email.SendAsync(to, Array.Empty<string>(), subject, body.ToString(), Array.Empty<EmailAttachment>(), ct);
    }
}
