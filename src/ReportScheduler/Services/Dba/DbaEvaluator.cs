using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

public sealed record FindingCandidate(string RuleId, string? Database, string? Object, string Severity, string Status, string Confidence, string Title, string Summary, RecommendationDetail Detail, int Sustained = 1);

/// <summary>
/// Deterministic rule engine: reads what the collectors stored, applies the policies, and keeps the findings table current.
/// No model or network call is involved. When the data a rule needs is stale or missing, the rule does not run and its findings are
/// held as they are: absence of evidence never clears a problem and never reports Healthy.
/// </summary>
public sealed partial class DbaEvaluationService
{
    private readonly AppDbContext _db;
    private readonly DbaPolicyService _policies;
    private readonly DbaIncidentManager _incidents;
    private readonly DbaOptions _opt;
    public DbaEvaluationService(AppDbContext db, DbaPolicyService policies, DbaIncidentManager incidents, IOptions<DbaOptions> opt)
    { _db = db; _policies = policies; _incidents = incidents; _opt = opt.Value; }

    /// <summary>Which families to re-evaluate after a collector ran.</summary>
    public static string[] FamiliesAfter(string collector) => collector switch
    {
        Collectors.Availability => new[] { "availability", "collectors" },
        Collectors.Inventory => new[] { "collectors", "backup" },
        Collectors.BackupHistory => new[] { "backup", "collectors" },
        Collectors.Disk => new[] { "disk", "collectors" },
        Collectors.Perf => new[] { "perf", "collectors" },
        Collectors.Blocking => new[] { "blocking", "collectors" },
        Collectors.Deadlocks => new[] { "deadlock", "collectors" },
        Collectors.Queries => new[] { "query", "collectors" },
        Collectors.Indexes or Collectors.Config => new[] { "collectors" },
        Collectors.AzureResources => new[] { "azure", "collectors" },
        Collectors.Baseline => new[] { "baseline", "collectors" },
        _ => Array.Empty<string>()
    };

    public async Task EvaluateAsync(int targetId, string family, DateTime nowUtc, CancellationToken ct)
    {
        var profile = await _db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == targetId, ct);
        if (profile is not { MonitoringEnabled: true }) return;
        var info = await _db.DbaTargetInfos.AsNoTracking().FirstOrDefaultAsync(i => i.TargetId == targetId, ct);
        var alerting = await _policies.EffectiveAsync<AlertingPolicy>(PolicyKeys.Alerting, targetId, profile.Environment, null, ct);

