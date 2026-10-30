using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring;

/// <summary>The outcome of one connection test.</summary>
public sealed class ConnectionResult
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public bool Ok { get; set; }
    public string? Message { get; set; }
    /// <summary>Time to open the connection, in ms.</summary>
    public long ConnectMs { get; set; }
    /// <summary>Time of the test query, in ms.</summary>
    public long QueryMs { get; set; }
    public string? Version { get; set; }
    public string? Edition { get; set; }
    public string? Platform { get; set; }
    public string? Login { get; set; }
    public int Attempts { get; set; } = 1;
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Tests every registered SQL connection (and the application's own database) at once: open, run one tiny query, report time, version and the exact reason for a failure.
/// A connection-level failure is retried once after a short pause, so a network blip is not reported as an outage.
/// </summary>
public sealed class ConnectionChecker
{
    private const int ConnectTimeoutSeconds = 10;
    private readonly MonitorTargets _targets;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ConnectionChecker> _log;

    public ConnectionChecker(MonitorTargets targets, IServiceScopeFactory scopes, ILogger<ConnectionChecker> log) { _targets = targets; _scopes = scopes; _log = log; }

    /// <summary>Errors that mean "could not get a connection" (worth one more try), as opposed to a refused login or a missing permission.</summary>
    public static bool IsTransient(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is SqlException s && s.Number is -2 or -1 or 2 or 53 or 121 or 258 or 1231 or 10053 or 10054 or 10060 or 10061 or 11001 or 40197 or 40501 or 40613) return true;
            else if (e is TimeoutException) return true;
        return false;
    }

    /// <summary>Tests one connection string. Pure with respect to the app: no database access of its own, so it can be unit-tested.</summary>
    public static async Task<ConnectionResult> TestAsync(SqlConnectionStringBuilder cs, CancellationToken ct, int retries = 1, int pauseMs = 1500)
    {
        var r = new ConnectionResult { Server = cs.DataSource, Database = cs.InitialCatalog };
        var b = new SqlConnectionStringBuilder(cs.ConnectionString) { ConnectTimeout = ConnectTimeoutSeconds, ApplicationName = "VishAi Connection check", Pooling = false };
        for (var attempt = 1; ; attempt++)
        {
            r.Attempts = attempt;
            var sw = Stopwatch.StartNew();
            try
            {
                await using var conn = new SqlConnection(b.ConnectionString);
                await conn.OpenAsync(ct);
                r.ConnectMs = sw.ElapsedMilliseconds; sw.Restart();
                await using var cmd = new SqlCommand("""
                    SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(128)), CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)), CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
                           CAST(SERVERPROPERTY('EngineEdition') AS int), DB_NAME(), SUSER_SNAME();
                    """, conn) { CommandTimeout = 15 };
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct))
                {
                    r.Version = rd.IsDBNull(1) ? null : rd.GetString(1); r.Edition = rd.IsDBNull(2) ? null : rd.GetString(2);
                    r.Platform = SqlPlatformInfo.FromEngineEdition(rd.IsDBNull(3) ? 3 : rd.GetInt32(3)).Label();
                    r.Database = rd.IsDBNull(4) ? r.Database : rd.GetString(4); r.Login = rd.IsDBNull(5) ? null : rd.GetString(5);
                }
                r.QueryMs = sw.ElapsedMilliseconds; r.Ok = true; r.Message = "Connected";
                return r;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                r.ConnectMs = sw.ElapsedMilliseconds; r.Ok = false; r.Message = MonitorService.FriendlyError(ex);
                if (ex.GetBaseException() is SqlException { Number: > 0 } s) r.Message += $" [SQL error {s.Number}]";
                if (attempt > retries || !IsTransient(ex)) return r;
                try { await Task.Delay(pauseMs, ct); } catch (OperationCanceledException) { throw; }
            }
        }
    }

    /// <summary>Tests the given registered connections (all of them when <paramref name="ids"/> is null), up to six at a time, and remembers the result on each.</summary>
    public async Task<List<ConnectionResult>> CheckAsync(IReadOnlyCollection<int>? ids, CancellationToken ct)
    {
        List<TargetDatabase> rows;
        using (var scope = _scopes.CreateScope())
            rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().TargetDatabases.AsNoTracking().OrderBy(d => d.Name).ToListAsync(ct);
        var wanted = rows.Where(d => ids is null || ids.Contains(d.Id)).ToList();

        var list = new List<(int Id, string Name, SqlConnectionStringBuilder? Cs, string? Error)>();
        foreach (var d in wanted)
        {
            try { var t = await _targets.GetAsync(d.Id, ct); list.Add((d.Id, d.Name, t?.Connection, t is null ? "Connection is not available." : null)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { list.Add((d.Id, d.Name, null, "The saved connection string cannot be read (" + ex.GetType().Name + "). Edit the connection and save it again.")); }
        }
        if (ids is null || ids.Contains(MonitorTargets.SchedulerDbId))
        {
            var app = await _targets.GetAsync(MonitorTargets.SchedulerDbId, ct);
            if (app is not null) list.Insert(0, (MonitorTargets.SchedulerDbId, "VishAi application database", app.Connection, null));
        }

        using var gate = new SemaphoreSlim(6);
        var results = await Task.WhenAll(list.Select(async x =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var r = x.Cs is null ? new ConnectionResult { Ok = false, Message = x.Error } : await TestAsync(x.Cs, ct);
                r.Id = x.Id; r.Name = x.Name; r.CheckedUtc = DateTime.UtcNow;
                return r;
            }
            finally { gate.Release(); }
        }));

        // Remember the last answer on each connection, so the Databases list can show a real status.
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.TargetDatabases.Where(d => wanted.Select(w => w.Id).Contains(d.Id)).ToListAsync(ct);
            foreach (var r in results)
                if (saved.FirstOrDefault(d => d.Id == r.Id) is { } d)
                { d.LastCheckUtc = r.CheckedUtc; d.LastCheckOk = r.Ok; d.LastCheckMs = (int)Math.Min(int.MaxValue, r.ConnectMs + r.QueryMs); d.LastCheckMessage = (r.Message ?? "").Length > 500 ? r.Message![..500] : r.Message; }
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Could not store the connection check results."); }
        return results.OrderBy(r => r.Ok).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
