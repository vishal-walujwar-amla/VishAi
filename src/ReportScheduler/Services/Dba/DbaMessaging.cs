using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Dba;

public static class PhoneNumbers
{
    private static readonly Regex E164 = new(@"^\+[1-9]\d{6,14}$", RegexOptions.Compiled);
    public static bool IsValid(string? n) => n is not null && E164.IsMatch(n.Trim());
    /// <summary>The Cloud API wants the number without the plus sign.</summary>
    public static string Digits(string n) => n.Trim().TrimStart('+');
    public static string[] Split(string recipients) => recipients.Split(new[] { ',', ';', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
    /// <summary>Shows enough to recognize a number in a log or an error without exposing it: +1415*****23.</summary>
    public static string Mask(string n) => n.Length <= 6 ? "***" : n[..5] + new string('*', n.Length - 7) + n[^2..];
}

/// <summary>Everything a WhatsApp or SMS message needs to know about an incident, as plain text.</summary>
public static class MessageText
{
    /// <summary>One line of plain text for a phone: severity, what, where, rule, the first thing observed, a link. No markup, no query text, no credentials, no paths.</summary>
    public static string Build(DbaIncidentLike inc, string kind, string targetName, string? firstEvidence, string baseUrl)
    {
        var tag = kind switch { "Recovered" => "RESOLVED", "Escalated" => "ESCALATED", "Reminder" => "REMINDER", "Test" => "TEST", _ => inc.Severity.ToUpperInvariant() };
        var where = string.IsNullOrEmpty(inc.Database) ? targetName : $"{targetName}/{inc.Database}";
        var sb = new StringBuilder($"[{tag}] {inc.Title} on {where} ({inc.RuleId}).");
        if (!string.IsNullOrWhiteSpace(firstEvidence) && kind != "Recovered") sb.Append(' ').Append(Trim(Plain(firstEvidence!), 140));
        if (!string.IsNullOrWhiteSpace(baseUrl)) sb.Append(' ').Append(baseUrl.TrimEnd('/')).Append("/Dba/Incident?id=").Append(inc.Id.ToString(CultureInfo.InvariantCulture));
        return Trim(Plain(sb.ToString()), 320);
    }

    /// <summary>Template parameters and SMS bodies must be a single line without control characters.</summary>
    public static string Plain(string s) => Regex.Replace(Regex.Replace(s, @"[\r\n\t]+", " "), @"\s{2,}", " ").Trim();
    public static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}

public sealed record DbaIncidentLike(long Id, string Severity, string Title, string? Database, string RuleId);

// ====================================================================================================================== WhatsApp

public sealed class WhatsAppChannelConfig
{
    /// <summary>The WhatsApp Business phone number id (not the phone number itself).</summary>
    public string PhoneNumberId { get; set; } = "";
    /// <summary>The approved message template. Business-initiated messages outside a 24 hour conversation must use one.</summary>
    public string TemplateName { get; set; } = "";
    public string LanguageCode { get; set; } = "en";
    public string ApiVersion { get; set; } = "v20.0";
    /// <summary>How many body parameters the template has: 1 = headline only, 2 = headline and detail.</summary>
    public int ParameterCount { get; set; } = 2;
    public string BaseUrl { get; set; } = "https://graph.facebook.com";

    public static WhatsAppChannelConfig Parse(string? json)
    {
        try { return JsonSerializer.Deserialize<WhatsAppChannelConfig>(json ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); } catch (JsonException) { return new(); }
    }

    public string? Validate()
    {
        if (!Regex.IsMatch(PhoneNumberId ?? "", @"^\d{5,30}$")) return "Enter the WhatsApp Business phone number id (digits only).";
        if (!Regex.IsMatch(TemplateName ?? "", @"^[a-z0-9_]{1,512}$")) return "The template name uses lowercase letters, digits and underscores, exactly as approved in WhatsApp Manager.";
        if (!Regex.IsMatch(LanguageCode ?? "", @"^[a-z]{2}(_[A-Z]{2})?$")) return "Language code looks like en or en_GB.";
        if (!Regex.IsMatch(ApiVersion ?? "", @"^v\d{1,2}\.\d$")) return "API version looks like v20.0.";
        if (ParameterCount is < 1 or > 2) return "The template must have 1 or 2 body parameters.";
        return DbaUrls.ValidateHttps(BaseUrl, allowedHosts: new[] { "graph.facebook.com" }, strict: true);
    }
}

public static class DbaUrls
{
    /// <summary>Outbound notification URLs must be https and, unless the host is explicitly allowed, a public name: no IP literals, no localhost, no internal names.</summary>
    public static string? ValidateHttps(string? url, string[]? allowedHosts = null, bool strict = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return "The address must be a complete https:// URL.";
        if (u.UserInfo.Length > 0) return "The address must not contain a user name or password.";
        if (allowedHosts is not null && allowedHosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase)) return null;
        if (strict && allowedHosts is not null) return "This address must be " + string.Join(" or ", allowedHosts) + ": the token is only ever sent to the vendor's own host.";
        if (u.HostNameType != UriHostNameType.Dns || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || !u.Host.Contains('.') || u.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return "The address must use a public host name (not an IP address, localhost or an internal name).";
        return null;
    }
}

internal static class HttpResults
{
    /// <summary>Permanent = retrying the same message cannot succeed (bad request, unknown recipient, bad template). Rate limits, server errors and authentication problems are retried.</summary>
    public static bool IsPermanent(HttpStatusCode code) => (int)code is >= 400 and < 500 && code is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
    public static string ErrorText(string? body, string fallback, string? secret)
    {
        var t = fallback;
        try
        {
            using var doc = JsonDocument.Parse(body ?? "");
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object) t = (e.TryGetProperty("message", out var m) ? m.GetString() : null) ?? fallback;
            else if (root.TryGetProperty("message", out var m2) && m2.ValueKind == JsonValueKind.String) t = m2.GetString() ?? fallback;
        }
        catch (JsonException) { }
        return EmailNotificationProvider.Scrub(t, secret);
    }
}

public sealed class WhatsAppNotificationProvider : INotificationProvider
{
    private readonly IHttpClientFactory _http;
    public WhatsAppNotificationProvider(IHttpClientFactory http) => _http = http;
    public string Kind => "WhatsApp";

