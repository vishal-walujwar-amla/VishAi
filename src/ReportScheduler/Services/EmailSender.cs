using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using MimeKit;

namespace ReportScheduler.Services;

public sealed record EmailAttachment(string FileName, byte[] Content, string ContentType);

/// <summary>Sends report emails over SMTP (Office 365, SendGrid, Azure Communication Services, any relay).</summary>
public sealed class EmailSender
{
    private const int ConfigurationId = 1;
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    private readonly ILogger<EmailSender> _log;

    public EmailSender(AppDbContext db, ConnectionProtector protector, ILogger<EmailSender> log)
    {
        _db = db;
        _protector = protector;
        _log = log;
    }

    public async Task SendAsync(
        IReadOnlyCollection<string> to, IReadOnlyCollection<string> cc, string subject, string htmlBody,
        IEnumerable<EmailAttachment> attachments, CancellationToken ct)
    {
        if (to.Count == 0)
            throw new InvalidOperationException("No recipients configured for this report.");

        var config = await GetConfigurationAsync(ct);
        await SendMessageAsync(config, to, cc, subject, htmlBody, attachments, ct);
    }

    public async Task TestAsync(
        SmtpOptions config, string password, string recipient, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.Host) || string.IsNullOrWhiteSpace(config.FromAddress))
            throw new InvalidOperationException("SMTP host and sender address are required.");
        if (string.IsNullOrWhiteSpace(recipient))
            throw new InvalidOperationException("Enter a test recipient address.");

        var effectiveConfig = new StoredSmtpConfiguration(
            config.Provider, config.Host, config.Port, config.Security, config.Username, password,
            config.FromAddress, config.FromName);
        await SendMessageAsync(effectiveConfig, new[] { recipient }, Array.Empty<string>(),
            "VishAi Report Scheduler: test email", ReportRenderer.BuildTestHtml(), Array.Empty<EmailAttachment>(), ct);
    }

    /// <summary>Sends with explicit SMTP settings (used by DBA notification channels that carry their own server and protected secret).</summary>
    public Task SendWithSettingsAsync(string provider, string host, int port, string security, string? username, string? password, string fromAddress, string fromName,
        IReadOnlyCollection<string> to, string subject, string htmlBody, CancellationToken ct)
    {
        if (to.Count == 0) throw new InvalidOperationException("No recipients.");
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(fromAddress)) throw new InvalidOperationException("SMTP host and sender address are required.");
        return SendMessageAsync(new StoredSmtpConfiguration(provider, host, port, security, username, password, fromAddress, fromName), to, Array.Empty<string>(), subject, htmlBody, Array.Empty<EmailAttachment>(), ct);
    }

    /// <summary>Failure-alert address saved on the Configure page (null when not set).</summary>
    public async Task<string?> GetFailureNotificationEmailAsync(CancellationToken ct)
        => await _db.SmtpConfigurations.AsNoTracking()
            .Where(x => x.Id == ConfigurationId)
            .Select(x => x.FailureNotificationEmail)
            .SingleOrDefaultAsync(ct);

    private async Task<StoredSmtpConfiguration> GetConfigurationAsync(CancellationToken ct)
    {
        var row = await _db.SmtpConfigurations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == ConfigurationId, ct);
        if (row is null)
        {
            var connection = _db.Database.GetDbConnection();
            var databaseLocation = $"{connection.DataSource} / {connection.Database}";
            _log.LogError(
                "SMTP configuration is missing from scheduler database {DatabaseLocation}.",
                databaseLocation);
            throw new InvalidOperationException(
                $"SMTP is not configured in scheduler database {databaseLocation}. Open Configure and save SMTP settings. " +
                "If settings were saved successfully, ensure every app instance uses the same ConnectionStrings:SchedulerDb.");
        }

        string? password = null;
        if (!string.IsNullOrEmpty(row.PasswordProtected))
        {
            try { password = _protector.Unprotect(row.PasswordProtected); }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Could not decrypt the saved SMTP secret. Ensure all app instances share the same Data Protection key ring.", ex);
            }
        }

        return new StoredSmtpConfiguration(
            row.Provider, row.Host, row.Port, row.Security, row.Username, password, row.FromAddress, row.FromName);
    }

    private async Task SendMessageAsync(
        StoredSmtpConfiguration config, IReadOnlyCollection<string> to, IReadOnlyCollection<string> cc,
        string subject, string htmlBody, IEnumerable<EmailAttachment> attachments, CancellationToken ct)
    {
        if (config.Provider == "SendGridApi")
        {
            await SendViaSendGridApiAsync(config, to, cc, subject, htmlBody, attachments, ct);
            return;
        }

        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(config.FromName, config.FromAddress));
        foreach (var a in to) msg.To.Add(MailboxAddress.Parse(a));
        foreach (var a in cc) msg.Cc.Add(MailboxAddress.Parse(a));
        msg.Subject = subject;

        var body = new BodyBuilder { HtmlBody = htmlBody };
        foreach (var att in attachments)
            body.Attachments.Add(att.FileName, att.Content, ContentType.Parse(att.ContentType));
        msg.Body = body.ToMessageBody();

        var security = ResolveSecurity(config.Security, config.Port);
        // mail and the SMTP password must not cross the network in clear text: plain SMTP is only for a relay on this machine
        if (security == SecureSocketOptions.None && !SecureUrl.IsLoopbackHost(config.Host.Trim()))
            throw new InvalidOperationException("SMTP security 'None' is only allowed for a mail relay on this machine (localhost). Choose STARTTLS (port 587) or SSL on connect (port 465).");

        using var client = new SmtpClient { Timeout = 120_000 };
        await client.ConnectAsync(config.Host, config.Port, security, ct);
        if (!string.IsNullOrEmpty(config.Username))
            await client.AuthenticateAsync(config.Username, config.Password ?? "", ct);
        await client.SendAsync(msg, ct);
        await client.DisconnectAsync(true, ct);

        _log.LogInformation("Email '{Subject}' sent to {Count} recipient(s).", subject, to.Count + cc.Count);
    }

    /// <summary>
    /// Maps the saved mode to MailKit options, correcting the classic port/mode mismatch:
    /// 587 and 25 start in plain text and upgrade with STARTTLS (implicit TLS there fails with
    /// "Cannot determine the frame size"), while 465 is implicit TLS only.
    /// </summary>
    internal static SecureSocketOptions ResolveSecurity(string? mode, int port)
    {
        var requested = mode?.Trim().ToLowerInvariant() switch
        {
            "starttls" => SecureSocketOptions.StartTls,
            "sslonconnect" => SecureSocketOptions.SslOnConnect,
            "none" => SecureSocketOptions.None,
            _ => SecureSocketOptions.Auto
        };

        // Auto would fall back to clear text when the server offers no STARTTLS (a downgrade anyone on the path can force): TLS is required instead
        if (requested is SecureSocketOptions.Auto) requested = port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        if (port is 587 or 25 or 2525 && requested is SecureSocketOptions.SslOnConnect)
            return SecureSocketOptions.StartTls;
        if (port == 465 && requested is SecureSocketOptions.StartTls)
            return SecureSocketOptions.SslOnConnect;
        return requested;
    }

    private static readonly HttpClient SendGridHttp = new() { Timeout = TimeSpan.FromSeconds(120) };

    /// <summary>SendGrid v3 Web API (https://api.sendgrid.com/v3/mail/send), authenticated with an API key.</summary>
    private async Task SendViaSendGridApiAsync(
        StoredSmtpConfiguration config, IReadOnlyCollection<string> to, IReadOnlyCollection<string> cc,
        string subject, string htmlBody, IEnumerable<EmailAttachment> attachments, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.Password))
            throw new InvalidOperationException("SendGrid API key is not configured.");

        // SendGrid rejects the same address appearing in both To and Cc.
        var toSet = to.Select(a => MailboxAddress.Parse(a).Address).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var ccSet = cc.Select(a => MailboxAddress.Parse(a).Address)
            .Where(a => !toSet.Contains(a, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var personalization = new Dictionary<string, object> { ["to"] = toSet.Select(a => new { email = a }).ToArray() };
        if (ccSet.Count > 0) personalization["cc"] = ccSet.Select(a => new { email = a }).ToArray();

        var payload = new Dictionary<string, object>
        {
            ["personalizations"] = new[] { personalization },
            ["from"] = new { email = config.FromAddress, name = config.FromName },
            ["subject"] = subject,
            ["content"] = new[] { new { type = "text/html", value = htmlBody } }
        };
        var files = attachments.Select(a => new
        {
            content = Convert.ToBase64String(a.Content),
            type = a.ContentType,
            filename = a.FileName,
            disposition = "attachment"
        }).ToArray();
        if (files.Length > 0) payload["attachments"] = files;

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.sendgrid.com/v3/mail/send")
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.Password);

        using var resp = await SendGridHttp.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"SendGrid API returned {(int)resp.StatusCode} {resp.ReasonPhrase}: {body}");
        }

        _log.LogInformation("Email '{Subject}' sent via SendGrid API to {Count} recipient(s).", subject, toSet.Count + ccSet.Count);
    }

    private sealed record StoredSmtpConfiguration(
        string Provider, string Host, int Port, string Security, string? Username, string? Password,
        string FromAddress, string FromName);
}
