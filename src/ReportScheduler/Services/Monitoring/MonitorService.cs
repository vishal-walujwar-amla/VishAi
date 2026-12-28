using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring;

/// <summary>A server the Monitoring module can talk to. Id 0 is the scheduler's own database (built in).</summary>
/// <param name="Zone">Network zone the server is reached through (EST / CST VPN, Azure), or null when unknown.</param>
public sealed record MonitorTarget(int Id, string Name, string Group, SqlConnectionStringBuilder Connection, bool AllowChanges, bool IsBuiltIn, string? Zone = null)
{
    public string Server => Connection.DataSource;
}

public sealed class PanelResult
{
    public string Panel { get; set; } = "";
    public string? Platform { get; set; }
    public ResultSetDto Data { get; set; } = new();
    public string? Error { get; set; }
    /// <summary>Set when the panel does not exist on this platform (shown as N/A, not as an error).</summary>
    public string? NotApplicable { get; set; }
    public long ElapsedMs { get; set; }
}

/// <summary>Finds monitoring targets (the connections table + the built-in scheduler database) and opens connections to them.</summary>
public sealed class MonitorTargets
{
    public const int SchedulerDbId = 0;
    private readonly IServiceScopeFactory _scopes;
    private readonly ConnectionProtector _protector;
    private readonly IConfiguration _config;
    private readonly MonitorOptions _opt;

    /// <summary>Network zones (VPNs): a connection to a server whose zone is down fails at once instead of timing out.</summary>
    public NetworkZones Zones { get; }

    public MonitorTargets(IServiceScopeFactory scopes, ConnectionProtector protector, IConfiguration config, IOptions<MonitorOptions> opt, NetworkZones? zones = null)
    {
        _scopes = scopes; _protector = protector; _config = config; _opt = opt.Value; Zones = zones ?? new NetworkZones(scopes);
    }

    private SqlConnectionStringBuilder Harden(string connectionString)
    {
        var b = new SqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = "VishAi Monitor",
            ConnectTimeout = Math.Max(5, Math.Min(30, new SqlConnectionStringBuilder(connectionString).ConnectTimeout))
        };
        return b;
    }

    public async Task<MonitorTarget?> GetAsync(int id, CancellationToken ct)
    {
        if (id == SchedulerDbId)
        {
            var cs = _config.GetConnectionString("SchedulerDb");
            if (string.IsNullOrWhiteSpace(cs) || !_opt.IncludeSchedulerDatabase) return null;
            return new MonitorTarget(SchedulerDbId, "VishAi scheduler database", "Internal", Harden(cs), AllowChanges: false, IsBuiltIn: true);
        }
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var t = await db.TargetDatabases.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return t is null ? null : From(t);
    }

    /// <summary>Every server shown on the Monitoring tiles: the ones switched on, plus the built-in scheduler database.</summary>
    public async Task<List<MonitorTarget>> ListMonitoredAsync(CancellationToken ct)
    {
        var list = new List<MonitorTarget>();
        var builtIn = await GetAsync(SchedulerDbId, ct);
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var registered = (await db.TargetDatabases.AsNoTracking().Where(x => x.MonitorEnabled && x.IsActive).OrderBy(x => x.Name).ToListAsync(ct)).Select(From).ToList();
        // The built-in tile stands for the application's own database. When that server is already monitored (the app database lives on a
        // server you registered), a second tile for the same server would only double every metric and alert.
        if (builtIn is not null && !registered.Any(t => string.Equals(t.Server, builtIn.Server, StringComparison.OrdinalIgnoreCase))) list.Add(builtIn);
        list.AddRange(registered);
        return list;
    }

    /// <summary>"server / database" of a stored connection string, for display only (never the credentials).</summary>
    public string Describe(int id, string protectedConnectionString)
    {
        var b = Harden(_protector.Unprotect(protectedConnectionString));
        return string.IsNullOrEmpty(b.InitialCatalog) ? b.DataSource : b.DataSource + " / " + b.InitialCatalog;
    }

    private MonitorTarget From(TargetDatabase t) =>
        new(t.Id, t.Name, string.IsNullOrWhiteSpace(t.MonitorGroup) ? "Other" : t.MonitorGroup!.Trim(),
            Harden(_protector.Unprotect(t.ConnectionStringProtected)), t.AllowChanges, false, string.IsNullOrWhiteSpace(t.NetworkZone) ? null : t.NetworkZone.Trim());

    public static bool IsValidDatabaseName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && !name.Any(char.IsControl);

    public async Task<SqlConnection> OpenAsync(MonitorTarget t, string? database, CancellationToken ct, int connectTimeout = 0)
    {
        Zones.ThrowIfDown(t);
        var b = new SqlConnectionStringBuilder(t.Connection.ConnectionString);
        if (IsValidDatabaseName(database)) b.InitialCatalog = database!.Trim();
        if (connectTimeout > 0) b.ConnectTimeout = connectTimeout;
        var conn = new SqlConnection(b.ConnectionString);
        try { await conn.OpenAsync(ct); return conn; }
        catch { await conn.DisposeAsync(); throw; }
    }
}

