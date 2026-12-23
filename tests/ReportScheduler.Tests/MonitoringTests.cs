using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Tests;

public class ConsoleGuardTests
{
    [Theory]
    [InlineData("SELECT * FROM sys.objects", null)]
    [InlineData("select top 5 name from sys.tables where name like '%update%'", null)]            // keyword inside a string literal
    [InlineData("SELECT 1 -- DROP TABLE x", null)]                                                // keyword inside a comment
    [InlineData("SELECT 1 /* DELETE FROM x */", null)]
    [InlineData("SELECT [Update Date], [delete] FROM t", null)]                                   // keyword as bracketed identifier
    [InlineData("SELECT is_disabled, enabled, last_update FROM t", null)]                         // keyword as part of a word
    [InlineData("DELETE FROM t", "DELETE")]
    [InlineData("update t set a = 1", "UPDATE")]
    [InlineData("SELECT * INTO #x FROM t", "INTO")]
    [InlineData("EXEC sp_who", "EXEC")]
    [InlineData("SELECT 1; DROP TABLE t", "DROP")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI','x','select 1')", "OPENROWSET")]
    [InlineData("KILL 55", "KILL")]
    [InlineData("ALTER DATABASE x SET READ_COMMITTED_SNAPSHOT ON", "ALTER")]
    public void Write_keywords_are_found_outside_comments_literals_and_identifiers(string sql, string? expected)
        => Assert.Equal(expected, ConsoleGuard.FindWriteKeyword(sql), ignoreCase: true);

    [Theory]
    [InlineData("EXEC xp_cmdshell 'dir'", true)]
    [InlineData("SHUTDOWN WITH NOWAIT", true)]
    [InlineData("drop   database   Prod", true)]
    [InlineData("DROP TABLE t", false)]
    [InlineData("SELECT 'xp_cmdshell'", false)]
    public void Forbidden_statements_are_never_allowed(string sql, bool forbidden)
        => Assert.Equal(forbidden, ConsoleGuard.FindForbidden(sql) is not null);

    [Fact]
    public void GO_separator_lines_split_batches_like_SSMS()
    {
        var batches = ConsoleGuard.SplitBatches("SELECT 1\nGO\nSELECT 2;\n  go  \n\nSELECT 3\nGO 5\n");
        Assert.Equal(new[] { "SELECT 1", "SELECT 2;", "SELECT 3" }, batches);
        Assert.Single(ConsoleGuard.SplitBatches("SELECT 'GO' AS x, 1 AS gone"));
    }
}

public class TuningScriptValidatorTests
{
    [Theory]
    [InlineData("CREATE NONCLUSTERED INDEX [IX_Orders_Customer] ON [dbo].[Orders] ([CustomerId], [OrderDate] DESC) INCLUDE ([Total]) WITH (ONLINE = ON, SORT_IN_TEMPDB = ON)", "CREATE INDEX")]
    [InlineData("create index [IX_a] on [sales].[Order Lines] ([a]);", "CREATE INDEX")]
    [InlineData("CREATE UNIQUE NONCLUSTERED INDEX [UX_a] ON [dbo].[t] ([a])", "CREATE INDEX")]
    [InlineData("UPDATE STATISTICS [dbo].[Orders] [_WA_Sys_00000003_1] WITH FULLSCAN", "UPDATE STATISTICS")]
    [InlineData("UPDATE STATISTICS [dbo].[Orders]", "UPDATE STATISTICS")]
    [InlineData("UPDATE STATISTICS [dbo].[Orders] WITH SAMPLE 30 PERCENT", "UPDATE STATISTICS")]
    [InlineData("ALTER INDEX [IX_a] ON [dbo].[t] REBUILD WITH (ONLINE = ON, MAXDOP = 2)", "ALTER INDEX")]
    [InlineData("ALTER INDEX ALL ON [dbo].[t] REORGANIZE", "ALTER INDEX")]
    [InlineData("EXEC sp_query_store_force_plan @query_id = 12, @plan_id = 34", "FORCE PLAN")]
    [InlineData("EXECUTE sp_query_store_unforce_plan @query_id = 12, @plan_id = 34;", "FORCE PLAN")]
    [InlineData("EXEC sp_recompile N'[dbo].[Orders]'", "RECOMPILE")]
    public void Allowed_tuning_statements_pass(string script, string kind)
    {
        var r = TuningScriptValidator.Validate(script);
        Assert.True(r.Ok, r.Reason);
        Assert.Equal(kind, r.Kind);
        Assert.DoesNotContain(";", r.Normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("DROP INDEX [IX_a] ON [dbo].[t]")]
    [InlineData("DROP TABLE [dbo].[t]")]
    [InlineData("DELETE FROM [dbo].[t]")]
    [InlineData("TRUNCATE TABLE [dbo].[t]")]
    [InlineData("ALTER TABLE [dbo].[t] DROP COLUMN [a]")]
    [InlineData("CREATE INDEX [IX_a] ON [dbo].[t] ([a]); DROP TABLE [dbo].[u]")]                  // second statement
    [InlineData("CREATE INDEX [IX_a] ON [dbo].[t] ([a]) -- harmless")]                            // comment
    [InlineData("CREATE INDEX [IX_a] ON [dbo].[t] ([a]) /* x */")]
    [InlineData("CREATE INDEX [IX_a] ON [db].[dbo].[t] ([a])")]                                   // three-part name
    [InlineData("CREATE INDEX IX_a ON dbo.t (a)")]                                                // not bracketed
    [InlineData("CREATE INDEX [IX_a] ON [dbo].[t] ([a]) WHERE [a] > 1")]                          // filtered index not whitelisted
    [InlineData("CREATE INDEX [IX_a]; DROP TABLE x;--] ON [dbo].[t] ([a])")]                      // breaking out of the identifier
    [InlineData("CREATE INDEX [IX_a'] ON [dbo].[t] ([a])")]                                       // quote inside identifier
    [InlineData("ALTER INDEX [IX_a] ON [dbo].[t] DISABLE")]
    [InlineData("EXEC sp_query_store_force_plan @query_id = 1; DELETE FROM x, @plan_id = 2")]
    [InlineData("EXEC sp_configure 'show advanced options', 1")]
    [InlineData("EXEC sp_recompile N'[dbo].[t]'; SHUTDOWN")]
    [InlineData("UPDATE STATISTICS [dbo].[t] WITH FULLSCAN, ROWCOUNT = 1")]
    [InlineData("UPDATE [dbo].[t] SET a = 1")]
    [InlineData("GRANT SELECT ON [dbo].[t] TO [public]")]
    public void Anything_else_is_refused(string script) => Assert.False(TuningScriptValidator.Validate(script).Ok);

    [Fact]
    public void A_very_long_script_is_refused() =>
        Assert.False(TuningScriptValidator.Validate("CREATE INDEX [a] ON [dbo].[t] ([" + new string('x', 5000) + "])").Ok);
}

public class LiteralRedactorTests
{
    [Fact]
    public void String_and_number_literals_are_replaced_but_structure_is_kept()
    {
        var r = LiteralRedactor.Redact("SELECT Name, Email FROM dbo.Customer WHERE Email = 'jane.doe@corp.com' AND Id IN (42, 1007) AND Total > 99.95 AND Code = N'A''B' AND h = 0xDEADBEEF AND c = @p1 AND t2.col3 = 7");
        Assert.DoesNotContain("jane", r); Assert.DoesNotContain("1007", r); Assert.DoesNotContain("99.95", r); Assert.DoesNotContain("DEADBEEF", r); Assert.DoesNotContain("A''B", r);
        Assert.Contains("dbo.Customer", r); Assert.Contains("@p1", r); Assert.Contains("t2.col3", r); Assert.Contains("Email = '?'", r);
    }

