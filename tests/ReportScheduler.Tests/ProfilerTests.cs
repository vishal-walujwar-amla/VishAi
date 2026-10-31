using System.Security.Claims;
using ReportScheduler.Data;
using ReportScheduler.Pages;
using ReportScheduler.Services.Profiler;
using ReportScheduler.Services.Users;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Pure tests of the profiler: capture DDL, event parsing, call grouping, entity matching, diagnostics rules, fixes, workflow and access.</summary>
public class ProfilerTests
{
    private static XeCapabilities Cap(bool azure = false) => new()
    {
        Platform = azure ? "Azure SQL Database" : "SQL Server", DatabaseScoped = azure, DatabaseId = 7, DatabaseName = "Shop",
        Events = new(XeSessionBuilder.RequiredEvents.Concat(XeSessionBuilder.HelpfulEvents).Concat(XeSessionBuilder.OptionalEvents), StringComparer.OrdinalIgnoreCase),
        Actions = new(new[] { "event_sequence", "session_id", "client_app_name", "server_principal_name", "client_hostname", "database_id", "context_info", "query_hash", "plan_handle", "is_system" }, StringComparer.OrdinalIgnoreCase),
        Customizable = new(new[] { "rpc_completed.collect_statement", "rpc_completed.collect_output_parameters", "sp_statement_completed.collect_statement", "sql_batch_completed.collect_batch_text" }, StringComparer.OrdinalIgnoreCase),
        CanCreateSession = true, CanReadState = true
    };

    private static CaptureScope Scope(params ScopedProc[] p) => new() { Procedures = p.ToList(), Minutes = 5 };
    private static readonly ScopedProc Outer = new("dbo", "usp_outer", 101), Inner = new("dbo", "usp_inner", 102);

    // ------------------------------------------------------------------ capture DDL
    [Fact]
    public void Every_event_is_filtered_to_the_database_and_excludes_this_application()
    {
        var notes = new List<string>();
        var ddl = XeSessionBuilder.BuildCreate("VishAi_Prof_1_abc", Cap(), Scope(Outer, Inner), Array.Empty<string>(), new ProfilerOptions(), notes);
        Assert.StartsWith("CREATE EVENT SESSION [VishAi_Prof_1_abc] ON SERVER", ddl);
        var events = ddl.Split("ADD EVENT ").Skip(1).ToList();
        Assert.Equal(5, events.Count);   // rpc, module_start, module_end, error, attention: nothing broad
        Assert.All(events, e => Assert.Contains("database_id = 7", e));
        Assert.All(events, e => Assert.Contains("NOT sqlserver.like_i_sql_unicode_string(sqlserver.client_app_name, N'VishAi%')", e));
        Assert.Contains("(object_id = 101 OR object_id = 102)", ddl);
        Assert.Contains("(object_name = N'usp_outer' OR object_name = N'usp_inner')", ddl);
        Assert.DoesNotContain("sql_statement_completed", ddl);
        Assert.DoesNotContain("sp_statement_completed", ddl);           // standard mode: no statements
        Assert.DoesNotContain("query_post_execution_showplan", ddl);
        Assert.Contains("package0.ring_buffer (SET max_events_limit = 5000, max_memory = 4096)", ddl);
        Assert.Contains("TRACK_CAUSALITY = ON", ddl);
        Assert.Contains("STARTUP_STATE = OFF", ddl);
    }

    [Fact]
    public void Azure_sql_database_gets_a_database_scoped_session()
    {
        var ddl = XeSessionBuilder.BuildCreate("VishAi_Prof_2_abc", Cap(azure: true), Scope(Outer), Array.Empty<string>(), new ProfilerOptions(), new());
        Assert.Contains("ON DATABASE", ddl);
        Assert.Equal("ALTER EVENT SESSION [VishAi_Prof_2_abc] ON DATABASE STATE = START;", XeSessionBuilder.StartSql("VishAi_Prof_2_abc", true));
        Assert.Contains("sys.dm_xe_database_sessions", XeSessionBuilder.ReadSql(true));
    }

    [Fact]
    public void Focused_mode_adds_statements_only_for_the_focus_procedures_and_plans_only_when_asked()
    {
        var s = Scope(Outer, Inner); s.Mode = "focused"; s.FocusProcedures = new() { "dbo.usp_inner" };
        var ddl = XeSessionBuilder.BuildCreate("VishAi_Prof_3_abc", Cap(), s, Array.Empty<string>(), new ProfilerOptions(), new());
        var stmt = ddl.Split("ADD EVENT ").Single(e => e.StartsWith("sqlserver.sp_statement_completed"));
        Assert.Contains("object_id = 102", stmt); Assert.DoesNotContain("object_id = 101", stmt);
        Assert.DoesNotContain("plan_handle", ddl);
        s.CollectPlans = true;
        Assert.Contains("sqlserver.plan_handle", XeSessionBuilder.BuildCreate("VishAi_Prof_3_abc", Cap(), s, Array.Empty<string>(), new ProfilerOptions(), new()));
    }

    [Fact]
    public void Entity_text_anchors_are_narrow_and_literals_are_escaped()
    {
        var s = Scope(Outer); s.EntityTags = true; s.AppName = "Znode's app%";
        var ddl = XeSessionBuilder.BuildCreate("VishAi_Prof_4_abc", Cap(), s, new[] { "FROM dbo.[Order] o WHERE o.Id = '" }, new ProfilerOptions(), new());
        Assert.Single(ddl.Split("ADD EVENT "), e => e.StartsWith("sqlserver.rpc_completed"));   // merged into one event definition
        Assert.Contains("object_name = N'sp_executesql'", ddl);
        Assert.Contains("N'%FROM dbo.[[]Order] o WHERE o.Id = ''%'", ddl);
        Assert.Contains("N'%/*vishai:entity=%'", ddl);
        Assert.Contains("N'Znode''s app%'", ddl);
    }

