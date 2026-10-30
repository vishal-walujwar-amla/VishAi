using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

public class CounterMathTests
{
    private static readonly DateTime T0 = new(2026, 10, 26, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_normal_interval_gives_a_rate()
    {
        var r = CounterMath.Rate(new CounterReading(1000, T0, Start), new CounterReading(1600, T0.AddSeconds(60), Start));
        Assert.Equal(RateStatus.Ok, r.Status); Assert.Equal(10, r.PerSecond!.Value, 6); Assert.Equal(600, r.Delta);
    }

    [Fact]
    public void First_reading_has_no_rate() => Assert.Equal(RateStatus.NoPrevious, CounterMath.Rate(null, new CounterReading(5, T0, Start)).Status);

    [Fact]
    public void A_restart_is_not_turned_into_a_rate()
    {
        var r = CounterMath.Rate(new CounterReading(9_000_000, T0, Start), new CounterReading(120, T0.AddSeconds(60), Start.AddDays(25)));
        Assert.Equal(RateStatus.Restart, r.Status); Assert.Null(r.PerSecond);
    }

    [Fact]
    public void A_counter_that_went_down_without_a_restart_is_a_reset()
    {
        var r = CounterMath.Rate(new CounterReading(5000, T0, Start), new CounterReading(40, T0.AddSeconds(60), Start));   // e.g. DBCC SQLPERF(... CLEAR)
        Assert.Equal(RateStatus.Reset, r.Status); Assert.Null(r.PerSecond);
    }

    [Fact]
    public void Clock_going_backwards_or_standing_still_is_refused()
    {
        Assert.Equal(RateStatus.ClockSkew, CounterMath.Rate(new CounterReading(1, T0, Start), new CounterReading(2, T0, Start)).Status);
        Assert.Equal(RateStatus.ClockSkew, CounterMath.Rate(new CounterReading(1, T0, Start), new CounterReading(2, T0.AddSeconds(-5), Start)).Status);
    }

    [Fact]
    public void Missing_start_time_does_not_block_a_rate()
    {
        Assert.Equal(RateStatus.Ok, CounterMath.Rate(new CounterReading(1, T0, null), new CounterReading(61, T0.AddSeconds(60), null)).Status);
    }
}

public class SqlSanitizerTests
{
    [Theory]
    [InlineData("SELECT * FROM Customers WHERE Email = 'jane.doe@example.com' AND Id = 42", "SELECT * FROM Customers WHERE Email = '?' AND Id = ?")]
    [InlineData("UPDATE t SET name = N'O''Brien', n = 3.14 WHERE k = 0xDEADBEEF", "UPDATE t SET name = '?', n = ? WHERE k = ?")]
    [InlineData("SELECT 1 -- secret comment ssn 123-45-6789\nFROM t", "SELECT ? FROM t")]
    [InlineData("SELECT /* card 4111111111111111 */ a FROM t", "SELECT a FROM t")]
    public void Literals_and_comments_are_masked(string input, string expected) => Assert.Equal(expected, SqlSanitizer.Normalize(input));

    [Fact]
    public void Identifiers_with_digits_are_kept()
    {
        var s = SqlSanitizer.Normalize("SELECT col1, [t2].x FROM dbo.Table3 WHERE @p1 = 5");
        Assert.Contains("col1", s); Assert.Contains("[t2]", s); Assert.Contains("Table3", s); Assert.Contains("@p1", s); Assert.Contains("= ?", s);
    }

    [Fact]
    public void Output_is_bounded_and_never_throws()
    {
        Assert.Equal(500, SqlSanitizer.Normalize(new string('x', 5000) + " 1").Length);
        Assert.Equal("", SqlSanitizer.Normalize(null)); Assert.Equal("", SqlSanitizer.Normalize("   "));
        Assert.DoesNotContain("password123", SqlSanitizer.Normalize("EXEC login 'user', 'password123'"));
    }
}

public class BlockingAnalyzerTests
{
    private static BlockRow R(int id, int blocker, long waitMs = 0, string? stmt = null, string? status = "suspended", int? tran = null) => new(id, blocker, waitMs, blocker == 0 ? null : "LCK_M_X", null, "Sales", "app", "host", "prog", status, tran, stmt);

