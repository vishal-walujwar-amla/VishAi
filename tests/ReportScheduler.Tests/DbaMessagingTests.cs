using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

public sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
{
    public List<(HttpRequestMessage Request, string Body)> Calls { get; } = new();
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
    public HttpClient CreateClient(string name) => new(this);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Calls.Add((request, body));
        return Respond(request);
    }
    public static HttpResponseMessage Json(HttpStatusCode code, string json) => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json"), ReasonPhrase = code.ToString() };
}

public class WhatsAppProviderTests
{
    private const string Token = "EAAG-SuperSecretToken-123";
    private static DbaNotificationChannel Channel(object? cfg = null) => new() { Kind = "WhatsApp", ConfigJson = JsonSerializer.Serialize(cfg ?? new { PhoneNumberId = "109876543210", TemplateName = "dba_alert", LanguageCode = "en", ParameterCount = 2 }) };
    private static DbaOutbox Msg(string to = "+14155550123") => new() { Kind = "Opened", Subject = "[CRITICAL] Full backup missed on ProdSql01 / Sales\nline two", TextBody = "[CRITICAL] Full backup missed on ProdSql01/Sales (BKP-FULL-001).\tNo completed backup.  https://dba.example.test/Dba/Incident?id=5", Recipients = to };

    [Fact]
    public async Task Sends_a_template_message_to_the_cloud_api_with_the_token_in_the_header_only()
    {
        var http = new FakeHttp { Respond = _ => FakeHttp.Json(HttpStatusCode.OK, "{\"messaging_product\":\"whatsapp\",\"messages\":[{\"id\":\"wamid.HBgM123\"}]}") };
        var r = await new WhatsAppNotificationProvider(http).SendAsync(Channel(), Token, Msg(), default);
        Assert.True(r.Success); Assert.Equal("wamid.HBgM123", r.ProviderMessageId);
        var (req, body) = Assert.Single(http.Calls);
        Assert.Equal("https://graph.facebook.com/v20.0/109876543210/messages", req.RequestUri!.ToString());
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme); Assert.Equal(Token, req.Headers.Authorization.Parameter);
        Assert.DoesNotContain(Token, body); Assert.DoesNotContain(Token, req.RequestUri.ToString());
        var j = JsonDocument.Parse(body).RootElement;
        Assert.Equal("whatsapp", j.GetProperty("messaging_product").GetString()); Assert.Equal("14155550123", j.GetProperty("to").GetString()); Assert.Equal("template", j.GetProperty("type").GetString());
        var t = j.GetProperty("template"); Assert.Equal("dba_alert", t.GetProperty("name").GetString()); Assert.Equal("en", t.GetProperty("language").GetProperty("code").GetString());
        var ps = t.GetProperty("components")[0].GetProperty("parameters");
        Assert.Equal(2, ps.GetArrayLength());
        foreach (var p in ps.EnumerateArray()) { var text = p.GetProperty("text").GetString()!; Assert.DoesNotContain('\n', text); Assert.DoesNotContain('\t', text); Assert.DoesNotContain("  ", text); Assert.Equal("text", p.GetProperty("type").GetString()); }
    }

    [Fact]
    public async Task One_parameter_templates_send_only_the_headline()
    {
        var http = new FakeHttp();
        await new WhatsAppNotificationProvider(http).SendAsync(Channel(new { PhoneNumberId = "109876543210", TemplateName = "dba_alert", ParameterCount = 1 }), Token, Msg(), default);
        Assert.Equal(1, JsonDocument.Parse(http.Calls[0].Body).RootElement.GetProperty("template").GetProperty("components")[0].GetProperty("parameters").GetArrayLength());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)] [InlineData(HttpStatusCode.NotFound, true)] [InlineData(HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(HttpStatusCode.TooManyRequests, false)] [InlineData(HttpStatusCode.InternalServerError, false)] [InlineData(HttpStatusCode.BadGateway, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)] [InlineData(HttpStatusCode.Forbidden, false)] [InlineData(HttpStatusCode.RequestTimeout, false)]
    public async Task Failures_are_permanent_only_when_a_retry_cannot_help(HttpStatusCode code, bool permanent)
    {
        var http = new FakeHttp { Respond = _ => FakeHttp.Json(code, "{\"error\":{\"message\":\"Recipient phone number not in allowed list\",\"code\":131030}}") };
        var r = await new WhatsAppNotificationProvider(http).SendAsync(Channel(), Token, Msg(), default);
        Assert.False(r.Success); Assert.Equal(permanent, r.Permanent); Assert.Contains("allowed list", r.Error);
    }

    [Fact]
    public async Task A_token_echoed_by_the_server_or_a_network_error_never_reaches_the_error_text()
    {
        var http = new FakeHttp { Respond = _ => FakeHttp.Json(HttpStatusCode.Unauthorized, "{\"error\":{\"message\":\"Invalid OAuth access token: " + Token + "\"}}") };
        var r = await new WhatsAppNotificationProvider(http).SendAsync(Channel(), Token, Msg(), default);
        Assert.DoesNotContain(Token, r.Error); Assert.Contains("***", r.Error);
        http.Respond = _ => throw new HttpRequestException("connection to host failed for token " + Token);
        r = await new WhatsAppNotificationProvider(http).SendAsync(Channel(), Token, Msg(), default);
        Assert.False(r.Success); Assert.False(r.Permanent); Assert.DoesNotContain(Token, r.Error);
    }

    [Fact]
    public async Task Bad_configuration_missing_token_and_bad_numbers_fail_without_any_request()
    {
        var http = new FakeHttp(); var p = new WhatsAppNotificationProvider(http);
        Assert.True((await p.SendAsync(Channel(new { PhoneNumberId = "abc", TemplateName = "dba_alert" }), Token, Msg(), default)).Permanent);
        Assert.True((await p.SendAsync(Channel(new { PhoneNumberId = "109876543210", TemplateName = "Bad Name" }), Token, Msg(), default)).Permanent);
        Assert.Contains("access token", (await p.SendAsync(Channel(), null, Msg(), default)).Error);
        Assert.True((await p.SendAsync(Channel(), Token, Msg("0044123"), default)).Permanent);
        Assert.True((await p.SendAsync(Channel(), Token, Msg("+14155550123,+14155550124"), default)).Permanent);      // one number per message
        Assert.Empty(http.Calls);
    }

    [Theory]
    [InlineData("https://graph.facebook.com", true)] [InlineData("http://graph.facebook.com", false)] [InlineData("https://127.0.0.1", false)] [InlineData("https://localhost", false)]
    [InlineData("https://10.0.0.5/x", false)] [InlineData("https://user:pw@graph.facebook.com", false)] [InlineData("https://evil.example.com", false)] [InlineData("not a url", false)]
    public void The_cloud_api_address_is_restricted(string url, bool ok) =>
        Assert.Equal(ok, new WhatsAppChannelConfig { PhoneNumberId = "109876543210", TemplateName = "dba_alert", BaseUrl = url }.Validate() is null);
}

