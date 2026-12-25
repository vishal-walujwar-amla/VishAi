using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Traffic;

/// <summary>Traffic of one client key in one time step (summed buckets).</summary>
public sealed record TrafficRow(int TargetId, DateTime T, string ClientAddr, string Host, string Program, string Login, string Database,
    long PacketsIn, long PacketsOut, long BytesIn, long BytesOut, long CpuMs, long Reads, long Writes, long Connects, int Sessions, int Active);

/// <summary>The measures every group carries, so the page can switch the metric without asking again.</summary>
public sealed class TrafficTotals
{
    /// <summary>Requests: TDS packets received from clients.</summary>
    public long Req { get; set; }
    /// <summary>Responses: TDS packets sent to clients.</summary>
    public long Resp { get; set; }
    public long BytesIn { get; set; }
    public long BytesOut { get; set; }
    public long CpuMs { get; set; }
    public long Reads { get; set; }
    public long Writes { get; set; }
    public long Connects { get; set; }
    /// <summary>Most sessions held at once (summed over the keys of the group within one step, the busiest step wins).</summary>
    public int Sessions { get; set; }

    public void Add(TrafficRow r)
    {
        Req += r.PacketsIn; Resp += r.PacketsOut; BytesIn += r.BytesIn; BytesOut += r.BytesOut;
        CpuMs += r.CpuMs; Reads += r.Reads; Writes += r.Writes; Connects += r.Connects;
    }
}

public sealed record TrafficRange(string Key, TimeSpan Span, int StepMinutes)
{
    public static readonly TrafficRange[] All =
    {
        new("1h", TimeSpan.FromHours(1), 5), new("6h", TimeSpan.FromHours(6), 15), new("24h", TimeSpan.FromHours(24), 60),
        new("7d", TimeSpan.FromDays(7), 360), new("30d", TimeSpan.FromDays(30), 1440),
    };
    public static TrafficRange Of(string? key) => All.FirstOrDefault(r => r.Key.Equals(key ?? "", StringComparison.OrdinalIgnoreCase)) ?? All[2];
}

public sealed record SourceDto(string Key, string Kind, string Label, string? Iso, string? City, double? Lat, double? Lon, string? NetworkKind, int Clients, TrafficTotals Totals);
public sealed record FlowDto(string Source, int TargetId, string Database, TrafficTotals Totals);
public sealed record GroupDto(string Key, TrafficTotals Totals);
public sealed record ServerDbDto(int TargetId, string Database, TrafficTotals Totals);

/// <summary>Servers and databases the person unticked: "3" leaves out server 3, "3:Sales" one database of it.</summary>
public sealed class TrafficHide
{
    public const int MaxItems = 500;
    private readonly HashSet<int> _servers = new();
    private readonly HashSet<(int, string)> _dbs = new();
    public List<string> Items { get; } = new();
    public bool IsEmpty => Items.Count == 0;

