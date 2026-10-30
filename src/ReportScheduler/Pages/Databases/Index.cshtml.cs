using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;

namespace ReportScheduler.Pages.Databases;

public class IndexModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;

    private readonly ReportScheduler.Services.Monitoring.Alerts.AlertEngine _alerts;

    private readonly ReportScheduler.Services.Monitoring.FleetState _fleet;

    public IndexModel(AppDbContext db, ConnectionProtector protector, ReportScheduler.Services.Monitoring.Alerts.AlertEngine alerts, ReportScheduler.Services.Monitoring.FleetState fleet)
    { _db = db; _protector = protector; _alerts = alerts; _fleet = fleet; }

    /// <summary>Live = what the monitoring poll saw last (monitored servers only); the Db.LastCheck* fields = the last "Connection check".</summary>
    public record Row(TargetDatabase Db, string Summary, int ReportCount, string? LiveState, string? LiveError, DateTime? LivePolledUtc);
    public List<Row> Rows { get; private set; } = new();

    public async Task OnGetAsync()
    {
        var dbs = await _db.TargetDatabases.AsNoTracking().OrderBy(d => d.Name).ToListAsync();
        var counts = await _db.Reports.GroupBy(r => r.TargetDatabaseId).Select(g => new { g.Key, C = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.C);
        Rows = dbs.Select(d => { var live = d.MonitorEnabled ? _fleet.Get(d.Id) : null; return new Row(d, _protector.Describe(d.ConnectionStringProtected), counts.GetValueOrDefault(d.Id), live?.State, live?.Error, live?.LastPolledUtc); }).ToList();
    }

    public async Task<IActionResult> OnPostTestAsync(int id, CancellationToken ct)
    {
        var d = await _db.TargetDatabases.FindAsync(new object[] { id }, ct);
        if (d is null) return NotFound();
        try
        {
            TempData["Ok"] = $"{d.Name}: " + await ReportExecutor.TestConnectionAsync(_protector.Unprotect(d.ConnectionStringProtected), ct);
            d.LastCheckUtc = DateTime.UtcNow; d.LastCheckOk = true; d.LastCheckMessage = "Connected"; await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            TempData["Err"] = $"{d.Name}: connection failed — {ex.GetBaseException().Message}";
            d.LastCheckUtc = DateTime.UtcNow; d.LastCheckOk = false; d.LastCheckMessage = ex.GetBaseException().Message.Length > 500 ? ex.GetBaseException().Message[..500] : ex.GetBaseException().Message; await _db.SaveChangesAsync(ct);
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id)
    {
        var d = await _db.TargetDatabases.FindAsync(id);
        if (d is null) return NotFound();
        if (await _db.Reports.AnyAsync(r => r.TargetDatabaseId == id))
        {
            TempData["Err"] = $"'{d.Name}' still has reports. Delete or move them first.";
            return RedirectToPage();
        }
        _db.TargetDatabases.Remove(d);
        await _db.SaveChangesAsync();
        // Monitoring history belongs to the server: remove its chart samples and alerts too.
        await _db.MonitorSamples.Where(s => s.TargetId == id).ExecuteDeleteAsync();
        await _db.MonitorAlerts.Where(a => a.TargetId == id).ExecuteDeleteAsync();
        _alerts.Forget(id);
        TempData["Ok"] = $"Database '{d.Name}' removed.";
        return RedirectToPage();
    }
}
