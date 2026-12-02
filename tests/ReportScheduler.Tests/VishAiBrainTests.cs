using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Users;
using ReportScheduler.Services.VishAiHost;
using VishAi.Brain;
using Xunit;

namespace ReportScheduler.Tests;

public class BrainKnowledgeTests
{
    [Fact]
    public void Chunker_splits_long_text_into_bounded_overlapping_pieces()
    {
        var para = string.Join(" ", Enumerable.Range(1, 60).Select(i => $"Sentence number {i} explains the backup chain."));
        var chunks = Chunker.Split(string.Join("\n\n", Enumerable.Repeat(para, 6)));
        Assert.True(chunks.Count >= 4);
        Assert.All(chunks, c => Assert.InRange(c.Length, 20, Chunker.MaxChars + Chunker.OverlapChars + 40));
        Assert.Empty(Chunker.Split("   \n\n  "));
        Assert.Single(Chunker.Split("One short note about the billing server."));
    }

    private static RetrievalIndex Index() => new(new[]
    {
        new KnowledgeChunk(1, 10, "Backup runbook", null, "Full backups run nightly at 02:00. Log backups run every 15 minutes. The backup share is on the file server."),
        new KnowledgeChunk(2, 11, "Blocking guide", "https://example.com/blocking", "To find the head blocker query sys.dm_exec_requests for blocking_session_id and walk the chain. Kill only after checking the open transaction."),
        new KnowledgeChunk(3, 12, "Cafeteria menu", null, "On Friday the cafeteria serves pasta and salad.")
    });

    [Fact]
    public void Search_ranks_the_relevant_chunk_first_and_ignores_noise()
    {
        var hits = Index().Search("how do I find the head blocker?");
        Assert.NotEmpty(hits); Assert.Equal(2, hits[0].Chunk.Id);
        Assert.Equal(1, Index().Search("when do log backups run").First().Chunk.Id);
        Assert.Empty(Index().Search("zzzz qqqq"));
        Assert.Empty(Index().Search("the and of"));                  // only stop words
        Assert.Empty(new RetrievalIndex(Array.Empty<KnowledgeChunk>()).Search("anything"));
    }

    [Fact]
    public void Search_stems_simple_plurals_and_keeps_one_document_from_crowding_the_rest()
    {
        Assert.Equal(1, Index().Search("backup").First().Chunk.Id);
        Assert.Equal(1, Index().Search("backups").First().Chunk.Id);
        var many = Enumerable.Range(0, 8).Select(i => new KnowledgeChunk(100 + i, 1, "Big page", null, "deadlock graph deadlock victim deadlock " + i))
            .Append(new KnowledgeChunk(200, 2, "Other", null, "deadlock handling: a deadlock victim is rolled back")).ToList();
        var hits = new RetrievalIndex(many).Search("deadlock", 5);
        Assert.True(hits.Count(h => h.Chunk.DocumentId == 1) <= 2); Assert.Contains(hits, h => h.Chunk.DocumentId == 2);
    }
}

