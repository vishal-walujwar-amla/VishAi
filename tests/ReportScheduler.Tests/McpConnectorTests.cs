using System.Text.Json.Nodes;
using ReportScheduler.Services.Mcp;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

public class McpConnectorTests
{
    [Fact]
    public void Tokens_are_long_random_and_only_hashed()
    {
        var a = McpTokenService.NewToken();
        var b = McpTokenService.NewToken();
        Assert.NotEqual(a, b);
        Assert.StartsWith("vsh_", a);
        Assert.Equal(47, a.Length);   // vsh_ + 43 base64url characters = 256 bits
        Assert.True(McpTokenService.LooksLikeToken(a));
        Assert.Equal(64, McpTokenService.Hash(a).Length);
        Assert.Equal(McpTokenService.Hash(a), McpTokenService.Hash(a));
        Assert.DoesNotContain(a[4..], McpTokenService.Hash(a));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("vsh_short")]
    [InlineData("Bearer vsh_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("vsh_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'; DROP--")]
    public void Odd_tokens_are_refused_before_the_database(string? t) => Assert.False(McpTokenService.LooksLikeToken(t));

    [Fact]
    public void Token_names_are_checked()
    {
        Assert.Null(McpTokenService.CheckName("Claude Desktop on my laptop"));
        Assert.NotNull(McpTokenService.CheckName("x"));
        Assert.NotNull(McpTokenService.CheckName("<script>"));
    }

    [Theory]
    [InlineData(null, "localhost:8443", true)]
    [InlineData("https://localhost:8443", "localhost:8443", true)]
    [InlineData("https://evil.example.com", "localhost:8443", false)]
    [InlineData("http://localhost:9999", "localhost:8443", false)]
    public void Only_this_host_may_be_the_origin(string? origin, string host, bool ok) => Assert.Equal(ok, McpApi.OriginAllowed(origin, host));

    [Fact]
    public void Initialize_answers_a_known_version_or_the_newest()
    {
        var r = McpProtocol.InitializeResult("2025-06-18", "1.0.0");
        Assert.Equal("2025-06-18", r["protocolVersion"]!.GetValue<string>());
        Assert.NotNull(r["capabilities"]!["tools"]);
        Assert.Equal(McpProtocol.Versions[0], McpProtocol.InitializeResult("1999-01-01", "1").ToString().Contains(McpProtocol.Versions[0]) ? McpProtocol.Versions[0] : "");
        Assert.Contains("read", r["instructions"]!.GetValue<string>());
    }

    [Fact]
    public void Every_tool_is_read_only_and_has_a_schema()
    {
        var list = McpProtocol.ToolsList()["tools"]!.AsArray();
        Assert.Equal(McpTools.All.Count, list.Count);
        foreach (var t in list)
        {
            Assert.True(t!["annotations"]!["readOnlyHint"]!.GetValue<bool>());
            Assert.False(t["annotations"]!["destructiveHint"]!.GetValue<bool>());
            Assert.Equal("object", t["inputSchema"]!["type"]!.GetValue<string>());
        }
        Assert.Equal(McpTools.All.Count, McpTools.All.Select(t => t.Name).Distinct().Count());
    }

    [Fact]
    public void Tools_only_reach_reading_endpoints_and_the_console_is_read_only()
    {
        var args = new JsonObject { ["server_id"] = 3, ["database"] = "db1", ["sql"] = "SELECT 1", ["panel"] = "waits", ["alert_id"] = 7 };
        foreach (var t in McpTools.All)
        {
            var r = t.Route((JsonObject)args.DeepClone());
            if (r.Method == "POST")
            {
                Assert.Equal("/api/monitor/console", r.Path);
                var body = Assert.IsType<ReportScheduler.Services.Monitoring.ConsoleBody>(r.Body);
                Assert.False(body.AllowChanges);
            }
            else Assert.Equal("GET", r.Method);
        }
    }

    [Fact]
    public void Arguments_are_validated()
    {
        var q = McpTools.Find("database_cpu")!;
        Assert.Throws<ArgumentException>(() => q.Route(new JsonObject { ["server_id"] = "3; DROP", ["database"] = "x" }));
        Assert.Throws<ArgumentException>(() => q.Route(new JsonObject { ["server_id"] = 3 }));
        var r = q.Route(new JsonObject { ["server_id"] = "3", ["database"] = "wbst_klrt_pr" });
        Assert.Equal("3", r.Query["targetId"]);
        var fix = McpTools.Find("alert_fix")!.Route(new JsonObject { ["alert_id"] = 42 });
        Assert.Equal("/api/monitor/fix/42", fix.Path);
        var alerts = McpTools.Find("list_alerts")!.Route(new JsonObject { ["take"] = 99999 });
        Assert.Equal("200", alerts.Query["take"]);
        Assert.Equal("active", alerts.Query["state"]);
    }

    [Fact]
    public void Long_answers_are_compacted_and_say_so()
    {
        var big = new JsonObject
        {
            ["history"] = new JsonArray(Enumerable.Range(1, 500).Select(i => (JsonNode)JsonValue.Create(i)).ToArray()),
            ["rows"] = new JsonArray(Enumerable.Range(1, 300).Select(i => (JsonNode)new JsonObject { ["n"] = i }).ToArray()),
            ["text"] = new string('x', 10_000),
        }.ToJsonString();
        var c = JsonNode.Parse(McpProtocol.Compact("application/json", big))!;
        Assert.Equal(McpProtocol.MaxSeries, c["history"]!.AsArray().Count);
        Assert.Equal(500, c["history"]!.AsArray().Last()!.GetValue<int>());   // newest points kept
        Assert.Equal(McpProtocol.MaxRows + 1, c["rows"]!.AsArray().Count);
        Assert.Contains("250 more not shown", c["rows"]!.AsArray().Last()!.GetValue<string>());
        Assert.EndsWith("(cut)", c["text"]!.GetValue<string>());
        var csv = string.Join('\n', Enumerable.Range(0, 400).Select(i => "a,b," + i));
        Assert.Contains("more lines not shown", McpProtocol.Compact("text/csv", csv));
    }

    [Fact]
    public void Viewer_and_operator_cannot_reach_the_connector_but_a_granted_role_can()
    {
        Assert.False(ViewerAccess.IsAllowed("GET", "/Monitor/ClaudeDesktop"));
        Assert.False(ViewerAccess.IsAllowed("POST", "/api/mcp/tokens"));
        Assert.False(ViewerAccess.IsAllowedForOperator("GET", "/api/mcp/tokens"));
        Assert.True(RoleAccess.IsAllowed(new[] { "claude.desktop" }, "POST", "/api/mcp/tokens"));
        Assert.True(RoleAccess.IsAllowed(new[] { "claude.desktop" }, "GET", "/Monitor/ClaudeDesktop"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.monitor" }, "POST", "/api/mcp/tokens"));
    }
}