    [Fact]
    public void One_head_with_a_chain_behind_it()
    {
        var chains = BlockingAnalyzer.Analyze(new[] { R(50, 0, status: "sleeping", tran: 900, stmt: "UPDATE t SET a = ?"), R(51, 50, 40000), R(52, 51, 35000), R(53, 50, 10000) });
        var c = Assert.Single(chains);
        Assert.Equal(50, c.Head.SessionId); Assert.Equal(3, c.BlockedCount); Assert.Equal(40000, c.MaxWaitMs); Assert.Equal(85000, c.TotalWaitMs); Assert.False(c.Cyclic);
        Assert.Equal(2, c.Blocked.Single(b => b.SessionId == 52).Depth);
    }

    [Fact]
    public void Two_independent_chains_are_two_heads_worst_first()
    {
        var chains = BlockingAnalyzer.Analyze(new[] { R(10, 0), R(11, 10, 5000), R(20, 0), R(21, 20, 90000) });
        Assert.Equal(new[] { 20, 10 }, chains.Select(c => c.Head.SessionId));
    }

    [Fact]
    public void A_blocker_missing_from_the_rows_is_still_the_head()
    {
        var chains = BlockingAnalyzer.Analyze(new[] { R(31, 30, 20000) });
        var c = Assert.Single(chains); Assert.Equal(30, c.Head.SessionId); Assert.Equal(1, c.BlockedCount);
    }

    [Fact]
    public void A_cycle_has_no_head_and_is_flagged()
    {
        var chains = BlockingAnalyzer.Analyze(new[] { R(60, 61, 1000), R(61, 60, 1000) });
        Assert.Contains(chains, c => c.Cyclic);
    }

    [Fact]
    public void Negative_blocker_ids_are_special_waits_not_sessions()
    {
        var chains = BlockingAnalyzer.Analyze(new[] { R(70, -2, 60000) });
        var c = Assert.Single(chains); Assert.True(c.Special); Assert.Equal(-2, c.Head.SessionId);
    }

    [Fact]
    public void A_session_blocked_by_itself_is_not_a_blocking_chain() => Assert.Empty(BlockingAnalyzer.Analyze(new[] { R(80, 80, 500) }));

    [Fact]
    public void No_rows_no_chains() => Assert.Empty(BlockingAnalyzer.Analyze(Array.Empty<BlockRow>()));
}

public class DeadlockParserTests
{
    private const string Report = """
        <event name="xml_deadlock_report" package="sqlserver" timestamp="2026-10-26T09:41:07.123Z">
          <data name="xml_report"><value>
            <deadlock>
              <victim-list><victimProcess id="process2a"/></victim-list>
              <process-list>
                <process id="process1f" spid="55" loginname="svc_orders" hostname="APP01" clientapp="OrdersApi" currentdbname="Sales" isolationlevel="read committed (2)" waitresource="KEY: 5:72057594038583296 (a1b2c3)">
                  <executionStack><frame procname="dbo.usp_UpdateOrder" line="12">UPDATE Orders SET Status = 'Shipped' WHERE CustomerEmail = 'jane.doe@example.com'</frame></executionStack>
                  <inputbuf>EXEC usp_UpdateOrder @id = 7</inputbuf>
                </process>
                <process id="process2a" spid="61" loginname="svc_billing" hostname="APP02" clientapp="Billing" currentdbname="Sales" isolationlevel="read committed (2)" waitresource="KEY: 5:72057594038583297 (d4e5f6)">
                  <executionStack><frame procname="dbo.usp_Bill" line="3">UPDATE Invoices SET Paid = 1 WHERE Id = 99</frame></executionStack>
                </process>
              </process-list>
              <resource-list>
                <keylock hobtid="1" dbid="5" objectname="Sales.dbo.Orders" indexname="PK_Orders" id="lock1" mode="X"><owner-list><owner id="process1f" mode="X"/></owner-list><waiter-list><waiter id="process2a" mode="U" requestType="wait"/></waiter-list></keylock>
                <keylock hobtid="2" dbid="5" objectname="Sales.dbo.Invoices" indexname="PK_Invoices" id="lock2" mode="X"><owner-list><owner id="process2a" mode="X"/></owner-list><waiter-list><waiter id="process1f" mode="U" requestType="wait"/></waiter-list></keylock>
              </resource-list>
            </deadlock>
          </value></data>
        </event>
        """;

