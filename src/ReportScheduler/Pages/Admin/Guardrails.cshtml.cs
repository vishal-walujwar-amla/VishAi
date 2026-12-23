using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ReportScheduler.Pages.Admin;

/// <summary>Admin › Guardrails: the lock switch, which servers may be changed, production labels, the audit chain check and the gate's decisions (guardrails.js over /api/admin/guardrails).</summary>
public class GuardrailsModel : PageModel
{
    public void OnGet() { }
}
