using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Guardrails;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Monitoring.Web;

// Webstore health: what each production webstore does to its database, read from the Database traffic collector (rpt.TrafficHourly +
// rpt.TrafficBuckets, VishAi's own sessions already left out). It needs no Cloudflare / log / GA source, so it works for every
// wbst_<client>_pr database the moment the collector reaches its server. Each webstore is compared with its own usual level for that hour.

public sealed record WebstoreFinding(string Level, string Code, string Title, string Detail);
public sealed record WebstoreHost(string Host, string Addr, string Program, long Req, bool IsNew);

public sealed class WebstoreRow
{
    public int TargetId { get; set; }
    public string Server { get; set; } = "";
    public string ServerState { get; set; } = "";
    public string Database { get; set; } = "";
    public string Client { get; set; } = "";
    public List<string> Domains { get; set; } = new();
    /// <summary>crit | warn | info | ok</summary>
    public string Level { get; set; } = "ok";
    public List<WebstoreFinding> Findings { get; set; } = new();
    /// <summary>Requests (TDS packets in) in the last complete hour, and what that hour usually has (median of the same hour on earlier days).</summary>
    public long ReqHour { get; set; }
    public long UsualHour { get; set; }
    public long Req24 { get; set; }
    public long Usual24 { get; set; }
    public long Cpu24Ms { get; set; }
    public long Reads24 { get; set; }
    public long Writes24 { get; set; }
    public int PeakSessions { get; set; }
    /// <summary>Percent change of the last 24 h against the usual day (null without history).</summary>
    public int? TrendPct { get; set; }
    /// <summary>CPU milliseconds per 1000 requests, last 3 hours and usually.</summary>
    public double? CpuPerK { get; set; }
    public double? UsualCpuPerK { get; set; }
    public int HistoryDays { get; set; }
    /// <summary>Requests per hour, oldest first, 24 values ending with the last complete hour.</summary>
    public long[] Series { get; set; } = Array.Empty<long>();
    public long[] UsualSeries { get; set; } = Array.Empty<long>();
    public long[] CpuSeries { get; set; } = Array.Empty<long>();
    public List<WebstoreHost> Hosts { get; set; } = new();
}

public sealed class WebstoreHealthReport
{
    public DateTime GeneratedUtc { get; set; }
    public DateTime LastHourUtc { get; set; }
    public int Stores { get; set; }
    public int Active { get; set; }
    public int Attention { get; set; }
    public int Down { get; set; }
    public int NoData { get; set; }
    public List<WebstoreRow> Rows { get; set; } = new();
}

/// <summary>One hour of one webstore database (sums over its client machines).</summary>
public sealed record HourPoint(DateTime HourUtc, long Req, long Cpu, long Reads, long Writes, int Sessions);

/// <summary>Pure rules: is this webstore quiet, bursting, costing more CPU per request, or reached by a new machine? Unit-tested.</summary>
public static class WebstoreJudge
{
    public const long DownMinUsual = 50;       // a webstore that usually has fewer requests an hour can be quiet for real
    public const long DropMinUsual = 200;
    public const long SpikeMin = 500;
    public const double SpikeFactor = 3;
    public const double CpuFactor = 2.5;
    public const long CpuMinMs = 60_000;       // at least a CPU minute in the last 3 hours before a per-request rise matters
    public const long NewHostMinReq = 100;

