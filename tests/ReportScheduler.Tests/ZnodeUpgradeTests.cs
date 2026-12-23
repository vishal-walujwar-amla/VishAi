using ReportScheduler.Pages;
using ReportScheduler.Services.Users;
using ReportScheduler.Services.ZnodeUpgrade;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Pure rules of ZnodeUpgrade: the version query, GO splitting, what a script contains, which scripts apply, selection gaps, retry scope, ignore rules and the result text.</summary>
public class ZnodeUpgradeTests
{
    [Fact]
    public void The_version_is_the_record_inserted_last_never_the_highest_text()
    {
        Assert.Equal("ZnodeMultifrontId", ZupVersion.PickOrderColumn(new[] { ("VersionName", false), ("CreatedDate", false), ("ZnodeMultifrontId", true) }));
        Assert.Equal("Id", ZupVersion.PickOrderColumn(new[] { ("VersionName", false), ("Id", true), ("CreatedDate", false) }));
        Assert.Equal("CreatedDate", ZupVersion.PickOrderColumn(new[] { ("VersionName", false), ("CreatedDate", false) }));
        Assert.Null(ZupVersion.PickOrderColumn(new[] { ("VersionName", false), ("Descriptions", false) }));
        Assert.Equal("SELECT TOP (1) VersionName, Descriptions\nFROM ZnodeMultifront\nORDER BY [ZnodeMultifrontId] DESC;", ZupVersion.QueryFor("ZnodeMultifrontId"));
        Assert.True(ZupVersion.Same(" 9.7 ", "9.7")); Assert.False(ZupVersion.Same(null, null)); Assert.False(ZupVersion.Same("9.10", "9.1"));
        // version numbers: 9.6.10 after 9.6.2, 9.0.5.1 after 9.0.5, 10 after 9
        Assert.True(ZupVersion.CompareNumbers("Znode_Multifront_9_6_10", "Znode_Multifront_9_6_2") > 0);
        Assert.True(ZupVersion.CompareNumbers("Znode_Multifront_9_0_5_1", "Znode_Multifront_9_0_5") > 0);
        Assert.True(ZupVersion.CompareNumbers("Znode_Multifront_10_0_0", "Znode_Multifront_9_9_2_GA") > 0);
        Assert.Equal(0, ZupVersion.CompareNumbers("Znode_Multifront_9_6_3_GA", "Znode_Multifront_9_6_3"));
        Assert.Null(ZupVersion.CompareNumbers("Initial", "9.1"));
    }

    [Fact]
    public void Scripts_are_chosen_by_version_numbers_when_no_file_names_the_current_version()
    {
        // the real Znode files only say what they record (no "starts from" check)
        var lib = new List<LibItem>
        {
            new(1, "UpgradeScriptFrom960To961.sql", 1, true, null, "Znode_Multifront_9_6_1", "Ok"),
            new(2, "UpgradeScriptFrom961To962.sql", 2, true, null, "Znode_Multifront_9_6_2", "Ok"),
            new(3, "UpgradeScriptFrom962To963.sql", 3, true, null, "Znode_Multifront_9_6_3_GA", "Ok"),
            new(4, "UpgradeScriptFrom963To964.sql", 4, true, null, "Znode_Multifront_9_6_4", "Ok"),
            new(5, "UpgradeScriptFrom964To965.sql", 5, true, null, "Znode_Multifront_9_6_5", "Ok"),
        };
        var exact = ZupApplicability.Propose("Znode_Multifront_9_6_3_GA", lib);           // a file records exactly this version
        Assert.Equal(4, exact.StartId);
        var near = ZupApplicability.Propose("Znode_Multifront_9_6_3", lib);              // same numbers, different name (no "_GA")
        Assert.True(near.Determined); Assert.Equal(4, near.StartId); Assert.Contains("newer version", near.Message);
        Assert.Equal(new[] { 4, 5 }, near.Rows.Where(r => r.Checked).Select(r => r.Id));
        Assert.Null(ZupApplicability.Propose("Znode_Multifront_9_7_0", lib).StartId);        // newer than every file: nothing to run
        Assert.Equal(1, ZupApplicability.Propose("Znode_Multifront_9_0_9", lib).StartId);   // older than every file: everything
    }

    // ------------------------------------------------------------------ what a script contains
    private const string Typical = """
        -- upgrade 9.6 -> 9.7 (VersionName = '1.0' in a comment is not code)
        IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.6') AND NOT EXISTS (SELECT 1 FROM dbo.ZnodeMultifront WHERE VersionName = N'9.7')
        BEGIN
            CREATE TABLE dbo.OmsSavedCart (Id int);
            INSERT INTO ZnodeMultifront (VersionName, Descriptions, CreatedDate) VALUES ('9.7', 'Release, 9.7', GETDATE());
        END
        GO
        SELECT * INTO #carry FROM dbo.OmsSavedCart;
        GO
        CREATE INDEX IX_Cart ON dbo.OmsSavedCart (Id);
        SELECT * FROM #carry;
        """;

    [Fact]
    public void Facts_read_from_and_to_versions_from_the_scripts_own_checks()
    {
        var f = ZupFacts.Of(BatchSplitter.Split(Typical));
        Assert.Equal("9.6", f.From); Assert.Equal("9.7", f.To);
        Assert.DoesNotContain("1.0", f.Compared);
        Assert.Contains("dbo.OmsSavedCart", f.Batch(1)!.Creates); Assert.True(f.Batch(1)!.WritesVersion);
        Assert.Contains("#carry", f.Batch(2)!.TempCreated); Assert.Contains("#carry", f.Batch(3)!.TempUsed);
        Assert.Contains("IX_Cart", f.Batch(3)!.Creates);
    }

    [Fact]
    public void Facts_understand_a_variable_check_and_refuse_to_guess_when_ambiguous()
    {
        var v = ZupFacts.Of(BatchSplitter.Split("DECLARE @v varchar(50); SELECT TOP 1 @v = VersionName FROM ZnodeMultifront ORDER BY 1 DESC;\nIF @v = '10.0' UPDATE ZnodeMultifront SET VersionName = '10.1' WHERE VersionName = '10.0';"));
        Assert.Equal("10.0", v.From); Assert.Equal("10.1", v.To);
        var amb = ZupFacts.Of(BatchSplitter.Split("IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.5' OR VersionName = '9.6') PRINT 'x'"));
        Assert.Null(amb.From); Assert.Equal(2, amb.Compared.Count);
        var usesOther = ZupFacts.Of(BatchSplitter.Split("USE [OtherDb];\nGO\nSELECT 1"));
        Assert.Contains("OtherDb", usesOther.Batch(1)!.UseTargets);
    }

