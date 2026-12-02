using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Users;

/// <summary>
/// Invitation and password-reset links. The link carries a random 256-bit token; only its SHA-256 is stored, it works once, it expires
/// (invitation 3 days, reset 1 hour), and a new link cancels the older ones. The e-mail goes out through the SMTP settings of the Configure page.
/// </summary>
public sealed class AccountLinks
{
    public static readonly TimeSpan InviteLife = TimeSpan.FromDays(3);
    public static readonly TimeSpan ResetLife = TimeSpan.FromHours(1);

    private readonly AppDbContext _db;
    private readonly EmailSender _email;
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _config;

    public AccountLinks(AppDbContext db, EmailSender email, IMemoryCache cache, IConfiguration config) { _db = db; _email = email; _cache = cache; _config = config; }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>Makes a fresh token for the user and cancels any older unused one.</summary>
    public async Task<(string Token, DateTime Expires)> CreateAsync(AppUser user, string purpose, CancellationToken ct)
    {
        var old = await _db.AppUserTokens.Where(t => t.UserId == user.Id && t.UsedUtc == null).ToListAsync(ct);
        foreach (var o in old) o.UsedUtc = DateTime.UtcNow;
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var expires = DateTime.UtcNow + (purpose == "invite" ? InviteLife : ResetLife);
        _db.AppUserTokens.Add(new AppUserToken { UserId = user.Id, TokenHash = Hash(token), Purpose = purpose, ExpiresUtc = expires });
        await _db.SaveChangesAsync(ct);
        return (token, expires);
    }

    /// <summary>The user a still-valid token belongs to, or null. Does not use the token up.</summary>
    public async Task<(AppUser User, AppUserToken Token)?> FindAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) return null;
        var h = Hash(token);
        var t = await _db.AppUserTokens.FirstOrDefaultAsync(x => x.TokenHash == h, ct);
        if (t is null || t.UsedUtc is not null || t.ExpiresUtc < DateTime.UtcNow) return null;
        var u = await _db.AppUsers.FirstOrDefaultAsync(x => x.Id == t.UserId, ct);
        return u is null || !u.IsActive ? null : (u, t);
    }

    /// <summary>Sets the password for a valid token and uses the token up. Returns an error text or null.</summary>
    public async Task<string?> CompleteAsync(string? token, string? newPassword, CancellationToken ct)
    {
        var f = await FindAsync(token, ct);
        if (f is null) return "This link is not valid any more. Ask for a new one.";
        var (user, t) = f.Value;
        if (UserService.CheckPassword(newPassword, user.UserName) is { } bad) return bad;
        UserService.SetPassword(user, newPassword!);   // also a new security stamp: sessions opened with the old password end
        t.UsedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>
    /// The address put inside invitation / reset e-mails. App:PublicBaseUrl wins. Without it only this PC's own address (localhost) or a host listed in AllowedHosts is used:
    /// the Host header is chosen by whoever sends the request, so trusting it would let an attacker have a victim's reset link e-mailed to THEIR website. Null = not safe, do not mail.
    /// </summary>
    public string? BaseUrl(HttpRequest req)
    {
        var configured = _config["App:PublicBaseUrl"];
        // the link carries a one-time token: an http address (other than this machine) would expose it on the way, so it is never used
        if (SecureUrl.IsAllowed(configured, out var u)) return u!.GetLeftPart(UriPartial.Authority) + u.AbsolutePath.TrimEnd('/');
        var host = req.Host.Host;
        var allowed = (_config["AllowedHosts"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(h => h != "*" && !h.StartsWith("*.")).ToArray();
        if (host is "localhost" or "127.0.0.1" or "[::1]") return $"{req.Scheme}://{req.Host}";
        if (allowed.Contains(host, StringComparer.OrdinalIgnoreCase)) return $"https://{req.Host}";
        return null;
    }

    public const string NeedsPublicUrl = "The public address of this site is not configured, so a link cannot be e-mailed safely. Set App:PublicBaseUrl (for example https://vishai.yourcompany.com) in web.config / the environment.";

    /// <summary>Creates the link and e-mails it. The link is handed back so an administrator can pass it on by hand when e-mail is not set up.</summary>
    public async Task<(bool Sent, string Link, string? Error)> SendAsync(AppUser user, string purpose, string? baseUrl, string? sentBy, CancellationToken ct)
    {
        if (baseUrl is null) return (false, "", NeedsPublicUrl);
        var (token, expires) = await CreateAsync(user, purpose, ct);
        var link = $"{baseUrl}/Account/SetPassword?token={Uri.EscapeDataString(token)}";
        if (string.IsNullOrWhiteSpace(user.Email)) return (false, link, "This user has no e-mail address.");
        static string H(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        var invite = purpose == "invite";
        var life = invite ? "3 days" : "1 hour";
        var body = $"<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;max-width:560px\">" +
                   $"<h3>{(invite ? "Welcome to VishAi" : "Reset your VishAi password")}</h3>" +
                   $"<p>Hello {H(user.DisplayName)},</p>" +
                   (invite ? $"<p>{H(sentBy ?? "An administrator")} created an account for you (user name <b>{H(user.UserName)}</b>). Choose your password to start.</p>"
                           : $"<p>A password reset was requested for <b>{H(user.UserName)}</b>. If it was not you, ignore this e-mail: nothing changes.</p>") +
                   $"<p><a href=\"{H(link)}\" style=\"background:#4f46e5;color:#fff;padding:10px 18px;border-radius:6px;text-decoration:none;display:inline-block\">{(invite ? "Set my password" : "Choose a new password")}</a></p>" +
                   $"<p style=\"color:#6b7280;font-size:12px\">The link works once and expires in {life} (at {expires:yyyy-MM-dd HH:mm} UTC). If the button does not work, paste this address into your browser:<br>{H(link)}</p></div>";
        try
        {
            await _email.SendAsync(new[] { user.Email! }, Array.Empty<string>(), invite ? "Your VishAi account" : "Reset your VishAi password", body, Array.Empty<EmailAttachment>(), ct);
            return (true, link, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, link, ex.GetBaseException().Message);
        }
    }

    /// <summary>"Forgot password": looks the person up by user name or e-mail and sends a link. Silent when nobody matches, so it cannot be used to find accounts; one link per person per two minutes.</summary>
    public async Task RequestResetAsync(string? identifier, string? baseUrl, CancellationToken ct)
    {
        if (baseUrl is null) return;   // an untrusted Host header: send nothing (the page answers the same either way)
        identifier = (identifier ?? "").Trim().ToLowerInvariant();
        if (identifier.Length < 3 || identifier.Length > 200) return;
        var u = await _db.AppUsers.FirstOrDefaultAsync(x => x.IsActive && x.Email != null && (x.UserName.ToLower() == identifier || x.Email.ToLower() == identifier), ct);
        if (u is null) return;
        if (_cache.TryGetValue("va-reset-" + u.Id, out _)) return;
        _cache.Set("va-reset-" + u.Id, true, TimeSpan.FromMinutes(2));
        await SendAsync(u, "reset", baseUrl, null, ct);
    }
}
