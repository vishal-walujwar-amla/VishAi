using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Toolkit;

namespace ReportScheduler.Services.Migration;

/// <summary>The fields of a connection typed into the form. Turned into a connection string by <see cref="Build"/>, which rejects anything that could add other connection settings.</summary>
public sealed class ConnectionSpec
{
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Database { get; set; }
    /// <summary>sql, windows, entra-password, entra-default, entra-msi</summary>
    public string Auth { get; set; } = "sql";
    public string? User { get; set; }
    public string? Password { get; set; }
    public bool Encrypt { get; set; } = true;
    public bool TrustServerCertificate { get; set; }
    public string? Note { get; set; }

    private static readonly Regex HostRule = new(@"^[A-Za-z0-9][A-Za-z0-9._\-\\]{0,200}$", RegexOptions.Compiled);
    private static readonly Regex NameRule = new(@"^[^;=\x00-\x1f]{1,128}$", RegexOptions.Compiled);

    public (SqlConnectionStringBuilder? Builder, string? Error) Build(bool needPassword)
    {
        var host = (Host ?? "").Trim();
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        if (!HostRule.IsMatch(host)) return (null, "Enter the server name (for example myserver.database.windows.net or SQL01\\INSTANCE). Letters, digits, dot, dash and backslash only.");
        if (Port is < 1 or > 65535) return (null, "The port must be between 1 and 65535.");
        var db = (Database ?? "").Trim();
        if (db.Length > 0 && !NameRule.IsMatch(db)) return (null, "The database name contains characters that are not allowed.");
        if (!Encrypt && !ConnectionProtector.IsLocalDataSource(host))
            return (null, "Encryption is required for a server on the network: turn Encrypt on (and Trust server certificate if the server only has its self-signed certificate).");
        var b = new SqlConnectionStringBuilder
        {
            DataSource = (host.Contains('\\') || Port is null ? host : host) + (Port is { } p && !host.Contains('\\') ? "," + p : ""),
            ApplicationName = "VishAi Migration",
            ConnectTimeout = 30,
            Encrypt = Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = TrustServerCertificate,
            Pooling = true,
            ConnectRetryCount = 3,
            ConnectRetryInterval = 5
        };
        if (db.Length > 0) b.InitialCatalog = db;
        switch (Auth)
        {
            case "windows": b.IntegratedSecurity = true; break;
            case "sql":
            case "entra-password":
                if (string.IsNullOrWhiteSpace(User) || !NameRule.IsMatch(User.Trim())) return (null, "Enter the login name.");
                if (needPassword && string.IsNullOrEmpty(Password)) return (null, "Enter the password.");
                if (Password is not null && Password.Any(c => c < ' ')) return (null, "The password contains a control character.");
                b.UserID = User.Trim(); b.Password = Password ?? "";
                if (Auth == "entra-password") b.Authentication = SqlAuthenticationMethod.ActiveDirectoryPassword;
                break;
            case "entra-default": b.Authentication = SqlAuthenticationMethod.ActiveDirectoryDefault; break;
            case "entra-msi":
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity;
                if (!string.IsNullOrWhiteSpace(User)) { if (!NameRule.IsMatch(User.Trim())) return (null, "The managed identity client id is not valid."); b.UserID = User.Trim(); }
                break;
            default: return (null, "Choose how to sign in.");
        }
        return (b, null);
    }

    public string Summary(SqlConnectionStringBuilder b) =>
        $"{b.DataSource} / {(string.IsNullOrEmpty(b.InitialCatalog) ? "(default)" : b.InitialCatalog)} · {Auth switch { "windows" => "Windows login", "sql" => "SQL login " + b.UserID, "entra-password" => "Microsoft Entra password " + b.UserID, "entra-default" => "Microsoft Entra default", "entra-msi" => "Managed identity", _ => Auth }} · {(Encrypt ? "encrypted" : "NOT encrypted")}";
}

