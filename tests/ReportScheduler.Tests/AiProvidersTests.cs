using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ReportScheduler.Services.Monitoring.Ai;
using Xunit;

namespace ReportScheduler.Tests;

public class AiProvidersTests
{
    [Theory]
    [InlineData("claude-sonnet-5-5", "anthropic")]
    [InlineData("gemini-3.8-flash", "gemini")]
    [InlineData("models/gemini-3.1-pro-preview", "gemini")]
    [InlineData("gpt-6.2-sol", "openai")]
    [InlineData("o4-mini", "openai")]
    [InlineData("chatgpt-4o-latest", "openai")]
    [InlineData("", "anthropic")]
    public void Model_ids_map_to_their_company(string model, string provider) => Assert.Equal(provider, AiProviders.OfModel(model));

    [Fact]
    public void A_model_of_another_company_or_with_odd_characters_is_refused()
    {
        Assert.Null(AiProviders.CheckModel("gemini", "gemini-3.8-flash"));
        Assert.NotNull(AiProviders.CheckModel("gemini", "gpt-6.2-sol"));
        Assert.NotNull(AiProviders.CheckModel("openai", "gpt-6/../../v1/files"));
        Assert.NotNull(AiProviders.CheckModel("anthropic", "claude sonnet"));
    }

    [Fact]
    public void Keys_must_look_like_keys()
    {
        Assert.Null(AiProviders.CheckKey("gemini", "AIzaSyA1234567890abcdefghijk"));
        Assert.NotNull(AiProviders.CheckKey("gemini", "short"));
        Assert.NotNull(AiProviders.CheckKey("openai", "sk-has a space in the middle 12345"));
    }

