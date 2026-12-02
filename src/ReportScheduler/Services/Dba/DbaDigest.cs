using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

public sealed record DigestTarget(string Name, string Environment, string Status, int OpenIncidents);
public sealed record DigestIncident(string Server, string? Database, string Title, string Severity, string Status, DateTime OpenedUtc);
public sealed record DigestData(string Name, string Frequency, DateTime FromUtc, DateTime ToUtc, string? Environment, List<DigestTarget> Targets, List<DigestIncident> OpenIncidents,
    int IncidentsOpened, int IncidentsResolved, int MissedBackups24h, List<string> DisksFillingSoon, int OpenRecommendations, int FailedNotifications, int StaleCollectors);

/// <summary>Builds the summary message. Pure. Like every notification it carries no credentials, connection strings, query text or file paths.</summary>
public static class DigestBuilder
{
    public static (string Subject, string Html, string Text) Build(DigestData d, string baseUrl)
    {
        var by = d.Targets.GroupBy(t => t.Status).ToDictionary(g => g.Key, g => g.Count());
        int N(string s) => by.GetValueOrDefault(s);
        var crit = d.OpenIncidents.Count(i => i.Severity is "Critical" or "Emergency"); var warn = d.OpenIncidents.Count(i => i.Severity == "Warning");
        var subject = $"VishAI DBA {d.Frequency.ToLowerInvariant()} summary: " + (d.OpenIncidents.Count == 0 ? "no open incidents" : $"{crit} critical, {warn} warning") + $" across {d.Targets.Count} server(s)" + (string.IsNullOrEmpty(d.Environment) ? "" : $" ({d.Environment})");
        var sb = new StringBuilder();
        sb.Append("<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#1b1f23\">");
        sb.Append($"<h2 style=\"margin:0 0 4px\">{H(d.Name)}</h2><div style=\"color:#6b7280\">{d.FromUtc:yyyy-MM-dd HH:mm} to {d.ToUtc:yyyy-MM-dd HH:mm} UTC</div>");
        sb.Append("<h3>Status</h3><table style=\"border-collapse:collapse\"><tr>");
        foreach (var (label, key) in new[] { ("Healthy", "Healthy"), ("Warning", "Warning"), ("Critical", "Critical"), ("Unreachable", "Unreachable"), ("Stale", "Stale"), ("Permission missing", "PermissionMissing"), ("Unknown", "Unknown"), ("In maintenance", "MaintenanceSuppressed"), ("Not monitored", "NotMonitored") })
            if (N(key) > 0) sb.Append($"<td style=\"padding:4px 14px 4px 0\"><b style=\"font-size:20px\">{N(key)}</b><br><span style=\"color:#6b7280;font-size:12px\">{H(label)}</span></td>");
        sb.Append("</tr></table>");
        sb.Append($"<p>In this period: <b>{d.IncidentsOpened}</b> incident(s) opened, <b>{d.IncidentsResolved}</b> resolved. Now open: <b>{d.OpenIncidents.Count}</b>.</p>");
        if (d.OpenIncidents.Count > 0)
        {
            sb.Append("<h3>Open incidents</h3><table style=\"border-collapse:collapse;width:100%\"><tr style=\"text-align:left;color:#6b7280;font-size:12px\"><th>Severity</th><th>Incident</th><th>Server</th><th>Open for</th><th>Status</th></tr>");
            foreach (var i in d.OpenIncidents.OrderByDescending(i => DbaSeverity.Rank(i.Severity)).ThenBy(i => i.OpenedUtc).Take(25))
                sb.Append($"<tr><td style=\"padding:3px 8px 3px 0\">{H(i.Severity)}</td><td>{H(i.Title)}{(string.IsNullOrEmpty(i.Database) ? "" : " (" + H(i.Database) + ")")}</td><td>{H(i.Server)}</td><td>{Age(d.ToUtc - i.OpenedUtc)}</td><td>{H(i.Status)}</td></tr>");
            if (d.OpenIncidents.Count > 25) sb.Append($"<tr><td colspan=\"5\" style=\"color:#6b7280\">... and {d.OpenIncidents.Count - 25} more</td></tr>");
            sb.Append("</table>");
        }
        var notes = new List<string>();
        if (d.MissedBackups24h > 0) notes.Add($"{d.MissedBackups24h} missed backup occurrence(s) in the last 24 hours.");
        if (d.DisksFillingSoon.Count > 0) notes.Add("Volumes forecast to fill soon: " + string.Join("; ", d.DisksFillingSoon.Take(8)) + ".");
        if (d.StaleCollectors > 0) notes.Add($"{d.StaleCollectors} collector(s) are stale or failing, so their areas are not Healthy.");
        if (d.FailedNotifications > 0) notes.Add($"{d.FailedNotifications} notification(s) could not be delivered.");
        if (d.OpenRecommendations > 0) notes.Add($"{d.OpenRecommendations} open recommendation(s) (index, statistics, query and configuration advice).");
        if (notes.Count > 0) sb.Append("<h3>Worth a look</h3><ul>" + string.Join("", notes.Select(n => "<li>" + H(n) + "</li>")) + "</ul>");
        var attention = d.Targets.Where(t => t.Status is not ("Healthy" or "NotMonitored")).OrderBy(t => t.Name).Take(20).ToList();
        if (attention.Count > 0) sb.Append("<h3>Servers needing attention</h3><ul>" + string.Join("", attention.Select(t => $"<li>{H(t.Name)} ({H(t.Environment)}): {H(t.Status)}</li>")) + "</ul>");
        if (!string.IsNullOrWhiteSpace(baseUrl)) sb.Append($"<p><a href=\"{H(baseUrl.TrimEnd('/'))}/Dba\">Open DBA Intelligence</a></p>");
        sb.Append("<p style=\"color:#6b7280;font-size:12px\">Sent by VishAI DBA Intelligence. Times are UTC.</p></div>");
        var text = $"DBA {d.Frequency.ToLowerInvariant()}: {d.Targets.Count} server(s): {N("Healthy")} healthy, {N("Warning")} warning, {N("Critical") + N("Unreachable")} critical/unreachable. Open incidents: {d.OpenIncidents.Count} ({crit} critical). Opened {d.IncidentsOpened}, resolved {d.IncidentsResolved}." + (string.IsNullOrWhiteSpace(baseUrl) ? "" : " " + baseUrl.TrimEnd('/') + "/Dba");
        return (subject, sb.ToString(), text.Length > 600 ? text[..600] : text);
    }

