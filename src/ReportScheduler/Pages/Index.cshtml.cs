using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ReportScheduler.Pages;

/// <summary>The application root: signed-out visitors go to the sign-in page, signed-in people to the dashboard. Nothing is shown before that.</summary>
public class IndexModel : PageModel
{
    public IActionResult OnGet() => User.Identity?.IsAuthenticated == true ? RedirectToPage("/Dashboard") : RedirectToPage("/Login");
}
