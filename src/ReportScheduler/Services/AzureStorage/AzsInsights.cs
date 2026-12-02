using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.AzureStorage;

/// <summary>What Blob insights lists: kind protected | largest | oldest; protection leased | hold | immutable; sort size | oldest | newest | name.</summary>
public sealed record AzsInsightQuery(string? Kind = null, int? Account = null, string? Q = null, string? Protection = null, bool Backups = false, string? Sort = null, int Page = 1, int Size = 50);

/// <summary>
/// Blob insights: leased / held / immutable files, the largest and the oldest files of every storage account the person may use, read from the
/// latest finished inventory scan of each account (rows stored by the inventory run), with links to the file in the Azure portal.
/// Read only: the app never breaks a lease or clears a hold; deleting happens in the portal (or through the normal guarded paths).
/// </summary>
public sealed class AzsInsights
{
    private readonly AppDbContext _db;
    private readonly AzsService _svc;
    private readonly AzsJobService _jobs;

    public AzsInsights(AppDbContext db, AzsService svc, AzsJobService jobs) { _db = db; _svc = svc; _jobs = jobs; }

    public static string Decision(string? kind) => kind?.ToLowerInvariant() switch { "largest" => "Largest", "oldest" => "Oldest", _ => "Protected" };

    /// <summary>Starts an inventory scan of every enabled account the person may use; accounts already scanning are reported, not started twice.</summary>
    public async Task<(List<AzsRun> Started, List<(string Account, string Why)> Skipped)> ScanAllAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        await _jobs.SweepAsync(ct);
        var started = new List<AzsRun>(); var skipped = new List<(string, string)>();
        foreach (var a in await _svc.AccountsAsync(user, ct))
        {
            if (!a.Enabled) { skipped.Add((a.Name, "switched off")); continue; }
            try { started.Add(await _jobs.InventoryAsync(a.Id, user, ct)); }
            catch (AzsException ex) { skipped.Add((a.Name, ex.Message)); }
        }
        return (started, skipped);
    }

    public async Task<object> QueryAsync(AzsInsightQuery q, ClaimsPrincipal user, CancellationToken ct, int maxRows = 200)
    {
        var accounts = await _svc.AccountsAsync(user, ct);
        var ids = accounts.Select(a => a.Id).ToList();
        var latest = await _db.AzsRuns.AsNoTracking().Where(r => ids.Contains(r.AccountId) && r.Kind == "Inventory" && r.Status == "Succeeded")
            .GroupBy(r => r.AccountId).Select(g => g.OrderByDescending(r => r.Id).First()).ToListAsync(ct);
        var active = await _db.AzsRuns.AsNoTracking().Where(r => ids.Contains(r.AccountId) && r.Kind == "Inventory" && r.Active)
            .Select(r => new { r.Id, r.AccountId, r.Status, r.Scanned, r.BytesScanned, r.StartedUtc, r.CreatedUtc }).ToListAsync(ct);
        var byAccount = latest.ToDictionary(r => r.AccountId);
        var resIds = accounts.ToDictionary(a => a.Id, a => AzsLogic.ResourceId(a.Subscription, a.ResourceGroup, a.AccountName));

        var acctRows = accounts.Select(a =>
        {
            var r = byAccount.GetValueOrDefault(a.Id);
            JsonElement? ins = null;
            if (r?.SummaryJson is { } js) { var e = JsonSerializer.Deserialize<JsonElement>(js); if (e.TryGetProperty("insights", out var i)) ins = i; }
            var run = active.FirstOrDefault(x => x.AccountId == a.Id);
            return new
            {
                id = a.Id, name = a.Name, storageAccount = a.AccountName, enabled = a.Enabled, portalReady = resIds[a.Id] is not null, portalUrl = AzsJobService.PortalUrl(a),
                runId = r?.Id, scannedUtc = r?.FinishedUtc, truncated = r?.Truncated ?? false, files = r?.Scanned, bytes = r?.BytesScanned,
                // an inventory from before Blob insights existed has no "insights": it must be scanned again to list protected files
                insights = ins, needsRescan = r is not null && ins is null,
                scanning = run is null ? null : new { run.Id, run.Status, run.Scanned, run.BytesScanned, startedUtc = run.StartedUtc ?? run.CreatedUtc }
            };
        }).ToList();

        var runIds = latest.Where(r => q.Account is null || r.AccountId == q.Account).Select(r => r.Id).ToList();
        var runAccount = latest.ToDictionary(r => r.Id, r => r.AccountId);
        var decision = Decision(q.Kind);
        var items = _db.AzsRunItems.AsNoTracking().Where(i => runIds.Contains(i.RunId) && i.Decision == decision);
        if (q.Backups) items = items.Where(i => i.Category != null);
        if (!string.IsNullOrWhiteSpace(q.Q)) { var t = q.Q.Trim(); items = items.Where(i => i.BlobName.Contains(t) || i.Container.Contains(t) || (i.SetKey != null && i.SetKey.Contains(t))); }
        items = q.Protection?.ToLowerInvariant() switch
        {
            "leased" => items.Where(i => i.Reason != null && i.Reason.StartsWith("leased")),
            "hold" => items.Where(i => i.Reason != null && i.Reason.Contains("legal hold")),
            "immutable" => items.Where(i => i.Reason != null && i.Reason.StartsWith("immutable")),
            _ => items
        };
        var total = await items.CountAsync(ct);
        var sort = q.Sort?.ToLowerInvariant() ?? (decision == "Oldest" ? "oldest" : "size");
        items = sort switch
        {
            "oldest" => items.OrderBy(i => i.LastModifiedUtc).ThenBy(i => i.Id),
            "newest" => items.OrderByDescending(i => i.LastModifiedUtc).ThenBy(i => i.Id),
            "name" => items.OrderBy(i => i.Container).ThenBy(i => i.BlobName).ThenBy(i => i.Id),
            _ => items.OrderByDescending(i => i.Size).ThenBy(i => i.Id)
        };
        var size = Math.Clamp(q.Size, 1, maxRows);
        var pages = Math.Max(1, (total + size - 1) / size);
        var page = Math.Clamp(q.Page, 1, pages);
        var rows = await items.Skip((page - 1) * size).Take(size).ToListAsync(ct);
        var accById = accounts.ToDictionary(a => a.Id);

        // leased backups grouped by backup set (usually one database): the usual cause is a BACKUP TO URL that died and left its lease
        var leasedSets = decision != "Protected" ? new List<object>() : (await _db.AzsRunItems.AsNoTracking()
            .Where(i => runIds.Contains(i.RunId) && i.Decision == "Protected" && i.Category != null && i.Reason != null && i.Reason.StartsWith("leased"))
            .GroupBy(i => new { i.RunId, i.Container, i.SetKey }).Select(g => new { g.Key.RunId, g.Key.Container, g.Key.SetKey, Files = g.Count(), Bytes = g.Sum(x => x.Size), Newest = g.Max(x => x.LastModifiedUtc) })
            .OrderByDescending(g => g.Bytes).Take(50).ToListAsync(ct))
            .Select(g => (object)new { account = accById.GetValueOrDefault(runAccount[g.RunId])?.Name, accountId = runAccount[g.RunId], container = g.Container, set = g.SetKey, files = g.Files, bytes = g.Bytes, newestUtc = g.Newest }).ToList();

        return new
        {
            accounts = acctRows, kind = decision.ToLowerInvariant(), sort, total, page, pages, size, leasedSets,
            rows = rows.Select(i => Row(i, accById.GetValueOrDefault(runAccount[i.RunId]), resIds.GetValueOrDefault(runAccount[i.RunId])))
        };
    }

    public static object Row(AzsRunItem i, AzsAccount? a, string? resourceId)
    {
        var until = i.Reason is null ? null : AzsJobService.Until(i.Reason);
        var (kind, portal, cli) = i.Reason is null ? ((string?)null, (string?)null, (string?)null) : AzsLogic.Release(i.Reason, a?.AccountName, i.Container, i.BlobName, until);
        return new
        {
            accountId = a?.Id, account = a?.Name, storageAccount = a?.AccountName, container = i.Container, blob = i.BlobName, size = i.Size, lastModifiedUtc = i.LastModifiedUtc,
            category = i.Category, set = i.SetKey, reason = i.Reason, protection = i.Reason is null ? null : AzsLogic.ProtectionKind(i.Reason), kind, portal, cli,
            portalBlob = AzsLogic.PortalBlobUrl(resourceId, i.Container, i.BlobName), portalContainer = AzsLogic.PortalContainerUrl(resourceId, i.Container)
        };
    }
}