public class SmsProviderTests
{
    private const string Token = "twilio-auth-token-abc123";
    private static readonly string Sid = "AC" + new string('a', 32);
    private static DbaNotificationChannel Twilio(object? extra = null) => new() { Kind = "Sms", ConfigJson = JsonSerializer.Serialize(extra ?? new { Provider = "Twilio", AccountSid = Sid, From = "+15005550006" }) };
    private static DbaOutbox Msg(string text = "[WARNING] Volume D: is 72% full on ProdSql01 (DISK-001).") => new() { Kind = "Opened", Subject = "subject", TextBody = text, Recipients = "+14155550123" };

    [Fact]
    public async Task Twilio_request_uses_basic_auth_form_fields_and_the_documented_endpoint()
    {
        var http = new FakeHttp { Respond = _ => FakeHttp.Json(HttpStatusCode.Created, "{\"sid\":\"SM123\",\"status\":\"queued\"}") };
        var r = await new SmsNotificationProvider(http).SendAsync(Twilio(), Token, Msg(), default);
        Assert.True(r.Success); Assert.Equal("SM123", r.ProviderMessageId);
        var (req, body) = Assert.Single(http.Calls);
        Assert.Equal($"https://api.twilio.com/2010-04-01/Accounts/{Sid}/Messages.json", req.RequestUri!.ToString());
        Assert.Equal("Basic", req.Headers.Authorization!.Scheme);
        Assert.Equal($"{Sid}:{Token}", Encoding.UTF8.GetString(Convert.FromBase64String(req.Headers.Authorization.Parameter!)));
        Assert.Contains("To=%2B14155550123", body); Assert.Contains("From=%2B15005550006", body); Assert.Contains("Body=", body); Assert.DoesNotContain(Token, body);
    }

    [Fact]
    public async Task A_messaging_service_replaces_the_from_number_and_long_texts_are_cut()
    {
        var http = new FakeHttp();
        await new SmsNotificationProvider(http).SendAsync(Twilio(new { Provider = "Twilio", AccountSid = Sid, MessagingServiceSid = "MG" + new string('b', 32) }), Token, Msg(new string('x', 900)), default);
        var body = http.Calls[0].Body;
        Assert.Contains("MessagingServiceSid=MG", body); Assert.DoesNotContain("From=", body);
        var text = Uri.UnescapeDataString(body.Split('&').First(p => p.StartsWith("Body=")).Substring(5).Replace('+', ' '));
        Assert.True(text.Length <= 320, "length " + text.Length);
    }

