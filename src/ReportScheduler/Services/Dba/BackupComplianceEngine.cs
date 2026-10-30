using System.Globalization;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

public static class OccStatus
{
    public const string Completed = "Completed";
    public const string CompletedLate = "CompletedLate";
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Overdue = "Overdue";
    public const string Missed = "Missed";
    public const string Failed = "Failed";
    public const string Unknown = "Unknown";
    public const string NotApplicable = "NotApplicable";
    public static bool IsProblem(string s) => s is Overdue or Missed or Failed;
}

public static class BackupKind
{
    public const string Full = "Full";
    public const string Differential = "Differential";
    public const string Log = "Log";
    public static readonly string[] All = { Full, Differential, Log };
    public static string Type(string kind) => kind switch { Full => "D", Differential => "I", _ => "L" };
}

/// <summary>Database facts the engine needs, with every time already converted to UTC.</summary>
public sealed record BackupFacts(
    string Database, string State, string? RecoveryModel, string? PreviousRecoveryModel, DateTime? RecoveryChangedUtc,
    DateTime? CreatedUtc, DateTime? LastRestoreUtc, bool IsReadOnly, bool IsSystem, bool IsStandby, bool InAvailabilityGroup, bool? PreferredBackupReplica, bool Included);

public sealed record JobEvidence(string JobName, DateTime RunUtc, string Outcome);
public sealed record RunningEvidence(string Command, DateTime StartUtc, double PercentComplete);

/// <summary>One expected backup. Times: scheduled start; expected finish (start + max duration); alert deadline (expected finish + grace); end of the window in which a backup still counts.</summary>
public sealed record Occurrence(string Kind, DateTime ScheduledUtc, DateTime ExpectedByUtc, DateTime DeadlineUtc, DateTime WindowEndUtc, string Status, DateTime? CompletedUtc, int? DelayMinutes, string? Evidence);

/// <summary>How recent the latest usable backup of a kind is, compared with how often it should happen. Independent of alert grace.</summary>
public sealed record Freshness(string Kind, DateTime? LastFinishUtc, int? AgeMinutes, int IntervalMinutes, bool Never, bool Breached, bool AlertBreached);

public sealed record BackupIssue(string RuleId, string Kind, string Status, string Severity, string Title, string Summary, Dictionary<string, string> Observed);

public sealed class DbBackupResult
{
    public string Database { get; init; } = "";
    public bool Applicable { get; init; } = true;
    public string? NotApplicableReason { get; init; }
    public List<Occurrence> Occurrences { get; init; } = new();
    public List<Freshness> Freshness { get; init; } = new();
    public List<BackupIssue> Issues { get; init; } = new();
    /// <summary>Healthy | Warning | Critical | Unknown | Unsupported (not applicable).</summary>
    public string Verdict { get; set; } = DbaStatus.Healthy;
    /// <summary>The separate evidence dimensions. A running or successful backup says nothing about whether it can be restored.</summary>
    public string ScheduleCompliance { get; set; } = "Unknown";
    public string ChainEvidence { get; set; } = "Unknown";
    public string MediaAccessibility { get; set; } = "NotChecked";
    public string Verification { get; set; } = "NotChecked";
    public string LastRestoreTest { get; set; } = "NotCollected";
    public string DifferentialBase { get; set; } = "Unknown";
}

/// <summary>
/// Deterministic backup compliance: builds the expected occurrences for the policy and checks the recorded history against them.
/// Pure (no I/O, no clock): everything is passed in, so every rule is unit-testable.
/// </summary>
public static class BackupComplianceEngine
{
    // ---------------------------------------------------------------- schedule

