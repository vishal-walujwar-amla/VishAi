using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

/// <summary>How findings group into incidents: one incident per volume, one per database and backup kind, one for availability, one per collector.</summary>
public static class IncidentKeys
{
    public static string For(DbaFinding f) => DbaRuleCatalog.Family(f.RuleId) switch
    {
        "availability" => $"{f.TargetId}|availability",
        "collectors" => $"{f.TargetId}|collector|{f.ObjectName}",
        "backup" => $"{f.TargetId}|backup|{f.DatabaseName}|{f.ObjectName}",
        "disk" => $"{f.TargetId}|disk|{f.ObjectName}",
        "perf" => $"{f.TargetId}|perf|{f.RuleId}|{f.ObjectName}",
        "blocking" => $"{f.TargetId}|{f.RuleId}|{f.ObjectName}",
        "deadlock" => $"{f.TargetId}|deadlock",
        "workers" => $"{f.TargetId}|workers|{f.ObjectName}",
        "azure" => $"{f.TargetId}|az|{f.RuleId}|{f.ObjectName}",
        "baseline" => $"{f.TargetId}|baseline|{f.ObjectName}",
        "query" => $"{f.TargetId}|query|{f.ObjectName}",
        _ => f.DedupeKey
    };
}

public static class MaintenanceMatcher
{
    public static bool Applies(DbaMaintenanceWindow w, int targetId, string environment, string? database) => w.Scope switch
    {
        "All" => true,
        "Environment" => string.Equals(w.ScopeKey, environment, StringComparison.OrdinalIgnoreCase),
        "Instance" => w.ScopeKey == PolicyResolver.InstanceKey(targetId),
        "Database" => database is not null && w.ScopeKey == PolicyResolver.DatabaseKey(targetId, database),
        _ => false
    };

    /// <summary>When the window is active at <paramref name="nowUtc"/>, the moment it ends; otherwise null.</summary>
    public static DateTime? ActiveUntil(DbaMaintenanceWindow w, DateTime nowUtc)
    {
        if (!w.Enabled) return null;
        if (w.Kind == "OneOff") return w.StartUtc is { } s && w.EndUtc is { } e && nowUtc >= s && nowUtc < e ? e : null;
        if (w.Kind != "Weekly" || string.IsNullOrWhiteSpace(w.WeeklyDays) || !TimeOnly.TryParseExact(w.WeeklyStartLocal ?? "", "HH:mm", out var start) || w.DurationMinutes is not > 0) return null;
        var zone = DbaTime.FindZone(w.TimeZoneId);
        var days = w.WeeklyDays.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim()).ToList();
        var localNow = DbaTime.UtcToLocal(nowUtc, zone, 0);
        for (var back = 0; back <= 1; back++)    // a window that started yesterday may still be running
        {
            var date = localNow.Date.AddDays(-back);
            if (!days.Any(d => date.DayOfWeek.ToString().StartsWith(d, StringComparison.OrdinalIgnoreCase) && d.Length >= 3)) continue;
            var startUtc = DbaTime.LocalToUtc(date + start.ToTimeSpan(), zone, 0);
            var endUtc = startUtc.AddMinutes(w.DurationMinutes.Value);
            if (nowUtc >= startUtc && nowUtc < endUtc) return endUtc;
        }
        return null;
    }
}

public static class RoutingMatcher
{
    public static List<DbaRoutingRule> Match(IEnumerable<DbaRoutingRule> rules, int targetId, string environment, string? database, string ruleId, string severity) =>
        rules.Where(r => r.Enabled && DbaSeverity.AtLeast(severity, r.MinSeverity)
                && (string.IsNullOrWhiteSpace(r.Environment) || string.Equals(r.Environment, environment, StringComparison.OrdinalIgnoreCase))
                && (r.TargetId is null || r.TargetId == targetId)
                && (string.IsNullOrWhiteSpace(r.DatabasePattern) || (database is not null && Wildcard.AnyMatch(database, r.DatabasePattern)))
                && (string.IsNullOrWhiteSpace(r.RuleIdPattern) || Wildcard.AnyMatch(ruleId, r.RuleIdPattern)))
            .OrderBy(r => r.Priority).ThenBy(r => r.Id).ToList();
}

