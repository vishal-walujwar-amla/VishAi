using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

public class LoginThrottleHardeningTests
{
    [Fact]
    public void Clear_forgets_every_lock_and_failure()
    {
        var t = new LoginThrottle();
        for (var i = 0; i < 5; i++) t.RecordFailure("a|admin");
        Assert.NotNull(t.RemainingLockout("a|admin"));
        Assert.Equal(1, t.Clear());
        Assert.Null(t.RemainingLockout("a|admin"));
        Assert.Equal(0, t.Clear());
    }

    [Fact]
    public void One_user_name_locks_at_five_but_the_whole_address_only_at_the_higher_limit()
    {
        var t = new LoginThrottle();
        for (var i = 0; i < 6; i++) { t.RecordFailure("1.2.3.4|nobody"); t.RecordFailure("1.2.3.4", 25); }
        Assert.NotNull(t.RemainingLockout("1.2.3.4|nobody"));       // that guess target is locked
        Assert.Null(t.RemainingLockout("1.2.3.4|admin"));            // the real administrator is not
        Assert.Null(t.RemainingLockout("1.2.3.4"));                  // and the address itself is still allowed (6 of 25)
        for (var i = 0; i < 25; i++) t.RecordFailure("1.2.3.4", 25);
        Assert.NotNull(t.RemainingLockout("1.2.3.4"));                // a guesser rotating names is stopped by the address limit
    }

    [Fact]
    public void A_success_clears_the_user_but_not_a_stranger()
    {
        var t = new LoginThrottle();
        for (var i = 0; i < 4; i++) { t.RecordFailure("ip|admin"); t.RecordFailure("ip|other"); }
        t.RecordSuccess("ip|admin"); t.RecordFailure("ip|admin"); t.RecordFailure("ip|other");
        Assert.Null(t.RemainingLockout("ip|admin")); Assert.NotNull(t.RemainingLockout("ip|other"));
    }
}

public class ResetLinkHostTests
{
    private static AccountLinks Links(params (string, string?)[] cfg) => new(null!, null!, new MemoryCache(new MemoryCacheOptions()), new ConfigurationBuilder().AddInMemoryCollection(cfg.ToDictionary(x => x.Item1, x => x.Item2)).Build());
    private static HttpRequest Req(string host, string scheme = "https") { var c = new DefaultHttpContext(); c.Request.Scheme = scheme; c.Request.Host = new HostString(host); return c.Request; }

    [Fact]
    public void An_attacker_chosen_host_header_is_never_put_into_an_e_mailed_link()
    {
        Assert.Null(Links().BaseUrl(Req("evil.example")));
        Assert.Null(Links(("AllowedHosts", "*")).BaseUrl(Req("evil.example")));
        Assert.Null(Links(("AllowedHosts", "*.example.com")).BaseUrl(Req("evil.example.com")));
        Assert.Null(Links(("AllowedHosts", "vishai.corp.com")).BaseUrl(Req("evil.example")));
    }

    [Fact]
    public void The_configured_public_address_wins_and_local_and_listed_hosts_are_allowed()
    {
        Assert.Equal("https://vishai.corp.com", Links(("App:PublicBaseUrl", "https://vishai.corp.com/")).BaseUrl(Req("evil.example")));
        Assert.Equal("https://vishai.corp.com/app", Links(("App:PublicBaseUrl", "https://vishai.corp.com/app/")).BaseUrl(Req("evil.example")));
        Assert.Equal("https://localhost:7180", Links().BaseUrl(Req("localhost:7180")));
        Assert.Equal("https://vishai.corp.com", Links(("AllowedHosts", "vishai.corp.com;other.corp.com")).BaseUrl(Req("vishai.corp.com")));
        Assert.Null(Links(("App:PublicBaseUrl", "javascript:alert(1)")).BaseUrl(Req("evil.example")));
    }

    [Fact]
    public async Task Without_a_safe_address_nothing_is_sent_and_the_admin_is_told_why()
    {
        var l = Links();
        var (sent, link, err) = await l.SendAsync(new AppUser { Id = 1, UserName = "u", Email = "u@x.test" }, "reset", null, "admin", default);
        Assert.False(sent); Assert.Equal("", link); Assert.Contains("App:PublicBaseUrl", err);
        await l.RequestResetAsync("u", null, default);        // silently does nothing (the page answers the same either way)
    }
}

public class AnthropicWorkspaceHeaderTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Last = r; return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"content":[{"type":"text","text":"ok"}]}""") }); }
    }
    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, false); }

    [Fact]
    public async Task The_workspace_id_is_sent_as_the_anthropic_workspace_id_header_only_when_set()
    {
        var h = new Capture();
        var with = new ReportScheduler.Services.Monitoring.Ai.ClaudeClient(new Factory(h), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Ai:WorkspaceId"] = " wrkspc_01ABC " }).Build());
        await with.CompleteAsync("k", "m", "s", "u", 10, default);
        Assert.Equal("wrkspc_01ABC", h.Last!.Headers.GetValues("anthropic-workspace-id").Single());
        Assert.Equal("k", h.Last.Headers.GetValues("x-api-key").Single());

        var without = new ReportScheduler.Services.Monitoring.Ai.ClaudeClient(new Factory(h), new ConfigurationBuilder().Build());
        await without.CompleteAsync("k", "m", "s", "u", 10, default);
        Assert.False(h.Last!.Headers.Contains("anthropic-workspace-id"));
    }

    [Fact]
    public void The_not_scoped_to_a_workspace_error_tells_the_person_what_to_do()
    {
        var text = ReportScheduler.Services.Monitoring.Ai.ClaudeClient.WithHint("This API key is not scoped to a workspace, so this request must include the anthropic-workspace-id header with the ID of the workspace to use.");
        Assert.Contains("Workspace ID", text); Assert.Contains("wrkspc_", text);
        Assert.Equal("Rate limited", ReportScheduler.Services.Monitoring.Ai.ClaudeClient.WithHint("Rate limited"));
    }
}

/// <summary>Nothing this app sends or links to may travel over plain http (only this machine is exempt), and SQL/SMTP must use TLS.</summary>
public class TransportSecurityTests
{
    [Theory]
    [InlineData("https://api.anthropic.com", true)] [InlineData("http://127.0.0.1:5199", true)] [InlineData("http://localhost:7180", true)] [InlineData("http://[::1]/", true)]
    [InlineData("http://api.anthropic.com", false)] [InlineData("http://10.0.0.5", false)] [InlineData("ftp://x.example", false)] [InlineData("javascript:alert(1)", false)] [InlineData("", false)] [InlineData(null, false)]
    public void Only_https_or_this_machine_is_allowed(string? url, bool ok) => Assert.Equal(ok, SecureUrl.IsAllowed(url, out _));

    [Fact]
    public void Ai_base_url_over_plain_http_is_refused_before_the_key_is_sent()
    {
        var h = new Counting();
        var client = new ReportScheduler.Services.Monitoring.Ai.ClaudeClient(new F(h), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Ai:BaseUrl"] = "http://proxy.example.com" }).Build());
        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => client.CompleteAsync("sk-test", "m", "s", "u", 10, CancellationToken.None)).Result;
        Assert.Contains("https", ex.Message); Assert.Equal(0, h.Calls);
    }
    private sealed class Counting : HttpMessageHandler { public int Calls; protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Calls++; return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)); } }
    private sealed class F(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, false); }

    [Fact]
    public void Public_base_url_over_http_is_never_put_in_an_email()
    {
        var links = new AccountLinks(null!, null!, new MemoryCache(new MemoryCacheOptions()), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:PublicBaseUrl"] = "http://vishai.corp.com" }).Build());
        var ctx = new DefaultHttpContext(); ctx.Request.Scheme = "http"; ctx.Request.Host = new HostString("evil.example");
        Assert.Null(links.BaseUrl(ctx.Request));
        Assert.Equal("", SecureUrl.OrEmpty("http://vishai.corp.com"));
        Assert.Equal("https://vishai.corp.com", SecureUrl.OrEmpty("https://vishai.corp.com"));
    }

    [Theory]
    [InlineData("Auto", 587, MailKit.Security.SecureSocketOptions.StartTls)] [InlineData("Auto", 25, MailKit.Security.SecureSocketOptions.StartTls)]
    [InlineData("Auto", 465, MailKit.Security.SecureSocketOptions.SslOnConnect)] [InlineData(null, 587, MailKit.Security.SecureSocketOptions.StartTls)]
    [InlineData("StartTls", 465, MailKit.Security.SecureSocketOptions.SslOnConnect)] [InlineData("SslOnConnect", 587, MailKit.Security.SecureSocketOptions.StartTls)]
    public void Smtp_never_falls_back_to_clear_text(string? mode, int port, MailKit.Security.SecureSocketOptions expected) => Assert.Equal(expected, EmailSender.ResolveSecurity(mode, port));

    [Theory]
    [InlineData("Server=sql01.corp.com;Database=Shop;User ID=u;Password=p;Encrypt=False", false)]
    [InlineData("Server=sql01.corp.com;Database=Shop;User ID=u;Password=p;Encrypt=True;TrustServerCertificate=True", true)]
    [InlineData("Server=x.database.windows.net;Database=Shop;User ID=u;Password=p;Encrypt=Strict", true)]
    [InlineData("Server=(localdb)\\MSSQLLocalDB;Database=Shop;Integrated Security=True;Encrypt=False", true)]
    [InlineData("Server=.;Database=Shop;Integrated Security=True;Encrypt=False", true)]
    [InlineData("Server=tcp:127.0.0.1,1433;Database=Shop;User ID=u;Password=p;Encrypt=False", true)]
    public void Network_sql_connections_must_be_encrypted(string cs, bool ok)
    {
        if (ok) ConnectionProtector.Validate(cs);
        else Assert.Contains("Encryption is required", Assert.Throws<ArgumentException>(() => ConnectionProtector.Validate(cs)).Message);
    }

    [Fact]
    public void Migration_connection_without_encryption_is_refused_for_a_network_server()
    {
        var spec = new ReportScheduler.Services.Migration.ConnectionSpec { Host = "sql01.corp.com", Database = "Shop", Auth = "sql", User = "u", Password = "p", Encrypt = false };
        Assert.Contains("Encryption is required", spec.Build(true).Error);
        spec.Encrypt = true; Assert.Null(spec.Build(true).Error);
        Assert.Null(new ReportScheduler.Services.Migration.ConnectionSpec { Host = "127.0.0.1", Database = "Shop", Auth = "windows", Encrypt = false }.Build(true).Error);
    }

    [Fact]
    public void Toolkit_links_must_be_https()
    {
        Assert.True(ReportScheduler.Services.Toolkit.ToolkitImporter.IsHttpsUrl("https://learn.microsoft.com/sql"));
        Assert.False(ReportScheduler.Services.Toolkit.ToolkitImporter.IsHttpsUrl("http://learn.microsoft.com/sql"));
    }
}