    public static TrafficHide Parse(IEnumerable<string>? items)
    {
        var h = new TrafficHide();
        foreach (var raw in (items ?? Array.Empty<string>()).Take(MaxItems))
        {
            var s = (raw ?? "").Trim(); if (s.Length == 0) continue;
            var colon = s.IndexOf(':');
            var idText = colon < 0 ? s : s[..colon];
            if (!int.TryParse(idText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id)) continue;
            if (colon < 0) { if (h._servers.Add(id)) h.Items.Add(id.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
            else
            {
                var db = s[(colon + 1)..];
                if (db.Length > 128) continue;
                if (h._dbs.Add((id, db.ToUpperInvariant()))) h.Items.Add(id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + db);
            }
        }
        h.Items.Sort(StringComparer.OrdinalIgnoreCase);
        return h;
    }

    public bool HidesServer(int targetId) => _servers.Contains(targetId);
    public bool Hides(int targetId, string? database) => _servers.Contains(targetId) || _dbs.Contains((targetId, (database ?? "").ToUpperInvariant()));
    /// <summary>Stable text for the shared-calculation key.</summary>
    public string Key => string.Join("\u001f", Items).ToUpperInvariant();
}

public sealed record TimePointDto(DateTime T, string K, long Req, long Resp, long BytesIn, long BytesOut, long CpuMs, long Reads, long Writes, long Connects);
public sealed record ClientDto(int TargetId, string Addr, string Host, string Program, string Login, string Database, string Source, string Kind, string? Iso, TrafficTotals Totals);

public sealed class TrafficReportDto
{
    public string Range { get; set; } = "";
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }
    public int StepMinutes { get; set; }
    public TrafficTotals Totals { get; set; } = new();
    public int Clients { get; set; }
    public List<SourceDto> Sources { get; set; } = new();
    /// <summary>Per country (ISO code), plus the groups "internal" (same machine, private and named networks without a country) and "unknown".</summary>
    public List<GroupDto> Countries { get; set; } = new();
    public List<FlowDto> Flows { get; set; } = new();
    public List<GroupDto> Servers { get; set; } = new();
    public List<ServerDbDto> Databases { get; set; } = new();
    /// <summary>Every database of the period with its totals, before the servers and databases the person unticked were left out (the checklist).</summary>
    public List<ServerDbDto> AllDatabases { get; set; } = new();
    /// <summary>What was left out, as sent ("3" = a whole server, "3:Sales" = one database).</summary>
    public List<string> Hidden { get; set; } = new();
    /// <summary>Set when the view starts later than asked: older days are still being added up into hourly sums after an upgrade.</summary>
    public DateTime? PartialFromUtc { get; set; }
    public List<GroupDto> Apps { get; set; } = new();
    public List<GroupDto> Logins { get; set; } = new();
    public List<TimePointDto> Timeline { get; set; } = new();
    public List<ClientDto> TopClients { get; set; } = new();
    public int ClientsTruncated { get; set; }
    /// <summary>Suspicious patterns of the period (all traffic of the chosen server/database, whatever the "external only" switch says).</summary>
    public List<ThreatDto> Threats { get; set; } = new();
    public SecuritySummaryDto Security { get; set; } = new();
}

/// <summary>Builds the dashboard data from stored traffic. <see cref="Build"/> is pure (places come in as a function), so it is unit-tested.</summary>
public static class TrafficReport
{
    public const string InternalGroup = "internal";
    public const string UnknownGroup = "unknown";
    public const int MaxClients = 500;

    /// <summary>The country group of a place: its ISO code, "internal" or "unknown".</summary>
    public static string CountryGroup(GeoPlace p) => p.Iso2 is { } cc ? cc.ToUpperInvariant() : p.Kind == PlaceKind.Unknown ? UnknownGroup : InternalGroup;

    public static TrafficReportDto Build(IReadOnlyList<TrafficRow> rows, Func<string, GeoPlace> placeOf, TrafficRange range, DateTime fromUtc, DateTime toUtc, bool externalOnly)
    {
        var dto = new TrafficReportDto { Range = range.Key, FromUtc = fromUtc, ToUtc = toUtc, StepMinutes = range.StepMinutes };
        var places = rows.Select(r => r.ClientAddr).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(a => a, placeOf, StringComparer.OrdinalIgnoreCase);
        var list = externalOnly ? rows.Where(r => places[r.ClientAddr].Kind is not (PlaceKind.Local or PlaceKind.Private)).ToList() : rows.ToList();

        dto.Totals = Sum(list);
        var clientKey = (TrafficRow r) => (r.ClientAddr.ToLowerInvariant(), r.Host.ToLowerInvariant(), r.Program, r.Login.ToLowerInvariant());
        dto.Clients = list.Select(clientKey).Distinct().Count();

        dto.Sources = list.GroupBy(r => places[r.ClientAddr].Key).Select(g =>
        {
            var p = places[g.First().ClientAddr];
            return new SourceDto(g.Key, p.Kind.ToString().ToLowerInvariant(), p.Label, p.Iso2, p.City, p.Lat, p.Lon, p.NetworkKind, g.Select(clientKey).Distinct().Count(), Sum(g));
        }).OrderByDescending(s => s.Totals.Req).ToList();

        dto.Countries = list.GroupBy(r => CountryGroup(places[r.ClientAddr])).Select(g => new GroupDto(g.Key, Sum(g))).OrderByDescending(g => g.Totals.Req).ToList();
        dto.Flows = list.GroupBy(r => (places[r.ClientAddr].Key, r.TargetId, r.Database)).Select(g => new FlowDto(g.Key.Key, g.Key.TargetId, g.Key.Database, Sum(g)))
            .OrderByDescending(f => f.Totals.Req).ToList();
        dto.Servers = list.GroupBy(r => r.TargetId).Select(g => new GroupDto(g.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), Sum(g))).OrderByDescending(g => g.Totals.Req).ToList();
        dto.Databases = DatabasesOf(list);
        dto.Apps = list.GroupBy(r => r.Program.Length == 0 ? "(no application name)" : r.Program).Select(g => new GroupDto(g.Key, Sum(g))).OrderByDescending(g => g.Totals.Req).Take(50).ToList();
        dto.Logins = list.GroupBy(r => r.Login.Length == 0 ? "(unknown)" : r.Login, StringComparer.OrdinalIgnoreCase).Select(g => new GroupDto(g.Key, Sum(g))).OrderByDescending(g => g.Totals.Req).Take(50).ToList();

