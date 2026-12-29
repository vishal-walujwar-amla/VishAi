using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Pages.Monitor;

/// <summary>AI settings: which service answers (Claude, Gemini or ChatGPT), each service's API key (encrypted at rest) and model.</summary>
public class SettingsModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    private readonly AiConfig _ai;
    private readonly MonitorAuditor _audit;
    private readonly IConfiguration _config;

    public SettingsModel(AppDbContext db, ConnectionProtector protector, AiConfig ai, MonitorAuditor audit, IConfiguration config)
    { _db = db; _protector = protector; _ai = ai; _audit = audit; _config = config; }

    public class InputModel
    {
        /// <summary>anthropic | gemini | openai</summary>
        public string Provider { get; set; } = AiProviders.Anthropic;
        /// <summary>Anthropic key. Blank keeps the saved key.</summary>
        public string? ApiKey { get; set; }
        [Required, StringLength(100)] public string Model { get; set; } = "claude-sonnet-5-5";
        public bool RedactLiterals { get; set; } = true;
        public bool ClearKey { get; set; }
        /// <summary>Blank removes it. Only needed for Anthropic keys that are not scoped to one workspace.</summary>
        [StringLength(100)] public string? WorkspaceId { get; set; }
        public string? GeminiKey { get; set; }
        [StringLength(100)] public string? GeminiModel { get; set; }
        public bool ClearGeminiKey { get; set; }
        public string? OpenAiKey { get; set; }
        [StringLength(100)] public string? OpenAiModel { get; set; }
        public bool ClearOpenAiKey { get; set; }
    }

    [BindProperty] public InputModel Input { get; set; } = new();
    public bool HasKey { get; private set; }
    public string KeySource { get; private set; } = "not set";
    /// <summary>Per service: is a key set, and where it comes from.</summary>
    public Dictionary<string, (bool Has, string Source)> Keys { get; } = new();
    /// <summary>Set by Ai:Provider in configuration: the choice on the page is then not used.</summary>
    public string? ProviderFromConfig { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var row = await _db.AiSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        Input = new InputModel
        {
            Provider = AiProviders.Normalize(row?.Provider), Model = row?.Model ?? "claude-sonnet-5-5", RedactLiterals = row?.RedactLiterals ?? true, WorkspaceId = row?.WorkspaceId,
            GeminiModel = row?.GeminiModel ?? AiProviders.DefaultModel(AiProviders.Gemini), OpenAiModel = row?.OpenAiModel ?? AiProviders.DefaultModel(AiProviders.OpenAi),
        };
        await LoadKeyInfoAsync(ct);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        Input.Provider = AiProviders.Normalize(Input.Provider);
        if (!string.IsNullOrWhiteSpace(Input.ApiKey) && AiProviders.CheckKey(AiProviders.Anthropic, Input.ApiKey) is { } e1) ModelState.AddModelError("Input.ApiKey", e1);
        if (!string.IsNullOrWhiteSpace(Input.GeminiKey) && AiProviders.CheckKey(AiProviders.Gemini, Input.GeminiKey) is { } e2) ModelState.AddModelError("Input.GeminiKey", e2);
        if (!string.IsNullOrWhiteSpace(Input.OpenAiKey) && AiProviders.CheckKey(AiProviders.OpenAi, Input.OpenAiKey) is { } e3) ModelState.AddModelError("Input.OpenAiKey", e3);
        if (AiProviders.CheckModel(AiProviders.Anthropic, Input.Model) is { } m1) ModelState.AddModelError("Input.Model", m1);
        if (!string.IsNullOrWhiteSpace(Input.GeminiModel) && AiProviders.CheckModel(AiProviders.Gemini, Input.GeminiModel) is { } m2) ModelState.AddModelError("Input.GeminiModel", m2);
        if (!string.IsNullOrWhiteSpace(Input.OpenAiModel) && AiProviders.CheckModel(AiProviders.OpenAi, Input.OpenAiModel) is { } m3) ModelState.AddModelError("Input.OpenAiModel", m3);
        if (!string.IsNullOrWhiteSpace(Input.WorkspaceId) && !System.Text.RegularExpressions.Regex.IsMatch(Input.WorkspaceId.Trim(), @"^[A-Za-z0-9_\-]{6,100}$"))
            ModelState.AddModelError("Input.WorkspaceId", "A workspace id looks like wrkspc_01AbCd... (letters, digits, - and _ only).");
        if (!ModelState.IsValid) { await LoadKeyInfoAsync(ct); return Page(); }

        var row = await _db.AiSettings.FirstOrDefaultAsync(ct);
        if (row is null) { row = new AiSettings { Id = 1 }; _db.AiSettings.Add(row); }
        var changes = new List<string>();
        if (AiProviders.Normalize(row.Provider) != Input.Provider) changes.Add("service " + AiProviders.Normalize(row.Provider) + " -> " + Input.Provider);
        row.Provider = Input.Provider;
        row.Model = Input.Model.Trim();
        row.GeminiModel = string.IsNullOrWhiteSpace(Input.GeminiModel) ? null : Input.GeminiModel.Trim();
        row.OpenAiModel = string.IsNullOrWhiteSpace(Input.OpenAiModel) ? null : Input.OpenAiModel.Trim();
        row.RedactLiterals = true;   // guardrails: always on
        row.WorkspaceId = string.IsNullOrWhiteSpace(Input.WorkspaceId) ? null : Input.WorkspaceId.Trim();
        string? Key(bool clear, string? typed, string? current, string name)
        {
            if (clear) { if (current is not null) changes.Add(name + " key removed"); return null; }
            if (string.IsNullOrWhiteSpace(typed)) return current;
            changes.Add(name + " key replaced");
            return _protector.Protect(typed.Trim());
        }
        row.ApiKeyProtected = Key(Input.ClearKey, Input.ApiKey, row.ApiKeyProtected, "Anthropic");
        row.GeminiKeyProtected = Key(Input.ClearGeminiKey, Input.GeminiKey, row.GeminiKeyProtected, "Gemini");
        row.OpenAiKeyProtected = Key(Input.ClearOpenAiKey, Input.OpenAiKey, row.OpenAiKeyProtected, "OpenAI");
        row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        // Which company receives the monitoring questions is a security decision: keep it in the audit trail (never the keys themselves).
        if (changes.Count > 0) await _audit.WriteAsync(User.Identity?.Name, null, null, "AiSettingsChanged", null, true, 0, string.Join("; ", changes));
        TempData["Ok"] = "AI settings saved. VishAi uses " + AiProviders.Label(Input.Provider) + ".";
        return RedirectToPage();
    }

    private async Task LoadKeyInfoAsync(CancellationToken ct)
    {
        foreach (var p in AiProviders.All)
        {
            var c = await _ai.ForAsync(p, ct);
            Keys[p] = (!string.IsNullOrWhiteSpace(c.ApiKey), c.KeySource);
        }
        (HasKey, KeySource) = Keys[AiProviders.Anthropic];
        if (!string.IsNullOrWhiteSpace(_config["Ai:Provider"])) ProviderFromConfig = (await _ai.GetAsync(ct)).Provider;
    }
}