/// <summary>Runs the query-library panels against a target and detects the platform (SQL Server / Managed Instance / Azure SQL Database).</summary>
public sealed class MonitorService
{
    private readonly MonitorTargets _targets;
    private readonly MonitorOptions _opt;
    private readonly ConcurrentDictionary<string, SqlPlatform> _platforms = new();

    public MonitorService(MonitorTargets targets, IOptions<MonitorOptions> opt)
    {
        _targets = targets; _opt = opt.Value;
    }

    private static string PlatformKey(MonitorTarget t) => $"{t.Id}|{t.Connection.DataSource}";

    public SqlPlatform? KnownPlatform(MonitorTarget t) => _platforms.TryGetValue(PlatformKey(t), out var p) ? p : null;

    public async Task<SqlPlatform> DetectPlatformAsync(MonitorTarget t, CancellationToken ct)
    {
        if (_platforms.TryGetValue(PlatformKey(t), out var known)) return known;
        await using var conn = await _targets.OpenAsync(t, null, ct);
        var edition = Convert.ToInt32(await SqlRunner.ScalarAsync(conn, "SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)", 15, ct) ?? 3);
        var p = SqlPlatformInfo.FromEngineEdition(edition);
        _platforms[PlatformKey(t)] = p;
        return p;
    }

    public async Task<PanelResult> RunPanelAsync(MonitorTarget t, string panel, string? database, IReadOnlyDictionary<string, string?> args, CancellationToken ct)
    {
        var res = new PanelResult { Panel = panel };
        var def = MonitorQueries.Find(panel);
        if (def is null) { res.Error = $"Unknown panel '{panel}'."; return res; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var platform = await DetectPlatformAsync(t, ct);
            res.Platform = platform.Label();
            var sql = MonitorQueries.Get(def.Key, platform);
            if (sql is null) { res.NotApplicable = $"Not available on {platform.Label()}."; return res; }

            // Azure SQL Database DMVs only see their own database, so connect to the one asked for. On a server, DMVs are server-wide.
            var dbForConnection = def.MasterScoped && platform.IsPerDatabase() ? "master" : def.DatabaseScoped || platform.IsPerDatabase() ? database : null;
            await using var conn = await _targets.OpenAsync(t, dbForConnection, ct);
            var sets = await SqlRunner.RunAsync(conn, sql, MonitorQueries.BuildParameters(args), _opt.PanelTimeoutSeconds, maxRows: 1000, ct);
            res.Data = sets.FirstOrDefault() ?? new ResultSetDto();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            res.Error = FriendlyError(ex);
        }
        res.ElapsedMs = sw.ElapsedMilliseconds;
        return res;
    }

    /// <summary>True when the server answered but the login lacks a permission (the server is up, just not fully visible).</summary>
    public static bool IsPermissionError(Exception ex) =>
        FindSql(ex) is { Number: 229 or 262 or 297 or 300 or 371 or 15247 or 916 };

    /// <summary>The outermost SqlException in the chain. (The innermost one can be a bare Win32 error, e.g. "The wait operation timed out".)</summary>
    private static SqlException? FindSql(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is SqlException s) return s;
        return null;
    }

    /// <summary>Short, safe error text for the browser (no connection strings or passwords).</summary>
    public static string FriendlyError(Exception ex)
    {
        var e = ex.GetBaseException();
        if (FindSql(ex) is { } sql)
        {
            return sql.Number switch
            {
                229 or 262 or 297 or 300 or 371 or 15247 or 916 =>
                    $"Permission denied ({sql.Message.Replace("\r", " ").Replace("\n", " ")}) " +
                    "Grant the monitoring login VIEW SERVER STATE (SQL Server / Managed Instance) or VIEW DATABASE PERFORMANCE STATE (Azure SQL Database), " +
                    "plus the msdb reader roles. See sql/create-monitoring-login.sql.",
                18456 => "Login failed. Check the user name and password of this connection.",
                4060 => "That database cannot be opened: it does not exist, or the monitoring login has no access to it.",   // the server's own text would name the SQL login
                40615 => "The server firewall blocks this app's IP address. Add it to the Azure SQL firewall.",
                -2 => "The query took too long and was stopped (timeout).",
                -1 or 2 or 53 or 258 or 10060 or 10061 or 11001 =>
                    "Could not reach the server (no answer). Check the server name and port, that the server is running, and the firewall.",
                _ => sql.Message
            };
        }
        return e.Message;
    }
}