    [Fact]
    public void Long_text_is_truncated_and_whitespace_collapsed()
    {
        var r = LiteralRedactor.Redact("SELECT\n   a\n FROM t WHERE x = '" + new string('z', 4000) + "'", maxLength: 100);
        Assert.StartsWith("SELECT a FROM t", r);
        Assert.True(r.Length < 140);
        Assert.Equal("", LiteralRedactor.Redact(null));
    }
}

public class HealthEvaluatorTests
{
    private static readonly MonitorOptions O = new();
    private static Dictionary<string, object?> M(params (string, object?)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact] public void Quiet_server_is_ok() => Assert.Equal("ok", HealthEvaluator.Evaluate(M(("cpu_pct", 12), ("blocked_requests", 0), ("ple_sec", 9000), ("min_disk_free_pct", 60.5m)), O, false).State);

    [Fact]
    public void Thresholds_decide_warn_and_crit()
    {
        Assert.Equal("warn", HealthEvaluator.Evaluate(M(("cpu_pct", 80)), O, false).State);
        Assert.Equal("crit", HealthEvaluator.Evaluate(M(("cpu_pct", 95)), O, false).State);
        Assert.Equal("warn", HealthEvaluator.Evaluate(M(("blocked_requests", 1)), O, false).State);
        Assert.Equal("crit", HealthEvaluator.Evaluate(M(("blocked_requests", 5)), O, false).State);
        Assert.Equal("crit", HealthEvaluator.Evaluate(M(("longest_request_sec", 4000)), O, false).State);
        Assert.Equal("crit", HealthEvaluator.Evaluate(M(("min_disk_free_pct", 4)), O, false).State);
        Assert.Equal("crit", HealthEvaluator.Evaluate(M(("db_not_online", 1)), O, false).State);
        Assert.Equal("warn", HealthEvaluator.Evaluate(M(("dbs_missing_backup", 2)), O, false).State);
    }

