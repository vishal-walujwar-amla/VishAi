using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

public sealed record CollectorState(string Collector, string State, bool Applicable, string? Note, DateTime? LastRunUtc, DateTime? LastOkUtc, string? LastStatus, string? Error, int? AgeSeconds, int IntervalSeconds);

public sealed class TargetStatus
{
    public int TargetId { get; init; }
    public bool Monitored { get; init; }
    /// <summary>Healthy | Warning | Critical | Unknown | Unsupported | PermissionMissing | Stale | Unreachable | MaintenanceSuppressed, or NotMonitored when collection is switched off.</summary>
    public string Status { get; set; } = "NotMonitored";
    public List<string> Reasons { get; } = new();
    public List<CollectorState> Collectors { get; } = new();
    public int OpenIncidents { get; set; }
    public string? WorstSeverity { get; set; }
}

/// <summary>
/// The one place that decides what a connection's status is. "Healthy" is earned: discovery must have succeeded, every collector that applies must have fresh,
/// complete data, and nothing may be open. Missing permissions, stale or partial data and unreachable servers each have their own state and never read as Healthy.
/// </summary>
public sealed class DbaStatusService
{
    private readonly AppDbContext _db;
    private readonly DbaOptions _opt;
    private readonly DbaPolicyService _policies;
    public DbaStatusService(AppDbContext db, IOptions<DbaOptions> opt, DbaPolicyService policies) { _db = db; _opt = opt.Value; _policies = policies; }