    [Fact]
    public void All_procedures_mode_stays_in_the_database_and_skips_functions_and_driver_rpcs()
    {
        var ddl = XeSessionBuilder.BuildCreate("VishAi_Prof_6_abc", Cap(), new CaptureScope { AllProcedures = true }, Array.Empty<string>(), new ProfilerOptions(), new());
        var events = ddl.Split("ADD EVENT ").Skip(1).ToList();
        Assert.All(events, e => Assert.Contains("database_id = 7", e));
        Assert.Contains("(object_type = 'P ' OR object_type = 'PC')", ddl);
        Assert.Contains("object_name = N'sp_reset_connection'", ddl); Assert.Contains("NOT (object_name = N'sp_executesql'", ddl);
        Assert.DoesNotContain("sql_batch_completed", ddl);
        var withSql = XeSessionBuilder.BuildCreate("VishAi_Prof_6_abc", Cap(), new CaptureScope { AllProcedures = true, IncludeSql = true }, Array.Empty<string>(), new ProfilerOptions(), new());
        Assert.Contains("sql_batch_completed", withSql);
        Assert.Single(withSql.Split("ADD EVENT "), e => e.StartsWith("sqlserver.rpc_completed"));
        Assert.Throws<InvalidOperationException>(() => XeSessionBuilder.BuildCreate("VishAi_Prof_6_abc", Cap(), new CaptureScope { AllProcedures = true, Mode = "focused" }, Array.Empty<string>(), new ProfilerOptions(), new()));
    }

    [Fact]
    public void An_engine_without_module_start_still_traces_with_derived_starts()
    {
        var cap = Cap(azure: true); cap.Events.Remove("module_start"); cap.Events.Remove("attention");
        var notes = new List<string>();
        var ddl = XeSessionBuilder.BuildCreate("VishAi_Prof_7_abc", cap, new CaptureScope { AllProcedures = true }, Array.Empty<string>(), new ProfilerOptions(), notes);
        Assert.DoesNotContain("module_start", ddl); Assert.DoesNotContain("sqlserver.attention", ddl);
        Assert.Contains("sqlserver.module_end", ddl); Assert.Contains("ON DATABASE", ddl);
        Assert.Contains(notes, n => n.Contains("module_start is not offered"));

        // A calls B then C; only module_end events (inner ones end first), with durations; then the RPC completion of A
        var t0 = new DateTime(2026, 10, 29, 10, 0, 0, DateTimeKind.Utc);
        ProfilerEvent End(int seq, int obj, int startMs, int durMs) => new() { Id = seq, Seq = seq, SessionId = 1, Kind = "module_end", Activity = "X", ActivitySeq = seq, ObjectId = obj, Utc = t0.AddMilliseconds(startMs + durMs), DurationUs = durMs * 1000L };
        var events = new List<ProfilerEvent> { End(1, 2, 10, 20), End(2, 3, 40, 30), End(3, 1, 0, 100),
            new() { Id = 4, Seq = 4, SessionId = 1, Kind = "rpc_completed", Activity = "X", ActivitySeq = 4, ObjectName = "A", Utc = t0.AddMilliseconds(101), DurationUs = 101_000, CpuUs = 50_000, Result = "OK" } };
        var sel = new Dictionary<int, ScopedProc> { [1] = new("dbo", "A", 1), [2] = new("dbo", "B", 2), [3] = new("dbo", "C", 3) };
        var c = Assert.Single(CallGrouper.Group(events, sel, Array.Empty<ProfilerEntityMap>(), false, false, t0.AddMinutes(1), derivedStarts: true).Calls);
        Assert.Equal("dbo.A → (dbo.B, dbo.C)", c.Path);
        Assert.Equal(CallStatus.Completed, c.Status); Assert.Equal(50_000, c.CpuUs);
        Assert.DoesNotContain("Start not captured", c.DetailJson);
    }

    [Fact]
    public void Execution_paths_name_every_nested_procedure()
    {
        var sel = new Dictionary<int, ScopedProc> { [1] = new("dbo", "A", 1), [2] = new("dbo", "B", 2), [3] = new("dbo", "C", 3), [4] = new("dbo", "D", 4) };
        var r = CallGrouper.Group(new[]
        {
            Ev("module_start", "P", 1, 1), Ev("module_start", "P", 2, 2), Ev("module_start", "P", 3, 3), Ev("module_end", "P", 4, 3, dur: 1), Ev("module_end", "P", 5, 2, dur: 2),
            Ev("module_start", "P", 6, 4), Ev("module_end", "P", 7, 4, dur: 1), Ev("module_end", "P", 8, 1, dur: 5)
        }, sel, Array.Empty<ProfilerEntityMap>(), false, false, DateTime.UtcNow);
        var c = Assert.Single(r.Calls);
        Assert.Equal("dbo.A → (dbo.B → dbo.C, dbo.D)", c.Path);
        Assert.Contains("\"children\":[{\"proc\":\"dbo.C\"", c.DetailJson);
    }

    [Fact]
    public void Captured_call_parameters_and_backup_copies_come_from_the_parse_tree()
    {
        var p = SpModule.ExecParameters("exec dbo.usp_X @Year=2024,@Name=N'O''Brien',@Amount=-12.5,@Missing=NULL,@Out=@o OUTPUT,@Bin=0x0A");
        Assert.Equal(2024L, p!["@Year"]); Assert.Equal("O'Brien", p["@Name"]); Assert.Equal(-12.5m, p["@Amount"]); Assert.Null(p["@Missing"]); Assert.False(p.ContainsKey("@Out")); Assert.Equal("0x0A", p["@Bin"]);
        Assert.Null(SpModule.ExecParameters("SELECT 1"));
        var copy = SpModule.RenamedCopy(Proc, "dbo", "usp_Orders__bak_20261029_101500")!;
        Assert.Contains("CREATE PROCEDURE [dbo].[usp_Orders__bak_20261029_101500] @Year int", copy);
        Assert.Contains("-- header comment: CREATE PROCEDURE dbo.Other", copy);
        Assert.Contains("YEAR(o.OrderDate) = @Year", copy);
        Assert.Equal(128, SpModule.BackupName(new string('x', 125), DateTime.UtcNow).Length);
    }