    [Fact]
    public void A_deadlock_report_is_parsed_with_victim_objects_and_masked_statements()
    {
        var d = DeadlockParser.Parse(Report)!;
        Assert.Equal(2, d.Processes.Count); Assert.Equal(1, d.VictimCount); Assert.True(d.Processes.Single(p => p.Id == "process2a").Victim);
        Assert.Equal(new DateTime(2026, 10, 26, 9, 41, 7, 123, DateTimeKind.Utc), d.OccurredUtc!.Value.ToUniversalTime());
        Assert.Contains("Sales.dbo.Orders", d.Objects); Assert.Contains("Sales.dbo.Invoices", d.Objects); Assert.Equal("Sales", d.Databases);
        Assert.Contains("OrdersApi", string.Join(" ", d.Processes.Select(p => p.App)));
        Assert.DoesNotContain("jane.doe@example.com", d.ToJson()); Assert.DoesNotContain("jane.doe", d.Summary);
        Assert.Contains("Victim: session 61", d.Summary);
    }

    [Fact]
    public void Reading_the_same_event_again_gives_the_same_key_and_a_different_event_a_different_one()
    {
        var a = DeadlockParser.Parse(Report)!; var b = DeadlockParser.Parse(Report)!;
        Assert.Equal(a.Key, b.Key);
        var later = DeadlockParser.Parse(Report.Replace("09:41:07.123Z", "09:55:00.000Z"))!;
        Assert.NotEqual(a.Key, later.Key);
        Assert.Equal(32, a.Key.Length);
    }

    [Fact]
    public void Literals_changing_between_two_deadlocks_do_not_make_them_different_events_at_the_same_second()
    {
        var other = DeadlockParser.Parse(Report.Replace("jane.doe@example.com", "john@example.com"))!;
        Assert.Equal(DeadlockParser.Parse(Report)!.Key, other.Key);   // same moment, same shape: one event
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("not xml")] [InlineData("<event name=\"other\"><data/></event>")] [InlineData("<deadlock><process-list/></deadlock>")]
    public void Anything_that_is_not_a_deadlock_graph_is_refused_without_throwing(string? xml) => Assert.Null(DeadlockParser.Parse(xml));

    [Fact]
    public void A_bare_deadlock_element_without_the_event_wrapper_is_accepted()
    {
        var bare = Report[(Report.IndexOf("<deadlock>", StringComparison.Ordinal))..(Report.IndexOf("</deadlock>", StringComparison.Ordinal) + "</deadlock>".Length)];
        var d = DeadlockParser.Parse(bare, new DateTime(2026, 10, 26, 9, 0, 0, DateTimeKind.Utc))!;
        Assert.Equal(2, d.Processes.Count); Assert.NotNull(d.OccurredUtc);
    }
}

public class PerformanceEvaluatorTests
{
    private static readonly PerformancePolicy P = new();

    [Fact]
    public void Sustained_needs_every_recent_sample_beyond_the_threshold()
    {
        Assert.Equal("Info", PerformanceEvaluator.SustainedLevel(new double[] { 99, 99, 50, 99, 99 }, 3, 85, 95));   // one dip in the last three breaks it
        Assert.Equal("Warning", PerformanceEvaluator.SustainedLevel(new double[] { 10, 90, 91, 92 }, 3, 85, 95));
        Assert.Equal("Critical", PerformanceEvaluator.SustainedLevel(new double[] { 96, 97, 99 }, 3, 85, 95));
        Assert.Equal("Info", PerformanceEvaluator.SustainedLevel(new double[] { 99, 99 }, 3, 85, 95));                // not enough samples is never an alert
        Assert.Equal("Warning", PerformanceEvaluator.SustainedLevel(new double[] { 100, 120 }, 2, 300, 100, higherIsWorse: false));    // lower is worse: both at or below 300, not both at or below 100
        Assert.Equal("Critical", PerformanceEvaluator.SustainedLevel(new double[] { 90, 100 }, 2, 300, 100, higherIsWorse: false));
    }

    [Fact]
    public void Cpu_alerts_only_after_five_high_samples()
    {
        Assert.Null(PerformanceEvaluator.Cpu(new double[] { 90, 90, 90, 90 }, P));
        var w = PerformanceEvaluator.Cpu(new double[] { 20, 90, 91, 92, 93, 94 }, P)!; Assert.Equal("Warning", w.Severity); Assert.Equal(RuleIds.PerfCpu, w.RuleId);
        Assert.Equal("Critical", PerformanceEvaluator.Cpu(new double[] { 96, 97, 98, 99, 100 }, P)!.Severity);
        Assert.Null(PerformanceEvaluator.Cpu(new double[] { 99, 99, 99, 99, 40 }, P));
    }

