using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Pages.Monitor;

/// <summary>AI tuning settings: the Anthropic API key (encrypted at rest), the model, and whether literals are redacted.</summary>
public class SettingsModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    private readonly AiConfig _ai;

    public SettingsModel(AppDbContext db, ConnectionProtector protector, AiConfig ai) { _db = db; _protector = protector; _ai = ai; }

    public class InputModel
    {
        /// <summary>Blank keeps the saved key.</summary>
        public string? ApiKey { get; set; }
        [Required, StringLength(100)] public string Model { get; set; } = "claude-sonnet-5-5";
        public bool RedactLiterals { get; set; } = true;
        public bool ClearKey { get; set; }
        /// <summary>Blank removes it. Only needed for API keys that are not scoped to one workspace.</summary>
        [StringLength(100)] public string? WorkspaceId { get; set; }
    }

    [BindProperty] public InputModel Input { get; set; } = new();
    public bool HasKey { get; private set; }
    public string KeySource { get; private set; } = "not set";

    public async Task OnGetAsync(CancellationToken ct)
    {
        var row = await _db.AiSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        Input = new InputModel { Model = row?.Model ?? "claude-sonnet-5-5", RedactLiterals = row?.RedactLiterals ?? true, WorkspaceId = row?.WorkspaceId };
        await LoadKeyInfoAsync(ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(Input.ApiKey) && Input.ApiKey.Trim().Length < 20)
            ModelState.AddModelError("Input.ApiKey", "That does not look like an Anthropic API key (they start with sk-ant-).");
        if (!string.IsNullOrWhiteSpace(Input.WorkspaceId) && !System.Text.RegularExpressions.Regex.IsMatch(Input.WorkspaceId.Trim(), @"^[A-Za-z0-9_\-]{6,100}$"))
            ModelState.AddModelError("Input.WorkspaceId", "A workspace id looks like wrkspc_01AbCd... (letters, digits, - and _ only).");
        if (!ModelState.IsValid) { await LoadKeyInfoAsync(ct); return Page(); }

        var row = await _db.AiSettings.FirstOrDefaultAsync(ct);
        if (row is null) { row = new AiSettings { Id = 1 }; _db.AiSettings.Add(row); }
        row.Model = Input.Model.Trim();
        row.RedactLiterals = true;   // guardrails: always on
        row.WorkspaceId = string.IsNullOrWhiteSpace(Input.WorkspaceId) ? null : Input.WorkspaceId.Trim();
        if (Input.ClearKey) row.ApiKeyProtected = null;
        else if (!string.IsNullOrWhiteSpace(Input.ApiKey)) row.ApiKeyProtected = _protector.Protect(Input.ApiKey.Trim());
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        TempData["Ok"] = "AI settings saved.";
        return RedirectToPage();
    }

    private async Task LoadKeyInfoAsync(CancellationToken ct)
    {
        var c = await _ai.GetAsync(ct);
        HasKey = !string.IsNullOrWhiteSpace(c.ApiKey);
        KeySource = c.KeySource;
    }
}
