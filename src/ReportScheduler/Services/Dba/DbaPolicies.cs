using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

/// <summary>
/// The backup promise for an on-premises SQL Server. Defaults match the stated operating model (weekly full, differential every 3 hours, log every 5 minutes).
/// The Sunday full-backup time is an UNCONFIRMED default until <see cref="FullTimeConfirmed"/> is set: it must be checked against the real job.
/// Grace affects when an alert fires, never the promised recovery point: a log backup older than its interval is a freshness breach immediately.
/// </summary>
public sealed class BackupPolicy
{
    public bool Enabled { get; set; } = true;

    public bool FullEnabled { get; set; } = true;
    /// <summary>Day of the week the full backup is scheduled (English day name).</summary>
    public string FullDay { get; set; } = "Sunday";
    /// <summary>Local time (HH:mm) in the schedule time zone. UNCONFIRMED default: set FullTimeConfirmed once it matches the real job.</summary>
    public string FullTime { get; set; } = "02:00";
    public bool FullTimeConfirmed { get; set; }
    public int FullMaxDurationMinutes { get; set; } = 240;
    public int FullGraceMinutes { get; set; } = 60;

    public bool DiffEnabled { get; set; } = true;
    public int DiffIntervalMinutes { get; set; } = 180;
    /// <summary>Local time (HH:mm) the daily series starts at: occurrences are anchor, anchor + interval, ... until midnight, like a SQL Agent schedule.</summary>
    public string DiffAnchorTime { get; set; } = "00:00";
    public int DiffMaxDurationMinutes { get; set; } = 30;
    public int DiffGraceMinutes { get; set; } = 15;

    public bool LogEnabled { get; set; } = true;
    public int LogIntervalMinutes { get; set; } = 5;
    public string LogAnchorTime { get; set; } = "00:00";
    public int LogMaxDurationMinutes { get; set; } = 2;
    public int LogGraceMinutes { get; set; } = 2;

    /// <summary>Schedule time zone (Windows or IANA id). Empty = the connection's schedule zone, else the SQL Server's own.</summary>
    public string ScheduleTimeZoneId { get; set; } = "";
    /// <summary>A backup finishing this much before its scheduled time still counts for that occurrence (clock and job jitter).</summary>
    public int EarlyToleranceMinutes { get; set; } = 2;
    /// <summary>New or restored databases are not expected to follow the schedule until this long after creation / restore.</summary>
    public int OnboardingGraceHours { get; set; } = 24;
    public bool CopyOnlyFullCountsAsFull { get; set; }
    /// <summary>Any | Full | Inferred. Full: every user database must use FULL (or BULK_LOGGED). Inferred: a database that had log backups recently is expected to stay that way.</summary>
    public string ExpectedRecoveryModel { get; set; } = "Inferred";
    public int InferenceLookbackDays { get; set; } = 30;
    /// <summary>How far back each cycle looks for missed occurrences. Missed occurrences inside this window stay visible after a later backup succeeds.</summary>
    public int GapLookbackDays { get; set; } = 14;
    /// <summary>SQL Agent jobs whose outcome counts as evidence (patterns with *).</summary>
    public string JobNamePatterns { get; set; } = "*backup*";
    /// <summary>Off by default (owner's rule, 2026-12-30): master / model / msdb never raise backup findings or incidents; a policy can switch it on.</summary>
    public bool IncludeSystemDatabases { get; set; }
}

/// <summary>Disk rules. The 70% Warning rule is a stated requirement; the other numbers are tunable operational defaults, not Microsoft recommendations.</summary>
public sealed class DiskPolicy
{
    public bool Enabled { get; set; } = true;
    /// <summary>Used percent above which the level applies (strictly greater than).</summary>
    public double WarningUsedPct { get; set; } = 70;
    public double CriticalUsedPct { get; set; } = 85;
    public double EmergencyUsedPct { get; set; } = 95;
    /// <summary>Absolute free space rules (0 = off). Useful on large volumes where a percentage hides how little is left, and on small ones where it hides how fast it ends.</summary>
    public double WarningFreeGb { get; set; } = 20;
    public double CriticalFreeGb { get; set; } = 5;
    public double EmergencyFreeGb { get; set; } = 1;
    /// <summary>A level clears only when usage drops this many points below its threshold (prevents flapping).</summary>
    public double ClearMarginPct { get; set; } = 2;
    /// <summary>Consecutive samples a level must hold before it is reported.</summary>
    public int SustainedSamples { get; set; } = 2;
    public bool ForecastEnabled { get; set; } = true;
    public int ForecastMinHistoryHours { get; set; } = 24;
    public int ForecastWarningDays { get; set; } = 30;
    public int ForecastCriticalDays { get; set; } = 7;
    /// <summary>Volumes to ignore (mount point patterns, e.g. "C:*").</summary>
    public string ExcludeVolumes { get; set; } = "";
}