    public async Task<SendResult> SendAsync(Data.DbaNotificationChannel channel, string? secret, Data.DbaOutbox message, CancellationToken ct)
    {
        var cfg = WhatsAppChannelConfig.Parse(channel.ConfigJson);
        if (cfg.Validate() is { } bad) return new SendResult(false, "WhatsApp channel is not configured correctly: " + bad, Permanent: true);
        if (string.IsNullOrEmpty(secret)) return new SendResult(false, "No access token is stored for this WhatsApp channel.", Permanent: true);
        var numbers = PhoneNumbers.Split(message.Recipients);
        if (numbers.Length != 1 || !PhoneNumbers.IsValid(numbers[0])) return new SendResult(false, "Each WhatsApp message goes to exactly one valid number in international format.", Permanent: true);

        var headline = MessageText.Trim(MessageText.Plain(message.Subject), 300);
        var detail = MessageText.Trim(MessageText.Plain(message.TextBody ?? message.Subject), 900);
        var parameters = new List<object> { new { type = "text", text = headline } };
        if (cfg.ParameterCount >= 2) parameters.Add(new { type = "text", text = detail });
        var payload = new
        {
            messaging_product = "whatsapp", to = PhoneNumbers.Digits(numbers[0]), type = "template",
            template = new { name = cfg.TemplateName, language = new { code = cfg.LanguageCode }, components = new object[] { new { type = "body", parameters } } }
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{cfg.BaseUrl.TrimEnd('/')}/{cfg.ApiVersion}/{cfg.PhoneNumberId}/messages") { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        try
        {
            using var res = await _http.CreateClient("dba-notify").SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode)
            {
                string? id = null;
                try { id = JsonDocument.Parse(body).RootElement.GetProperty("messages")[0].GetProperty("id").GetString(); } catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
                return new SendResult(true, null, id);
            }
            return new SendResult(false, $"WhatsApp refused the message ({(int)res.StatusCode}): " + HttpResults.ErrorText(body, res.ReasonPhrase ?? "error", secret), null, HttpResults.IsPermanent(res.StatusCode));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return new SendResult(false, "WhatsApp could not be reached: " + EmailNotificationProvider.Scrub(ex.Message, secret)); }
    }
}

// ====================================================================================================================== SMS

public sealed class SmsChannelConfig
{
    /// <summary>Twilio | Webhook</summary>
    public string Provider { get; set; } = "Twilio";
    public string AccountSid { get; set; } = "";
    /// <summary>The sending number in international format, or an alphanumeric sender id where the country allows it. Ignored when MessagingServiceSid is set.</summary>
    public string From { get; set; } = "";
    public string MessagingServiceSid { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.twilio.com";
    /// <summary>For the Webhook gateway: the https endpoint that sends the SMS.</summary>
    public string WebhookUrl { get; set; } = "";

    public static SmsChannelConfig Parse(string? json)
    {
        try { return JsonSerializer.Deserialize<SmsChannelConfig>(json ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); } catch (JsonException) { return new(); }
    }

    public string? Validate()
    {
        if (Provider == "Twilio")
        {
            if (!Regex.IsMatch(AccountSid ?? "", @"^AC[0-9a-fA-F]{32}$")) return "The Twilio account SID starts with AC followed by 32 characters.";
            if (string.IsNullOrWhiteSpace(MessagingServiceSid) ? !(PhoneNumbers.IsValid(From) || Regex.IsMatch(From ?? "", @"^[A-Za-z][A-Za-z0-9 ]{1,10}$")) : !Regex.IsMatch(MessagingServiceSid, @"^MG[0-9a-fA-F]{32}$"))
                return "Enter the sending number (+14155550123), an alphanumeric sender id, or a messaging service SID (MG...).";
            return DbaUrls.ValidateHttps(BaseUrl, allowedHosts: new[] { "api.twilio.com" }, strict: true);
        }
        if (Provider == "Webhook") return DbaUrls.ValidateHttps(WebhookUrl);
        return "Provider must be Twilio or Webhook.";
    }
}

public sealed class SmsNotificationProvider : INotificationProvider
{
    private readonly IHttpClientFactory _http;
    public SmsNotificationProvider(IHttpClientFactory http) => _http = http;
    public string Kind => "Sms";