/// <summary>Builds notification text. By design it carries no credentials, no connection strings, no customer data, no query text and no file paths.</summary>
public static class NotificationFormatter
{
    public static (string Subject, string Html) Build(DbaIncident inc, string kind, string targetName, string environment, RecommendationDetail? detail, string baseUrl, string? note = null)
    {
        var tag = kind switch { "Recovered" => "RESOLVED", "Escalated" => "ESCALATED", "Reminder" => "REMINDER", "Test" => "TEST", _ => inc.Severity.ToUpperInvariant() };
        var where = string.IsNullOrEmpty(inc.DatabaseName) ? targetName : $"{targetName} / {inc.DatabaseName}";
        var subject = Clean($"[{tag}] {inc.Title} on {where}");
        var sb = new StringBuilder();
        sb.Append("<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#1b1f23\">");
        sb.Append($"<h3 style=\"margin:0 0 8px\">{H(inc.Title)}</h3>");
        sb.Append("<table style=\"border-collapse:collapse\">");
        Row(sb, "Server", targetName); Row(sb, "Environment", environment);
        if (!string.IsNullOrEmpty(inc.DatabaseName)) Row(sb, "Database", inc.DatabaseName);
        Row(sb, "Severity", inc.Severity); Row(sb, "Status", kind == "Recovered" ? "Resolved" : inc.Status); Row(sb, "Rule", inc.RuleId);
        Row(sb, "Opened (UTC)", inc.OpenedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z");
        if (kind == "Recovered" && inc.ResolvedUtc is { } r) Row(sb, "Resolved (UTC)", r.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z");
        sb.Append("</table>");
        if (note is not null) sb.Append($"<p>{H(note)}</p>");
        if (detail is not null)
        {
            if (detail.Evidence.Count > 0) sb.Append($"<p><b>What was observed</b><br>{H(detail.Evidence[0])}</p>");
            if (detail.Observed.Count > 0)
            {
                sb.Append("<table style=\"border-collapse:collapse\">");
                foreach (var kv in detail.Observed.Where(k => !k.Key.Contains("error", StringComparison.OrdinalIgnoreCase) && !k.Key.StartsWith("Statement", StringComparison.OrdinalIgnoreCase))) Row(sb, kv.Key, kv.Value);
                sb.Append("</table>");
            }
            if (kind != "Recovered" && !string.IsNullOrWhiteSpace(detail.Action)) sb.Append($"<p><b>Suggested next step</b><br>{H(detail.Action)}</p>");
        }
        if (!string.IsNullOrWhiteSpace(baseUrl)) sb.Append($"<p><a href=\"{H(baseUrl.TrimEnd('/'))}/Dba/Incident?id={inc.Id}\">Open the incident</a></p>");
        sb.Append("<p style=\"color:#6b7280;font-size:12px\">Sent by VishAI DBA Intelligence. Times are UTC; open the incident for server and local time.</p></div>");
        return (subject, sb.ToString());
    }

    private static void Row(StringBuilder sb, string k, string v) => sb.Append($"<tr><td style=\"padding:2px 12px 2px 0;color:#6b7280\">{H(k)}</td><td style=\"padding:2px 0\">{H(v)}</td></tr>");
    private static string H(string s) => WebUtility.HtmlEncode(s);
    private static string Clean(string s) => s.Replace('\r', ' ').Replace('\n', ' ');
}

/// <summary>Opens, updates, escalates and resolves incidents from findings, and writes notifications to the transactional outbox.</summary>
public sealed class DbaIncidentManager
{
    private readonly AppDbContext _db;
    private readonly DbaOptions _opt;
    public DbaIncidentManager(AppDbContext db, IOptions<DbaOptions> opt) { _db = db; _opt = opt.Value; }

    // ------------------------------------------------------------------ suppression

    public sealed record SuppressionInfo(string Reason, DateTime Until);

    public async Task<SuppressionInfo?> FindSuppressionAsync(int targetId, string environment, string? database, string ruleId, DateTime now, CancellationToken ct)
    {
        foreach (var w in await _db.DbaMaintenanceWindows.AsNoTracking().Where(w => w.Enabled).ToListAsync(ct))
            if (MaintenanceMatcher.Applies(w, targetId, environment, database) && MaintenanceMatcher.ActiveUntil(w, now) is { } until)
                return new SuppressionInfo($"Maintenance window '{w.Name}'" + (string.IsNullOrWhiteSpace(w.Reason) ? "" : ": " + w.Reason), until);
        var s = await _db.DbaSuppressions.AsNoTracking().Where(x => x.UntilUtc > now && (x.TargetId == null || x.TargetId == targetId) && (x.DatabaseName == null || x.DatabaseName == database) && (x.RuleId == null || x.RuleId == ruleId))
            .OrderByDescending(x => x.UntilUtc).FirstOrDefaultAsync(ct);
        return s is null ? null : new SuppressionInfo("Agreed exception: " + s.Reason, s.UntilUtc);
    }

    // ------------------------------------------------------------------ findings -> incidents

    public async Task ProcessAsync(int targetId, DbaTargetProfile profile, List<DbaFinding> touched, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        if (touched.Count == 0) return;
        var all = await _db.DbaFindings.Where(f => f.TargetId == targetId).ToListAsync(ct);
        var keys = touched.Select(IncidentKeys.For).Distinct().ToList();
        var targetName = await TargetNameAsync(targetId, ct);

        foreach (var key in keys)
        {
            var group = all.Where(f => IncidentKeys.For(f) == key).ToList();
            var qualifying = group.Where(f => f.Active && DbaSeverity.AtLeast(f.Severity, DbaSeverity.Warning)
                && (f.Severity == DbaSeverity.Emergency || f.ConsecutiveHits >= Math.Max(f.SustainedRequired, a.SustainedEvaluations))).ToList();
            var incident = await _db.DbaIncidents.FirstOrDefaultAsync(i => i.DedupeKey == key && i.Status != IncidentStatus.Resolved, ct);

            if (qualifying.Count == 0)
            {
                if (incident is not null && !group.Any(f => f.Active && DbaSeverity.AtLeast(f.Severity, DbaSeverity.Warning))) await ResolveAsync(incident, profile, targetName, a, now, ct);
                continue;
            }
            var worst = qualifying.OrderByDescending(f => DbaSeverity.Rank(f.Severity)).ThenBy(f => f.RuleId).First();
            if (incident is null) await OpenAsync(key, worst, qualifying, profile, targetName, a, now, ct);
            else await UpdateAsync(incident, worst, qualifying, profile, targetName, a, now, ct);
        }
    }

    private async Task OpenAsync(string key, DbaFinding worst, List<DbaFinding> qualifying, DbaTargetProfile profile, string targetName, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        // Flap protection: a problem that comes back inside the cooldown reopens the same incident, quietly.
        var recent = a.CooldownMinutes > 0 ? await _db.DbaIncidents.Where(i => i.DedupeKey == key && i.Status == IncidentStatus.Resolved && i.ResolvedUtc >= now.AddMinutes(-a.CooldownMinutes)).OrderByDescending(i => i.ResolvedUtc).FirstOrDefaultAsync(ct) : null;
        if (recent is not null)
        {
            recent.Status = IncidentStatus.Open; recent.ResolvedUtc = null; recent.LastSeenUtc = now; recent.Severity = worst.Severity; recent.Title = worst.Title; recent.DetailJson = worst.DetailJson; recent.GapCount = qualifying.Count; recent.Occurrences++;
            Event(recent, "Reopened", null, "The problem returned within the cooldown, so the incident was reopened (no new message).");
            foreach (var f in qualifying) f.IncidentId = recent.Id;
            await TrySaveAsync(ct);
            return;
        }
        var inc = new DbaIncident
        {
            DedupeKey = key, TargetId = worst.TargetId, DatabaseName = worst.DatabaseName, RuleId = worst.RuleId, Title = worst.Title, Severity = worst.Severity, Status = IncidentStatus.Open,
            OpenedUtc = now, LastSeenUtc = now, GapCount = qualifying.Count, DetailJson = worst.DetailJson
        };
        _db.DbaIncidents.Add(inc);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { _db.Entry(inc).State = EntityState.Detached; return; }   // another worker opened it at the same moment: the unique index decided
        foreach (var f in qualifying) f.IncidentId = inc.Id;
        Event(inc, "Opened", null, $"{worst.Title} ({worst.Severity}).");

        var sup = await FindSuppressionAsync(inc.TargetId, profile.Environment, inc.DatabaseName, inc.RuleId, now, ct);
        if (sup is not null)
        {
            inc.Status = IncidentStatus.Suppressed; inc.SuppressedUntilUtc = sup.Until; inc.SuppressionReason = sup.Reason;
            Event(inc, "Suppressed", "system", $"{sup.Reason} (until {sup.Until:yyyy-MM-dd HH:mm}Z). No notification sent.");
            _db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = "system", Action = "IncidentSuppressed", Entity = "incident", EntityId = inc.Id.ToString(CultureInfo.InvariantCulture), Detail = sup.Reason });
        }
        else
        {
            inc.NextReminderUtc = now.AddMinutes(inc.Severity is DbaSeverity.Warning ? a.ReminderMinutesWarning : a.ReminderMinutesCritical);
            await EnqueueAsync(inc, "Opened", profile, targetName, now, inc.Occurrences.ToString(CultureInfo.InvariantCulture), null, ct);
        }
        await TrySaveAsync(ct);
    }