/// <summary>Performance rules. Defaults are common operational starting points, not Microsoft limits: tune them per environment, server or database.</summary>
public sealed class PerformancePolicy
{
    public bool Enabled { get; set; } = true;

    public double CpuWarnPct { get; set; } = 85;
    public double CpuCritPct { get; set; } = 95;
    public int CpuSustainedSamples { get; set; } = 5;

    public int GrantsPendingSamples { get; set; } = 3;
    public double GrantsPendingCritical { get; set; } = 10;
    public bool PleEnabled { get; set; } = true;
    public int PleSustainedSamples { get; set; } = 5;

    /// <summary>File latency is only judged in intervals with at least this many I/O operations.</summary>
    public int IoMinOperations { get; set; } = 200;
    public double DataReadWarnMs { get; set; } = 20;
    public double DataReadCritMs { get; set; } = 50;
    public double LogWriteWarnMs { get; set; } = 10;
    public double LogWriteCritMs { get; set; } = 30;
    public int IoSustainedSamples { get; set; } = 3;

    public double LogUsedWarnPct { get; set; } = 80;
    public double LogUsedCritPct { get; set; } = 90;
    public double TempDbWarnPct { get; set; } = 80;
    public double TempDbCritPct { get; set; } = 90;
    public int ThreadPoolSamples { get; set; } = 3;

    public int BlockingWarnSeconds { get; set; } = 30;
    public int BlockingCritSeconds { get; set; } = 120;
    public int LongTranWarnSeconds { get; set; } = 1800;
    public int LongTranCritSeconds { get; set; } = 7200;

    public int DeadlockWindowMinutes { get; set; } = 60;
    public double DeadlockWarnPerHour { get; set; } = 3;
    public double DeadlockCritPerHour { get; set; } = 10;

    public int QueryWindowMinutes { get; set; } = 60;
    /// <summary>One query using at least this share of all CPU in the window (and at least the minimum seconds) is reported.</summary>
    public double QueryDominantSharePct { get; set; } = 30;
    public int QueryMinCpuSeconds { get; set; } = 60;
    public long QueryHighReadsPerExecution { get; set; } = 100000;
    public int QueryMinExecutions { get; set; } = 10;
    public double QuerySlowAvgSeconds { get; set; } = 5;

    public bool AdviceEnabled { get; set; } = true;
    public double MissingIndexMinScore { get; set; } = 50000;
    public long MissingIndexMinUses { get; set; } = 100;
    public int UnusedIndexMinUptimeDays { get; set; } = 14;
    public long UnusedIndexMinUpdates { get; set; } = 1000;
    public double UnusedIndexMinSizeMb { get; set; } = 10;
    /// <summary>Reads index pages on the monitored server: off unless you want it.</summary>
    public bool FragmentationEnabled { get; set; }
    public int FragmentationMinPages { get; set; } = 1000;
    public double FragmentationRebuildPct { get; set; } = 30;
    public double FragmentationReorganizePct { get; set; } = 10;
    public bool StatsEnabled { get; set; } = true;
    public double StatsModificationPct { get; set; } = 20;
    public long StatsMinRows { get; set; } = 1000;
    public int StatsStaleDays { get; set; } = 7;
    public bool ConfigAdviceEnabled { get; set; } = true;

    /// <summary>Compare readings with what is usual for the same time of day or week. Needs days of history first.</summary>
    public bool BaselineEnabled { get; set; } = true;
    public int BaselineMinHistoryDays { get; set; } = 3;
    /// <summary>A reading is unusual when it is at least this many times the 95th percentile of past readings for the same slot (and well above the typical spread).</summary>
    public double BaselineFactor { get; set; } = 1.5;
    public int BaselineSustainedSamples { get; set; } = 5;
    /// <summary>CPU below this is never called unusual, however much it differs from a very quiet baseline.</summary>
    public double BaselineMinCpuPct { get; set; } = 40;
    /// <summary>Info: shown on the connection, never alerts. Warning: becomes an incident.</summary>
    public string BaselineSeverity { get; set; } = "Info";
}