    public static long Median(IEnumerable<long> values)
    {
        var v = values.OrderBy(x => x).ToArray();
        if (v.Length == 0) return 0;
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    /// <summary>Fills the numbers and findings of <paramref name="row"/> from its hourly points. <paramref name="lastHour"/> = start of the last complete hour.</summary>
    public static void Assess(WebstoreRow row, IReadOnlyList<HourPoint> points, DateTime lastHour, IReadOnlyList<WebstoreHost> hosts)
    {
        var byHour = points.GroupBy(p => p.HourUtc).ToDictionary(g => g.Key, g => g.First());
        HourPoint At(DateTime h) => byHour.TryGetValue(h, out var p) ? p : new HourPoint(h, 0, 0, 0, 0, 0);
        var first = points.Count == 0 ? lastHour : points.Min(p => p.HourUtc);
        // Earlier days only count once the collector was already running then (else a new server would look "usually 0").
        var days = Enumerable.Range(1, 7).Where(d => lastHour.AddDays(-d).AddHours(-23) >= first.AddHours(-1)).ToList();
        row.HistoryDays = days.Count;

        long UsualOf(DateTime h) => days.Count == 0 ? 0 : Median(days.Select(d => At(h.AddDays(-d)).Req));
        row.Series = Enumerable.Range(0, 24).Select(i => At(lastHour.AddHours(i - 23)).Req).ToArray();
        row.CpuSeries = Enumerable.Range(0, 24).Select(i => At(lastHour.AddHours(i - 23)).Cpu).ToArray();
        row.UsualSeries = Enumerable.Range(0, 24).Select(i => UsualOf(lastHour.AddHours(i - 23))).ToArray();
        var last24 = Enumerable.Range(0, 24).Select(i => At(lastHour.AddHours(i - 23))).ToList();
        row.ReqHour = At(lastHour).Req;
        row.UsualHour = UsualOf(lastHour);
        row.Req24 = last24.Sum(p => p.Req);
        row.Cpu24Ms = last24.Sum(p => p.Cpu);
        row.Reads24 = last24.Sum(p => p.Reads);
        row.Writes24 = last24.Sum(p => p.Writes);
        row.PeakSessions = last24.Count == 0 ? 0 : last24.Max(p => p.Sessions);
        row.Usual24 = days.Count == 0 ? 0 : Median(days.Select(d => Enumerable.Range(0, 24).Sum(i => At(lastHour.AddDays(-d).AddHours(i - 23)).Req)));
        row.TrendPct = row.Usual24 > 0 ? (int)Math.Round(100.0 * (row.Req24 - row.Usual24) / row.Usual24) : null;

        var last3 = Enumerable.Range(0, 3).Select(i => At(lastHour.AddHours(-i))).ToList();
        long req3 = last3.Sum(p => p.Req), cpu3 = last3.Sum(p => p.Cpu);
        row.CpuPerK = req3 > 0 ? Math.Round(1000.0 * cpu3 / req3, 1) : null;
        var usualReq3 = days.Sum(d => Enumerable.Range(0, 3).Sum(i => At(lastHour.AddDays(-d).AddHours(-i)).Req));
        var usualCpu3 = days.Sum(d => Enumerable.Range(0, 3).Sum(i => At(lastHour.AddDays(-d).AddHours(-i)).Cpu));
        row.UsualCpuPerK = usualReq3 > 0 ? Math.Round(1000.0 * usualCpu3 / usualReq3, 1) : null;
        row.Hosts = hosts.OrderByDescending(h => h.Req).Take(8).ToList();

        var f = row.Findings;
        if (row.ServerState is "offline" or "vpn")
            f.Add(new("crit", "server", row.ServerState == "vpn" ? "Its server's network (VPN) is not connected" : "Its database server is not answering",
                "VishAi cannot reach " + row.Server + ", so nothing below is current. Check the server on the Command center."));
        if (points.Count == 0)
            f.Add(new("info", "nodata", "No database traffic collected yet",
                "The Database traffic collector has not read this server yet (new server, unreachable, or the login lacks VIEW SERVER STATE)."));
        else if (row.UsualHour >= DownMinUsual && row.ReqHour * 20 < row.UsualHour)
            f.Add(new("crit", "down", "The webstore stopped talking to its database",
                $"{N(row.ReqHour)} requests in the last hour; this hour usually has {N(row.UsualHour)}. The site may be down, its application pool stopped, or its connection string broken. Open the site and check the web server."));
        else if (Median(last3.Select(p => UsualOf(p.HourUtc))) >= DropMinUsual && req3 * 10 < 4 * last3.Sum(p => UsualOf(p.HourUtc)))
            f.Add(new("warn", "drop", "Much less traffic than usual",
                $"{N(req3)} requests in the last 3 hours, under 40% of the usual {N(last3.Sum(p => UsualOf(p.HourUtc)))}. Check the site for errors or a slow checkout."));
        if (row.ReqHour >= SpikeMin && row.ReqHour > SpikeFactor * Math.Max(1, row.UsualHour) && row.HistoryDays > 0)
            f.Add(new("warn", "spike", "Traffic burst",
                $"{N(row.ReqHour)} requests in the last hour, {Math.Round((double)row.ReqHour / Math.Max(1, row.UsualHour), 1)}× the usual {N(row.UsualHour)}. A sale or campaign, a crawler, or an attack; compare with Website traffic and the CPU."));
        if (row.CpuPerK is { } now && row.UsualCpuPerK is { } usual && usual > 0 && now > CpuFactor * usual && cpu3 >= CpuMinMs)
            f.Add(new("warn", "cpu", "Each request costs more CPU than usual",
                $"{now:0.#} ms of CPU per 1000 requests in the last 3 hours against {usual:0.#} usually. Usually a new slow query or a changed plan: open CPU & activity and compare the top queries."));
        var fresh = hosts.Where(h => h.IsNew && h.Req >= NewHostMinReq).ToList();
        if (fresh.Count > 0 && row.HistoryDays >= 2)
            f.Add(new("warn", "newhost", fresh.Count == 1 ? "A new machine is using this database" : $"{fresh.Count} new machines are using this database",
                string.Join(", ", fresh.Take(3).Select(h => (h.Host.Length > 0 ? h.Host : h.Addr) + (h.Program.Length > 0 ? " (" + h.Program + ")" : ""))) +
                " connected in the last 24 hours and never in the 7 days before. Expected after a deployment or a new web server; otherwise check who it is."));
        row.Level = f.Any(x => x.Level == "crit") ? "crit" : f.Any(x => x.Level == "warn") ? "warn" : f.Any(x => x.Level == "info") ? "info" : "ok";
    }

    public static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>Reads the hourly load of every webstore database and judges it. One batch on the application database.</summary>
public static class WebstoreHealth
{
    private const string Sql = """
        SET NOCOUNT ON;
        DECLARE @rf DATETIME2(0), @rt DATETIME2(0);
        SELECT @rf = FromUtc, @rt = ToUtc FROM rpt.TrafficRollup WHERE Id = 1;
        IF @rf IS NULL BEGIN SET @rf = @to; SET @rt = @to; END;
        CREATE TABLE #h (TargetId INT, DatabaseName NVARCHAR(128), H DATETIME2(0), HostName NVARCHAR(128), ClientAddr NVARCHAR(64), ProgramName NVARCHAR(128),
                         Req BIGINT, Cpu BIGINT, Rd BIGINT, Wr BIGINT, Sess INT);
        INSERT INTO #h
        SELECT TargetId, DatabaseName, HourUtc, HostName, ClientAddr, ProgramName, SUM(PacketsIn), SUM(CpuMs), SUM(LogicalReads), SUM(Writes), MAX(Sessions)
        FROM rpt.TrafficHourly
        WHERE HourUtc >= @from AND HourUtc < @to AND HourUtc >= @rf AND HourUtc < @rt AND DatabaseName LIKE N'wbst[_]%'
        GROUP BY TargetId, DatabaseName, HourUtc, HostName, ClientAddr, ProgramName OPTION (MAXDOP 1);
        INSERT INTO #h
        SELECT TargetId, DatabaseName, DATEADD(hour, DATEDIFF(hour, '2000-01-01', BucketUtc), CAST('2000-01-01' AS DATETIME2(0))), HostName, ClientAddr, ProgramName,
               SUM(PacketsIn), SUM(CpuMs), SUM(LogicalReads), SUM(Writes), MAX(Sessions)
        FROM rpt.TrafficBuckets
        WHERE BucketUtc >= @from AND BucketUtc < @to AND (BucketUtc < @rf OR BucketUtc >= @rt) AND DatabaseName LIKE N'wbst[_]%'
        GROUP BY TargetId, DatabaseName, DATEADD(hour, DATEDIFF(hour, '2000-01-01', BucketUtc), CAST('2000-01-01' AS DATETIME2(0))), HostName, ClientAddr, ProgramName OPTION (MAXDOP 1);
        SELECT TargetId, DatabaseName, H, SUM(Req), SUM(Cpu), SUM(Rd), SUM(Wr), SUM(Sess) FROM #h GROUP BY TargetId, DatabaseName, H;
        SELECT TargetId, DatabaseName, HostName, ClientAddr, ProgramName,
               SUM(CASE WHEN H >= @since THEN Req ELSE 0 END), MAX(CASE WHEN H < @since THEN 1 ELSE 0 END)
        FROM #h GROUP BY TargetId, DatabaseName, HostName, ClientAddr, ProgramName HAVING SUM(CASE WHEN H >= @since THEN Req ELSE 0 END) > 0;
        """;

    public static async Task<WebstoreHealthReport> ReadAsync(AppDbContext db, FleetState fleet, DateTime nowUtc, CancellationToken ct)
    {
        var lastHour = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc).AddHours(-1);
        var sites = await db.WebSites.AsNoTracking().Where(s => s.IsActive && s.TargetId != null && s.DatabaseName != null)
            .Select(s => new { s.TargetId, s.DatabaseName, s.Domain, s.Client }).ToListAsync(ct);
        var stores = sites.GroupBy(s => (Id: s.TargetId!.Value, Db: s.DatabaseName!.ToLowerInvariant())).ToList();

        var points = new Dictionary<(int, string), List<HourPoint>>();
        var hosts = new Dictionary<(int, string), List<WebstoreHost>>();
        await using (var conn = new SqlConnection(db.Database.GetConnectionString()))
        {
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(Sql, conn) { CommandTimeout = 60 };
            cmd.Parameters.Add("@from", SqlDbType.DateTime2).Value = lastHour.AddDays(-8);
            cmd.Parameters.Add("@to", SqlDbType.DateTime2).Value = lastHour.AddHours(1);
            cmd.Parameters.Add("@since", SqlDbType.DateTime2).Value = lastHour.AddHours(-23);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var k = (r.GetInt32(0), r.GetString(1).ToLowerInvariant());
                if (!points.TryGetValue(k, out var l)) points[k] = l = new();
                l.Add(new HourPoint(DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt32(7)));
            }
            await r.NextResultAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var k = (r.GetInt32(0), r.GetString(1).ToLowerInvariant());
                if (!hosts.TryGetValue(k, out var l)) hosts[k] = l = new();
                l.Add(new WebstoreHost(r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetInt32(6) == 0));
            }
        }