    [Fact]
    public void Worst_condition_wins_and_every_reason_is_listed()
    {
        var (state, alerts) = HealthEvaluator.Evaluate(M(("cpu_pct", 80), ("blocked_requests", 9), ("failed_jobs_24h", 1)), O, false);
        Assert.Equal("crit", state);
        Assert.Equal(3, alerts.Count);
    }

    [Fact]
    public void Azure_resource_limits_and_missing_values_are_handled()
    {
        Assert.Equal("crit", HealthEvaluator.Evaluate(M(("data_io_pct", 97)), O, true).State);
        Assert.Equal("warn", HealthEvaluator.Evaluate(M(("log_write_pct", 80)), O, true).State);
        Assert.Equal("ok", HealthEvaluator.Evaluate(M(("ple_sec", 10)), O, true).State);          // PLE is not meaningful on Azure SQL Database
        Assert.Equal("ok", HealthEvaluator.Evaluate(M(("cpu_pct", null), ("blocked_requests", null)), O, false).State);
    }
}

public class PermissionErrorTests
{
    [Fact]
    public void Non_sql_errors_are_not_permission_errors()
    {
        Assert.False(MonitorService.IsPermissionError(new InvalidOperationException("x")));
        Assert.False(MonitorService.IsPermissionError(new TimeoutException()));
        Assert.Equal("boom", MonitorService.FriendlyError(new InvalidOperationException("boom")));
    }
}

public class MonitorQueryLibraryTests
{
    private static readonly HashSet<string> KnownParameters = new(StringComparer.OrdinalIgnoreCase)
        { "@top", "@sort", "@hours", "@minPages", "@includeSleeping", "@fullHours", "@logMinutes", "@search" };