/// <summary>How findings become alerts.</summary>
public sealed class AlertingPolicy
{
    /// <summary>A target that fails to answer this many consecutive availability checks is Unreachable.</summary>
    public int UnreachableAfterFailures { get; set; } = 2;
    /// <summary>A collector is Stale when it has not succeeded within this many of its own intervals.</summary>
    public int StaleAfterIntervals { get; set; } = 3;
    /// <summary>Consecutive evaluations a finding must hold before an incident opens (0 = immediately). Backup and disk rules carry their own grace.</summary>
    public int SustainedEvaluations { get; set; } = 1;
    /// <summary>Consecutive clear evaluations before an incident resolves.</summary>
    public int ClearEvaluations { get; set; } = 2;
    public int ReminderMinutesCritical { get; set; } = 60;
    public int ReminderMinutesWarning { get; set; } = 240;
    public int EscalateAfterMinutes { get; set; } = 60;
    /// <summary>A problem that returns within this many minutes of resolving reopens the same incident instead of opening a new one (no new message).</summary>
    public int CooldownMinutes { get; set; } = 30;
    /// <summary>Non-production Critical findings are routed as Warning unless this is switched off.</summary>
    public bool DowngradeNonProduction { get; set; } = true;
    /// <summary>Alert-storm protection: at most this many messages per channel per minute; the rest are grouped into a digest.</summary>
    public int MaxMessagesPerChannelPerMinute { get; set; } = 10;
    public int MaxDeliveryAttempts { get; set; } = 6;
}

/// <summary>Policy keys.</summary>
public static class PolicyKeys
{
    public const string Backup = "backup";
    public const string Disk = "disk";
    public const string Alerting = "alerting";
    public const string Performance = "performance";
    public const string Azure = "azure";
    public static readonly string[] All = { Backup, Disk, Alerting, Performance, Azure };

    public static Type TypeOf(string key) => key switch
    {
        Backup => typeof(BackupPolicy), Disk => typeof(DiskPolicy), Alerting => typeof(AlertingPolicy), Performance => typeof(PerformancePolicy), Azure => typeof(AzurePolicy), _ => throw new ArgumentException("Unknown policy key.", nameof(key))
    };
}

/// <summary>One layer of a policy: where it applies and which properties it overrides (only those are stored).</summary>
public sealed record PolicyLayer(string Scope, string ScopeKey, JsonObject Overrides);