    private static string H(string s) => WebUtility.HtmlEncode(s);
    private static string Age(TimeSpan t) => t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min" : t.TotalDays < 2 ? $"{t.TotalHours:0.#} h" : $"{(int)t.TotalDays} d";
}

public sealed class DbaDigestService
{
    private readonly AppDbContext _db;
    private readonly DbaOptions _opt;
    public DbaDigestService(AppDbContext db, IOptions<DbaOptions> opt) { _db = db; _opt = opt.Value; }

    /// <summary>The most recent scheduled moment at or before <paramref name="nowUtc"/> (in the digest's time zone, DST aware). Null when the digest's schedule is invalid.</summary>
    public static DateTime? LatestDue(DbaDigest d, DateTime nowUtc)
    {
        if (!TimeOnly.TryParseExact(d.LocalTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
        var zone = DbaTime.FindZone(d.TimeZoneId);
        var localNow = DbaTime.UtcToLocal(nowUtc, zone, 0);
        if (d.Frequency == "Daily")
        {
            var due = DbaTime.LocalToUtc(localNow.Date + t.ToTimeSpan(), zone, 0);
            return due <= nowUtc ? due : DbaTime.LocalToUtc(localNow.Date.AddDays(-1) + t.ToTimeSpan(), zone, 0);
        }
        if (d.Frequency == "Weekly" && Enum.TryParse<DayOfWeek>(d.DayOfWeek, true, out var dow))
        {
            var back = ((int)localNow.DayOfWeek - (int)dow + 7) % 7;
            var due = DbaTime.LocalToUtc(localNow.Date.AddDays(-back) + t.ToTimeSpan(), zone, 0);
            return due <= nowUtc ? due : DbaTime.LocalToUtc(localNow.Date.AddDays(-back - 7) + t.ToTimeSpan(), zone, 0);
        }
        return null;
    }

    public async Task<DigestData> GatherAsync(DbaDigest d, DateTime nowUtc, CancellationToken ct)
    {
        var from = nowUtc.AddHours(d.Frequency == "Weekly" ? -24 * 7 : -24);
        var targets = await _db.TargetDatabases.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct);
        var ids = targets.Select(t => t.Id).ToList();
        var profiles = await _db.DbaTargetProfiles.AsNoTracking().Where(p => ids.Contains(p.TargetId)).ToDictionaryAsync(p => p.TargetId, ct);
        var status = await new DbaStatusService(_db, Options.Create(_opt), new DbaPolicyService(_db)).ComputeAsync(ids, nowUtc, ct);
        bool InScope(int id) => string.IsNullOrEmpty(d.Environment) || string.Equals(profiles.GetValueOrDefault(id)?.Environment ?? "Production", d.Environment, StringComparison.OrdinalIgnoreCase);
        var scoped = targets.Where(t => InScope(t.Id)).ToList(); var sids = scoped.Select(t => t.Id).ToHashSet();
        var names = scoped.ToDictionary(t => t.Id, t => t.Name);
        var incidents = await _db.DbaIncidents.AsNoTracking().Where(i => sids.Contains(i.TargetId) && (i.Status != IncidentStatus.Resolved || i.OpenedUtc >= from || i.ResolvedUtc >= from)).ToListAsync(ct);
        var gaps = await _db.DbaBackupGaps.AsNoTracking().CountAsync(g => sids.Contains(g.TargetId) && g.ScheduledUtc >= nowUtc.AddHours(-24) && (g.Status == "Missed" || g.Status == "Failed"), ct);
        var disk = await _db.DbaFindings.AsNoTracking().Where(f => sids.Contains(f.TargetId) && f.Active && f.RuleId == RuleIds.DiskForecast).ToListAsync(ct);
        var recs = await _db.DbaRecommendations.AsNoTracking().CountAsync(r => sids.Contains(r.TargetId) && r.Status == "Open", ct);
        var failed = await _db.DbaOutbox.AsNoTracking().CountAsync(o => o.Status == "Failed" || o.Status == "DeadLetter", ct);
        var stale = status.Where(s => sids.Contains(s.Key)).Sum(s => s.Value.Collectors.Count(c => c.State is "Stale" or "Failed" or "PermissionMissing"));
        return new DigestData(d.Name, d.Frequency, from, nowUtc, d.Environment,
            scoped.Select(t => new DigestTarget(t.Name, profiles.GetValueOrDefault(t.Id)?.Environment ?? "Production", status[t.Id].Status, status[t.Id].OpenIncidents)).ToList(),
            incidents.Where(i => i.Status != IncidentStatus.Resolved).Select(i => new DigestIncident(names.GetValueOrDefault(i.TargetId, "?"), i.DatabaseName, i.Title, i.Severity, i.Status, i.OpenedUtc)).ToList(),
            incidents.Count(i => i.OpenedUtc >= from), incidents.Count(i => i.ResolvedUtc >= from), gaps, disk.Select(f => $"{names.GetValueOrDefault(f.TargetId, "?")} {f.ObjectName}").ToList(), recs, failed, stale);
    }

    /// <summary>Queues every digest that has come due since it last went out. A digest missed for a long time (the service was down) is skipped, not sent late.</summary>
    public async Task<int> SendDueAsync(DateTime nowUtc, CancellationToken ct)
    {
        var sent = 0;
        foreach (var d in await _db.DbaDigests.Where(x => x.Enabled).ToListAsync(ct))
        {
            var due = LatestDue(d, nowUtc);
            if (due is null || (d.LastDueUtc is { } last && last >= due)) continue;
            var tooOld = nowUtc - due.Value > TimeSpan.FromHours(d.Frequency == "Weekly" ? 24 * 3 : 12);
            d.LastDueUtc = due;
            if (!tooOld) { await EnqueueAsync(d, nowUtc, due.Value.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture), ct); d.LastSentUtc = nowUtc; sent++; }
            await _db.SaveChangesAsync(ct);
        }
        return sent;
    }

