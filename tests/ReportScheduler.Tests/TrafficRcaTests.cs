using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Traffic;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>
/// Pain points (the root-cause view at the top of Database traffic and Website traffic) and trusted addresses. Asked for on 2026-12-29:
/// "it should be RCA ready where we can directly point to the pain point", and "if the IP is internal and identified, DBA can say it is
/// not vulnerable, so ignore the IP and update the monitors".
/// </summary>
public sealed class TrafficRcaTests
{
    private static readonly DateTime T0 = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

    private static TrafficConn C(int sid, string host, string db = "wbst_klrt_pr", bool running = false, int idle = 0, int tran = 0, string program = "Core Microsoft SqlClient Data Provider") =>
        new(sid, sid, 600, "172.19.204." + (host.Length % 200), host, program, "klrt_app", db, 10, 10, 4096, 0, 0, 0, running, idle, tran);

    private static List<TrafficAccumulator.LiveRow> Live(IEnumerable<TrafficConn> conns)
    {
        var acc = new TrafficAccumulator(TimeSpan.FromMinutes(5));
        acc.Apply(1, conns.ToArray(), T0);
        return acc.Live(T0.AddSeconds(5), TimeSpan.FromMinutes(2));
    }

    private static List<RcaItem> Find(IEnumerable<TrafficConn> conns, params RcaUse[] hour) => TrafficRca.Find(Live(conns), hour, _ => "10X-PR-klrt-hyper");

    [Fact]
    public void LiveStat_counts_idle_and_idle_with_an_open_transaction()
    {
        var row = Assert.Single(Live(new[] { C(1, "web01", idle: 900), C(2, "web01", idle: 30, tran: 1), C(3, "web01", running: true, idle: 0, tran: 1) }));
        Assert.Equal(3, row.Stat.Sessions);
        Assert.Equal(1, row.Stat.Active);
        Assert.Equal(1, row.Stat.Idle10);
        Assert.Equal(1, row.Stat.IdleTran);            // the running one is working, not "left open"
        Assert.Equal(900, row.Stat.MaxIdleSec);
        Assert.Equal(30, row.Stat.MaxTranIdleSec);
    }

    [Fact]
    public void The_screenshot_case_304_open_1_running_is_an_idle_pile_up_not_an_emergency()
    {
        // 33 machines, about 9 connections each, all asleep for a long time, one running.
        var conns = Enumerable.Range(0, 304).Select(i => C(100 + i, "znode10xapiv2-" + (i % 33), idle: 1200, running: i == 0)).ToList();
        var items = Find(conns);
        var p = Assert.Single(items);
        Assert.Equal("pileup", p.Kind);
        Assert.Equal("info", p.Level);
        Assert.Contains("304 connections open on wbst_klrt_pr, 1 running", p.Title);
        Assert.Contains(p.Evidence, e => e.Contains("33 machine"));
        Assert.NotNull(p.Sql);
        Assert.StartsWith("-- Sessions", p.Sql!.TrimStart());
    }

    [Fact]
    public void A_machine_at_the_pool_limit_is_critical_and_named()
    {
        var conns = Enumerable.Range(0, 100).Select(i => C(i + 1, "web07", idle: 700)).Concat(new[] { C(500, "web08") }).ToList();
        var pool = Find(conns).Single(i => i.Kind == "pool");
        Assert.Equal("crit", pool.Level);
        Assert.Equal("web07", pool.Host);
        Assert.Contains("max pool size was reached", pool.Cause);
    }

    [Fact]
    public void A_sleeping_session_with_an_open_transaction_is_found_and_ranked_by_age()
    {
        var items = Find(new[] { C(1, "web01", idle: 45, tran: 1), C(2, "job01", idle: 840, tran: 2, program: "Nightly import") });
        var t = Assert.Single(items, i => i.Kind == "tran");   // 45 s is under the 60 s limit
        Assert.Equal("crit", t.Level);
        Assert.Equal("job01", t.Host);
        Assert.Contains("14 min", t.Title);
        Assert.Contains("open_transaction_count > 0", t.Sql);
        Assert.DoesNotContain("KILL 1", t.Sql);               // the query is read-only; KILL is only a comment for the DBA
    }

    [Fact]
    public void Many_running_requests_are_reported()
    {
        var items = Find(Enumerable.Range(1, 25).Select(i => C(i, "web" + i % 3, running: true)));
        var b = Assert.Single(items, i => i.Kind == "busy");
        Assert.Equal("warn", b.Level);
    }

    [Fact]
    public void One_client_with_most_of_the_cpu_in_the_last_hour_is_named()
    {
        var items = Find(Array.Empty<TrafficConn>(),
            new RcaUse(1, "wbst_a_pr", "report01", "10.0.0.9", "SSRS", "rpt", 600_000, 1_000, 2),
            new RcaUse(1, "wbst_a_pr", "web01", "10.0.0.1", "App", "app", 100_000, 1_000, 2));
        var h = Assert.Single(items);
        Assert.Equal("hog", h.Kind);
        Assert.Equal("report01", h.Host);
        Assert.Contains("86% of the CPU", h.Title);
    }