    [Fact]
    public void Every_panel_has_sql_on_at_least_one_platform_and_no_placeholder_is_left()
    {
        foreach (var p in MonitorQueries.Panels)
        {
            var texts = Enum.GetValues<SqlPlatform>().Select(pl => MonitorQueries.Get(p.Key, pl)).Where(t => t is not null).ToList();
            Assert.True(texts.Count > 0, $"panel {p.Key} has no SQL");
            foreach (var t in texts) Assert.DoesNotContain("__", t!);
        }
        foreach (var k in new[] { "fleetSessions", "fleetTran", "fleetCore", "fleetExtras", "identity" })
            foreach (var pl in Enum.GetValues<SqlPlatform>())
            {
                var t = MonitorQueries.Get(k, pl);
                Assert.NotNull(t); Assert.DoesNotContain("__", t!);
            }
    }

    [Fact]
    public void Queries_only_reference_parameters_the_app_supplies()
    {
        var supplied = MonitorQueries.BuildParameters(new Dictionary<string, string?>()).Select(p => p.ParameterName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Subset(supplied, KnownParameters);
        var keys = MonitorQueries.Panels.Select(p => p.Key).Concat(new[] { "fleetSessions", "fleetTran", "fleetCore", "fleetExtras" });
        foreach (var key in keys)
            foreach (var pl in Enum.GetValues<SqlPlatform>())
            {
                var sql = MonitorQueries.Get(key, pl);
                if (sql is null) continue;
                // DECLARE @a int, @b int;  declares several variables in one statement.
                var declared = Regex.Matches(sql, @"DECLARE\s+([^;=]+)", RegexOptions.IgnoreCase)
                    .SelectMany(m => Regex.Matches(m.Groups[1].Value, @"@\w+").Select(x => x.Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var withoutLiterals = Regex.Replace(sql, @"N?'(?:[^']|'')*'", "''");   // '@timestamp' inside an XQuery string is not a T-SQL variable
                var used = Regex.Matches(withoutLiterals, @"(?<![@\w])@(?!@)\w+").Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase);
                // @cpu / @cpu_total are DECLAREd inside __CPU__ and so are caught above; anything else must be supplied.
                foreach (var u in used) Assert.True(declared.Contains(u) || supplied.Contains(u), $"{key}/{pl} uses unknown {u}");
            }
    }

    [Fact]
    public void Panel_sql_is_read_only()
    {
        foreach (var p in MonitorQueries.Panels)
            foreach (var pl in Enum.GetValues<SqlPlatform>())
            {
                var sql = MonitorQueries.Get(p.Key, pl);
                if (sql is null) continue;
                // errorLog uses a temp table + xp_readerrorlog on purpose; the rest must not contain a write keyword.
                if (p.Key == "errorLog") continue;
                Assert.Null(ConsoleGuard.FindWriteKeyword(sql));
            }
    }

    [Fact]
    public void Parameters_are_clamped_and_a_hostile_sort_is_ignored()
    {
        var ps = MonitorQueries.BuildParameters(new Dictionary<string, string?>
            { ["top"] = "999999", ["sort"] = "cpu; DROP TABLE x", ["hours"] = "-5", ["search"] = new string('a', 500), ["includeSleeping"] = "7" });
        object? V(string n) => ps.First(p => p.ParameterName == n).Value;
        Assert.Equal(200, V("@top"));
        Assert.Equal("cpu", V("@sort"));
        Assert.Equal(1, V("@hours"));
        Assert.Equal(1, V("@includeSleeping"));
        Assert.Equal(100, ((string)V("@search")!).Length);
    }

    [Theory]
    [InlineData(5, SqlPlatform.AzureDb)] [InlineData(8, SqlPlatform.ManagedInstance)] [InlineData(3, SqlPlatform.OnPrem)] [InlineData(2, SqlPlatform.OnPrem)]
    public void Platform_is_taken_from_the_engine_edition(int edition, SqlPlatform expected) => Assert.Equal(expected, SqlPlatformInfo.FromEngineEdition(edition));

    [Fact]
    public void Azure_sql_database_uses_its_own_dmvs()
    {
        Assert.Contains("sys.dm_db_wait_stats", MonitorQueries.Get("waits", SqlPlatform.AzureDb));
        Assert.Contains("sys.dm_os_wait_stats", MonitorQueries.Get("waits", SqlPlatform.OnPrem));
        Assert.Null(MonitorQueries.Get("agentJobs", SqlPlatform.AzureDb));
        Assert.NotNull(MonitorQueries.Get("agentJobs", SqlPlatform.ManagedInstance));
    }
}

public class TuningAdvisorTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly ConnectionProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly FakeClaude _claude = new();

    public TuningAdvisorTests()
    {
        var name = Guid.NewGuid().ToString();
        _sp = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name))
            .BuildServiceProvider();
    }

