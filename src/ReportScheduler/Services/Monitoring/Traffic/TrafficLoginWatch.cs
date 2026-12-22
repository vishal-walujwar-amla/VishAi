using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Audit;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>One failed sign-in as SQL Server recorded it.</summary>
public sealed record LoginFailureEvent(DateTime Utc, string ClientAddr, string Login, string Reason);

/// <summary>
/// Reads failed sign-ins of a monitored server, read-only, for the security view of Database traffic:
/// <list type="bullet">
/// <item>the error log ("Login failed for user 'x'. Reason: ... [CLIENT: a.b.c.d]"): has the login name; needs securityadmin (or sysadmin);</item>
/// <item>else the connectivity ring buffer (error 18456 with its state, and the remote address): needs only VIEW SERVER STATE, which
/// reading the connections already needs, but it does not name the login and holds only the most recent records.</item>
/// </list>
/// Azure SQL Database has neither (failed connections are in Azure SQL Auditing / the master database's event log).
/// </summary>
public static class TrafficLoginWatch
{
    /// <summary>Sign-in errors worth counting: failed, untrusted domain, disabled, locked out, password expired / must change.</summary>
    public static readonly int[] LoginErrors = { 18456, 18452, 18470, 18486, 18487, 18488 };

    public const string RingBufferSql = """
        SELECT DATEADD(SECOND, CAST((rb.[timestamp] - si.ms_ticks) / 1000 AS int), SYSUTCDATETIME()) AS at_utc,
               x.r.value('(SniConsumerError)[1]', 'int') AS error,
               x.r.value('(State)[1]', 'int') AS state,
               x.r.value('(RemoteHost)[1]', 'nvarchar(64)') AS client
        FROM sys.dm_os_ring_buffers AS rb
        CROSS JOIN sys.dm_os_sys_info AS si
        CROSS APPLY (SELECT CAST(rb.record AS xml)) AS t(doc)
        CROSS APPLY t.doc.nodes('/Record/ConnectivityTraceRecord') AS x(r)
        WHERE rb.ring_buffer_type = N'RING_BUFFER_CONNECTIVITY'
          AND rb.record LIKE N'%<SniConsumerError>18[4][5-8][0-9]</SniConsumerError>%';
        """;

    /// <summary>The server's offset from UTC in minutes (the error log is written in server local time).</summary>
    public const string OffsetSql = "SELECT DATEDIFF(MINUTE, SYSUTCDATETIME(), SYSDATETIME());";

    /// <summary>Current error log, "Login failed" lines between @start and @end (server local time), oldest first.</summary>
    public const string ErrorLogSql = "EXEC master.dbo.xp_readerrorlog 0, 1, N'Login failed', NULL, @start, @end, N'asc';";

    /// <summary>Most rows taken from one read; the next read continues from the newest one taken.</summary>
    public const int MaxRows = 5000;

    /// <summary>The reason of a failed sign-in from the 18456 state (Microsoft's documented states) or the error number.</summary>
    public static string Reason(int error, int state) => error switch
    {
        18486 => "Account locked out (too many failed attempts)",
        18470 => "Login is disabled",
        18487 => "Password expired",
        18488 => "Password must be changed",
        18452 => "Login from an untrusted domain",
        _ => state switch
        {
            2 or 5 => "Login does not exist",
            6 => "Windows login tried with SQL authentication",
            7 => "Login disabled and the password is wrong",
            8 or 9 => "Wrong password",
            10 => "Password check failed",
            11 or 12 => "Valid login without access to the server",
            13 => "SQL Server service paused",
            18 => "Password must be changed",
            38 or 40 or 46 => "Database not found or no access to it",
            58 => "SQL authentication is not allowed",
            102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 => "Microsoft Entra sign-in failed",
            _ => "Failed sign-in (state " + state.ToString(CultureInfo.InvariantCulture) + ")",
        },
    };

    /// <summary>Shortens the error log's reason ("Password did not match that for the login provided") to the same words the ring buffer gives.</summary>
    public static string NormalizeReason(string? reason)
    {
        var r = (reason ?? "").Trim().TrimEnd('.');
        if (r.Length == 0) return "Failed sign-in";
        if (Regex.IsMatch(r, @"password did not match|incorrect password", RegexOptions.IgnoreCase)) return "Wrong password";
        if (Regex.IsMatch(r, @"could not find a login|login .* does not exist", RegexOptions.IgnoreCase)) return "Login does not exist";
        if (Regex.IsMatch(r, @"locked out", RegexOptions.IgnoreCase)) return "Account locked out (too many failed attempts)";
        if (Regex.IsMatch(r, @"disabled", RegexOptions.IgnoreCase)) return "Login is disabled";
        if (Regex.IsMatch(r, @"failed to open the (explicitly specified )?database|cannot open database", RegexOptions.IgnoreCase)) return "Database not found or no access to it";
        if (Regex.IsMatch(r, @"expired", RegexOptions.IgnoreCase)) return "Password expired";
        if (Regex.IsMatch(r, @"only windows authentication|sql server authentication", RegexOptions.IgnoreCase)) return "SQL authentication is not allowed";
        return r.Length <= 200 ? r : r[..200];
    }

