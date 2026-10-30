using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Site24x7;

public sealed record Site24x7SettingsBody(string? DataCenter, string? ClientId, string? ClientSecret, string? RefreshToken, bool Enabled, int PollMinutes, int Period, string? ReportEmails, bool EmailDaily);
public sealed record Site24x7CollectBody(int? Period);
public sealed record Site24x7ConnectBody(string? DataCenter, string? ClientId, string? ClientSecret, string? Token);
public sealed record Site24x7EmailBody(string? To);

/// <summary>Endpoints behind the Site24x7 page (under /api/monitor, so sign-in, the CSRF header and the viewer rules already apply).</summary>
public static class Site24x7Api
{
    public static void MapSite24x7Api(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/site24x7");

        g.MapGet("/settings", async (Site24x7Service svc, CancellationToken ct) =>
        {
            var s = await svc.GetSettingsAsync(ct);
            return Results.Ok(new
            {
                s.DataCenter, s.ClientId, s.Enabled, s.PollMinutes, s.Period, s.ReportEmails, s.EmailDaily,
                hasSecret = !string.IsNullOrEmpty(s.ClientSecretProtected), hasToken = !string.IsNullOrEmpty(s.RefreshTokenProtected), configured = Site24x7Service.IsConfigured(s),
                dataCenters = DataCenter.All.Select(d => new { d.Key, d.Label, console = Site24x7Service.ConsoleUrl(d.Key) }), scopes = Site24x7Service.Scopes, periods = Periods.All.Select(p => new { p.Id, p.Label })
            });
        });

        g.MapPost("/settings", async (Site24x7SettingsBody b, Site24x7Service svc, CancellationToken ct) =>
        {
            await svc.SaveSettingsAsync(new Site24x7Service.SettingsInput(b.DataCenter, b.ClientId, b.ClientSecret, b.RefreshToken, b.Enabled, b.PollMinutes, b.Period, b.ReportEmails, b.EmailDaily), ct);
            return Results.Ok(new { ok = true });
        });

        // One-click setup: paste the id, secret and the code (or refresh token) and it works out the rest, step by step.
        g.MapPost("/connect", async (Site24x7ConnectBody b, Site24x7Service svc, CancellationToken ct) =>
            Results.Ok(await svc.ConnectAsync(b.DataCenter, b.ClientId, b.ClientSecret, b.Token, ct)));

        g.MapPost("/disconnect", async (Site24x7Service svc, CancellationToken ct) => { await svc.DisconnectAsync(ct); return Results.Ok(new { ok = true }); });

        g.MapPost("/test", async (Site24x7Service svc, CancellationToken ct) =>
        {
            var (ok, message) = await svc.TestAsync(ct);
            return Results.Ok(new { ok, message });
        });

        g.MapPost("/collect", async (Site24x7CollectBody b, Site24x7Service svc, CancellationToken ct) =>
        {
            var snap = await svc.CollectAndStoreAsync(b.Period, ct);
            return Results.Ok(new { ok = snap.Ok, error = snap.Error, id = snap.Id });
        });

        // The latest stored report (or a given snapshot) and the history of collections.
        g.MapGet("/report", async (long? id, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.Site24x7Snapshots.AsNoTracking();
            var snap = id is { } i ? await q.FirstOrDefaultAsync(x => x.Id == i, ct) : await q.OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
            if (snap is null) return Results.Ok(new { empty = true });
            var rep = Site24x7Service.Parse(snap);
            return Results.Ok(new { snap.Id, snap.CollectedUtc, snap.Ok, snap.Error, report = rep, empty = false });
        });

        // Live detail of one monitor and of the whole account (every report Site24x7 offers, each loaded on its own).
        g.MapGet("/monitor/{id}", async (string id, int? period, Site24x7Service svc, CancellationToken ct) =>
        {
            if (!Site24x7Service.IsMonitorId(id)) return Results.BadRequest(new { error = "Unknown monitor." });
            try { return Results.Ok(new { id, sections = await svc.MonitorDetailAsync(id, period, ct) }); }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        g.MapGet("/overview", async (int? period, Site24x7Service svc, CancellationToken ct) =>
        {
            try { return Results.Ok(new { sections = await svc.AccountOverviewAsync(period, ct) }); }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        g.MapGet("/history", async (AppDbContext db, CancellationToken ct) =>
            Results.Ok(await db.Site24x7Snapshots.AsNoTracking().OrderByDescending(x => x.Id).Take(120)
                .Select(x => new { x.Id, x.CollectedUtc, x.Ok, x.Period, x.MonitorCount, x.DownCount, x.AvgAvailability, x.Error }).ToListAsync(ct)));

        g.MapGet("/export.csv", async (long? id, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.Site24x7Snapshots.AsNoTracking();
            var snap = id is { } i ? await q.FirstOrDefaultAsync(x => x.Id == i, ct) : await q.Where(x => x.Ok).OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
            var rep = Site24x7Service.Parse(snap);
            if (rep is null) return Results.NotFound(new { error = "No report has been collected yet." });
            return Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(Site24x7Service.ToCsv(rep))).ToArray(), "text/csv", $"site24x7-{rep.CollectedUtc:yyyyMMdd-HHmm}.csv");
        });

        g.MapPost("/email", async (Site24x7EmailBody b, Site24x7Service svc, AppDbContext db, EmailSender mail, CancellationToken ct) =>
        {
            var s = await svc.GetSettingsAsync(ct);
            var to = Monitoring.Alerts.AlertNotifier.Recipients(string.IsNullOrWhiteSpace(b.To) ? s.ReportEmails : b.To);
            if (to.Length == 0) return Results.Ok(new { ok = false, message = "Enter at least one e-mail address." });
            var rep = Site24x7Service.Parse(await db.Site24x7Snapshots.AsNoTracking().Where(x => x.Ok).OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct));
            if (rep is null) return Results.Ok(new { ok = false, message = "Collect a report first." });
            try
            {
                await mail.SendAsync(to, Array.Empty<string>(), $"Site24x7 report: {rep.Up} up, {rep.Down} down ({rep.PeriodLabel})", Site24x7Service.ToHtml(rep),
                    new[] { new EmailAttachment($"site24x7-{rep.CollectedUtc:yyyyMMdd-HHmm}.csv", System.Text.Encoding.UTF8.GetBytes(Site24x7Service.ToCsv(rep)), "text/csv") }, ct);
                return Results.Ok(new { ok = true, message = "Sent to " + string.Join(", ", to) + "." });
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Results.Ok(new { ok = false, message = ex.GetBaseException().Message }); }
        });
    }
}
