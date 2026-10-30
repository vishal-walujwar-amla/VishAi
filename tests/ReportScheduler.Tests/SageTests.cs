using ReportScheduler.Services.Sage;
using Xunit;

namespace ReportScheduler.Tests;

public class SageMatcherTests
{
    private static readonly List<Dest> Catalog = BuildCatalog();

    private static List<Dest> BuildCatalog()
    {
        var l = SageCatalog.StaticDests();
        l.AddRange(SageCatalog.ServerDests(5, "PCNA | Givee", "SQL Server", "warn", "Prod"));
        l.AddRange(SageCatalog.ServerDests(7, "MGIS(MacGregor)", "SQL Server", "crit", "Prod"));
        l.AddRange(SageCatalog.ServerDests(12, "Batch1", "Azure SQL Database", "ok", "Azure"));
        l.Add(new Dest("Report: Monthly Sales Summary", "/Reports/Edit?id=9", "Reports", "🗓️", "Open this report", new[] { "Monthly Sales Summary" }, "report"));
        l.Add(new Dest("Backup job: Nightly Znode full", "/Backups/Edit?id=3", "Backups", "💾", "Open this backup job", new[] { "Nightly Znode full", "backup Nightly Znode full" }, "backup"));
        return l;
    }

    private static SageReply Ask(string t) => SageMatcher.Ask(Catalog, t);

    [Theory]
    [InlineData("alerts", "/Monitor/Alerts")]
    [InlineData("open alerts", "/Monitor/Alerts")]
    [InlineData("show me the Alerts page please", "/Monitor/Alerts")]
    [InlineData("users", "/Admin/Users")]
    [InlineData("user management", "/Admin/Users")]
    [InlineData("roles", "/Admin/Roles")]
    [InlineData("backups", "/Backups")]
    [InlineData("sql jobs", "/Monitor/Agents")]
    [InlineData("agent jobs", "/Monitor/Agents")]
    [InlineData("query console", "/Monitor/Console")]
    [InlineData("site24x7", "/Monitor/Site24x7")]
    [InlineData("vishai", "/VishAI")]
    [InlineData("downloads", "/Downloads")]
    [InlineData("mobile app", "/Downloads")]
    [InlineData("api key", "/Monitor/Settings")]
    [InlineData("workspace id", "/Monitor/Settings")]
    [InlineData("smtp", "/Configure")]
    [InlineData("change password", "/Account")]
    [InlineData("connection check", "/Databases#tab-check")]
    [InlineData("test all connections", "/Databases#tab-check")]
    [InlineData("create job", "/Monitor/Agents")]
    [InlineData("add server", "/Databases/Edit")]
    [InlineData("performance advisor", "/Insights/Advisor")]
    [InlineData("data quality", "/Insights/Quality")]
    [InlineData("cleared alerts", "/Monitor/Alerts?state=cleared")]
    [InlineData("incidents", "/Dba/Incidents")]
    [InlineData("dba policies", "/Dba/Policies")]
    [InlineData("maintenance windows", "/Dba/Maintenance")]
    public void A_menu_or_keyword_opens_its_screen(string text, string url)
    {
        var r = Ask(text);
        Assert.Equal(url, r.Matches[0].Url);
        Assert.Equal("open", r.Intent);
    }

    [Theory]
    [InlineData("kholo alerts", "/Monitor/Alerts")]
    [InlineData("backup dikhao", "/Backups")]
    [InlineData("users kholo please", "/Admin/Users")]
    [InlineData("alrts", "/Monitor/Alerts")]
    [InlineData("usrs", "/Admin/Users")]
    [InlineData("reprts", "/Reports")]
    [InlineData("backpus", "/Backups")]
    [InlineData("databse health", "/Monitor/Databases")]
    public void Hinglish_filler_and_small_typos_are_understood(string text, string url)
    {
        var r = Ask(text);
        Assert.Equal(url, r.Matches[0].Url);
    }

    [Fact]
    public void A_report_or_backup_job_is_found_by_its_own_name()
    {
        Assert.Equal("/Reports/Edit?id=9", Ask("monthly sales summary").Matches[0].Url);
        Assert.Equal("/Reports/Edit?id=9", Ask("sales report").Matches[0].Url);
        Assert.Equal("/Backups/Edit?id=3", Ask("nightly znode full").Matches[0].Url);
    }