    private async Task UpdateAsync(DbaIncident inc, DbaFinding worst, List<DbaFinding> qualifying, DbaTargetProfile profile, string targetName, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var raised = DbaSeverity.Rank(worst.Severity) > DbaSeverity.Rank(inc.Severity);
        var was = inc.Severity;
        inc.LastSeenUtc = now; inc.GapCount = qualifying.Count; inc.DetailJson = worst.DetailJson; inc.Title = worst.Title; inc.RuleId = worst.RuleId; inc.Severity = worst.Severity;
        foreach (var f in qualifying) f.IncidentId = inc.Id;

        if (inc.Status == IncidentStatus.Suppressed)
        {
            var sup = await FindSuppressionAsync(inc.TargetId, profile.Environment, inc.DatabaseName, inc.RuleId, now, ct);
            if (sup is null)
            {
                inc.Status = IncidentStatus.Open; inc.SuppressedUntilUtc = null; inc.SuppressionReason = null;
                Event(inc, "Unsuppressed", "system", "The maintenance window or exception ended and the problem is still present.");
                inc.NextReminderUtc = now.AddMinutes(inc.Severity is DbaSeverity.Warning ? a.ReminderMinutesWarning : a.ReminderMinutesCritical);
                await EnqueueAsync(inc, "Opened", profile, targetName, now, $"{inc.Occurrences}-u{now.Ticks}", "The problem is still present after the maintenance window / exception.", ct);
            }
        }
        else if (raised)
        {
            Event(inc, "SeverityChanged", "system", $"Severity raised from {was} to {inc.Severity}.");
            if (inc.Status == IncidentStatus.Acknowledged) { inc.Status = IncidentStatus.Open; inc.AckedBy = null; inc.AckedUtc = null; }
            inc.NextReminderUtc = now.AddMinutes(inc.Severity is DbaSeverity.Warning ? a.ReminderMinutesWarning : a.ReminderMinutesCritical);
            await EnqueueAsync(inc, "Escalated", profile, targetName, now, $"sev-{inc.Severity}-{inc.Occurrences}", $"Severity raised from {was} to {inc.Severity}.", ct);
        }
        else if (DbaSeverity.Rank(worst.Severity) < DbaSeverity.Rank(was)) Event(inc, "SeverityChanged", "system", $"Severity lowered from {was} to {inc.Severity}.");
        await TrySaveAsync(ct);
    }