        var report = new WebstoreHealthReport { GeneratedUtc = nowUtc, LastHourUtc = lastHour };
        foreach (var g in stores)
        {
            var st = fleet.Get(g.Key.Id);
            var row = new WebstoreRow
            {
                TargetId = g.Key.Id, Database = g.First().DatabaseName!, Client = g.First().Client,
                Server = st?.Name ?? ("#" + g.Key.Id), ServerState = st?.State ?? "",
                Domains = g.Select(s => s.Domain).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d.Length).ThenBy(d => d, StringComparer.OrdinalIgnoreCase).ToList(),
            };
            WebstoreJudge.Assess(row, points.TryGetValue(g.Key, out var p) ? p : new(), lastHour, hosts.TryGetValue(g.Key, out var h) ? h : new());
            report.Rows.Add(row);
        }
        report.Rows = report.Rows.OrderBy(r => Rank(r.Level)).ThenByDescending(r => r.Req24).ThenBy(r => r.Client, StringComparer.OrdinalIgnoreCase).ToList();
        report.Stores = report.Rows.Count;
        report.Active = report.Rows.Count(r => r.ReqHour > 0);
        report.Attention = report.Rows.Count(r => r.Level is "crit" or "warn");
        report.Down = report.Rows.Count(r => r.Findings.Any(f => f.Code is "down" or "server"));
        report.NoData = report.Rows.Count(r => r.Findings.Any(f => f.Code == "nodata"));
        return report;
    }

    public static int Rank(string level) => level switch { "crit" => 0, "warn" => 1, "info" => 2, _ => 3 };
}

