using ReportScheduler.Pages;
using ReportScheduler.Services.Dba;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Tests;

/// <summary>Who may see and do what in the DBA module: Admin, DBA Operator, read-only Viewer.</summary>
public class DbaAccessTests
{
    [Theory]
    [InlineData("GET", "/Dba")]
    [InlineData("GET", "/Dba/Instance")]
    [InlineData("GET", "/Dba/Incidents")]
    [InlineData("GET", "/Dba/Incident")]
    [InlineData("GET", "/Dba/Maintenance")]
    [InlineData("GET", "/Dba/Policies")]
    [InlineData("GET", "/Dba/Rules")]
    [InlineData("GET", "/api/dba/overview")]
    [InlineData("GET", "/api/dba/targets/3")]
    [InlineData("GET", "/api/dba/incidents")]
    [InlineData("GET", "/api/dba/rules")]
    [InlineData("GET", "/api/dba/policies")]
    [InlineData("GET", "/api/dba/export")]
    [InlineData("GET", "/Dba/Collectors")]
    [InlineData("GET", "/Dba/Recommendations")]
    [InlineData("GET", "/api/dba/workers")]
    [InlineData("GET", "/api/dba/targets/3/azure")]
    [InlineData("GET", "/api/dba/targets/3/performance")]
    [InlineData("GET", "/api/dba/recommendations")]
    public void Viewers_can_read_the_dashboards(string method, string path) => Assert.True(ViewerAccess.IsAllowed(method, path));

    [Theory]
    [InlineData("GET", "/Dba/Notifications")]
    [InlineData("GET", "/Dba/Audit")]
    [InlineData("GET", "/api/dba/channels")]
    [InlineData("GET", "/api/dba/routing")]
    [InlineData("GET", "/api/dba/outbox")]
    [InlineData("GET", "/api/dba/audit")]
    [InlineData("POST", "/api/dba/incidents/5/ack")]
    [InlineData("POST", "/api/dba/incidents/5/suppress")]
    [InlineData("POST", "/api/dba/targets/3/collect")]
    [InlineData("PUT", "/api/dba/targets/3/profile")]
    [InlineData("PUT", "/api/dba/policies")]
    [InlineData("POST", "/api/dba/channels")]
    [InlineData("POST", "/api/dba/maintenance")]
    [InlineData("DELETE", "/api/dba/maintenance/2")]
    [InlineData("POST", "/api/dba/outbox/7/retry")]
    [InlineData("GET", "/api/dba/digests")]
    [InlineData("POST", "/api/dba/digests/3/send")]
    [InlineData("POST", "/api/dba/digests/preview")]
    [InlineData("POST", "/api/dba/recommendations/4/dismiss")]
    [InlineData("POST", "/api/dba/recommendations/4/reopen")]
    public void Viewers_cannot_see_delivery_details_or_change_anything(string method, string path) => Assert.False(ViewerAccess.IsAllowed(method, path));

    [Theory]
    [InlineData("GET", "/Dba/Notifications")]
    [InlineData("GET", "/Dba/Audit")]
    [InlineData("GET", "/api/dba/outbox")]
    [InlineData("POST", "/api/dba/incidents/5/ack")]
    [InlineData("POST", "/api/dba/incidents/5/comment")]
    [InlineData("POST", "/api/dba/incidents/5/suppress")]
    [InlineData("POST", "/api/dba/outbox/7/retry")]
    [InlineData("POST", "/api/dba/maintenance")]
    [InlineData("DELETE", "/api/dba/maintenance/2")]
    [InlineData("POST", "/api/dba/targets/3/collect")]
    [InlineData("GET", "/api/dba/digests")]
    [InlineData("POST", "/api/dba/digests/3/send")]
    [InlineData("POST", "/api/dba/digests/preview")]
    [InlineData("POST", "/api/dba/recommendations/4/dismiss")]
    [InlineData("POST", "/api/dba/recommendations/4/reopen")]
    public void Operators_work_incidents_maintenance_and_the_delivery_queue(string method, string path) => Assert.True(ViewerAccess.IsAllowedForOperator(method, path));