    public void Dispose() => _sp.Dispose();

    private sealed class FakeClaude : IClaudeClient
    {
        public Func<string, string>? Reply { get; set; }
        public List<(string Key, string Model, string System, string User)> Calls { get; } = new();
        public Task<string> CompleteAsync(string apiKey, string model, string system, string user, int maxTokens, CancellationToken ct)
        {
            Calls.Add((apiKey, model, system, user));
            return Task.FromResult(Reply?.Invoke(user) ?? "{}");
        }
    }

    private (TuningAdvisor Advisor, AppDbContext Db) Build(bool allowChanges = false)
    {
        var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!db.TargetDatabases.Any())
        {
            db.TargetDatabases.Add(new TargetDatabase
            {
                Id = 1, Name = "Prod", MonitorEnabled = true, MonitorGroup = "Production", AllowChanges = allowChanges,
                ConnectionStringProtected = _protector.Protect("Server=tcp:127.0.0.1,1;Database=salesdb;User ID=u;Password=p;Encrypt=False;Connect Timeout=1;")
            });
            db.SaveChanges();
        }
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var opt = Options.Create(new MonitorOptions());
        var targets = new MonitorTargets(_sp.GetRequiredService<IServiceScopeFactory>(), _protector, cfg, opt);
        var advisor = new TuningAdvisor(db, targets, new MonitorService(targets, opt), new AiConfig(db, _protector, cfg), _claude,
            new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), opt, NullLogger<TuningAdvisor>.Instance);
        return (advisor, db);
    }

    private const string Reply = """
        Here is my analysis:
        ```json
        {"summary":"Two problems.","overallRisk":"medium","recommendations":[
          {"id":"r1","title":"Index orders","category":"index","priority":"high","rationale":"scans","evidence":"reads 9M","expectedBenefit":"fast","risk":"low",
           "script":"CREATE NONCLUSTERED INDEX [IX_o] ON [dbo].[Orders] ([CustomerId]) WITH (ONLINE = ON)","rollback":"DROP INDEX [IX_o] ON [dbo].[Orders]",
           "applied":true,"applicable":true,"applyResult":"model says done"},
          {"id":"r1","title":"Drop unused","category":"index","priority":"low","rationale":"unused","script":"DROP INDEX [IX_old] ON [dbo].[Orders]"},
          {"id":"","title":"Rewrite query","category":"query","priority":"medium","rationale":"use a join","script":""},
          {"id":"r9","title":"Sneaky","category":"index","priority":"high","rationale":"x","script":"UPDATE STATISTICS [dbo].[t] WITH FULLSCAN; DROP TABLE [dbo].[t]"}
        ]}
        ```
        """;

    [Fact]
    public void The_reply_is_parsed_and_the_application_not_the_model_decides_what_can_be_applied()
    {
        var report = TuningAdvisor.ParseReport(Reply);
        Assert.Equal("Two problems.", report.Summary);
        Assert.Equal(4, report.Recommendations.Count);
        Assert.Equal(report.Recommendations.Count, report.Recommendations.Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());   // duplicate / empty ids repaired

        var index = report.Recommendations[0];
        Assert.True(index.Applicable); Assert.Equal("CREATE INDEX", index.ScriptKind);
        Assert.False(index.Applied); Assert.Null(index.ApplyResult);                                  // model claims are ignored

        Assert.False(report.Recommendations[1].Applicable);                                           // DROP INDEX is advice only
        Assert.NotNull(report.Recommendations[1].ValidationNote);
        Assert.False(report.Recommendations[2].Applicable);                                           // no script
        Assert.False(report.Recommendations[3].Applicable);                                           // smuggled second statement
    }

    [Theory]
    [InlineData("no json here")]
    [InlineData("{ not valid json")]
    public void Garbage_replies_fail_clearly(string text) => Assert.Throws<JsonException>(() => TuningAdvisor.ParseReport(text));

    [Fact]
    public void At_most_twelve_recommendations_are_kept()
    {
        var recs = string.Join(",", Enumerable.Range(1, 20).Select(i => $"{{\"id\":\"r{i}\",\"title\":\"t{i}\"}}"));
        Assert.Equal(12, TuningAdvisor.ParseReport("{\"summary\":\"s\",\"recommendations\":[" + recs + "]}").Recommendations.Count);
    }

    private async Task<long> SeedRunAsync(AppDbContext db, string script, string id = "r1")
    {
        var run = new TuningRun
        {
            TargetId = 1, TargetName = "Prod", DatabaseName = "salesdb", Status = "Completed",
            RecommendationsJson = JsonSerializer.Serialize(new[] { new TuningRecommendation { Id = id, Title = "t", Script = script, Applicable = true, ScriptKind = "CREATE INDEX" } })
        };
        db.TuningRuns.Add(run); await db.SaveChangesAsync();
        return run.Id;
    }

    private const string GoodScript = "CREATE NONCLUSTERED INDEX [IX_o] ON [dbo].[Orders] ([CustomerId])";

    [Fact]
    public async Task Apply_is_refused_when_the_server_does_not_allow_changes_and_the_refusal_is_audited()
    {
        var (advisor, db) = Build(allowChanges: false);
        var runId = await SeedRunAsync(db, GoodScript);
        var (ok, message) = await advisor.ApplyAsync("admin", runId, "r1", confirmed: true, CancellationToken.None);
        Assert.False(ok);
        Assert.Contains("switched off", message);
        var audit = await db.MonitorAudit.SingleAsync();
        Assert.Equal("AiApply", audit.Action); Assert.False(audit.Success); Assert.Equal("admin", audit.UserName);
        Assert.False(TuningAdvisor.ReadRecommendations((await db.TuningRuns.FindAsync(runId))!).Single().Applied);
    }

    [Fact]
    public async Task Apply_needs_explicit_confirmation()
    {
        var (advisor, db) = Build(allowChanges: true);
        var runId = await SeedRunAsync(db, GoodScript);
        var (ok, message) = await advisor.ApplyAsync("admin", runId, "r1", confirmed: false, CancellationToken.None);
        Assert.False(ok); Assert.Contains("Confirm", message);
        Assert.Empty(db.MonitorAudit);   // nothing reached the server
    }

    [Fact]
    public async Task A_tampered_script_in_the_database_is_revalidated_and_never_run()
    {
        var (advisor, db) = Build(allowChanges: true);
        var runId = await SeedRunAsync(db, "DROP TABLE [dbo].[Orders]");
        var (ok, message) = await advisor.ApplyAsync("admin", runId, "r1", confirmed: true, CancellationToken.None);
        Assert.False(ok);
        Assert.Contains("allowed", message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.MonitorAudit);
    }

    [Fact]
    public async Task Unknown_run_or_recommendation_is_reported()
    {
        var (advisor, db) = Build(allowChanges: true);
        Assert.False((await advisor.ApplyAsync("a", 999, "r1", true, CancellationToken.None)).Ok);
        var runId = await SeedRunAsync(db, GoodScript);
        Assert.Contains("not found", (await advisor.ApplyAsync("a", runId, "nope", true, CancellationToken.None)).Message);
    }

    [Fact]
    public async Task Run_without_an_api_key_fails_with_a_clear_message_and_never_calls_Claude()
    {
        var (advisor, db) = Build();
        var run = new TuningRun { TargetId = 1, TargetName = "Prod", DatabaseName = "salesdb", Status = "Queued" };
        db.TuningRuns.Add(run); await db.SaveChangesAsync();
        await advisor.ExecuteRunAsync(run.Id, CancellationToken.None);
        var saved = await db.TuningRuns.FindAsync(run.Id);
        Assert.Equal("Failed", saved!.Status);
        Assert.Contains("API key", saved.Error);
        Assert.Empty(_claude.Calls);
    }

    [Fact]
    public async Task Api_key_comes_from_settings_decrypted_and_configuration_overrides_it()
    {
        var (_, db) = Build();
        db.AiSettings.Add(new AiSettings { Id = 1, ApiKeyProtected = _protector.Protect("sk-ant-saved-key-0123456789"), Model = "claude-opus-5-5", RedactLiterals = false });
        await db.SaveChangesAsync();
        var empty = new ConfigurationBuilder().Build();
        var saved = await new AiConfig(db, _protector, empty).GetAsync(default);
        Assert.Equal("sk-ant-saved-key-0123456789", saved.ApiKey); Assert.Equal("claude-opus-5-5", saved.Model); Assert.True(saved.RedactLiterals);   // guardrails: always redacted, whatever was saved

        var overridden = await new AiConfig(db, _protector, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Ai:ApiKey"] = "sk-ant-from-config-0123456789" }).Build()).GetAsync(default);
        Assert.Equal("sk-ant-from-config-0123456789", overridden.ApiKey);
    }
}

