using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services;

/// <summary>The fields of a normal "connect to a database" dialog. The connection string is built from them behind the scenes.</summary>
public sealed class ConnectionForm
{
    /// <summary>Server name or address, for example <c>myserver.database.windows.net</c> or <c>PRODSQL01\INST1</c>.</summary>
    public string? Server { get; set; }
    /// <summary>Optional TCP port. Leave empty for the default (1433) or a named instance.</summary>
    public int? Port { get; set; }
    /// <summary>Sql | Windows | EntraPassword | EntraManagedIdentity | EntraDefault</summary>
    public string AuthType { get; set; } = ConnectionFormMapper.Sql;
    public string? UserName { get; set; }
    /// <summary>Blank when editing keeps the saved password.</summary>
    public string? Password { get; set; }
    public string? Database { get; set; }
    public bool Encrypt { get; set; } = true;
    public bool TrustServerCertificate { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
}

public static class ConnectionFormMapper
{
    public const string Sql = "Sql", Windows = "Windows", EntraPassword = "EntraPassword", EntraManagedIdentity = "EntraManagedIdentity", EntraDefault = "EntraDefault";

    public static readonly (string Value, string Label)[] AuthTypes =
    {
        (Sql, "SQL Server login (user name and password)"),
        (Windows, "Windows authentication (the account this app runs as)"),
        (EntraPassword, "Microsoft Entra ID (user name and password)"),
        (EntraManagedIdentity, "Microsoft Entra managed identity"),
        (EntraDefault, "Microsoft Entra default (environment / Azure CLI / Visual Studio)"),
    };

    public static bool NeedsPassword(string authType) => authType is Sql or EntraPassword;

    /// <summary>Checks the form like a dialog would. Returns field → message pairs (empty = valid).</summary>
    public static List<(string Field, string Message)> Validate(ConnectionForm f, bool hasSavedPassword)
    {
        var errors = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(f.Server)) errors.Add(("Server", "Enter the server name or address."));
        else if (f.Server.Contains(';') || f.Server.Contains('=')) errors.Add(("Server", "Enter just the server name, not a connection string."));
        if (f.Port is { } p && (p < 1 || p > 65535)) errors.Add(("Port", "The port must be between 1 and 65535."));
        if (f.Port is not null && f.Server is { } s && (s.Contains(',') || s.Contains('\\'))) errors.Add(("Port", "Leave the port empty when the server name already has a port or an instance name."));
        if (string.IsNullOrWhiteSpace(f.Database)) errors.Add(("Database", "Enter a database name (use master to connect to the server itself)."));
        if (!AuthTypes.Any(a => a.Value == f.AuthType)) errors.Add(("AuthType", "Choose how to sign in."));
        if (f.AuthType is Sql or EntraPassword && string.IsNullOrWhiteSpace(f.UserName)) errors.Add(("UserName", "Enter the user name."));
        if (NeedsPassword(f.AuthType) && string.IsNullOrEmpty(f.Password) && !hasSavedPassword) errors.Add(("Password", "Enter the password."));
        if (f.TimeoutSeconds is < 5 or > 300) errors.Add(("TimeoutSeconds", "The timeout must be between 5 and 300 seconds."));
        return errors;
    }

    /// <summary>
    /// Builds the connection string. When <paramref name="existing"/> is given it is the starting point, so settings this form does not show
    /// (MultipleActiveResultSets, ApplicationIntent ...) survive an edit, and a blank password keeps the saved one.
    /// </summary>
    public static string Build(ConnectionForm f, string? existing = null)
    {
        var b = string.IsNullOrWhiteSpace(existing) ? new SqlConnectionStringBuilder() : new SqlConnectionStringBuilder(existing);
        var savedPassword = b.Password;

        var server = f.Server!.Trim();
        if (f.Port is { } port && !server.Contains(',')) server += "," + port;
        b.DataSource = server;
        b.InitialCatalog = f.Database!.Trim();

        b.Authentication = SqlAuthenticationMethod.NotSpecified;
        b.IntegratedSecurity = false;
        b.UserID = ""; b.Password = "";
        switch (f.AuthType)
        {
            case Sql:
                b.UserID = f.UserName!.Trim();
                b.Password = string.IsNullOrEmpty(f.Password) ? savedPassword : f.Password;
                break;
            case Windows:
                b.IntegratedSecurity = true;
                break;
            case EntraPassword:
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryPassword;
                b.UserID = f.UserName!.Trim();
                b.Password = string.IsNullOrEmpty(f.Password) ? savedPassword : f.Password;
                break;
            case EntraManagedIdentity:
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity;
                if (!string.IsNullOrWhiteSpace(f.UserName)) b.UserID = f.UserName.Trim();   // optional client id of a user-assigned identity
                break;
            case EntraDefault:
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryDefault;
                break;
        }
        b.Encrypt = f.Encrypt;
        b.TrustServerCertificate = f.TrustServerCertificate;
        b.ConnectTimeout = f.TimeoutSeconds;
        return b.ConnectionString;
    }

    /// <summary>Reads a saved connection string back into form fields (the password is never returned).</summary>
    public static ConnectionForm Parse(string connectionString)
    {
        var b = new SqlConnectionStringBuilder(connectionString);
        var f = new ConnectionForm { Database = b.InitialCatalog, Encrypt = b.Encrypt, TrustServerCertificate = b.TrustServerCertificate, TimeoutSeconds = b.ConnectTimeout };

        var server = b.DataSource.Trim();
        foreach (var prefix in new[] { "tcp:", "np:", "lpc:" })
            if (server.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { server = server[prefix.Length..]; break; }
        var comma = server.LastIndexOf(',');
        if (comma > 0 && int.TryParse(server[(comma + 1)..], out var port)) { f.Port = port; server = server[..comma]; }
        f.Server = server;

        f.AuthType = b.Authentication switch
        {
            SqlAuthenticationMethod.ActiveDirectoryPassword => EntraPassword,
            SqlAuthenticationMethod.ActiveDirectoryManagedIdentity or SqlAuthenticationMethod.ActiveDirectoryMSI => EntraManagedIdentity,
            SqlAuthenticationMethod.ActiveDirectoryDefault => EntraDefault,
            _ => b.IntegratedSecurity ? Windows : Sql
        };
        f.UserName = string.IsNullOrEmpty(b.UserID) ? null : b.UserID;
        return f;
    }

    public static bool HasSavedPassword(string connectionString) => !string.IsNullOrEmpty(new SqlConnectionStringBuilder(connectionString).Password);
}
