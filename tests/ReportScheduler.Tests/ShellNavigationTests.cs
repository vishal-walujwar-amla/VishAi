using System.Security.Claims;
using ReportScheduler.Pages;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>The application shell: left menu, breadcrumbs and permission-aware visibility that matches what the server enforces.</summary>
public class ShellNavigationTests
{
    private static ClaimsPrincipal Who(string role, string? perms = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "u"), new(ClaimTypes.Role, role), new("uid", "7") };
        if (perms is not null) { claims.Add(new Claim("kind", "custom")); claims.Add(new Claim("perm", perms)); }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies"));
    }

    /// <summary>The middleware's decision for a GET (Program.cs): administrators pass, the others go through ViewerAccess / RoleAccess.</summary>
    private static bool ServerAllows(ClaimsPrincipal u, string url)
    {
        if (u.IsInRole(Roles.Admin)) return true;
        if (url.StartsWith("/hangfire")) return false;
        if (u.FindFirst("kind")?.Value == "custom") return RoleAccess.IsAllowed(Permissions.Split(u.FindFirst("perm")?.Value), "GET", url);
        return u.IsInRole(Roles.Operator) ? ViewerAccess.IsAllowedForOperator("GET", url) : ViewerAccess.IsAllowed("GET", url);
    }

    public static IEnumerable<object[]> People() => new[]
    {
        new object[] { Roles.Admin, null! }, new object[] { Roles.Operator, null! }, new object[] { Roles.Viewer, null! },
        new object[] { "Report author", "view.reports,reports.manage" }, new object[] { "Night shift", "view.monitor,view.dba,dba.operate" }, new object[] { "Empty role", "" },
    };

    [Theory]
    [MemberData(nameof(People))]
    public void Every_visible_menu_entry_opens_and_the_menu_has_no_duplicates_or_empty_groups(string role, string? perms)
    {
        var u = Who(role, perms);
        var side = NavCatalog.SidebarFor(u).ToList();
        foreach (var g in side)
        {
            Assert.NotEmpty(g);
            foreach (var t in g) Assert.True(ServerAllows(u, t.Url), $"{role}: the menu shows '{t.Title}' ({t.Url}) but the server refuses it");
        }
        var urls = side.SelectMany(g => g).Select(t => t.Url).ToList();
        Assert.Equal(urls.Count, urls.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain("/Dashboard", urls);                                   // the dashboard is the separate first entry
        Assert.DoesNotContain("/Account", urls);                                     // offered in the header (profile, change password)
        Assert.Equal(side.Select(g => g.Key), side.Select(g => g.Key).OrderBy(k => Array.IndexOf(NavCatalog.GroupOrder, k)));
    }

    [Fact]
    public void Administrators_get_administration_and_settings_viewers_get_neither_admin_page()
    {
        var admin = NavCatalog.SidebarFor(Who(Roles.Admin)).ToDictionary(g => g.Key, g => g.Select(t => t.Url).ToList());
        Assert.Contains("/Admin/Users", admin[NavCatalog.Administer]); Assert.Contains("/Admin/Roles", admin[NavCatalog.Administer]);
        Assert.Contains("/Configure", admin[NavCatalog.Settings]); Assert.Contains("/Monitor/Settings", admin[NavCatalog.Settings]);
        var viewer = NavCatalog.SidebarFor(Who(Roles.Viewer)).SelectMany(g => g).Select(t => t.Url).ToList();
        Assert.DoesNotContain(viewer, u => u.StartsWith("/Admin")); Assert.DoesNotContain("/hangfire", viewer); Assert.DoesNotContain("/Configure", viewer);
        Assert.False(NavCatalog.SidebarFor(Who(Roles.Viewer)).Any(g => g.Key == NavCatalog.Administer));
    }

    [Fact]
    public void A_custom_role_sees_only_its_modules()
    {
        var urls = NavCatalog.SidebarFor(Who("Report author", "view.reports,reports.manage")).SelectMany(g => g).Select(t => t.Url).ToList();
        Assert.Contains("/Reports", urls); Assert.Contains("/Reports/Edit", urls);
        Assert.DoesNotContain("/Monitor", urls); Assert.DoesNotContain("/Backups", urls); Assert.DoesNotContain("/Dba", urls);
    }

    [Theory]
    [InlineData("/Dashboard", "Dashboard")]
    [InlineData("/Monitor", "Command center")]
    [InlineData("/Monitor/Index", "Command center")]
    [InlineData("/Monitor/Instance", "Command center")]
    [InlineData("/Monitor/Databases", "Database health")]
    [InlineData("/Reports/Edit/12", "New report")]
    [InlineData("/Dba/Incident", "DBA Intelligence")]
    [InlineData("/Dba/Incidents", "DBA incidents")]
    [InlineData("/Admin/Users", "Users & roles")]
    [InlineData("/backups/settings", "Backup settings")]
    public void Every_page_finds_its_menu_entry_for_highlighting_and_breadcrumbs(string path, string tile)
    {
        var at = NavCatalog.Locate(path);
        Assert.NotNull(at); Assert.Equal(tile, at!.Tile.Title);
        Assert.True(NavCatalog.IsCurrent(at.Tile, path));
    }

    [Fact]
    public void Unknown_pages_have_no_menu_entry() { Assert.Null(NavCatalog.Locate("/Login")); Assert.Null(NavCatalog.Locate("/nothing")); Assert.Null(NavCatalog.Locate("")); }

    [Fact]
    public void Every_group_has_an_icon_and_a_description() =>
        Assert.All(NavCatalog.GroupOrder, g => { Assert.True(NavCatalog.GroupIcon.ContainsKey(g), g); Assert.True(NavCatalog.GroupBlurb.ContainsKey(g), g); });
}

public class NavigationMapDocTests
{
    private static string DocPath() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "NAVIGATION-MAP.md"));

    [Fact]
    public void Navigation_map_document_matches_the_code()
    {
        var expected = NavCatalog.ToMarkdown();
        if (Environment.GetEnvironmentVariable("VISHAI_WRITE_DOCS") == "1") File.WriteAllText(DocPath(), expected);
        Assert.True(File.Exists(DocPath()), "docs/NAVIGATION-MAP.md is missing: run the tests once with VISHAI_WRITE_DOCS=1");
        Assert.Equal(expected.ReplaceLineEndings("\n"), File.ReadAllText(DocPath()).ReplaceLineEndings("\n"));
    }
}
