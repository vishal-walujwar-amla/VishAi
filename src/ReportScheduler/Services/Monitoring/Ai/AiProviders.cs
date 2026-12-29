using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Monitoring.Ai;

/// <summary>
/// The AI services VishAi can use: Claude (Anthropic), Gemini (Google) and ChatGPT (OpenAI). Each needs its own API key: a consumer
/// login in a desktop app or browser (claude.ai, gemini.google.com, chatgpt.com) cannot be used by another program.
/// The request formats are pure functions here so they are unit-tested without the network.
/// </summary>
public static class AiProviders
{
    public const string Anthropic = "anthropic", Gemini = "gemini", OpenAi = "openai";
    public static readonly string[] All = { Anthropic, Gemini, OpenAi };

    public static string Label(string? p) => p switch { Gemini => "Gemini (Google)", OpenAi => "ChatGPT (OpenAI)", _ => "Claude (Anthropic)" };
    public static string Short(string? p) => p switch { Gemini => "Google", OpenAi => "OpenAI", _ => "Anthropic" };
    public static string Normalize(string? p) => p is Gemini or OpenAi ? p : Anthropic;

    /// <summary>Defaults from each provider's own model page on 2026-12-29 (a balanced, not the most expensive, model).</summary>
    public static string DefaultModel(string? p) => p switch { Gemini => "gemini-3.8-flash", OpenAi => "gpt-6.2-sol", _ => "claude-sonnet-5-5" };

    /// <summary>Which service a model id belongs to. The router uses it, so a saved model can never be sent to the wrong company.</summary>
    public static string OfModel(string? model)
    {
        var m = (model ?? "").Trim().ToLowerInvariant();
        if (m.StartsWith("gemini") || m.StartsWith("models/gemini") || m.StartsWith("gemma")) return Gemini;
        if (m.StartsWith("gpt") || m.StartsWith("chatgpt") || Regex.IsMatch(m, @"^o\d")) return OpenAi;
        return Anthropic;
    }

    private static readonly Regex ModelId = new(@"^[A-Za-z0-9][A-Za-z0-9._:\-]{1,99}$", RegexOptions.CultureInvariant);

    /// <summary>Null when <paramref name="model"/> is a plausible id of <paramref name="provider"/>; else why not.</summary>
    public static string? CheckModel(string provider, string? model)
    {
        var m = (model ?? "").Trim();
        if (!ModelId.IsMatch(m)) return "A model id has letters, digits, '.', '-', '_' or ':' only (for example " + DefaultModel(provider) + ").";
        if (OfModel(m) != provider) return $"{m} is not a {Short(provider)} model (for example {DefaultModel(provider)}).";
        return null;
    }