    [Fact]
    public void Memory_grants_pending_and_threadpool()
    {
        Assert.Null(PerformanceEvaluator.GrantsPending(new double[] { 0, 0, 5 }, P));
        Assert.Equal("Warning", PerformanceEvaluator.GrantsPending(new double[] { 1, 2, 1 }, P)!.Severity);
        Assert.Equal("Critical", PerformanceEvaluator.GrantsPending(new double[] { 12, 15, 11 }, P)!.Severity);
        Assert.Null(PerformanceEvaluator.ThreadPool(new double[] { 0, 5, 9 }, P));
        Assert.Equal("Critical", PerformanceEvaluator.ThreadPool(new double[] { 3, 5, 9 }, P)!.Severity);
    }

    [Fact]
    public void Page_life_expectancy_is_judged_against_the_buffer_pool_size_and_marked_low_confidence()
    {
        Assert.Equal(300, PerformanceEvaluator.ExpectedPle(2)); Assert.Equal(1500, PerformanceEvaluator.ExpectedPle(20)); Assert.Equal(6000, PerformanceEvaluator.ExpectedPle(80));
        var issue = PerformanceEvaluator.PageLife(new double[] { 200, 210, 190, 180, 150 }, 64, P)!;     // 64 GB -> guideline 4800 s
        Assert.Equal("Low", issue.Confidence); Assert.Equal(RuleIds.PerfPle, issue.RuleId);
        Assert.Null(PerformanceEvaluator.PageLife(new double[] { 9000, 9000, 9000, 9000, 9000 }, 64, P));
        Assert.Null(PerformanceEvaluator.PageLife(new double[] { 1, 1, 1, 1, 1 }, 0, P));
        Assert.Null(PerformanceEvaluator.PageLife(new double[] { 1, 1, 1, 1, 1 }, 64, new PerformancePolicy { PleEnabled = false }));
    }

    [Fact]
    public void Io_latency_ignores_quiet_intervals_and_uses_different_limits_for_data_and_log()
    {
        Assert.Null(PerformanceEvaluator.IoLatency("Sales data", false, new double[] { 80, 90, 95 }, 20, P));            // 20 operations: noise
        Assert.Equal("Critical", PerformanceEvaluator.IoLatency("Sales data", false, new double[] { 80, 90, 95 }, 5000, P)!.Severity);
        Assert.Equal("Warning", PerformanceEvaluator.IoLatency("Sales data", false, new double[] { 25, 30, 22 }, 5000, P)!.Severity);
        Assert.Null(PerformanceEvaluator.IoLatency("Sales log", true, new double[] { 5, 6, 7 }, 5000, P));
        Assert.Equal("Warning", PerformanceEvaluator.IoLatency("Sales log", true, new double[] { 12, 14, 11 }, 5000, P)!.Severity);
    }

    [Theory]
    [InlineData(50, null)] [InlineData(80, "Warning")] [InlineData(89.9, "Warning")] [InlineData(90, "Critical")]
    public void Log_and_tempdb_thresholds(double used, string? expected)
    {
        Assert.Equal(expected, PerformanceEvaluator.LogUsed("Sales", used, "LOG_BACKUP", P)?.Severity);
        Assert.Equal(expected, PerformanceEvaluator.TempDb(used, P)?.Severity);
    }

    [Fact]
    public void Log_issue_names_what_the_log_is_waiting_for()
    {
        Assert.Contains("LOG_BACKUP", PerformanceEvaluator.LogUsed("Sales", 95, "LOG_BACKUP", P)!.Summary);
        Assert.DoesNotContain("waiting for", PerformanceEvaluator.LogUsed("Sales", 95, "NOTHING", P)!.Summary);
    }

    [Fact]
    public void Blocking_levels_follow_the_longest_wait_and_carry_a_sanitized_statement_only()
    {
        BlockingChain Chain(long ms) => new(new BlockRow(50, 0, 0, null, null, "Sales", "svc", "h", "p", "sleeping", 1200, "UPDATE t SET a = ?"), false, false, new() { new BlockedSession(51, 50, ms, "LCK_M_X", null, "Sales", "u", null, 1) });
        Assert.Null(PerformanceEvaluator.Blocking(new[] { Chain(10_000) }, P));
        Assert.Equal("Warning", PerformanceEvaluator.Blocking(new[] { Chain(45_000) }, P)!.Severity);
        var crit = PerformanceEvaluator.Blocking(new[] { Chain(200_000) }, P)!;
        Assert.Equal("Critical", crit.Severity); Assert.Equal("UPDATE t SET a = ?", crit.Observed["Statement (sanitized)"]);
        Assert.Null(PerformanceEvaluator.Blocking(Array.Empty<BlockingChain>(), P));
    }