/// <summary>
/// Resolves the effective policy: built-in defaults, then Global, Environment, Instance, Database. Each layer stores only the properties it overrides,
/// so changing a global default flows to every scope that did not override it.
/// </summary>
public static class PolicyResolver
{
    public static readonly string[] ScopeOrder = { "Global", "Environment", "Instance", "Database" };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = false };

    public static string InstanceKey(int targetId) => targetId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public static string DatabaseKey(int targetId, string database) => $"{targetId}|{database}";

    public static T Resolve<T>(IEnumerable<PolicyLayer> layers) where T : class, new()
    {
        var merged = JsonSerializer.SerializeToNode(new T(), Json)!.AsObject();
        foreach (var scope in ScopeOrder)
            foreach (var layer in layers.Where(l => l.Scope == scope))
                foreach (var (name, value) in layer.Overrides)
                {
                    var existing = merged.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase));
                    if (existing.Key is null) continue;                       // an unknown property in stored JSON is ignored, never an error
                    merged[existing.Key] = value?.DeepClone();
                }
        try { return merged.Deserialize<T>(Json) ?? new T(); }
        catch (JsonException) { return new T(); }                           // a corrupt layer must not stop monitoring: fall back to defaults
    }

    /// <summary>Which properties of <paramref name="effective"/> differ from the inherited value: what to store as an override.</summary>
    public static JsonObject Diff<T>(T inherited, T edited) where T : class
    {
        var a = JsonSerializer.SerializeToNode(inherited, Json)!.AsObject(); var b = JsonSerializer.SerializeToNode(edited, Json)!.AsObject();
        var result = new JsonObject();
        foreach (var (k, v) in b)
            if (!JsonNode.DeepEquals(a[k], v)) result[k] = v?.DeepClone();
        return result;
    }

    /// <summary>Validation shared by the API and the editor. Returns the first problem, or null.</summary>
    public static string? Validate(string key, object policy)
    {
        switch (policy)
        {
            case BackupPolicy b:
                if (!Enum.TryParse<DayOfWeek>(b.FullDay, true, out _)) return "Full backup day must be a day name such as Sunday.";
                if (!TimeOnly.TryParseExact(b.FullTime, "HH:mm", out _)) return "Full backup time must be HH:mm.";
                if (!TimeOnly.TryParseExact(b.DiffAnchorTime, "HH:mm", out _) || !TimeOnly.TryParseExact(b.LogAnchorTime, "HH:mm", out _)) return "Anchor times must be HH:mm.";
                if (b.DiffIntervalMinutes is < 5 or > 1440) return "Differential interval must be 5 to 1440 minutes.";
                if (b.LogIntervalMinutes is < 1 or > 1440) return "Log interval must be 1 to 1440 minutes.";
                if (b.FullMaxDurationMinutes is < 1 or > 4320 || b.DiffMaxDurationMinutes is < 1 or > 1440 || b.LogMaxDurationMinutes is < 1 or > 1440) return "Maximum durations are out of range.";
                if (b.FullGraceMinutes is < 0 or > 1440 || b.DiffGraceMinutes is < 0 or > 1440 || b.LogGraceMinutes is < 0 or > 1440) return "Grace periods must be 0 to 1440 minutes.";
                if (b.EarlyToleranceMinutes is < 0 or > 60) return "Early tolerance must be 0 to 60 minutes.";
                if (b.GapLookbackDays is < 1 or > 60) return "Gap look-back must be 1 to 60 days.";
                if (b.OnboardingGraceHours is < 0 or > 720) return "Onboarding grace must be 0 to 720 hours.";
                if (b.ExpectedRecoveryModel is not ("Any" or "Full" or "Inferred")) return "Expected recovery model must be Any, Full or Inferred.";
                if (!string.IsNullOrWhiteSpace(b.ScheduleTimeZoneId) && DbaTime.FindZone(b.ScheduleTimeZoneId) is null) return $"Unknown time zone '{b.ScheduleTimeZoneId}'.";
                return null;
            case DiskPolicy d:
                if (!(d.WarningUsedPct > 0 && d.WarningUsedPct < d.CriticalUsedPct && d.CriticalUsedPct < d.EmergencyUsedPct && d.EmergencyUsedPct <= 100)) return "Disk thresholds must increase: Warning < Critical < Emergency, at most 100%.";
                if (d.WarningFreeGb < 0 || d.CriticalFreeGb < 0 || d.EmergencyFreeGb < 0) return "Free space thresholds cannot be negative.";
                if (d.WarningFreeGb > 0 && d.CriticalFreeGb > d.WarningFreeGb || d.CriticalFreeGb > 0 && d.EmergencyFreeGb > d.CriticalFreeGb) return "Free space thresholds must decrease: Warning >= Critical >= Emergency.";
                if (d.ClearMarginPct is < 0 or > 20) return "Clear margin must be 0 to 20 points.";
                if (d.SustainedSamples is < 1 or > 20) return "Sustained samples must be 1 to 20.";
                if (d.ForecastCriticalDays > d.ForecastWarningDays) return "Forecast critical days cannot exceed warning days.";
                return null;
            case PerformancePolicy f:
                if (!(f.CpuWarnPct > 0 && f.CpuWarnPct < f.CpuCritPct && f.CpuCritPct <= 100)) return "CPU thresholds must increase: Warning < Critical, at most 100%.";
                if (f.CpuSustainedSamples is < 1 or > 120 || f.GrantsPendingSamples is < 1 or > 120 || f.PleSustainedSamples is < 1 or > 120 || f.IoSustainedSamples is < 1 or > 120 || f.ThreadPoolSamples is < 1 or > 120) return "Sustained sample counts must be 1 to 120.";
                if (!(f.DataReadWarnMs > 0 && f.DataReadWarnMs < f.DataReadCritMs) || !(f.LogWriteWarnMs > 0 && f.LogWriteWarnMs < f.LogWriteCritMs)) return "Latency thresholds must increase: Warning < Critical.";
                if (!(f.LogUsedWarnPct > 0 && f.LogUsedWarnPct < f.LogUsedCritPct && f.LogUsedCritPct <= 100) || !(f.TempDbWarnPct > 0 && f.TempDbWarnPct < f.TempDbCritPct && f.TempDbCritPct <= 100)) return "Log and tempdb thresholds must increase: Warning < Critical, at most 100%.";
                if (!(f.BlockingWarnSeconds > 0 && f.BlockingWarnSeconds < f.BlockingCritSeconds) || !(f.LongTranWarnSeconds > 0 && f.LongTranWarnSeconds < f.LongTranCritSeconds)) return "Blocking and transaction times must increase: Warning < Critical.";
                if (f.DeadlockWindowMinutes is < 5 or > 1440 || !(f.DeadlockWarnPerHour > 0 && f.DeadlockWarnPerHour < f.DeadlockCritPerHour)) return "Deadlock window must be 5 to 1440 minutes and the per-hour thresholds must increase.";
                if (f.QueryWindowMinutes is < 5 or > 1440 || f.QueryDominantSharePct is <= 0 or > 100 || f.QueryMinCpuSeconds < 0 || f.QueryMinExecutions < 1) return "Query analysis settings are out of range.";
                if (f.BaselineMinHistoryDays is < 3 or > 60 || f.BaselineFactor is < 1.1 or > 10 || f.BaselineSustainedSamples is < 1 or > 60 || f.BaselineMinCpuPct is < 0 or > 100 || f.BaselineSeverity is not ("Info" or "Warning")) return "Baseline settings are out of range (history 3 to 60 days, factor 1.1 to 10, severity Info or Warning).";
                if (f.MissingIndexMinScore < 0 || f.MissingIndexMinUses < 0 || f.UnusedIndexMinUptimeDays is < 1 or > 365 || f.StatsModificationPct is <= 0 or > 100 || f.StatsStaleDays is < 1 or > 365) return "Advisory settings are out of range.";
                return null;
            case AzurePolicy z:
                foreach (var (w, c, n) in new[] { (z.CpuWarnPct, z.CpuCritPct, "CPU"), (z.IoWarnPct, z.IoCritPct, "I/O"), (z.WorkersWarnPct, z.WorkersCritPct, "Workers"), (z.SessionsWarnPct, z.SessionsCritPct, "Sessions"), (z.StorageWarnPct, z.StorageCritPct, "Storage") })
                    if (!(w > 0 && w < c && c <= 100)) return $"{n} thresholds must increase: Warning < Critical, at most 100%.";
                if (z.SustainedSamples is < 1 or > 24) return "Sustained readings must be 1 to 24 (five minutes each).";
                return null;
            case AlertingPolicy a:
                if (a.UnreachableAfterFailures is < 1 or > 20) return "Unreachable-after-failures must be 1 to 20.";
                if (a.StaleAfterIntervals is < 2 or > 100) return "Stale-after-intervals must be 2 to 100.";
                if (a.ClearEvaluations is < 1 or > 20) return "Clear evaluations must be 1 to 20.";
                if (a.CooldownMinutes is < 0 or > 1440) return "Cooldown must be 0 to 1440 minutes.";
                if (a.MaxDeliveryAttempts is < 1 or > 20) return "Maximum delivery attempts must be 1 to 20.";
                if (a.MaxMessagesPerChannelPerMinute is < 1 or > 600) return "Messages per minute must be 1 to 600.";
                return null;
            default: return "Unknown policy.";
        }
    }
}

