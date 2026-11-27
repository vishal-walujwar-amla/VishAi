using System.Security.Claims;
using ReportScheduler.Pages;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Signing in again after a session ended returns to the same page (only safe local pages), and the alert drawer's button rules match the server.</summary>
public class SessionAndAlertDrawerTests
{
    private static ClaimsPrincipal Who(string role, string? perms = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "u"), new(ClaimTypes.Role, role), new("uid", "7") };
        if (perms is not null) { claims.Add(new Claim("kind", "custom")); claims.Add(new Claim("perm", perms)); }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies"));
    }

    [Theory]
    [InlineData("/Storage/Explorer?account=3&container=db-backups", "/Storage/Explorer?account=3&container=db-backups")]
    [InlineData("/Monitor/Instance?id=4&tab=alerts", "/Monitor/Instance?id=4&tab=alerts")]
    [InlineData("/Reports#history", "/Reports#history")]
    [InlineData(null, "/Dashboard")]
    [InlineData("", "/Dashboard")]
    [InlineData("/", "/Dashboard")]
    [InlineData("https://evil.example/x", "/Dashboard")]
    [InlineData("//evil.example/x", "/Dashboard")]
    [InlineData("/\\evil.example", "/Dashboard")]
    [InlineData("/%2fevil.example", "/Dashboard")]
    [InlineData("javascript:alert(1)", "/Dashboard")]
    [InlineData("http:evil.example", "/Dashboard")]
    [InlineData("/Monitor/../Admin/Users", "/Dashboard")]
    [InlineData("/Login?ReturnUrl=/x", "/Dashboard")]
    [InlineData("/Logout", "/Dashboard")]
    [InlineData("/api/monitor/alerts", "/Dashboard")]
    [InlineData("/Account/SetPassword?token=abc", "/Dashboard")]
    [InlineData("/Monitor\r\nSet-Cookie: x=1", "/Dashboard")]
    [InlineData("/Monitor x", "/Dashboard")]
    public void An_administrator_returns_only_to_a_local_page(string? url, string expected) =>
        Assert.Equal(expected, LoginReturn.Pick(url, Who(Roles.Admin)));

    [Fact]
    public void A_page_the_role_cannot_open_falls_back_to_the_dashboard()
    {
        Assert.Equal("/Dashboard", LoginReturn.Pick("/Storage", Who(Roles.Viewer)));          // the storage center is denied to viewers
        Assert.Equal("/Dashboard", LoginReturn.Pick("/Admin/Users", Who(Roles.Operator)));
        Assert.Equal("/Dashboard", LoginReturn.Pick("/Monitor/Alerts", Who("Reports only", "view.reports")));
        Assert.Equal("/Reports", LoginReturn.Pick("/Reports", Who("Reports only", "view.reports")));
        Assert.Equal("/Monitor/Alerts", LoginReturn.Pick("/Monitor/Alerts", Who(Roles.Viewer)));
        Assert.Equal("/Dashboard", LoginReturn.Pick("/Storage", null));
    }

    [Fact]
    public void Drawer_buttons_follow_the_same_rules_as_the_server()
    {
        Assert.True(NavCatalog.CanCall(Who(Roles.Admin), "POST", "/api/monitor/alerts/ack"));
        // Viewers read alerts but cannot acknowledge, clear or fix them.
        Assert.True(NavCatalog.CanCall(Who(Roles.Viewer), "GET", "/api/monitor/alerts"));
        Assert.False(NavCatalog.CanCall(Who(Roles.Viewer), "POST", "/api/monitor/alerts/ack"));
        Assert.False(NavCatalog.CanCall(Who(Roles.Viewer), "GET", "/api/monitor/fix/1"));
        // A custom role with only "view monitoring" sees, but needs the alert permission to acknowledge.
        Assert.True(NavCatalog.CanCall(Who("Watchers", "view.monitor"), "GET", "/api/monitor/alerts"));
        Assert.False(NavCatalog.CanCall(Who("Watchers", "view.monitor"), "POST", "/api/monitor/alerts/ack"));
        Assert.True(NavCatalog.CanCall(Who("Alerters", "view.monitor,monitor.alerts"), "POST", "/api/monitor/alerts/ack"));
        Assert.False(NavCatalog.CanCall(Who("Reports only", "view.reports"), "GET", "/api/monitor/alerts"));
        Assert.False(NavCatalog.CanCall(null, "GET", "/api/monitor/alerts"));
    }
}