    [Fact]
    public void Long_open_transactions_and_deadlock_rates()
    {
        Assert.Null(PerformanceEvaluator.LongTransaction(55, "u", "Sales", 600, P));
        Assert.Equal("Warning", PerformanceEvaluator.LongTransaction(55, "u", "Sales", 2400, P)!.Severity);
        Assert.Equal("Critical", PerformanceEvaluator.LongTransaction(55, "u", "Sales", 9000, P)!.Severity);
        Assert.Null(PerformanceEvaluator.Deadlocks(2, 60, P));
        Assert.Equal("Warning", PerformanceEvaluator.Deadlocks(3, 60, P)!.Severity);
        Assert.Equal("Critical", PerformanceEvaluator.Deadlocks(10, 60, P)!.Severity);
        Assert.Equal("Critical", PerformanceEvaluator.Deadlocks(5, 30, P)!.Severity);   // 5 in half an hour is 10 per hour
    }

    [Fact]
    public void Performance_policy_validation_rejects_inconsistent_thresholds()
    {
        Assert.Null(PolicyResolver.Validate("performance", new PerformancePolicy()));
        Assert.NotNull(PolicyResolver.Validate("performance", new PerformancePolicy { CpuWarnPct = 95, CpuCritPct = 85 }));
        Assert.NotNull(PolicyResolver.Validate("performance", new PerformancePolicy { BlockingWarnSeconds = 100, BlockingCritSeconds = 50 }));
        Assert.NotNull(PolicyResolver.Validate("performance", new PerformancePolicy { DeadlockWindowMinutes = 1 }));
        Assert.NotNull(PolicyResolver.Validate("performance", new PerformancePolicy { CpuSustainedSamples = 0 }));
    }
}

public class AdvisorTests
{
    private static readonly PerformancePolicy P = new();
    private static readonly DateTime Now = new(2026, 10, 26, 10, 0, 0, DateTimeKind.Utc);

    // ---------------------------------------------------------------- queries
    private static QuerySnap Q(string h, DateTime at, long exec, long cpu, long reads = 0, DateTime? planCreated = null, DateTime? start = null, long elapsed = 0) =>
        new(h, "Sales", exec, cpu, elapsed == 0 ? cpu : elapsed, reads, 0, 0, planCreated ?? at.AddDays(-5), start ?? new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), at, "SELECT ? FROM t");

    [Fact]
    public void Deltas_are_differences_between_samples()
    {
        var d = QueryAnalyzer.Deltas(new[] { Q("a", Now, 100, 10_000), Q("a", Now.AddMinutes(5), 160, 16_000), Q("a", Now.AddMinutes(10), 200, 20_000) }).Single();
        Assert.Equal(100, d.Exec); Assert.Equal(10_000, d.CpuMs); Assert.Equal(0, d.SkippedIntervals);
    }

    [Fact]
    public void A_restart_skips_the_interval_unless_the_plan_is_new_since_the_last_sample()
    {
        var restart = new DateTime(2026, 10, 26, 10, 3, 0, DateTimeKind.Utc);
        var old = QueryAnalyzer.Deltas(new[] { Q("a", Now, 5000, 500_000), Q("a", Now.AddMinutes(5), 30, 3000, planCreated: restart.AddDays(-9), start: restart) }).SingleOrDefault();
        Assert.Null(old);   // nothing countable: no negative numbers, no giant ones
        var fresh = QueryAnalyzer.Deltas(new[] { Q("a", Now, 5000, 500_000), Q("a", Now.AddMinutes(5), 30, 3000, planCreated: restart.AddMinutes(1), start: restart) }).Single();
        Assert.Equal(30, fresh.Exec); Assert.Equal(3000, fresh.CpuMs);   // the plan is new: everything it did happened in the interval
    }

    [Fact]
    public void A_cleared_plan_cache_without_restart_is_a_reset_not_a_negative()
    {
        var d = QueryAnalyzer.Deltas(new[] { Q("a", Now, 900, 90_000), Q("a", Now.AddMinutes(5), 10, 1000, planCreated: Now.AddMinutes(-60)), Q("a", Now.AddMinutes(10), 40, 4000, planCreated: Now.AddMinutes(-60)) }).Single();
        Assert.Equal(30, d.Exec); Assert.Equal(3000, d.CpuMs); Assert.Equal(1, d.SkippedIntervals);
        Assert.All(new[] { d.Exec, d.CpuMs, d.Reads }, v => Assert.True(v >= 0));
    }