    [Fact]
    public void A_server_name_finds_the_server_and_a_problem_word_offers_each_server()
    {
        Assert.Equal("/Monitor/Instance?id=7", Ask("macgregor").Matches[0].Url);
        Assert.Equal("/Monitor/Instance?id=5", Ask("givee").Matches[0].Url);
        var blocking = Ask("blocking");
        Assert.Equal("choose", blocking.Intent);
        Assert.All(blocking.Matches.Take(2), m => Assert.Contains("panel=blocking", m.Url));
        Assert.Contains(blocking.Matches, m => m.Url.StartsWith("/Monitor/Instance?id=7"));
        var one = Ask("blocking on macgregor");
        Assert.Equal("/Monitor/Instance?id=7&tab=Activity&panel=blocking", one.Matches[0].Url);
        Assert.Equal("/Monitor/Instance?id=5&tab=agent", Ask("sql agent jobs on givee").Matches[0].Url);
        Assert.Equal("/Monitor/Instance?id=7&tab=Performance&panel=topQueries", Ask("slow queries macgregor").Matches[0].Url);
        Assert.Contains(Ask("cpu by database").Matches, m => m.Url.Contains("panel=dbLoad"));
    }

    [Fact]
    public void Azure_servers_have_no_agent_entry()
    {
        Assert.DoesNotContain(Catalog, d => d.Url == "/Monitor/Instance?id=12&tab=agent");
        Assert.Contains(Catalog, d => d.Url == "/Monitor/Instance?id=5&tab=agent");
    }

    [Fact]
    public void A_generic_word_prefers_the_menu_over_the_per_server_entries()
    {
        foreach (var (word, url) in new[] { ("alerts", "/Monitor/Alerts"), ("backups", "/Backups"), ("databases", "/Databases") })
        {
            var r = Ask(word);
            Assert.Equal(url, r.Matches[0].Url);
            Assert.Equal("open", r.Intent);
        }
    }

    [Fact]
    public void Small_talk_help_and_nonsense_get_the_right_kind_of_answer()
    {
        Assert.Equal("hello", Ask("hello").Intent); Assert.Equal("hello", Ask("namaste").Intent);
        Assert.Equal("thanks", Ask("thanks!").Intent);
        Assert.Equal("who", Ask("who are you").Intent); Assert.Contains("100+", Ask("who are you").Reply);
        Assert.Equal("help", Ask("help").Intent); Assert.Equal("help", Ask("").Intent); Assert.Equal("help", Ask("?").Intent);
        var none = Ask("qzxv wlkj");
        Assert.Equal("none", none.Intent); Assert.Empty(none.Matches); Assert.Contains("VishAI", none.Reply);
        Assert.Equal("open", Ask("alerts please thanks").Intent);
    }

    [Fact]
    public void Ambiguous_words_offer_choices_instead_of_guessing()
    {
        var r = Ask("report");
        Assert.Contains(r.Matches, m => m.Url == "/Reports");
        Assert.True(SageMatcher.Search(Catalog, "audit").Count >= 2);
    }

    [Fact]
    public void Every_menu_tile_can_be_reached_by_typing_its_own_name()
    {
        foreach (var t in ReportScheduler.Pages.NavCatalog.All.Where(t => !t.External))
        {
            var r = Ask(t.Title);
            Assert.True(r.Matches.Count > 0, "no match for " + t.Title);
            Assert.Equal(t.Url, r.Matches[0].Url);
        }
    }

    [Fact]
    public void The_same_screen_is_never_listed_twice_and_scores_stay_in_range()
    {
        var m = SageMatcher.Search(Catalog, "backup", 10);
        Assert.Equal(m.Count, m.Select(x => x.Url).Distinct().Count());
        Assert.All(m, x => Assert.InRange(x.Score, 0, 100));
        Assert.True(m.Zip(m.Skip(1)).All(p => p.First.Score >= p.Second.Score));
    }

    [Fact]
    public void Hostile_text_is_just_text_and_never_throws()
    {
        foreach (var t in new[] { "<script>alert(1)</script>", "'; DROP TABLE x;--", new string('a', 5000), "%00%0d%0a", "../../etc/passwd", "💥💥", "\0" })
        {
            var r = SageMatcher.Ask(Catalog, t);
            Assert.All(r.Matches, m => Assert.StartsWith("/", m.Url));
        }
    }
}
