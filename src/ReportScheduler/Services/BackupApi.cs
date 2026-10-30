using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services;

/// <summary>Small JSON endpoints used by the backup and schedule pages (all require sign-in).</summary>
public static class BackupApi
{
    public static void MapBackupApi(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        // Databases that exist on the server behind a registered connection.
        api.MapGet("/backups/databases", async (int targetId, AppDbContext db, ConnectionProtector protector, CancellationToken ct) =>
        {
            var t = await db.TargetDatabases.AsNoTracking().FirstOrDefaultAsync(x => x.Id == targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Connection not found." });
            var conn = new SqlConnectionStringBuilder(protector.Unprotect(t.ConnectionStringProtected));
            var (list, warning) = await BackupEstimator.ListDatabasesAsync(conn, ct);
            return Results.Ok(new { databases = list, current = conn.InitialCatalog, warning });
        });

        // Source size + estimated duration for a database / backup type.
        api.MapGet("/backups/estimate", async (int targetId, string? database, string mode, AppDbContext db, ConnectionProtector protector, CancellationToken ct) =>
        {
            var t = await db.TargetDatabases.AsNoTracking().FirstOrDefaultAsync(x => x.Id == targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Connection not found." });
            var conn = new SqlConnectionStringBuilder(protector.Unprotect(t.ConnectionStringProtected));
            var name = string.IsNullOrWhiteSpace(database) ? conn.InitialCatalog : database.Trim();
            var size = await BackupEstimator.TryGetDatabaseSizeAsync(conn, name, ct);
            if (size is null)
                return Results.Ok(new { sizeBytes = (long?)null, sizeText = (string?)null, estimate = (string?)null,
                    note = "Couldn't read the database size, so no estimate is available. The backup will still run." });

            var history = await db.BackupRuns.AsNoTracking()
                .Where(r => r.Status == "Success" && r.DatabaseSizeBytes != null)
                .OrderByDescending(r => r.StartedUtc).Take(10)
                .Select(r => new BackupSample(r.Job!.Mode, r.DatabaseSizeBytes!.Value, r.DurationMs)).ToListAsync(ct);
            var est = BackupEstimator.Estimate(mode, size.Value, history);
            return Results.Ok(new { sizeBytes = size, sizeText = BackupJob.FormatSize(size.Value), estimate = est.Describe(),
                typicalMinutes = est.Typical.TotalMinutes, note = (string?)null });
        });

        // Live validation + next run times for a cron expression.
        api.MapGet("/schedule/preview", (string? cron, string? tz, int? count) =>
        {
            if (!CronHelper.TryValidate(cron, out var error)) return Results.Ok(new { ok = false, error, runs = Array.Empty<string>() });
            if (!TimeZoneHelper.IsValid(tz)) return Results.Ok(new { ok = false, error = "Unknown time zone.", runs = Array.Empty<string>() });
            var runs = CronHelper.NextRuns(cron!, tz!, Math.Clamp(count ?? 5, 1, 10)).Select(r => r.ToString("ddd, dd MMM yyyy HH:mm")).ToArray();
            return Results.Ok(new { ok = true, error = (string?)null, runs });
        });
    }
}