public sealed record ResolvedEndpoint(string Name, SqlConnectionStringBuilder Connection)
{
    public string Server => Connection.DataSource;
    public string Database => Connection.InitialCatalog;
}

/// <summary>Saved migration connections: encrypted at rest, never returned to the browser.</summary>
public sealed class MigrationConnectionStore
{
    private readonly AppDbContext _db; private readonly ConnectionProtector _protector;
    public MigrationConnectionStore(AppDbContext db, ConnectionProtector protector) { _db = db; _protector = protector; }

    public async Task<List<object>> ListAsync(CancellationToken ct) =>
        (await _db.MigrationConnections.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct)).Select(c => (object)new { id = c.Id, @ref = "c:" + c.Id, name = c.Name, summary = c.Summary, note = c.Note, createdBy = c.CreatedBy, createdUtc = c.CreatedUtc }).ToList();

    public async Task<(string? Error, int Id)> CreateAsync(string? name, ConnectionSpec spec, string? user, CancellationToken ct)
    {
        name = name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return ("Give the connection a name (100 characters at most).", 0);
        var (b, error) = spec.Build(needPassword: true); if (b is null) return (error, 0);
        if (await _db.MigrationConnections.AnyAsync(c => c.Name == name, ct)) return ("Another connection already has that name.", 0);
        var row = new MigrationConnection { Name = name, Protected = _protector.Protect(b.ConnectionString), Summary = spec.Summary(b), Note = spec.Note?.Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, 500)] : null, CreatedBy = user };
        _db.MigrationConnections.Add(row); await _db.SaveChangesAsync(ct);
        return (null, row.Id);
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken ct)
    {
        var row = await _db.MigrationConnections.FirstOrDefaultAsync(c => c.Id == id, ct); if (row is null) return false;
        _db.MigrationConnections.Remove(row); await _db.SaveChangesAsync(ct); return true;
    }

    public async Task<ResolvedEndpoint?> GetAsync(int id, CancellationToken ct)
    {
        var row = await _db.MigrationConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct); if (row is null) return null;
        try { return new ResolvedEndpoint(row.Name, new SqlConnectionStringBuilder(_protector.Unprotect(row.Protected))); } catch { return null; }
    }
}

/// <summary>Turns "m:3" (registered server), "v:7" (Server Vault) or "c:2" (saved migration connection) plus a database name into a connection.</summary>
public sealed class EndpointResolver
{
    private readonly ServerVault _vault; private readonly MonitorTargets _targets; private readonly MigrationConnectionStore _saved;
    public EndpointResolver(ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved) { _vault = vault; _targets = targets; _saved = saved; }

    public async Task<ResolvedEndpoint?> ResolveAsync(PlanEndpoint? e, CancellationToken ct) => await ResolveAsync(e?.Ref, e?.Database, ct);

    public async Task<ResolvedEndpoint?> ResolveAsync(string? reference, string? database, CancellationToken ct)
    {
        if (reference is null || reference.Length < 3 || !int.TryParse(reference.AsSpan(2), out var id)) return null;
        ResolvedEndpoint? r = null;
        if (reference.StartsWith("c:")) r = await _saved.GetAsync(id, ct);
        else if (reference.StartsWith("v:")) { var s = await _vault.GetAsync(id, ct); if (s is not null) { var t = _vault.ToTarget(s); r = new ResolvedEndpoint(t.Name, t.Connection); } }
        else if (reference.StartsWith("m:")) { var t = await _targets.GetAsync(id, ct); if (t is not null) r = new ResolvedEndpoint(t.Name, t.Connection); }
        if (r is null) return null;
        var b = new SqlConnectionStringBuilder(r.Connection.ConnectionString) { ApplicationName = "VishAi Migration" };
        if (b.ConnectTimeout < 15) b.ConnectTimeout = 30;
        if (!string.IsNullOrWhiteSpace(database)) b.InitialCatalog = database.Trim();
        return new ResolvedEndpoint(r.Name, b);
    }

