using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Site24x7;

/// <summary>Collects the Site24x7 report on the saved schedule and e-mails it once a day when asked to. Idle (one cheap database read a minute) until Site24x7 is configured and switched on.</summary>
public sealed class Site24x7Collector : BackgroundService
{
    private readonly Site24x7Service _svc;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<Site24x7Collector> _log;
    private DateTime _lastMail = DateTime.MinValue;

    public Site24x7Collector(Site24x7Service svc, IServiceScopeFactory scopes, ILogger<Site24x7Collector> log) { _svc = svc; _scopes = scopes; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(45), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Site24x7 collection tick failed."); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var s = await _svc.GetSettingsAsync(ct);
        if (!s.Enabled || !Site24x7Service.IsConfigured(s)) return;

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var last = await db.Site24x7Snapshots.AsNoTracking().OrderByDescending(x => x.Id).Select(x => (DateTime?)x.CollectedUtc).FirstOrDefaultAsync(ct);
        if (last is null || (DateTime.UtcNow - last.Value).TotalMinutes >= s.PollMinutes) await _svc.CollectAndStoreAsync(null, ct);

        // the daily mail goes out once, after 03:00 UTC (08:30 in India, evening before in the US)
        if (s.EmailDaily && !string.IsNullOrWhiteSpace(s.ReportEmails) && DateTime.UtcNow.Hour >= 3 && _lastMail.Date != DateTime.UtcNow.Date)
        {
            var rep = Site24x7Service.Parse(await db.Site24x7Snapshots.AsNoTracking().Where(x => x.Ok).OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct));
            if (rep is null) return;
            _lastMail = DateTime.UtcNow;
            var mail = scope.ServiceProvider.GetRequiredService<EmailSender>();
            await mail.SendAsync(Monitoring.Alerts.AlertNotifier.Recipients(s.ReportEmails), Array.Empty<string>(), $"Site24x7 daily report: {rep.Up} up, {rep.Down} down", Site24x7Service.ToHtml(rep),
                new[] { new EmailAttachment($"site24x7-{rep.CollectedUtc:yyyyMMdd}.csv", System.Text.Encoding.UTF8.GetBytes(Site24x7Service.ToCsv(rep)), "text/csv") }, ct);
        }
    }
}
