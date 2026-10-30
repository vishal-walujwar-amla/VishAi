using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ReportScheduler.Pages;

/// <summary>
/// The landing page after sign-in. The numbers come from <c>/api/dashboard</c> (live, per-section states, filtered by permission);
/// the page itself only renders the quick actions and the launchpad this person may use.
/// </summary>
public class DashboardModel : PageModel
{
    /// <summary>The everyday workflows offered as quick actions, in this order, when the person may open them.</summary>
    private static readonly string[] QuickActionUrls = { "/Reports/Edit", "/Backups/RunNow", "/Monitor", "/Monitor/Alerts", "/Monitor/Databases", "/Tools/Toolkit", "/Insights/Quality", "/Migration/Wizard", "/Databases", "/Admin/Users" };

    public List<Tile> QuickActions { get; private set; } = new();

    public void OnGet()
    {
        QuickActions = QuickActionUrls.Select(u => NavCatalog.All.FirstOrDefault(t => t.Url == u)).Where(t => t is not null && NavCatalog.CanSee(User, t)).Select(t => t!).ToList();
    }
}