    public static async Task<SqlConnection> OpenAsync(ResolvedEndpoint e, CancellationToken ct, bool readOnlyIntent = false)
    {
        var b = new SqlConnectionStringBuilder(e.Connection.ConnectionString);
        if (readOnlyIntent) b.ApplicationIntent = ApplicationIntent.ReadOnly;
        var c = new SqlConnection(b.ConnectionString);
        try { await c.OpenAsync(ct); return c; } catch { await c.DisposeAsync(); throw; }
    }
}

public sealed class ConnectivityResult
{
    public bool Ok { get; set; }
    public int Ms { get; set; }
    public string? Error { get; set; }
    public List<string> Advice { get; set; } = new();
    public string? Version { get; set; }
    public string? Edition { get; set; }
    public string Platform { get; set; } = "";
    public string? ServiceObjective { get; set; }
    public bool Encrypted { get; set; }
    public string? AuthScheme { get; set; }
    public string? Login { get; set; }
    public string? Database { get; set; }
    public string? ResolvedAddress { get; set; }
    public bool PrivateAddress { get; set; }
    public bool? CanRead { get; set; }
    public bool? CanWrite { get; set; }
    public string? Collation { get; set; }
    public bool? ChangeTracking { get; set; }
    public int? CompatibilityLevel { get; set; }
}

public static class ConnectivityTester
{
    public static async Task<ConnectivityResult> TestAsync(ResolvedEndpoint e, bool destination, CancellationToken ct)
    {
        var r = new ConnectivityResult { Database = e.Database };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var host = e.Server.Split(',')[0].Split('\\')[0].Replace("tcp:", "", StringComparison.OrdinalIgnoreCase);
        try { var addrs = await Dns.GetHostAddressesAsync(host, ct); var a = addrs.FirstOrDefault(); if (a is not null) { r.ResolvedAddress = a.ToString(); r.PrivateAddress = IsPrivate(a); } }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* a name that does not resolve is reported by the connection error below */ }
        if (e.Connection.Encrypt == SqlConnectionEncryptOption.Optional && !host.EndsWith(".database.windows.net", StringComparison.OrdinalIgnoreCase)) r.Advice.Add("This connection is not forced to use TLS. Prefer Encrypt = yes, and trust the server certificate only for a server you control.");
        try
        {
            await using var c = await EndpointResolver.OpenAsync(e, ct);
            r.Ms = (int)sw.ElapsedMilliseconds;
            await using var cmd = new SqlCommand("""
                SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)), CAST(SERVERPROPERTY('Edition') AS nvarchar(100)), CAST(SERVERPROPERTY('EngineEdition') AS int),
                       (SELECT TOP 1 encrypt_option FROM sys.dm_exec_connections WHERE session_id = @@SPID), (SELECT TOP 1 auth_scheme FROM sys.dm_exec_connections WHERE session_id = @@SPID),
                       SUSER_SNAME(), CAST(DATABASEPROPERTYEX(DB_NAME(), 'ServiceObjective') AS nvarchar(100)), CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(100)),
                       ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'SELECT'), 0), ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'INSERT'), 0),
                       (SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()), CASE WHEN EXISTS (SELECT 1 FROM sys.change_tracking_databases WHERE database_id = DB_ID()) THEN 1 ELSE 0 END
                """, c) { CommandTimeout = 30 };
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (await rd.ReadAsync(ct))
            {
                r.Version = rd.GetString(0); r.Edition = rd.GetString(1); var engine = Convert.ToInt32(rd.GetValue(2));
                r.Platform = engine switch { 5 => "Azure SQL Database", 8 => "Azure SQL Managed Instance", 6 => "Azure Synapse", _ => "SQL Server" };
                r.Encrypted = !rd.IsDBNull(3) && string.Equals(Convert.ToString(rd.GetValue(3)), "TRUE", StringComparison.OrdinalIgnoreCase); r.AuthScheme = rd.IsDBNull(4) ? null : rd.GetString(4); r.Login = rd.IsDBNull(5) ? null : rd.GetString(5);
                r.ServiceObjective = rd.IsDBNull(6) ? null : rd.GetString(6); r.Collation = rd.IsDBNull(7) ? null : rd.GetString(7);
                r.CanRead = Convert.ToInt32(rd.GetValue(8)) == 1; r.CanWrite = Convert.ToInt32(rd.GetValue(9)) == 1; r.CompatibilityLevel = Convert.ToInt32(rd.GetValue(10)); r.ChangeTracking = Convert.ToInt32(rd.GetValue(11)) == 1;
            }
            r.Ok = true;
            if (!r.Encrypted) r.Advice.Add("The session is not encrypted. Azure SQL always requires TLS; for SQL Server turn Encrypt on and install a trusted certificate.");
            if (r.CanRead == false) r.Advice.Add("This login cannot read the database. Grant db_datareader (source) or db_datawriter (destination).");
            if (destination && r.CanWrite == false) r.Advice.Add("This login cannot write to the database. A destination needs db_datawriter (and ALTER on the tables when identity values are preserved).");
            if (!destination && r.CanWrite == true) r.Advice.Add("The source login can also write. A read-only login (db_datareader) is safer for the source: the tool only ever reads from it.");
            if (r.Platform == "Azure SQL Database") r.Advice.Add("Azure SQL Database: the server's firewall must allow this machine's public address, or use a private endpoint / VPN. The tool does not bypass any firewall.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            r.Ms = (int)sw.ElapsedMilliseconds; r.Ok = false; r.Error = MonitorService.FriendlyError(ex);
            r.Advice.AddRange(Advise(ex is SqlException se ? se.Number : 0, ex.Message, host));
        }
        return r;
    }