        dto.Timeline = list.GroupBy(r => (r.T, CountryGroup(places[r.ClientAddr]))).Select(g =>
        {
            var t = Sum(g);
            return new TimePointDto(g.Key.T, g.Key.Item2, t.Req, t.Resp, t.BytesIn, t.BytesOut, t.CpuMs, t.Reads, t.Writes, t.Connects);
        }).OrderBy(p => p.T).ThenBy(p => p.K, StringComparer.Ordinal).ToList();

        var clients = list.GroupBy(r => (r.TargetId, r.ClientAddr, r.Host, r.Program, r.Login, r.Database)).Select(g =>
        {
            var p = places[g.Key.ClientAddr];
            return new ClientDto(g.Key.TargetId, g.Key.ClientAddr, g.Key.Host, g.Key.Program, g.Key.Login, g.Key.Database, p.Key, p.Kind.ToString().ToLowerInvariant(), p.Iso2, Sum(g));
        }).OrderByDescending(c => c.Totals.Req).ThenByDescending(c => c.Totals.CpuMs).ToList();
        dto.TopClients = clients.Take(MaxClients).ToList();
        dto.ClientsTruncated = Math.Max(0, clients.Count - MaxClients);
        return dto;
    }

    /// <summary>Reads the stored buckets of a period, summed per client key and time step, plus the buckets still open in memory.</summary>
    /// <summary>Adds rows up; sessions are the busiest step's sum, not a total.</summary>
    internal static TrafficTotals Sum(IEnumerable<TrafficRow> g)
    {
        var t = new TrafficTotals();
        var bySessions = new Dictionary<DateTime, int>();
        foreach (var r in g) { t.Add(r); bySessions[r.T] = bySessions.GetValueOrDefault(r.T) + r.Sessions; }
        t.Sessions = bySessions.Count == 0 ? 0 : bySessions.Values.Max();
        return t;
    }

    /// <summary>The rows minus unticked servers and databases.</summary>
    public static List<TrafficRow> Without(List<TrafficRow> rows, TrafficHide hidden) =>
        hidden.IsEmpty ? rows : rows.Where(r => !hidden.Hides(r.TargetId, r.Database)).ToList();

    /// <summary>Totals per server and database, busiest first.</summary>
    public static List<ServerDbDto> DatabasesOf(IEnumerable<TrafficRow> rows) =>
        rows.GroupBy(r => (r.TargetId, r.Database)).Select(g => new ServerDbDto(g.Key.TargetId, g.Key.Database, Sum(g))).OrderByDescending(g => g.Totals.Req).ToList();

    /// <summary>Set by <see cref="ReadAsync"/> when older days of the view were left out because the hourly sums do not reach them yet.</summary>
    public sealed class ReadInfo { public DateTime? PartialFromUtc { get; set; } }

