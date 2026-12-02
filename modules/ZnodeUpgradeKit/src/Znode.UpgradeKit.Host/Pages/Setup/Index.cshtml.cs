using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Znode.UpgradeKit.Integration;

namespace Znode.UpgradeKit.Host.Pages.Setup;

/// <summary>First-run setup. Once a database is configured the page leads to Configuration (administrators) instead.</summary>
public sealed class IndexModel : PageModel
{
    private readonly IConfiguration _cfg;
    public IndexModel(IConfiguration cfg) => _cfg = cfg;

    public IActionResult OnGet()
    {
        var configured = !string.IsNullOrWhiteSpace(_cfg[$"{ZukOptions.Section}:ConnectionString"]) || !string.IsNullOrWhiteSpace(_cfg.GetConnectionString("ZnodeUpgradeKit"));
        return configured ? Redirect("~/Account/Admin/Configuration") : Page();
    }
}