    [Fact]
    public void One_query_using_most_of_the_cpu_is_reported_but_a_small_one_is_not()
    {
        var deltas = new List<QueryDelta> { new("big", "Sales", 1000, 400_000, 400_000, 5_000_000, 0, "SELECT ? FROM Orders", 0), new("x", "Sales", 50, 60_000, 60_000, 1000, 0, "t", 0), new("y", "Sales", 50, 40_000, 40_000, 1000, 0, "t", 0) };
        var (dom, _) = QueryAnalyzer.Analyze(deltas, P);
        Assert.NotNull(dom); Assert.Equal(RuleIds.QueryDominant, dom!.RuleId); Assert.Contains("80%", dom.Title);
        Assert.DoesNotContain("jane", dom.Summary);
        var tiny = new List<QueryDelta> { new("big", "Sales", 10, 5_000, 5_000, 100, 0, "t", 0), new("x", "Sales", 10, 1_000, 1_000, 100, 0, "t", 0) };
        Assert.Null(QueryAnalyzer.Analyze(tiny, P).Dominant);   // 83% of a tiny total: below the absolute minimum
    }

    [Fact]
    public void Heavy_read_and_slow_queries_become_advisories_with_enough_executions()
    {
        var deltas = new List<QueryDelta> { new("reads", "Sales", 50, 10_000, 12_000, 50 * 500_000L, 0, "t", 0), new("few", "Sales", 3, 1000, 1000, 3 * 900_000L, 0, "t", 0), new("slow", "Sales", 20, 20_000, 20 * 8_000L, 100, 0, "t", 0) };
        var (_, advice) = QueryAnalyzer.Analyze(deltas, P);
        Assert.Contains(advice, a => a.RuleId == RuleIds.QueryReads && a.Object == "reads");
        Assert.DoesNotContain(advice, a => a.Object == "few");
        Assert.Contains(advice, a => a.RuleId == RuleIds.QuerySlow && a.Object == "slow");
        Assert.All(advice, a => Assert.Equal("Info", a.Severity));
    }

    // ---------------------------------------------------------------- indexes
    private static MissingIndexRow Miss(long seeks = 5000, double cost = 20, double impact = 90) => new("Sales", "dbo", "Orders", "[CustomerId]", "[OrderDate]", "[Total], [Status]", seeks, 0, cost, impact, Now);
    private static IndexDef Def(string name, string[] keys, string[] inc = null!, bool unique = false, bool pk = false, bool clustered = false, double mb = 100, string? filter = null, string type = "NONCLUSTERED") =>
        new("Sales", "dbo", "Orders", name, keys, inc ?? Array.Empty<string>(), unique, pk, false, false, clustered, filter, type, mb, 1_000_000);