    [Fact]
    public void A_quiet_database_has_no_pain_points()
    {
        Assert.Empty(Find(new[] { C(1, "web01", idle: 20), C(2, "web02", running: true) },
            new RcaUse(1, "wbst_a_pr", "web01", "10.0.0.1", "App", "app", 50_000, 1_000, 30)));
    }

    [Fact]
    public void A_connection_storm_says_pooling_is_probably_off()
    {
        var s = Assert.Single(Find(Array.Empty<TrafficConn>(), new RcaUse(1, "db", "etl01", "10.0.0.5", "python", "etl", 1000, 10, 4000)));
        Assert.Equal("storm", s.Kind);
        Assert.Contains("Pooling=false", s.Cause);
    }

    [Fact]
    public void Item_ids_are_stable_across_refreshes()
    {
        var conns = new[] { C(1, "job01", idle: 840, tran: 1) };
        Assert.Equal(Find(conns).Single().Id, Find(conns).Single().Id);
    }

    [Fact]
    public void Names_in_the_read_only_queries_are_quoted()
    {
        var sql = TrafficRca.SessionsSql("x'; DROP TABLE t; --", "h'1");
        Assert.Contains("DB_ID(N'x''; DROP TABLE t; --')", sql);
        Assert.Contains("s.host_name = N'h''1'", sql);
        Assert.DoesNotContain("\n'; DROP", sql);
    }

    // ------------------------------------------------------------------ trusted addresses

    [Theory]
    [InlineData("10.20.4.15", "10.20.4.15/32")]
    [InlineData("10.0.0.0/8", "10.0.0.0/8")]                // all of 10/8 is internal
    [InlineData("172.19.204.0/22", "172.19.204.0/22")]
    [InlineData("203.0.113.7", "203.0.113.7/32")]          // one public address, with a reason
    [InlineData("203.0.113.0/24", "203.0.113.0/24")]
    [InlineData("fd00:1::/48", "fd00:1::/48")]
    public void Internal_ranges_and_single_public_addresses_can_be_trusted(string text, string cidr)
    {
        Assert.Null(TrafficTrust.Check(text, "Backup server in the Pune office", out var n));
        Assert.Equal(cidr, n);
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("203.0.0.0/16")]     // a provider, not a machine
    [InlineData("8.0.0.0/8")]
    [InlineData("2001:db8::/32")]
    [InlineData("not an address")]
    [InlineData("")]
    [InlineData("10.0.0.0/7")]       // wider than any internal network (covers public space too)
    public void Wide_public_ranges_and_nonsense_are_refused(string text)
        => Assert.NotNull(TrafficTrust.Check(text, "a valid reason", out _));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("ok")]
    [InlineData("bad\u0007bell")]
    public void A_reason_is_required(string? note) => Assert.NotNull(TrafficTrust.Check("10.1.1.1", note, out _));

    [Fact]
    public void Trusted_addresses_drop_their_findings_and_the_verdict_is_recounted()
    {
        var threats = new List<ThreatDto>
        {
            new() { Id = "A", Severity = "high", Rank = 3, Addr = "172.19.204.51", Title = "Hands-on tool" },
            new() { Id = "B", Severity = "medium", Rank = 2, Addr = "172.19.205.14", Title = "New address" },
            new() { Id = "C", Severity = "low", Rank = 1, Addr = null, Title = "No address" },
        };
        var summary = TrafficThreats.Summarize(threats, 12, true);
        Assert.Equal("suspicious", summary.Level);

        var ranges = TrafficTrust.Ranges(new[] { new TrafficTrusted { Cidr = "172.19.204.0/24", Note = "web farm" } });
        var (kept, s) = TrafficTrust.Apply(threats, summary, ranges);

        Assert.Equal(new[] { "B", "C" }, kept.Select(t => t.Id));
        Assert.Equal(1, s.Trusted);
        Assert.Equal("review", s.Level);          // the high finding is gone
        Assert.Equal(12, s.FailedSignIns);        // counts of sign-ins are not changed by trust
        Assert.Equal("172.19.204.0/24", TrafficTrust.Covering(ranges, "172.19.204.200"));
        Assert.Null(TrafficTrust.Covering(ranges, "172.19.205.1"));
        Assert.Null(TrafficTrust.Covering(ranges, "<named pipe>"));
    }

    [Fact]
    public void Without_trusted_addresses_the_findings_are_unchanged()
    {
        var threats = new List<ThreatDto> { new() { Id = "A", Severity = "high", Rank = 3, Addr = "10.0.0.1" } };
        var summary = TrafficThreats.Summarize(threats, 0, true);
        var (kept, s) = TrafficTrust.Apply(threats, summary, new List<TrafficTrust.Range>());
        Assert.Same(threats, kept); Assert.Same(summary, s);
    }
}
