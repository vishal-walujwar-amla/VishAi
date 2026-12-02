using System.IO.Compression;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.Host.Users;
using Znode.UpgradeKit.Integration;

namespace Znode.UpgradeKit.Host.Setup;

/// <summary>Database work of the Setup and Configuration pages: find a SQL Server, test it, create the database, create the tables and the first administrator.</summary>
public static class SetupDb
{
    /// <summary>SQL Servers on this machine that answer with the Windows login: LocalDB, the default instance, SQL Express.</summary>
    public static readonly string[] Candidates = { @"(localdb)\MSSQLLocalDB", "localhost", @".\SQLEXPRESS" };

    public sealed record Probe(string Server, bool Ok, string? Version);

    public static async Task<List<Probe>> ProbeAsync(CancellationToken ct)
    {
        var tasks = Candidates.Select(async s =>
        {
            var b = new SqlConnectionStringBuilder { DataSource = s, IntegratedSecurity = true, TrustServerCertificate = true, Encrypt = true, ConnectTimeout = 4, InitialCatalog = "master", ApplicationName = "ZnodeUpgradeKit Setup" };
            try
            {
                await using var c = new SqlConnection(b.ConnectionString); await c.OpenAsync(ct);
                await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64))", c);
                return new Probe(s, true, (string?)await cmd.ExecuteScalarAsync(ct));
            }
            catch { return new Probe(s, false, null); }
        });
        return (await Task.WhenAll(tasks)).ToList();
    }

    public static string? CheckDatabaseName(string? n) =>
        string.IsNullOrWhiteSpace(n) || n.Trim().Length > 120 || n.Any(char.IsControl) || n.Trim().Any(ch => !(char.IsLetterOrDigit(ch) || ch is '_' or '-' or ' '))
            ? "Database name: letters, digits, '_', '-' or space (at most 120)." : null;

    public sealed record TestResult(bool Ok, string? Error, string? Version, bool AzureSqlDatabase, bool DatabaseExists, bool CanCreate, bool HasKitTables, int Admins, string? Login);

    /// <summary>Connects to master, then looks at the database (if it exists): kit tables, existing administrators.</summary>
    public static async Task<TestResult> TestAsync(HostSettings.DbSettings d, string? password, string schema, CancellationToken ct)
    {
        if (CheckDatabaseName(d.Database) is { } bad) return new(false, bad, null, false, false, false, false, 0, null);
        var (master, err) = HostSettingsStore.Build(d, password, "master");
        if (master is null) return new(false, err, null, false, false, false, false, 0, null);
        master.ConnectTimeout = 15;
        try
        {
            await using var c = new SqlConnection(master.ConnectionString); await c.OpenAsync(ct);
            await using var cmd = new SqlCommand("""
                SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)), CAST(SERVERPROPERTY('EngineEdition') AS int), SUSER_SNAME(),
                       CASE WHEN DB_ID(@n) IS NULL THEN 0 ELSE 1 END,
                       ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE'), 0) | ISNULL(IS_SRVROLEMEMBER('dbcreator'), 0) | ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0)
                """, c);
            cmd.Parameters.AddWithValue("@n", d.Database.Trim());
            await using var r = await cmd.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
            var version = r.GetString(0); var azure = r.GetInt32(1) == 5; var login = r.IsDBNull(2) ? null : r.GetString(2);
            var exists = r.GetInt32(3) == 1; var canCreate = r.GetInt32(4) == 1;
            await r.CloseAsync();
            var (tables, admins) = exists ? await KitStateAsync(d, password, schema, ct) : (false, 0);
            return new(true, null, version, azure, exists, canCreate || azure, tables, admins, login);
        }
        catch (Exception ex) { return new(false, ZukSql.FriendlyError(ex), null, false, false, false, false, 0, null); }
    }

    private static async Task<(bool Tables, int Admins)> KitStateAsync(HostSettings.DbSettings d, string? password, string schema, CancellationToken ct)
    {
        try
        {
            var (b, _) = HostSettingsStore.Build(d, password, d.Database);
            await using var c = new SqlConnection(b!.ConnectionString); await c.OpenAsync(ct);
            await using var cmd = new SqlCommand($"SELECT CASE WHEN OBJECT_ID(N'[{schema}].[ZupLibScripts]') IS NULL THEN 0 ELSE 1 END, CASE WHEN OBJECT_ID(N'[{schema}].[HostUsers]') IS NULL THEN 0 ELSE 1 END", c);
            await using var r = await cmd.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
            var tables = r.GetInt32(0) == 1; var users = r.GetInt32(1) == 1; await r.CloseAsync();
            if (!users) return (tables, 0);
            await using var a = new SqlCommand($"SELECT COUNT(*) FROM [{schema}].[HostUsers] WHERE Role = N'Admin' AND Enabled = 1", c);
            return (tables, Convert.ToInt32(await a.ExecuteScalarAsync(ct)));
        }
        catch { return (false, 0); }
    }

    /// <summary>Creates the database when it does not exist, then waits until it accepts connections (Azure SQL Database creates it asynchronously).</summary>
    public static async Task<bool> EnsureDatabaseAsync(HostSettings.DbSettings d, string? password, CancellationToken ct)
    {
        var (master, err) = HostSettingsStore.Build(d, password, "master");
        if (master is null) throw new InvalidOperationException(err);
        var created = false;
        await using (var c = new SqlConnection(master.ConnectionString))
        {
            await c.OpenAsync(ct);
            await using var cmd = new SqlCommand("IF DB_ID(@n) IS NULL BEGIN DECLARE @s nvarchar(400) = N'CREATE DATABASE ' + QUOTENAME(@n); EXEC (@s); SELECT 1; END ELSE SELECT 0;", c) { CommandTimeout = 600 };
            cmd.Parameters.AddWithValue("@n", d.Database.Trim());
            created = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }
        var (target, _) = HostSettingsStore.Build(d, password, d.Database);
        for (var i = 0; ; i++)
        {
            try { await using var t = new SqlConnection(target!.ConnectionString); await t.OpenAsync(ct); return created; }
            catch (SqlException) when (i < 60) { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
        }
    }

    /// <summary>The kit's tables, the accounts table and (when none exists) the first administrator.</summary>
    public static async Task<string?> InitializeAsync(string cs, string schema, string? adminName, string? adminPassword, string? adminEmail, ILogger log, CancellationToken ct)
    {
        await ZukMigrations.ApplyAsync(cs, schema, log, ct);
        await HostUserService.EnsureTableAsync(cs, schema, ct);
        await using var db = new HostDbContext(new DbContextOptionsBuilder<HostDbContext>().UseSqlServer(cs).Options, Options.Create(new ZukOptions { Schema = schema }));
        if (await db.Users.AnyAsync(u => u.Role == "Admin" && u.Enabled, ct)) return null;   // existing accounts are kept
        return await new HostUserService(db).CreateAsync(adminName, adminPassword, "Admin", null, adminEmail, ct);
    }

    /// <summary>Scripts runs that would be cut by a restart.</summary>
    public static async Task<int> ActiveRunsAsync(ZukDbContext db, CancellationToken ct) =>
        await db.ZupRuns.CountAsync(r => r.Status == "Running" || r.Status == "Queued", ct)
        + await db.PmRuns.CountAsync(r => r.Status == "Running" || r.Status == "Queued", ct)
        + await db.SjRuns.CountAsync(r => r.Status == "Running" || r.Status == "Queued", ct)
        + await db.ZupDbOps.CountAsync(r => r.Status == "Running" || r.Status == "Queued", ct);

    /// <summary>Setup bundles next to the application: a setup folder (<c>app\</c> beside <c>bundle\</c>), the repository's <c>setup\bundle</c>, or <c>ZnodeUpgradeKit:BundlePath</c>.</summary>
    public static List<string> FindBundles(string contentRoot, IConfiguration cfg)
    {
        var list = new List<string?> { cfg["ZnodeUpgradeKit:BundlePath"], Path.Combine(contentRoot, "bundle"), Path.Combine(contentRoot, "..", "bundle"), Path.Combine(contentRoot, "..", "..", "setup", "bundle") };
        return list.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(Path.Combine(p!, "manifest.json"))).Select(p => Path.GetFullPath(p!)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Extracts an uploaded setup zip into <paramref name="into"/> (no path may leave it, at most 1 GB unpacked) and returns the folder that holds manifest.json.</summary>
    public static string ExtractBundle(Stream zip, string into)
    {
        Directory.CreateDirectory(into);
        var root = Path.GetFullPath(into) + Path.DirectorySeparatorChar;
        long total = 0;
        using (var a = new ZipArchive(zip, ZipArchiveMode.Read))
        {
            foreach (var e in a.Entries)
            {
                if (string.IsNullOrEmpty(e.Name)) continue;
                var dest = Path.GetFullPath(Path.Combine(into, e.FullName));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The zip contains a path outside its folder.");
                if (e.FullName.Replace('\\', '/').Split('/').Any(p => p.Equals("app", StringComparison.OrdinalIgnoreCase))) continue;   // the application inside a setup zip is not needed
                total += e.Length;
                if (total > 1L << 30) throw new InvalidOperationException("The zip is larger than 1 GB unpacked.");
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                e.ExtractToFile(dest, overwrite: true);
            }
        }
        var manifest = Directory.EnumerateFiles(into, "manifest.json", SearchOption.AllDirectories).OrderBy(f => f.Length).FirstOrDefault()
            ?? throw new InvalidOperationException("The zip has no manifest.json (a setup bundle made by make-setup.ps1 or 'setup export').");
        return Path.GetDirectoryName(manifest)!;
    }
}

/// <summary>Loads scripts in the background (bundle folder, uploaded zip or another database) and keeps the result for the Configuration page.</summary>
public sealed class ImportRunner
{
    private readonly IServiceScopeFactory _scopes; private readonly ILogger<ImportRunner> _log; private readonly HostSettingsStore _store;
    private readonly object _gate = new();
    public ImportRunner(IServiceScopeFactory scopes, ILogger<ImportRunner> log, HostSettingsStore store) { _scopes = scopes; _log = log; _store = store; }

    public sealed record Status(bool Running, string? Source, DateTime? StartedUtc, DateTime? FinishedUtc, List<string> Lines, string? Error, int Problems);
    private Status _status = new(false, null, null, null, new(), null, 0);
    public Status Current { get { lock (_gate) return _status; } }

    public bool Start(string source, Func<CancellationToken, Task<string>> prepareFolder, string user)
    {
        lock (_gate)
        {
            if (_status.Running) return false;
            _status = new(true, source, DateTime.UtcNow, null, new() { "Started: " + source }, null, 0);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var folder = await prepareFolder(CancellationToken.None);
                using var scope = _scopes.CreateScope();
                var r = await ZukSetup.ImportAsync(scope.ServiceProvider, folder, user, true, true, CancellationToken.None);
                lock (_gate) _status = _status with { Running = false, FinishedUtc = DateTime.UtcNow, Lines = _status.Lines.Concat(r.Lines).ToList(), Problems = r.Errors };
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Script import from {Source} failed.", source);
                lock (_gate) _status = _status with { Running = false, FinishedUtc = DateTime.UtcNow, Error = ZukSql.FriendlyError(ex) };
            }
        });
        return true;
    }

    /// <summary>Exports from another database (VishAi: schema rpt) into a folder under App_Data, read only.</summary>
    public async Task<string> ExportFromDatabaseAsync(string sourceCs, string schema, CancellationToken ct)
    {
        var folder = Path.Combine(_store.Dir, "import", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-db");
        await using var db = new ZukDbContext(new DbContextOptionsBuilder<ZukDbContext>().UseSqlServer(sourceCs).Options, Options.Create(new ZukOptions { Schema = schema }));
        var m = await ZukSetup.ExportAsync(db, folder, "database", ct);
        lock (_gate) _status.Lines.Add($"Read {m.Library.Count} library file(s), {m.Projects.Count} project(s), {m.PostMigration.Count} menu(s) from the source database.");
        return folder;
    }
}

/// <summary>Starts the import the Setup page asked for, once, after the first normal start (when the kit's services exist).</summary>
public sealed class PendingImportStarter : IHostedService
{
    private readonly HostSettingsStore _store; private readonly ImportRunner _runner;
    public PendingImportStarter(HostSettingsStore store, ImportRunner runner) { _store = store; _runner = runner; }

    public Task StartAsync(CancellationToken ct)
    {
        var s = _store.Load();
        if (s.PendingImport is not { } p) return Task.CompletedTask;
        s.PendingImport = null; _store.Save(s);   // cleared first: a failing import is never retried in a loop
        var user = s.ConfiguredBy ?? "setup";
        if (p.Kind == "vishai" && _store.Unprotect(p.SourceProtected) is { } cs)
            _runner.Start("database " + new SqlConnectionStringBuilder(cs).InitialCatalog, ct2 => _runner.ExportFromDatabaseAsync(cs, p.SourceSchema ?? "rpt", ct2), user);
        else if (p.Folder is { } f)
            _runner.Start("bundle " + f, _ => Task.FromResult(f), user);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