    [Fact]
    public void An_empty_version_literal_is_never_a_start_version()
    {
        // the 9.9.2 -> 10x compatible-changes script guards a missing record with VersionName = '' and writes no version of its own
        var f = ZupFacts.Of(BatchSplitter.Split("IF NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '') PRINT 'ok';\nGO\nALTER TABLE dbo.ZnodeUser ADD X int;"));
        Assert.Null(f.From); Assert.Null(f.To); Assert.DoesNotContain("", f.Compared);
        var g = ZupFacts.Of(BatchSplitter.Split("IF EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '9.6') AND NOT EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName = '')\n  INSERT INTO ZnodeMultifront (VersionName) VALUES ('9.7');"));
        Assert.Equal("9.6", g.From); Assert.Equal("9.7", g.To);
        var dyn = ZupFacts.Of(BatchSplitter.Split("DECLARE @s nvarchar(max) = 'SELECT CASE WHEN EXISTS (SELECT 1 FROM ZnodeMultifront WHERE VersionName LIKE ''Znode_Multifront_9_9%'') THEN 1 ELSE 0 END'; EXEC (@s);"));
        Assert.Null(dyn.From); Assert.DoesNotContain("", dyn.Compared);   // the real 9.9.2 -> 10x script: a check inside dynamic SQL is not a start version
        Assert.Null(ZupVersion.Known("")); Assert.Null(ZupVersion.Known("  ")); Assert.Null(ZupVersion.Known(null)); Assert.Equal("9.9.2", ZupVersion.Known(" 9.9.2 "));
    }

    // ------------------------------------------------------------------ which scripts apply
    private static readonly List<LibItem> Lib = new()
    {
        new(1, "z_first.sql", 1, true, "9.6", "9.7", "Ok"),
        new(2, "a_second_part2.sql", 2, true, null, null, "Ok"),
        new(3, "m_third.sql", 3, true, "9.7", "9.8", "Ok"),
        new(4, "b_fourth.sql", 4, true, null, null, "Ok"),
        new(5, "c_fifth.sql", 5, true, "9.8", "10.0", "Ok"),
    };