        List<FindingCandidate>? candidates = family switch
        {
            "availability" => await AvailabilityAsync(targetId, profile, alerting, nowUtc, ct),
            "collectors" => await CollectorsAsync(targetId, profile, info, alerting, nowUtc, ct),
            "backup" => await BackupAsync(targetId, profile, info, alerting, nowUtc, ct),
            "disk" => await DiskAsync(targetId, profile, info, alerting, nowUtc, ct),
            "perf" => await PerfAsync(targetId, profile, info, alerting, nowUtc, ct),
            "blocking" => await BlockingAsync(targetId, profile, info, alerting, nowUtc, ct),
            "deadlock" => await DeadlockAsync(targetId, profile, info, alerting, nowUtc, ct),
            "query" => await QueryAsync(targetId, profile, info, alerting, nowUtc, ct),
            "workers" => await WorkersAsync(targetId, profile, alerting, nowUtc, ct),
            "azure" => await AzureEvalAsync(targetId, profile, info, alerting, nowUtc, ct),
            "baseline" => await BaselineEvalAsync(targetId, profile, info, alerting, nowUtc, ct),
            _ => null
        };
        if (candidates is null) return;     // evidence not good enough to judge: hold current findings
        var touched = await UpsertAsync(targetId, family, candidates, alerting, nowUtc, ct);
        await _incidents.ProcessAsync(targetId, profile, touched, alerting, nowUtc, ct);
    }

    // ------------------------------------------------------------------ helpers

    private static string Downgrade(string severity, DbaTargetProfile profile, AlertingPolicy a) =>
        a.DowngradeNonProduction && !string.Equals(profile.Environment, "Production", StringComparison.OrdinalIgnoreCase)
            ? severity switch { DbaSeverity.Emergency => DbaSeverity.Critical, DbaSeverity.Critical => DbaSeverity.Warning, _ => severity }
            : severity;

    private async Task<DbaCollectorRun?> LastRun(int targetId, string collector, bool successOnly, CancellationToken ct)
    {
        var q = _db.DbaCollectorRuns.AsNoTracking().Where(r => r.TargetId == targetId && r.Collector == collector && r.Status != "Skipped");
        if (successOnly) q = q.Where(r => r.Status == "Ok" || r.Status == "Partial");
        return await q.OrderByDescending(r => r.StartedUtc).FirstOrDefaultAsync(ct);
    }

    private bool IsStale(DbaCollectorRun? lastOk, string collector, AlertingPolicy a, DateTime nowUtc) =>
        lastOk is null || (nowUtc - lastOk.StartedUtc).TotalSeconds > _opt.IntervalFor(collector) * a.StaleAfterIntervals;

    private static string Key(int targetId, string ruleId, string? db, string? obj) => $"{targetId}|{ruleId}|{db}|{obj}";

    // ------------------------------------------------------------------ availability

    private async Task<List<FindingCandidate>?> AvailabilityAsync(int targetId, DbaTargetProfile profile, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var sched = await _db.DbaCollectorSchedules.AsNoTracking().FirstOrDefaultAsync(s => s.TargetId == targetId && s.Collector == Collectors.Availability, ct);
        var list = new List<FindingCandidate>();
        if (sched is null) return list;
        if (sched.ConsecutiveFailures < a.UnreachableAfterFailures) return list;
        var last = await LastRun(targetId, Collectors.Availability, false, ct);
        var lastOk = await LastRun(targetId, Collectors.Availability, true, ct);
        var sev = Downgrade(DbaSeverity.Critical, profile, a);
        var observed = new Dictionary<string, string>
        {
            ["Consecutive failed checks"] = sched.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture),
            ["Last error"] = last?.Error ?? "unknown",
            ["Last successful check (UTC)"] = lastOk is null ? "never" : lastOk.StartedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z"
        };
        var d = DbaRuleCatalog.Build(RuleIds.Availability, "server", sev, "High", observed, $"last {sched.ConsecutiveFailures} consecutive checks", "Connection attempt from the monitoring service", "Full",
            $"Policy: unreachable after {a.UnreachableAfterFailures} consecutive failures.", new[] { "The connection could not be opened or the query did not return." }, new[] { "A failed connection does not say which side failed: server, network, firewall or credentials." });
        list.Add(new FindingCandidate(RuleIds.Availability, null, null, sev, DbaStatus.Unreachable, "High", "Server is not reachable", $"{sched.ConsecutiveFailures} consecutive availability checks failed. {last?.Error}".Trim(), d, 1));
        return list;
    }

    // ------------------------------------------------------------------ collectors

    private async Task<List<FindingCandidate>?> CollectorsAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var list = new List<FindingCandidate>();
        var unreachable = await _db.DbaFindings.AsNoTracking().AnyAsync(f => f.TargetId == targetId && f.RuleId == RuleIds.Availability && f.Active, ct);
        if (unreachable) return null;   // the cause is already reported; do not pile Stale/Failed findings on top of it, and keep the existing ones
        var platform = info?.PlatformClass ?? PlatformClass.Unknown;
        var caps = await _db.DbaCapabilities.AsNoTracking().Where(c => c.TargetId == targetId).ToListAsync(ct);
        foreach (var collector in Collectors.All)
        {
            if (!DbaCapabilityMatrix.Applies(collector, platform) && collector != Collectors.Availability) continue;
            if (collector == Collectors.Availability) continue;    // reported as AVAIL-001
            var sched = await _db.DbaCollectorSchedules.AsNoTracking().FirstOrDefaultAsync(s => s.TargetId == targetId && s.Collector == collector, ct);
            var last = await LastRun(targetId, collector, false, ct);
            var lastOk = await LastRun(targetId, collector, true, ct);
            if (last is null) continue;
            var window = $"collector '{collector}', interval {_opt.IntervalFor(collector)} s";

            if (last.Status == "PermissionMissing")
            {
                var cap = caps.FirstOrDefault(c => c.Remediation is not null && Required(collector).Contains(c.Key));
                var observed = new Dictionary<string, string> { ["Collector"] = collector, ["Detail"] = last.Error ?? "" };
                var d = DbaRuleCatalog.Build(RuleIds.PermissionMissing, collector, DbaSeverity.Warning, "High", observed, "last run", "Collector run result", "None", null,
                    new[] { $"The last run of '{collector}' was refused: {last.Error}" }, null, cap?.Remediation);
                list.Add(new FindingCandidate(RuleIds.PermissionMissing, null, collector, Downgrade(DbaSeverity.Warning, profile, a), DbaStatus.PermissionMissing, "High",
                    $"Monitoring permission missing for {collector}", last.Error ?? "Permission denied.", d, 1));
                continue;
            }
            if (last.Status == "Unsupported") continue;     // not a fault: shown on the capability matrix
            if (last.Status == "Failed" && (sched?.ConsecutiveFailures ?? 1) >= 2)
            {
                var d = DbaRuleCatalog.Build(RuleIds.CollectorFailed, collector, DbaSeverity.Warning, "High", new Dictionary<string, string> { ["Collector"] = collector, ["Consecutive failures"] = (sched?.ConsecutiveFailures ?? 1).ToString(CultureInfo.InvariantCulture), ["Error"] = last.Error ?? "" },
                    window, "Collector run result", "None", null, new[] { $"The last {sched?.ConsecutiveFailures} runs failed: {last.Error}" }, new[] { "Checks that depend on this collector are Unknown until it succeeds." });
                list.Add(new FindingCandidate(RuleIds.CollectorFailed, null, collector, Downgrade(DbaSeverity.Warning, profile, a), DbaStatus.Unknown, "High", $"Collector '{collector}' is failing", last.Error ?? "The collector failed.", d, 1));
                continue;
            }
            if (last.Status == "Partial")
            {
                var d = DbaRuleCatalog.Build(RuleIds.CollectorFailed, collector, DbaSeverity.Warning, "High", new Dictionary<string, string> { ["Collector"] = collector, ["Completeness"] = last.Completeness, ["Detail"] = last.Error ?? "" },
                    window, "Collector run result", "Partial", null, new[] { last.Error ?? "The collector returned only part of the data." }, new[] { "A partial result is never reported as Healthy." });
                list.Add(new FindingCandidate(RuleIds.CollectorFailed, null, collector, DbaSeverity.Info, DbaStatus.Unknown, "High", $"Collector '{collector}' returned partial data", last.Error ?? "Partial data.", d, 1));
                continue;
            }
            if (IsStale(lastOk, collector, a, now))
            {
                var d = DbaRuleCatalog.Build(RuleIds.CollectorFailed, collector, DbaSeverity.Warning, "High",
                    new Dictionary<string, string> { ["Collector"] = collector, ["Last success (UTC)"] = lastOk is null ? "never" : lastOk.StartedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z", ["Allowed age (s)"] = (_opt.IntervalFor(collector) * a.StaleAfterIntervals).ToString(CultureInfo.InvariantCulture) },
                    window, "Collector run history", "None", $"Policy: stale after {a.StaleAfterIntervals} missed intervals.", new[] { "No successful run within the allowed age." }, null);
                list.Add(new FindingCandidate(RuleIds.CollectorFailed, null, collector, Downgrade(DbaSeverity.Warning, profile, a), DbaStatus.Stale, "High", $"Collector '{collector}' data is stale", "No successful collection within the expected time.", d, 1));
            }
        }
        return list;
    }

    private static string[] Required(string collector) => collector switch
    {
        Collectors.BackupHistory => new[] { Cap.BackupHistory, Cap.AgentJobs },
        Collectors.Disk => new[] { Cap.VolumeStats },
        Collectors.Deadlocks => new[] { Cap.ExtendedEvents },
        Collectors.Perf => new[] { Cap.ServerState, Cap.PerfCounters },
        _ => new[] { Cap.ServerState }
    };

    // ------------------------------------------------------------------ backup

    /// <summary>Where backup and space checks run: SQL Server you host, and Azure SQL Database (automated backups, database space). Not Managed Instance.</summary>
    internal static bool BackupPlatform(string platformClass) => PlatformClass.IsInstanceHosted(platformClass) || PlatformClass.IsAzureSqlDatabaseFamily(platformClass);

    internal static DiskPolicy AzureSpacePolicy(DiskPolicy p)
    {
        var c = System.Text.Json.JsonSerializer.Deserialize<DiskPolicy>(System.Text.Json.JsonSerializer.Serialize(p))!;
        c.WarningFreeGb = 0; c.CriticalFreeGb = 0; c.EmergencyFreeGb = 0;
        return c;
    }

    /// <summary>Everything the backup rules concluded for one target at one moment. The same object feeds the findings and the backup view in the UI.</summary>
    public sealed class BackupEvaluation
    {
        public List<(DbaDatabase Database, BackupPolicy Policy, DbBackupResult Result, TimeZoneInfo? Zone)> Databases { get; } = new();
        public DbaCollectorRun? LastOk { get; init; }
        public bool HistoryComplete { get; init; }
        public bool Stale { get; init; }
        public DateTime? HistoryHorizonUtc { get; init; }
        public int OffsetMinutes { get; init; }
    }

    /// <summary>Runs the backup engine for every database of a target against the stored evidence. Returns null when there is no usable evidence at all.</summary>
    public async Task<BackupEvaluation?> EvaluateBackupsAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo info, AlertingPolicy a, DateTime now, bool ignoreStale, CancellationToken ct)
    {
        var lastOk = await LastRun(targetId, Collectors.BackupHistory, true, ct);
        if (lastOk is null) return null;
        var stale = IsStale(lastOk, Collectors.BackupHistory, a, now);
        if (stale && !ignoreStale) return null;
        var historyComplete = lastOk.Status == "Ok";

        var resolve = await _policies.ResolverAsync<BackupPolicy>(PolicyKeys.Backup, targetId, profile.Environment, ct);
        var rootPolicy = resolve(null);
        var maxLookback = Math.Max(rootPolicy.GapLookbackDays, 8) + 10;
        var databases = await _db.DbaDatabases.AsNoTracking().Where(d => d.TargetId == targetId && d.State != "DROPPED").OrderBy(d => d.Name).ToListAsync(ct);
        var allObs = await _db.DbaBackupObservations.AsNoTracking().Where(o => o.TargetId == targetId && o.FinishUtc >= now.AddDays(-Math.Max(maxLookback, 45))).ToListAsync(ct);
        var byDb = allObs.GroupBy(o => o.DatabaseName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var running = (await _db.DbaRunningBackups.AsNoTracking().Where(r => r.TargetId == targetId).ToListAsync(ct)).Select(r => (r.DatabaseName, Ev: new RunningEvidence(r.Command, r.StartUtc, r.PercentComplete))).ToList();
        var jobs = (await _db.DbaJobOutcomes.AsNoTracking().Where(j => j.TargetId == targetId).ToListAsync(ct)).Select(j => new JobEvidence(j.JobName, j.RunUtc, j.Outcome)).ToList();
        var horizonRow = await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == targetId && m.Metric == "backup.history_horizon").OrderByDescending(m => m.CollectedUtc).FirstOrDefaultAsync(ct);
        DateTime? horizon = horizonRow is null ? null : DateTimeOffset.FromUnixTimeSeconds((long)horizonRow.Value).UtcDateTime;
        var serverZone = DbaTime.FindZone(profile.ServerTimeZoneId);
        var offset = info.ServerUtcOffsetMinutes ?? 0;

        var azure = PlatformClass.IsAzureSqlDatabaseFamily(info.PlatformClass);     // Azure's automated backups: judged on recency, not on a schedule
        var eval = new BackupEvaluation { LastOk = lastOk, HistoryComplete = historyComplete, Stale = stale, HistoryHorizonUtc = horizon, OffsetMinutes = offset };
        foreach (var d in databases)
        {
            var p = resolve(d.Name);
            var zone = DbaTime.FindZone(p.ScheduleTimeZoneId) ?? DbaTime.FindZone(profile.ScheduleTimeZoneId) ?? serverZone;
            var facts = new BackupFacts(d.Name, d.State, d.RecoveryModel, d.PreviousRecoveryModel, d.RecoveryChangedUtc,
                d.CreateDateServer is { } c ? DbaTime.LocalToUtc(c, serverZone, offset) : null, d.LastRestoreServer is { } lr ? DbaTime.LocalToUtc(lr, serverZone, offset) : null,
                d.IsReadOnly, d.IsSystem, d.IsStandby, d.InAvailabilityGroup, d.IsPreferredBackupReplica, d.Included);
            var obs = byDb.GetValueOrDefault(d.Name) ?? new List<DbaBackupObservation>();
            var run = running.Where(r => string.Equals(r.DatabaseName, d.Name, StringComparison.OrdinalIgnoreCase)).Select(r => r.Ev).ToList();
            eval.Databases.Add((d, p, azure ? AzureBackupEngine.Evaluate(facts, p, info.PlatformClass, obs, now, historyComplete) : BackupComplianceEngine.Evaluate(facts, p, obs, run, jobs, now, zone, offset, horizon, historyComplete), zone));
        }
        return eval;
    }

    private async Task<List<FindingCandidate>?> BackupAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        if (info is null || !BackupPlatform(info.PlatformClass)) return new List<FindingCandidate>();   // Managed Instance: not applicable
        if (await _db.DbaFindings.AsNoTracking().AnyAsync(f => f.TargetId == targetId && f.RuleId == RuleIds.Availability && f.Active, ct)) return null;
        var eval = await EvaluateBackupsAsync(targetId, profile, info, a, now, ignoreStale: false, ct);
        if (eval is null) return null;                                              // no evidence, or stale evidence: hold

        var list = new List<FindingCandidate>();
        var gapRows = new List<DbaBackupGap>();
        foreach (var (d, p, res, zone) in eval.Databases)
        {
            if (!res.Applicable) continue;
            foreach (var kind in BackupKind.All)
                foreach (var o in res.Occurrences.Where(o => o.Kind == kind && o.Status is OccStatus.Missed or OccStatus.Failed or OccStatus.Overdue or OccStatus.CompletedLate).OrderByDescending(o => o.ScheduledUtc).Take(200))
                    gapRows.Add(new DbaBackupGap { TargetId = targetId, DatabaseName = d.Name, Kind = kind, ScheduledUtc = o.ScheduledUtc, ExpectedByUtc = o.ExpectedByUtc, DeadlineUtc = o.DeadlineUtc, WindowEndUtc = o.WindowEndUtc, Status = o.Status, CompletedUtc = o.CompletedUtc, DelayMinutes = o.DelayMinutes, Evidence = o.Evidence, EvaluatedUtc = now });

            foreach (var issue in res.Issues)
            {
                var sev = Downgrade(issue.Severity, profile, a);
                var evidence = new List<string> { issue.Summary };
                if (!p.FullTimeConfirmed && issue.Kind == BackupKind.Full) evidence.Add("The Sunday full-backup time in the policy is an unconfirmed default: check it matches the real job.");
                var azureDb = PlatformClass.IsAzureSqlDatabaseFamily(info.PlatformClass);
                var deviation = azureDb ? $"Azure SQL Database backs up automatically: full weekly, differential every 12-24 h, log every 5-10 min. Reported when the newest log backup is older than {AzureBackupEngine.Words(AzureBackupEngine.LogWarnMinutes)} or the newest full older than {AzureBackupEngine.Words(AzureBackupEngine.FullWarnMinutes)}." : $"Policy: full {p.FullDay} {p.FullTime} (+{p.FullGraceMinutes} min grace), differential every {p.DiffIntervalMinutes} min (+{p.DiffGraceMinutes}), log every {p.LogIntervalMinutes} min (+{p.LogGraceMinutes}); schedule zone {zone?.Id ?? "server time (fixed offset)"}.";
                var detail = DbaRuleCatalog.Build(issue.RuleId, $"{d.Name} ({issue.Kind})", sev, issue.Status == DbaStatus.Unknown ? "Low" : "High", issue.Observed, $"last {p.GapLookbackDays} days",
                    (azureDb ? "sys.dm_database_backups" : "msdb.dbo.backupset, backupmediafamily, sysjobhistory") + $" (collected {eval.LastOk!.StartedUtc:yyyy-MM-dd HH:mm}Z)", eval.HistoryComplete ? "Full" : "Partial", deviation, evidence,
                    new[] { "A backup missing from msdb history may have been taken by a tool that does not write to msdb, or on another replica." });
                list.Add(new FindingCandidate(issue.RuleId, d.Name, issue.Kind, sev, issue.Status, detail.Confidence, issue.Title, issue.Summary, detail, 1));
            }
        }
        await PersistGapsAsync(targetId, gapRows, now, ct);
        return list;
    }

    private async Task PersistGapsAsync(int targetId, List<DbaBackupGap> fresh, DateTime now, CancellationToken ct)
    {
        var existing = await _db.DbaBackupGaps.Where(g => g.TargetId == targetId).ToListAsync(ct);
        var map = existing.ToDictionary(g => (g.DatabaseName.ToLowerInvariant(), g.Kind, g.ScheduledUtc));
        var seen = new HashSet<(string, string, DateTime)>();
        foreach (var g in fresh)
        {
            var k = (g.DatabaseName.ToLowerInvariant(), g.Kind, g.ScheduledUtc); seen.Add(k);
            if (map.TryGetValue(k, out var row)) { row.Status = g.Status; row.CompletedUtc = g.CompletedUtc; row.DelayMinutes = g.DelayMinutes; row.Evidence = g.Evidence; row.EvaluatedUtc = now; row.DeadlineUtc = g.DeadlineUtc; row.WindowEndUtc = g.WindowEndUtc; }
            else _db.DbaBackupGaps.Add(g);
        }
        // An occurrence that was Overdue and is now satisfied is not a gap any more. Missed ones stay: that is the point.
        foreach (var row in existing.Where(r => !seen.Contains((r.DatabaseName.ToLowerInvariant(), r.Kind, r.ScheduledUtc))))
            if (row.Status is OccStatus.Overdue or OccStatus.Pending or OccStatus.Running) _db.DbaBackupGaps.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ disk

    private async Task<List<FindingCandidate>?> DiskAsync(int targetId, DbaTargetProfile profile, DbaTargetInfo? info, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        if (info is null || !BackupPlatform(info.PlatformClass)) return new List<FindingCandidate>();
        if (await _db.DbaFindings.AsNoTracking().AnyAsync(f => f.TargetId == targetId && f.RuleId == RuleIds.Availability && f.Active, ct)) return null;
        var lastOk = await LastRun(targetId, Collectors.Disk, true, ct);
        var azureSpace = PlatformClass.IsAzureSqlDatabaseFamily(info.PlatformClass);
        if (IsStale(lastOk, Collectors.Disk, a, now)) return null;

        var policy = (await _policies.ResolverAsync<DiskPolicy>(PolicyKeys.Disk, targetId, profile.Environment, ct))(null);
        if (!policy.Enabled) return new List<FindingCandidate>();
        // Azure SQL Database: space against the maximum size. Only the percentages apply: a 2 GB database always has "less than 20 GB free".
        if (azureSpace) policy = AzureSpacePolicy(policy);
        var since = now.AddDays(-Math.Max(policy.ForecastMinHistoryHours / 24 + 7, 30));
        var samples = await _db.DbaMetricSamples.AsNoTracking().Where(m => m.TargetId == targetId && m.Metric == "disk.volume" && m.CollectedUtc >= since).OrderBy(m => m.CollectedUtc).ToListAsync(ct);
        var prior = await _db.DbaFindings.AsNoTracking().Where(f => f.TargetId == targetId && f.Active && (f.RuleId == RuleIds.DiskUtilization || f.RuleId == RuleIds.DiskFreeSpace)).ToListAsync(ct);
        var list = new List<FindingCandidate>();
        var volumes = samples.GroupBy(s => s.Scope).ToList();
        var freshAfter = now.AddSeconds(-_opt.IntervalFor(Collectors.Disk) * a.StaleAfterIntervals);

        foreach (var g in volumes)
        {
            var latest = g.Last();
            if (latest.CollectedUtc < freshAfter) continue;                                   // volume no longer reported
            if (DiskEvaluator.IsExcluded(g.Key, policy.ExcludeVolumes)) continue;
            var history = g.Take(g.Count() - 1).Select(s => new VolumeSample(s.Scope, s.Value, s.Value2 ?? 0, s.CollectedUtc)).ToList();
            var prevSev = prior.Where(f => f.ObjectName == g.Key).Select(f => f.Severity).OrderByDescending(DbaSeverity.Rank).FirstOrDefault();
            var res = DiskEvaluator.Evaluate(new VolumeSample(g.Key, latest.Value, latest.Value2 ?? 0, latest.CollectedUtc), history, policy, prevSev);
            foreach (var issue in res.Issues)
            {
                var sev = Downgrade(issue.Severity, profile, a);
                var evidence = new List<string> { issue.Summary };
                if (latest.Extra is { } extra) evidence.Add("File placement on this volume (allocated sizes): " + extra);
                var title = azureSpace ? issue.Title.Replace("Volume ", "Database ") : issue.Title;
                var detail = DbaRuleCatalog.Build(issue.RuleId, issue.Volume, sev, issue.RuleId == RuleIds.DiskForecast ? "Medium" : "High", issue.Observed, $"{history.Count + 1} samples; latest {latest.CollectedUtc:yyyy-MM-dd HH:mm}Z",
                    azureSpace ? "sys.database_files and the database's maximum size" : "sys.dm_os_volume_stats via sys.master_files", "Full", $"Policy: Warning > {policy.WarningUsedPct:0}%, Critical > {policy.CriticalUsedPct:0}%, Emergency > {policy.EmergencyUsedPct:0}% used.", evidence,
                    issue.RuleId == RuleIds.DiskForecast ? new[] { res.ForecastNote } : null);
                list.Add(new FindingCandidate(issue.RuleId, null, issue.Volume, sev, issue.Status, detail.Confidence, title, issue.Summary, detail, sev == DbaSeverity.Emergency ? 1 : Math.Max(1, policy.SustainedSamples)));
            }
        }

        // Coverage: volumes that hold backups but are invisible to SQL Server's volume statistics.
        var mounts = volumes.Select(v => v.Key).ToList();
        var devices = await _db.DbaBackupObservations.AsNoTracking().Where(o => o.TargetId == targetId && o.FinishUtc >= now.AddDays(-7) && o.PhysicalDevice != null).Select(o => o.PhysicalDevice!).Distinct().Take(500).ToListAsync(ct);
        var uncovered = devices.Select(d => Regex.Match(d, @"^([A-Za-z]:)\\")).Where(m => m.Success).Select(m => m.Groups[1].Value.ToUpperInvariant() + "\\")
            .Where(root => !mounts.Any(m => m.StartsWith(root, StringComparison.OrdinalIgnoreCase) || root.StartsWith(m, StringComparison.OrdinalIgnoreCase))).Distinct().ToList();
        if (uncovered.Count > 0)
        {
            var d = DbaRuleCatalog.Build(RuleIds.DiskCoverage, string.Join(", ", uncovered), DbaSeverity.Info, "High", new Dictionary<string, string> { ["Volumes holding backups but not observed"] = string.Join(", ", uncovered) },
                "backups of the last 7 days", "msdb backup devices vs volume statistics", "Partial", null, new[] { "Backups were written to these volumes, but no database file lives there, so SQL Server does not report their space." }, null);
            list.Add(new FindingCandidate(RuleIds.DiskCoverage, null, string.Join(",", uncovered), DbaSeverity.Info, DbaStatus.Unknown, "High", "Disk coverage is incomplete", "Backup volumes are not visible to the disk collector: a full backup volume cannot raise an alert.", d, 1));
        }
        return list;
    }

    // ------------------------------------------------------------------ findings upsert

    private async Task<List<DbaFinding>> UpsertAsync(int targetId, string family, List<FindingCandidate> candidates, AlertingPolicy a, DateTime now, CancellationToken ct)
    {
        var all = await _db.DbaFindings.Where(f => f.TargetId == targetId).ToListAsync(ct);
        var inFamily = all.Where(f => DbaRuleCatalog.Family(f.RuleId) == family).ToList();
        var touched = new List<DbaFinding>();
        var keys = new HashSet<string>();
        foreach (var c in candidates)
        {
            var key = Key(targetId, c.RuleId, c.Database, c.Object); keys.Add(key);
            var f = inFamily.FirstOrDefault(x => x.DedupeKey == key);
            if (f is null)
            {
                f = new DbaFinding { TargetId = targetId, RuleId = c.RuleId, DatabaseName = c.Database, ObjectName = c.Object, DedupeKey = key, FirstSeenUtc = now, ConsecutiveHits = 0 };
                _db.DbaFindings.Add(f);
            }
            else if (!f.Active) { f.Active = true; f.FirstSeenUtc = now; f.ConsecutiveHits = 0; f.ConsecutiveClears = 0; }
            f.RuleVersion = RuleIds.Version; f.Severity = c.Severity; f.Status = c.Status; f.Confidence = c.Confidence; f.Title = c.Title; f.Summary = c.Summary;
            f.DetailJson = c.Detail.ToJson(); f.LastSeenUtc = now; f.ConsecutiveHits++; f.ConsecutiveClears = 0; f.Active = true;
            f.SustainedRequired = c.Sustained;
            touched.Add(f);
        }
        foreach (var f in inFamily.Where(f => f.Active && !keys.Contains(f.DedupeKey)))
        {
            f.ConsecutiveClears++; f.ConsecutiveHits = 0;
            if (f.ConsecutiveClears >= Math.Max(1, a.ClearEvaluations)) f.Active = false;
            touched.Add(f);
        }
        await _db.SaveChangesAsync(ct);
        return touched;
    }
}