    [Fact]
    public async Task Twilio_errors_are_read_scrubbed_and_classified()
    {
        var http = new FakeHttp { Respond = _ => FakeHttp.Json(HttpStatusCode.BadRequest, "{\"code\":21211,\"message\":\"The 'To' number is not a valid phone number\",\"status\":400}") };
        var r = await new SmsNotificationProvider(http).SendAsync(Twilio(), Token, Msg(), default);
        Assert.False(r.Success); Assert.True(r.Permanent); Assert.Contains("not a valid phone number", r.Error);
        http.Respond = _ => FakeHttp.Json(HttpStatusCode.ServiceUnavailable, "{\"message\":\"down " + Token + "\"}");
        r = await new SmsNotificationProvider(http).SendAsync(Twilio(), Token, Msg(), default);
        Assert.False(r.Permanent); Assert.DoesNotContain(Token, r.Error);
        Assert.Contains("auth token", (await new SmsNotificationProvider(new FakeHttp()).SendAsync(Twilio(), null, Msg(), default)).Error);
    }

    [Fact]
    public async Task The_webhook_gateway_posts_json_with_an_optional_bearer_token()
    {
        var http = new FakeHttp { Respond = _ => FakeHttp.Json(HttpStatusCode.OK, "{\"id\":\"gw-9\"}") };
        var ch = new DbaNotificationChannel { Kind = "Sms", ConfigJson = JsonSerializer.Serialize(new { Provider = "Webhook", WebhookUrl = "https://sms-gateway.example.com/send" }) };
        var r = await new SmsNotificationProvider(http).SendAsync(ch, Token, Msg(), default);
        Assert.True(r.Success); Assert.Equal("gw-9", r.ProviderMessageId);
        var (req, body) = Assert.Single(http.Calls);
        Assert.Equal("https://sms-gateway.example.com/send", req.RequestUri!.ToString()); Assert.Equal(Token, req.Headers.Authorization!.Parameter);
        var j = JsonDocument.Parse(body).RootElement; Assert.Equal("+14155550123", j.GetProperty("to").GetString()); Assert.Contains("DISK-001", j.GetProperty("message").GetString());
        var noAuth = new FakeHttp(); await new SmsNotificationProvider(noAuth).SendAsync(ch, null, Msg(), default); Assert.Null(noAuth.Calls[0].Request.Headers.Authorization);
    }

    [Theory]
    [InlineData("http://gw.example.com/x")] [InlineData("https://192.168.1.4/x")] [InlineData("https://localhost/x")] [InlineData("https://gateway/x")] [InlineData("https://box.local/x")]
    public void The_webhook_address_must_be_a_public_https_name(string url) => Assert.NotNull(new SmsChannelConfig { Provider = "Webhook", WebhookUrl = url }.Validate());

    [Fact]
    public void Sms_configuration_is_validated()
    {
        Assert.Null(new SmsChannelConfig { Provider = "Twilio", AccountSid = Sid, From = "+15005550006" }.Validate());
        Assert.Null(new SmsChannelConfig { Provider = "Twilio", AccountSid = Sid, From = "VishAI" }.Validate());           // alphanumeric sender id
        Assert.NotNull(new SmsChannelConfig { Provider = "Twilio", AccountSid = "ACxyz", From = "+15005550006" }.Validate());
        Assert.NotNull(new SmsChannelConfig { Provider = "Twilio", AccountSid = Sid, From = "123" }.Validate());
        Assert.NotNull(new SmsChannelConfig { Provider = "Pigeon" }.Validate());
    }
}

public class MessageTextTests
{
    [Fact]
    public void Phone_text_is_one_short_line_without_markup_or_query_text()
    {
        var inc = new DbaIncidentLike(5, "Critical", "Full backup missed", "Sales", "BKP-FULL-001");
        var t = MessageText.Build(inc, "Opened", "ProdSql01", "No completed backup\nsince <b>Sunday</b>.", "https://dba.example.test/");
        Assert.StartsWith("[CRITICAL] Full backup missed on ProdSql01/Sales (BKP-FULL-001).", t); Assert.DoesNotContain('\n', t); Assert.True(t.Length <= 320);
        Assert.EndsWith("https://dba.example.test/Dba/Incident?id=5", t);
        Assert.StartsWith("[RESOLVED]", MessageText.Build(inc, "Recovered", "S", "ignored", ""));
        Assert.DoesNotContain("ignored", MessageText.Build(inc, "Recovered", "S", "ignored", ""));
        Assert.True(MessageText.Build(inc with { Title = new string('t', 900) }, "Opened", "S", new string('e', 900), "https://x.example.com").Length <= 320);
    }

