using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ReportScheduler.Services.Monitoring.Ai;
using VishAi.Brain;

namespace ReportScheduler.Services.VishAiHost;

/// <summary>VishAI's language model: the service chosen on Monitor &amp; AI settings (Claude with optional web search, Gemini or ChatGPT), multi-turn, with the organisation's own key.</summary>
public sealed class AnthropicChatModel : IVishAiModel
{
    private readonly IHttpClientFactory _http;
    private readonly IServiceScopeFactory _scopes;
    private readonly string _baseUrl;

    public AnthropicChatModel(IHttpClientFactory http, IServiceScopeFactory scopes, IConfiguration config)
    {
        _http = http; _scopes = scopes; _baseUrl = (config["Ai:BaseUrl"] ?? "https://api.anthropic.com").TrimEnd('/');
    }

    public async Task<ModelReply> ChatAsync(ModelRequest request, CancellationToken ct)
    {
        AiConfig.Resolved cfg;
        using (var scope = _scopes.CreateScope()) cfg = await scope.ServiceProvider.GetRequiredService<AiConfig>().GetAsync(ct);
        if (string.IsNullOrWhiteSpace(cfg.ApiKey)) throw new ClaudeApiException($"VishAI needs the {AiProviders.Short(cfg.Provider)} API key. An administrator can add it under Monitor & AI settings.");
        if (cfg.Provider != AiProviders.Anthropic)
        {
            // Gemini and ChatGPT: same conversation, no web search (it is wired to Claude's server tool only).
            IReadOnlyList<AiProviders.Turn> turns = request.Messages.Select(m => new AiProviders.Turn(m.Role, m.Content)).ToList();
            OtherAiClient other;
            using (var scope = _scopes.CreateScope()) other = scope.ServiceProvider.GetRequiredService<OtherAiClient>();
            var text = await other.SendAsync(cfg.Provider, cfg.ApiKey!, cfg.Model, request.System, turns, request.MaxTokens, ct);
            if (request.WebSearch) text += "\n\n_(Web search is only available with Claude; this answer is from " + AiProviders.Label(cfg.Provider) + " without it.)_";
            return new ModelReply(text, new List<WebSource>());
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = cfg.Model, ["max_tokens"] = request.MaxTokens, ["system"] = request.System,
            ["messages"] = request.Messages.Select(m => new { role = m.Role, content = m.Content }).ToArray()
        };
        if (request.WebSearch) payload["tools"] = new object[] { new { type = "web_search_20250305", name = "web_search", max_uses = 3 } };

        using var req = new HttpRequestMessage(HttpMethod.Post, ReportScheduler.Services.SecureUrl.Require(_baseUrl, "Ai:BaseUrl").GetLeftPart(UriPartial.Path).TrimEnd('/') + "/v1/messages");   // the API key is in a header: never over plain http
        req.Headers.Add("x-api-key", cfg.ApiKey); req.Headers.Add("anthropic-version", "2023-06-01");
        if (!string.IsNullOrWhiteSpace(cfg.WorkspaceId)) req.Headers.Add("anthropic-workspace-id", cfg.WorkspaceId);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        using var resp = await _http.CreateClient("claude").SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            string msg;
            try { msg = JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString() ?? body; } catch { msg = body.Length > 300 ? body[..300] : body; }
            if (request.WebSearch && msg.Contains("web_search", StringComparison.OrdinalIgnoreCase))
                throw new ClaudeApiException("Web search is not enabled for your Anthropic organisation. Enable it in the Anthropic console, or switch 'Web search' off in VishAI settings.", (int)resp.StatusCode);
            throw new ClaudeApiException(resp.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => "The Anthropic API key was rejected. Check it on the AI settings page.",
                System.Net.HttpStatusCode.TooManyRequests => "Anthropic rate limit reached. Try again in a minute.",
                _ => $"Anthropic API error ({(int)resp.StatusCode}): {ClaudeClient.WithHint(msg)}"
            }, (int)resp.StatusCode);
        }
        return Parse(body);
    }

    /// <summary>Text blocks become the answer; web search results and citations become the sources.</summary>
    public static ModelReply Parse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var text = new StringBuilder(); var sources = new List<WebSource>();
        foreach (var block in doc.RootElement.GetProperty("content").EnumerateArray())
        {
            var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "text")
            {
                text.Append(block.GetProperty("text").GetString());
                if (block.TryGetProperty("citations", out var cites) && cites.ValueKind == JsonValueKind.Array)
                    foreach (var c in cites.EnumerateArray())
                        if (c.TryGetProperty("url", out var u) && u.GetString() is { Length: > 0 } url) sources.Add(new WebSource(c.TryGetProperty("title", out var ti) ? ti.GetString() ?? url : url, url));
            }
            else if (type == "web_search_tool_result" && block.TryGetProperty("content", out var results) && results.ValueKind == JsonValueKind.Array)
                foreach (var r in results.EnumerateArray())
                    if (r.TryGetProperty("url", out var u) && u.GetString() is { Length: > 0 } url) sources.Add(new WebSource(r.TryGetProperty("title", out var ti) ? ti.GetString() ?? url : url, url));
        }
        return new ModelReply(text.ToString(), sources);
    }
}
