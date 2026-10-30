using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Alerts;

public sealed record AckBody(long? Id, bool All, int? TargetId);
public sealed record TestEmailBody(string? To);
public sealed record ClearBody(int? TargetId);
public sealed record DismissBody(long? Id, bool All, int? TargetId, bool Restore = false);

/// <summary>Endpoints behind the charts, the alert bell / popups, the alerts page and the alert settings.</summary>
public static class AlertsApi
{
    public static void MapAlertsApi(this RouteGroupBuilder api)
    {
        // ---------- chart history ----------
        api.MapGet("/history", async (int targetId, int? hours, MetricsStore store, CancellationToken ct) =>
        {
            var h = Math.Clamp(hours ?? 6, 1, 24 * 30);
            var to = DateTime.UtcNow; var from = to.AddHours(-h);
            var pts = await store.HistoryAsync(targetId, from, to, 240, ct);
            return Results.Ok(new { from, to, hours = h, points = pts });
        });

        // ---------- alerts ----------
        api.MapGet("/alerts/summary", async (AppDbContext db, MonitorSettingsService settings, CancellationToken ct) =>
        {
            var t = await settings.GetAsync(ct);
            var open = await db.MonitorAlerts.AsNoTracking().Where(a => a.ClosedUtc == null && a.ClearedUtc == null).OrderByDescending(a => a.Id).Take(50).ToListAsync(ct);
            var maxId = await db.MonitorAlerts.AsNoTracking().Select(a => (long?)a.Id).MaxAsync(ct) ?? 0;
            return Results.Ok(new
            {
                enabled = t.AlertsEnabled, popups = t.Popups, sound = t.Sound, maxId,
                crit = open.Count(a => a.Severity == "crit" && a.AckedUtc == null), warn = open.Count(a => a.Severity == "warn" && a.AckedUtc == null),
                acknowledged = open.Count(a => a.AckedUtc != null),
                latest = open.Select(a => new { a.Id, a.TargetId, a.TargetName, a.Kind, a.Severity, a.Title, a.Detail, a.OpenedUtc, a.LastSeenUtc, acked = a.AckedUtc != null })
            });
        });

        api.MapGet("/alerts", async (string? state, int? targetId, string? kind, int? take, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.MonitorAlerts.AsNoTracking().AsQueryable();
            // active = needs attention (open, not acknowledged, not cleared) | acked = open but acknowledged | cleared = dismissed by a person | open = active + acked
            if (string.Equals(state, "open", StringComparison.OrdinalIgnoreCase)) q = q.Where(a => a.ClosedUtc == null && a.ClearedUtc == null);
            else if (string.Equals(state, "active", StringComparison.OrdinalIgnoreCase)) q = q.Where(a => a.ClosedUtc == null && a.ClearedUtc == null && a.AckedUtc == null);
            else if (string.Equals(state, "acked", StringComparison.OrdinalIgnoreCase)) q = q.Where(a => a.ClosedUtc == null && a.ClearedUtc == null && a.AckedUtc != null);
            else if (string.Equals(state, "cleared", StringComparison.OrdinalIgnoreCase)) q = q.Where(a => a.ClearedUtc != null);
            else if (string.Equals(state, "resolved", StringComparison.OrdinalIgnoreCase)) q = q.Where(a => a.ClosedUtc != null && a.ClearedUtc == null);
            if (targetId is { } id) q = q.Where(a => a.TargetId == id);
            if (!string.IsNullOrWhiteSpace(kind)) q = q.Where(a => a.Kind == kind);
            var rows = await q.OrderByDescending(a => a.Id).Take(Math.Clamp(take ?? 200, 1, 1000)).ToListAsync(ct);
            return Results.Ok(rows);
        });

        api.MapPost("/alerts/ack", async (HttpContext http, AckBody body, AppDbContext db, CancellationToken ct) =>
        {
            var user = http.User.Identity?.Name ?? "admin";
            var q = db.MonitorAlerts.Where(a => a.ClosedUtc == null && a.ClearedUtc == null && a.AckedUtc == null);
            if (body.Id is { } id) q = q.Where(a => a.Id == id);
            else if (body.All && body.TargetId is { } tid) q = q.Where(a => a.TargetId == tid);
            else if (!body.All) return Results.BadRequest(new { error = "Say which alert to acknowledge." });
            var n = await q.ExecuteUpdateAsync(s => s.SetProperty(a => a.AckedBy, user).SetProperty(a => a.AckedUtc, DateTime.UtcNow), ct);
            return Results.Ok(new { acknowledged = n });
        });

        // The relevant one-click repair for an alert (looked up on the live server). The repair itself runs through the audited DBA action path.
        api.MapGet("/fix/{id:long}", async (long id, string? db, int? session, AlertFixService fixes, CancellationToken ct) => Results.Ok(await fixes.ForAlertAsync(id, ct, db, session)));

        // "Clear": dismiss alerts you have dealt with (or do not care about) so they leave the list, the bell and the pop-ups. Nothing is deleted: the row
        // stays (visible under Cleared) and closes by itself when the condition ends; a worse state (warning -> critical) brings it back. Restore = undo.
        api.MapPost("/alerts/dismiss", async (HttpContext http, DismissBody body, AppDbContext db, CancellationToken ct) =>
        {
            var user = http.User.Identity?.Name ?? "admin";
            var q = db.MonitorAlerts.Where(a => a.ClosedUtc == null);
            if (body.Restore)
            {
                q = q.Where(a => a.ClearedUtc != null);
                if (body.Id is { } rid) q = q.Where(a => a.Id == rid); else if (body.TargetId is { } rt) q = q.Where(a => a.TargetId == rt); else if (!body.All) return Results.BadRequest(new { error = "Say which alert to restore." });
                return Results.Ok(new { restored = await q.ExecuteUpdateAsync(s => s.SetProperty(a => a.ClearedUtc, (DateTime?)null).SetProperty(a => a.ClearedBy, (string?)null), ct) });
            }
            q = q.Where(a => a.ClearedUtc == null);
            if (body.Id is { } id) q = q.Where(a => a.Id == id);
            else if (body.TargetId is { } tid) q = q.Where(a => a.TargetId == tid);
            else if (!body.All) return Results.BadRequest(new { error = "Say which alert to clear." });
            var n = await q.ExecuteUpdateAsync(s => s.SetProperty(a => a.ClearedBy, user).SetProperty(a => a.ClearedUtc, DateTime.UtcNow), ct);   // acknowledgement is left alone, so Restore returns it exactly as it was
            return Results.Ok(new { cleared = n });
        });

        // Housekeeping: resolved alerts are history; open ones are never deleted from here.
        api.MapPost("/alerts/clear", async (ClearBody body, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.MonitorAlerts.Where(a => a.ClosedUtc != null);   // resolved (and cleared-then-resolved) alerts: the history
            if (body.TargetId is { } id) q = q.Where(a => a.TargetId == id);
            return Results.Ok(new { cleared = await q.ExecuteDeleteAsync(ct) });
        });

        // ---------- alert settings ----------
        api.MapGet("/settings/alerts", async (MonitorSettingsService settings, CancellationToken ct) =>
            Results.Ok(new { current = await settings.GetAsync(ct, force: true), defaults = settings.Defaults() }));

        api.MapPost("/settings/alerts", async (AlertThresholds body, MonitorSettingsService settings, CancellationToken ct) =>
        {
            await settings.SaveAsync(body, ct);
            return Results.Ok(new { current = await settings.GetAsync(ct, force: true) });
        });

        api.MapPost("/settings/alerts/test-email", async (TestEmailBody body, MonitorSettingsService settings, AlertNotifier mail, CancellationToken ct) =>
        {
            var t = (await settings.GetAsync(ct)).Clone();
            if (!string.IsNullOrWhiteSpace(body.To)) t.Emails = body.To;
            if (AlertNotifier.Recipients(t.Emails).Length == 0) return Results.Ok(new { ok = false, message = "Enter at least one e-mail address." });
            try
            {
                var demo = new MonitorAlert { TargetName = "Test server", Kind = "cpu", Severity = "warn", Title = "This is a test alert", Detail = "If you can read this, alert e-mails work.", OpenedUtc = DateTime.UtcNow };
                await mail.SendAsync(t, "Test server", new[] { demo }, Array.Empty<MonitorAlert>(), ct);
                return Results.Ok(new { ok = true, message = $"Sent to {string.Join(", ", AlertNotifier.Recipients(t.Emails))}." });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Ok(new { ok = false, message = ex.GetBaseException().Message });
            }
        });
    }
}