    public static async Task<List<TrafficRow>> ReadAsync(AppDbContext db, IEnumerable<TrafficBucket> open, DateTime fromUtc, int stepMinutes, int? targetId, string? database, CancellationToken ct, ReadInfo? info = null)
    {
        var rows = new List<TrafficRow>();
        var conn = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) await conn.OpenAsync(ct);
        try
        {
            var plan = TrafficRollup.Plan(fromUtc, stepMinutes, await TrafficRollup.CoveredAsync(conn, ct), DateTime.UtcNow);
            var (hourly, raw) = (plan.Hourly, plan.Raw);
            if (info is not null) info.PartialFromUtc = plan.PartialFromUtc;
            var filter = (targetId is null ? "" : " AND TargetId = @t") + (string.IsNullOrEmpty(database) ? "" : " AND DatabaseName = @db");
            var parts = new List<string>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 100;
            void Range(string table, string col, TrafficRollup.Span sp, string connects)
            {
                var i = parts.Count;
                cmd.Parameters.Add(new SqlParameter("@a" + i, System.Data.SqlDbType.DateTime2) { Value = sp.From });
                var upper = sp.To == DateTime.MaxValue ? "" : $" AND {col} < @b{i}";
                if (upper.Length > 0) cmd.Parameters.Add(new SqlParameter("@b" + i, System.Data.SqlDbType.DateTime2) { Value = sp.To });
                parts.Add($"SELECT TargetId, {col} AS At, ClientAddr, HostName, ProgramName, LoginName, DatabaseName, PacketsIn, PacketsOut, BytesIn, BytesOut, CpuMs, LogicalReads, Writes, {connects} AS Connects, Sessions, Active FROM {table} WHERE {col} >= @a{i}{upper}{filter} AND ProgramName NOT LIKE N'ReportScheduler%' AND ProgramName NOT LIKE N'VishAi%'");   // the app's own report runs, stored before they were left out at collection
            }
            foreach (var sp in raw) if (!sp.Empty) Range("rpt.TrafficBuckets", "BucketUtc", sp, "CAST(Connects AS bigint)");
            if (hourly is { Empty: false }) Range("rpt.TrafficHourly", "HourUtc", hourly, "Connects");
            // MAXDOP 1: a parallel plan on a busy application database took every worker it could and starved the rest of the app.
            cmd.CommandText = $"""
                SELECT TargetId, DATEADD(MINUTE, (DATEDIFF(MINUTE, @from, At) / @step) * @step, @from) AS T,
                       ClientAddr, HostName, ProgramName, LoginName, DatabaseName,
                       SUM(PacketsIn), SUM(PacketsOut), SUM(BytesIn), SUM(BytesOut), SUM(CpuMs), SUM(LogicalReads), SUM(Writes), SUM(Connects), MAX(Sessions), MAX(Active)
                FROM ({string.Join("\n UNION ALL ", parts)}) x
                GROUP BY TargetId, DATEADD(MINUTE, (DATEDIFF(MINUTE, @from, At) / @step) * @step, @from), ClientAddr, HostName, ProgramName, LoginName, DatabaseName
                OPTION (MAXDOP 1);
                """;
            cmd.Parameters.Add(new SqlParameter("@from", System.Data.SqlDbType.DateTime2) { Value = fromUtc });
            cmd.Parameters.Add(new SqlParameter("@step", stepMinutes));
            if (targetId is not null) cmd.Parameters.Add(new SqlParameter("@t", targetId.Value));
            if (!string.IsNullOrEmpty(database)) cmd.Parameters.Add(new SqlParameter("@db", System.Data.SqlDbType.NVarChar, 128) { Value = database });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows.Add(new TrafficRow(r.GetInt32(0), DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
                    r.GetInt64(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), r.GetInt64(11), r.GetInt64(12), r.GetInt64(13), r.GetInt64(14), r.GetInt32(15), r.GetInt32(16)));
        }
        finally { if (opened) await conn.CloseAsync(); }