    /// <summary>Error-log lines to events (lines that are not a login failure are skipped). Times are converted from server local time.</summary>
    public static List<LoginFailureEvent> FromErrorLog(IEnumerable<(DateTime Local, string Text)> lines, int offsetMinutes)
    {
        var list = new List<LoginFailureEvent>();
        foreach (var (local, text) in lines)
        {
            var (user, reason, client) = SuspicionRules.ParseLoginFailure(text);
            if (user is null) continue;
            var addr = (client ?? "").Trim();
            if (addr.Equals("<local machine>", StringComparison.OrdinalIgnoreCase)) addr = "<local machine>";
            list.Add(new LoginFailureEvent(DateTime.SpecifyKind(local.AddMinutes(-offsetMinutes), DateTimeKind.Utc), addr, Clip(user, 128), NormalizeReason(reason)));
        }
        return list;
    }

    /// <summary>Ring-buffer records to events (only sign-in errors).</summary>
    public static List<LoginFailureEvent> FromRingBuffer(IEnumerable<(DateTime Utc, int Error, int State, string? Client)> records) =>
        records.Where(r => LoginErrors.Contains(r.Error))
            .Select(r => new LoginFailureEvent(DateTime.SpecifyKind(r.Utc, DateTimeKind.Utc), Clip((r.Client ?? "").Trim(), 64), "", Reason(r.Error, r.State)))
            .ToList();

    /// <summary>Events newer than the watermark, summed per bucket, address, login and reason.</summary>
    public static List<TrafficLoginFailure> Aggregate(int targetId, IEnumerable<LoginFailureEvent> events, DateTime afterUtc, TimeSpan bucket, string source)
    {
        var size = bucket < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : bucket;
        return events.Where(e => e.Utc > afterUtc)
            .GroupBy(e => (Bucket: new DateTime(e.Utc.Ticks - e.Utc.Ticks % size.Ticks, DateTimeKind.Utc), Addr: Clip(e.ClientAddr, 64), Login: Clip(e.Login, 128), e.Reason))
            .Select(g => new TrafficLoginFailure
            {
                TargetId = targetId, BucketUtc = g.Key.Bucket, ClientAddr = g.Key.Addr, LoginName = g.Key.Login, Reason = Clip(g.Key.Reason, 200), Source = source,
                Failures = g.Count(), FirstUtc = g.Min(e => e.Utc), LastUtc = g.Max(e => e.Utc),
            })
            .ToList();
    }

    /// <summary>Reads the error log from <paramref name="fromUtc"/>. Throws when the login may not read it (the caller falls back to the ring buffer).</summary>
    public static async Task<List<LoginFailureEvent>> ReadErrorLogAsync(SqlConnection conn, DateTime fromUtc, CancellationToken ct)
    {
        int offset;
        await using (var o = new SqlCommand(OffsetSql, conn) { CommandTimeout = 15 }) offset = Convert.ToInt32(await o.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        var lines = new List<(DateTime, string)>();
        await using var cmd = new SqlCommand(ErrorLogSql, conn) { CommandTimeout = 30 };
        cmd.Parameters.Add(new SqlParameter("@start", System.Data.SqlDbType.DateTime) { Value = fromUtc.AddMinutes(offset) });
        cmd.Parameters.Add(new SqlParameter("@end", System.Data.SqlDbType.DateTime) { Value = DateTime.UtcNow.AddMinutes(offset + 5) });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (lines.Count < MaxRows && await r.ReadAsync(ct))
            if (!r.IsDBNull(0) && !r.IsDBNull(2)) lines.Add((r.GetDateTime(0), r.GetString(2)));
        return FromErrorLog(lines, offset);
    }

    public static async Task<List<LoginFailureEvent>> ReadRingBufferAsync(SqlConnection conn, CancellationToken ct)
    {
        var rows = new List<(DateTime, int, int, string?)>();
        await using var cmd = new SqlCommand(RingBufferSql, conn) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (rows.Count < MaxRows && await r.ReadAsync(ct))
            rows.Add((r.GetDateTime(0), r.IsDBNull(1) ? 0 : r.GetInt32(1), r.IsDBNull(2) ? 0 : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3)));
        return FromRingBuffer(rows);
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n];
}
