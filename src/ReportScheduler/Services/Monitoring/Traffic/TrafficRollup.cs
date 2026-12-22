using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>
/// Hourly sums of <c>rpt.TrafficBuckets</c> in <c>rpt.TrafficHourly</c>, so the 24 h, 7 d and 30 d views read one row per client and hour
/// instead of twelve. <c>rpt.TrafficRollup</c> (one row) says which whole hours [FromUtc, ToUtc) are summed; readers take the hourly rows
/// inside that span and the 5-minute rows outside it, so a view is exact while the roll-up is still catching up.
/// The collector that holds the traffic lock keeps it current: new hours forward (the last two are summed again, for buckets saved late)
/// and the older history backwards in small steps, newest first, so the views people use first get fast first.
/// </summary>
public static class TrafficRollup
{
    /// <summary>A bucket is saved after it closes, on the next poll; an hour is summed only once this long has passed after its end.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Redo = TimeSpan.FromHours(2);
    public const int BackfillHoursPerStep = 6;

    public sealed record Span(DateTime From, DateTime To)
    {
        public bool Empty => To <= From;
    }

    public static DateTime HourOf(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Utc);

    /// <summary>Last whole hour whose buckets have all been saved.</summary>
    public static DateTime SettledUntil(DateTime nowUtc) => HourOf(nowUtc - Settle);

    /// <summary>
    /// Splits [from, ∞) into the part read from the hourly table and the parts read from the 5-minute buckets.
    /// The hourly part is only used when the steps are whole hours and the period starts on an hour (else every step would not line up).
    /// </summary>
    public static (Span? Hourly, List<Span> Raw) Plan(DateTime fromUtc, int stepMinutes, Span? covered)
    {
        var open = new Span(fromUtc, DateTime.MaxValue);
        if (covered is null || covered.Empty || stepMinutes < 60 || stepMinutes % 60 != 0 || fromUtc != HourOf(fromUtc)) return (null, new() { open });
        var hFrom = fromUtc > covered.From ? fromUtc : covered.From;
        if (hFrom >= covered.To) return (null, new() { open });
        var raw = new List<Span>();
        if (fromUtc < hFrom) raw.Add(new Span(fromUtc, hFrom));
        raw.Add(new Span(covered.To, DateTime.MaxValue));
        return (new Span(hFrom, covered.To), raw);
    }

    public static async Task<Span?> CoveredAsync(System.Data.Common.DbConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "IF OBJECT_ID('rpt.TrafficRollup') IS NOT NULL SELECT FromUtc, ToUtc FROM rpt.TrafficRollup WHERE Id = 1;";
        cmd.CommandTimeout = 15;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new Span(DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc), DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc));
    }

    private const string SumSql = """
        DELETE FROM rpt.TrafficHourly WHERE HourUtc >= @a AND HourUtc < @b;
        INSERT INTO rpt.TrafficHourly (TargetId, HourUtc, ClientAddr, HostName, ProgramName, LoginName, DatabaseName, PacketsIn, PacketsOut, BytesIn, BytesOut, CpuMs, LogicalReads, Writes, Connects, Sessions, Active)
        SELECT TargetId, DATEADD(HOUR, DATEDIFF(HOUR, '20000101', BucketUtc), '20000101'), ClientAddr, HostName, ProgramName, LoginName, DatabaseName,
               SUM(PacketsIn), SUM(PacketsOut), SUM(BytesIn), SUM(BytesOut), SUM(CpuMs), SUM(LogicalReads), SUM(Writes), SUM(CAST(Connects AS bigint)), MAX(Sessions), MAX(Active)
        FROM rpt.TrafficBuckets WHERE BucketUtc >= @a AND BucketUtc < @b
        GROUP BY TargetId, DATEADD(HOUR, DATEDIFF(HOUR, '20000101', BucketUtc), '20000101'), ClientAddr, HostName, ProgramName, LoginName, DatabaseName
        OPTION (MAXDOP 1);
        """;

    /// <summary>One step of upkeep: brings the covered span forward to the settled hour, then extends it back by a few hours if older buckets exist.</summary>
    public static async Task StepAsync(AppDbContext db, DateTime nowUtc, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) await conn.OpenAsync(ct);
        try
        {
            var covered = await CoveredAsync(conn, ct);
            var until = SettledUntil(nowUtc);
            if (covered is null)
            {
                // Start empty at the settled hour: nothing is read from the hourly table until hours are summed.
                await ExecAsync(conn, null, "IF NOT EXISTS (SELECT 1 FROM rpt.TrafficRollup WHERE Id = 1) INSERT INTO rpt.TrafficRollup (Id, FromUtc, ToUtc, UpdatedUtc) VALUES (1, @a, @a, SYSUTCDATETIME());", until, until, ct);
                covered = new Span(until, until);
            }
            if (until > covered.To)
            {
                // Forward, once per new hour: the new hours plus the last two already summed (a bucket can be saved late).
                var a = covered.To - Redo < covered.From ? covered.From : covered.To - Redo;
                await SumAsync(conn, a, until, covered.From, until, ct);
                covered = covered with { To = until };
            }
            // Backward: older history, newest first, a few hours per step.
            var oldest = await ScalarDateAsync(conn, "SELECT MIN(BucketUtc) FROM rpt.TrafficBuckets", ct);
            if (oldest is { } o && HourOf(o) < covered.From)
            {
                var a = covered.From - TimeSpan.FromHours(BackfillHoursPerStep);
                if (a < HourOf(o)) a = HourOf(o);
                await SumAsync(conn, a, covered.From, a, covered.To, ct);
            }
        }
        finally { if (opened) await conn.CloseAsync(); }
    }

    /// <summary>Drops hourly rows older than the kept history and moves the start of the covered span with them.</summary>
    public static async Task PruneAsync(AppDbContext db, DateTime cutoffUtc, CancellationToken ct)
    {
        var cut = HourOf(cutoffUtc);
        int n;
        do n = await db.Database.ExecuteSqlInterpolatedAsync($"DELETE TOP (5000) FROM rpt.TrafficHourly WHERE HourUtc < {cut}", ct);
        while (n == 5000 && !ct.IsCancellationRequested);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE rpt.TrafficRollup SET FromUtc = CASE WHEN ToUtc < {cut} THEN ToUtc ELSE {cut} END WHERE Id = 1 AND FromUtc < {cut}", ct);
    }

    private static async Task SumAsync(System.Data.Common.DbConnection conn, DateTime a, DateTime b, DateTime newFrom, DateTime newTo, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, SumSql, a, b, ct);
        await ExecAsync(conn, tx, "UPDATE rpt.TrafficRollup SET FromUtc = @a, ToUtc = @b, UpdatedUtc = SYSUTCDATETIME() WHERE Id = 1;", newFrom, newTo, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task ExecAsync(System.Data.Common.DbConnection conn, System.Data.Common.DbTransaction? tx, string sql, DateTime a, DateTime b, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        cmd.Parameters.Add(new SqlParameter("@a", System.Data.SqlDbType.DateTime2) { Value = a });
        cmd.Parameters.Add(new SqlParameter("@b", System.Data.SqlDbType.DateTime2) { Value = b });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<DateTime?> ScalarDateAsync(System.Data.Common.DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 30;
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
    }
}
