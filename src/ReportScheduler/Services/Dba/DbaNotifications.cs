using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

/// <summary>Permanent: retrying the same message cannot succeed (a bad request, an unknown recipient, a missing template), so it goes straight to the dead-letter state for a person to fix.</summary>
public sealed record SendResult(bool Success, string? Error = null, string? ProviderMessageId = null, bool Permanent = false);

public interface INotificationProvider
{
    string Kind { get; }
    Task<SendResult> SendAsync(DbaNotificationChannel channel, string? secret, DbaOutbox message, CancellationToken ct);
}

/// <summary>Non-secret email channel settings. When <see cref="UseAppSmtp"/> is true the report scheduler's saved SMTP settings are used and nothing else is needed.</summary>
public sealed class EmailChannelConfig
{
    public bool UseAppSmtp { get; set; } = true;
    public string Provider { get; set; } = "Smtp";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string Security { get; set; } = "StartTls";
    public string? Username { get; set; }
    public string FromAddress { get; set; } = "";
    public string FromName { get; set; } = "VishAI DBA";

    public static EmailChannelConfig Parse(string? json)
    {
        try { return JsonSerializer.Deserialize<EmailChannelConfig>(json ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); }
        catch (JsonException) { return new(); }
    }
}

public sealed class EmailNotificationProvider : INotificationProvider
{
    private readonly EmailSender _sender;
    public EmailNotificationProvider(EmailSender sender) => _sender = sender;
    public string Kind => "Email";

