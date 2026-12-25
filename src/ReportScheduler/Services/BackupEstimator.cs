using Microsoft.Data.SqlClient;
using ReportScheduler.Data;

namespace ReportScheduler.Services;

/// <summary>One finished run used to learn this environment's real speed.</summary>
public sealed record BackupSample(string Mode, long DatabaseSizeBytes, long DurationMs);

public sealed record BackupEstimate(TimeSpan Typical, TimeSpan Low, TimeSpan High, bool FromHistory, int SamplesUsed)
{
    public string Describe() =>
        $"about {BackupEstimator.Humanize(Typical)} (range {BackupEstimator.Humanize(Low)} – {BackupEstimator.Humanize(High)})" +
        (FromHistory ? $", based on {SamplesUsed} earlier run{(SamplesUsed == 1 ? "" : "s")}" : ", rough estimate until a backup has completed");
}

/// <summary>
/// Predicts how long a backup will take from the source database size. Before any history exists it uses conservative
/// built-in rates; once earlier runs of the same type have finished it uses their measured speed instead.
/// </summary>
public static class BackupEstimator
{
    private const double GB = 1024.0 * 1024 * 1024;

    // BACPAC export runs on shared Azure infrastructure and has a fixed start-up cost, so it is the slower, less predictable path.
    private static readonly TimeSpan BacpacFixed = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan BacpacPerGb = TimeSpan.FromMinutes(10);
    // Direct export streams over the network through this app, then uploads the file: bounded by bandwidth.
    private static readonly TimeSpan DirectFixed = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DirectPerGb = TimeSpan.FromMinutes(12);
    // Staging = BACPAC export + download + import + native backup: the slowest path.
    private static readonly TimeSpan StagingFixed = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan StagingPerGb = TimeSpan.FromMinutes(17);
    // Native BACKUP ... TO URL streams (compressed) straight to Blob Storage.
    private static readonly TimeSpan BakFixed = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BakPerGb = TimeSpan.FromMinutes(1.5);

    public static BackupEstimate Estimate(string mode, long databaseSizeBytes, IReadOnlyCollection<BackupSample>? history = null)
    {
        var gb = Math.Max(0, databaseSizeBytes) / GB;
        var (fixedCost, perGb) = mode switch
        {
            BackupModes.CopyOnlyBak => (BakFixed, BakPerGb),
            BackupModes.BakViaStaging => (StagingFixed, StagingPerGb),
            BackupModes.BacpacDirect => (DirectFixed, DirectPerGb),
            _ => (BacpacFixed, BacpacPerGb)
        };

        var usable = (history ?? Array.Empty<BackupSample>())
            .Where(h => h.Mode == mode && h.DatabaseSizeBytes > 0 && h.DurationMs > 0).ToList();

        TimeSpan typical;
        var fromHistory = false;
        if (usable.Count > 0)
        {
            // Measured speed: total time per byte over the recent runs, plus nothing extra (fixed cost is already inside the samples).
            var msPerByte = usable.Sum(h => (double)h.DurationMs) / usable.Sum(h => (double)h.DatabaseSizeBytes);
            var ms = Math.Max(msPerByte * databaseSizeBytes, fixedCost.TotalMilliseconds * 0.5);
            typical = TimeSpan.FromMilliseconds(ms);
            fromHistory = true;
        }
        else
        {
            typical = fixedCost + TimeSpan.FromMinutes(perGb.TotalMinutes * gb);
        }

        var spread = fromHistory ? 0.3 : 0.6;   // history is more trustworthy than the built-in guess
        return new BackupEstimate(typical, TimeSpan.FromMilliseconds(typical.TotalMilliseconds * (1 - spread)),
            TimeSpan.FromMilliseconds(typical.TotalMilliseconds * (1 + spread)), fromHistory, fromHistory ? usable.Count : 0);
    }

    public static string Humanize(TimeSpan t)
    {
        if (t.TotalSeconds < 45) return "under a minute";
        if (t.TotalMinutes < 90) return $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))} min";
        var h = (int)t.TotalHours; var m = (int)Math.Round(t.TotalMinutes - h * 60);
        if (m == 60) { h++; m = 0; }
        return m == 0 ? $"{h} h" : $"{h} h {m} min";
    }

    /// <summary>Source database size in bytes (data files only). Returns null when it cannot be read.</summary>
    public static async Task<long?> TryGetDatabaseSizeAsync(SqlConnectionStringBuilder target, string database, CancellationToken ct)
    {
        try
        {
            var b = new SqlConnectionStringBuilder(target.ConnectionString) { ApplicationName = "VishAi Backup", InitialCatalog = database, ConnectTimeout = 10 };
            await using var conn = new SqlConnection(b.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT SUM(CAST(size AS BIGINT)) * 8192 FROM sys.database_files WHERE type = 0", conn) { CommandTimeout = 15 };
            var v = await cmd.ExecuteScalarAsync(ct);
            return v is null or DBNull ? null : Convert.ToInt64(v);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>User databases on the server (needs rights on master; falls back to just the connection's database).</summary>
    public static async Task<(List<string> Databases, string? Warning)> ListDatabasesAsync(SqlConnectionStringBuilder target, CancellationToken ct)
    {
        var current = target.InitialCatalog;
        try
        {
            var b = new SqlConnectionStringBuilder(target.ConnectionString) { ApplicationName = "VishAi Backup", InitialCatalog = "master", ConnectTimeout = 10 };
            await using var conn = new SqlConnection(b.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(
                "SELECT name FROM sys.databases WHERE name NOT IN ('master','tempdb','model','msdb') AND state = 0 ORDER BY name", conn) { CommandTimeout = 15 };
            var list = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
            if (!list.Contains(current, StringComparer.OrdinalIgnoreCase) && !string.IsNullOrEmpty(current)) list.Insert(0, current);
            return (list, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var list = string.IsNullOrEmpty(current) ? new List<string>() : new List<string> { current };
            return (list, "Could not list the other databases on this server (" + ex.GetBaseException().Message +
                          "). Showing the connection's own database; you can also type a name.");
        }
    }
}