/// <summary>Loads, resolves and saves policies (with an audit entry for every change).</summary>
public sealed class DbaPolicyService
{
    private readonly AppDbContext _db;
    public DbaPolicyService(AppDbContext db) => _db = db;

    public async Task<List<PolicyLayer>> LayersAsync(string key, int? targetId, string? environment, string? database, CancellationToken ct)
    {
        var keys = new List<(string Scope, string ScopeKey)> { ("Global", "") };
        if (!string.IsNullOrEmpty(environment)) keys.Add(("Environment", environment));
        if (targetId is { } t) { keys.Add(("Instance", PolicyResolver.InstanceKey(t))); if (!string.IsNullOrEmpty(database)) keys.Add(("Database", PolicyResolver.DatabaseKey(t, database))); }
        var scopeKeys = keys.Select(k => k.ScopeKey).ToList();
        var rows = await _db.DbaPolicies.AsNoTracking().Where(p => p.Key == key && scopeKeys.Contains(p.ScopeKey)).ToListAsync(ct);
        var layers = new List<PolicyLayer>();
        foreach (var (scope, scopeKey) in keys)
        {
            var row = rows.FirstOrDefault(r => r.Scope == scope && r.ScopeKey == scopeKey);
            if (row is null) continue;
            JsonObject? obj = null;
            try { obj = JsonNode.Parse(row.Json) as JsonObject; } catch (JsonException) { /* a corrupt row is skipped */ }
            if (obj is not null) layers.Add(new PolicyLayer(scope, scopeKey, obj));
        }
        return layers;
    }