    public async Task<Dictionary<int, TargetStatus>> ComputeAsync(IReadOnlyCollection<int> targetIds, DateTime now, CancellationToken ct)
    {
        var result = new Dictionary<int, TargetStatus>();
        if (targetIds.Count == 0) return result;
        var ids = targetIds.ToList();
        var profiles = await _db.DbaTargetProfiles.AsNoTracking().Where(p => ids.Contains(p.TargetId)).ToDictionaryAsync(p => p.TargetId, ct);
        var infos = await _db.DbaTargetInfos.AsNoTracking().Where(i => ids.Contains(i.TargetId)).ToDictionaryAsync(i => i.TargetId, ct);
        var caps = (await _db.DbaCapabilities.AsNoTracking().Where(c => ids.Contains(c.TargetId)).ToListAsync(ct)).ToLookup(c => c.TargetId);
        var findings = (await _db.DbaFindings.AsNoTracking().Where(f => ids.Contains(f.TargetId) && f.Active).ToListAsync(ct)).ToLookup(f => f.TargetId);
        var incidents = (await _db.DbaIncidents.AsNoTracking().Where(i => ids.Contains(i.TargetId) && i.Status != IncidentStatus.Resolved).ToListAsync(ct)).ToLookup(i => i.TargetId);
        var sinceRuns = now.AddDays(-3);
        var runs = (await _db.DbaCollectorRuns.AsNoTracking().Where(r => ids.Contains(r.TargetId) && r.StartedUtc >= sinceRuns && r.Status != "Skipped").ToListAsync(ct)).ToLookup(r => (r.TargetId, r.Collector));
        var alerting = await _policies.EffectiveAsync<AlertingPolicy>(PolicyKeys.Alerting, null, null, null, ct);

        foreach (var id in ids)
        {
            var ts = new TargetStatus { TargetId = id };
            result[id] = ts;
            if (!profiles.TryGetValue(id, out var profile) || !profile.MonitoringEnabled) { ts.Status = "NotMonitored"; ts.Reasons.Add("Monitoring is switched off for this connection."); continue; }
            var tsMonitored = new TargetStatus { TargetId = id };
            ts.Status = DbaStatus.Healthy;
            var info = infos.GetValueOrDefault(id);
            var platform = info?.PlatformClass ?? PlatformClass.Unknown;
            var statuses = new List<string>();

            // Collector by collector: what does each applicable one currently tell us?
            foreach (var collector in Collectors.All)
            {
                var interval = _opt.IntervalFor(collector);
                var list = runs[(id, collector)].OrderByDescending(r => r.StartedUtc).ToList();
                var last = list.FirstOrDefault(); var lastOk = list.FirstOrDefault(r => r.Status is "Ok" or "Partial");
                var applicable = info is null || collector is Collectors.Availability or Collectors.Inventory || DbaCapabilityMatrix.Applies(collector, platform);
                var note = applicable ? null : DbaCapabilityMatrix.NotApplicableReason(collector, platform);
                var age = lastOk is null ? (int?)null : (int)(now - lastOk.StartedUtc).TotalSeconds;
                string state;
                if (!applicable) state = "Unsupported";
                else if (last is null) state = "NeverRun";
                else if (last.Status == "PermissionMissing") state = "PermissionMissing";
                else if (last.Status == "Unsupported") state = "Unsupported";
                else if (last.Status == "Failed") state = "Failed";
                else if (lastOk is null || age > interval * alerting.StaleAfterIntervals) state = "Stale";
                else if (lastOk.Status == "Partial") state = "Partial";
                else state = "Ok";
                ts.Collectors.Add(new CollectorState(collector, state, applicable, note, last?.StartedUtc, lastOk?.StartedUtc, last?.Status, last?.Error, age, interval));
                if (!applicable || state == "Unsupported") continue;
                switch (state)
                {
                    case "PermissionMissing": statuses.Add(DbaStatus.PermissionMissing); ts.Reasons.Add($"{collector}: permission missing."); break;
                    case "Failed": statuses.Add(DbaStatus.Unknown); ts.Reasons.Add($"{collector}: last run failed."); break;
                    case "Stale": statuses.Add(DbaStatus.Stale); ts.Reasons.Add($"{collector}: data is stale."); break;
                    case "NeverRun": statuses.Add(DbaStatus.Unknown); ts.Reasons.Add($"{collector}: has not run yet."); break;
                    case "Partial": statuses.Add(DbaStatus.Unknown); ts.Reasons.Add($"{collector}: partial data."); break;
                }
            }
            if (info is null || info.Error is not null) { statuses.Add(DbaStatus.Unknown); ts.Reasons.Add(info?.Error is { } e ? "Discovery failed: " + e : "Discovery has not completed yet."); }
            else if (platform == PlatformClass.Unknown) { statuses.Add(DbaStatus.Unsupported); ts.Reasons.Add("This platform is not supported by the DBA module."); }

            // Findings
            var active = findings[id].ToList();
            var open = incidents[id].ToList();
            ts.OpenIncidents = open.Count;
            ts.WorstSeverity = open.Select(i => i.Severity).OrderByDescending(DbaSeverity.Rank).FirstOrDefault();
            foreach (var f in active)
            {
                if (f.RuleId == RuleIds.Availability) { statuses.Add(DbaStatus.Unreachable); ts.Reasons.Insert(0, "Server is not reachable."); continue; }
                statuses.Add(DbaSeverity.AtLeast(f.Severity, DbaSeverity.Warning) ? DbaSeverity.ToStatus(f.Severity) : f.Status);
                if (ts.Reasons.Count < 8) ts.Reasons.Add(f.Title + (string.IsNullOrEmpty(f.DatabaseName) ? "" : $" ({f.DatabaseName})"));
            }

            var worst = statuses.Count == 0 ? DbaStatus.Healthy : DbaStatus.Worst(statuses);
            // Everything that is wrong is covered by a maintenance window or agreed exception: say so, instead of Healthy or Critical.
            if ((worst is DbaStatus.Warning or DbaStatus.Critical) && open.Count > 0 && open.All(i => i.Status == IncidentStatus.Suppressed)
                && active.Where(f => DbaSeverity.AtLeast(f.Severity, DbaSeverity.Warning)).All(f => open.Any(i => IncidentKeys.For(f) == i.DedupeKey)))
                worst = DbaStatus.MaintenanceSuppressed;
            ts.Status = worst;
            if (worst == DbaStatus.Healthy) ts.Reasons.Clear();
        }
        return result;
    }
}