/// <summary>The VishAI brief: a senior DBA's reading of the webstore numbers. Only aggregated numbers and findings go to the model (no data, no SQL text,
/// no machine names); without an API key the same facts come back as a rule-based summary.</summary>
public static class WebstoreBrief
{
    public const string SystemPrompt =
        "You are a senior SQL Server DBA looking after many Znode e-commerce webstores. Each webstore has one production database (wbst_<client>_pr). " +
        "You get, per webstore, its database load from the app servers over the last 24 hours compared with its usual level, and rule findings. " +
        "Write a short brief for the on-call DBA in plain English: 1) Overall picture in two sentences. 2) What needs attention now, most urgent first: " +
        "for each, the webstore, what the numbers show, the most likely cause, and the exact next check in VishAi (CPU & activity, Query Store top queries, " +
        "Database traffic for the client machines, the Command center for the server, Website traffic for visitors). 3) Anything quietly trending the wrong way. " +
        "4) What looks normal, in one line. Never invent numbers, never propose statements that change data, and say so when history is too short to judge. " +
        "Use short headings and bullet points, no tables, under 350 words.";

    public static string Facts(WebstoreHealthReport r, int max = 30)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Webstores: {r.Stores}; with requests in the last hour: {r.Active}; needing attention: {r.Attention}; down or unreachable: {r.Down}; no data: {r.NoData}. Last complete hour starts {r.LastHourUtc:yyyy-MM-dd HH:mm} UTC.\n");
        foreach (var w in r.Rows.Take(max))
        {
            sb.Append(CultureInfo.InvariantCulture, $"- {w.Client} ({w.Database}, {w.Domains.Count} domain(s), e.g. {w.Domains.FirstOrDefault()}): level {w.Level}; ");
            sb.Append(CultureInfo.InvariantCulture, $"last hour {w.ReqHour} req (usual {w.UsualHour}); 24 h {w.Req24} req (usual {w.Usual24}{(w.TrendPct is { } t ? $", {t:+0;-0}%" : "")}); ");
            sb.Append(CultureInfo.InvariantCulture, $"CPU 24 h {w.Cpu24Ms / 1000} s; CPU per 1000 req {w.CpuPerK?.ToString("0.#", CultureInfo.InvariantCulture) ?? "n/a"} (usual {w.UsualCpuPerK?.ToString("0.#", CultureInfo.InvariantCulture) ?? "n/a"}); ");
            sb.Append(CultureInfo.InvariantCulture, $"reads 24 h {w.Reads24}; writes 24 h {w.Writes24}; peak sessions {w.PeakSessions}; client machines {w.Hosts.Count} ({w.Hosts.Count(h => h.IsNew)} new); history days {w.HistoryDays}; server state {(w.ServerState.Length > 0 ? w.ServerState : "unknown")}.");
            foreach (var f in w.Findings) sb.Append(CultureInfo.InvariantCulture, $" [{f.Level}] {f.Title}.");
            sb.Append('\n');
        }
        if (r.Rows.Count > max) sb.Append(CultureInfo.InvariantCulture, $"({r.Rows.Count - max} more webstores, all lower priority, not listed.)\n");
        return AiScrub.Secrets(sb.ToString());
    }