    [Fact]
    public void A_capture_without_a_workload_or_with_a_foreign_session_name_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => XeSessionBuilder.BuildCreate("VishAi_Prof_5_abc", Cap(), new CaptureScope(), Array.Empty<string>(), new ProfilerOptions(), new()));
        Assert.Throws<ArgumentException>(() => XeSessionBuilder.BuildCreate("system_health", Cap(), Scope(Outer), Array.Empty<string>(), new ProfilerOptions(), new()));
        Assert.Throws<ArgumentException>(() => XeSessionBuilder.DropSql("system_health", false));
        Assert.Throws<ArgumentException>(() => XeSessionBuilder.StopSql("VishAi_Prof_1]; DROP DATABASE x; --", false));
        Assert.False(XeSessionBuilder.IsOwnSessionName("AlwaysOn_health"));
        Assert.True(XeSessionBuilder.IsOwnSessionName(XeSessionBuilder.NewName(42)));
    }

    // ------------------------------------------------------------------ event parsing
    private const string Ring = """
        <RingBufferTarget truncated="1" eventCount="2" droppedCount="3" totalEventsProcessed="9">
          <event name="rpc_completed" package="sqlserver" timestamp="2026-10-29T10:00:00.123Z">
            <data name="duration"><value>1500</value></data><data name="cpu_time"><value>900</value></data><data name="logical_reads"><value>42</value></data>
            <data name="result"><value>0</value><text>OK</text></data><data name="object_name"><value>usp_outer</value></data><data name="statement"><value>exec dbo.usp_outer @x=5</value></data>
            <action name="event_sequence"><value>7</value></action><action name="attach_activity_id"><value>1A2B3C4D-0000-0000-0000-000000000001-3</value></action>
            <action name="context_info"><value>76697368616932656E746974793D4F726465723B6F703D4C6F6164</value></action>
          </event>
        </RingBufferTarget>
        """;

    [Fact]
    public void Ring_buffer_xml_is_parsed_with_drop_and_truncation_counters()
    {
        var (events, info) = XeEventParser.Parse(Ring);
        Assert.True(info.Truncated); Assert.Equal(3, info.DroppedCount);
        var e = Assert.Single(events);
        Assert.Equal(7, e.Seq); Assert.Equal(1500, e.Long("duration")); Assert.Equal("OK", e.Text["result"]);
        var pe = CaptureService.Normalize(1, e);
        Assert.Equal("1A2B3C4D-0000-0000-0000-000000000001", pe.Activity); Assert.Equal(3, pe.ActivitySeq);
        Assert.Equal(900, pe.CpuUs); Assert.Equal(42, pe.Reads); Assert.Equal("OK", pe.Result);
        Assert.Null(XeEventParser.ContextText("0x0102"));
    }

    [Fact]
    public void Lost_events_are_counted_from_sequence_gaps()
    {
        Assert.Equal(0, XeEventParser.Gaps(0, new long[] { 1, 2, 3 }));
        Assert.Equal(3, XeEventParser.Gaps(10, new long[] { 12, 13, 16 }));   // 11, 14, 15
        Assert.Equal(0, XeEventParser.Gaps(10, new long[] { 9, 10 }));        // already read
    }

    // ------------------------------------------------------------------ call grouping
    private static long _id;
    private static ProfilerEvent Ev(string kind, string act, int aseq, int? obj = null, string? name = null, long? dur = null, string? result = null, int? err = null, int sev = 0, string? stmt = null, string? tag = null) => new()
    {
        Id = ++_id, SessionId = 1, Seq = _id, Utc = new DateTime(2026, 10, 29, 10, 0, 0, DateTimeKind.Utc).AddMilliseconds(aseq), Kind = kind, Activity = act, ActivitySeq = aseq, Spid = 55,
        ObjectId = obj, ObjectName = name, DurationUs = dur, CpuUs = kind == "rpc_completed" ? 700 : null, Reads = kind == "rpc_completed" ? 40 : null, Result = result,
        ErrorNumber = err, Severity = err is null ? null : sev, Message = err is null ? null : "boom", Statement = stmt, Tag = tag, App = "Shop"
    };

    private static readonly Dictionary<int, ScopedProc> Sel = new() { [101] = Outer, [102] = Inner };
    private static CallGrouper.Result G(bool running, params ProfilerEvent[] e) => CallGrouper.Group(e, Sel, Array.Empty<ProfilerEntityMap>(), true, running, new DateTime(2026, 10, 29, 10, 1, 0, DateTimeKind.Utc));

    [Fact]
    public void A_nested_selected_procedure_is_part_of_its_parent_and_not_a_second_invocation()
    {
        var r = G(false,
            Ev("module_start", "A", 1, 101), Ev("module_start", "A", 2, 102), Ev("module_end", "A", 3, 102, dur: 300), Ev("module_end", "A", 4, 101, dur: 1000),
            Ev("rpc_completed", "A", 5, name: "usp_outer", dur: 1100, result: "OK", stmt: "exec dbo.usp_outer @x=5"));
        var c = Assert.Single(r.Calls);
        Assert.Equal("usp_outer", c.ProcName); Assert.Equal(1, c.NestedCalls); Assert.Equal(CallStatus.Completed, c.Status);
        Assert.Equal(1100, c.DurationUs); Assert.Equal(700, c.CpuUs); Assert.StartsWith("rpc_completed", c.MetricBasis);
        Assert.Equal("exec dbo.usp_outer @x=?", c.ParamsRedacted);
        Assert.Contains("usp_inner", c.DetailJson);
    }

    [Fact]
    public void Repeated_identical_calls_stay_separate()
    {
        var r = G(false,
            Ev("module_start", "A", 1, 102), Ev("module_end", "A", 2, 102, dur: 10), Ev("rpc_completed", "A", 3, name: "usp_inner", dur: 12, result: "OK", stmt: "exec usp_inner 1"),
            Ev("module_start", "B", 1, 102), Ev("module_end", "B", 2, 102, dur: 10), Ev("rpc_completed", "B", 3, name: "usp_inner", dur: 12, result: "OK", stmt: "exec usp_inner 1"),
            Ev("module_start", "C", 1, 102), Ev("module_end", "C", 2, 102, dur: 9), Ev("module_start", "C", 3, 102), Ev("module_end", "C", 4, 102, dur: 9));   // EXEC twice in one batch
        Assert.Equal(4, r.Calls.Count);
    }

    [Fact]
    public void Outcomes_are_taken_from_evidence_and_never_assumed()
    {
        Assert.Equal(CallStatus.Failed, Assert.Single(G(false, Ev("module_start", "A", 1, 101), Ev("error_reported", "A", 2, err: 547, sev: 16), Ev("rpc_completed", "A", 3, name: "usp_outer", dur: 5, result: "Error")).Calls).Status);
        Assert.Equal(CallStatus.Cancelled, Assert.Single(G(false, Ev("module_start", "A", 1, 101), Ev("attention", "A", 2), Ev("rpc_completed", "A", 3, name: "usp_outer", dur: 5, result: "Abort")).Calls).Status);
        // no completion event: unknown, not success
        Assert.Equal(CallStatus.Incomplete, Assert.Single(G(false, Ev("module_start", "A", 1, 101)).Calls).Status);
        Assert.Equal(CallStatus.Running, Assert.Single(G(true, Ev("module_start", "A", 1, 101)).Calls).Status);
        Assert.Equal(CallStatus.Failed, Assert.Single(G(false, Ev("module_start", "A", 1, 101), Ev("error_reported", "A", 2, err: 50000, sev: 16)).Calls).Status);
        Assert.Equal(CallStatus.Cancelled, Assert.Single(G(false, Ev("module_start", "A", 1, 101), Ev("attention", "A", 2)).Calls).Status);
        // an error a TRY/CATCH intercepted: the module returned, so it completed, and the error stays visible
        var caught = Ev("error_reported", "A", 2, err: 2627, sev: 14); caught.Result = "intercepted";
        var handled = Assert.Single(G(false, Ev("module_start", "A", 1, 101), caught, Ev("module_end", "A", 3, 101, dur: 50)).Calls);
        Assert.Equal(CallStatus.Completed, handled.Status); Assert.Contains("handled by TRY/CATCH", handled.ErrorSummary);
        // an error that reached the client fails the call even though the RPC itself reports OK (RAISERROR severity 16)
        var thrown = Ev("error_reported", "A", 2, err: 50000, sev: 16); thrown.Result = "not intercepted";
        Assert.Equal(CallStatus.Failed, Assert.Single(G(false, Ev("module_start", "A", 1, 101), thrown, Ev("module_end", "A", 3, 101, dur: 5), Ev("rpc_completed", "A", 4, name: "usp_outer", dur: 6, result: "OK")).Calls).Status);
        // unknown interception is not assumed to be handled
        Assert.Equal(CallStatus.Failed, Assert.Single(G(false, Ev("module_start", "A", 1, 101), Ev("error_reported", "A", 2, err: 1205, sev: 13), Ev("module_end", "A", 3, 101, dur: 5)).Calls).Status);
        Assert.Contains("CPU/reads not reported", handled.MetricBasis);
    }

    [Fact]
    public void A_call_that_started_before_the_capture_is_kept_and_labelled()
    {
        var c = Assert.Single(G(false, Ev("module_end", "A", 1, 101, dur: 2_000_000)).Calls);
        Assert.Equal(CallStatus.Completed, c.Status); Assert.Contains("Start not captured", c.DetailJson);
    }

    [Fact]
    public void Entity_sql_is_kept_only_when_the_collector_matched_it_and_procedures_in_the_same_request_inherit_the_entity()
    {
        var tag = StoredTag.For("Order", "Load", "req-1", "instrumented", "abcd");
        var r = G(false,
            Ev("rpc_completed", "A", 1, name: "sp_executesql", dur: 50, result: "OK", stmt: "exec sp_executesql N'/*vishai:entity=Order;op=Load;corr=req-1*/ SELECT ...'", tag: tag),
            Ev("module_start", "A", 2, 102), Ev("module_end", "A", 3, 102, dur: 5),
            Ev("rpc_completed", "B", 1, name: "sp_executesql", dur: 50, result: "OK", stmt: "exec sp_executesql N'SELECT 1'"));
        Assert.Equal(2, r.Calls.Count); Assert.Equal(1, r.Excluded);
        Assert.Contains(r.Calls, c => c.Source == "entity-sql" && c.Entity == "Order" && c.Correlation == "req-1" && c.EntityBasis == "instrumented");
        Assert.Contains(r.Calls, c => c.ProcName == "usp_inner" && c.Entity == "Order" && c.EntityBasis!.StartsWith("same request"));
    }

    // ------------------------------------------------------------------ entity matching
    [Fact]
    public void Entity_matching_uses_tags_and_configured_mappings_never_table_names()
    {
        var maps = new List<ProfilerEntityMap>
        {
            new() { Entity = "Order", Operation = "ById", Kind = "text", Pattern = "WHERE o.OrderId = @id", Enabled = true },
            new() { Entity = "User", Operation = "Get", Kind = "fingerprint", Pattern = EntityMatcher.Fingerprint("SELECT * FROM dbo.Users WHERE Id = @p0"), Enabled = true },
        };
        Assert.Equal(("Shop", "Pay", "instrumented", "x1"), EntityMatcher.Match("/*vishai:entity=Shop;op=Pay;corr=x1*/ SELECT 1", null, maps, true));
        Assert.Null(EntityMatcher.Match("/*vishai:entity=Shop;op=Pay*/ SELECT 1", null, maps, false));       // tags off
        Assert.Equal("ById", EntityMatcher.Match("exec sp_executesql N'SELECT * FROM dbo.Orders o WHERE o.OrderId = @id',N'@id int',@id=5", null, maps, false)!.Value.Operation);
        Assert.Equal("Get", EntityMatcher.Match("exec sp_executesql N'SELECT * FROM dbo.Users WHERE Id = @p0',N'@p0 int',@p0=77", null, maps, false)!.Value.Operation);
        Assert.Null(EntityMatcher.Match("exec sp_executesql N'SELECT * FROM dbo.Orders'", null, maps, false));   // table name alone is not enough
        Assert.Equal(EntityMatcher.Fingerprint("SELECT a FROM t WHERE x = 5 AND y = 'abc'"), EntityMatcher.Fingerprint("select a  from t where x = 9 and y = N'zz' -- c"));
        Assert.Equal("SELECT * FROM t WHERE n = 'O''Brien'", EntityMatcher.QueryText("exec sp_executesql N'SELECT * FROM t WHERE n = ''O''''Brien'''"));
    }

    [Fact]
    public void Instrumentation_tags_text_commands_once_and_the_profiler_reads_the_tag_back()
    {
        using var cmd = new Microsoft.Data.SqlClient.SqlCommand("SELECT 1");
        EntityTag.Apply(cmd);
        Assert.Equal("SELECT 1", cmd.CommandText);                                  // outside a scope nothing changes
        using (EntityTag.Begin("Order Line", "Load;DROP", "req 1"))
        {
            EntityTag.Apply(cmd); EntityTag.Apply(cmd);
            Assert.Equal("/*vishai:entity=OrderLine;op=LoadDROP;corr=req1*/ SELECT 1", cmd.CommandText);
            Assert.Equal(new ParsedTag("OrderLine", "LoadDROP", "req1"), EntityMatcher.ParseTag(cmd.CommandText));
        }
        Assert.Null(EntityTag.Active);
    }

    // ------------------------------------------------------------------ module text
    private const string Proc = """
        -- header comment: CREATE PROCEDURE dbo.Other
        CREATE PROCEDURE [dbo].[usp_Orders] @Year int, @Name nvarchar(50) = NULL, @Count int OUTPUT
        AS
        BEGIN
            SELECT o.OrderId, o.Total FROM dbo.Orders o WHERE YEAR(o.OrderDate) = @Year;
            SELECT * FROM dbo.Customers c WHERE c.Code = @Name;
        END
        """;

    [Fact]
    public void Hashes_ignore_the_create_or_alter_header_but_not_the_body()
    {
        var alter = SpModule.AsAlter(Proc)!;
        Assert.Contains("ALTER PROCEDURE [dbo].[usp_Orders]", alter);
        Assert.Contains("-- header comment: CREATE PROCEDURE dbo.Other", alter);   // comments are never rewritten
        Assert.Equal(SpModule.Hash(Proc), SpModule.Hash(alter));
        Assert.Equal(SpModule.Hash(Proc), SpModule.Hash(Proc.Replace("CREATE PROCEDURE [dbo]", "CREATE OR ALTER PROC [dbo]")));
        Assert.NotEqual(SpModule.Hash(Proc), SpModule.Hash(Proc.Replace("o.Total", "o.Total, o.Tax")));
        var diff = SpModule.Diff("a\nb\nc", "a\nB\nc");
        Assert.Equal(new[] { ' ', '-', '+', ' ' }, diff.Select(d => d.Op));
    }

    private static SpContext Ctx(string def) => new()
    {
        Schema = "dbo", Name = "usp_Orders", Definition = def,
        Columns = new(StringComparer.OrdinalIgnoreCase)
        {
            ["dbo.orders"] = new(StringComparer.OrdinalIgnoreCase) { ["OrderId"] = "int", ["OrderDate"] = "datetime2", ["Total"] = "decimal", ["Status"] = "varchar(20)" },
            ["dbo.customers"] = new(StringComparer.OrdinalIgnoreCase) { ["Code"] = "varchar(20)", ["Name"] = "nvarchar(100)" }
        }
    };

    // ------------------------------------------------------------------ diagnostics
    [Fact]
    public void Definition_rules_find_confirmed_facts_and_label_hypotheses()
    {
        var f = SpAnalyzer.Analyze(Ctx(Proc));
        var nocount = Assert.Single(f, x => x.RuleId == "SPD001"); Assert.Equal("Confirmed", nocount.Confidence); Assert.Equal("auto", nocount.FixSupport);
        var year = Assert.Single(f, x => x.RuleId == "SPD002"); Assert.Equal("Hypothesis", year.Confidence); Assert.Equal("auto", year.FixSupport); Assert.Equal(5, year.Line);
        var conv = Assert.Single(f, x => x.RuleId == "SPD004"); Assert.Contains("varchar(20)", conv.Evidence); Assert.Contains("nvarchar(50)", conv.Evidence);
        Assert.Single(f, x => x.RuleId == "SPD009");
        var outp = Assert.Single(f, x => x.RuleId == "SPD011"); Assert.Contains("@Count", outp.Evidence);
        Assert.All(f, x => Assert.False(string.IsNullOrWhiteSpace(x.Validation) && x.FixSupport != "none"));
    }

    [Fact]
    public void Risky_patterns_are_detected_without_flagging_their_safe_forms()
    {
        var def = """
            CREATE PROCEDURE dbo.p @Table sysname, @Id int = NULL, @Q nvarchar(100)
            AS
            SET NOCOUNT ON;
            DECLARE @sql nvarchar(max) = N'SELECT * FROM ' + @Table + N' WHERE x = 1';
            EXEC (@sql);
            DECLARE @ok nvarchar(max) = N'SELECT * FROM ' + QUOTENAME(@Table);
            EXEC sp_executesql @ok;
            BEGIN TRAN;
            UPDATE dbo.Orders SET Total = 0 WHERE (OrderId = @Id OR @Id IS NULL);
            BEGIN TRY SELECT 1/0; END TRY BEGIN CATCH END CATCH
            IF EXISTS (SELECT * FROM dbo.Orders) SELECT 1;
            SELECT OrderId FROM dbo.Orders WHERE CAST(OrderDate AS date) = '20260101' AND Status LIKE '%' + @Q;
            """;
        var f = SpAnalyzer.Analyze(Ctx(def));
        Assert.Single(f, x => x.RuleId == "SPD005");                         // only the unquoted concatenation
        Assert.Contains(f, x => x.RuleId == "SPD006" && x.Severity == "High"); // BEGIN TRAN without COMMIT
        Assert.Single(f, x => x.RuleId == "SPD007");
        Assert.Single(f, x => x.RuleId == "SPD008");
        Assert.Single(f, x => x.RuleId == "SPD003");
        Assert.DoesNotContain(f, x => x.RuleId == "SPD001");
        Assert.DoesNotContain(f, x => x.RuleId == "SPD009");                  // SELECT * only inside EXISTS / dynamic text
        Assert.DoesNotContain(f, x => x.RuleId == "SPD002");                  // CAST(datetime AS date) is seekable
    }

    [Fact]
    public void Execution_rules_need_evidence_and_say_what_was_not_evaluated()
    {
        var ctx = Ctx(Proc);
        var none = SpAnalyzer.Analyze(ctx);
        Assert.DoesNotContain(none, x => x.RuleId.StartsWith("SPE"));
        Assert.Contains(ctx.NotEvaluated, n => n.Contains("no captured executions"));

        ctx = Ctx(Proc);
        var t = new DateTime(2026, 10, 29, 10, 0, 0, DateTimeKind.Utc);
        ctx.Calls = Enumerable.Range(0, 20).Select(i => new CapturedCall(t.AddSeconds(i), CallStatus.Completed, i < 18 ? 10_000 : 900_000, 9_000, 100, null, "fp", null, "rpc_completed: measured")).ToList();
        ctx.Calls.Add(new CapturedCall(t, CallStatus.Failed, 5, 1, 1, null, "fp", "Msg 547 FK", "rpc_completed: measured"));
        ctx.Calls.Add(new CapturedCall(t, CallStatus.Cancelled, null, null, null, null, "fp", null, "no completion event"));
        var f = SpAnalyzer.Analyze(ctx);
        Assert.Contains(f, x => x.RuleId == "SPE002" && x.Evidence.Contains("Msg 547"));
        Assert.Contains(f, x => x.RuleId == "SPE003");
        Assert.Contains(f, x => x.RuleId == "SPE004" && x.Confidence == "Hypothesis");
        Assert.DoesNotContain(f, x => x.RuleId == "SPE006");                    // no correlation: N+1 is not concluded
        Assert.Contains(ctx.NotEvaluated, n => n.Contains("N+1"));

        ctx = Ctx(Proc); ctx.NPlusOneThreshold = 5;
        ctx.Calls = Enumerable.Range(0, 6).Select(i => new CapturedCall(t, CallStatus.Completed, 100, 50, 2, "req-9", "dbo.usp_Orders", null, "rpc")).ToList();
        Assert.Contains(SpAnalyzer.Analyze(ctx), x => x.RuleId == "SPE006" && x.Evidence.Contains("req-9"));
    }

    [Fact]
    public void Metadata_rules_flag_overlapping_indexes_as_hypotheses_only()
    {
        var ctx = Ctx(Proc);
        ctx.Indexes = new() { new("dbo.Orders", "IX_a", new[] { "CustomerId" }, Array.Empty<string>(), false, false, false), new("dbo.Orders", "IX_ab", new[] { "CustomerId", "OrderDate" }, Array.Empty<string>(), false, false, false), new("dbo.Orders", "PK", new[] { "OrderId" }, Array.Empty<string>(), true, true, false) };
        var f = Assert.Single(SpAnalyzer.Analyze(ctx), x => x.RuleId == "SPM001");
        Assert.Equal("Hypothesis", f.Confidence); Assert.Contains("never drop an index on this evidence alone", f.Recommendation);
    }

    // ------------------------------------------------------------------ fixes
    [Fact]
    public void Automated_fixes_rewrite_only_the_tree_nodes_they_target()
    {
        var r = SpFixer.Apply(Ctx(Proc), new[] { "SPD001", "SPD002" });
        Assert.NotNull(r.Definition);
        Assert.Contains("BEGIN\n    SET NOCOUNT ON;\n    SELECT o.OrderId", r.Definition!.Replace("\r\n", "\n"));
        Assert.Contains("WHERE (o.OrderDate >= DATEFROMPARTS(@Year, 1, 1) AND o.OrderDate < DATEFROMPARTS(@Year + 1, 1, 1));", r.Definition);
        Assert.Contains("-- header comment: CREATE PROCEDURE dbo.Other", r.Definition);
        Assert.Null(SpFixer.ValidateCandidate(Proc, r.Definition, true, 160));
        Assert.Equal(2, r.Changes.Count);
    }

    [Fact]
    public void Automated_fixes_refuse_when_preconditions_do_not_hold()
    {
        var ctx = Ctx(Proc.Replace("YEAR(o.OrderDate)", "YEAR(o.Status)"));       // a varchar column
        var r = SpFixer.Apply(ctx, new[] { "SPD002" });
        Assert.Null(r.Definition); Assert.Contains(r.Refused, x => x.Contains("no automatic rewrite"));
        ctx = Ctx(Proc.Replace("@Year int", "@Year varchar(4)"));                 // not an integer value
        Assert.Null(SpFixer.Apply(ctx, new[] { "SPD002" }).Definition);
        ctx = Ctx(Proc.Replace("BEGIN\n", "BEGIN\n    SET NOCOUNT OFF;\n").Replace("BEGIN\r\n", "BEGIN\r\n    SET NOCOUNT OFF;\r\n"));
        Assert.Null(SpFixer.Apply(ctx, new[] { "SPD001" }).Definition);          // an explicit choice is never overridden
        ctx = Ctx("CREATE PROCEDURE dbo.x AS SELECT 1 FROM");                       // does not parse
        Assert.Null(SpFixer.Apply(ctx, new[] { "SPD001" }).Definition);
    }

    [Fact]
    public void A_candidate_must_keep_name_contract_and_options()
    {
        Assert.Contains("parameter contract", SpFixer.ValidateCandidate(Proc, Proc.Replace("@Year int", "@Year bigint"), true, 160));
        Assert.Contains("parameter contract", SpFixer.ValidateCandidate(Proc, Proc.Replace("@Name nvarchar(50) = NULL", "@Name nvarchar(50)"), true, 160));
        Assert.Contains("same procedure", SpFixer.ValidateCandidate(Proc, Proc.Replace("[usp_Orders]", "[usp_Orders2]"), true, 160));
        Assert.Contains("options", SpFixer.ValidateCandidate(Proc, Proc.Replace("@Count int OUTPUT\n", "@Count int OUTPUT\nWITH RECOMPILE\n").Replace("@Count int OUTPUT\r\n", "@Count int OUTPUT\r\nWITH RECOMPILE\r\n"), true, 160));
        Assert.Contains("exactly one", SpFixer.ValidateCandidate(Proc, Proc + "\nGO\nDROP TABLE dbo.Orders", true, 160));
        Assert.Contains("does not parse", SpFixer.ValidateCandidate(Proc, Proc.Replace("FROM dbo.Orders o", "FROM"), true, 160));
    }

    [Fact]
    public void A_manual_candidate_starts_from_the_definition_with_todo_notes_that_still_parse()
    {
        var findings = new[]
        {
            new ProfilerFinding { RuleId = "SPD004", Title = "Implicit conversion on a column", Line = 6, Recommendation = "Use a parameter of the column's type." },
            new ProfilerFinding { RuleId = "SPE002", Title = "Failed executions", Line = null, Recommendation = "Read the error details." }
        };
        var draft = FixService.Draft(Proc, findings);
        var lines = draft.Replace("\r\n", "\n").Split('\n');
        var i = Array.FindIndex(lines, l => l.Contains("TODO [SPD004]"));
        Assert.True(i >= 0); Assert.Contains("SELECT * FROM dbo.Customers", lines[i + 1]);            // the note sits right above the line
        Assert.StartsWith("    -- TODO [SPD004]", lines[i]);                                         // same indentation
        Assert.Contains("[SPE002]", draft);
        Assert.Null(SpFixer.ValidateCandidate(Proc, draft, true, 160));                                // still a valid, unchanged contract
        Assert.Equal(SpModule.Hash(FixService.WithoutTodo(Proc)), SpModule.Hash(FixService.WithoutTodo(draft)));   // notes alone are not a change
    }

    [Fact]
    public void The_grant_script_names_only_what_is_missing_for_each_engine()
    {
        var onPrem = new XeCapabilities { Platform = "SQL Server", DatabaseName = "Shop", Login = "APP\\svc]x", DatabaseUser = "svc", CanCreateSession = false, CanReadState = true, CanViewDefinition = false };
        var g = onPrem.GrantScript();
        Assert.Contains("USE [master];\nGRANT ALTER ANY EVENT SESSION TO [APP\\svc]]x];", g);
        Assert.Contains("USE [Shop];\nGRANT VIEW DEFINITION TO [svc];", g);
        Assert.DoesNotContain("VIEW SERVER STATE", g);
        var azure = new XeCapabilities { Platform = "Azure SQL Database", DatabaseScoped = true, DatabaseName = "Shop", DatabaseUser = "prof", CanCreateSession = false, CanReadState = false, CanViewDefinition = true };
        var a2 = azure.GrantScript();
        Assert.Contains("GRANT ALTER ANY DATABASE EVENT SESSION TO [prof];", a2); Assert.Contains("GRANT VIEW DATABASE STATE TO [prof];", a2);
        Assert.DoesNotContain("master];", a2.Replace("(not master)", ""));
        Assert.Equal("", new XeCapabilities { CanCreateSession = true, CanReadState = true, CanViewDefinition = true }.GrantScript());
    }

    [Fact]
    public void Unified_diff_has_hunks_with_context_and_copy_names_fit()
    {
        var a = string.Join("\n", Enumerable.Range(1, 20).Select(i => "line " + i));
        var b = a.Replace("line 5", "line five").Replace("line 18", "line eighteen");
        var u = FixService.Unified("dbo.p", "dbo.p__fix_v1", SpModule.Diff(a, b));
        Assert.StartsWith("--- dbo.p\n+++ dbo.p__fix_v1\n@@ -2,7 +2,7 @@", u);
        Assert.Contains("-line 5\n+line five", u); Assert.Contains("+line eighteen", u);
        Assert.Equal(2, u.Split('\n').Count(l => l.StartsWith("@@")));
        Assert.Equal(128, FixService.CopyName(new string('p', 127), 12).Length);
    }

    [Fact]
    public void Forward_and_rollback_scripts_keep_module_settings_and_use_alter()
    {
        var s = SpModule.Script("t", "dbo", "usp_Orders", Proc, ansiNulls: false, quotedIdentifier: true, expectedHash: "abc");
        Assert.Contains("SET ANSI_NULLS OFF;", s); Assert.Contains("SET QUOTED_IDENTIFIER ON;", s);
        Assert.Contains("ALTER PROCEDURE [dbo].[usp_Orders]", s); Assert.DoesNotContain("DROP ", s);
    }

    // ------------------------------------------------------------------ workflow
    [Fact]
    public void The_workflow_only_allows_reviewed_paths_to_done()
    {
        string Walk(params string[] actions) { var s = FixState.Detected; foreach (var a in actions) s = FixWorkflow.Next(s, a) ?? throw new InvalidOperationException(s + " / " + a); return s; }
        Assert.Equal(FixState.Done, Walk(FixWorkflow.Investigate, FixWorkflow.SaveCandidate, FixWorkflow.StartTest, FixWorkflow.TestPassed, FixWorkflow.Approve, FixWorkflow.Applied, FixWorkflow.ChecksPassed, FixWorkflow.Accept));
        Assert.Equal(FixState.ManualFixRequired, Walk(FixWorkflow.Investigate, FixWorkflow.MarkManual));
        Assert.Equal(FixState.TestFailed, Walk(FixWorkflow.Investigate, FixWorkflow.SaveCandidate, FixWorkflow.StartTest, FixWorkflow.TestFailedAction));

        Assert.Null(FixWorkflow.Next(FixState.CandidateReady, FixWorkflow.Approve));     // not without a passed test
        Assert.Null(FixWorkflow.Next(FixState.TestFailed, FixWorkflow.Approve));
        Assert.Null(FixWorkflow.Next(FixState.AwaitingReview, FixWorkflow.Applied));     // approval first
        Assert.Null(FixWorkflow.Next(FixState.Applied, FixWorkflow.Accept));             // checks first
        Assert.Null(FixWorkflow.Next(FixState.VerificationFailed, FixWorkflow.Accept));  // failed verification never becomes Done
        Assert.Null(FixWorkflow.Next(FixState.Testing, FixWorkflow.Accept));
        Assert.Equal(FixState.CandidateReady, FixWorkflow.Next(FixState.Approved, FixWorkflow.SaveCandidate));   // editing drops the approval
        Assert.Equal(FixState.Investigating, FixWorkflow.Next(FixState.Approved, FixWorkflow.Stale));
        Assert.Equal(FixState.RolledBack, FixWorkflow.Next(FixState.Done, FixWorkflow.RolledBack));
        Assert.Null(FixWorkflow.Next(FixState.Approved, FixWorkflow.RolledBack));       // nothing deployed yet
        Assert.Equal(15, FixState.All.Distinct().Count());
    }

    // ------------------------------------------------------------------ access
    private static ClaimsPrincipal U(string role, string? perms = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "u"), new(ClaimTypes.Role, role) };
        if (perms is not null) { claims.Add(new("kind", "custom")); claims.Add(new("perm", perms)); }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "t"));
    }

    [Fact]
    public void Profiler_access_is_separate_per_action_and_closed_to_viewers()
    {
        Assert.True(ProfilerRights.Has(U(Roles.Admin), ProfilerRights.Deploy));
        Assert.False(ProfilerRights.Has(U(Roles.Viewer), ProfilerRights.View));
        Assert.False(ProfilerRights.Has(U(Roles.Operator), ProfilerRights.View));
        var monitorOnly = U("Watcher", "view.profiler,profiler.capture");
        Assert.True(ProfilerRights.Has(monitorOnly, ProfilerRights.Capture));
        Assert.False(ProfilerRights.Has(monitorOnly, ProfilerRights.Deploy));            // monitoring never implies deployment
        Assert.False(ProfilerRights.Has(monitorOnly, ProfilerRights.Review));
        Assert.True(ProfilerRights.Has(U("Rev", "profiler.review"), ProfilerRights.View));

        Assert.False(ViewerAccess.IsAllowed("GET", "/Profiler"));
        Assert.False(ViewerAccess.IsAllowed("GET", "/api/profiler/sessions"));
        Assert.False(ViewerAccess.IsAllowedForOperator("GET", "/Profiler/Review"));
        Assert.True(RoleAccess.IsAllowed(new[] { "view.profiler" }, "GET", "/Profiler/Review"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.monitor" }, "GET", "/Profiler"));
        Assert.True(RoleAccess.IsAllowed(new[] { "profiler.deploy" }, "POST", "/api/profiler/fixes/1/apply"));   // the endpoint then checks profiler.deploy itself

        Assert.Equal(new[] { "SQL Profiler", "ZnodeUpgrade from 9x to 10x" }, NavCatalog.TopLevelFor(U(Roles.Admin)).Select(t => t.Title));          // one menu entry per module
        Assert.Equal(new[] { "SQL Profiler", "SP Diagnostics", "Fix Review", "Fix History" }, NavCatalog.TabsFor(U(Roles.Admin), NavCatalog.Profiling).Select(t => t.Title));
        Assert.Empty(NavCatalog.TopLevelFor(U(Roles.Viewer)));
        Assert.Equal(4, NavCatalog.TabsFor(U("Rev", "view.profiler"), NavCatalog.Profiling).Count());
        Assert.Equal("Fix Review", NavCatalog.Locate("/Profiler/Review")!.Tile.Title);
        Assert.DoesNotContain(NavCatalog.SidebarFor(U(Roles.Admin)), g => g.Key == NavCatalog.Profiling);   // not buried in a group
    }
}

public class ProfilerDocsTests
{
    [Fact]
    public void Rule_catalog_document_matches_the_code()
    {
        var path = Path.Combine(FindRoot(), "docs", "profiler", "RULE-CATALOG.md");
        var md = SpRuleCatalog.ToMarkdown();
        if (Environment.GetEnvironmentVariable("VISHAI_WRITE_DOCS") == "1") { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, md); }
        Assert.Equal(md.Replace("\r\n", "\n"), File.ReadAllText(path).Replace("\r\n", "\n"));
        Assert.Equal(SpRuleCatalog.All.Length, SpRuleCatalog.All.Select(r => r.Id).Distinct().Count());
        Assert.All(SpRuleCatalog.All.Where(r => r.Fix == "auto"), r => Assert.Contains(r.Id, new[] { "SPD001", "SPD002" }));   // only rules with an implemented transformation claim auto
    }

    private static string FindRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "CLAUDE.md"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