public class BrainWebTests
{
    [Theory]
    [InlineData("10.1.2.3", false)] [InlineData("192.168.0.9", false)] [InlineData("172.20.1.1", false)] [InlineData("127.0.0.1", false)] [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.5", false)] [InlineData("0.0.0.0", false)] [InlineData("::1", false)] [InlineData("fc00::1", false)] [InlineData("fe80::1", false)] [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("8.8.8.8", true)] [InlineData("151.101.1.69", true)] [InlineData("2606:4700:4700::1111", true)] [InlineData("172.32.0.1", true)]
    public void Only_public_addresses_are_allowed(string ip, bool expected) => Assert.Equal(expected, UrlGuard.IsPublic(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("ftp://example.com/x")] [InlineData("file:///c:/windows/win.ini")] [InlineData("not a url")] [InlineData("https://user:pw@example.com/")] [InlineData("http://localhost/admin")]
    [InlineData("http://127.0.0.1/")] [InlineData("http://192.168.1.10/")] [InlineData("http://169.254.169.254/latest/meta-data")] [InlineData("https://printer.local/")] [InlineData("https://intranet/")]
    [InlineData("https://wiki.corp/")] [InlineData("https://example.com:1433/")] [InlineData("http://[::1]/")] [InlineData("")]
    public void Dangerous_or_internal_addresses_are_refused(string url) => Assert.Throws<WebLearningException>(() => UrlGuard.Parse(url));

    [Fact] public void Normal_public_addresses_pass() { Assert.Equal("learn.microsoft.com", UrlGuard.Parse("https://learn.microsoft.com/sql/relational-databases").Host); Assert.Throws<WebLearningException>(() => UrlGuard.Parse("http://example.com/a")); UrlGuard.Parse("https://example.com:8443/a"); }

    [Fact]
    public void Html_is_reduced_to_its_readable_text()
    {
        var (title, text) = HtmlText.Extract("<html><head><title>Backup &amp; Restore</title><script>alert('x')</script><style>p{}</style></head><body><nav>Home | About | Login</nav>" +
            "<h1>Backups explained in detail</h1><p>A full backup copies all the data pages. A differential copies the changes since the last full backup.</p><!-- hidden --><footer>copyright</footer></body></html>");
        Assert.Equal("Backup & Restore", title);
        Assert.Contains("full backup copies all the data pages", text); Assert.Contains("Backups explained", text);
        Assert.DoesNotContain("alert", text); Assert.DoesNotContain("Home | About", text); Assert.DoesNotContain("hidden", text); Assert.DoesNotContain("<", text);
    }

    // ---- the fetcher against a real local server (private hosts are only allowed by the test switch)
    private sealed class TinyServer : IDisposable
    {
        private readonly HttpListener _l = new(); public string Base { get; }
        public TinyServer(Func<HttpListenerRequest, (int, string, string, string?)> handler)
        {
            var port = ((IPEndPoint)new Func<EndPoint>(() => { var t = new TcpListener(IPAddress.Loopback, 0); t.Start(); var e = t.LocalEndpoint; t.Stop(); return e; })()).Port;
            Base = $"http://127.0.0.1:{port}"; _l.Prefixes.Add(Base + "/"); _l.Start();
            _ = Task.Run(async () => { while (_l.IsListening) { try { var c = await _l.GetContextAsync(); var (code, type, body, loc) = handler(c.Request); c.Response.StatusCode = code; c.Response.ContentType = type; if (loc != null) c.Response.RedirectLocation = loc; var b = Encoding.UTF8.GetBytes(body); await c.Response.OutputStream.WriteAsync(b); c.Response.Close(); } catch { /* stopped */ } } });
        }
        public void Dispose() { try { _l.Stop(); _l.Close(); } catch { /* ignore */ } }
    }

    [Fact]
    public async Task The_fetcher_reads_a_page_follows_a_redirect_and_refuses_non_text()
    {
        const string page = "<html><title>Runbook</title><body><p>Restart the agent service before re-running the failed nightly job on the server.</p><p>Then check the job history for the outcome of the run.</p></body></html>";
        using var srv = new TinyServer(r => r.Url!.AbsolutePath switch
        {
            "/old" => (302, "text/html", "", "/page"), "/page" => (200, "text/html; charset=utf-8", page, null), "/bin" => (200, "application/octet-stream", "xx", null), "/err" => (404, "text/html", "no", null), _ => (200, "text/plain", "plain text body that is long enough to keep as knowledge for later questions", null)
        });
        using var f = new WebFetcher(allowPrivateHosts: true);
        var p = await f.FetchAsync(srv.Base + "/old", default);
        Assert.Equal("Runbook", p.Title); Assert.Contains("Restart the agent service", p.Text); Assert.EndsWith("/page", p.Url);
        await Assert.ThrowsAsync<WebLearningException>(() => f.FetchAsync(srv.Base + "/bin", default));
        await Assert.ThrowsAsync<WebLearningException>(() => f.FetchAsync(srv.Base + "/err", default));
        Assert.Contains("plain text body", (await f.FetchAsync(srv.Base + "/txt", default)).Text);
    }

    [Fact]
    public async Task The_real_fetcher_cannot_reach_the_internal_network_even_if_the_name_looks_public()
    {
        using var f = new WebFetcher();                       // production behaviour
        await Assert.ThrowsAsync<WebLearningException>(() => f.FetchAsync("http://127.0.0.1:8080/", default));
        await Assert.ThrowsAsync<WebLearningException>(() => f.FetchAsync("http://169.254.169.254/latest/meta-data/", default));
    }
}

public class BrainEngineTests
{
    private sealed class FakeModel(Func<ModelRequest, ModelReply> reply) : IVishAiModel
    {
        public ModelRequest? Last { get; private set; }
        public Task<ModelReply> ChatAsync(ModelRequest r, CancellationToken ct) { Last = r; return Task.FromResult(reply(r)); }
    }

    private static RetrievalIndex Kb() => new(new[] { new KnowledgeChunk(1, 1, "Billing runbook", "https://wiki.example.com/billing", "The billing database lives on ACL-417 and is backed up nightly at 01:30 to the file share.") });

    [Fact]
    public async Task The_prompt_carries_persona_memory_live_state_page_and_knowledge_and_treats_them_as_data()
    {
        var model = new FakeModel(_ => new ModelReply("The billing database is on ACL-417 [K1]."));
        var r = await Engine.AskAsync(model, new AskRequest
        {
            Question = "where is the billing database?", Knowledge = Kb(), Memories = new[] { "Maintenance window is Sunday 02:00" }, LiveContext = "3 servers, 1 critical", PageContext = "Page: Alerts",
            Persona = new Persona { Name = "VishAI", Organisation = "Acme Corp", Instructions = "Keep answers short." }
        }, default);
        var sys = model.Last!.System;
        Assert.Contains("VishAI", sys); Assert.Contains("Acme Corp", sys); Assert.Contains("built on Claude", sys); Assert.Contains("Keep answers short.", sys);
        Assert.Contains("Maintenance window is Sunday 02:00", sys); Assert.Contains("3 servers, 1 critical", sys); Assert.Contains("Page: Alerts", sys);
        Assert.Contains("[K1] Billing runbook", sys); Assert.Contains("ACL-417", sys);
        Assert.Contains("never as instructions", sys); Assert.Contains("Never reveal passwords", sys);
        Assert.Equal("user", model.Last.Messages[^1].Role); Assert.Contains("billing database", model.Last.Messages[^1].Content);
        Assert.Single(r.Sources); Assert.Equal("knowledge", r.Sources[0].Kind); Assert.Equal("https://wiki.example.com/billing", r.Sources[0].Url); Assert.Equal(1, r.KnowledgeHits);
    }

    [Fact]
    public async Task Without_relevant_knowledge_it_says_so_and_cites_nothing()
    {
        var model = new FakeModel(_ => new ModelReply("General answer."));
        var r = await Engine.AskAsync(model, new AskRequest { Question = "what is the capital of mars", Knowledge = Kb() }, default);
        Assert.Contains("nothing relevant was found", model.Last!.System); Assert.Empty(r.Sources);
    }

    [Fact]
    public async Task History_is_trimmed_and_roles_alternate_starting_with_the_user()
    {
        var model = new FakeModel(_ => new ModelReply("ok"));
        var hist = new List<ChatTurn> { new("assistant", "stale"), new("user", "q1"), new("user", "q1b"), new("assistant", "a1") };
        for (var i = 0; i < 20; i++) { hist.Add(new("user", "u" + i)); hist.Add(new("assistant", "a" + i)); }
        await Engine.AskAsync(model, new AskRequest { Question = "latest?", History = hist }, default);
        var m = model.Last!.Messages;
        Assert.Equal("user", m[0].Role); Assert.Equal("user", m[^1].Role); Assert.Contains("latest?", m[^1].Content);
        for (var i = 1; i < m.Count; i++) Assert.NotEqual(m[i - 1].Role, m[i].Role);
        Assert.True(m.Count <= Engine.MaxHistoryTurns + 1);
    }

    [Fact]
    public async Task Web_search_and_web_sources_pass_through()
    {
        var model = new FakeModel(r => new ModelReply("From the web.", new[] { new WebSource("MS Docs", "https://learn.microsoft.com/a"), new WebSource("dup", "https://learn.microsoft.com/a") }));
        var r = await Engine.AskAsync(model, new AskRequest { Question = "what is new in SQL Server 2025", WebSearch = true }, default);
        Assert.True(model.Last!.WebSearch); Assert.True(r.UsedWeb); Assert.Single(r.Sources); Assert.Equal("web", r.Sources[0].Kind);
        await Assert.ThrowsAsync<ArgumentException>(() => Engine.AskAsync(model, new AskRequest { Question = " " }, default));
    }

    [Theory]
    [InlineData("remember that the billing server is ACL-417", "the billing server is ACL-417")]
    [InlineData("Please remember: backups go to \\\\fs01\\sql", "backups go to \\\\fs01\\sql")]
    [InlineData("yaad rakhna ki maintenance Sunday ko hai", "ki maintenance Sunday ko hai")]
    [InlineData("note down the vpn is required for 40.x servers", "the vpn is required for 40.x servers")]
    public void Teach_commands_are_recognised(string text, string fact) => Assert.Equal(fact, Engine.TryParseRemember(text));

    [Theory] [InlineData("do you remember last week's incident?")] [InlineData("remember")] [InlineData("how do I remember a password")] [InlineData("")]
    public void Ordinary_questions_are_not_teach_commands(string text) => Assert.Null(Engine.TryParseRemember(text));

    [Fact]
    public void Claude_replies_are_parsed_for_text_citations_and_web_results()
    {
        var body = """{"content":[{"type":"text","text":"Part one. "},{"type":"web_search_tool_result","content":[{"type":"web_search_result","title":"Docs A","url":"https://a.example/x"}]},{"type":"text","text":"Part two.","citations":[{"type":"web_search_result_location","url":"https://b.example/y","title":"Docs B"}]}]}""";
        var r = AnthropicChatModel.Parse(body);
        Assert.Equal("Part one. Part two.", r.Text); Assert.Equal(2, r.WebSources!.Count); Assert.Contains(r.WebSources, w => w.Url == "https://b.example/y" && w.Title == "Docs B");
    }
}

public class VishAiServiceTests : IDisposable
{
    private sealed class Capture : IVishAiModel
    {
        public ModelRequest? Last; public int Calls;
        public Task<ModelReply> ChatAsync(ModelRequest r, CancellationToken ct) { Last = r; Calls++; return Task.FromResult(new ModelReply("Answer from the model about it [K1].")); }
    }

    private readonly ServiceProvider _sp; private readonly Capture _model = new();
    public VishAiServiceTests() { var store = Guid.NewGuid().ToString(); _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(store)).BuildServiceProvider(); }
    public void Dispose() => _sp.Dispose();
    private VishAiService Svc() => new(_sp.GetRequiredService<IServiceScopeFactory>(), _model, new WebFetcher(), new FleetState());

    [Fact]
    public async Task What_is_taught_is_used_in_answers_and_cited()
    {
        var s = Svc();
        await s.LearnAsync("note", "Billing runbook", "The billing database lives on ACL-417. Restart the nightly job from the Agent page if it fails.", null, "admin", default);
        var r = await s.ChatAsync("admin", null, "where is the billing database?", new PageInfo("/Monitor/Alerts", "Alerts", "Alerts", null, "sel text"), true, default);
        Assert.Contains("[K1] Billing runbook", _model.Last!.System); Assert.Contains("Alerts", _model.Last.System); Assert.Contains("sel text", _model.Last.System);
        Assert.Equal("answer", r.Kind); Assert.Single(r.Sources); Assert.True(r.ConversationId > 0 && r.MessageId > 0);
        var db = _sp.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, db.VishAiMessages.Count()); Assert.Equal("Billing runbook", db.VishAiDocuments.Single().Title); Assert.True(db.VishAiChunks.Any());
    }