    public static bool IsPrivate(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        var b = a.GetAddressBytes();
        if (b.Length == 4) return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC;
    }

    /// <summary>Plain advice for the failures people actually hit. Pure, so every case is tested.</summary>
    public static List<string> Advise(int number, string message, string host)
    {
        var a = new List<string>(); message ??= "";
        var m = Regex.Match(message, @"Client with IP address '([0-9a-fA-F\.:]+)'");
        if (number == 40615 || m.Success) a.Add($"The Azure SQL firewall blocks this machine{(m.Success ? " (address " + m.Groups[1].Value + ")" : "")}. Ask the owner of the Azure SQL server to add that address, or connect through the approved VPN or private endpoint. Do not open the firewall to everyone.");
        if (number is 18456) a.Add("Login failed: check the user name and password, and that the login exists on this server (Azure SQL: contained database user or Microsoft Entra user).");
        if (number is 4060 or 40613) a.Add("The database is not available to this login or is still starting. Check the database name; Azure SQL serverless databases may need a minute to resume, then retry.");
        if (number is 53 or 40 or -1 or 2 || message.Contains("network-related", StringComparison.OrdinalIgnoreCase)) a.Add($"The server '{host}' was not reachable. Check the name, that the port (1433) is open on the path from this machine, DNS (private endpoints need the private DNS zone), and VPN connectivity.");
        if (message.Contains("certificate", StringComparison.OrdinalIgnoreCase) || message.Contains("SSL", StringComparison.OrdinalIgnoreCase)) a.Add("The TLS certificate was not trusted. Install the server's certificate chain on this machine, or (only for a server you control) tick 'trust the server certificate'.");
        if (message.Contains("Azure Active Directory", StringComparison.OrdinalIgnoreCase) || message.Contains("Entra", StringComparison.OrdinalIgnoreCase) || message.Contains("AADSTS", StringComparison.OrdinalIgnoreCase)) a.Add("Microsoft Entra sign-in failed. Check the tenant and that the account (or the managed identity of this host) was added as a user of the database.");
        if (number is 10928 or 10929 or 40501) a.Add("Azure SQL is throttling this database. Retry later or scale the database up for the duration of the migration.");
        return a;
    }
}
