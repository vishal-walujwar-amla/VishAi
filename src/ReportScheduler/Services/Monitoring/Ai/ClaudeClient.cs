using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Ai;

/// <summary>Minimal Anthropic Messages API client, behind an interface so the tuning flow is testable without the network.</summary>
public interface IClaudeClient
{
    Task<string> CompleteAsync(string apiKey, string model, string system, string user, int maxTokens, CancellationToken ct);
}

public sealed class ClaudeApiException(string message, int? status = null) : Exception(message)
{
    public int? StatusCode { get; } = status;
}

public sealed class ClaudeClient : IClaudeClient
{
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _config;
    private readonly IServiceScopeFactory? _scopes;
    private readonly string _baseUrl;

    public ClaudeClient(IHttpClientFactory http, IConfiguration config, IServiceScopeFactory? scopes = null)
    {
        _http = http; _config = config; _scopes = scopes;
        _baseUrl = (config["Ai:BaseUrl"] ?? "https://api.anthropic.com").TrimEnd('/');
    }

    /// <summary>The workspace id to send, if any: Ai:WorkspaceId from configuration, else the one saved on the AI settings page.</summary>
    private async Task<string?> WorkspaceAsync(CancellationToken ct)
    {
        if (_config["Ai:WorkspaceId"] is { Length: > 0 } c && !string.IsNullOrWhiteSpace(c)) return c.Trim();
        if (_scopes is null) return null;
        using var scope = _scopes.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<AiConfig>().GetAsync(ct)).WorkspaceId;
    }

    /// <summary>Anthropic's own message, plus what to do about it when it is the "key not scoped to a workspace" one.</summary>
    internal static string WithHint(string msg) =>
        msg.Contains("workspace", StringComparison.OrdinalIgnoreCase) && msg.Contains("header", StringComparison.OrdinalIgnoreCase)
            ? msg + " Fix: open Monitor & AI settings, paste your Workspace ID (Anthropic console → Settings → Workspaces, it starts with wrkspc_) and save."
            : msg;

    public async Task<string> CompleteAsync(string apiKey, string model, string system, string user, int maxTokens, CancellationToken ct)
    {
        var client = _http.CreateClient("claude");
        using var req = new HttpRequestMessage(HttpMethod.Post, SecureUrl.Require(_baseUrl, "Ai:BaseUrl").GetLeftPart(UriPartial.Path).TrimEnd('/') + "/v1/messages");   // the API key is in a header: never over plain http
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        if (await WorkspaceAsync(ct) is { Length: > 0 } ws) req.Headers.Add("anthropic-workspace-id", ws);
        req.Content = new StringContent(JsonSerializer.Serialize(new
        {
            model,
            max_tokens = maxTokens,
            system,
            messages = new[] { new { role = "user", content = user } }
        }), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));

        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            string msg;
            try { msg = JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString() ?? body; }
            catch { msg = body.Length > 300 ? body[..300] : body; }
            throw new ClaudeApiException(resp.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => "The Anthropic API key was rejected. Check it on the AI settings page.",
                System.Net.HttpStatusCode.TooManyRequests => "Anthropic rate limit reached. Try again in a minute.",
                _ => $"Anthropic API error ({(int)resp.StatusCode}): {WithHint(msg)}"
            }, (int)resp.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        var sb = new StringBuilder();
        foreach (var block in doc.RootElement.GetProperty("content").EnumerateArray())
            if (block.TryGetProperty("type", out var t) && t.GetString() == "text") sb.Append(block.GetProperty("text").GetString());
        return sb.ToString();
    }
}

/// <summary>Reads the AI settings (database row, with <c>Ai:ApiKey</c> configuration as an override) and decrypts the key.</summary>
public sealed class AiConfig
{
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    private readonly IConfiguration _config;

    public AiConfig(AppDbContext db, ConnectionProtector protector, IConfiguration config)
    {
        _db = db; _protector = protector; _config = config;
    }

    /// <summary>The chosen service's key and model. <see cref="Provider"/> is anthropic | gemini | openai.</summary>
    public sealed record Resolved(string? ApiKey, string Model, bool RedactLiterals, string KeySource, string? WorkspaceId = null, string Provider = AiProviders.Anthropic)
    {
        public string ProviderLabel => AiProviders.Label(Provider);
    }

    public async Task<Resolved> GetAsync(CancellationToken ct)
    {
        var row = await _db.AiSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        // Configuration wins (Ai:Provider), then the saved choice; nothing chosen = Claude, as before.
        var provider = AiProviders.Normalize(!string.IsNullOrWhiteSpace(_config["Ai:Provider"]) ? _config["Ai:Provider"]!.Trim().ToLowerInvariant() : row?.Provider);
        return await ForAsync(provider, row, ct);
    }

    /// <summary>The key and model of one service, whichever is chosen (the settings page tests and lists each one).</summary>
    public async Task<Resolved> ForAsync(string provider, CancellationToken ct) => await ForAsync(AiProviders.Normalize(provider), await _db.AiSettings.AsNoTracking().FirstOrDefaultAsync(ct), ct);

    private Task<Resolved> ForAsync(string provider, AiSettings? row, CancellationToken ct)
    {
        // Guardrails: literals are always redacted before query text goes to the AI service; the old setting can no longer turn it off.
        const bool redact = true;
        var (savedModel, protectedKey, configKey) = provider switch
        {
            AiProviders.Gemini => (row?.GeminiModel, row?.GeminiKeyProtected, "Ai:GeminiApiKey"),
            AiProviders.OpenAi => (row?.OpenAiModel, row?.OpenAiKeyProtected, "Ai:OpenAiApiKey"),
            _ => (row?.Model, row?.ApiKeyProtected, "Ai:ApiKey"),
        };
        var model = string.IsNullOrWhiteSpace(savedModel) || AiProviders.OfModel(savedModel) != provider ? AiProviders.DefaultModel(provider) : savedModel!.Trim();
        var ws = provider != AiProviders.Anthropic ? null
            : !string.IsNullOrWhiteSpace(_config["Ai:WorkspaceId"]) ? _config["Ai:WorkspaceId"]!.Trim() : string.IsNullOrWhiteSpace(row?.WorkspaceId) ? null : row!.WorkspaceId!.Trim();
        var fromConfig = _config[configKey];
        if (!string.IsNullOrWhiteSpace(fromConfig)) return Task.FromResult(new Resolved(fromConfig.Trim(), model, redact, $"configuration ({configKey})", ws, provider));
        if (!string.IsNullOrWhiteSpace(protectedKey))
        {
            try { return Task.FromResult(new Resolved(_protector.Unprotect(protectedKey), model, redact, "saved in the scheduler database", ws, provider)); }
            catch { return Task.FromResult(new Resolved(null, model, redact, "saved key could not be decrypted: enter it again", ws, provider)); }
        }
        return Task.FromResult(new Resolved(null, model, redact, "not set", ws, provider));
    }
}