    [Fact]
    public void Proposal_follows_the_configured_order_and_starts_at_the_current_version()
    {
        var p = ZupApplicability.Propose("9.7", Lib);
        Assert.True(p.Determined); Assert.Equal(3, p.StartId);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, p.Rows.Select(r => r.Id));   // library order, not file names
        Assert.Equal(new[] { 3, 4, 5 }, p.Rows.Where(r => r.Checked).Select(r => r.Id));
        Assert.All(p.Rows.Take(2), r => Assert.False(r.Selectable));
        // the database is at the version the last file of a transition records: the next file (a part without a version check) starts
        Assert.Equal(4, ZupApplicability.Propose("9.8", Lib.Where(l => l.Id != 5).Append(new(5, "c_fifth.sql", 5, true, null, "10.0", "Ok")).ToList()).StartId);
        Assert.Equal(1, ZupApplicability.Propose("8.0", Lib).StartId);      // older than every file, by version numbers
        var unknown = ZupApplicability.Propose("Initial", Lib);
        Assert.False(unknown.Determined); Assert.DoesNotContain(unknown.Rows, r => r.Checked); Assert.All(unknown.Rows, r => Assert.True(r.Selectable));
        Assert.Null(ZupApplicability.Propose("10.0", Lib).StartId);
    }

    private static (List<string> Errors, List<string> Warnings) Check(string current, int[] sel, Dictionary<int, string>? skip = null, Dictionary<int, ZupApplicability.Exclusion>? excl = null, Func<int, (ScriptFacts, ScriptAnalysis)?>? facts = null) =>
        ZupApplicability.Validate(ZupApplicability.Propose(current, Lib), Lib, current, new(sel, skip ?? new(), excl ?? new()), facts ?? (_ => null));

    [Fact]
    public void Selection_must_not_leave_gaps_and_skips_need_a_reason()
    {
        Assert.Empty(Check("9.7", new[] { 3, 4, 5 }).Errors);
        Assert.Empty(Check("9.7", new[] { 3 }).Errors);                                // an intermediate target is fine
        Assert.Contains(Check("9.7", new[] { 3, 5 }).Errors, e => e.Contains("b_fourth.sql") && e.Contains("between"));
        Assert.Contains(Check("9.7", new[] { 4, 5 }).Errors, e => e.Contains("m_third.sql") && e.Contains("comes first"));
        Assert.Empty(Check("9.7", new[] { 3, 5 }, new() { [4] = "not used in this project" }).Errors);
        Assert.Contains(Check("9.7", new[] { 3, 5 }, new() { [4] = "" }).Errors, e => e.Contains("reason"));
        Assert.Contains(Check("9.7", new[] { 1, 3 }).Errors, e => e.Contains("z_first.sql") && e.Contains("cannot be run"));
    }

    [Fact]
    public void A_skipped_script_cannot_produce_a_version_a_later_selected_script_needs()
    {
        var errors = Check("9.7", new[] { 4, 5 }, new() { [3] = "skip it" }).Errors;
        Assert.Contains(errors, e => e.Contains("c_fifth.sql") && e.Contains("starts from version 9.8"));
        var lib = new List<LibItem> { new(1, "a.sql", 1, true, "1", "2", "Ok"), new(2, "b.sql", 2, true, "2", "3", "Ok") };
        var r = ZupApplicability.Validate(ZupApplicability.Propose("1", lib), lib, "1", new(new[] { 2 }, new Dictionary<int, string> { [1] = "not needed" }, new Dictionary<int, ZupApplicability.Exclusion>()), _ => null);
        Assert.Contains(r.Errors, e => e.Contains("starts from version 2") && e.Contains("a.sql"));
    }

    [Fact]
    public void Exclusions_are_checked_against_the_actual_sql()
    {
        var a = BatchSplitter.Split(Typical); var f = ZupFacts.Of(a);
        (ScriptFacts, ScriptAnalysis)? Facts(int id) => (f, a);
        var tempDep = Check("9.7", new[] { 3 }, excl: new() { [3] = new(new[] { 2 }, "not needed") }, facts: Facts);
        Assert.Contains(tempDep.Errors, e => e.Contains("#carry") && e.Contains("batch 3"));
        var objDep = Check("9.7", new[] { 3 }, excl: new() { [3] = new(new[] { 1 }, "OmsSavedCart not used in 10x") }, facts: Facts);
        Assert.Contains(objDep.Warnings, w => w.Contains("OmsSavedCart")); Assert.Contains(objDep.Warnings, w => w.Contains("version record"));
        Assert.Contains(Check("9.7", new[] { 3 }, excl: new() { [3] = new(new[] { 1, 2, 3 }, "all") }, facts: Facts).Errors, e => e.Contains("skip the script instead"));
        Assert.Contains(Check("9.7", new[] { 3 }, excl: new() { [3] = new(new[] { 3 }, "") }, facts: Facts).Errors, e => e.Contains("reason"));
    }

    // ------------------------------------------------------------------ retry and ignore
    private static readonly string Four = "INSERT dbo.L VALUES (1)\nGO\nSELECT * INTO #t FROM dbo.L\nGO\nINSERT dbo.L SELECT * FROM #t\nGO\nPRINT 'end'";

    [Fact]
    public void Retry_continues_at_the_failed_batch_and_refuses_gaps_and_silent_reruns()
    {
        var a = BatchSplitter.Split(Four); var f = ZupFacts.Of(a);
        var st = new StepState("sql", 1, 3, 2, false, null, new HashSet<int>());
        var plan = ZupRecovery.Propose(st, a, a, false);
        Assert.Equal(3, plan.DefaultStart); Assert.Equal(2, plan.CommittedThrough); Assert.Equal(5, plan.MaxStart);
        // batch 3 needs #t from batch 2, which a retry from 3 would not recreate (new session)
        Assert.Contains(ZupRecovery.Validate(plan, f, a, 3, false, new HashSet<int>()).Errors, e => e.Contains("#t") && e.Contains("batch 2"));
        Assert.Contains(ZupRecovery.Validate(plan, f, a, 4, false, new HashSet<int>()).Errors, e => e.Contains("Batch 3 did not complete"));
        Assert.Contains(ZupRecovery.Validate(plan, f, a, 1, false, new HashSet<int>()).Errors, e => e.Contains("already ran"));
        var ack = ZupRecovery.Validate(plan, f, a, 2, true, new HashSet<int>());
        Assert.Empty(ack.Errors); Assert.Contains(ack.Warnings, w => w.Contains("already ran"));
    }

    [Fact]
    public void Statements_sql_server_refuses_in_a_transaction_are_found_outside_comments_and_strings()
    {
        var a = BatchSplitter.Split("-- ALTER DATABASE x\nPRINT 'BACKUP DATABASE';\nGO\nALTER DATABASE CURRENT SET RECOVERY SIMPLE;\nGO\nCREATE FULLTEXT INDEX ON dbo.P(Name) KEY INDEX PK_P;\nGO\nALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 1;");
        var found = ZupAtomic.Blockers(a);
        Assert.Equal(2, found.Count);
        Assert.Contains(found, x => x.StartsWith("batch 2") && x.Contains("ALTER DATABASE"));
        Assert.Contains(found, x => x.StartsWith("batch 3") && x.Contains("full-text"));
        Assert.Single(ZupAtomic.Blockers(a, new HashSet<int> { 2 }));          // an excluded batch does not count
        Assert.Empty(ZupAtomic.Blockers(BatchSplitter.Split(Four)));
    }

    [Fact]
    public void A_script_rolled_back_as_one_transaction_is_retried_from_its_start()
    {
        var a = BatchSplitter.Split(Four); var f = ZupFacts.Of(a);
        var plan = ZupRecovery.Propose(new StepState("sql", 1, 3, 2, true, 1, new HashSet<int>(), Atomic: true), a, a, false);
        Assert.Equal(1, plan.DefaultStart); Assert.Equal(0, plan.CommittedThrough);
        Assert.Contains(plan.Notes, n => n.Contains("no restore needed"));
        Assert.Empty(ZupRecovery.Validate(plan, f, a, 1, false, new HashSet<int>()).Errors);     // nothing committed: no acknowledgement
        // an interrupted transaction that was never committed is not "unknown"
        Assert.Equal(1, ZupRecovery.Propose(new StepState("interrupted", 1, 3, 2, true, 1, new HashSet<int>(), Atomic: true), a, a, false).DefaultStart);
        // a wrong version after the script: the script runs again, not only the check
        Assert.Equal(1, ZupRecovery.Propose(new StepState("check", 1, null, 4, true, 1, new HashSet<int>(), Atomic: true), a, a, false).DefaultStart);
        // skipping the failed batch is allowed: the script runs again without it
        var ig = ZupRecovery.CheckIgnore(new StepState("sql", 1, 4, 3, true, 1, new HashSet<int>(), Atomic: true), f, a, null, Array.Empty<(int, string, string?)>());
        Assert.True(ig.BatchAllowed); Assert.Contains(ig.Notes, n => n.Contains("without batch 4"));
    }

    [Fact]
    public void Retry_after_a_rolled_back_transaction_starts_where_the_transaction_began()
    {
        var a = BatchSplitter.Split(Four);
        var plan = ZupRecovery.Propose(new StepState("sql", 1, 3, 2, true, 2, new HashSet<int>()), a, a, false);
        Assert.Equal(2, plan.DefaultStart); Assert.Equal(1, plan.CommittedThrough);
        Assert.Contains(plan.Notes, n => n.Contains("rolled back"));
        var unknown = ZupRecovery.Propose(new StepState("interrupted", 1, 3, 2, true, 3, new HashSet<int>()), a, a, false);
        Assert.Null(unknown.DefaultStart);
        var check = ZupRecovery.Propose(new StepState("check", 1, null, 4, false, null, new HashSet<int>()), a, a, false);
        Assert.Equal(check.MaxStart, check.DefaultStart);    // only the version checkpoint is repeated
    }

    [Fact]
    public void An_edited_revision_that_changed_committed_batches_has_no_default_start()
    {
        var a = BatchSplitter.Split(Four);
        var same = BatchSplitter.Split(Four.Replace("PRINT 'end'", "PRINT 'fixed'"));
        Assert.Equal(3, ZupRecovery.Propose(new StepState("sql", 1, 3, 2, false, null, new HashSet<int>()), a, same, true).DefaultStart);
        var changed = BatchSplitter.Split(Four.Replace("VALUES (1)", "VALUES (2)"));
        var plan = ZupRecovery.Propose(new StepState("sql", 1, 3, 2, false, null, new HashSet<int>()), a, changed, true);
        Assert.Null(plan.DefaultStart); Assert.True(plan.PrefixChanged);
    }

    [Fact]
    public void Ignore_is_refused_when_the_transaction_or_later_batches_depend_on_the_failed_one()
    {
        var a = BatchSplitter.Split(Typical); var f = ZupFacts.Of(a);
        var none = Array.Empty<(int, string, string?)>();
        var tx = ZupRecovery.CheckIgnore(new StepState("sql", 1, 3, 2, true, 1, new HashSet<int>()), f, a, "9.7", none);
        Assert.False(tx.BatchAllowed); Assert.Contains(tx.BatchBlockers, b => b.Contains("rolled it back"));
        var dep = ZupRecovery.CheckIgnore(new StepState("sql", 1, 1, 0, false, null, new HashSet<int>()), f, a, "9.7", none);
        Assert.False(dep.BatchAllowed); Assert.Contains(dep.BatchBlockers, b => b.Contains("OmsSavedCart"));
        var last = ZupRecovery.CheckIgnore(new StepState("sql", 1, 3, 2, false, null, new HashSet<int>()), f, a, "9.7", none);
        Assert.True(last.BatchAllowed); Assert.True(last.ScriptAllowed); Assert.Contains(last.Notes, n => n.Contains("1–2"));
        var needed = ZupRecovery.CheckIgnore(new StepState("sql", 1, 3, 2, false, null, new HashSet<int>()), f, a, "9.7", new[] { (4, "next.sql", (string?)"9.7") });
        Assert.False(needed.ScriptAllowed); Assert.Contains(needed.ScriptBlockers, b => b.Contains("next.sql"));
        Assert.False(ZupRecovery.CheckIgnore(new StepState("check", 1, null, 3, false, null, new HashSet<int>()), f, a, null, none).BatchAllowed);
    }

    [Fact]
    public void Result_wording_never_calls_an_incomplete_run_a_success()
    {
        Assert.Equal("Database Shop upgraded from 9.6 to 10.0.", ZupNotify.Completed("Shop", "9.6", "10.0", null, false));
        Assert.Equal("Database Shop reached 10.0 from 9.6 with exclusions. Review the skipped changes below.", ZupNotify.Completed("Shop", "9.6", "10.0", null, true));
        var unavailable = ZupNotify.Completed("Shop", "9.6", null, "Table ZnodeMultifront was not found", false);
        Assert.DoesNotContain("upgraded", unavailable); Assert.Contains("unavailable", unavailable);
        var stopped = ZupNotify.Stopped("Shop", "9.6", 3, 8, "x.sql", "9.7", null);
        Assert.Contains("Step 3 of 8", stopped); Assert.Contains("9.7", stopped); Assert.Contains("not a completed upgrade", stopped);
        Assert.Equal("Running Step 3 of 8 — ScriptName.sql", ZupNotify.Progress(3, 8, "ScriptName.sql"));
    }

    [Fact]
    public void Uploads_are_appended_in_natural_order()
    {
        var names = new[] { "step10.sql", "step2.sql", "Step1.sql" }.OrderBy(x => x, NaturalComparer.Instance).ToArray();
        Assert.Equal(new[] { "Step1.sql", "step2.sql", "step10.sql" }, names);
    }

    [Fact]
    public void Time_estimates_come_from_earlier_runs_and_are_never_invented()
    {
        Assert.Equal("none", Assert.Single(ZupEstimate.For(new[] { (1, 1000) }, Array.Empty<StepSample>())).Value.Source);
        var history = new[] { new StepSample(1, 120_000, 2_000_000), new StepSample(1, 60_000, 2_000_000), new StepSample(1, 90_000, 2_000_000), new StepSample(2, 10_000, 1_000_000) };
        var e = ZupEstimate.For(new[] { (1, 2_000_000), (3, 4_000_000) }, history);
        Assert.Equal(90_000, e[1].Ms); Assert.Equal("measured", e[1].Source); Assert.Equal(3, e[1].Samples);   // median of its own runs
        // never ran: size / speed of earlier scripts (7 MB in 280 s = 25 bytes per ms), 4 MB -> 160 s
        Assert.Equal("size", e[3].Source); Assert.Equal(160_000, e[3].Ms);
        var left = ZupEstimate.Remaining(new[] { ("Completed", (long?)50_000, 0L), ("Running", (long?)90_000, 60_000L), ("Pending", (long?)160_000, 0L), ("Skipped", (long?)10_000, 0L) });
        Assert.Equal(190_000, left.Ms); Assert.True(left.Complete);
        Assert.False(ZupEstimate.Remaining(new[] { ("Pending", (long?)null, 0L) }).Complete);
        Assert.Equal(0, ZupEstimate.Remaining(new[] { ("Running", (long?)1000, 5000L) }).Ms);      // overran: not negative
        Assert.Equal("under a minute", ZupNotify.Duration(30_000)); Assert.Equal("about 7 min", ZupNotify.Duration(420_000)); Assert.Equal("about 1 h 20 min", ZupNotify.Duration(4_800_000));
    }

    [Fact]
    public void Advice_warns_about_missing_backups_open_connections_and_long_runs()
    {
        var calm = ZupAdvice.For(new DbFacts(100, false, 60, true, 0), 5 * 60_000, false, true);
        Assert.Empty(calm);
        var all = ZupAdvice.For(new DbFacts(100, false, 3 * 24 * 60, true, 4), 45 * 60_000, true, true);
        Assert.Contains(all, a => a.Level == "warning" && a.Text.Contains("3 days"));
        Assert.Contains(all, a => a.Level == "warning" && a.Text.Contains("4 other connection"));
        Assert.Contains(all, a => a.Text.Contains("about 45 min"));
        Assert.Contains(all, a => a.Text.Contains("Arrange by version"));
        Assert.Contains(ZupAdvice.For(new DbFacts(100, false, null, true, null), null, false, true), a => a.Text.Contains("no full backup"));
        // weekly full, differential every 3 hours, log every 5 minutes: no warning on any day of the week, and the restore point is named
        var weekly = ZupAdvice.For(new DbFacts(100, false, 6 * 24 * 60, true, 0, 120, 4), null, false, true);
        Assert.DoesNotContain(weekly, a => a.Level == "warning");
        Assert.Contains(weekly, a => a.Level == "info" && a.Text.Contains("Point-in-time restore is possible") && a.Text.Contains("differential 2 hours") && a.Text.Contains("log 4 min"));
        // a differential from this morning is enough to start, with a hint to take one more
        Assert.Contains(ZupAdvice.For(new DbFacts(100, false, 3 * 24 * 60, true, 0, 5 * 60, null), null, false, true), a => a.Level == "info" && a.Text.Contains("5 hours old"));
        Assert.Contains(ZupAdvice.For(new DbFacts(100, false, null, false, null), null, false, true), a => a.Level == "info" && a.Text.Contains("could not be read"));
        Assert.Contains(ZupAdvice.For(new DbFacts(100, true, null, true, null), null, true, false), a => a.Text.Contains("Ask an administrator"));
    }

    // ------------------------------------------------------------------ optional backup and restore
    [Fact]
    public void Backup_locations_keep_the_sas_token_apart_and_refuse_what_sql_server_cannot_read()
    {
        var u = BackupLocation.Parse("https://acct.blob.core.windows.net/backups/znode/Shop.bak?sv=2022-11-02&sr=c&sp=r&sig=abc%2Bdef");
        Assert.True(u.IsUrl);
        Assert.Equal("https://acct.blob.core.windows.net/backups/znode/Shop.bak", u.Target);
        Assert.Equal("https://acct.blob.core.windows.net/backups", u.CredentialName);   // SQL Server names the credential after the container
        Assert.Equal("sv=2022-11-02&sr=c&sp=r&sig=abc%2Bdef", u.Sas);
        Assert.DoesNotContain("sig=", u.Display);
        Assert.Throws<ZupException>(() => BackupLocation.Parse("https://acct.blob.core.windows.net/backups/Shop.bak"));          // no SAS
        Assert.Throws<ZupException>(() => BackupLocation.Parse("https://example.com/Shop.bak?sig=x"));                           // not Azure Blob
        Assert.Throws<ZupException>(() => BackupLocation.Parse("http://acct.blob.core.windows.net/c/Shop.bak?sig=x"));           // not https
        Assert.Throws<ZupException>(() => BackupLocation.Parse("Backups\\Shop.bak"));                                             // not a full path
        var c = BackupLocation.Parse("https://acct.blob.core.windows.net/backups?sv=1&sig=x", container: true).Child("Shop_PreUpgrade.bak");
        Assert.Equal("https://acct.blob.core.windows.net/backups/Shop_PreUpgrade.bak", c.Target);
        Assert.Equal("D:\\Backups\\Shop.bak", BackupLocation.Parse("D:\\Backups\\", container: true).Child("Shop.bak").Target);
        Assert.Equal("/var/opt/mssql/backup/Shop.bak", BackupLocation.Parse("/var/opt/mssql/backup", container: true).Child("Shop.bak").Target);
        Assert.Equal("DISK = N'D:\\O''Brien\\a.bak'", BackupLocation.Parse("D:\\O'Brien\\a.bak").Clause);
    }

    [Fact]
    public void Backup_and_restore_commands_are_exactly_as_intended()
    {
        var disk = BackupLocation.Parse("D:\\Backups\\Shop.bak");
        Assert.Equal("BACKUP DATABASE [Shop] TO DISK = N'D:\\Backups\\Shop.bak' WITH COPY_ONLY, COMPRESSION, CHECKSUM, STATS = 5;", ZupSql.Backup("Shop", disk, true));
        Assert.DoesNotContain("COMPRESSION", ZupSql.Backup("Shop", disk, false));                                                     // Express has no compression
        var url = BackupLocation.Parse("https://a.blob.core.windows.net/c/Shop.bak?sv=1&sig=secret");
        var b = ZupSql.Backup("Shop", url, true);
        Assert.Contains("TO URL = N'https://a.blob.core.windows.net/c/Shop.bak'", b); Assert.Contains("MAXTRANSFERSIZE = 4194304", b); Assert.DoesNotContain("secret", b);
        var cred = ZupSql.Credential(url.CredentialName!, url.Sas!);
        Assert.Contains("ALTER CREDENTIAL [https://a.blob.core.windows.net/c]", cred); Assert.Contains("CREATE CREDENTIAL [https://a.blob.core.windows.net/c] WITH IDENTITY = 'SHARED ACCESS SIGNATURE', SECRET = N'sv=1&sig=secret'", cred);

        var info = new BackupInfo(2, "Shop", "S1", null, null, 100, 50, 15, true, new List<BackupFile>
        {
            new("Shop", "C:\\old\\Shop.mdf", "D", 10), new("Shop_2", "C:\\old\\Shop_2.ndf", "D", 10), new("Shop_log", "C:\\old\\Shop_log.ldf", "L", 5)
        });
        Assert.Equal("RESTORE DATABASE [Shop_copy] FROM DISK = N'D:\\Backups\\Shop.bak' WITH FILE = 2, MOVE N'Shop' TO N'E:\\Data\\Shop_copy_Shop.mdf', MOVE N'Shop_2' TO N'E:\\Data\\Shop_copy_Shop_2.ndf', " +
                     "MOVE N'Shop_log' TO N'F:\\Log\\Shop_copy_Shop_log.ldf', CHECKSUM, RECOVERY, STATS = 5;", ZupSql.Restore("Shop_copy", disk, info, false, false, "E:\\Data\\", "F:\\Log"));
        var replace = ZupSql.Restore("Shop", disk, info with { HasChecksums = false }, true, false, "/var/opt/mssql/data", null);
        Assert.Contains("REPLACE", replace); Assert.DoesNotContain("CHECKSUM", replace); Assert.Contains("TO N'/var/opt/mssql/data/Shop_Shop_log.ldf'", replace);
        Assert.Equal("RESTORE DATABASE [New] FROM URL = N'https://a.blob.core.windows.net/c/Shop.bak';", ZupSql.Restore("New", url, info, false, true, null, null));   // Managed Instance
        Assert.Equal(35, ZupSql.PercentOf("35 percent processed.")); Assert.Null(ZupSql.PercentOf("Processed 120 pages for database"));
    }

    [Fact]
    public void Backup_and_restore_time_comes_from_measurements_or_the_backup_itself()
    {
        Assert.Equal((null, "no estimate yet: this first backup is timed"), ZupDbEta.Before("Backup", 1000, Array.Empty<(long, long)>(), null));
        var (ms, basis) = ZupDbEta.Before("Backup", 4_000_000_000, new[] { (1_000_000_000L, 60_000L), (1_000_000_000L, 100_000L) }, null);
        Assert.Equal(320_000, ms); Assert.Contains("2 earlier backup", basis);
        var (rms, rbasis) = ZupDbEta.Before("Restore", 1, Array.Empty<(long, long)>(), 100_000);
        Assert.Equal(130_000, rms); Assert.Contains("how long the backup took", rbasis);
        Assert.Equal(30_000, ZupDbEta.Remaining(10_000, 25, null));       // 25 % after 10 s: 30 s left
        Assert.Equal(50_000, ZupDbEta.Remaining(10_000, 0, 60_000));      // no percentage yet: what is left of the estimate
        Assert.Null(ZupDbEta.Remaining(10_000, 0, null));
        Assert.Equal(ZupRights.Run, ZupRights.Required("POST", "/api/znode-upgrade/dbops/backup"));
        Assert.Equal(ZupRights.Manage, ZupRights.Required("POST", "/api/znode-upgrade/dbops/restore"));
        Assert.Equal(ZupRights.Manage, ZupRights.Required("POST", "/api/znode-upgrade/dbops/restore/read"));
        Assert.Equal(ZupRights.View, ZupRights.Required("GET", "/api/znode-upgrade/dbops"));
    }

    // ------------------------------------------------------------------ projects and Azure SQL readiness
    [Fact]
    public void Azure_rules_find_unsupported_features_in_code_but_not_in_comments_or_strings()
    {
        var f = AzureRules.ScanModule("dbo", "Nightly", "P", "SQL_STORED_PROCEDURE", "CREATE PROCEDURE dbo.Nightly AS\n-- EXEC xp_cmdshell 'dir' (old)\nPRINT 'sp_send_dbmail is gone';\nEXEC master..xp_cmdshell 'dir';\nEXEC msdb.dbo.sp_send_dbmail @recipients = 'a@b.c';\nEXEC msdb.dbo.sp_start_job N'x';");
        Assert.Contains(f, x => x.Category == "Operating system" && x.Issue.Contains("line 4"));
        Assert.Contains(f, x => x.Category == "Database Mail");
        Assert.Contains(f, x => x.Category == "SQL Agent");
        Assert.All(f, x => Assert.Equal("IF OBJECT_ID(N'[dbo].[Nightly]') IS NOT NULL DROP PROCEDURE [dbo].[Nightly];", x.DropSql));
        Assert.Empty(AzureRules.ScanModule("dbo", "Clean", "P", "SQL_STORED_PROCEDURE", "CREATE PROCEDURE dbo.Clean AS /* OPENQUERY(x, 'y') */ SELECT 'xp_cmdshell' AS note;"));
        Assert.Equal("Warning", Assert.Single(AzureRules.ScanModule("dbo", "Load", "P", "SQL_STORED_PROCEDURE", "CREATE PROCEDURE dbo.Load AS SELECT * FROM OPENROWSET(BULK 'c:\\x.csv', SINGLE_CLOB) t;")).Severity);
        Assert.Equal("Blocker", Assert.Single(AzureRules.ScanModule("dbo", "Remote", "V", "VIEW", "CREATE VIEW dbo.Remote AS SELECT * FROM OPENROWSET('SQLNCLI', 'Server=x;', 'SELECT 1') t;")).Severity);
        Assert.Equal("Encrypted", Assert.Single(AzureRules.ScanModule("dbo", "Secret", "P", "SQL_STORED_PROCEDURE", null)).Category);
        Assert.Equal("IF OBJECT_ID(N'[dbo].[fn]') IS NOT NULL DROP FUNCTION [dbo].[fn];", AzureRules.DropFor("dbo", "fn", "TF"));
        Assert.Null(AzureRules.DropFor("dbo", "T", "U"));     // tables hold data: never dropped by a cleanup script
    }

    [Fact]
    public void Cleanup_script_drops_in_a_safe_order_and_lists_manual_work()
    {
        var findings = new[]
        {
            new AzureFinding("Blocker", "CLR", "MyAsm", "assembly", "CLR", "fix", "DROP ASSEMBLY [MyAsm];", 40),
            new AzureFinding("Blocker", "CLR", "dbo.ClrProc", "clr stored procedure", "CLR", "fix", "DROP PROCEDURE [dbo].[ClrProc];", 20),
            new AzureFinding("Blocker", "Cross-database", "dbo.Report", "view", "References another database: Other.", "fix", "DROP VIEW [dbo].[Report];", 10),
            new AzureFinding("Blocker", "FILESTREAM", "dbo.Docs", "table", "FILESTREAM data", "Move the files to Azure Blob Storage", null, 70),
        };
        var sql = AzureRules.CleanupScript(findings, "Shop", "alice", new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc));
        Assert.True(sql.IndexOf("DROP VIEW", StringComparison.Ordinal) < sql.IndexOf("DROP PROCEDURE", StringComparison.Ordinal));
        Assert.True(sql.IndexOf("DROP PROCEDURE", StringComparison.Ordinal) < sql.IndexOf("DROP ASSEMBLY", StringComparison.Ordinal));
        Assert.Contains("--   dbo.Docs (table): FILESTREAM data Fix: Move the files to Azure Blob Storage", sql);
        Assert.Equal(4, BatchSplitter.Split(sql).ExecutableBatches);   // SET NOCOUNT + three drops, each in its own batch
        Assert.False(BatchSplitter.Split(sql).Blocked);
    }

    [Fact]
    public void A_saved_project_plan_reports_what_changed_in_the_library()
    {
        var plan = new ZupProjectPlan { Selected = new() { 1, 2, 9 }, Exclusions = new() { [2] = new PlanExclusion(new[] { 3 }, "OmsSavedCart not used", 20) }, Post = new() { 50, 51 } };
        var w = ZupProjectPlan.Warnings(plan, new[] { (1, "a.sql", true, (int?)10), (2, "b.sql", true, (int?)21) }, new HashSet<int> { 50 });
        Assert.Contains(w, x => x.Contains("1 script(s) of the saved plan are no longer"));
        Assert.Contains(w, x => x.Contains("b.sql changed since the plan was saved") && x.Contains("(3)"));
        Assert.Contains(w, x => x.Contains("1 post-migration script(s)"));
        Assert.Empty(ZupProjectPlan.Warnings(new ZupProjectPlan { Selected = new() { 1 } }, new[] { (1, "a.sql", true, (int?)10) }, new HashSet<int>()));
        Assert.True(ZupProjects.StageOrder("Dev") < ZupProjects.StageOrder("Stage") && ZupProjects.StageOrder("Stage") < ZupProjects.StageOrder("Production") && ZupProjects.StageOrder("Production") < ZupProjects.StageOrder("Hotfix"));
        Assert.Equal(ZupRights.Run, ZupRights.Required("POST", "/api/znode-upgrade/projects"));
        Assert.Equal(ZupRights.Run, ZupRights.Required("POST", "/api/znode-upgrade/projects/3/scripts/upload"));
        Assert.Equal(ZupRights.View, ZupRights.Required("POST", "/api/znode-upgrade/azure/scan"));
    }

    // ------------------------------------------------------------------ GO splitting
    [Fact]
    public void Go_inside_strings_comments_and_names_is_not_a_separator()
    {
        var a = BatchSplitter.Split("SELECT 'a\nGO\nb'\nGO\n/* outer /* nested\nGO\n*/ still comment\nGO */ SELECT [x\nGO\ny] FROM t\n-- GO\nGO");
        var code = a.Batches.Where(b => !b.Empty).ToList();
        Assert.Equal(2, code.Count);
        Assert.Contains("'a\nGO\nb'", code[0].Text);
        Assert.Contains("[x\nGO\ny]", code[1].Text);
        Assert.Equal(5, code[1].StartLine);
        Assert.False(a.Blocked);
    }

    [Fact]
    public void Go_with_a_count_repeats_the_batch_within_limits()
    {
        var a = BatchSplitter.Split("INSERT t DEFAULT VALUES\nGO 3\nSELECT 1\ngo  -- done");
        Assert.Equal(3, a.Batches[0].Repeat); Assert.Equal(1, a.Batches[1].Repeat); Assert.False(a.Blocked);
        Assert.True(BatchSplitter.Split("SELECT 1\nGO 0").Blocked);
        Assert.True(BatchSplitter.Split("SELECT 1\nGO 5000").Blocked);
    }

    [Theory]
    [InlineData(":r other.sql", "includes another file")]
    [InlineData(":connect otherserver", "switches the connection")]
    [InlineData(":on error ignore", "always stops at the first error")]
    [InlineData("!! dir", "operating-system command")]
    [InlineData(":out c:\\x.txt", "redirects output")]
    public void Unsupported_sqlcmd_directives_block_the_file_with_the_line(string directive, string reason)
    {
        var a = BatchSplitter.Split("SELECT 1\n" + directive + "\nSELECT 2");
        Assert.True(a.Blocked);
        var p = Assert.Single(a.Problems, x => x.Blocking); Assert.Equal(2, p.Line); Assert.Contains(reason, p.Text);
    }

    [Fact]
    public void Setvar_variables_are_substituted_and_undefined_ones_block()
    {
        var a = BatchSplitter.Split(":setvar Target \"Znode Db\"\n:on error exit\nSELECT '$(Target)' AS t, $(Missing) AS m");
        Assert.True(a.Blocked); Assert.Contains(a.Problems, p => p.Text.Contains("$(Missing)"));
        var ok = BatchSplitter.Split(":setvar Target Znode\nSELECT N'$(Target)'");
        Assert.False(ok.Blocked); Assert.Contains("N'Znode'", ok.Batches[0].Text);
        // without :setvar, $( ) inside a string is kept as text and only noted
        var lit = BatchSplitter.Split("SELECT 'cost $(x)'");
        Assert.False(lit.Blocked); Assert.Contains(lit.Problems, p => !p.Blocking);
    }

    [Fact]
    public void Unclosed_comments_and_strings_and_empty_files_block()
    {
        Assert.True(BatchSplitter.Split("SELECT 1 /* never closed").Blocked);
        Assert.True(BatchSplitter.Split("SELECT 'never closed").Blocked);
        Assert.True(BatchSplitter.Split("-- only a comment\nGO\n").Blocked);
    }


    [Fact]
    public void Utf16_files_from_ssms_are_decoded()
    {
        var bytes = new byte[] { 0xFF, 0xFE }.Concat(System.Text.Encoding.Unicode.GetBytes("SELECT N'é'")).ToArray();
        Assert.Equal("SELECT N'é'", ScriptInspector.Decode(bytes));
        Assert.Equal("SELECT 1", ScriptInspector.Decode(System.Text.Encoding.UTF8.GetBytes("SELECT 1")));
    }

    [Fact]
    public void Built_in_viewers_and_operators_do_not_reach_the_module()
    {
        Assert.False(ViewerAccess.IsAllowed("GET", "/ZnodeUpgrade"));
        Assert.False(ViewerAccess.IsAllowed("GET", "/api/znode-upgrade/scripts"));
        Assert.False(ViewerAccess.IsAllowedForOperator("GET", "/ZnodeUpgrade/History"));
        Assert.False(ViewerAccess.IsAllowedForOperator("POST", "/api/znode-upgrade/runs"));
        var tile = NavCatalog.All.Single(t => t.Url == "/ZnodeUpgrade");
        Assert.Equal("ZnodeUpgrade from 9x to 10x", tile.Title); Assert.True(tile.AdminOnly);
        Assert.Equal(NavCatalog.ZnodeUpgrade, tile.Group);
        Assert.False(NavCatalog.IsTopLevel(tile.Group));   // a sub-menu of the ZnodeUpgrade master menu
    }

    private static System.Security.Claims.ClaimsPrincipal User(string role, string? perms = null)
    {
        var claims = new List<System.Security.Claims.Claim> { new(System.Security.Claims.ClaimTypes.Name, "u"), new(System.Security.Claims.ClaimTypes.Role, role) };
        if (perms is not null) { claims.Add(new("kind", "custom")); claims.Add(new("perm", perms)); }
        return new(new System.Security.Claims.ClaimsIdentity(claims, "test"));
    }

    [Fact]
    public void Admins_set_up_the_library_and_a_role_with_run_permission_runs_upgrades()
    {
        Assert.Equal(ZupRights.Manage, ZupRights.Required("POST", "/api/znode-upgrade/scripts/upload"));
        Assert.Equal(ZupRights.Manage, ZupRights.Required("PUT", "/api/znode-upgrade/scripts/4"));
        Assert.Equal(ZupRights.Manage, ZupRights.Required("DELETE", "/api/znode-upgrade/scripts/4"));
        Assert.Equal(ZupRights.Manage, ZupRights.Required("POST", "/api/znode-upgrade/scripts/order"));
        Assert.Equal(ZupRights.Run, ZupRights.Required("POST", "/api/znode-upgrade/runs"));
        Assert.Equal(ZupRights.Run, ZupRights.Required("POST", "/api/znode-upgrade/runs/7/ignore"));
        Assert.Equal(ZupRights.View, ZupRights.Required("GET", "/api/znode-upgrade/scripts"));

        var admin = User(Roles.Admin); var runner = User("Upgrader", "znode.run"); var looker = User("Looker", "view.znode"); var other = User("Reports", "view.reports");
        Assert.True(ZupRights.Has(admin, ZupRights.Manage));
        Assert.False(ZupRights.Has(runner, ZupRights.Manage)); Assert.True(ZupRights.Has(runner, ZupRights.Run)); Assert.True(ZupRights.Has(runner, ZupRights.View));
        Assert.False(ZupRights.Has(looker, ZupRights.Run)); Assert.True(ZupRights.Has(looker, ZupRights.View));
        Assert.False(ZupRights.Has(other, ZupRights.View));
        Assert.False(ZupRights.Has(User(Roles.Viewer), ZupRights.View)); Assert.False(ZupRights.Has(User(Roles.Operator), ZupRights.Run));
        Assert.False(Permissions.Exists(ZupRights.Manage));   // library setup can never be granted to a custom role

        // the request middleware lets the custom roles in (the API then checks the exact right) and keeps everyone else out
        Assert.True(RoleAccess.IsAllowed(new[] { "znode.run" }, "POST", "/api/znode-upgrade/runs"));
        Assert.True(RoleAccess.IsAllowed(new[] { "view.znode" }, "GET", "/ZnodeUpgrade"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.reports" }, "GET", "/ZnodeUpgrade"));
        Assert.False(RoleAccess.IsAllowed(new[] { "view.reports" }, "GET", "/api/znode-upgrade/scripts"));
        Assert.True(NavCatalog.CanSee(runner, NavCatalog.All.Single(t => t.Url == "/ZnodeUpgrade")));
        Assert.False(NavCatalog.CanSee(other, NavCatalog.All.Single(t => t.Url == "/ZnodeUpgrade")));
    }

    [Fact]
    public void Errors_are_sanitized()
    {
        Assert.DoesNotContain("hunter2", ZupText.Sanitize("Login failed; Password=hunter2;"));
    }

    [Fact]
    public void Execution_time_counts_every_attempt_and_leaves_out_the_wait_for_a_decision()
    {
        var t0 = new DateTime(2026, 11, 3, 8, 0, 0, DateTimeKind.Utc);
        // ran 10 min, waited 50 min for a decision, retried and ran 5 more min: execution 15 min, elapsed 65 min, waiting 50 min
        var done = ZupTiming.Of(15 * 60_000, false, t0.AddMinutes(60), t0, t0.AddMinutes(65), t0.AddHours(3));
        Assert.Equal(15 * 60_000, done.ExecMs); Assert.Equal(65 * 60_000, done.ElapsedMs); Assert.Equal(50 * 60_000, done.WaitingMs);
        // still running in its second attempt: the running attempt counts up to now
        var live = ZupTiming.Of(10 * 60_000, true, t0.AddMinutes(60), t0, null, t0.AddMinutes(62));
        Assert.Equal(12 * 60_000, live.ExecMs); Assert.Equal(62 * 60_000, live.ElapsedMs); Assert.Equal(50 * 60_000, live.WaitingMs);
        // never started
        var none = ZupTiming.Of(0, false, null, null, null, t0);
        Assert.Equal(0, none.ExecMs); Assert.Null(none.ElapsedMs);
        // wording: exact, never "about"
        Assert.Equal("under a second", ZupNotify.Exact(400));
        Assert.Equal("42 s", ZupNotify.Exact(42_300));
        Assert.Equal("7 min 05 s", ZupNotify.Exact(425_000));
        Assert.Equal("1 h 12 min", ZupNotify.Exact((72 * 60 + 30) * 1000L));
        var run = new ReportScheduler.Data.ZupRun { Status = "Completed", ExecMs = 15 * 60_000, FirstStartedUtc = t0, StartedUtc = t0.AddMinutes(60), FinishedUtc = t0.AddMinutes(65) };
        Assert.Equal("15 min 00 s (total elapsed 1 h 05 min, of which 50 min 00 s waiting for a decision)", ZupService.TimingText(run));
    }

    [Fact]
    public void Azure_rules_accept_xml_json_and_spatial_methods_and_know_more_on_premises_only_features()
    {
        // the user's query: XML shredding is supported in Azure SQL Database and is no finding at all
        const string xml = "CREATE PROCEDURE dbo.Filters @WhereClause xml AS\nSELECT\nTbl.Col.value('key[1]', 'varchar(max)') as filterName,\nTbl.Col.value('condition[1]', 'varchar(max)') WhereCondition\nFROM   @WhereClause.nodes('//filter') Tbl(Col);\n" +
            "DECLARE @h int; EXEC sp_xml_preparedocument @h OUTPUT, @WhereClause; SELECT * FROM OPENXML(@h, '/r', 2) WITH (k varchar(10)); EXEC sp_xml_removedocument @h;\n" +
            "SELECT * FROM OPENJSON(N'[]') WITH (k varchar(10) '$.k'); SELECT JSON_VALUE(N'{}', '$.a'), JSON_QUERY(N'{}', '$.b'), ISJSON(N'{}');\n" +
            "SELECT x.h.GetLevel(), x.g.STDistance(x.g), x.d.query('/a') FROM dbo.T x FOR XML PATH('r');\nRAISERROR('plain text %s', 16, 1, 'x'); RAISERROR(50000, 16, 1); THROW 50001, 'thrown', 1;";
        Assert.Empty(AzureRules.ScanModule("dbo", "Filters", "P", "SQL_STORED_PROCEDURE", xml));

        // how the dependency catalog records them: Tbl.Col.value is an ambiguous three-part name with "database" Tbl
        Assert.Null(AzureRules.ReferenceKind(null, "Tbl", "value", ambiguous: true, databaseExists: false, "Shop"));
        Assert.Null(AzureRules.ReferenceKind(null, "n", "nodes", true, false, "Shop"));
        Assert.Null(AzureRules.ReferenceKind(null, "a", "STAsText", true, false, "Shop"));
        Assert.Null(AzureRules.ReferenceKind(null, "a", "GetAncestor", true, false, "Shop"));
        Assert.Null(AzureRules.ReferenceKind(null, "Shop", "Orders", false, true, "Shop"));        // its own name
        Assert.Null(AzureRules.ReferenceKind(null, "tempdb", "#x", false, true, "Shop"));
        Assert.Equal("cross", AzureRules.ReferenceKind(null, "OtherDb", "Customers", false, false, "Shop"));
        Assert.Equal("cross", AzureRules.ReferenceKind(null, "Reports", "fn_total", true, true, "Shop"));   // ambiguous, but a database of that name exists
        Assert.Equal("unresolved", AzureRules.ReferenceKind(null, "Archive", "fn_total", true, false, "Shop"));
        Assert.Equal("linked", AzureRules.ReferenceKind("Remote", "Db", "T", false, false, "Shop"));

        // more features that exist only on SQL Server / Managed Instance
        string[] Cats(string body) => AzureRules.ScanModule("dbo", "P", "P", "SQL_STORED_PROCEDURE", "CREATE PROCEDURE dbo.P AS\n" + body).Select(f => f.Category).ToArray();
        Assert.Contains("Custom error messages", Cats("EXEC sp_addmessage 50001, 16, N'x';"));
        Assert.Equal(new[] { "Custom error messages" }, Cats("RAISERROR(50001, 16, 1);"));
        Assert.Contains("SQL Trace", Cats("EXEC sp_trace_create @id OUTPUT, 0, N'x';"));
        Assert.Contains("Backup and restore", Cats("BACKUP DATABASE Shop TO DISK = 'c:\\x.bak';"));
        Assert.Contains("File access", Cats("CREATE CERTIFICATE c FROM FILE = 'c:\\c.cer';"));
        Assert.Contains("Machine Learning Services", Cats("EXEC sp_execute_external_script @language = N'R', @script = N'';"));
        Assert.Contains("Undocumented procedure", Cats("EXEC sp_MSforeachtable 'UPDATE STATISTICS ?';"));
        Assert.Contains("Linked server", Cats("EXEC sp_addlinkedsrvlogin 'x';"));
        Assert.Contains("Server level", Cats("EXEC sp_addsrvrolemember 'x', 'sysadmin';"));
        Assert.Contains("Event notifications", Cats("CREATE EVENT NOTIFICATION n ON DATABASE FOR DDL_DATABASE_LEVEL_EVENTS TO SERVICE 's', 'current database';"));
        // line numbers survive block comments
        var f = Assert.Single(AzureRules.ScanModule("dbo", "P", "P", "SQL_STORED_PROCEDURE", "CREATE PROCEDURE dbo.P AS\n/* one\ntwo\nthree */\nEXEC sp_MSforeachdb 'x';"));
        Assert.Contains("line 5", f.Issue);
    }

    [Fact]
    public void A_stopped_run_resumes_as_the_same_run_only_when_nothing_changed_since()
    {
        ResumeStep St(int seq, string status, string? kind = null) => new(seq, status, kind);
        var stoppedMid = new[] { St(1, "Completed"), St(2, "Completed"), St(3, "Completed"), St(4, "Failed", "stopped"), St(5, "Pending"), St(6, "Pending"), St(7, "Pending") };
        var c = ZupResume.Check("Stopped", stoppedMid, false, false);
        Assert.True(c.Can); Assert.Equal(4, c.NextSeq); Assert.Equal(4, c.Left); Assert.False(c.NeedsDecision);   // continues at step 4 of 7, not at step 1

        var queued = ZupResume.Check("Stopped", new[] { St(1, "Pending"), St(2, "Pending") }, false, false);       // stopped before it started
        Assert.True(queued.Can); Assert.Equal(1, queued.NextSeq);
        var onError = ZupResume.Check("Stopped", new[] { St(1, "Completed"), St(2, "Failed", "sql"), St(3, "Pending") }, false, false);
        Assert.True(onError.Can); Assert.True(onError.NeedsDecision); Assert.Equal(2, onError.NextSeq);           // the decision comes back, nothing runs by itself

        Assert.False(ZupResume.Check("Stopped", new[] { St(1, "Completed"), St(2, "Skipped") }, false, false).Can);  // nothing left
        Assert.Contains("newer run", ZupResume.Check("Stopped", stoppedMid, true, false).Why);
        Assert.Contains("Another run", ZupResume.Check("Stopped", stoppedMid, false, true).Why);
        Assert.False(ZupResume.Check("Completed", stoppedMid, false, false).Can);
        Assert.False(ZupResume.Check("Running", stoppedMid, false, false).Can);

        Assert.Null(ZupResume.VersionGuard("9.7.2", null, "9.7.2"));
        Assert.Null(ZupResume.VersionGuard(null, "could not read", "9.8"));                                       // not known at the stop: step checks guard it
        Assert.Contains("changed since", ZupResume.VersionGuard("9.7.2", null, "9.8.0"));
        Assert.Contains("Resume continues this run from Step 4", ZupNotify.Stopped("Shop", "9.6", 4, 7, "x.sql", "9.7", null));
        Assert.DoesNotContain("Resume", ZupNotify.Stopped("Shop", "9.6", null, 7, null, "9.6", null));
        Assert.Equal(ZupRights.Run, ZupRights.Required("POST", "/api/znode-upgrade/runs/5/resume"));
    }
}