    public static string[] SplitRecipients(string recipients) =>
        recipients.Split(new[] { ',', ';', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task<SendResult> SendAsync(DbaNotificationChannel channel, string? secret, DbaOutbox message, CancellationToken ct)
    {
        var to = SplitRecipients(message.Recipients);
        if (to.Length == 0) return new SendResult(false, "No recipients.");
        var cfg = EmailChannelConfig.Parse(channel.ConfigJson);
        try
        {
            if (cfg.UseAppSmtp) await _sender.SendAsync(to, Array.Empty<string>(), message.Subject, message.Body, Array.Empty<EmailAttachment>(), ct);
            else await _sender.SendWithSettingsAsync(cfg.Provider, cfg.Host, cfg.Port, cfg.Security, cfg.Username, secret, cfg.FromAddress, cfg.FromName, to, message.Subject, message.Body, ct);
            return new SendResult(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new SendResult(false, Scrub(ex.GetBaseException().Message, secret)); }
    }

    /// <summary>Error text must never carry a secret, even if a server echoes one back.</summary>
    public static string Scrub(string text, string? secret)
    {
        if (!string.IsNullOrEmpty(secret) && secret.Length >= 3) text = text.Replace(secret, "***", StringComparison.Ordinal);
        return text.Length > 500 ? text[..500] : text;
    }
}

/// <summary>Placeholders until Phase 3: the channel kinds exist so routing can be configured, but sending says plainly that the adapter is not enabled.</summary>
public sealed class NotImplementedProvider : INotificationProvider
{
    public NotImplementedProvider(string kind) => Kind = kind;
    public string Kind { get; }
    public Task<SendResult> SendAsync(DbaNotificationChannel channel, string? secret, DbaOutbox message, CancellationToken ct) =>
        Task.FromResult(new SendResult(false, $"The {Kind} adapter is not enabled in this release."));
}

/// <summary>
/// Sends outbox messages. The outbox row is written in the same step that opens or changes an incident, so a crash cannot lose a message; here
/// a message is claimed under a lease, sent, and either marked Sent, scheduled for retry with exponential backoff, or moved to the dead-letter state.
/// A failed message stays visible with its error until it is delivered or retried by hand.
/// </summary>
public sealed class DbaOutboxDispatcher
{
    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    private readonly IEnumerable<INotificationProvider> _providers;
    private readonly DbaOptions _opt;
    private readonly DbaPolicyService _policies;
    public DbaOutboxDispatcher(AppDbContext db, ConnectionProtector protector, IEnumerable<INotificationProvider> providers, IOptions<DbaOptions> opt, DbaPolicyService policies)
    { _db = db; _protector = protector; _providers = providers; _opt = opt.Value; _policies = policies; }

    public static TimeSpan Backoff(int attempts, Random? rnd = null)
    {
        var seconds = Math.Min(3600, 30 * Math.Pow(2, Math.Max(0, attempts - 1)));
        var jitter = 1 + ((rnd ?? Random.Shared).NextDouble() - 0.5) * 0.2;   // +/- 10%
        return TimeSpan.FromSeconds(seconds * jitter);
    }

    /// <summary>Claims up to <paramref name="batch"/> due messages. Several workers can call this at once: each message goes to exactly one.</summary>
    public async Task<List<long>> ClaimAsync(string worker, DateTime now, int batch, CancellationToken ct)
    {
        var ids = new List<long>();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"WITH c AS (SELECT TOP (@n) * FROM rpt.DbaOutbox WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Status IN ('Pending','Failed','Sending') AND NextAttemptUtc <= @now AND (LeaseUntilUtc IS NULL OR LeaseUntilUtc < @now) ORDER BY NextAttemptUtc, Id)
            UPDATE c SET Status = 'Sending', LeaseOwner = @w, LeaseUntilUtc = DATEADD(second, @lease, @now) OUTPUT inserted.Id;";
        cmd.Parameters.Add(new SqlParameter("@n", batch)); cmd.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTime2) { Value = now });
        cmd.Parameters.Add(new SqlParameter("@w", worker)); cmd.Parameters.Add(new SqlParameter("@lease", Math.Max(60, _opt.LeaseSeconds)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        return ids;
    }

    public async Task<int> RunOnceAsync(string worker, CancellationToken ct, DateTime? nowOverride = null)
    {
        var now = nowOverride ?? DateTime.UtcNow;
        var ids = await ClaimAsync(worker, now, 50, ct);
        if (ids.Count == 0) return 0;
        var alerting = await _policies.EffectiveAsync<AlertingPolicy>(PolicyKeys.Alerting, null, null, null, ct);
        var rows = await _db.DbaOutbox.Where(o => ids.Contains(o.Id)).OrderBy(o => o.Id).ToListAsync(ct);
        var channels = await _db.DbaNotificationChannels.ToDictionaryAsync(c => c.Id, ct);
        var sent = 0;

        foreach (var perChannel in rows.GroupBy(r => r.ChannelId))
        {
            channels.TryGetValue(perChannel.Key, out var channel);
            var provider = channel is null ? null : _providers.FirstOrDefault(p => p.Kind == channel.Kind);
            var budget = alerting.MaxMessagesPerChannelPerMinute - await _db.DbaOutbox.CountAsync(o => o.ChannelId == perChannel.Key && o.Status == "Sent" && o.SentUtc >= now.AddMinutes(-1), ct);
            var queue = perChannel.OrderBy(r => r.Id).ToList();

            // Storm protection: beyond the per-minute budget, three or more messages for the same recipients are folded into one digest; one or two just wait a minute.
            var overflow = budget >= queue.Count ? new List<DbaOutbox>() : queue.Skip(Math.Max(0, budget)).ToList();
            queue = queue.Take(Math.Max(0, budget)).ToList();
            foreach (var grp in overflow.Where(o => o.Kind != "Digest").GroupBy(o => o.Recipients))
            {
                var list = grp.ToList();
                if (list.Count >= 3)
                {
                    var body = "<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px\"><p><b>" + list.Count + " alerts were grouped to avoid a message storm.</b></p><ul>" +
                        string.Join("", list.Take(40).Select(o => "<li>" + System.Net.WebUtility.HtmlEncode(o.Subject) + "</li>")) + (list.Count > 40 ? $"<li>... and {list.Count - 40} more</li>" : "") + "</ul><p>Open the incidents page for details.</p></div>";
                    _db.DbaOutbox.Add(new DbaOutbox { ChannelId = perChannel.Key, Kind = "Digest", Subject = $"[DIGEST] {list.Count} DBA alerts", Body = body, Recipients = grp.Key, Status = "Pending", NextAttemptUtc = now.AddMinutes(1), CreatedUtc = now, DedupeKey = $"digest|{perChannel.Key}|{list.Min(o => o.Id)}|{list.Max(o => o.Id)}" });
                    foreach (var o in list) { o.Status = "Digested"; o.LeaseOwner = null; o.LeaseUntilUtc = null; o.LastError = "Grouped into a digest message (alert-storm protection)."; }
                }
                else foreach (var o in list) { o.Status = "Pending"; o.LeaseOwner = null; o.LeaseUntilUtc = null; o.NextAttemptUtc = now.AddMinutes(1); }
            }
            foreach (var o in overflow.Where(o => o.Kind == "Digest")) { o.Status = "Pending"; o.LeaseOwner = null; o.LeaseUntilUtc = null; o.NextAttemptUtc = now.AddMinutes(1); }

            foreach (var msg in queue)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                SendResult result;
                if (channel is null) result = new SendResult(false, "The notification channel no longer exists.");
                else if (!channel.Enabled) result = new SendResult(false, "The notification channel is disabled.");
                else if (provider is null) result = new SendResult(false, $"No provider for channel kind '{channel.Kind}'.");
                else
                {
                    string? secret = null;
                    try { if (!string.IsNullOrEmpty(channel.SecretProtected)) secret = _protector.Unprotect(channel.SecretProtected); }
                    catch (Exception) { result = new SendResult(false, "The channel secret could not be decrypted (check the Data Protection key ring)."); secret = null; }
                    result = await provider.SendAsync(channel, secret, msg, ct);
                }
                msg.Attempts++; msg.LeaseOwner = null; msg.LeaseUntilUtc = null;
                _db.DbaDeliveryAttempts.Add(new DbaDeliveryAttempt { OutboxId = msg.Id, AttemptedUtc = now, Success = result.Success, DurationMs = (int)sw.ElapsedMilliseconds, Error = result.Error, ProviderMessageId = result.ProviderMessageId });
                if (result.Success) { msg.Status = "Sent"; msg.SentUtc = now; msg.LastError = null; msg.ProviderMessageId = result.ProviderMessageId; sent++; }
                else
                {
                    msg.LastError = result.Error;
                    if (result.Permanent || msg.Attempts >= alerting.MaxDeliveryAttempts) msg.Status = "DeadLetter";
                    else { msg.Status = "Failed"; msg.NextAttemptUtc = now + Backoff(msg.Attempts); }
                }
            }
        }
        await _db.SaveChangesAsync(ct);
        return sent;
    }

    /// <summary>Puts a failed or dead-lettered message back in the queue. Audited.</summary>
    public async Task<string?> RetryAsync(long id, string user, CancellationToken ct)
    {
        var m = await _db.DbaOutbox.FirstOrDefaultAsync(o => o.Id == id, ct);
        if (m is null) return "Message not found.";
        if (m.Status is not ("Failed" or "DeadLetter")) return $"Only failed or dead-lettered messages can be retried (this one is {m.Status}).";
        m.Status = "Pending"; m.NextAttemptUtc = DateTime.UtcNow; m.LeaseOwner = null; m.LeaseUntilUtc = null;
        _db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = user, Action = "NotificationRetried", Entity = "outbox", EntityId = id.ToString(CultureInfo.InvariantCulture), Detail = $"{m.Kind} to channel {m.ChannelId}" });
        await _db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>Sends a test message straight through the channel's provider and records the result on the channel (not through the incident outbox).</summary>
    public async Task<SendResult> TestAsync(int channelId, string recipient, string user, CancellationToken ct)
    {
        var channel = await _db.DbaNotificationChannels.FirstOrDefaultAsync(c => c.Id == channelId, ct);
        if (channel is null) return new SendResult(false, "Channel not found.");
        var provider = _providers.FirstOrDefault(p => p.Kind == channel.Kind);
        if (provider is null) return new SendResult(false, "No provider for this channel kind.");
        string? secret = null;
        try { if (!string.IsNullOrEmpty(channel.SecretProtected)) secret = _protector.Unprotect(channel.SecretProtected); }
        catch (Exception) { return new SendResult(false, "The channel secret could not be decrypted."); }
        var msg = new DbaOutbox { ChannelId = channelId, Kind = "Test", Subject = "[TEST] VishAI DBA notification test", Recipients = recipient, Body = "<p>This is a test message from VishAI DBA Intelligence. If you can read it, this channel works.</p>", TextBody = "[TEST] VishAI DBA Intelligence: if you can read this, the channel works." };
        var result = await provider.SendAsync(channel, secret, msg, ct);
        channel.LastTestUtc = DateTime.UtcNow; channel.LastTestResult = result.Success ? "OK" : result.Error;
        _db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = user, Action = "NotificationTested", Entity = "channel", EntityId = channelId.ToString(CultureInfo.InvariantCulture), Detail = result.Success ? "delivered" : "failed" });
        await _db.SaveChangesAsync(ct);
        return result;
    }
}