    private async Task ResolveAsync(DbaIncident inc, DbaTargetProfile profile, string targetName, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var wasSuppressed = inc.Status == IncidentStatus.Suppressed;
        inc.Status = IncidentStatus.Resolved; inc.ResolvedUtc = now; inc.LastSeenUtc = now; inc.NextReminderUtc = null;
        Event(inc, "Resolved", "system", "The condition cleared.");
        if (!wasSuppressed && inc.LastNotifiedUtc is not null)
            await EnqueueAsync(inc, "Recovered", profile, targetName, now, inc.ResolvedUtc.Value.Ticks.ToString(CultureInfo.InvariantCulture), null, ct);
        await TrySaveAsync(ct);
    }

    private async Task TrySaveAsync(CancellationToken ct)
    {
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("UX_Dba", StringComparison.Ordinal) == true)
        {
            // A concurrent worker wrote the same incident or message: the unique index kept it single. Drop our duplicate rows and carry on.
            foreach (var e in _db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList()) e.State = EntityState.Detached;
        }
    }

    private void Event(DbaIncident inc, string kind, string? by, string? text) =>
        _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = inc.Id, Kind = kind, By = by, Text = text });

    // ------------------------------------------------------------------ people actions

    public async Task<string?> AcknowledgeAsync(long id, string user, string? comment, CancellationToken ct)
    {
        var inc = await _db.DbaIncidents.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (inc is null) return "Incident not found.";
        if (inc.Status == IncidentStatus.Resolved) return "The incident is already resolved.";
        inc.Status = IncidentStatus.Acknowledged; inc.AckedBy = user; inc.AckedUtc = DateTime.UtcNow; inc.NextReminderUtc = null;
        _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = id, Kind = "Acknowledged", By = user, Text = comment });
        _db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = user, Action = "IncidentAcknowledged", Entity = "incident", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = comment });
        await _db.SaveChangesAsync(ct);
        return null;
    }

    public async Task<string?> CommentAsync(long id, string user, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Write a comment.";
        if (!await _db.DbaIncidents.AnyAsync(i => i.Id == id, ct)) return "Incident not found.";
        _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = id, Kind = "Comment", By = user, Text = text.Length > 1500 ? text[..1500] : text });
        await _db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>An agreed exception: stop alerting on this incident's target/database/rule until a date. Always has a reason, always expires, always audited.</summary>
    public async Task<string?> SuppressAsync(long id, string user, DateTime untilUtc, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "A reason is required.";
        if (untilUtc <= DateTime.UtcNow) return "The end time must be in the future.";
        if (untilUtc > DateTime.UtcNow.AddDays(366)) return "A suppression can last at most one year.";
        var inc = await _db.DbaIncidents.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (inc is null) return "Incident not found.";
        _db.DbaSuppressions.Add(new DbaSuppression { TargetId = inc.TargetId, DatabaseName = inc.DatabaseName, RuleId = inc.RuleId, UntilUtc = untilUtc, Reason = reason.Trim(), CreatedBy = user });
        inc.Status = IncidentStatus.Suppressed; inc.SuppressedUntilUtc = untilUtc; inc.SuppressionReason = "Agreed exception: " + reason.Trim(); inc.NextReminderUtc = null;
        _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = id, Kind = "Suppressed", By = user, Text = $"Until {untilUtc:yyyy-MM-dd HH:mm}Z: {reason.Trim()}" });
        _db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = user, Action = "SuppressionCreated", Entity = "incident", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = $"until {untilUtc:O}: {reason.Trim()}" });
        await _db.SaveChangesAsync(ct);
        return null;
    }

    // ------------------------------------------------------------------ periodic: reminders, escalation, maintenance start/end

    public async Task SweepAsync(DateTime now, CancellationToken ct)
    {
        var active = await _db.DbaIncidents.Where(i => i.Status != IncidentStatus.Resolved).ToListAsync(ct);
        if (active.Count == 0) return;
        var profiles = await _db.DbaTargetProfiles.AsNoTracking().ToDictionaryAsync(p => p.TargetId, ct);
        foreach (var inc in active)
        {
            if (!profiles.TryGetValue(inc.TargetId, out var profile) || !profile.MonitoringEnabled) continue;
            var a = await new DbaPolicyService(_db).EffectiveAsync<AlertingPolicy>(PolicyKeys.Alerting, inc.TargetId, profile.Environment, null, ct);
            var name = await TargetNameAsync(inc.TargetId, ct);
            var sup = await FindSuppressionAsync(inc.TargetId, profile.Environment, inc.DatabaseName, inc.RuleId, now, ct);

            if (inc.Status != IncidentStatus.Suppressed && sup is not null)
            {
                // A maintenance window started while the incident was open: stop messaging, keep the incident.
                inc.Status = IncidentStatus.Suppressed; inc.SuppressedUntilUtc = sup.Until; inc.SuppressionReason = sup.Reason; inc.NextReminderUtc = null;
                _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = inc.Id, Kind = "Suppressed", By = "system", Text = $"{sup.Reason} (until {sup.Until:yyyy-MM-dd HH:mm}Z)." });
                _db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = "system", Action = "IncidentSuppressed", Entity = "incident", EntityId = inc.Id.ToString(CultureInfo.InvariantCulture), Detail = sup.Reason });
                continue;
            }
            if (inc.Status == IncidentStatus.Suppressed && sup is null)
            {
                inc.Status = IncidentStatus.Open; inc.SuppressedUntilUtc = null; inc.SuppressionReason = null;
                inc.NextReminderUtc = now.AddMinutes(inc.Severity is DbaSeverity.Warning ? a.ReminderMinutesWarning : a.ReminderMinutesCritical);
                _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = inc.Id, Kind = "Unsuppressed", By = "system", Text = "The maintenance window or exception ended; the incident is still open." });
                await EnqueueAsync(inc, "Opened", profile, name, now, $"{inc.Occurrences}-u{now.Ticks}", "The problem is still present after the maintenance window / exception.", ct);
                continue;
            }
            if (inc.Status is IncidentStatus.Suppressed or IncidentStatus.Acknowledged) continue;

            var rules = await RoutesAsync(inc, profile, ct);
            var escalateAfter = rules.Where(r => r.EscalateAfterMinutes > 0).Select(r => r.EscalateAfterMinutes).DefaultIfEmpty(a.EscalateAfterMinutes).Min();
            if (inc.EscalationLevel == 0 && escalateAfter > 0 && (now - inc.OpenedUtc).TotalMinutes >= escalateAfter)
            {
                inc.EscalationLevel = 1; inc.Status = IncidentStatus.Escalated;
                _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = inc.Id, Kind = "Escalated", By = "system", Text = $"Not acknowledged within {escalateAfter} minutes." });
                await EnqueueAsync(inc, "Escalated", profile, name, now, "level1", $"Not acknowledged within {escalateAfter} minutes.", ct);
                continue;
            }
            if (inc.NextReminderUtc is { } next && next <= now)
            {
                var interval = rules.Where(r => r.ReminderMinutes > 0).Select(r => r.ReminderMinutes).DefaultIfEmpty(inc.Severity is DbaSeverity.Warning ? a.ReminderMinutesWarning : a.ReminderMinutesCritical).Min();
                inc.NextReminderUtc = now.AddMinutes(Math.Max(5, interval));
                var n = await _db.DbaIncidentEvents.CountAsync(e => e.IncidentId == inc.Id && e.Kind == "Reminder", ct) + 1;
                _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = inc.Id, Kind = "Reminder", By = "system", Text = $"Reminder {n}." });
                await EnqueueAsync(inc, "Reminder", profile, name, now, $"r{n}", $"Still open after {(int)(now - inc.OpenedUtc).TotalMinutes} minutes.", ct);
            }
        }
        await TrySaveAsync(ct);
    }

    // ------------------------------------------------------------------ outbox

    private async Task<List<DbaRoutingRule>> RoutesAsync(DbaIncident inc, DbaTargetProfile profile, CancellationToken ct) =>
        RoutingMatcher.Match(await _db.DbaRoutingRules.AsNoTracking().ToListAsync(ct), inc.TargetId, profile.Environment, inc.DatabaseName, inc.RuleId, inc.Severity);

    public async Task EnqueueAsync(DbaIncident inc, string kind, DbaTargetProfile profile, string targetName, DateTime now, string discriminator, string? note, CancellationToken ct)
    {
        var rules = await RoutesAsync(inc, profile, ct);
        var channels = await _db.DbaNotificationChannels.AsNoTracking().Where(c => c.Enabled).ToDictionaryAsync(c => c.Id, ct);
        var detail = RecommendationDetail.FromJson(inc.DetailJson);
        var (subject, html) = NotificationFormatter.Build(inc, kind, targetName, profile.Environment, detail, SecureUrl.OrEmpty(_opt.PublicBaseUrl), note);
        var text = MessageText.Build(new DbaIncidentLike(inc.Id, inc.Severity, inc.Title, inc.DatabaseName, inc.RuleId), kind, targetName, note ?? detail?.Evidence.FirstOrDefault(), SecureUrl.OrEmpty(_opt.PublicBaseUrl));
        var queued = 0;
        foreach (var rule in rules)
        {
            if (kind == "Recovered" && !rule.SendRecovery) continue;
            if (!channels.TryGetValue(rule.ChannelId, out var channel)) continue;
            var recipients = kind == "Escalated" && !string.IsNullOrWhiteSpace(rule.EscalationRecipients) ? rule.EscalationRecipients! : rule.Recipients;
            if (string.IsNullOrWhiteSpace(recipients)) continue;
            // Email goes to everyone in one message. A phone message goes to one number each, so a failure for one number is retried for that number only (never a duplicate for the others).
            var groups = channel.Kind == "Email" ? new[] { recipients } : PhoneNumbers.Split(recipients);
            foreach (var to in groups)
            {
                _db.DbaOutbox.Add(new DbaOutbox
                {
                    IncidentId = inc.Id, ChannelId = rule.ChannelId, Kind = kind, Subject = subject, Body = html, TextBody = text, Recipients = to, Status = "Pending", NextAttemptUtc = now, CreatedUtc = now,
                    DedupeKey = $"{inc.Id}|{kind}|{rule.ChannelId}|{discriminator}|{rule.Id}" + (channel.Kind == "Email" ? "" : "|" + to)
                });
                queued++;
            }
        }
        if (queued > 0) { inc.LastNotifiedUtc = now; _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = inc.Id, Kind = "Queued", By = "system", Text = $"{kind} notification queued for {queued} route(s)." }); }
        else _db.DbaIncidentEvents.Add(new DbaIncidentEvent { IncidentId = inc.Id, Kind = "NoRoute", By = "system", Text = $"No notification route matched this {inc.Severity} incident ({kind}). Add a routing rule to be told about it." });
    }

    private async Task<string> TargetNameAsync(int targetId, CancellationToken ct) =>
        await _db.TargetDatabases.AsNoTracking().Where(t => t.Id == targetId).Select(t => t.Name).FirstOrDefaultAsync(ct) ?? $"connection {targetId}";
}
