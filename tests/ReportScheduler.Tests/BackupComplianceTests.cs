using System.Text.Json.Nodes;
using ReportScheduler.Data;
using ReportScheduler.Services.Dba;

namespace ReportScheduler.Tests;

/// <summary>Acceptance tests for the backup compliance engine. All times are UTC unless a zone is passed.</summary>
public class BackupComplianceTests
{
    // Monday 2026-10-26 10:00Z. The Sunday full is 2026-10-25 02:00Z (zone = UTC).
    private static readonly DateTime Now = new(2026, 10, 26, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime SunFull = new(2026, 10, 25, 2, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Horizon = new(2026, 10, 18, 2, 0, 0, DateTimeKind.Utc);
    private static long _id;

    private static BackupFacts Db(string name = "Sales", string rm = "FULL", Action<Dictionary<string, object>>? tweak = null) =>
        new(name, "ONLINE", rm, null, null, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, false, false, false, false, null, true);

    private static DbaBackupObservation Obs(string type, DateTime start, int minutes = 5, decimal first = 0, decimal last = 0, decimal ckpt = 0, decimal dbLsn = 0, decimal diffBase = 0, bool copyOnly = false, Guid? fork = null) => new()
    {
        Id = ++_id, DatabaseName = "Sales", BackupSetId = (int)_id, Type = type, StartUtc = start, FinishUtc = start.AddMinutes(minutes), IsCopyOnly = copyOnly,
        FirstLsn = first, LastLsn = last, CheckpointLsn = ckpt, DatabaseBackupLsn = dbLsn, DifferentialBaseLsn = diffBase == 0 ? null : diffBase,
        FirstRecoveryForkGuid = fork, LastRecoveryForkGuid = fork
    };

    private static DbaBackupObservation Full(DateTime start, bool copyOnly = false, decimal ckpt = 190) => Obs("D", start, 30, 100, 200, ckpt, ckpt, 0, copyOnly);

    /// <summary>A compliant week: previous full, this Sunday's full, diffs every 3h since, logs every 5 minutes up to <paramref name="logsUntil"/>.</summary>
    private static List<DbaBackupObservation> Healthy(DateTime? logsUntil = null, Func<DateTime, bool>? skipLog = null, Func<DateTime, bool>? skipDiff = null, Guid? fork = null)
    {
        var list = new List<DbaBackupObservation> { Full(Horizon, ckpt: 90), Full(SunFull) };
        for (var t = new DateTime(2026, 10, 25, 3, 0, 0, DateTimeKind.Utc); t <= Now; t = t.AddHours(3))
            if (skipDiff?.Invoke(t) != true) list.Add(Obs("I", t, 3, 210, 250, 240, 240, 190));
        decimal lsn = 300;
        for (var t = new DateTime(2026, 10, 25, 2, 35, 0, DateTimeKind.Utc); t <= (logsUntil ?? Now); t = t.AddMinutes(5))
        {
            if (skipLog?.Invoke(t) == true) { lsn += 10; continue; }
            list.Add(Obs("L", t, 1, lsn, lsn + 10, 0, 0, 0, false, fork)); lsn += 10;
        }
        return list;
    }

    private static DbBackupResult Run(List<DbaBackupObservation> obs, DateTime? now = null, BackupFacts? db = null, BackupPolicy? policy = null,
        List<RunningEvidence>? running = null, List<JobEvidence>? jobs = null, DateTime? horizon = null, bool complete = true)
        => BackupComplianceEngine.Evaluate(db ?? Db(), policy ?? new BackupPolicy { GapLookbackDays = 1 }, obs, running ?? new(), jobs ?? new(), now ?? Now, TimeZoneInfo.Utc, 0, horizon ?? Horizon, complete);

    private static BackupIssue? Issue(DbBackupResult r, string rule) => r.Issues.FirstOrDefault(i => i.RuleId == rule);

    // ------------------------------------------------------------------ 1. missed Sunday full
    [Fact]
    public void Healthy_week_is_healthy_with_no_issues()
    {
        var r = Run(Healthy());
        Assert.Empty(r.Issues);
        Assert.Equal(DbaStatus.Healthy, r.Verdict);
        Assert.Equal("Compliant", r.ScheduleCompliance);
    }

    [Fact]
    public void Missed_sunday_full_raises_critical_after_deadline()
    {
        var obs = Healthy().Where(o => o.Type != "D" || o.StartUtc != SunFull).ToList();
        var r = Run(obs);
        var issue = Issue(r, RuleIds.BackupFull);
        Assert.NotNull(issue);
        Assert.Equal(DbaSeverity.Critical, issue!.Severity);
        Assert.Contains(r.Occurrences, o => o.Kind == "Full" && o.ScheduledUtc == SunFull && OccStatus.IsProblem(o.Status));
    }

    [Fact]
    public void Full_inside_grace_is_pending_not_missed()
    {
        // 06:30Z is inside max duration (240) + grace (60) from 02:00Z.
        var obs = Healthy().Where(o => o.Type != "D" || o.StartUtc != SunFull).ToList();
        var r = Run(obs, new DateTime(2026, 10, 25, 6, 30, 0, DateTimeKind.Utc), horizon: Horizon);
        Assert.DoesNotContain(r.Issues, i => i.RuleId == RuleIds.BackupFull);
        Assert.Contains(r.Occurrences, o => o.Kind == "Full" && o.ScheduledUtc == SunFull && o.Status == OccStatus.Pending);
    }

    [Fact]
    public void No_full_ever_is_reported_as_never_backed_up()
    {
        var obs = new List<DbaBackupObservation>();
        var r = Run(obs, horizon: new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(Issue(r, RuleIds.BackupNever));
    }

    // ------------------------------------------------------------------ 2. missing differential occurrence
    [Fact]
    public void Missing_differential_occurrence_is_a_warning()
    {
        var missing = new DateTime(2026, 10, 26, 9, 0, 0, DateTimeKind.Utc);
        var r = Run(Healthy(skipDiff: t => t == missing));
        var issue = Issue(r, RuleIds.BackupDiff);
        Assert.NotNull(issue);
        Assert.Equal(DbaSeverity.Warning, issue!.Severity);
        Assert.Contains(r.Occurrences, o => o.Kind == "Differential" && o.ScheduledUtc == missing && OccStatus.IsProblem(o.Status));
    }

    [Fact]
    public void Differential_occurrence_still_in_grace_is_pending()
    {
        // 09:00 diff: max 30 + grace 15 = 09:45. At 09:40 it is still pending.
        var r = Run(Healthy(skipDiff: t => t.Hour == 9 && t.Day == 26, logsUntil: new DateTime(2026, 10, 26, 9, 40, 0, DateTimeKind.Utc)), new DateTime(2026, 10, 26, 9, 40, 0, DateTimeKind.Utc));
        Assert.DoesNotContain(r.Issues, i => i.RuleId == RuleIds.BackupDiff);
    }

    // ------------------------------------------------------------------ 3. log freshness vs grace
    [Fact]
    public void Log_freshness_breach_is_visible_before_the_alert_grace_expires()
    {
        // Last log finished 09:52, now 09:58: age 6 > 5 min interval (freshness breached) but occurrence 09:55 is inside its grace (to 09:59).
        var now = new DateTime(2026, 10, 26, 9, 58, 0, DateTimeKind.Utc);
        var obs = Healthy(logsUntil: new DateTime(2026, 10, 26, 9, 51, 0, DateTimeKind.Utc), skipLog: null);
        var r = Run(obs, now);
        var f = r.Freshness.Single(x => x.Kind == "Log");
        Assert.True(f.Breached);
        Assert.False(f.AlertBreached);
        Assert.DoesNotContain(r.Issues, i => i.RuleId is RuleIds.BackupLog or RuleIds.BackupFreshness);
    }

    [Fact]
    public void Log_backup_missing_after_grace_alerts_critical()
    {
        var now = new DateTime(2026, 10, 26, 10, 1, 0, DateTimeKind.Utc);
        var obs = Healthy(logsUntil: new DateTime(2026, 10, 26, 9, 50, 0, DateTimeKind.Utc));
        var r = Run(obs, now);
        Assert.Equal(DbaSeverity.Critical, Issue(r, RuleIds.BackupLog)!.Severity);
    }

    // ------------------------------------------------------------------ 4. SIMPLE recovery
    [Fact]
    public void Simple_database_gets_no_log_backup_alert()
    {
        var obs = Healthy().Where(o => o.Type != "L").ToList();
        var r = Run(obs, db: Db(rm: "SIMPLE"));
        Assert.DoesNotContain(r.Issues, i => i.Kind == "Log");
        Assert.All(r.Occurrences.Where(o => o.Kind == "Log"), o => Assert.Equal(OccStatus.NotApplicable, o.Status));
        Assert.Equal(DbaStatus.Healthy, r.Verdict);
    }

    [Fact]
    public void Expected_full_but_simple_is_its_own_violation_without_a_log_alert()
    {
        var r = Run(Healthy().Where(o => o.Type != "L").ToList(), db: Db(rm: "SIMPLE"), policy: new BackupPolicy { ExpectedRecoveryModel = "Full" });
        Assert.NotNull(Issue(r, RuleIds.BackupRecoveryModel));
        Assert.DoesNotContain(r.Issues, i => i.RuleId is RuleIds.BackupLog or RuleIds.BackupFreshness && i.Kind == "Log");
    }

    [Fact]
    public void Inferred_model_flags_a_database_that_had_log_backups_then_became_simple()
    {
        var obs = Healthy(logsUntil: new DateTime(2026, 10, 26, 6, 0, 0, DateTimeKind.Utc));
        var r = Run(obs, db: Db(rm: "SIMPLE"));
        Assert.NotNull(Issue(r, RuleIds.BackupRecoveryModel));
    }

    // ------------------------------------------------------------------ 5. copy-only
    [Fact]
    public void Copy_only_full_does_not_satisfy_the_full_requirement()
    {
        var obs = Healthy().Where(o => o.Type != "D" || o.StartUtc != SunFull).ToList();
        obs.Add(Full(SunFull.AddMinutes(30), copyOnly: true));
        var r = Run(obs);
        Assert.NotNull(Issue(r, RuleIds.BackupFull));
        Assert.Contains("copy-only", r.Occurrences.Single(o => o.Kind == "Full" && o.ScheduledUtc == SunFull).Evidence!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Copy_only_full_can_be_allowed_by_policy()
    {
        var obs = Healthy().Where(o => o.Type != "D" || o.StartUtc != SunFull).ToList();
        obs.Add(Full(SunFull.AddMinutes(30), copyOnly: true));
        var r = Run(obs, policy: new BackupPolicy { CopyOnlyFullCountsAsFull = true });
        Assert.Null(Issue(r, RuleIds.BackupFull));
    }

    [Fact]
    public void Differential_without_a_valid_non_copy_only_base_is_flagged()
    {
        // The only full that matches the diff base is copy-only: it can never be a differential base.
        var obs = Healthy().Where(o => o.Type != "D").ToList();
        obs.Add(Full(Horizon, copyOnly: true)); obs.Add(Full(SunFull, copyOnly: true));
        var r = Run(obs, policy: new BackupPolicy { CopyOnlyFullCountsAsFull = true });
        Assert.Equal("Invalid", r.DifferentialBase);
        Assert.NotNull(Issue(r, RuleIds.BackupDiffBase));
    }

    [Fact]
    public void Valid_differential_base_is_recognised()
    {
        var r = Run(Healthy());
        Assert.Equal("Valid", r.DifferentialBase);
    }

    [Fact]
    public void Unscheduled_non_copy_only_full_is_reported_because_it_resets_the_differential_base()
    {
        var obs = Healthy(); obs.Add(Full(new DateTime(2026, 10, 26, 8, 20, 0, DateTimeKind.Utc)));
        var r = Run(obs);
        Assert.NotNull(Issue(r, RuleIds.BackupUnexpectedFull));
    }

    // ------------------------------------------------------------------ 6. historical gaps persist
    [Fact]
    public void Gap_stays_visible_after_a_later_backup_succeeds()
    {
        var gapStart = new DateTime(2026, 10, 26, 6, 0, 0, DateTimeKind.Utc);
        var r = Run(Healthy(skipLog: t => t >= gapStart && t < gapStart.AddMinutes(30)));
        Assert.Equal(6, r.Occurrences.Count(o => o.Kind == "Log" && o.Status == OccStatus.Missed && o.ScheduledUtc >= gapStart));
        var gap = Issue(r, RuleIds.BackupGap);
        Assert.NotNull(gap);
        Assert.Null(Issue(r, RuleIds.BackupLog));   // the current occurrence succeeded: no "current" alert
    }

    [Fact]
    public void Old_gaps_remain_in_the_occurrence_list_after_the_alert_window_passes()
    {
        var gapStart = new DateTime(2026, 10, 25, 4, 0, 0, DateTimeKind.Utc);
        var r = Run(Healthy(skipLog: t => t >= gapStart && t < gapStart.AddMinutes(30)), policy: new BackupPolicy { GapLookbackDays = 3 });
        Assert.Contains(r.Occurrences, o => o.Kind == "Log" && o.Status == OccStatus.Missed && o.ScheduledUtc == gapStart);
        Assert.Null(Issue(r, RuleIds.BackupGap));   // outside the last-24h alerting window; the row itself is kept
    }

    // ------------------------------------------------------------------ evidence, never healthy by omission
    [Fact]
    public void Running_backup_is_not_a_completed_backup()
    {
        var obs = Healthy().Where(o => o.Type != "D" || o.StartUtc != SunFull).ToList();
        var now = new DateTime(2026, 10, 25, 3, 0, 0, DateTimeKind.Utc);
        var r = Run(obs.Where(o => o.StartUtc < now).ToList(), now, running: new() { new RunningEvidence("BACKUP DATABASE", SunFull.AddMinutes(1), 40) });
        var occ = r.Occurrences.Single(o => o.Kind == "Full" && o.ScheduledUtc == SunFull);
        Assert.Equal(OccStatus.Running, occ.Status);
        Assert.Null(occ.CompletedUtc);
    }

    [Fact]
    public void Running_backup_past_its_maximum_duration_is_flagged_as_overrun()
    {
        var obs = Healthy().Where(o => o.Type != "D" || o.StartUtc != SunFull).ToList();
        var now = new DateTime(2026, 10, 25, 8, 0, 0, DateTimeKind.Utc);
        var r = Run(obs.Where(o => o.StartUtc < now).ToList(), now, running: new() { new RunningEvidence("BACKUP DATABASE", SunFull, 70) });
        Assert.NotNull(Issue(r, RuleIds.BackupRunningOverrun));
    }

    [Fact]
    public void Purged_history_is_unknown_not_missed()
    {
        var r = Run(new(), horizon: Now.AddMinutes(1));
        Assert.DoesNotContain(r.Occurrences, o => o.Status == OccStatus.Missed);
        Assert.NotEqual(DbaStatus.Healthy, r.Verdict);
        Assert.Contains(r.Occurrences, o => o.Status == OccStatus.Unknown);
    }

    [Fact]
    public void Incomplete_history_collection_is_never_healthy()
    {
        var r = Run(Healthy(), complete: false);
        Assert.NotEqual(DbaStatus.Healthy, r.Verdict);
    }

    [Fact]
    public void Availability_group_secondary_without_backups_is_unknown_not_failed()
    {
        var db = Db() with { InAvailabilityGroup = true, PreferredBackupReplica = false };
        var r = Run(new() { Full(Horizon) }, db: db);
        Assert.DoesNotContain(r.Issues, i => i.Status == DbaStatus.Critical);
        Assert.Contains(r.Occurrences, o => o.Status == OccStatus.Unknown);
    }

    [Theory]
    [InlineData("OFFLINE")]
    [InlineData("RESTORING")]
    public void Databases_that_cannot_be_backed_up_are_not_applicable(string state)
    {
        var r = Run(new(), db: Db() with { State = state });
        Assert.False(r.Applicable);
        Assert.Empty(r.Issues);
    }

    [Fact]
    public void Excluded_standby_and_tempdb_are_not_applicable()
    {
        Assert.False(Run(new(), db: Db() with { Included = false }).Applicable);
        Assert.False(Run(new(), db: Db() with { IsStandby = true }).Applicable);
        Assert.False(Run(new(), db: Db("tempdb")).Applicable);
    }

    [Fact]
    public void New_database_is_not_expected_to_follow_the_schedule_during_onboarding()
    {
        var db = Db() with { CreatedUtc = Now.AddHours(-3) };
        var r = Run(new(), db: db);
        Assert.Empty(r.Issues);
        Assert.All(r.Occurrences, o => Assert.True(o.Status is OccStatus.NotApplicable or OccStatus.Pending or OccStatus.Running));
    }

    [Fact]
    public void Read_only_database_expects_only_a_full_backup()
    {
        var r = Run(Healthy().Where(o => o.Type == "D").ToList(), db: Db() with { IsReadOnly = true });
        Assert.Empty(r.Issues);
    }

    [Fact]
    public void System_databases_are_expected_to_have_full_backups_only()
    {
        var db = Db("Sales", "SIMPLE") with { IsSystem = true };
        var r = Run(Healthy().Where(o => o.Type == "D").ToList(), db: db, policy: new BackupPolicy { GapLookbackDays = 1, IncludeSystemDatabases = true });
        Assert.DoesNotContain(r.Occurrences, o => o.Kind != "Full");
        Assert.Empty(r.Issues);
    }

    [Fact]
    public void System_databases_are_left_out_by_default()
    {
        Assert.False(new BackupPolicy().IncludeSystemDatabases);
        var r = Run(new List<DbaBackupObservation>(), db: Db("msdb", "SIMPLE") with { IsSystem = true });   // no backup at all
        Assert.Empty(r.Issues);
    }

    // ------------------------------------------------------------------ chain
    [Fact]
    public void Gap_in_the_log_chain_is_critical_until_a_new_full_or_differential()
    {
        var obs = Healthy();
        var logs = obs.Where(o => o.Type == "L").OrderBy(o => o.FinishUtc).ToList();
        var victim = logs[logs.Count - 5];
        obs.Remove(victim);   // a missing log backup: next one starts after a hole in the LSN range
        var r = Run(obs);
        // a differential at 09:00 exists, victim is after it: current break
        Assert.Equal("Broken", r.ChainEvidence);
        Assert.NotNull(Issue(r, RuleIds.BackupLogChain));
    }

    [Fact]
    public void Chain_break_followed_by_a_differential_is_historical()
    {
        var obs = Healthy();
        var early = obs.Where(o => o.Type == "L" && o.FinishUtc < new DateTime(2026, 10, 26, 8, 0, 0, DateTimeKind.Utc)).OrderBy(o => o.FinishUtc).Skip(137).First();
        obs.Remove(early);
        var r = Run(obs);
        Assert.Equal("BrokenHistorical", r.ChainEvidence);
        Assert.Null(Issue(r, RuleIds.BackupLogChain));
    }

    [Fact]
    public void Recovery_fork_change_is_reported_as_a_fork()
    {
        var obs = Healthy();
        var logs = obs.Where(o => o.Type == "L").OrderBy(o => o.FinishUtc).ToList();
        var forkTime = logs[^3].FinishUtc;
        var g2 = Guid.NewGuid();
        foreach (var l in logs.Where(l => l.FinishUtc >= forkTime)) { l.FirstRecoveryForkGuid = g2; l.LastRecoveryForkGuid = g2; }
        foreach (var l in logs.Where(l => l.FinishUtc < forkTime)) { l.FirstRecoveryForkGuid = Guid.Empty; l.LastRecoveryForkGuid = Guid.Empty; }
        var chain = BackupComplianceEngine.AnalyzeLogChain(obs, Now.AddDays(-1));
        Assert.Contains(chain.Breaks, b => b.Fork);
    }

    // ------------------------------------------------------------------ failed job evidence
    [Fact]
    public void Failed_backup_job_turns_a_missing_backup_into_a_failure_with_evidence()
    {
        var missing = new DateTime(2026, 10, 26, 9, 0, 0, DateTimeKind.Utc);
        var r = Run(Healthy(skipDiff: t => t == missing), jobs: new() { new JobEvidence("DatabaseBackup - USER_DATABASES - DIFF", missing.AddMinutes(1), "Failed") });
        var occ = r.Occurrences.Single(o => o.Kind == "Differential" && o.ScheduledUtc == missing);
        Assert.Equal(OccStatus.Failed, occ.Status);
        Assert.Contains("DIFF", occ.Evidence!);
    }

    // ------------------------------------------------------------------ schedule + time zones
    [Fact]
    public void Default_schedule_matches_the_operating_model()
    {
        var p = new BackupPolicy();
        Assert.Equal("Sunday", p.FullDay);
        Assert.False(p.FullTimeConfirmed);        // the Sunday time is an unconfirmed default
        Assert.Equal(180, p.DiffIntervalMinutes);
        Assert.Equal(5, p.LogIntervalMinutes);
        Assert.Equal((60, 15, 2), (p.FullGraceMinutes, p.DiffGraceMinutes, p.LogGraceMinutes));
    }

    [Fact]
    public void Schedule_counts_are_right_for_one_day_and_week()
    {
        var p = new BackupPolicy();
        var from = new DateTime(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(8, BackupComplianceEngine.BuildSchedule(p, "Differential", TimeZoneInfo.Utc, 0, from, from.AddDays(1).AddSeconds(-1)).Count);
        Assert.Equal(288, BackupComplianceEngine.BuildSchedule(p, "Log", TimeZoneInfo.Utc, 0, from, from.AddDays(1).AddSeconds(-1)).Count);
        Assert.Single(BackupComplianceEngine.BuildSchedule(p, "Full", TimeZoneInfo.Utc, 0, from.AddDays(-1), from.AddDays(6)));
    }

    [Fact]
    public void Schedule_is_evaluated_in_the_schedule_time_zone()
    {
        var ist = DbaTime.FindZone("Asia/Kolkata") ?? DbaTime.FindZone("India Standard Time");
        Assert.NotNull(ist);
        var occ = BackupComplianceEngine.BuildSchedule(new BackupPolicy { FullTime = "02:00" }, "Full", ist, 0, new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 27, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 10, 24, 20, 30, 0, DateTimeKind.Utc), occ.Single().Start);   // Sunday 02:00 IST = Saturday 20:30Z
    }

    [Fact]
    public void Dst_changes_shift_the_utc_time_of_a_local_schedule()
    {
        var eastern = DbaTime.FindZone("America/New_York") ?? DbaTime.FindZone("Eastern Standard Time");
        Assert.NotNull(eastern);
        var summer = DbaTime.LocalToUtc(new DateTime(2026, 7, 5, 2, 0, 0), eastern);
        var winter = DbaTime.LocalToUtc(new DateTime(2026, 12, 6, 2, 0, 0), eastern);
        Assert.Equal(6, summer.Hour);   // UTC-4
        Assert.Equal(7, winter.Hour);   // UTC-5
    }

    [Fact]
    public void Fallback_offset_is_used_when_no_zone_is_known()
    {
        Assert.Equal(new DateTime(2026, 10, 25, 2, 0, 0, DateTimeKind.Utc), DbaTime.LocalToUtc(new DateTime(2026, 10, 25, 7, 30, 0), null, 330));
    }

    // ------------------------------------------------------------------ policy inheritance and validation
    [Fact]
    public void Policy_layers_resolve_global_environment_instance_database()
    {
        JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();
        var layers = new List<PolicyLayer>
        {
            new("Global", "", O("{\"LogGraceMinutes\":3}")),
            new("Environment", "Production", O("{\"LogGraceMinutes\":4,\"DiffGraceMinutes\":20}")),
            new("Instance", "7", O("{\"LogGraceMinutes\":5}")),
            new("Database", "7|Sales", O("{\"LogIntervalMinutes\":10}"))
        };
        var p = PolicyResolver.Resolve<BackupPolicy>(layers);
        Assert.Equal(5, p.LogGraceMinutes);       // instance beats environment beats global
        Assert.Equal(20, p.DiffGraceMinutes);     // inherited from environment
        Assert.Equal(10, p.LogIntervalMinutes);   // database override
        Assert.Equal(60, p.FullGraceMinutes);     // built-in default untouched
    }

    [Fact]
    public void Policy_unknown_property_is_ignored_and_corrupt_value_falls_back_to_defaults()
    {
        var layers = new List<PolicyLayer> { new("Global", "", JsonNode.Parse("{\"Nonsense\":1,\"LogGraceMinutes\":\"abc\"}")!.AsObject()) };
        var p = PolicyResolver.Resolve<BackupPolicy>(layers);
        Assert.Equal(2, p.LogGraceMinutes);
    }

    [Fact]
    public void Policy_validation_rejects_bad_values()
    {
        Assert.NotNull(PolicyResolver.Validate("backup", new BackupPolicy { FullTime = "25:00" }));
        Assert.NotNull(PolicyResolver.Validate("backup", new BackupPolicy { FullDay = "Funday" }));
        Assert.NotNull(PolicyResolver.Validate("backup", new BackupPolicy { LogIntervalMinutes = 0 }));
        Assert.NotNull(PolicyResolver.Validate("backup", new BackupPolicy { ScheduleTimeZoneId = "Mars/Olympus" }));
        Assert.NotNull(PolicyResolver.Validate("disk", new DiskPolicy { WarningUsedPct = 90, CriticalUsedPct = 85 }));
        Assert.Null(PolicyResolver.Validate("backup", new BackupPolicy()));
        Assert.Null(PolicyResolver.Validate("disk", new DiskPolicy()));
        Assert.Null(PolicyResolver.Validate("alerting", new AlertingPolicy()));
    }

    [Fact]
    public void Policy_diff_stores_only_what_changed()
    {
        var inherited = new BackupPolicy(); var edited = new BackupPolicy { LogGraceMinutes = 9 };
        var d = PolicyResolver.Diff(inherited, edited);
        Assert.Single(d); Assert.Equal(9, (int)d["LogGraceMinutes"]!);
    }
}