public class QueryConsoleRefusalTests : IDisposable
{
    private readonly ServiceProvider _sp;
    private readonly ConnectionProtector _protector = new(new EphemeralDataProtectionProvider());

    public QueryConsoleRefusalTests()
    {
        var name = Guid.NewGuid().ToString();
        _sp = new ServiceCollection().AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)).BuildServiceProvider();
    }
    public void Dispose() => _sp.Dispose();

    private (QueryConsole Console, AppDbContext Db) Build(bool allowChanges)
    {
        var db = _sp.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();
        var existing = db.TargetDatabases.FirstOrDefault(t => t.Id == 1);
        if (existing is null)
        {
            db.TargetDatabases.Add(new TargetDatabase
            {
                Id = 1, Name = "Prod", MonitorEnabled = true, AllowChanges = allowChanges,
                // Port 1 on localhost: nothing listens, so a test that wrongly reaches the server fails fast instead of hanging.
                ConnectionStringProtected = _protector.Protect("Server=tcp:127.0.0.1,1;Database=salesdb;User ID=u;Password=p;Encrypt=False;Connect Timeout=1;")
            });
        }
        else existing.AllowChanges = allowChanges;
        db.SaveChanges();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SchedulerDb"] = "Server=x;Database=y;" }).Build();
        var opt = Options.Create(new MonitorOptions());
        var targets = new MonitorTargets(_sp.GetRequiredService<IServiceScopeFactory>(), _protector, cfg, opt);
        return (new QueryConsole(targets, new MonitorAuditor(db, NullLogger<MonitorAuditor>.Instance), opt), db);
    }

    [Fact]
    public async Task A_write_statement_is_refused_in_read_only_mode_and_audited()
    {
        var (console, db) = Build(allowChanges: true);
        var r = await console.RunAsync("admin", 1, "salesdb", "DELETE FROM Orders", allowChanges: false, default);
        Assert.NotNull(r.Blocked); Assert.Contains("DELETE", r.Blocked);
        var a = await db.MonitorAudit.SingleAsync();
        Assert.False(a.Success); Assert.Equal("DELETE FROM Orders", a.Statement);
    }

    [Fact]
    public async Task Changes_need_the_server_gate_not_just_the_checkbox()
    {
        var (console, db) = Build(allowChanges: false);
        var r = await console.RunAsync("admin", 1, null, "UPDATE Orders SET a = 1", allowChanges: true, default);
        Assert.Contains("switched off", r.Blocked);
        Assert.False((await db.MonitorAudit.SingleAsync()).Success);
    }

    [Theory]
    [InlineData("EXEC xp_cmdshell 'dir'")]
    [InlineData("SHUTDOWN")]
    [InlineData("DROP DATABASE salesdb")]
    public async Task Catastrophic_statements_are_refused_even_with_changes_allowed(string sql)
    {
        var (console, _) = Build(allowChanges: true);
        var r = await console.RunAsync("admin", 1, null, sql, allowChanges: true, default);
        Assert.Contains("never allowed", r.Blocked);
    }

    [Fact]
    public async Task Kill_is_gated_and_protects_system_sessions()
    {
        var (console, db) = Build(allowChanges: false);
        Assert.Contains("switched off", (await console.KillSessionAsync("admin", 1, 100, default)).Blocked);
        var (console2, _) = Build(allowChanges: true);
        Assert.Contains("system sessions", (await console2.KillSessionAsync("admin", 1, 20, default)).Blocked);
        Assert.Equal(2, await db.MonitorAudit.CountAsync());
    }

    [Fact]
    public async Task Missing_server_and_empty_or_oversized_input_are_reported()
    {
        var (console, _) = Build(allowChanges: false);
        Assert.Equal("Server not found.", (await console.RunAsync("a", 77, null, "SELECT 1", false, default)).Error);
        Assert.NotNull((await console.RunAsync("a", 1, null, "   ", false, default)).Error);
        Assert.Contains("too long", (await console.RunAsync("a", 1, null, new string('x', 200_001), false, default)).Error);
    }
}

