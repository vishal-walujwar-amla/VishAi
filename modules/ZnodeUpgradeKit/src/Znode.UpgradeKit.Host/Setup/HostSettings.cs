using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Znode.UpgradeKit.Integration;

namespace Znode.UpgradeKit.Host.Setup;

/// <summary>
/// Settings made on the Setup and Configuration pages. Kept in <c>App_Data/zuk-settings.json</c> next to the application (never in the repository);
/// passwords inside are encrypted with Data Protection keys in <c>App_Data/keys</c> (DPAPI-protected on Windows). Configuration from
/// appsettings, user-secrets or environment variables always wins over this file.
/// </summary>
public sealed class HostSettings
{
    public DbSettings? Database { get; set; }
    public SmtpSettings Smtp { get; set; } = new();
    public string? ProductName { get; set; }
    public string? PublicBaseUrl { get; set; }
    public int? HangfireWorkers { get; set; }
    /// <summary>Scripts to load once after the next start (set by the Setup page).</summary>
    public ImportRequest? PendingImport { get; set; }
    public DateTime? ConfiguredUtc { get; set; }
    public string? ConfiguredBy { get; set; }

    public sealed class DbSettings
    {
        public string Server { get; set; } = "";
        public string Database { get; set; } = "ZnodeUpgradeKit";
        public string Auth { get; set; } = "windows";
        public string? User { get; set; }
        public string? PasswordProtected { get; set; }
        public bool Encrypt { get; set; } = true;
        public bool TrustServerCertificate { get; set; }
    }

    public sealed class SmtpSettings
    {
        public string? Host { get; set; }
        public int Port { get; set; } = 587;
        public string Security { get; set; } = "Auto";
        public string? UserName { get; set; }
        public string? PasswordProtected { get; set; }
        public string? From { get; set; }
    }

    public sealed class ImportRequest
    {
        /// <summary><c>folder</c> (a bundle folder on this machine) or <c>vishai</c> (an existing VishAi or kit database).</summary>
        public string Kind { get; set; } = "folder";
        public string? Folder { get; set; }
        public string? SourceProtected { get; set; }
        public string? SourceSchema { get; set; }
    }
}

/// <summary>Reads and writes <see cref="HostSettings"/>; encrypts and decrypts the secrets inside.</summary>
public sealed class HostSettingsStore
{
    public string Dir { get; }
    public string FilePath => Path.Combine(Dir, "zuk-settings.json");
    private readonly IDataProtector _p;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly object Gate = new();

    public HostSettingsStore(string contentRoot)
    {
        Dir = Path.Combine(contentRoot, "App_Data");
        Directory.CreateDirectory(Dir);
        var provider = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(Dir, "keys")), b =>
        {
            b.SetApplicationName("Znode.UpgradeKit.Settings");
            if (OperatingSystem.IsWindows()) b.ProtectKeysWithDpapi();
        });
        _p = provider.CreateProtector("settings.v1");
    }

    public HostSettings Load()
    {
        lock (Gate)
        {
            if (!File.Exists(FilePath)) return new HostSettings();
            try { return JsonSerializer.Deserialize<HostSettings>(File.ReadAllText(FilePath), Json) ?? new HostSettings(); }
            catch (JsonException) { return new HostSettings(); }
        }
    }

    public void Save(HostSettings s)
    {
        lock (Gate)
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
    }

    public string? Protect(string? plain) => string.IsNullOrEmpty(plain) ? null : _p.Protect(plain);
    public string? Unprotect(string? protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return null;
        try { return _p.Unprotect(protectedText); } catch { return null; }
    }

    /// <summary>The kit's connection string from the saved database settings (null when there are none).</summary>
    public string? ConnectionString(HostSettings s) => s.Database is { } d ? Build(d, Unprotect(d.PasswordProtected), d.Database).Builder?.ConnectionString : null;

    /// <summary>A connection to <paramref name="database"/> (or master) from the fields, through the same field rules as the Connections page.</summary>
    public static (SqlConnectionStringBuilder? Builder, string? Error) Build(HostSettings.DbSettings d, string? password, string? database)
    {
        var (b, err) = ZukConnectionsApi.Build(new ZukConnectionBody("kit", null, d.Server, d.Auth, d.User, password, d.Encrypt, d.TrustServerCertificate, false, null));
        if (b is null) return (null, err);
        if (!string.IsNullOrWhiteSpace(database)) b.InitialCatalog = database.Trim();
        b.ApplicationName = "ZnodeUpgradeKit";
        return (b, null);
    }

    /// <summary>Values this file adds to the configuration, only where nothing else (appsettings, secrets, environment) set them.</summary>
    public Dictionary<string, string?> ConfigurationFor(HostSettings s, IConfiguration existing)
    {
        var d = new Dictionary<string, string?>();
        void Put(string key, string? value) { if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(existing[key])) d[key] = value; }
        if (string.IsNullOrWhiteSpace(existing["ZnodeUpgradeKit:ConnectionString"])) Put("ConnectionStrings:ZnodeUpgradeKit", ConnectionString(s));
        Put("ZnodeUpgradeKit:ProductName", s.ProductName);
        Put("ZnodeUpgradeKit:PublicBaseUrl", s.PublicBaseUrl);
        if (s.HangfireWorkers is > 0) Put("ZnodeUpgradeKit:HangfireWorkers", s.HangfireWorkers.ToString());
        Put("ZnodeUpgradeKit:Smtp:Host", s.Smtp.Host);
        if (!string.IsNullOrWhiteSpace(s.Smtp.Host)) Put("ZnodeUpgradeKit:Smtp:Port", s.Smtp.Port.ToString());
        Put("ZnodeUpgradeKit:Smtp:Security", string.IsNullOrWhiteSpace(s.Smtp.Host) ? null : s.Smtp.Security);
        Put("ZnodeUpgradeKit:Smtp:UserName", s.Smtp.UserName);
        Put("ZnodeUpgradeKit:Smtp:Password", Unprotect(s.Smtp.PasswordProtected));
        Put("ZnodeUpgradeKit:Smtp:From", s.Smtp.From);
        return d;
    }

    /// <summary>A one-time token for the Setup page when it is opened from another machine (from this machine no token is needed).</summary>
    public string SetupToken()
    {
        var f = Path.Combine(Dir, "setup-token.txt");
        lock (Gate)
        {
            if (File.Exists(f)) return File.ReadAllText(f).Trim();
            var t = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));
            File.WriteAllText(f, t);
            return t;
        }
    }

    public void ClearSetupToken() { try { File.Delete(Path.Combine(Dir, "setup-token.txt")); } catch { } }
}

/// <summary>Restart of the host inside the same process (Program.cs runs the application in a loop), used after Setup and Configuration changes.</summary>
public static class HostRestart
{
    public static volatile bool Requested;

    /// <summary>Under IIS the process is stopped instead and IIS starts it again on the next request.</summary>
    public static bool UnderIis => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APP_POOL_ID"));

    public static void Request(IHostApplicationLifetime life)
    {
        Requested = !UnderIis;
        _ = Task.Run(async () => { await Task.Delay(800); life.StopApplication(); });   // let the response reach the browser first
    }
}
