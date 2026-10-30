using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Site24x7;
using Xunit;

namespace ReportScheduler.Tests;

public class Site24x7Tests
{
    private sealed class Handler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Calls { get; } = new();
        public Func<HttpRequestMessage, (HttpStatusCode, string)> Respond { get; set; } = _ => (HttpStatusCode.OK, "{}");
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls.Add(r);
            var (code, body) = Respond(r);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }
    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, false); }

    private static (Site24x7Service Svc, Handler H, ServiceProvider Sp) Make()
    {
        var store = Guid.NewGuid().ToString();
        var sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(store)).BuildServiceProvider();
        var h = new Handler();
        var protector = new ConnectionProtector(new EphemeralDataProtectionProvider());
        return (new Site24x7Service(new Factory(h), sp.GetRequiredService<IServiceScopeFactory>(), protector), h, sp);
    }

    private static Site24x7Service.SettingsInput Creds() => new("eu", "cid", "secret", "refresh", true, 60, 1, "a@b.test", false);

    private static (HttpStatusCode, string) Fake(HttpRequestMessage r)
    {
        var u = r.RequestUri!;
        if (u.AbsolutePath == "/oauth/v2/token") return (HttpStatusCode.OK, """{"access_token":"tok123","expires_in":3600}""");
        if (u.AbsolutePath == "/api/monitors") return (HttpStatusCode.OK, """{"message":"success","data":[{"monitor_id":"1","display_name":"Shop home","type":"URL"},{"monitor_id":"2","display_name":"Checkout flow","type":"REALBROWSER"}]}""");
        if (u.AbsolutePath == "/api/current_status") return (HttpStatusCode.OK, """{"data":{"monitors":[{"monitor_id":"1","status":1,"name":"Shop home"}],"monitor_groups":[{"group_name":"Prod","monitors":[{"monitor_id":"2","status":0,"name":"Checkout flow"}]}]}}""");
        if (u.AbsolutePath == "/api/reports/summary/1") return (HttpStatusCode.OK, """{"data":{"availability_percentage":99.95,"unavailable_duration":"0 mins","downtimes":{"outage_count":0},"response_time":{"average":412.5}}}""");
        if (u.AbsolutePath == "/api/reports/summary/2") return (HttpStatusCode.OK, """{"data":{"availability_percentage":"97.2","outage_count":3,"total_downtime":"40 mins"}}""");
        return (HttpStatusCode.NotFound, """{"message":"nope","code":1}""");
    }

    [Fact]
    public async Task Monitor_detail_reads_every_report_and_keeps_going_when_one_is_missing()
    {
        var (svc, h, _) = Make();
        await svc.SaveSettingsAsync(Creds(), default);
        h.Respond = r =>
        {
            var u = r.RequestUri!;
            if (u.AbsolutePath == "/oauth/v2/token") return (HttpStatusCode.OK, """{"access_token":"tok123","expires_in":3600}""");
            if (u.AbsolutePath == "/api/monitors/1") return (HttpStatusCode.OK, """{"data":{"monitor_id":"1","display_name":"Shop home","website":"https://shop.example","check_frequency":"5","location_profile_id":"9"}}""");
            if (u.AbsolutePath == "/api/current_status/1") return (HttpStatusCode.OK, """{"data":{"monitor_id":"1","status":1,"locations":[{"location_name":"London","status":1,"attribute_value":310},{"location_name":"Mumbai","status":2,"attribute_value":1900}]}}""");
            if (u.AbsolutePath == "/api/reports/outage/1") return (HttpStatusCode.OK, """{"data":{"outage_details":[{"start_time":"2026-10-29T10:00:00+0000","end_time":"2026-10-29T10:12:00+0000","duration":"12 mins","reason":"Connection timed out"}]}}""");
            if (u.AbsolutePath == "/api/reports/performance/1") return (HttpStatusCode.Forbidden, """{"message":"Insufficient scope","code":1100}""");
            return (HttpStatusCode.OK, """{"data":{}}""");
        };
        var sections = await svc.MonitorDetailAsync("1", 2, default);
        Assert.Equal(new[] { "config", "status", "summary", "availability", "performance", "outages", "logs" }, sections.Select(x => x.Key));
        Assert.Contains("shop.example", sections.Single(x => x.Key == "config").Data!.Value.GetRawText());
        Assert.Contains("Mumbai", sections.Single(x => x.Key == "status").Data!.Value.GetRawText());
        Assert.Contains("Connection timed out", sections.Single(x => x.Key == "outages").Data!.Value.GetRawText());
        var perf = sections.Single(x => x.Key == "performance");
        Assert.False(perf.Ok); Assert.Contains("Insufficient scope", perf.Error);                 // one missing report does not stop the others
        Assert.Contains(h.Calls, c => c.RequestUri!.Query.Contains("period=2"));
        Assert.All(h.Calls.Where(c => c.RequestUri!.AbsolutePath.StartsWith("/api")), c => Assert.Equal(HttpMethod.Get, c.Method));   // read-only
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.MonitorDetailAsync("1/../../users", null, default));
    }

    [Fact]
    public async Task Account_overview_lists_outages_groups_maintenance_and_alerts()
    {
        var (svc, h, _) = Make();
        await svc.SaveSettingsAsync(Creds(), default);
        h.Respond = r => r.RequestUri!.AbsolutePath == "/oauth/v2/token" ? (HttpStatusCode.OK, """{"access_token":"t","expires_in":3600}""")
            : r.RequestUri.AbsolutePath == "/api/monitor_groups" ? (HttpStatusCode.OK, """{"data":[{"group_id":"5","display_name":"Prod"}]}""") : (HttpStatusCode.OK, """{"data":[]}""");
        var sections = await svc.AccountOverviewAsync(null, default);
        Assert.Equal(new[] { "outages", "groups", "maintenance", "alerts", "thresholds", "locations", "notifications" }, sections.Select(x => x.Key));
        Assert.All(sections, x => Assert.True(x.Ok));
        Assert.Contains("Prod", sections.Single(x => x.Key == "groups").Data!.Value.GetRawText());
    }

    [Fact]
    public async Task Collects_every_monitor_with_status_and_summary_and_sends_the_documented_headers()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        await svc.SaveSettingsAsync(Creds(), default);
        h.Respond = Fake;
        var rep = await svc.CollectAsync(null, default);

        Assert.Equal(2, rep.Monitors.Count);
        var shop = rep.Monitors.Single(m => m.Id == "1"); var co = rep.Monitors.Single(m => m.Id == "2");
        Assert.Equal("Up", shop.Status); Assert.Equal("Down", co.Status);
        Assert.Equal("Prod", co.Group);
        Assert.Equal(99.95, shop.Availability); Assert.Equal(412.5, shop.ResponseMs);
        Assert.Equal(97.2, co.Availability); Assert.Equal(3, co.Outages); Assert.Equal("40 mins", co.Downtime);
        Assert.Equal(1, rep.Up); Assert.Equal(1, rep.Down);

        var api = h.Calls.First(c => c.RequestUri!.AbsolutePath == "/api/monitors");
        Assert.Equal("Zoho-oauthtoken", api.Headers.Authorization!.Scheme); Assert.Equal("tok123", api.Headers.Authorization.Parameter);
        Assert.Contains("version=2.0", api.Headers.GetValues("Accept").Single());
        Assert.Equal("www.site24x7.eu", api.RequestUri!.Host);                                   // the data center decides the host
        Assert.Contains(h.Calls, c => c.RequestUri!.Host == "accounts.zoho.eu");                 // and the OAuth host
        Assert.Contains("period=1", h.Calls.First(c => c.RequestUri!.AbsolutePath == "/api/reports/summary/1").RequestUri!.Query);
    }

    [Fact]
    public async Task One_failing_summary_is_reported_on_its_row_not_for_the_whole_run()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        await svc.SaveSettingsAsync(Creds(), default);
        h.Respond = r => r.RequestUri!.AbsolutePath == "/api/reports/summary/2" ? (HttpStatusCode.Forbidden, """{"message":"not allowed","code":1100}""") : Fake(r);
        var rep = await svc.CollectAsync(null, default);
        Assert.Null(rep.Monitors.Single(m => m.Id == "1").Error);
        Assert.Contains("1100", rep.Monitors.Single(m => m.Id == "2").Error);
        Assert.Contains("scopes", rep.Monitors.Single(m => m.Id == "2").Error);
    }

    [Fact]
    public async Task Bad_credentials_give_a_readable_message_and_secrets_are_stored_encrypted()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        await svc.SaveSettingsAsync(Creds(), default);
        h.Respond = _ => (HttpStatusCode.OK, """{"error":"invalid_client"}""");
        var (ok, msg) = await svc.TestAsync(default);
        Assert.False(ok); Assert.Contains("invalid_client", msg);

        var row = sp.GetRequiredService<AppDbContext>().Site24x7Settings.Single();
        Assert.DoesNotContain("secret", row.ClientSecretProtected!.Replace("Zoho", ""), StringComparison.Ordinal);
        Assert.NotEqual("refresh", row.RefreshTokenProtected);
        await svc.SaveSettingsAsync(Creds() with { ClientSecret = "", RefreshToken = "" }, default);       // blank keeps the saved secret
        Assert.True(Site24x7Service.IsConfigured(await svc.GetSettingsAsync(default)));
    }

    [Fact]
    public async Task A_stored_snapshot_round_trips_and_exports_csv_and_html()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        await svc.SaveSettingsAsync(Creds(), default);
        h.Respond = Fake;
        var snap = await svc.CollectAndStoreAsync(null, default);
        Assert.True(snap.Ok); Assert.Equal(2, snap.MonitorCount); Assert.Equal(1, snap.DownCount);
        var rep = Site24x7Service.Parse(snap)!;
        var csv = Site24x7Service.ToCsv(rep);
        Assert.StartsWith("Monitor,Type,Group,Status", csv); Assert.Contains("Checkout flow", csv); Assert.Contains("97.2", csv);
        var html = Site24x7Service.ToHtml(rep);
        Assert.Contains("1 down", html.Replace("<b style=\"color:#b91c1c\">", "").Replace("</b>", ""));
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void Status_codes_and_periods_follow_the_documentation()
    {
        Assert.Equal("Down", Site24x7Service.StatusName("0")); Assert.Equal("Up", Site24x7Service.StatusName("1")); Assert.Equal("Trouble", Site24x7Service.StatusName("2"));
        Assert.Equal("Maintenance", Site24x7Service.StatusName("7")); Assert.Equal("Unknown", Site24x7Service.StatusName("wat"));
        Assert.Equal("Last 24 hours", Periods.Label(1)); Assert.Equal("Last 30 days", Periods.Label(5));
        Assert.Equal("https://accounts.zoho.in", DataCenter.Find("in").AccountsRoot);
    }
}