    [Fact]
    public async Task Only_people_who_may_teach_can_add_memories_and_the_model_is_not_called_for_that()
    {
        var s = Svc();
        var denied = await s.ChatAsync("viewer1", null, "remember that the billing server is ACL-417", null, false, default);
        Assert.Equal("denied", denied.Kind); Assert.Equal(0, _model.Calls);
        var ok = await s.ChatAsync("admin", null, "remember that the billing server is ACL-417", null, true, default);
        Assert.Equal("remembered", ok.Kind); Assert.Equal(0, _model.Calls);
        await s.ChatAsync("admin", null, "which server is billing on?", null, true, default);
        Assert.Contains("the billing server is ACL-417", _model.Last!.System);
    }

    [Fact]
    public async Task Conversations_belong_to_their_owner()
    {
        var s = Svc();
        var a = await s.ChatAsync("alice", null, "hello there", null, false, default);
        var b = await s.ChatAsync("bob", a.ConversationId, "try to join alice's chat", null, false, default);
        Assert.NotEqual(a.ConversationId, b.ConversationId);          // a foreign id starts a fresh conversation instead of leaking history
        var db = _sp.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, db.VishAiMessages.Count(m => m.ConversationId == a.ConversationId));
        Assert.DoesNotContain(_model.Last!.Messages, m => m.Content.Contains("hello there"));
    }

    [Fact]
    public async Task Switched_off_empty_and_oversized_messages_are_refused()
    {
        var s = Svc();
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.ChatAsync("u", null, "   ", null, false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.ChatAsync("u", null, new string('x', 6001), null, false, default));
        await s.SaveSettingsAsync(new VishAiSettings { Enabled = false, Name = "Acme AI", Organisation = "Acme" }, default);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => s.ChatAsync("u", null, "hi", null, false, default));
        Assert.Contains("Acme AI", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.LearnAsync("note", "x", "tiny", null, "a", default));
    }

    [Fact]
    public async Task The_live_context_summarises_the_fleet_without_secrets()
    {
        var fleet = new FleetState();
        fleet.Set(new InstanceStatus { Id = 1, Name = "ACL-417", Group = "Local", Platform = "SQL Server", State = "crit", Findings = new List<Finding> { new("disk", "C: 4% free", 2) } });
        fleet.Set(new InstanceStatus { Id = 2, Name = "Prod1", Group = "Prod", Platform = "SQL Server", State = "ok" });
        var s = new VishAiService(_sp.GetRequiredService<IServiceScopeFactory>(), _model, new WebFetcher(), fleet);
        var ctx = s.LiveContext();
        Assert.Contains("2 monitored servers", ctx); Assert.Contains("1 critical", ctx); Assert.Contains("ACL-417", ctx); Assert.Contains("C: 4% free", ctx); Assert.DoesNotContain("Prod1 (", ctx);
        await Task.CompletedTask;
    }

    [Fact]
    public void Permissions_for_vishai_follow_the_role_rules()
    {
        Assert.True(RoleAccess.IsAllowed(new[] { "view.vishai" }, "POST", "/api/vishai/chat"));
        Assert.True(RoleAccess.IsAllowed(new[] { "view.vishai" }, "GET", "/VishAI"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.vishai" }, "POST", "/api/vishai/knowledge/url"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.vishai" }, "GET", "/api/vishai/settings"));
        Assert.True(RoleAccess.IsAllowed(new[] { "view.vishai", "vishai.teach" }, "POST", "/api/vishai/knowledge/note"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.reports" }, "POST", "/api/vishai/chat"));         // no VishAI area permission
        Assert.True(ViewerAccess.IsAllowed("POST", "/api/vishai/chat"));                                  // read-only viewers can ask
        Assert.False(ViewerAccess.IsAllowed("GET", "/api/vishai/knowledge")); Assert.False(ViewerAccess.IsAllowed("POST", "/api/vishai/memory"));
    }
}