    public static List<(DateTime Start, DateTime WindowEnd)> BuildSchedule(BackupPolicy p, string kind, TimeZoneInfo? zone, int fallbackOffsetMinutes, DateTime fromUtc, DateTime toUtc)
    {
        var starts = new List<DateTime>();
        var fromLocal = DbaTime.UtcToLocal(fromUtc, zone, fallbackOffsetMinutes).Date.AddDays(-1);
        var toLocal = DbaTime.UtcToLocal(toUtc, zone, fallbackOffsetMinutes).Date.AddDays(1);
        if (kind == BackupKind.Full)
        {
            Enum.TryParse<DayOfWeek>(p.FullDay, true, out var dow);
            var t = TimeOnly.ParseExact(p.FullTime, "HH:mm", CultureInfo.InvariantCulture);
            for (var d = fromLocal; d <= toLocal; d = d.AddDays(1))
                if (d.DayOfWeek == dow) starts.Add(DbaTime.LocalToUtc(d + t.ToTimeSpan(), zone, fallbackOffsetMinutes));
        }
        else
        {
            var interval = kind == BackupKind.Differential ? p.DiffIntervalMinutes : p.LogIntervalMinutes;
            var anchor = TimeOnly.ParseExact(kind == BackupKind.Differential ? p.DiffAnchorTime : p.LogAnchorTime, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan();
            for (var d = fromLocal; d <= toLocal; d = d.AddDays(1))
                for (var off = anchor; off < TimeSpan.FromDays(1); off += TimeSpan.FromMinutes(interval))
                    starts.Add(DbaTime.LocalToUtc(d + off, zone, fallbackOffsetMinutes));
        }
        starts = starts.Distinct().OrderBy(x => x).ToList();
        var span = kind == BackupKind.Full ? TimeSpan.FromDays(7) : TimeSpan.FromMinutes(kind == BackupKind.Differential ? p.DiffIntervalMinutes : p.LogIntervalMinutes);
        var result = new List<(DateTime, DateTime)>();
        for (var i = 0; i < starts.Count; i++)
        {
            if (starts[i] < fromUtc || starts[i] > toUtc) continue;
            result.Add((starts[i], i + 1 < starts.Count ? starts[i + 1] : starts[i] + span));
        }
        return result;
    }

    private static (int MaxDur, int Grace) Timing(BackupPolicy p, string kind) => kind switch
    {
        BackupKind.Full => (p.FullMaxDurationMinutes, p.FullGraceMinutes),
        BackupKind.Differential => (p.DiffMaxDurationMinutes, p.DiffGraceMinutes),
        _ => (p.LogMaxDurationMinutes, p.LogGraceMinutes)
    };

    private static bool KindEnabled(BackupPolicy p, string kind) => kind switch { BackupKind.Full => p.FullEnabled, BackupKind.Differential => p.DiffEnabled, _ => p.LogEnabled };

    public static bool IsTempDb(string name) => string.Equals(name, "tempdb", StringComparison.OrdinalIgnoreCase);

    private static bool Qualifies(DbaBackupObservation o, string kind, BackupPolicy p) =>
        o.Type == BackupKind.Type(kind) && !o.IsDamaged &&
        (!o.IsCopyOnly || (kind == BackupKind.Full && p.CopyOnlyFullCountsAsFull));

    // ---------------------------------------------------------------- evaluate one database

    /// <param name="historyHorizonUtc">Earliest backup recorded in msdb for the server. Occurrences before it cannot be judged (history may have been purged): they are Unknown, not Missed.</param>
    /// <param name="historyComplete">False when the collector could not read all of msdb: absence of a backup is then Unknown.</param>
    public static DbBackupResult Evaluate(
        BackupFacts db, BackupPolicy p, IReadOnlyList<DbaBackupObservation> observations, IReadOnlyList<RunningEvidence> running, IReadOnlyList<JobEvidence> jobs,
        DateTime nowUtc, TimeZoneInfo? zone, int fallbackOffsetMinutes, DateTime? historyHorizonUtc, bool historyComplete = true)
    {
        var issues = new List<BackupIssue>();
        DbBackupResult NotApplicable(string why) => new() { Database = db.Database, Applicable = false, NotApplicableReason = why, Verdict = DbaStatus.Unsupported, ScheduleCompliance = "NotApplicable", ChainEvidence = "NotApplicable" };

        if (IsTempDb(db.Database)) return NotApplicable("tempdb is rebuilt at every start and cannot be backed up.");
        if (!db.Included) return NotApplicable("Excluded from monitoring by the connection's include/exclude list.");
        if (!p.Enabled) return NotApplicable("Backup monitoring is switched off by policy for this scope.");
        if (!string.Equals(db.State, "ONLINE", StringComparison.OrdinalIgnoreCase)) return NotApplicable($"Database is {db.State}: it cannot be backed up in this state.");
        if (db.IsStandby) return NotApplicable("Standby (log shipping secondary): backups are taken on the primary.");
        if (db.IsSystem && !p.IncludeSystemDatabases) return NotApplicable("System databases are excluded by policy.");

        var simple = string.Equals(db.RecoveryModel, "SIMPLE", StringComparison.OrdinalIgnoreCase);
        var lookbackFrom = nowUtc.AddDays(-p.GapLookbackDays);
        var early = TimeSpan.FromMinutes(p.EarlyToleranceMinutes);
        var onboardingEnd = new[] { db.CreatedUtc, db.LastRestoreUtc }.Where(x => x.HasValue).Select(x => x!.Value).DefaultIfEmpty(DateTime.MinValue).Max().AddHours(p.OnboardingGraceHours);
        var agUnsure = db.InAvailabilityGroup && db.PreferredBackupReplica != true;
        var relevant = observations.Where(o => string.Equals(o.DatabaseName, db.Database, StringComparison.OrdinalIgnoreCase)).OrderBy(o => o.FinishUtc).ToList();

        var occurrences = new List<Occurrence>();
        var kinds = new List<string> { BackupKind.Full };
        if (!db.IsSystem) { kinds.Add(BackupKind.Differential); kinds.Add(BackupKind.Log); }   // system databases: full only
        var fullStarts = BuildSchedule(p, BackupKind.Full, zone, fallbackOffsetMinutes, nowUtc.AddDays(-Math.Max(p.GapLookbackDays, 8)), nowUtc).Select(x => x.Start).ToList();

        foreach (var kind in kinds)
        {
            if (!KindEnabled(p, kind)) continue;
            var (maxDur, grace) = Timing(p, kind);
            var from = kind == BackupKind.Full ? nowUtc.AddDays(-Math.Max(p.GapLookbackDays, 8)) : lookbackFrom;
            var schedule = BuildSchedule(p, kind, zone, fallbackOffsetMinutes, from, nowUtc);
            var candidates = relevant.Where(o => Qualifies(o, kind, p)).ToList();
            var used = new HashSet<long>();
            var failedJobs = jobs.Where(j => j.Outcome == "Failed" && JobMatchesKind(j.JobName, kind)).ToList();

            foreach (var (start, windowEnd) in schedule)
            {
                var expectedBy = start.AddMinutes(maxDur); var deadline = expectedBy.AddMinutes(grace);
                string status; DateTime? completed = null; int? delay = null; string? evidence = null;

                // Not applicable first: a database that cannot be expected to follow the schedule.
                if (start < onboardingEnd) { status = OccStatus.NotApplicable; evidence = "Database is new or was recently restored (onboarding grace)."; }
                else if (kind == BackupKind.Log && simple) { status = OccStatus.NotApplicable; evidence = "SIMPLE recovery model: log backups are not possible."; }
                else if (kind == BackupKind.Log && db.RecoveryChangedUtc is { } rc && start < rc && string.Equals(db.PreviousRecoveryModel, "SIMPLE", StringComparison.OrdinalIgnoreCase)) { status = OccStatus.NotApplicable; evidence = "The database was in SIMPLE recovery at this time."; }
                else if (kind != BackupKind.Full && db.IsReadOnly) { status = OccStatus.NotApplicable; evidence = "Read-only database: only the full backup is expected."; }
                else
                {
                    var hit = candidates.FirstOrDefault(o => !used.Contains(o.Id) && o.FinishUtc >= start - early && o.FinishUtc < windowEnd);
                    if (hit is not null)
                    {
                        used.Add(hit.Id); completed = hit.FinishUtc;
                        if (hit.FinishUtc <= deadline) status = OccStatus.Completed;
                        else { status = OccStatus.CompletedLate; delay = (int)Math.Round((hit.FinishUtc - expectedBy).TotalMinutes); evidence = $"Finished {delay} min after the expected finish."; }
                    }
                    else
                    {
                        var run = running.FirstOrDefault(r => RunningMatchesKind(r.Command, kind) && r.StartUtc >= start - early && r.StartUtc < windowEnd);
                        var copyOnly = relevant.FirstOrDefault(o => o.Type == BackupKind.Type(kind) && o.IsCopyOnly && o.FinishUtc >= start - early && o.FinishUtc < windowEnd);
                        var failed = failedJobs.FirstOrDefault(j => j.RunUtc >= start - early && j.RunUtc < windowEnd);
                        var note = new List<string>();
                        if (copyOnly is not null) note.Add("A copy-only backup exists but does not satisfy the policy.");
                        if (failed is not null) note.Add($"Job '{failed.JobName}' failed at {failed.RunUtc:yyyy-MM-dd HH:mm}Z.");

                        if (run is not null && nowUtc <= deadline) { status = OccStatus.Running; note.Add($"Running since {run.StartUtc:HH:mm}Z, {run.PercentComplete:0}% done. A running backup is not a completed backup."); }
                        else if (nowUtc <= deadline) status = OccStatus.Pending;
                        else if (historyHorizonUtc is null || start < historyHorizonUtc || !historyComplete) { status = OccStatus.Unknown; note.Add(historyComplete ? "Backup history does not reach back this far (msdb may have been cleaned up)." : "Backup history could not be read completely."); }
                        else if (agUnsure) { status = OccStatus.Unknown; note.Add("Database is in an availability group and this replica is not the preferred backup replica: the backup may have run elsewhere."); }
                        else if (failed is not null) status = OccStatus.Failed;
                        else if (nowUtc < windowEnd) { status = OccStatus.Overdue; if (run is not null) note.Add($"Still running after its deadline ({run.PercentComplete:0}% done)."); }
                        else status = OccStatus.Missed;
                        evidence = note.Count == 0 ? null : string.Join(" ", note);
                    }
                }
                occurrences.Add(new Occurrence(kind, start, expectedBy, deadline, windowEnd, status, completed, delay, evidence));
            }
        }

        var freshness = BuildFreshness(db, p, relevant, kinds, nowUtc, simple);
        var result = new DbBackupResult { Database = db.Database, Occurrences = occurrences, Freshness = freshness, Issues = issues };

        // ---- current issues: the latest due occurrence per kind
        var anyFullEver = relevant.Any(o => Qualifies(o, BackupKind.Full, p));
        foreach (var kind in kinds)
        {
            // The latest occurrence that can be judged: one still inside its grace (Pending/Running) is not a verdict yet.
            var due = occurrences.Where(o => o.Kind == kind && o.Status is not (OccStatus.NotApplicable or OccStatus.Pending or OccStatus.Running)).OrderByDescending(o => o.ScheduledUtc).FirstOrDefault();
            if (due is null) continue;
            var (maxDur, _) = Timing(p, kind);
            var observed = new Dictionary<string, string> { ["Scheduled (UTC)"] = Iso(due.ScheduledUtc), ["Alert deadline (UTC)"] = Iso(due.DeadlineUtc), ["Status"] = due.Status };
            var sev = kind == BackupKind.Differential ? DbaSeverity.Warning : DbaSeverity.Critical;
            if (OccStatus.IsProblem(due.Status))
            {
                var running0 = running.FirstOrDefault(r => RunningMatchesKind(r.Command, kind) && r.StartUtc >= due.ScheduledUtc - early);
                if (running0 is not null && (nowUtc - running0.StartUtc).TotalMinutes > maxDur)
                    issues.Add(new BackupIssue(RuleIds.BackupRunningOverrun, kind, DbaStatus.Warning, DbaSeverity.Warning, $"{kind} backup is taking longer than expected",
                        $"A {kind.ToLowerInvariant()} backup started {running0.StartUtc:yyyy-MM-dd HH:mm}Z is still running after {(int)(nowUtc - running0.StartUtc).TotalMinutes} minutes (policy maximum {maxDur}). It is not counted as completed.",
                        observed.Concat(new[] { KeyValuePair.Create("Percent complete", $"{running0.PercentComplete:0}%") }).ToDictionary(x => x.Key, x => x.Value)));
                else if (kind == BackupKind.Full && !anyFullEver)
                    issues.Add(new BackupIssue(RuleIds.BackupNever, kind, DbaStatus.Critical, DbaSeverity.Critical, "No full backup on record",
                        "No usable full backup of this database exists in the collected history, and the onboarding grace has passed.", observed));
                else
                {
                    var rule = kind switch { BackupKind.Full => RuleIds.BackupFull, BackupKind.Differential => RuleIds.BackupDiff, _ => RuleIds.BackupLog };
                    issues.Add(new BackupIssue(rule, kind, sev == DbaSeverity.Critical ? DbaStatus.Critical : DbaStatus.Warning, sev,
                        $"{kind} backup {(due.Status == OccStatus.Failed ? "failed" : due.Status == OccStatus.Overdue ? "is overdue" : "was missed")}",
                        $"The {kind.ToLowerInvariant()} backup scheduled for {due.ScheduledUtc:yyyy-MM-dd HH:mm}Z has {(due.Status == OccStatus.Failed ? "failed" : "no completed backup")}. {due.Evidence}".Trim(), observed));
                }
            }
            else if (due.Status == OccStatus.Unknown)
                issues.Add(new BackupIssue(RuleIds.BackupHistoryIncomplete, kind, DbaStatus.Unknown, DbaSeverity.Info, $"{kind} backup status cannot be determined",
                    due.Evidence ?? "Not enough backup history to decide.", observed));
        }

        // ---- gaps in the last 24h that are no longer the current occurrence: they stay visible after a later success
        var recentGaps = occurrences.Where(o => OccStatus.IsProblem(o.Status) && o.WindowEndUtc <= nowUtc && o.ScheduledUtc >= nowUtc.AddHours(-24)).ToList();
        foreach (var g in recentGaps.GroupBy(x => x.Kind))
            issues.Add(new BackupIssue(RuleIds.BackupGap, g.Key, DbaStatus.Warning, DbaSeverity.Warning, $"{g.Count()} missed {g.Key.ToLowerInvariant()} backup(s) in the last 24 hours",
                $"Earlier expected {g.Key.ToLowerInvariant()} backups were missed (first {g.Min(x => x.ScheduledUtc):yyyy-MM-dd HH:mm}Z). Later backups may have succeeded, but the recovery points in between are gone.",
                new Dictionary<string, string> { ["Missed occurrences"] = g.Count().ToString(CultureInfo.InvariantCulture), ["First (UTC)"] = Iso(g.Min(x => x.ScheduledUtc)), ["Last (UTC)"] = Iso(g.Max(x => x.ScheduledUtc)) }));

        // ---- freshness (independent of schedule anchors): flags a stale backup even if the configured schedule does not match the real one
        foreach (var f in freshness.Where(f => f.AlertBreached && !f.Never))
            if (!issues.Any(i => i.Kind == f.Kind && i.RuleId is RuleIds.BackupFull or RuleIds.BackupDiff or RuleIds.BackupLog or RuleIds.BackupNever or RuleIds.BackupRunningOverrun))
                issues.Add(new BackupIssue(RuleIds.BackupFreshness, f.Kind, agUnsure || !historyComplete ? DbaStatus.Unknown : DbaStatus.Critical, agUnsure || !historyComplete ? DbaSeverity.Info : f.Kind == BackupKind.Differential ? DbaSeverity.Warning : DbaSeverity.Critical,
                    $"Latest {f.Kind.ToLowerInvariant()} backup is older than the policy allows",
                    $"Latest usable {f.Kind.ToLowerInvariant()} backup finished {f.AgeMinutes} minutes ago; it should happen every {f.IntervalMinutes} minutes.",
                    new Dictionary<string, string> { ["Last finish (UTC)"] = Iso(f.LastFinishUtc!.Value), ["Age (min)"] = f.AgeMinutes!.Value.ToString(CultureInfo.InvariantCulture), ["Interval (min)"] = f.IntervalMinutes.ToString(CultureInfo.InvariantCulture) }));

        // ---- recovery model
        var hadLogs = relevant.Any(o => o.Type == "L" && !o.IsCopyOnly && o.FinishUtc >= nowUtc.AddDays(-p.InferenceLookbackDays));
        var expectFull = !db.IsSystem && (p.ExpectedRecoveryModel == "Full" || (p.ExpectedRecoveryModel == "Inferred" && hadLogs));
        if (simple && expectFull && start0(db, onboardingEnd, nowUtc))
            issues.Add(new BackupIssue(RuleIds.BackupRecoveryModel, BackupKind.Log, DbaStatus.Critical, DbaSeverity.Critical, "Database is in SIMPLE recovery but is expected to use FULL",
                p.ExpectedRecoveryModel == "Full" ? "Policy requires FULL recovery for user databases. Log backups are impossible in SIMPLE, so point-in-time recovery is lost; no log-backup alert is raised for this database because this is the real problem."
                    : $"This database had log backups within the last {p.InferenceLookbackDays} days and is now SIMPLE. Point-in-time recovery has silently stopped.",
                new Dictionary<string, string> { ["Recovery model"] = db.RecoveryModel ?? "?", ["Previous"] = db.PreviousRecoveryModel ?? "unknown", ["Changed (UTC)"] = db.RecoveryChangedUtc is { } c ? Iso(c) : "unknown" }));

        // ---- differential base
        var baseState = DifferentialBaseState(relevant, p);
        result.DifferentialBase = baseState.State;
        if (baseState.State == "Invalid" && !db.IsSystem)
            issues.Add(new BackupIssue(RuleIds.BackupDiffBase, BackupKind.Differential, DbaStatus.Warning, DbaSeverity.Warning, "Differential backups have no valid full base",
                baseState.Detail, new Dictionary<string, string> { ["Detail"] = baseState.Detail }));

        // ---- unscheduled full (resets the differential base)
        if (!db.IsSystem && p.FullEnabled)
        {
            var fullOcc = occurrences.Where(o => o.Kind == BackupKind.Full).ToList();
            // A full that satisfied a scheduled occurrence (even late, e.g. the manual re-run of a missed one) is the planned backup, not an extra one.
            var unplanned = relevant.Where(o => o.Type == "D" && !o.IsCopyOnly && o.StartUtc >= lookbackFrom
                && !fullOcc.Any(f => f.CompletedUtc == o.FinishUtc || (o.StartUtc >= f.ScheduledUtc - early && o.StartUtc <= f.DeadlineUtc))).ToList();
            if (unplanned.Count > 0 && p.DiffEnabled)
                issues.Add(new BackupIssue(RuleIds.BackupUnexpectedFull, BackupKind.Full, DbaStatus.Warning, DbaSeverity.Warning, "Full backup taken outside the schedule (not copy-only)",
                    $"{unplanned.Count} non-copy-only full backup(s) ran outside the scheduled window (latest {unplanned.Max(x => x.StartUtc):yyyy-MM-dd HH:mm}Z). A full backup that is not copy-only becomes the new differential base: later differentials depend on it, so an ad-hoc full backup that is stored elsewhere can break restores.",
                    new Dictionary<string, string> { ["Count"] = unplanned.Count.ToString(CultureInfo.InvariantCulture), ["Latest (UTC)"] = Iso(unplanned.Max(x => x.StartUtc)) }));
        }

        // ---- log chain
        if (!simple && !db.IsSystem && p.LogEnabled)
        {
            var chain = AnalyzeLogChain(relevant, lookbackFrom);
            result.ChainEvidence = chain.Breaks.Count == 0 ? (relevant.Any(o => o.Type == "L") ? "Continuous" : "NoLogBackups") : chain.CurrentBreak ? "Broken" : "BrokenHistorical";
            foreach (var br in chain.Breaks.Where(b => b.Current))
                issues.Add(new BackupIssue(RuleIds.BackupLogChain, BackupKind.Log, DbaStatus.Critical, DbaSeverity.Critical, br.Fork ? "Log backup chain forked" : "Log backup chain is broken",
                    br.Description + " No full or differential backup has been taken since, so point-in-time restore across this point is not possible.",
                    new Dictionary<string, string> { ["At (UTC)"] = Iso(br.AtUtc), ["Detail"] = br.Description }));
        }
        else result.ChainEvidence = simple ? "NotApplicable" : db.IsSystem ? "NotApplicable" : "Unknown";

        // ---- verification evidence from what msdb records (not a restore test)
        var latestFull = relevant.LastOrDefault(o => Qualifies(o, BackupKind.Full, p));
        result.Verification = latestFull is null ? "NotChecked" : latestFull.HasChecksum ? "ChecksumRecorded" : "NoChecksum";

        // ---- verdict
        result.ScheduleCompliance = ScheduleSummary(occurrences);
        if (issues.Count > 0) result.Verdict = DbaStatus.Worst(issues.Select(i => i.Status));
        else if (occurrences.All(o => o.Status is OccStatus.NotApplicable or OccStatus.Unknown)) result.Verdict = DbaStatus.Unknown;   // nothing was actually checked
        else result.Verdict = DbaStatus.Healthy;
        if (!historyComplete && result.Verdict == DbaStatus.Healthy) result.Verdict = DbaStatus.Unknown;
        return result;
    }

    private static bool start0(BackupFacts db, DateTime onboardingEnd, DateTime now) => now >= onboardingEnd;

    private static string Iso(DateTime d) => d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z";

    private static string ScheduleSummary(List<Occurrence> occ)
    {
        var relevant = occ.Where(o => o.Status != OccStatus.NotApplicable).ToList();
        if (relevant.Count == 0) return "NotApplicable";
        if (relevant.Any(o => OccStatus.IsProblem(o.Status))) return relevant.Any(o => o.Kind != BackupKind.Differential && OccStatus.IsProblem(o.Status)) ? "NonCompliant" : "PartiallyCompliant";
        if (relevant.Any(o => o.Status == OccStatus.Unknown)) return "Unknown";
        return "Compliant";
    }

    private static bool JobMatchesKind(string job, string kind)
    {
        var j = job.ToLowerInvariant();
        return kind switch
        {
            BackupKind.Full => j.Contains("full"),
            BackupKind.Differential => j.Contains("diff"),
            _ => j.Contains("log") || j.Contains("tlog") || j.Contains("transaction")
        };
    }

    private static bool RunningMatchesKind(string command, string kind)
    {
        var c = command.ToUpperInvariant();
        return kind == BackupKind.Log ? c.StartsWith("BACKUP LOG", StringComparison.Ordinal) : c.StartsWith("BACKUP DATABASE", StringComparison.Ordinal);
    }

    private static List<Freshness> BuildFreshness(BackupFacts db, BackupPolicy p, List<DbaBackupObservation> relevant, List<string> kinds, DateTime now, bool simple)
    {
        var list = new List<Freshness>();
        foreach (var kind in kinds)
        {
            if (!KindEnabled(p, kind)) continue;
            if (kind == BackupKind.Log && simple) continue;
            if (kind != BackupKind.Full && db.IsReadOnly) continue;
            var (maxDur, grace) = Timing(p, kind);
            var interval = kind == BackupKind.Full ? 7 * 24 * 60 : kind == BackupKind.Differential ? p.DiffIntervalMinutes : p.LogIntervalMinutes;
            var last = relevant.Where(o => Qualifies(o, kind, p)).OrderByDescending(o => o.FinishUtc).FirstOrDefault();
            if (last is null) { list.Add(new Freshness(kind, null, null, interval, true, true, true)); continue; }
            var age = (int)Math.Max(0, (now - last.FinishUtc).TotalMinutes);
            list.Add(new Freshness(kind, last.FinishUtc, age, interval, false, age > interval, age > interval + maxDur + grace));
        }
        return list;
    }

    // ---------------------------------------------------------------- differential base

    /// <summary>The latest differential must have been taken on top of a full backup that is on record and is not copy-only (a copy-only backup never becomes a differential base).</summary>
    public static (string State, string Detail) DifferentialBaseState(IReadOnlyList<DbaBackupObservation> relevant, BackupPolicy p)
    {
        var diff = relevant.Where(o => o.Type == "I" && !o.IsDamaged).OrderByDescending(o => o.FinishUtc).FirstOrDefault();
        if (diff is null) return ("Unknown", "No differential backup on record.");
        if (diff.DifferentialBaseLsn is null) return ("Unknown", "The differential backup records no base LSN.");
        var bases = relevant.Where(o => o.Type == "D" && !o.IsCopyOnly && !o.IsDamaged).ToList();
        var match = bases.FirstOrDefault(o => o.CheckpointLsn == diff.DifferentialBaseLsn);
        if (match is null)
            return ("Invalid", $"The latest differential (finished {diff.FinishUtc:yyyy-MM-dd HH:mm}Z) is based on a full backup (LSN {diff.DifferentialBaseLsn:0}) that is not in the recorded history, or was a copy-only backup. Restoring it needs that full backup.");
        var newer = bases.Where(o => o.FinishUtc > match.FinishUtc).OrderByDescending(o => o.FinishUtc).FirstOrDefault();
        return newer is null ? ("Valid", "Based on the latest full backup.") : ("Superseded", $"A newer full backup finished {newer.FinishUtc:yyyy-MM-dd HH:mm}Z; no differential has been taken on it yet.");
    }

    // ---------------------------------------------------------------- log chain

    public sealed record ChainBreak(DateTime AtUtc, bool Fork, string Description, bool Current);
    public sealed record ChainAnalysis(List<ChainBreak> Breaks, bool CurrentBreak);

    public static ChainAnalysis AnalyzeLogChain(IReadOnlyList<DbaBackupObservation> relevant, DateTime fromUtc)
    {
        var breaks = new List<ChainBreak>();
        var logs = relevant.Where(o => o.Type == "L" && !o.IsCopyOnly && !o.IsDamaged && o.FinishUtc >= fromUtc).OrderBy(o => o.FinishUtc).ThenBy(o => o.FirstLsn).ToList();
        var reseed = relevant.Where(o => (o.Type == "D" && !o.IsCopyOnly || o.Type == "I") && !o.IsDamaged).Select(o => o.FinishUtc).DefaultIfEmpty(DateTime.MinValue).Max();
        for (var i = 1; i < logs.Count; i++)
        {
            var prev = logs[i - 1]; var cur = logs[i];
            if (prev.LastLsn is { } pl && cur.FirstLsn is { } cf && cf > pl)
                breaks.Add(new ChainBreak(cur.FinishUtc, false, $"Gap between the log backup finished {prev.FinishUtc:yyyy-MM-dd HH:mm}Z and the one finished {cur.FinishUtc:yyyy-MM-dd HH:mm}Z: log records are missing from the chain.", cur.FinishUtc >= reseed));
            else if (prev.LastRecoveryForkGuid is { } pg && cur.FirstRecoveryForkGuid is { } cg && pg != cg)
                breaks.Add(new ChainBreak(cur.FinishUtc, true, $"Recovery fork changed between the log backups finished {prev.FinishUtc:yyyy-MM-dd HH:mm}Z and {cur.FinishUtc:yyyy-MM-dd HH:mm}Z (a restore or point-in-time recovery created a new fork).", cur.FinishUtc >= reseed));
        }
        return new ChainAnalysis(breaks, breaks.Any(b => b.Current));
    }
}