    public async Task<T> EffectiveAsync<T>(string key, int? targetId, string? environment, string? database, CancellationToken ct) where T : class, new() =>
        PolicyResolver.Resolve<T>(await LayersAsync(key, targetId, environment, database, ct));

    /// <summary>Loads every layer that can apply to a target once and returns a resolver per database (null database = the instance-level policy).</summary>
    public async Task<Func<string?, T>> ResolverAsync<T>(string key, int targetId, string? environment, CancellationToken ct) where T : class, new()
    {
        var tid = PolicyResolver.InstanceKey(targetId);
        var rows = await _db.DbaPolicies.AsNoTracking().Where(p => p.Key == key && (p.Scope == "Global" || (p.Scope == "Environment" && p.ScopeKey == environment) || (p.Scope == "Instance" && p.ScopeKey == tid) || (p.Scope == "Database" && p.ScopeKey.StartsWith(tid + "|")))).ToListAsync(ct);
        var parsed = new List<PolicyLayer>();
        foreach (var row in rows)
        {
            try { if (JsonNode.Parse(row.Json) is JsonObject o) parsed.Add(new PolicyLayer(row.Scope, row.ScopeKey, o)); } catch (JsonException) { /* skip a corrupt row */ }
        }
        var cache = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        return db =>
        {
            var k = db ?? "";
            if (cache.TryGetValue(k, out var hit)) return hit;
            var layers = parsed.Where(l => l.Scope != "Database" || (db is not null && l.ScopeKey == PolicyResolver.DatabaseKey(targetId, db))).ToList();
            return cache[k] = PolicyResolver.Resolve<T>(layers);
        };
    }

    /// <summary>Stores only what differs from the inherited policy at that scope. Returns an error message, or null.</summary>
    public async Task<string?> SaveAsync(string scope, string scopeKey, string key, JsonObject edited, int? targetId, string? environment, string? database, string? user, CancellationToken ct)
    {
        if (!PolicyKeys.All.Contains(key)) return "Unknown policy.";
        var type = PolicyKeys.TypeOf(key);
        // The inherited policy is everything above this scope.
        var above = (await LayersAsync(key, targetId, environment, database, ct)).Where(l => Array.IndexOf(PolicyResolver.ScopeOrder, l.Scope) < Array.IndexOf(PolicyResolver.ScopeOrder, scope)).ToList();
        var inherited = typeof(PolicyResolver).GetMethod(nameof(PolicyResolver.Resolve))!.MakeGenericMethod(type).Invoke(null, new object[] { above })!;
        var layer = new PolicyLayer(scope, scopeKey, edited);
        var candidate = typeof(PolicyResolver).GetMethod(nameof(PolicyResolver.Resolve))!.MakeGenericMethod(type).Invoke(null, new object[] { above.Append(layer).ToList() })!;
        if (PolicyResolver.Validate(key, candidate) is { } problem) return problem;

        var row = await _db.DbaPolicies.FirstOrDefaultAsync(p => p.Scope == scope && p.ScopeKey == scopeKey && p.Key == key, ct);
        if (edited.Count == 0) { if (row is not null) _db.DbaPolicies.Remove(row); }
        else
        {
            if (row is null) _db.DbaPolicies.Add(row = new DbaPolicy { Scope = scope, ScopeKey = scopeKey, Key = key });
            row.Json = edited.ToJsonString(); row.UpdatedUtc = DateTime.UtcNow; row.UpdatedBy = user;
        }
        _db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = user, Action = "PolicyChanged", Entity = "policy:" + key, EntityId = $"{scope}:{scopeKey}", Detail = edited.Count == 0 ? "override removed" : edited.ToJsonString() });
        await _db.SaveChangesAsync(ct);
        return null;
    }
}