    [Fact]
    public void Phone_numbers_are_validated_split_and_masked()
    {
        Assert.True(PhoneNumbers.IsValid("+14155550123")); Assert.True(PhoneNumbers.IsValid("+919876543210"));
        Assert.False(PhoneNumbers.IsValid("14155550123")); Assert.False(PhoneNumbers.IsValid("+0123456789")); Assert.False(PhoneNumbers.IsValid("+1415")); Assert.False(PhoneNumbers.IsValid(null)); Assert.False(PhoneNumbers.IsValid("+1 415 555 0123"));
        Assert.Equal(new[] { "+14155550123", "+919876543210" }, PhoneNumbers.Split("+14155550123; +919876543210,+14155550123"));
        Assert.Equal("14155550123", PhoneNumbers.Digits("+14155550123"));
        Assert.DoesNotContain("5550", PhoneNumbers.Mask("+14155550123")); Assert.EndsWith("23", PhoneNumbers.Mask("+14155550123"));
    }
}

[Collection("LocalDb")]
public class DbaMessagingPipelineTests : IAsyncLifetime
{
    private readonly DbaKit _k = new();
    public Task InitializeAsync() => _k.InitializeAsync();
    public Task DisposeAsync() => _k.DisposeAsync();

    [LocalDbFact]
    public async Task Phone_channels_get_one_message_per_number_and_a_permanent_failure_goes_straight_to_dead_letter()
    {
        var tid = await _k.SeedTargetAsync();
        await _k.SeedRunAsync(tid, Collectors.BackupHistory, DbaKit.Now); await _k.SeedDatabaseAsync(tid); await _k.SeedBackupsAsync(tid, thisSundayFull: false);
        int ch;
        await using (var scope = _k.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var c = new DbaNotificationChannel { Kind = "WhatsApp", Name = "wa", ConfigJson = JsonSerializer.Serialize(new { PhoneNumberId = "109876543210", TemplateName = "dba_alert" }), SecretProtected = _k.Protector.Protect("token") };
            db.DbaNotificationChannels.Add(c); await db.SaveChangesAsync(); ch = c.Id;
            db.DbaRoutingRules.Add(new DbaRoutingRule { Name = "wa", ChannelId = ch, Recipients = "+14155550123, +919876543210", MinSeverity = "Warning" }); await db.SaveChangesAsync();
        }
        await _k.Eval(tid, "backup", DbaKit.Now);
        var rows = await _k.Q(db => db.DbaOutbox.Where(o => o.ChannelId == ch).ToListAsync());
        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "+14155550123", "+919876543210" }, rows.Select(r => r.Recipients).OrderBy(x => x));
        Assert.All(rows, r => { Assert.False(string.IsNullOrEmpty(r.TextBody)); Assert.DoesNotContain("<", r.TextBody); Assert.DoesNotContain("Password", r.TextBody!, StringComparison.OrdinalIgnoreCase); });
        // re-evaluating does not queue them again
        await _k.Eval(tid, "backup", DbaKit.Now.AddMinutes(1));
        Assert.Equal(2, await _k.Q(db => db.DbaOutbox.CountAsync(o => o.ChannelId == ch)));

        // number 1 is permanently invalid (the provider says so), number 2 works: only number 1 is dead-lettered, number 2 is delivered exactly once
        _k.FakePhone.Behavior = m => m.Recipients == "+14155550123" ? new SendResult(false, "Recipient not allowed", null, Permanent: true) : new SendResult(true, null, "wamid.1");
        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync("w", default, DbaKit.Now);
        var after = await _k.Q(db => db.DbaOutbox.Where(o => o.ChannelId == ch).ToListAsync());
        var bad = after.Single(r => r.Recipients == "+14155550123"); var good = after.Single(r => r.Recipients == "+919876543210");
        Assert.Equal("DeadLetter", bad.Status); Assert.Equal(1, bad.Attempts); Assert.Equal("Recipient not allowed", bad.LastError);
        Assert.Equal("Sent", good.Status); Assert.Equal("wamid.1", good.ProviderMessageId);
        Assert.Single(_k.FakePhone.Sent);

        // fixed on the provider side: a manual retry sends to number 1 only
        _k.FakePhone.Behavior = _ => new SendResult(true, null, "wamid.2");
        using (var scope = _k.Scope()) Assert.Null(await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RetryAsync(bad.Id, "alice", default));
        using (var scope = _k.Scope()) await scope.ServiceProvider.GetRequiredService<DbaOutboxDispatcher>().RunOnceAsync("w", default, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(2, _k.FakePhone.Sent.Count); Assert.Equal(new[] { "+14155550123", "+919876543210" }, _k.FakePhone.Sent.Select(m => m.Recipients).OrderBy(x => x));
    }
}
