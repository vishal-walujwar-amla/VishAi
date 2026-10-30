using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Site24x7;
using Xunit;

namespace ReportScheduler.Tests;

public class Site24x7ConnectTests
{
    private const string Id = "1000.ABCDEFGHIJKLMNOPQRSTUV", Secret = "0123456789abcdef0123456789abcdef01234567";

    private sealed class Handler : HttpMessageHandler
    {
        public List<(string Host, string Path, string Body)> Calls { get; } = new();
        public Func<string, string, string, (HttpStatusCode, string)> Respond { get; set; } = (_, _, _) => (HttpStatusCode.OK, "{}");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            Calls.Add((r.RequestUri!.Host, r.RequestUri.AbsolutePath, body));
            var (code, text) = Respond(r.RequestUri.Host, r.RequestUri.AbsolutePath, body);
            return new HttpResponseMessage(code) { Content = new StringContent(text) };
        }
    }
    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, false); }

    private static (Site24x7Service Svc, Handler H, ServiceProvider Sp) Make()
    {
        var store = Guid.NewGuid().ToString();   // one store for every context (a Guid inside the lambda would make a new database each time)
        var sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(store)).BuildServiceProvider();
        var h = new Handler();
        return (new Site24x7Service(new Factory(h), sp.GetRequiredService<IServiceScopeFactory>(), new ConnectionProtector(new EphemeralDataProtectionProvider())), h, sp);
    }

    private static (HttpStatusCode, string) Ok(string host, string path, string body, string goodHost = "accounts.zoho.eu", string refresh = "1000.refresh", string? code = "1000.onetimecode")
    {
        if (path == "/oauth/v2/token")
        {
            if (host != goodHost) return (HttpStatusCode.OK, """{"error":"invalid_client"}""");
            if (body.Contains("grant_type=refresh_token")) return body.Contains("refresh_token=" + refresh) ? (HttpStatusCode.OK, """{"access_token":"AT1","expires_in":3600}""") : (HttpStatusCode.OK, """{"error":"invalid_code"}""");
            if (body.Contains("grant_type=authorization_code")) return code is not null && body.Contains("code=" + code) ? (HttpStatusCode.OK, """{"access_token":"AT2","refresh_token":"1000.newrefresh","expires_in":3600}""") : (HttpStatusCode.OK, """{"error":"invalid_code"}""");
        }
        if (path == "/api/monitors") return (HttpStatusCode.OK, """{"data":[{"monitor_id":"1","display_name":"A"},{"monitor_id":"2","display_name":"B"}]}""");
        return (HttpStatusCode.NotFound, "{}");
    }

    [Fact]
    public async Task A_refresh_token_on_a_data_center_the_person_did_not_pick_is_found_and_saved()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        h.Respond = (host, path, body) => Ok(host, path, body);
        var r = await svc.ConnectAsync("us", Id, Secret, "1000.refresh", default);
        Assert.True(r.Ok, r.Message); Assert.Equal("eu", r.DataCenter); Assert.Equal(2, r.Monitors);
        Assert.Contains(r.Steps, s => s.Title.Contains("not United States") || s.Title.Contains("Europe"));
        var saved = await svc.GetSettingsAsync(default);
        Assert.Equal("eu", saved.DataCenter); Assert.True(Site24x7Service.IsConfigured(saved));
        Assert.NotEqual("1000.refresh", saved.RefreshTokenProtected);                       // encrypted
    }

    [Fact]
    public async Task A_one_time_code_is_exchanged_for_a_refresh_token_which_is_what_gets_stored()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        h.Respond = (host, path, body) => Ok(host, path, body);
        var r = await svc.ConnectAsync("auto", Id, Secret, "1000.onetimecode", default);
        Assert.True(r.Ok, r.Message); Assert.Contains(r.Steps, s => s.Title.Contains("exchanged"));
        Assert.Contains(h.Calls, c => c.Body.Contains("grant_type=authorization_code") && c.Body.Contains("code=1000.onetimecode"));
        // the stored refresh token must be the one Zoho returned, and it must really work for the collector
        h.Respond = (host, path, body) => Ok(host, path, body, refresh: "1000.newrefresh");
        var (ok, msg) = await svc.TestAsync(default);
        Assert.True(ok, msg);
    }

    [Fact]
    public async Task Quotes_spaces_and_a_pasted_header_prefix_are_tolerated()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        h.Respond = (host, path, body) => Ok(host, path, body);
        var r = await svc.ConnectAsync("eu", "  \"" + Id + "\"  ", " " + Secret + "\n", "Zoho-oauthtoken  1000.\n onetimecode ", default);
        Assert.True(r.Ok, r.Message);
    }

    [Fact]
    public async Task Client_id_and_secret_the_wrong_way_round_are_fixed_and_explained()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        h.Respond = (host, path, body) => Ok(host, path, body);
        var r = await svc.ConnectAsync("eu", Secret, Id, "1000.onetimecode", default);
        Assert.True(r.Ok, r.Message); Assert.Contains(r.Steps, s => s.Title.Contains("wrong way round"));
        Assert.Equal(Id, (await svc.GetSettingsAsync(default)).ClientId);
    }

    [Fact]
    public async Task An_expired_or_used_code_says_so_in_plain_words_and_saves_nothing()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        h.Respond = (host, path, body) => Ok(host, path, body);
        var r = await svc.ConnectAsync("eu", Id, Secret, "1000.stalecode", default);
        Assert.False(r.Ok); Assert.Contains("ONCE", r.Message); Assert.Contains("Generate Code", r.Message);
        Assert.Contains(r.Steps, s => s.Ok && s.Title.Contains("valid on"));              // the id and secret were fine: only the code is the problem
        Assert.False(Site24x7Service.IsConfigured(await svc.GetSettingsAsync(default)));
    }

    [Fact]
    public async Task A_wrong_client_id_or_secret_is_tried_everywhere_then_reported_clearly()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        h.Respond = (_, path, _) => path == "/oauth/v2/token" ? (HttpStatusCode.OK, """{"error":"invalid_client"}""") : (HttpStatusCode.NotFound, "{}");
        var r = await svc.ConnectAsync("auto", Id, "wrongsecret", "1000.whatever", default);
        Assert.False(r.Ok); Assert.Contains("Client ID and Secret", r.Message);
        Assert.Equal(DataCenter.All.Length, h.Calls.Select(c => c.Host).Distinct().Count());   // every data center was tried
        Assert.False(Site24x7Service.IsConfigured(await svc.GetSettingsAsync(default)));
    }

    [Fact]
    public async Task A_token_without_the_scopes_is_refused_with_the_exact_scopes_to_ask_for_and_is_not_saved()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        h.Respond = (host, path, body) => path == "/api/monitors" ? (HttpStatusCode.Forbidden, """{"code":1100,"message":"You are not authorized to perform this operation"}""") : Ok(host, path, body);
        var r = await svc.ConnectAsync("eu", Id, Secret, "1000.onetimecode", default);
        Assert.False(r.Ok); Assert.Contains("Site24x7.Reports.Read", r.Message); Assert.Contains("scopes", r.Message);
        Assert.False(Site24x7Service.IsConfigured(await svc.GetSettingsAsync(default)));
    }

    [Fact]
    public async Task Empty_boxes_are_refused_before_any_call_and_a_network_failure_is_explained()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        var r = await svc.ConnectAsync("eu", Id, "", "x", default);
        Assert.False(r.Ok); Assert.Empty(h.Calls);
        h.Respond = (_, _, _) => throw new HttpRequestException("no route to host");
        var n = await svc.ConnectAsync("eu", Id, Secret, "1000.x", default);
        Assert.False(n.Ok); Assert.Contains("internet access", n.Message);
    }

    [Fact]
    public async Task Disconnect_removes_the_login_but_keeps_the_schedule_choices()
    {
        var (svc, h, sp) = Make(); using var _ = sp;
        h.Respond = (host, path, body) => Ok(host, path, body);
        await svc.ConnectAsync("eu", Id, Secret, "1000.onetimecode", default);
        await svc.DisconnectAsync(default);
        var s = await svc.GetSettingsAsync(default);
        Assert.False(Site24x7Service.IsConfigured(s)); Assert.Null(s.ClientId); Assert.False(s.Enabled);
    }

    [Fact]
    public void The_console_address_follows_the_data_center()
    {
        Assert.Equal("https://api-console.zoho.com", Site24x7Service.ConsoleUrl("us"));
        Assert.Equal("https://api-console.zoho.eu", Site24x7Service.ConsoleUrl("eu"));
        Assert.Equal("https://api-console.zoho.in", Site24x7Service.ConsoleUrl("in"));
        Assert.Equal("https://api-console.zoho.com.au", Site24x7Service.ConsoleUrl("au"));
    }
}
