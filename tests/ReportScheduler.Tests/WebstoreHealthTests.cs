using ReportScheduler.Services.Monitoring.Web;
using Xunit;

namespace ReportScheduler.Tests;

public sealed class WebstoreHealthTests
{
    private static readonly DateTime Last = new(2026, 12, 28, 14, 0, 0, DateTimeKind.Utc);

    /// <summary>8 days of hourly points: <paramref name="usual"/> requests an hour with <paramref name="cpuPerReq"/> ms each; the last hours from <paramref name="recent"/>.</summary>
    private static List<HourPoint> Points(long usual, double cpuPerReq = 1, Func<int, (long req, long cpu)?>? recent = null)
    {
        var l = new List<HourPoint>();
        for (var h = Last.AddDays(-8); h <= Last; h = h.AddHours(1))
        {
            var back = (int)(Last - h).TotalHours;
            var (req, cpu) = recent?.Invoke(back) ?? (usual, (long)(usual * cpuPerReq));
            l.Add(new HourPoint(h, req, cpu, req * 10, req / 10, 5));
        }
        return l;
    }

    private static WebstoreRow Judge(List<HourPoint> pts, List<WebstoreHost>? hosts = null, string state = "ok")
    {
        var row = new WebstoreRow { Client = "acme", Database = "wbst_acme_pr", Server = "S1", ServerState = state };
        WebstoreJudge.Assess(row, pts, Last, hosts ?? new());
        return row;
    }

    [Fact]
    public void Steady_webstore_is_normal()
    {
        var r = Judge(Points(1000));
        Assert.Equal("ok", r.Level);
        Assert.Equal(1000, r.ReqHour);
        Assert.Equal(1000, r.UsualHour);
        Assert.Equal(24_000, r.Req24);
        Assert.Equal(0, r.TrendPct);
        Assert.Equal(7, r.HistoryDays);
        Assert.Equal(24, r.Series.Length);
    }

    [Fact]
    public void Silent_webstore_that_is_usually_busy_is_down()
    {
        var r = Judge(Points(1000, recent: b => b == 0 ? (0, 0) : null));
        Assert.Equal("crit", r.Level);
        Assert.Contains(r.Findings, f => f.Code == "down");
    }

    [Fact]
    public void Quiet_small_webstore_is_not_called_down()
    {
        var r = Judge(Points(20, recent: b => b == 0 ? (0, 0) : null));
        Assert.DoesNotContain(r.Findings, f => f.Code == "down");
    }

    [Fact]
    public void Three_weak_hours_are_a_drop()
    {
        var r = Judge(Points(1000, recent: b => b < 3 ? (300, 300) : null));
        Assert.Contains(r.Findings, f => f.Code == "drop");
        Assert.Equal("warn", r.Level);
    }

    [Fact]
    public void Burst_is_reported_with_the_factor()
    {
        var r = Judge(Points(400, recent: b => b == 0 ? (2000, 2000) : null));
        var f = Assert.Single(r.Findings, x => x.Code == "spike");
        Assert.Contains("5×", f.Detail);
    }

    [Fact]
    public void Costlier_requests_are_a_cpu_finding()
    {
        var r = Judge(Points(1000, 2, b => b < 3 ? (1000, 30_000) : null));
        Assert.Contains(r.Findings, f => f.Code == "cpu");
        Assert.Equal(30_000, r.CpuPerK);
        Assert.Equal(2000, r.UsualCpuPerK);
    }

    [Fact]
    public void Small_cpu_rise_is_ignored()
    {
        var r = Judge(Points(10, 1, b => b < 3 ? (10, 100) : null));
        Assert.DoesNotContain(r.Findings, f => f.Code == "cpu");   // under a CPU minute in 3 hours
    }

    [Fact]
    public void New_machine_is_flagged_only_with_history()
    {
        var hosts = new List<WebstoreHost> { new("WEB01", "10.0.0.5", "Znode", 5000, false), new("EVIL-PC", "203.0.113.9", "sqlcmd", 500, true) };
        var r = Judge(Points(1000), hosts);
        var f = Assert.Single(r.Findings, x => x.Code == "newhost");
        Assert.Contains("EVIL-PC", f.Detail);

        var young = new List<HourPoint>(Points(1000).Where(p => p.HourUtc > Last.AddDays(-1)));
        Assert.DoesNotContain(Judge(young, hosts).Findings, x => x.Code == "newhost");
    }

    [Fact]
    public void No_points_means_no_data_not_down()
    {
        var r = Judge(new());
        Assert.Equal("info", r.Level);
        Assert.Contains(r.Findings, f => f.Code == "nodata");
        Assert.Null(r.TrendPct);
    }

    [Fact]
    public void Unreachable_server_is_critical()
    {
        Assert.Contains(Judge(Points(1000), state: "vpn").Findings, f => f.Code == "server" && f.Title.Contains("VPN"));
    }

    [Fact]
    public void New_server_without_earlier_days_has_no_usual_level()
    {
        var r = Judge(Points(1000).Where(p => p.HourUtc > Last.AddHours(-30)).ToList());
        Assert.Equal(0, r.HistoryDays);
        Assert.Equal(0, r.UsualHour);
        Assert.DoesNotContain(r.Findings, f => f.Code is "down" or "spike");
    }

    [Fact]
    public void Facts_for_the_model_hold_numbers_but_no_machine_names()
    {
        var row = Judge(Points(1000), new() { new("WEB01", "10.0.0.5", "Znode", 5000, false) });
        row.Domains.Add("shop.example.com");
        var rep = new WebstoreHealthReport { Stores = 1, Active = 1, LastHourUtc = Last, Rows = { row } };
        var text = WebstoreBrief.Facts(rep);
        Assert.Contains("acme", text);
        Assert.Contains("last hour 1000 req", text);
        Assert.DoesNotContain("WEB01", text);
        Assert.DoesNotContain("10.0.0.5", text);
        Assert.Contains("Nothing needs attention", WebstoreBrief.RuleBased(rep));
    }

    [Fact]
    public void Median_handles_even_and_empty()
    {
        Assert.Equal(0, WebstoreJudge.Median(Array.Empty<long>()));
        Assert.Equal(15, WebstoreJudge.Median(new long[] { 10, 20 }));
        Assert.Equal(20, WebstoreJudge.Median(new long[] { 30, 10, 20 }));
    }
}