    /// <summary>The same facts as plain text without a model (no API key, or the call failed).</summary>
    public static string RuleBased(WebstoreHealthReport r)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Overall: {r.Stores} webstores, {r.Active} with database requests in the last hour, {r.Attention} need attention");
        sb.Append(r.Down > 0 ? $", {r.Down} down or unreachable.\n\n" : ".\n\n");
        var hot = r.Rows.Where(w => w.Level is "crit" or "warn").Take(10).ToList();
        if (hot.Count == 0) sb.Append("Nothing needs attention now.\n");
        else
        {
            sb.Append("Needs attention:\n");
            foreach (var w in hot)
                foreach (var f in w.Findings.Where(f => f.Level is "crit" or "warn"))
                    sb.Append(CultureInfo.InvariantCulture, $"• {w.Client} ({w.Database}): {f.Title}. {f.Detail}\n");
        }
        var quiet = r.Rows.Count(w => w.Level == "ok");
        if (quiet > 0) sb.Append(CultureInfo.InvariantCulture, $"\nNormal: {quiet} webstore(s) within their usual range.\n");
        return sb.ToString();
    }

    public static async Task<(string Text, bool Ai, string? Model, string? Note)> WriteAsync(WebstoreHealthReport r, AiConfig ai, IClaudeClient claude, CancellationToken ct)
    {
        var cfg = await ai.GetAsync(ct);
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            return (RuleBased(r), false, null, "The Anthropic API key is not set (Monitoring › Monitor & AI settings), so this is VishAi's rule-based summary.");
        try
        {
            var text = await claude.CompleteAsync(cfg.ApiKey!, cfg.Model, SystemPrompt, Facts(r), 1500, ct);
            return (text.Trim(), true, cfg.Model, null);
        }
        catch (Exception ex) when (ex is ClaudeApiException or HttpRequestException or TaskCanceledException)
        {
            return (RuleBased(r), false, null, "VishAI could not be reached (" + ex.Message + "), so this is VishAi's rule-based summary.");
        }
    }
}