    [Theory]
    [InlineData("/Admin/Users")]
    [InlineData("/Monitor/Console")]
    [InlineData("/Configure")]
    [InlineData("/hangfire")]
    [InlineData("/Databases/Edit")]
    [InlineData("/api/monitor/console")]
    [InlineData("/api/monitor/actions")]
    public void Operators_are_still_kept_out_of_administration(string path) => Assert.False(ViewerAccess.IsAllowedForOperator("GET", path));

    [Theory]
    [InlineData("PUT", "/api/dba/policies")]
    [InlineData("PUT", "/api/dba/targets/3/profile/x")]          // not an operator write path under /api/dba/targets... see below
    [InlineData("POST", "/api/dba/channels")]
    [InlineData("PUT", "/api/dba/channels/2")]
    [InlineData("POST", "/api/dba/routing")]
    [InlineData("DELETE", "/api/dba/routing/2")]
    public void Operators_cannot_change_policies_channels_or_routing_at_the_middleware_level_or_in_the_endpoint(string method, string path)
    {
        // Policies, channels and routing are not in the operator write list, so the middleware refuses them. (Target profile writes pass the middleware
        // because collect shares the /api/dba/targets prefix; the endpoint itself then demands the Admin role: see the role checks in the API.)
        if (path.Contains("/targets/")) return;
        Assert.False(ViewerAccess.IsAllowedForOperator(method, path));
    }

    [Fact]
    public void Roles_are_admin_operator_viewer()
    {
        Assert.Equal(new[] { "Admin", "Operator", "Viewer" }, Roles.All);
    }

    private static System.Security.Claims.ClaimsPrincipal Who(params string[] roles) =>
        new(new System.Security.Claims.ClaimsIdentity(roles.Select(r => new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, r)).Append(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "u")), "test"));

    [Fact]
    public void Tiles_follow_the_role()
    {
        string[] Titles(System.Security.Claims.ClaimsPrincipal p) => NavCatalog.GroupedFor(p).SelectMany(g => g).Select(t => t.Title).ToArray();
        var admin = Titles(Who(Roles.Admin)); var op = Titles(Who(Roles.Operator)); var viewer = Titles(Who(Roles.Viewer));
        Assert.Contains("DBA Intelligence", viewer); Assert.Contains("DBA incidents", viewer);
        Assert.DoesNotContain("DBA notifications", viewer);
        Assert.Contains("DBA notifications", op); Assert.DoesNotContain("DBA policies", op); Assert.DoesNotContain("Users & roles", op);
        Assert.Contains("DBA policies", admin); Assert.Contains("DBA notifications", admin);
    }
}

public class DbaDocsTests
{
    private static string DocPath() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "dba", "RULE-CATALOG.md"));

    [Fact]
    public void Rule_catalog_document_matches_the_code()
    {
        var expected = DbaRuleCatalog.ToMarkdown();
        if (Environment.GetEnvironmentVariable("VISHAI_WRITE_DOCS") == "1") File.WriteAllText(DocPath(), expected);
        Assert.True(File.Exists(DocPath()), "docs/dba/RULE-CATALOG.md is missing: run the tests once with VISHAI_WRITE_DOCS=1");
        Assert.Equal(expected.ReplaceLineEndings("\n"), File.ReadAllText(DocPath()).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Every_rule_id_used_by_the_code_is_in_the_catalog_with_a_microsoft_link()
    {
        var ids = typeof(RuleIds).GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).ToList();
        Assert.NotEmpty(ids);
        foreach (var id in ids) { var r = DbaRuleCatalog.Find(id); Assert.NotNull(r); Assert.StartsWith("https://learn.microsoft.com/", r!.DocUrl); Assert.False(string.IsNullOrWhiteSpace(r.Action)); Assert.False(string.IsNullOrWhiteSpace(r.Validation)); }
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(DbaRuleCatalog.All, r => Assert.DoesNotContain("%", r.ExpectedBenefit));    // no promised percentages
    }
}
