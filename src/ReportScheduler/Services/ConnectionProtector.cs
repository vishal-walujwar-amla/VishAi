using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services;

/// <summary>Encrypts / decrypts target database connection strings at rest.</summary>
public sealed class ConnectionProtector
{
    private readonly IDataProtector _protector;

    public ConnectionProtector(IDataProtectionProvider provider)
        => _protector = provider.CreateProtector("ReportScheduler.TargetDatabase.ConnectionString.v1");

    public string Protect(string plain) => _protector.Protect(plain);
    public string Unprotect(string cipher) => _protector.Unprotect(cipher);

    /// <summary>Safe summary for display: server / database (auth) — never the password.</summary>
    public string Describe(string cipher)
    {
        try
        {
            var b = new SqlConnectionStringBuilder(Unprotect(cipher));
            var auth = !string.IsNullOrEmpty(b.UserID) ? b.UserID : b.IntegratedSecurity ? "Windows authentication" : b.Authentication == SqlAuthenticationMethod.NotSpecified ? "no login" : b.Authentication.ToString();
            return $"{b.DataSource} / {b.InitialCatalog} ({auth})";
        }
        catch (Exception ex)
        {
            return $"(unreadable: {ex.GetType().Name})";
        }
    }

    /// <summary>Validates the connection string syntax; throws ArgumentException if invalid.</summary>
    public static void Validate(string connectionString)
    {
        var b = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(b.DataSource)) throw new ArgumentException("Connection string has no Server / Data Source.");
        if (string.IsNullOrWhiteSpace(b.InitialCatalog)) throw new ArgumentException("Connection string has no Database / Initial Catalog.");
        if (b.Encrypt == SqlConnectionEncryptOption.Optional && !IsLocalDataSource(b.DataSource))
            throw new ArgumentException("Encryption is required for a server on the network: turn Encrypt on (tick Trust server certificate as well if the server only has its self-signed certificate).");
    }

    /// <summary>A server on this machine (LocalDB, ".", localhost, loopback): its traffic never crosses a network, so it may run unencrypted.</summary>
    public static bool IsLocalDataSource(string? dataSource)
    {
        var s = (dataSource ?? "").Trim();
        foreach (var prefix in new[] { "tcp:", "np:", "lpc:", "admin:" })
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { s = s[prefix.Length..]; break; }
        if (s.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase)) return true;
        var host = s.Split('\\', ',')[0].Trim();
        return host is "." or "(local)" || SecureUrl.IsLoopbackHost(host);
    }
}
