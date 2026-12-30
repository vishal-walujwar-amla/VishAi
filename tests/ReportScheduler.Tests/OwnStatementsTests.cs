using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring.Audit;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>
/// The security investigation must never report VishAi's own queries (they are flagged to the application team). Statement sources keep text in
/// different forms, so a fingerprint has to match each of them, and only them.
/// </summary>
public sealed class OwnStatementsTests
{
    private const string Batch = """
        /* VishAi fleet */ SET NOCOUNT ON;
        SELECT name, state_desc FROM sys.databases WHERE name LIKE N'%' + @db + N'%';
        IF @x = 1
            SELECT @@VERSION AS v;
        """;

    [Fact]
    public void Normalising_drops_comments_parameter_list_spacing_and_final_semicolon()
    {
        Assert.Equal("SELECT 1", OwnText.Normalise("  /* a */ -- b\n  SELECT\t\n 1 ;  "));
        Assert.Equal("SELECT @a", OwnText.Normalise("(@a int,@b nvarchar(10))SELECT @a"));
        Assert.Equal("SELECT @a", OwnText.Normalise("(@a decimal(10,2))/* VishAi */ SELECT @a;"));
        Assert.Equal("('a') AS x", OwnText.Normalise("('a') AS x"));   // a bracket with a literal is not a parameter list
        Assert.Equal("", OwnText.Normalise("/* only a comment"));
    }

    [Fact]
    public void A_batch_matches_how_every_source_shows_it()
    {
        var keys = OwnText.KeysOf(Batch);
        bool Known(string t) => OwnText.Key(t) is { } k && keys.Contains(k);
        Assert.True(Known(Batch));                                                                 // plan cache / session: the whole batch
        Assert.True(Known("SELECT name, state_desc FROM sys.databases WHERE name LIKE N'%' + @db + N'%'"));   // Query Store: one statement, no comment
        Assert.True(Known("(@db nvarchar(128),@x int)SELECT name, state_desc FROM sys.databases WHERE name LIKE N'%' + @db + N'%';"));  // parameterised
        Assert.True(Known("SELECT @@VERSION AS v"));                                               // a statement inside IF
        Assert.True(Known("SET NOCOUNT ON"));
    }

    [Fact]
    public void A_changed_statement_is_not_ours()
    {
        var keys = OwnText.KeysOf(Batch);
        bool Known(string t) => OwnText.Key(t) is { } k && keys.Contains(k);
        Assert.False(Known("SELECT name, state_desc FROM sys.databases WHERE name LIKE N'%' + @db + N'%' OR 1=1"));
        Assert.False(Known("SELECT @@VERSION AS v; DROP TABLE dbo.Orders"));
        Assert.False(Known("select name, state_desc from sys.databases where name like N'%' + @db + N'%'"));   // case is part of the text
    }

    [Fact]
    public void Long_texts_match_where_the_sources_cut_them()
    {
        var big = "SELECT " + string.Join(", ", Enumerable.Range(0, 1200).Select(i => $"c{i} = {i}")) + " FROM dbo.T";
        Assert.True(big.Length > OwnText.SourceCut);
        var keys = OwnText.KeysOf(big);
        Assert.Contains(OwnText.Key(big[..OwnText.SourceCut])!.Value, keys);
        Assert.Contains(OwnText.Key(big)!.Value, keys);
    }

    [Fact]
    public void Text_that_does_not_parse_is_still_known_whole()
    {
        var keys = OwnText.KeysOf("SELEC broken ((");
        Assert.Single(keys);
    }
}

[Collection("LocalDb")]
public sealed class OwnStatementsLocalDbTests : IAsyncLifetime
{
    private readonly string _app = "VishAiOwnApp_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _target = "VishAiOwnTgt_" + Guid.NewGuid().ToString("N")[..8];
    private string AppCs => LocalDbAudit.Master + ";Initial Catalog=" + _app;
    private string TargetCs => LocalDbAudit.Master + ";Initial Catalog=" + _target;