    [Fact]
    public void A_missing_index_over_the_threshold_gets_a_reviewable_script()
    {
        var a = Assert.Single(IndexAdvisor.Missing(new[] { Miss() }, Array.Empty<IndexDef>(), 30, P));
        Assert.Equal(RuleIds.IndexMissing, a.RuleId); Assert.Equal("Medium", a.Confidence); Assert.Equal(20 * 90 * 5000, a.Score);
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_Orders_CustomerId_OrderDate] ON [dbo].[Orders] ([CustomerId], [OrderDate]) INCLUDE ([Total], [Status]);", a.Script);
        Assert.StartsWith("-- Review first", a.Script);
        Assert.Contains(a.Inference, i => i.Contains("do not look at your existing indexes"));
    }

    [Fact]
    public void Weak_or_rare_requests_and_short_observation_do_not_become_recommendations_or_get_low_confidence()
    {
        Assert.Empty(IndexAdvisor.Missing(new[] { Miss(seeks: 10) }, Array.Empty<IndexDef>(), 30, P));
        Assert.Empty(IndexAdvisor.Missing(new[] { Miss(seeks: 200, cost: 1, impact: 5) }, Array.Empty<IndexDef>(), 30, P));
        Assert.Equal("Low", IndexAdvisor.Missing(new[] { Miss() }, Array.Empty<IndexDef>(), 1, P).Single().Confidence);
    }

    [Fact]
    public void An_existing_index_with_the_same_leading_column_is_offered_as_the_alternative()
    {
        var a = IndexAdvisor.Missing(new[] { Miss() }, new[] { Def("IX_Orders_Customer", new[] { "CustomerId" }) }, 30, P).Single();
        Assert.Equal("Low", a.Confidence); Assert.Contains(a.ExtraAlternatives!, x => x.Contains("IX_Orders_Customer"));
    }

    [Fact]
    public void Generated_scripts_quote_hostile_names()
    {
        var evil = new MissingIndexRow("Sales", "dbo", "Ord]ers; DROP TABLE x;--", "[Cu]stomer]", null, null, 5000, 0, 20, 90, Now);
        var s = IndexAdvisor.Missing(new[] { evil }, Array.Empty<IndexDef>(), 30, P).Single().Script!;
        Assert.Contains("[Ord]]ers; DROP TABLE x;--]", s);
        Assert.Throws<ArgumentException>(() => Ident.Q("bad\nname"));
        Assert.Equal("[a]]b]", Ident.Q("a]b"));
    }

    [Fact]
    public void Unused_index_needs_enough_uptime_writes_and_size_and_is_never_a_key_or_clustered_index()
    {
        var defs = new[] { Def("IX_unused", new[] { "A" }), Def("PK_Orders", new[] { "Id" }, pk: true, unique: true, clustered: true), Def("UX_unique", new[] { "B" }, unique: true), Def("IX_small", new[] { "C" }, mb: 1), Def("IX_read", new[] { "D" }) };
        var usage = new[] { new IndexUsageRow("Sales", "dbo", "Orders", "IX_unused", 0, 0, 0, 50_000), new IndexUsageRow("Sales", "dbo", "Orders", "UX_unique", 0, 0, 0, 50_000), new IndexUsageRow("Sales", "dbo", "Orders", "IX_small", 0, 0, 0, 50_000), new IndexUsageRow("Sales", "dbo", "Orders", "IX_read", 40, 0, 0, 50_000) };
        var found = IndexAdvisor.Unused(defs, usage, 45, P);
        Assert.Equal("IX_unused", Assert.Single(found).Object!.Split('.').Last());
        Assert.Contains("DISABLE", found[0].Script); Assert.Contains("REBUILD", found[0].Script);
        Assert.Empty(IndexAdvisor.Unused(defs, usage, 3, P));    // three days of statistics prove nothing
    }

    [Fact]
    public void Exact_duplicates_are_reported_once_and_prefix_overlaps_with_medium_confidence()
    {
        var a = Def("IX_Orders_A", new[] { "CustomerId", "OrderDate" }, new[] { "Total" }); var b = Def("IX_Orders_B", new[] { "CustomerId", "OrderDate" }, new[] { "Total" });
        var dup = IndexAdvisor.Duplicates(new[] { a, b });
        var one = Assert.Single(dup); Assert.Equal("High", one.Confidence); Assert.Contains("IX_Orders_B", one.Object);   // the later name is the one to drop
        var narrow = Def("IX_Orders_Cust", new[] { "CustomerId" }); var wide = Def("IX_Orders_Cust_Date", new[] { "CustomerId", "OrderDate" });
        var prefix = Assert.Single(IndexAdvisor.Duplicates(new[] { narrow, wide })); Assert.Equal("Medium", prefix.Confidence); Assert.Contains("IX_Orders_Cust", prefix.Object);
        Assert.Empty(IndexAdvisor.Duplicates(new[] { Def("PK", new[] { "Id" }, pk: true, unique: true, clustered: true), Def("IX_other", new[] { "Other" }) }));
        Assert.Empty(IndexAdvisor.Duplicates(new[] { narrow, Def("IX_filtered", new[] { "CustomerId", "OrderDate" }, filter: "([Status]=(1))") }));   // different filter: not redundant
    }

    [Fact]
    public void Fragmentation_only_for_big_indexes_and_chooses_reorganize_or_rebuild()
    {
        var f = IndexAdvisor.Fragmentation(new[] { new IndexFragRow("Sales", "dbo", "Orders", "IX_a", 50_000, 45), new IndexFragRow("Sales", "dbo", "Orders", "IX_b", 50_000, 15), new IndexFragRow("Sales", "dbo", "Orders", "IX_c", 100, 90), new IndexFragRow("Sales", "dbo", "Orders", "IX_d", 50_000, 3) }, P);
        Assert.Equal(2, f.Count); Assert.Contains("REBUILD", f.Single(x => x.Object!.EndsWith("IX_a")).Script); Assert.Contains("REORGANIZE", f.Single(x => x.Object!.EndsWith("IX_b")).Script);
        Assert.All(f, x => Assert.Equal("Low", x.Confidence));
        Assert.False(new PerformancePolicy().FragmentationEnabled);   // reads index pages: off unless asked for
    }

    [Fact]
    public void Statistics_are_stale_only_when_both_modified_enough_and_old_enough()
    {
        var rows = new[] {
            new StatRow("Sales", "dbo", "Orders", "ST_old", 1_000_000, 400_000, Now.AddDays(-20), true), new StatRow("Sales", "dbo", "Orders", "ST_fresh", 1_000_000, 400_000, Now.AddDays(-1), true),
            new StatRow("Sales", "dbo", "Orders", "ST_quiet", 1_000_000, 1000, Now.AddDays(-40), true), new StatRow("Sales", "dbo", "Tiny", "ST_tiny", 100, 90, Now.AddDays(-40), true), new StatRow("Sales", "dbo", "Orders", "ST_never", 500_000, 300_000, null, false) };
        var found = IndexAdvisor.Statistics(rows, Now, P);
        Assert.Equal(new[] { "ST_never", "ST_old" }, found.Select(f => f.Object!.Split('.').Last()).OrderBy(x => x));
        Assert.Equal("Medium", found.Single(f => f.Object!.EndsWith("ST_never")).Confidence);   // auto-update is off: it will not fix itself
        Assert.Equal("Low", found.Single(f => f.Object!.EndsWith("ST_old")).Confidence);
    }

    // ---------------------------------------------------------------- configuration
    [Fact]
    public void Max_memory_suggestion_follows_the_documented_rule_of_thumb()
    {
        Assert.Equal((long)((16 - (1 + 4)) * 1024), ConfigAdvisor.SuggestedMaxMemoryMb(16 * 1024));
        Assert.Equal((long)((64 - (1 + 4 + 6)) * 1024), ConfigAdvisor.SuggestedMaxMemoryMb(64 * 1024));
        Assert.True(ConfigAdvisor.SuggestedMaxMemoryMb(2048) >= 1024);
    }

    [Theory]
    [InlineData(4, 1, 4)] [InlineData(8, 1, 8)] [InlineData(16, 1, 8)] [InlineData(32, 2, 8)] [InlineData(24, 4, 6)] [InlineData(2, 1, 2)]
    public void Maxdop_suggestion_follows_microsoft_guidance(int cpus, int numa, int expected) => Assert.Equal(expected, ConfigAdvisor.SuggestedMaxDop(cpus, numa));

    [Fact]
    public void Server_configuration_advice_has_scripts_with_rollback_and_skips_managed_instance_memory()
    {
        var c = new ServerConfig(2147483647, 0, 0, 5, false, 16, 16, 1, 32 * 1024);
        var all = ConfigAdvisor.Server(c, false);
        Assert.Contains(all, a => a.RuleId == RuleIds.ConfigMemory); Assert.Contains(all, a => a.RuleId == RuleIds.ConfigMaxDop); Assert.Contains(all, a => a.RuleId == RuleIds.ConfigCostThreshold);
        Assert.All(all, a => { Assert.Contains("Roll back", a.Script); Assert.StartsWith("-- Review first", a.Script); });
        Assert.DoesNotContain(ConfigAdvisor.Server(c, true), a => a.RuleId == RuleIds.ConfigMemory);
        Assert.Empty(ConfigAdvisor.Server(new ServerConfig(24000, 0, 4, 50, false, 8, 8, 1, 32 * 1024), false));      // sensible settings: nothing to say
    }

    [Fact]
    public void Database_option_advice_ignores_system_offline_and_read_only_databases()
    {
        var dbs = new[] {
            new DatabaseOptions("Bad", false, "ONLINE", true, true, "NONE", false, false, 100, false, false, false), new DatabaseOptions("Good", false, "ONLINE", false, false, "CHECKSUM", true, true, 160, false, true, false),
            new DatabaseOptions("master", true, "ONLINE", true, true, "NONE", false, false, 100, false, false, false), new DatabaseOptions("Off", false, "OFFLINE", true, true, "NONE", false, false, 100, false, false, false), new DatabaseOptions("RO", false, "ONLINE", true, true, "NONE", false, false, 100, false, false, true) };
        var found = ConfigAdvisor.Databases(dbs, 160);
        Assert.All(found, a => Assert.Equal("Bad", a.Database));
        Assert.True(found.Count >= 6);
        Assert.Contains(found, a => a.Script!.Contains("SET AUTO_SHRINK OFF")); Assert.Contains(found, a => a.Script!.Contains("PAGE_VERIFY CHECKSUM")); Assert.Contains(found, a => a.Script!.Contains("COMPATIBILITY_LEVEL = 160"));
        Assert.All(found, a => Assert.Contains("Roll back", a.Script));
        Assert.Equal(found.Count, found.Select(a => a.Key).Distinct().Count());
    }
}