    [Fact]
    public void Gemini_request_carries_system_text_turns_and_limit()
    {
        var body = AiProviders.GeminiBody("Be brief.", new[] { new AiProviders.Turn("user", "hi"), new AiProviders.Turn("assistant", "hello"), new AiProviders.Turn("user", "why?") }, 300);
        var j = JsonDocument.Parse(body).RootElement;
        Assert.Equal("Be brief.", j.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        var c = j.GetProperty("contents");
        Assert.Equal(new[] { "user", "model", "user" }, c.EnumerateArray().Select(x => x.GetProperty("role").GetString()).ToArray());
        Assert.Equal(300, j.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("/v1beta/models/gemini-3.8-flash:generateContent", AiProviders.GeminiPath("models/gemini-3.8-flash"));
    }

    [Fact]
    public void Gemini_answer_blocked_and_empty_cases()
    {
        Assert.Equal("OK there", AiProviders.GeminiText("""{"candidates":[{"content":{"role":"model","parts":[{"text":"thinking","thought":true},{"text":"OK"},{"text":" there"}]},"finishReason":"STOP"}]}"""));
        Assert.Contains("SAFETY", Assert.Throws<ClaudeApiException>(() => AiProviders.GeminiText("""{"promptFeedback":{"blockReason":"SAFETY"}}""")).Message);
        Assert.Contains("RECITATION", Assert.Throws<ClaudeApiException>(() => AiProviders.GeminiText("""{"candidates":[{"finishReason":"RECITATION"}]}""")).Message);
    }

    [Fact]
    public void OpenAi_request_uses_developer_role_completion_tokens_and_no_storage()
    {
        var j = JsonDocument.Parse(AiProviders.OpenAiBody("gpt-6.2-sol", "Be brief.", new[] { new AiProviders.Turn("user", "hi") }, 100)).RootElement;
        Assert.Equal("gpt-6.2-sol", j.GetProperty("model").GetString());
        Assert.Equal("developer", j.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("user", j.GetProperty("messages")[1].GetProperty("role").GetString());
        Assert.Equal(100, j.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(j.GetProperty("store").GetBoolean());
        Assert.False(j.TryGetProperty("max_tokens", out _));
    }

    [Fact]
    public void OpenAi_answer_refusal_and_filter()
    {
        Assert.Equal("OK", AiProviders.OpenAiText("""{"choices":[{"message":{"role":"assistant","content":"OK","refusal":null},"finish_reason":"stop"}]}"""));
        Assert.Contains("cannot", Assert.Throws<ClaudeApiException>(() => AiProviders.OpenAiText("""{"choices":[{"message":{"content":null,"refusal":"I cannot"},"finish_reason":"stop"}]}""")).Message);
        Assert.Throws<ClaudeApiException>(() => AiProviders.OpenAiText("""{"choices":[{"message":{"content":null},"finish_reason":"content_filter"}]}"""));
    }

    [Fact]
    public void Errors_are_worded_per_company()
    {
        Assert.Equal("bad key here", AiProviders.ErrorText("""{"error":{"code":400,"message":"bad key here","status":"INVALID_ARGUMENT"}}"""));
        Assert.Contains("OpenAI API key was rejected", AiProviders.FailureMessage("openai", 401, "x"));
        Assert.Contains("Gemini API key was rejected", AiProviders.FailureMessage("gemini", 400, "API key not valid. Please pass a valid API key."));
        Assert.Contains("rate limit", AiProviders.FailureMessage("gemini", 429, "x"));
    }

    [Fact]
    public void Model_lists_keep_only_chat_models()
    {
        var g = OtherAiClient.ParseModels("gemini", """{"models":[{"name":"models/gemini-3.8-flash","baseModelId":"gemini-3.8-flash","supportedGenerationMethods":["generateContent"]},{"name":"models/text-embedding-9","supportedGenerationMethods":["embedContent"]}]}""");
        Assert.Equal(new[] { "gemini-3.8-flash" }, g);
        var o = OtherAiClient.ParseModels("openai", """{"data":[{"id":"gpt-6.2-sol"},{"id":"gpt-6-realtime"},{"id":"text-embedding-4"},{"id":"o4-mini"}]}""");
        Assert.Equal(new[] { "gpt-6.2-sol", "o4-mini" }, o);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public HttpRequestMessage? Last; public string? Body;
        public Func<HttpRequestMessage, HttpResponseMessage> Reply = _ => new HttpResponseMessage(HttpStatusCode.OK);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        { Last = r; Body = r.Content is null ? null : await r.Content.ReadAsStringAsync(ct); return Reply(r); }
    }
    private sealed class Factory : IHttpClientFactory { public HttpClient C = null!; public HttpClient CreateClient(string name) => C; }

    private static (OtherAiClient, Handler) Client(Dictionary<string, string?>? cfg = null)
    {
        var h = new Handler();
        var f = new Factory { C = new HttpClient(h) };
        return (new OtherAiClient(f, new ConfigurationBuilder().AddInMemoryCollection(cfg ?? new()).Build()), h);
    }

    [Fact]
    public async Task Gemini_key_goes_in_a_header_never_in_the_address()
    {
        var (c, h) = Client();
        h.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"candidates":[{"content":{"parts":[{"text":"OK"}]},"finishReason":"STOP"}]}""") };
        var text = await c.SendAsync("gemini", "AIzaSECRET-0000000000000", "gemini-3.8-flash", "sys", new[] { new AiProviders.Turn("user", "ping") }, 16, default);
        Assert.Equal("OK", text);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.8-flash:generateContent", h.Last!.RequestUri!.ToString());
        Assert.DoesNotContain("SECRET", h.Last.RequestUri.ToString());
        Assert.Equal("AIzaSECRET-0000000000000", h.Last.Headers.GetValues("x-goog-api-key").Single());
    }

    [Fact]
    public async Task OpenAi_uses_bearer_and_maps_401()
    {
        var (c, h) = Client();
        h.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":{"message":"Incorrect API key provided"}}""") };
        var ex = await Assert.ThrowsAsync<ClaudeApiException>(() => c.SendAsync("openai", "sk-test-000000000000000000", "gpt-6.2-sol", "sys", new[] { new AiProviders.Turn("user", "ping") }, 16, default));
        Assert.Contains("OpenAI API key was rejected", ex.Message);
        Assert.Equal("Bearer", h.Last!.Headers.Authorization!.Scheme);
        Assert.Equal("https://api.openai.com/v1/chat/completions", h.Last.RequestUri!.ToString());
    }

    [Fact]
    public async Task A_plain_http_base_url_to_another_machine_is_refused()
    {
        var (c, _) = Client(new() { ["Ai:OpenAiBaseUrl"] = "http://evil.example.com" });
        await Assert.ThrowsAnyAsync<Exception>(() => c.SendAsync("openai", "sk-test-000000000000000000", "gpt-6.2-sol", "s", new[] { new AiProviders.Turn("user", "x") }, 8, default));
    }
}
