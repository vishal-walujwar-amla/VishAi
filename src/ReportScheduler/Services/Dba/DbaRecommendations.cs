using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Dba;

/// <summary>
/// Advisories are kept apart from alerts: they do not open incidents and do not page anyone. Each has a stable key, so the same advice is one row that is updated, not repeated.
/// Open advice that is no longer produced becomes Resolved; Dismissed advice stays dismissed (until its date, if it has one).
/// </summary>
public static class DbaRecommendationStore
{
    public static RecommendationDetail Detail(Advice a, string source, string window, string completeness)
    {
        var d = DbaRuleCatalog.Build(a.RuleId, a.Object ?? a.Database ?? "", a.Severity, a.Confidence, a.Observed, window, source, completeness, null, a.Evidence, a.Inference, a.Script);
        if (a.ExtraAlternatives is { Count: > 0 }) d.Alternatives = a.ExtraAlternatives.Concat(d.Alternatives).ToList();
        if (a.ExtraRisks is { Count: > 0 }) d.Risks = a.ExtraRisks.Concat(d.Risks).ToList();
        return d;
    }

    /// <summary>Brings the stored advice for a scope in line with what was just produced. Returns the number of advisories now open in the scope.</summary>
    public static async Task<int> SyncAsync(AppDbContext db, int targetId, Func<DbaRecommendation, bool> inScope, IReadOnlyCollection<string> ruleIds, IReadOnlyList<Advice> advice, string source, string window, string completeness, DateTime now, CancellationToken ct)
    {
        var existing = (await db.DbaRecommendations.Where(r => r.TargetId == targetId && ruleIds.Contains(r.RuleId)).ToListAsync(ct)).Where(inScope).ToList();
        var byKey = existing.ToDictionary(r => r.DedupeKey);
        var seen = new HashSet<string>();
        foreach (var a in advice)
        {
            var key = a.Key.Length > 440 ? a.Key[..440] : a.Key;
            if (!seen.Add(key)) continue;
            var json = Detail(a, source, window, completeness).ToJson();
            if (!byKey.TryGetValue(key, out var r))
            {
                db.DbaRecommendations.Add(new DbaRecommendation { TargetId = targetId, DatabaseName = a.Database, ObjectName = a.Object, RuleId = a.RuleId, RuleVersion = RuleIds.Version, DedupeKey = key, Severity = a.Severity, Confidence = a.Confidence, Title = a.Title, Summary = a.Summary, DetailJson = json, Score = a.Score, Status = "Open", FirstSeenUtc = now, LastSeenUtc = now });
                continue;
            }
            r.Severity = a.Severity; r.Confidence = a.Confidence; r.Title = a.Title; r.Summary = a.Summary; r.DetailJson = json; r.Score = a.Score; r.LastSeenUtc = now; r.RuleVersion = RuleIds.Version;
            if (r.Status == "Resolved") { r.Status = "Open"; r.ResolvedUtc = null; }
            else if (r.Status == "Dismissed" && r.DismissedUntilUtc is { } until && until <= now) { r.Status = "Open"; r.DismissedUntilUtc = null; r.DismissedBy = null; r.DismissReason = null; r.DismissedUtc = null; }
        }
        foreach (var r in existing.Where(r => r.Status == "Open" && !seen.Contains(r.DedupeKey))) { r.Status = "Resolved"; r.ResolvedUtc = now; }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("UX_DbaRecommendation", StringComparison.Ordinal) == true)
        {
            // Another worker stored the same advice a moment ago (the unique key kept it single). Drop our duplicates; the next run reconciles.
            foreach (var e in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified).ToList()) e.State = EntityState.Detached;
        }
        return seen.Count;
    }

    public static async Task<string?> DismissAsync(AppDbContext db, long id, string user, string reason, DateTime? until, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "A reason is required.";
        if (until is { } u && u <= DateTime.UtcNow) return "The end date must be in the future.";
        if (until is { } u2 && u2 > DateTime.UtcNow.AddDays(366)) return "A dismissal can last at most one year.";
        var r = await db.DbaRecommendations.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return "Recommendation not found.";
        r.Status = "Dismissed"; r.DismissedBy = user; r.DismissedUtc = DateTime.UtcNow; r.DismissReason = reason.Trim(); r.DismissedUntilUtc = until;
        db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = user, Action = "RecommendationDismissed", Entity = "recommendation", EntityId = id.ToString(System.Globalization.CultureInfo.InvariantCulture), Detail = $"{r.RuleId} {r.ObjectName}: {reason.Trim()}" });
        await db.SaveChangesAsync(ct);
        return null;
    }

    public static async Task<string?> ReopenAsync(AppDbContext db, long id, string user, CancellationToken ct)
    {
        var r = await db.DbaRecommendations.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return "Recommendation not found.";
        if (r.Status != "Dismissed") return "Only a dismissed recommendation can be reopened.";
        r.Status = "Open"; r.DismissedBy = null; r.DismissedUtc = null; r.DismissReason = null; r.DismissedUntilUtc = null;
        db.DbaAuditEvents.Add(new DbaAuditEvent { UserName = user, Action = "RecommendationReopened", Entity = "recommendation", EntityId = id.ToString(System.Globalization.CultureInfo.InvariantCulture), Detail = $"{r.RuleId} {r.ObjectName}" });
        await db.SaveChangesAsync(ct);
        return null;
    }
}
