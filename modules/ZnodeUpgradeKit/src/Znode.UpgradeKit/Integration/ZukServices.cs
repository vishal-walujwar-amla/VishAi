using System.Security.Claims;
using System.Text.RegularExpressions;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using Znode.UpgradeKit.Data;

namespace Znode.UpgradeKit.Integration;

/// <summary>Small SQL helpers the modules share (ported from the VishAi console so the kit has no other dependency).</summary>
public static class ZukSql
{
    /// <summary>Header every non-GET API request must carry (a cross-site form cannot set it).</summary>
    public const string CsrfHeader = "X-ZnodeUpgrade-Request";

    public static bool IsValidDatabaseName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && !name.Any(char.IsControl);

    private static readonly Regex Token = new(@"--[^\r\n]*|/\*.*?(?:\*/|\z)|N?'(?:[^']|'')*(?:'|\z)|\[(?:[^\]]|\]\])*(?:\]|\z)|""(?:[^""]|"""")*(?:""|\z)",
        RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly string[] AlwaysBlocked = { "SHUTDOWN", "XP_CMDSHELL" };
    private static readonly Regex DropDatabase = new(@"(?<![\w@#$])DROP\s+DATABASE(?![\w$])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Comments and literals blanked out, so keywords inside them do not count.</summary>
    public static string Clean(string? sql) => Token.Replace(sql ?? "", m => m.Value[0] switch { '-' or '/' => " ", '[' or '"' => "[x]", _ => "''" });

    /// <summary>A reason when the text must never run (SHUTDOWN, xp_cmdshell, DROP DATABASE), else null.</summary>
    public static string? FindForbidden(string sql)
    {
        var cleaned = Clean(sql);
        foreach (var k in AlwaysBlocked)
            if (Regex.IsMatch(cleaned, $@"(?<![\w@#$]){Regex.Escape(k)}(?![\w$])", RegexOptions.IgnoreCase)) return $"'{k}' is never allowed from this tool.";
        return DropDatabase.IsMatch(cleaned) ? "DROP DATABASE is never allowed from this tool." : null;
    }

    /// <summary>Short, safe error text for the browser (no connection strings or passwords).</summary>
    public static string FriendlyError(Exception ex)
    {
        SqlException? sql = null;
        for (var e = ex; e is not null && sql is null; e = e.InnerException) sql = e as SqlException;
        if (sql is null) return ex.GetBaseException().Message;
        return sql.Number switch
        {
            229 or 262 or 297 or 300 or 371 or 15247 or 916 => $"Permission denied ({sql.Message.Replace("\r", " ").Replace("\n", " ")})",
            18456 => "Login failed. Check the user name and password of this connection.",
            4060 => "That database cannot be opened: it does not exist, or the login has no access to it.",
            40615 => "The server firewall blocks this app's IP address. Add it to the Azure SQL firewall.",
            -2 => "The query took too long and was stopped (timeout).",
            -1 or 2 or 53 or 258 or 10060 or 10061 or 11001 => "Could not reach the server (no answer). Check the server name and port, that the server is running, and the firewall.",
            _ => sql.Message
        };
    }
}

/// <summary>Encrypts saved connection strings and backup secrets with ASP.NET Core Data Protection.</summary>
public sealed class ConnectionProtector
{
    private readonly IDataProtector _p;
    public ConnectionProtector(IDataProtectionProvider provider) => _p = provider.CreateProtector("Znode.UpgradeKit.Secrets.v1");
    public string Protect(string plain) => _p.Protect(plain);
    public string Unprotect(string protectedText) => _p.Unprotect(protectedText);
}

/// <summary>A connection the kit can open: display name plus connection string (never sent to the browser).</summary>
public sealed record ResolvedEndpoint(string Name, SqlConnectionStringBuilder Connection)
{
    public string Server => Connection.DataSource;
    public string Database => Connection.InitialCatalog;
}

/// <summary>One instance a person may pick: a reference such as <c>c:3</c>, never the connection itself.</summary>
public sealed record ZukInstance(string Ref, string Name, string Group, string? Host);

/// <summary>
/// Where the kit's database instances come from. The default (<see cref="ZukConnectionStore"/>) keeps encrypted connections in the kit's database plus
/// the ones in configuration; a host can register its own implementation (for example the databases its tenants already have).
/// References must match <see cref="ZukConnections.IsValidRef"/> (at most 20 characters, stored with every run).
/// </summary>
public interface IZukConnectionSource
{
    Task<IReadOnlyList<ZukInstance>> ListAsync(ClaimsPrincipal user, CancellationToken ct);
    Task<ResolvedEndpoint?> ResolveAsync(string reference, CancellationToken ct);
    /// <summary>Null when scheduled script jobs may write to this instance, else the reason they may not.</summary>
    Task<string?> WriteGateAsync(string reference, CancellationToken ct);
}

public static class ZukConnections
{
    private static readonly Regex Ref = new("^[A-Za-z]{1,4}:[A-Za-z0-9_-]{1,15}$", RegexOptions.Compiled);
    public static bool IsValidRef(string? r) => r is not null && Ref.IsMatch(r);
}

/// <summary>Turns a reference plus a database name into a connection (application name and timeouts set).</summary>
public sealed class EndpointResolver
{
    private readonly IZukConnectionSource _source;
    public EndpointResolver(IZukConnectionSource source) => _source = source;

    public async Task<ResolvedEndpoint?> ResolveAsync(string? reference, string? database, CancellationToken ct)
    {
        if (!ZukConnections.IsValidRef(reference)) return null;
        var r = await _source.ResolveAsync(reference!, ct);
        if (r is null) return null;
        var b = new SqlConnectionStringBuilder(r.Connection.ConnectionString) { ApplicationName = "ZnodeUpgradeKit" };
        if (b.ConnectTimeout < 15) b.ConnectTimeout = 30;
        if (!string.IsNullOrWhiteSpace(database)) b.InitialCatalog = database.Trim();
        return new ResolvedEndpoint(r.Name, b);
    }
}

/// <summary>Default connection source: encrypted connections saved by administrators (<c>c:&lt;id&gt;</c>) and connections from configuration (<c>s:&lt;key&gt;</c>).</summary>
public sealed class ZukConnectionStore : IZukConnectionSource
{
    private readonly ZukDbContext _db; private readonly ConnectionProtector _protector; private readonly ZukOptions _o;
    public ZukConnectionStore(ZukDbContext db, ConnectionProtector protector, IOptions<ZukOptions> o) { _db = db; _protector = protector; _o = o.Value; }

    public async Task<IReadOnlyList<ZukInstance>> ListAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var list = new List<ZukInstance>();
        foreach (var c in _o.Connections.Where(c => IsKey(c.Key)))
            list.Add(new("s:" + c.Key, c.Name is { Length: > 0 } ? c.Name : c.Key, c.Group, HostOf(c.ConnectionString)));
        foreach (var c in await _db.ZukConnections.AsNoTracking().OrderBy(c => c.GroupName).ThenBy(c => c.Name).ToListAsync(ct))
            list.Add(new("c:" + c.Id, c.Name, c.GroupName ?? "Saved connections", c.Summary));
        return list;
    }

    public async Task<ResolvedEndpoint?> ResolveAsync(string reference, CancellationToken ct)
    {
        if (reference.StartsWith("s:"))
            return _o.Connections.FirstOrDefault(c => IsKey(c.Key) && "s:" + c.Key == reference) is { } c ? new(c.Name is { Length: > 0 } ? c.Name : c.Key, new SqlConnectionStringBuilder(c.ConnectionString)) : null;
        if (!reference.StartsWith("c:") || !int.TryParse(reference.AsSpan(2), out var id)) return null;
        var row = await _db.ZukConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null) return null;
        try { return new(row.Name, new SqlConnectionStringBuilder(_protector.Unprotect(row.Protected))); } catch { return null; }
    }

    public async Task<string?> WriteGateAsync(string reference, CancellationToken ct)
    {
        if (reference.StartsWith("s:"))
            return _o.Connections.FirstOrDefault(c => "s:" + c.Key == reference) is { } c ? (c.AllowChanges ? null : $"The connection \"{c.Name}\" does not allow changes. Set its \"Allow changes\" (AllowChanges) to true in configuration first.") : "That connection does not exist any more.";
        if (!reference.StartsWith("c:") || !int.TryParse(reference.AsSpan(2), out var id)) return "Unknown connection.";
        var row = await _db.ZukConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row is null) return "That connection does not exist any more.";
        return row.AllowChanges ? null : $"The connection \"{row.Name}\" does not allow changes. Turn on \"Allow changes\" for it on the Connections page first.";
    }

    internal static bool IsKey(string? k) => k is { Length: > 0 and <= 15 } && k.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    internal static string HostOf(string cs) { try { return new SqlConnectionStringBuilder(cs).DataSource; } catch { return ""; } }
}

/// <summary>Audit trail of the kit (uploads, runs, approvals, restores). Rows are only ever added.</summary>
public sealed class ZukAuditor
{
    private readonly ZukDbContext _db; private readonly ILogger<ZukAuditor> _log;
    public ZukAuditor(ZukDbContext db, ILogger<ZukAuditor> log) { _db = db; _log = log; }

    /// <summary>Same shape as the VishAi auditor (the second argument, a monitored server, is unused here).</summary>
    public async Task WriteAsync(string? user, object? target, string? database, string action, string? statement, bool success, int durationMs, string? detail)
    {
        var row = new ZukAudit
        {
            WhenUtc = DateTime.UtcNow, UserName = Clip(user, 256), DatabaseName = Clip(database, 128), Action = Clip(action, 60) ?? "?",
            Statement = Clip(statement, 4000), Success = success, DurationMs = durationMs, Detail = Clip(detail, 2000)
        };
        try { _db.ZukAudit.Add(row); await _db.SaveChangesAsync(); }
        catch (Exception ex) { _db.Entry(row).State = EntityState.Detached; _log.LogWarning(ex, "Could not write the audit row {Action}.", action); }
    }

    private static string? Clip(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
}

/// <summary>Progress of long jobs. The kit's pages read run state from the database, so this only logs; a host can replace it to feed its own progress UI.</summary>
public class OperationTracker
{
    private readonly ILogger<OperationTracker> _log;
    public OperationTracker(ILogger<OperationTracker> log) => _log = log;

    public virtual OpScope Begin(string id, string name, string label, string? owner, string kind = "task", long? expectedMs = null, string? link = null)
    {
        _log.LogInformation("Started {Label} ({Id}) for {Owner}.", label, id, owner);
        return new OpScope(this, id);
    }

    protected virtual void OnReport(string id, int? percent, int? step, int? total, string? message) { }
    protected virtual void OnEnd(string id, bool failed, string? error) { if (failed) _log.LogWarning("{Id} failed: {Error}", id, error); }

    public sealed class OpScope : IDisposable
    {
        private readonly OperationTracker _t; private readonly string _id; private bool _failed; private string? _error; private bool _done;
        internal OpScope(OperationTracker t, string id) { _t = t; _id = id; }
        public void Report(int? percent = null, int? step = null, int? total = null, string? message = null) => _t.OnReport(_id, percent, step, total, message);
        public void Fail(string? error) { _failed = true; _error = error; }
        public void Dispose() { if (_done) return; _done = true; _t.OnEnd(_id, _failed, _error); }
    }
}

public sealed record EmailAttachment(string FileName, byte[] Content, string ContentType);

/// <summary>Who to notify: the e-mail address of a user name. The default treats a user name that is an e-mail address as that address.</summary>
public interface IZukUserDirectory
{
    Task<string?> EmailOfAsync(string? userName, CancellationToken ct);
}

public sealed class ZukUserDirectory : IZukUserDirectory
{
    public Task<string?> EmailOfAsync(string? userName, CancellationToken ct) =>
        Task.FromResult(userName is { Length: > 3 } u && u.Contains('@') && !u.Contains(' ') ? u : null);
}

/// <summary>Sends notification e-mail through SMTP (settings <c>ZnodeUpgradeKit:Smtp</c>). Without a host it does nothing.</summary>
public interface IZukMailer
{
    Task SendAsync(IEnumerable<string> to, IEnumerable<string> cc, string subject, string html, IEnumerable<EmailAttachment> attachments, CancellationToken ct);
}

public sealed class EmailSender : IZukMailer
{
    private readonly ZukOptions _o; private readonly ILogger<EmailSender> _log;
    public EmailSender(IOptions<ZukOptions> o, ILogger<EmailSender> log) { _o = o.Value; _log = log; }

    public async Task SendAsync(IEnumerable<string> to, IEnumerable<string> cc, string subject, string html, IEnumerable<EmailAttachment> attachments, CancellationToken ct)
    {
        var s = _o.Smtp;
        var rcpt = to.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        if (string.IsNullOrWhiteSpace(s.Host) || rcpt.Count == 0) { _log.LogInformation("E-mail \"{Subject}\" not sent: SMTP is not configured or there is no recipient.", subject); return; }
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse(s.From ?? s.UserName ?? "znode-upgradekit@localhost"));
        foreach (var t in rcpt) m.To.Add(MailboxAddress.Parse(t));
        foreach (var c in cc.Where(c => !string.IsNullOrWhiteSpace(c))) m.Cc.Add(MailboxAddress.Parse(c));
        m.Subject = subject;
        var body = new BodyBuilder { HtmlBody = html };
        foreach (var a in attachments) body.Attachments.Add(a.FileName, a.Content, ContentType.Parse(a.ContentType));
        m.Body = body.ToMessageBody();
        var security = s.Security?.ToLowerInvariant() switch
        {
            "none" when IsLoopback(s.Host!) => SecureSocketOptions.None,
            "none" => throw new InvalidOperationException("SMTP without TLS is only allowed to a relay on this machine."),
            "sslonconnect" => SecureSocketOptions.SslOnConnect,
            "starttls" => SecureSocketOptions.StartTls,
            _ => s.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls
        };
        using var client = new SmtpClient();
        await client.ConnectAsync(s.Host, s.Port, security, ct);
        if (!string.IsNullOrEmpty(s.UserName)) await client.AuthenticateAsync(s.UserName, s.Password ?? "", ct);
        await client.SendAsync(m, ct);
        await client.DisconnectAsync(true, ct);
    }

    private static bool IsLoopback(string host) => host is "localhost" or "127.0.0.1" or "::1";
}
