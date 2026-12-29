using System.Security.Claims;
using ReportScheduler.Pages;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Traffic;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

public sealed class ServerGroupsTests
{
    private static ClaimsPrincipal Who(string role, string? perms = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "u"), new(ClaimTypes.Role, role), new("uid", "7") };
        if (perms is not null) { claims.Add(new Claim("kind", "custom")); claims.Add(new Claim("perm", perms)); }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies"));
    }

    [Theory]
    [InlineData("  Production  ", "Production")]
    [InlineData("Prod   EU", "Prod EU")]
    [InlineData("", null)]
    [InlineData("other", null)]   // "Other" is the no-group bucket
    public void Group_names_are_tidied(string input, string? expected)
    {
        var (v, err) = ServerGroupsApi.CleanGroup(input);
        Assert.Null(err);
        Assert.Equal(expected, v);
    }

    [Theory]
    [InlineData("<script>")]
    [InlineData("a\u0001b")]
    public void Bad_group_names_are_refused(string input) => Assert.NotNull(ServerGroupsApi.CleanGroup(input).Error);

    [Fact]
    public void Long_group_names_are_refused() => Assert.NotNull(ServerGroupsApi.CleanGroup(new string('x', 51)).Error);

    [Fact]
    public void Network_names_follow_the_form_rule()
    {
        Assert.Equal(("EST", (string?)null), ServerGroupsApi.CleanZone(" EST "));
        Assert.Equal(((string?)null, (string?)null), ServerGroupsApi.CleanZone(""));
        Assert.NotNull(ServerGroupsApi.CleanZone("EST;DROP").Error);
    }

    [Fact]
    public void Only_administrators_and_monitor_settings_may_move_servers()
    {
        Assert.True(TrafficRights.CanEdit(Who(Roles.Admin)));
        Assert.True(TrafficRights.CanEdit(Who("Custom", "view.monitor,monitor.settings")));
        Assert.False(TrafficRights.CanEdit(Who("Custom", "view.monitor")));
        Assert.False(TrafficRights.CanEdit(Who(Roles.Viewer)));
        Assert.False(TrafficRights.CanEdit(Who(Roles.Operator)));

        Assert.True(NavCatalog.CanCall(Who(Roles.Admin), "POST", "/api/monitor/servers/move"));
        Assert.False(NavCatalog.CanCall(Who(Roles.Viewer), "POST", "/api/monitor/servers/move"));
        Assert.False(NavCatalog.CanCall(Who(Roles.Viewer), "POST", "/api/monitor/groups/rename"));
        Assert.True(NavCatalog.CanCall(Who("Custom", "view.monitor,monitor.settings"), "POST", "/api/monitor/servers/move"));
        Assert.False(NavCatalog.CanCall(Who("Custom", "view.monitor"), "POST", "/api/monitor/servers/move"));
    }
}