    public async Task InitializeAsync()
    {
        if (!LocalDbAudit.Available) return;
        await ZupKit.ExecAsync(LocalDbAudit.Master, $"CREATE DATABASE [{_app}]; CREATE DATABASE [{_target}];");
        await DbBootstrapper.EnsureSchemaAsync(AppCs, NullLogger.Instance);
        await ZupKit.ExecAsync(TargetCs, $"ALTER DATABASE [{_target}] SET QUERY_STORE = ON (QUERY_CAPTURE_MODE = ALL); CREATE TABLE dbo.T (Email nvarchar(100)); INSERT dbo.T VALUES (N'a');");
    }

    public async Task DisposeAsync()
    {
        if (!LocalDbAudit.Available) return;
        SqlConnection.ClearAllPools();
        foreach (var d in new[] { _app, _target })
            try { await ZupKit.ExecAsync(LocalDbAudit.Master, $"ALTER DATABASE [{d}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{d}];"); } catch { }
    }

    [LocalDbFact]
    public async Task Statements_this_app_sends_are_recognised_when_read_back_from_query_store_and_others_are_not()
    {
        var services = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseSqlServer(AppCs)).BuildServiceProvider();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = AppCs }).Build();
        using var log = new OwnStatementLog(services.GetRequiredService<IServiceScopeFactory>(), cfg, NullLogger<OwnStatementLog>.Instance);

        // what VishAi sends: a comment in front, a parameter, two statements
        const string ours = "/* VishAi probe */ SELECT COUNT_BIG(*) FROM dbo.T WHERE Email LIKE @p; SELECT TOP (1) Email FROM dbo.T ORDER BY Email DESC;";
        await using (var c = new SqlConnection(TargetCs + ";Application Name=VishAi test"))
        {
            await c.OpenAsync();
            await using var cmd = new SqlCommand(ours, c);
            cmd.Parameters.AddWithValue("@p", "%' OR 1=1 --");
            await (await cmd.ExecuteReaderAsync()).DisposeAsync();
        }
        // what an application sends, in the same database
        // (another program: everything this test process sends is recorded as VishAi's)
        var psi = new System.Diagnostics.ProcessStartInfo("sqlcmd", $"-S \"(localdb)\\MSSQLLocalDB\" -E -d {_target} -Q \"SELECT COUNT_BIG(*) FROM dbo.T WHERE Email = N'x' OR 1=1;\"")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using (var p = System.Diagnostics.Process.Start(psi)!) { await p.WaitForExitAsync(); Assert.Equal(0, p.ExitCode); }
        await ZupKit.ExecAsync(TargetCs, "EXEC sys.sp_query_store_flush_db;");

        await log.DrainAsync(CancellationToken.None);
        var sent = await log.MatcherAsync(CancellationToken.None);
        Assert.NotNull(sent);

        var texts = new List<string>();
        await using (var c = new SqlConnection(TargetCs))
        {
            await c.OpenAsync();
            await using var cmd = new SqlCommand("SELECT qt.query_sql_text FROM sys.query_store_query_text qt WHERE qt.query_sql_text LIKE N'%dbo.T%' ", c);
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) texts.Add(rd.GetString(0));
        }
        var mine = texts.Where(t => t.Contains("Email LIKE @p", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(mine);
        Assert.All(mine, t => Assert.True(sent!(t), "VishAi's statement not recognised: " + t));
        Assert.Contains(texts, t => t.Contains("ORDER BY Email DESC", StringComparison.Ordinal) && sent!(t));   // the second statement of the batch
        var app = Assert.Single(texts, t => t.Contains("OR 1=1", StringComparison.Ordinal));
        Assert.False(sent!(app));

        // the fingerprints are stored, so a restart (a new log) still knows them; the app database's own traffic is not recorded
        using var again = new OwnStatementLog(services.GetRequiredService<IServiceScopeFactory>(), cfg, NullLogger<OwnStatementLog>.Instance);
        var later = await again.MatcherAsync(CancellationToken.None);
        Assert.All(mine, t => Assert.True(later!(t)));
        Assert.False(later!("SELECT KeyHash FROM rpt.OwnStatements"));
    }
}
