using System.Net.Sockets;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Migration;

/// <summary>Which failures are worth retrying. Everything else is reported at once, so a real problem (a constraint, a wrong column) is never hidden behind retries.</summary>
public static class TransientErrors
{
    private static readonly HashSet<int> Numbers = new()
    {
        -2,      // timeout expired
        -1, 2, 53, 64, 233, 10053, 10054, 10060, 10061,        // network / connection
        121,     // semaphore timeout
        1205,    // deadlock victim
        1222,    // lock request timeout
        4060, 4221, 40197, 40501, 40613, 40540, 40544, 40549, 40550, 40551, 40552, 40553, 49918, 49919, 49920, 10928, 10929,   // Azure SQL: failover, throttling, resource limits
        8651, 701, 3980, 3981
    };
    private static readonly HashSet<int> Throttle = new() { 40501, 10928, 10929, 49918, 49919, 49920, 40544, 40549, 40550, 40552, 40553, -2 };

    public static bool IsTransient(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is SqlException se && (se.IsTransient || se.Errors.Cast<SqlError>().Any(x => Numbers.Contains(x.Number)) || Numbers.Contains(se.Number))) return true;
            if (e is IOException or SocketException or TimeoutException) return true;
            if (e is InvalidOperationException io && io.Message.Contains("connection", StringComparison.OrdinalIgnoreCase) && io.Message.Contains("closed", StringComparison.OrdinalIgnoreCase)) return true;
            if (e.InnerException is null) break;
        }
        return false;
    }

    /// <summary>The destination (or a pool limit) says "too much": retry smaller and slower, not just later.</summary>
    public static bool IsThrottle(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is SqlException se && (Throttle.Contains(se.Number) || se.Errors.Cast<SqlError>().Any(x => Throttle.Contains(x.Number)))) return true;
            if (e.InnerException is null) break;
        }
        return false;
    }
}

/// <summary>Retries a batch with exponential back-off and jitter. Because every batch is idempotent, a retry can never duplicate rows.</summary>
public sealed class RetryPolicy
{
    private readonly int _max; private readonly Func<TimeSpan, CancellationToken, Task> _delay; private readonly Random _rng = new();
    public TimeSpan Base { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan Cap { get; init; } = TimeSpan.FromSeconds(60);
    public RetryPolicy(int maxRetries, Func<TimeSpan, CancellationToken, Task>? delay = null) { _max = maxRetries; _delay = delay ?? ((t, ct) => Task.Delay(t, ct)); }

    public TimeSpan Backoff(int attempt, bool throttled)
    {
        var secs = Math.Min(Cap.TotalSeconds, Base.TotalSeconds * Math.Pow(2, Math.Max(0, attempt - 1)) * (throttled ? 2 : 1));
        return TimeSpan.FromSeconds(secs * (0.75 + _rng.NextDouble() * 0.5));
    }

    public async Task<T> RunAsync<T>(Func<int, Task<T>> action, Action<int, Exception, TimeSpan>? onRetry, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await action(attempt); }
            catch (Exception ex) when (ex is not OperationCanceledException && TransientErrors.IsTransient(ex) && attempt <= _max)
            {
                var wait = Backoff(attempt, TransientErrors.IsThrottle(ex));
                onRetry?.Invoke(attempt, ex, wait);
                await _delay(wait, ct);
            }
        }
    }
}

public static class AdaptiveBatch
{
    /// <summary>Grow while batches are quick and nothing is throttled, shrink when they are slow or the destination pushes back. Pure, so the behaviour is tested exactly.</summary>
    public static int Next(int current, TimeSpan elapsed, bool throttled, bool pressure, PlanOptions o)
    {
        if (!o.Adaptive) return current;
        int next;
        if (throttled || pressure) next = current / 2;
        else if (elapsed.TotalSeconds > o.TargetBatchSeconds * 1.5) next = (int)(current * 0.6);
        else if (elapsed.TotalSeconds < o.TargetBatchSeconds * 0.4) next = (int)(current * 1.5);
        else next = current;
        return Math.Clamp(next, o.MinBatchSize, o.MaxBatchSize);
    }
}

public sealed record ResourceSample(double? CpuPercent, double? DataIoPercent, double? LogWritePercent, double? MemoryPercent, double? LogUsedPercent, string Source);
public sealed record ResourceDecision(int PauseMs, bool Shrink, string? Reason);

/// <summary>Looks at how busy the destination is and says whether to slow down. Azure SQL reports CPU, data IO and log write as percentages of the service tier's limit; SQL Server reports how full the log is.</summary>
public static class ResourceGuard
{
    public static ResourceDecision Decide(ResourceSample s)
    {
        string? why = null; var pause = 0; var shrink = false;
        void Hit(double? v, double warn, double hard, string name, int warnPause, int hardPause)
        {
            if (v is null) return;
            if (v >= hard) { pause = Math.Max(pause, hardPause); shrink = true; why = $"{name} is at {v:0}% of the limit"; }
            else if (v >= warn) { pause = Math.Max(pause, warnPause); why ??= $"{name} is at {v:0}% of the limit"; }
        }
        Hit(s.LogWritePercent, 80, 92, "Transaction log write", 1000, 8000);
        Hit(s.CpuPercent, 85, 95, "CPU", 500, 5000);
        Hit(s.DataIoPercent, 85, 95, "Data IO", 500, 5000);
        Hit(s.MemoryPercent, 92, 98, "Memory", 500, 3000);
        Hit(s.LogUsedPercent, 80, 90, "The transaction log is " + (s.LogUsedPercent is { } l ? $"{l:0}% full, back it up or let it truncate; it" : "full; it"), 2000, 15000);
        return new ResourceDecision(pause, shrink, why is null ? null : why + (pause > 0 ? $"; pausing {pause / 1000.0:0.#} s" : ""));
    }

    public static async Task<ResourceSample?> SampleAsync(SqlConnection c, CancellationToken ct)
    {
        try
        {
            await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)", c) { CommandTimeout = 15 };
            var edition = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
            if (edition is 5 or 8)
            {
                await using var q = new SqlCommand("SELECT TOP 1 avg_cpu_percent, avg_data_io_percent, avg_log_write_percent, avg_memory_usage_percent FROM sys.dm_db_resource_stats ORDER BY end_time DESC", c) { CommandTimeout = 15 };
                await using var r = await q.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct)) return new ResourceSample(Convert.ToDouble(r.GetValue(0)), Convert.ToDouble(r.GetValue(1)), Convert.ToDouble(r.GetValue(2)), r.IsDBNull(3) ? null : Convert.ToDouble(r.GetValue(3)), null, "sys.dm_db_resource_stats");
                return null;
            }
            await using var l = new SqlCommand("SELECT used_log_space_in_percent FROM sys.dm_db_log_space_usage", c) { CommandTimeout = 15 };
            var used = await l.ExecuteScalarAsync(ct);
            return used is null or DBNull ? null : new ResourceSample(null, null, null, null, Convert.ToDouble(used), "sys.dm_db_log_space_usage");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SqlException) { return null; }      // a login without VIEW DATABASE STATE simply gets no resource awareness
    }
}