    public async Task<(string Subject, string Html, string Text)> PreviewAsync(DbaDigest d, DateTime nowUtc, CancellationToken ct) => DigestBuilder.Build(await GatherAsync(d, nowUtc, ct), SecureUrl.OrEmpty(_opt.PublicBaseUrl));

    public async Task EnqueueAsync(DbaDigest d, DateTime nowUtc, string discriminator, CancellationToken ct)
    {
        var (subject, html, text) = await PreviewAsync(d, nowUtc, ct);
        var kind = await _db.DbaNotificationChannels.AsNoTracking().Where(c => c.Id == d.ChannelId).Select(c => c.Kind).FirstOrDefaultAsync(ct) ?? "Email";
        var groups = kind == "Email" ? new[] { d.Recipients } : PhoneNumbers.Split(d.Recipients);
        foreach (var to in groups)
            _db.DbaOutbox.Add(new DbaOutbox { ChannelId = d.ChannelId, Kind = "Digest", Subject = subject, Body = html, TextBody = text, Recipients = to, Status = "Pending", NextAttemptUtc = nowUtc, CreatedUtc = nowUtc, DedupeKey = $"digest:{d.Id}:{discriminator}" + (kind == "Email" ? "" : ":" + to) });
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { foreach (var e in _db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList()) e.State = EntityState.Detached; }   // already queued for this moment
    }
}
