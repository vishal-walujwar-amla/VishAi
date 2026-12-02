using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ReportScheduler.Pages.Admin;

/// <summary>Admin › Background jobs: queues, counters and history of the background job system. The page is driven by /api/admin/jobs (admin-jobs.js).</summary>
public class JobsModel : PageModel
{
    public void OnGet() { }
}