    public async Task<SendResult> SendAsync(Data.DbaNotificationChannel channel, string? secret, Data.DbaOutbox message, CancellationToken ct)
    {
        var cfg = SmsChannelConfig.Parse(channel.ConfigJson);
        if (cfg.Validate() is { } bad) return new SendResult(false, "SMS channel is not configured correctly: " + bad, Permanent: true);
        var numbers = PhoneNumbers.Split(message.Recipients);
        if (numbers.Length != 1 || !PhoneNumbers.IsValid(numbers[0])) return new SendResult(false, "Each SMS goes to exactly one valid number in international format.", Permanent: true);
        var text = MessageText.Trim(MessageText.Plain(message.TextBody ?? message.Subject), 320);

        using var req = cfg.Provider == "Twilio" ? TwilioRequest(cfg, secret, numbers[0], text) : WebhookRequest(cfg, secret, numbers[0], text, message);
        if (cfg.Provider == "Twilio" && string.IsNullOrEmpty(secret)) return new SendResult(false, "No auth token is stored for this SMS channel.", Permanent: true);
        try
        {
            using var res = await _http.CreateClient("dba-notify").SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode)
            {
                string? id = null;
                try { var root = JsonDocument.Parse(body).RootElement; id = root.TryGetProperty("sid", out var s) ? s.GetString() : root.TryGetProperty("id", out var i) ? i.GetString() : null; } catch (JsonException) { }
                return new SendResult(true, null, id);
            }
            return new SendResult(false, $"The SMS provider refused the message ({(int)res.StatusCode}): " + HttpResults.ErrorText(body, res.ReasonPhrase ?? "error", secret), null, HttpResults.IsPermanent(res.StatusCode));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return new SendResult(false, "The SMS provider could not be reached: " + EmailNotificationProvider.Scrub(ex.Message, secret)); }
    }

    private static HttpRequestMessage TwilioRequest(SmsChannelConfig cfg, string? secret, string to, string text)
    {
        var form = new List<KeyValuePair<string, string>> { new("To", to), new("Body", text) };
        if (!string.IsNullOrWhiteSpace(cfg.MessagingServiceSid)) form.Add(new("MessagingServiceSid", cfg.MessagingServiceSid)); else form.Add(new("From", cfg.From));
        var req = new HttpRequestMessage(HttpMethod.Post, $"{cfg.BaseUrl.TrimEnd('/')}/2010-04-01/Accounts/{cfg.AccountSid}/Messages.json") { Content = new FormUrlEncodedContent(form) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(cfg.AccountSid + ":" + (secret ?? ""))));
        return req;
    }

    private static HttpRequestMessage WebhookRequest(SmsChannelConfig cfg, string? secret, string to, string text, Data.DbaOutbox m)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, cfg.WebhookUrl) { Content = new StringContent(JsonSerializer.Serialize(new { to, message = text, kind = m.Kind }), Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(secret)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return req;
    }
}