    /// <summary>Keys are long and printable; a pasted sentence or a short value is a mistake.</summary>
    public static string? CheckKey(string provider, string? key)
    {
        var k = (key ?? "").Trim();
        if (k.Length < 20 || k.Length > 400 || k.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return provider switch
            {
                Gemini => "That does not look like a Gemini API key (Google AI Studio → Get API key; they usually start with AIza).",
                OpenAi => "That does not look like an OpenAI API key (platform.openai.com → API keys; they start with sk-).",
                _ => "That does not look like an Anthropic API key (they start with sk-ant-)."
            };
        return null;
    }

    public sealed record Turn(string Role, string Content);

    // ------------------------------------------------------------------ Gemini: POST {base}/v1beta/models/{model}:generateContent, header x-goog-api-key
    public static string GeminiPath(string model)
    {
        var m = model.Trim(); if (m.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) m = m[7..];
        return "/v1beta/models/" + Uri.EscapeDataString(m) + ":generateContent";
    }

    public static string GeminiBody(string system, IEnumerable<Turn> turns, int maxTokens) => JsonSerializer.Serialize(new
    {
        systemInstruction = new { parts = new[] { new { text = system } } },
        contents = turns.Select(t => new { role = t.Role == "assistant" ? "model" : "user", parts = new[] { new { text = t.Content } } }).ToArray(),
        generationConfig = new { maxOutputTokens = maxTokens },
    });

    /// <summary>The text of the first candidate; a blocked prompt or a safety stop becomes a clear error instead of an empty answer.</summary>
    public static string GeminiText(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("promptFeedback", out var pf) && pf.TryGetProperty("blockReason", out var br) && br.GetString() is { Length: > 0 } why)
            throw new ClaudeApiException($"Gemini refused the question ({why}).");
        if (!root.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array || cands.GetArrayLength() == 0)
            throw new ClaudeApiException("Gemini returned no answer.");
        var c = cands[0];
        var sb = new StringBuilder();
        if (c.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            foreach (var p in parts.EnumerateArray())
                if (p.TryGetProperty("text", out var t) && !(p.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True)) sb.Append(t.GetString());
        var finish = c.TryGetProperty("finishReason", out var fr) ? fr.GetString() : null;
        if (sb.Length == 0 && finish is not null and not "STOP" and not "MAX_TOKENS") throw new ClaudeApiException($"Gemini stopped without an answer ({finish}).");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ OpenAI: POST {base}/v1/chat/completions, Authorization: Bearer
    public static string OpenAiBody(string model, string system, IEnumerable<Turn> turns, int maxTokens) => JsonSerializer.Serialize(new
    {
        model,
        // "developer" replaces "system" on current models; store=false keeps the conversation out of OpenAI's stored completions.
        messages = new[] { new { role = "developer", content = system } }.Concat(turns.Select(t => new { role = t.Role == "assistant" ? "assistant" : "user", content = t.Content })).ToArray(),
        max_completion_tokens = maxTokens,
        store = false,
    });

    public static string OpenAiText(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("choices", out var ch) || ch.ValueKind != JsonValueKind.Array || ch.GetArrayLength() == 0)
            throw new ClaudeApiException("OpenAI returned no answer.");
        var msg = ch[0].GetProperty("message");
        if (msg.TryGetProperty("refusal", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() is { Length: > 0 } refusal)
            throw new ClaudeApiException("ChatGPT refused the question: " + refusal);
        var text = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        var finish = ch[0].TryGetProperty("finish_reason", out var f) ? f.GetString() : null;
        if (text.Length == 0 && finish == "content_filter") throw new ClaudeApiException("ChatGPT's content filter withheld the answer.");
        return text;
    }

    /// <summary>The provider's own error text: all three answer {"error":{"message":...}}.</summary>
    public static string ErrorText(string body)
    {
        try { return JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("message").GetString() ?? body; }
        catch { return body.Length > 300 ? body[..300] : body; }
    }

    public static string FailureMessage(string provider, int status, string providerText) => status switch
    {
        401 or 403 when provider != Gemini || !providerText.Contains("location", StringComparison.OrdinalIgnoreCase) => $"The {Short(provider)} API key was rejected. Check it on Monitor & AI settings.",
        400 when provider == Gemini && providerText.Contains("API key", StringComparison.OrdinalIgnoreCase) => "The Gemini API key was rejected. Check it on Monitor & AI settings.",
        404 => $"{Short(provider)} does not know that model ({providerText}). Pick another one on Monitor & AI settings.",
        429 => $"{Short(provider)} rate limit or quota reached. Try again in a minute, or check the plan and billing of the key.",
        _ => $"{Short(provider)} API error ({status}): {providerText}"
    };
}

/// <summary>
/// Sends one request to Gemini or OpenAI. Anthropic keeps its own client (<see cref="ClaudeClient"/>, web search for VishAI).
/// Base URLs can be changed for tests (Ai:GeminiBaseUrl, Ai:OpenAiBaseUrl) but must be https (http only to this machine): the key travels in a header.
/// </summary>
public sealed class OtherAiClient
{
    private readonly IHttpClientFactory _http;
    private readonly string _gemini, _openai;

    public OtherAiClient(IHttpClientFactory http, IConfiguration config)
    {
        _http = http;
        _gemini = (config["Ai:GeminiBaseUrl"] ?? "https://generativelanguage.googleapis.com").TrimEnd('/');
        _openai = (config["Ai:OpenAiBaseUrl"] ?? "https://api.openai.com").TrimEnd('/');
    }

    public async Task<string> SendAsync(string provider, string apiKey, string model, string system, IReadOnlyList<AiProviders.Turn> turns, int maxTokens, CancellationToken ct)
    {
        HttpRequestMessage req;
        if (provider == AiProviders.Gemini)
        {
            var root = SecureUrl.Require(_gemini, "Ai:GeminiBaseUrl").GetLeftPart(UriPartial.Authority);
            req = new HttpRequestMessage(HttpMethod.Post, root + AiProviders.GeminiPath(model));
            req.Headers.Add("x-goog-api-key", apiKey);   // never as ?key=: addresses end up in logs
            req.Content = new StringContent(AiProviders.GeminiBody(system, turns, maxTokens), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        else if (provider == AiProviders.OpenAi)
        {
            var root = SecureUrl.Require(_openai, "Ai:OpenAiBaseUrl").GetLeftPart(UriPartial.Authority);
            req = new HttpRequestMessage(HttpMethod.Post, root + "/v1/chat/completions");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(AiProviders.OpenAiBody(model, system, turns, maxTokens), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        else throw new ArgumentException("Anthropic requests go through ClaudeClient.", nameof(provider));

        using (req)
        {
            using var resp = await _http.CreateClient("claude").SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) throw new ClaudeApiException(AiProviders.FailureMessage(provider, (int)resp.StatusCode, AiProviders.ErrorText(body)), (int)resp.StatusCode);
            return provider == AiProviders.Gemini ? AiProviders.GeminiText(body) : AiProviders.OpenAiText(body);
        }
    }

    /// <summary>The model ids the key may use, for the settings page's list (Gemini: models that support generateContent).</summary>
    public async Task<List<string>> ModelsAsync(string provider, string apiKey, CancellationToken ct)
    {
        HttpRequestMessage req;
        if (provider == AiProviders.Gemini)
        {
            req = new HttpRequestMessage(HttpMethod.Get, SecureUrl.Require(_gemini, "Ai:GeminiBaseUrl").GetLeftPart(UriPartial.Authority) + "/v1beta/models?pageSize=200");
            req.Headers.Add("x-goog-api-key", apiKey);
        }
        else
        {
            req = new HttpRequestMessage(HttpMethod.Get, SecureUrl.Require(_openai, "Ai:OpenAiBaseUrl").GetLeftPart(UriPartial.Authority) + "/v1/models");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        using (req)
        {
            using var resp = await _http.CreateClient("claude").SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) throw new ClaudeApiException(AiProviders.FailureMessage(provider, (int)resp.StatusCode, AiProviders.ErrorText(body)), (int)resp.StatusCode);
            return ParseModels(provider, body);
        }
    }

    public static List<string> ParseModels(string provider, string body)
    {
        using var doc = JsonDocument.Parse(body);
        var list = new List<string>();
        if (provider == AiProviders.Gemini && doc.RootElement.TryGetProperty("models", out var ms))
        {
            foreach (var m in ms.EnumerateArray())
            {
                var gen = m.TryGetProperty("supportedGenerationMethods", out var g) && g.EnumerateArray().Any(x => x.GetString() == "generateContent");
                var name = m.TryGetProperty("baseModelId", out var b) && b.GetString() is { Length: > 0 } bid ? bid : m.TryGetProperty("name", out var n) ? (n.GetString() ?? "").Replace("models/", "") : "";
                if (gen && AiProviders.OfModel(name) == AiProviders.Gemini) list.Add(name);
            }
        }
        else if (provider == AiProviders.OpenAi && doc.RootElement.TryGetProperty("data", out var data))
            foreach (var m in data.EnumerateArray())
                if (m.TryGetProperty("id", out var id) && id.GetString() is { } s && AiProviders.OfModel(s) == AiProviders.OpenAi && !Regex.IsMatch(s, "audio|realtime|tts|transcribe|image|embedding|search|moderation", RegexOptions.IgnoreCase)) list.Add(s);
        return list.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).Take(200).ToList();
    }
}

/// <summary>
/// The <see cref="IClaudeClient"/> every AI feature uses (tuning, Query Assistant, Webstore brief, alert explanations): sends the request to the
/// company the model belongs to. The key and model come from <see cref="AiConfig"/>, which hands out the chosen provider's pair.
/// </summary>
public sealed class AiRouter : IClaudeClient
{
    private readonly ClaudeClient _claude;
    private readonly OtherAiClient _other;
    public AiRouter(ClaudeClient claude, OtherAiClient other) { _claude = claude; _other = other; }

    public Task<string> CompleteAsync(string apiKey, string model, string system, string user, int maxTokens, CancellationToken ct)
    {
        var p = AiProviders.OfModel(model);
        return p == AiProviders.Anthropic ? _claude.CompleteAsync(apiKey, model, system, user, maxTokens, ct)
            : _other.SendAsync(p, apiKey, model, system, new[] { new AiProviders.Turn("user", user) }, maxTokens, ct);
    }
}