        rows.AddRange(FromBuckets(open.Where(b => b.BucketUtc >= fromUtc && (targetId is null || b.TargetId == targetId) && (string.IsNullOrEmpty(database) || b.DatabaseName == database)), fromUtc, stepMinutes));
        return Merge(rows);
    }

    /// <summary>Failed sign-ins of the period, summed per server, address, login and reason.</summary>
    public static async Task<List<LoginFailureRow>> ReadFailuresAsync(AppDbContext db, DateTime fromUtc, int? targetId, CancellationToken ct)
    {
        var q = db.TrafficLoginFailures.AsNoTracking().Where(f => f.BucketUtc >= fromUtc);
        if (targetId is not null) q = q.Where(f => f.TargetId == targetId);
        var rows = await q.GroupBy(f => new { f.TargetId, f.ClientAddr, f.LoginName, f.Reason })
            .Select(g => new { g.Key.TargetId, g.Key.ClientAddr, g.Key.LoginName, g.Key.Reason, N = g.Sum(f => f.Failures), First = g.Min(f => f.FirstUtc), Last = g.Max(f => f.LastUtc) })
            .ToListAsync(ct);
        return rows.Select(r => new LoginFailureRow(r.TargetId, r.ClientAddr, r.LoginName, r.Reason, r.N, DateTime.SpecifyKind(r.First, DateTimeKind.Utc), DateTime.SpecifyKind(r.Last, DateTimeKind.Utc))).ToList();
    }

    /// <summary>
    /// Addresses seen in the kept history before the period, for "first traffic from" findings. Null when there is less than a day of
    /// history before the period (a fresh install would report everything as new).
    /// </summary>
    public static async Task<HashSet<string>?> ReadKnownBeforeAsync(AppDbContext db, DateTime fromUtc, int keepDays, int? targetId, CancellationToken ct)
    {
        var since = fromUtc.AddDays(-Math.Max(1, keepDays));
        var q = db.TrafficBuckets.AsNoTracking().Where(b => b.BucketUtc >= since && b.BucketUtc < fromUtc);
        if (targetId is not null) q = q.Where(b => b.TargetId == targetId);
        var oldest = await q.MinAsync(b => (DateTime?)b.BucketUtc, ct);
        if (oldest is null || fromUtc - oldest.Value < TimeSpan.FromDays(1)) return null;

        // The hourly sums hold the same addresses in a twelfth of the rows: read them where they exist, the 5-minute rows elsewhere.
        var conn = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) await conn.OpenAsync(ct);
        try
        {
            var cov = await TrafficRollup.CoveredAsync(conn, ct);
            var start = TrafficRollup.HourOf(since).AddHours(1);
            var (hourly, raw) = TrafficRollup.Plan(start, 60, cov);
            var spans = raw.Select(r => (Table: "rpt.TrafficBuckets", Col: "BucketUtc", Sp: r)).ToList();
            if (since < start) spans.Insert(0, ("rpt.TrafficBuckets", "BucketUtc", new TrafficRollup.Span(since, start)));
            if (hourly is not null) spans.Add(("rpt.TrafficHourly", "HourUtc", hourly));
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 100;
            var parts = new List<string>();
            foreach (var (table, col, sp) in spans)
            {
                var to = sp.To < fromUtc ? sp.To : fromUtc;
                if (to <= sp.From) continue;
                var i = parts.Count;
                cmd.Parameters.Add(new SqlParameter("@a" + i, System.Data.SqlDbType.DateTime2) { Value = sp.From });
                cmd.Parameters.Add(new SqlParameter("@b" + i, System.Data.SqlDbType.DateTime2) { Value = to });
                parts.Add($"SELECT ClientAddr FROM {table} WHERE {col} >= @a{i} AND {col} < @b{i}" + (targetId is null ? "" : " AND TargetId = @t"));
            }
            if (targetId is not null) cmd.Parameters.Add(new SqlParameter("@t", targetId.Value));
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (parts.Count == 0) return set;
            cmd.CommandText = string.Join("\nUNION\n", parts) + "\nOPTION (MAXDOP 1);";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) set.Add(r.GetString(0));
            return set;
        }
        finally { if (opened) await conn.CloseAsync(); }
    }

    /// <summary>English country name of an ISO code ("AR" → Argentina), the code itself when the platform does not know it.</summary>
    public static string CountryName(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "an unknown country";
        try { return new System.Globalization.RegionInfo(iso).EnglishName; }
        catch (ArgumentException) { return iso; }
    }

    /// <summary>Buckets as rows of the chosen step (used for the open buckets, and by the tests).</summary>
    public static IEnumerable<TrafficRow> FromBuckets(IEnumerable<TrafficBucket> buckets, DateTime fromUtc, int stepMinutes) =>
        buckets.Select(b => new TrafficRow(b.TargetId, StepOf(b.BucketUtc, fromUtc, stepMinutes), b.ClientAddr, b.HostName, b.ProgramName, b.LoginName, b.DatabaseName,
            b.PacketsIn, b.PacketsOut, b.BytesIn, b.BytesOut, b.CpuMs, b.LogicalReads, b.Writes, b.Connects, b.Sessions, b.Active));

    public static DateTime StepOf(DateTime t, DateTime fromUtc, int stepMinutes)
    {
        var minutes = (long)Math.Floor((t - fromUtc).TotalMinutes);
        return DateTime.SpecifyKind(fromUtc.AddMinutes(minutes / stepMinutes * stepMinutes), DateTimeKind.Utc);
    }

    /// <summary>Sums rows of the same key and step (the database part and the open bucket can both hold one).</summary>
    public static List<TrafficRow> Merge(IEnumerable<TrafficRow> rows) =>
        rows.GroupBy(r => (r.TargetId, r.T, r.ClientAddr, r.Host, r.Program, r.Login, r.Database)).Select(g => g.Count() == 1 ? g.First() : new TrafficRow(
            g.Key.TargetId, g.Key.T, g.Key.ClientAddr, g.Key.Host, g.Key.Program, g.Key.Login, g.Key.Database,
            g.Sum(x => x.PacketsIn), g.Sum(x => x.PacketsOut), g.Sum(x => x.BytesIn), g.Sum(x => x.BytesOut), g.Sum(x => x.CpuMs), g.Sum(x => x.Reads), g.Sum(x => x.Writes),
            g.Sum(x => x.Connects), g.Max(x => x.Sessions), g.Max(x => x.Active))).ToList();
}