public class ClaudeClientTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen = request; Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond(request);
        }
    }
    private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, disposeHandler: false); }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Sends_the_documented_request_and_returns_the_text_blocks()
    {
        var h = new Handler(_ => Json(HttpStatusCode.OK, "{\"content\":[{\"type\":\"text\",\"text\":\"Hel\"},{\"type\":\"tool_use\"},{\"type\":\"text\",\"text\":\"lo\"}]}"));
        var client = new ClaudeClient(new Factory(h), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Ai:BaseUrl"] = "https://claude.test/" }).Build());
        var text = await client.CompleteAsync("sk-ant-key", "claude-sonnet-5-5", "SYS", "USER", 123, default);
        Assert.Equal("Hello", text);
        Assert.Equal("https://claude.test/v1/messages", h.Seen!.RequestUri!.ToString());
        Assert.Equal("sk-ant-key", h.Seen.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", h.Seen.Headers.GetValues("anthropic-version").Single());
        using var doc = JsonDocument.Parse(h.Body!);
        Assert.Equal("claude-sonnet-5-5", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(123, doc.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("SYS", doc.RootElement.GetProperty("system").GetString());
        Assert.Equal("USER", doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "API key was rejected")]
    [InlineData((HttpStatusCode)429, "rate limit")]
    [InlineData(HttpStatusCode.BadRequest, "model: bad name")]
    public async Task Errors_become_readable_messages_without_leaking_the_key(HttpStatusCode code, string expected)
    {
        var h = new Handler(_ => Json(code, "{\"error\":{\"type\":\"x\",\"message\":\"model: bad name\"}}"));
        var client = new ClaudeClient(new Factory(h), new ConfigurationBuilder().Build());
        var ex = await Assert.ThrowsAsync<ClaudeApiException>(() => client.CompleteAsync("sk-ant-secret-key", "m", "s", "u", 10, default));
        Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sk-ant-secret-key", ex.Message);
        Assert.Equal((int)code, ex.StatusCode);
    }
}
