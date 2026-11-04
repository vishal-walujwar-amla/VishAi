using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.ZnodeUpgrade;

/// <summary>An exclusion saved with a project plan, tied to the revision its batch numbers belong to.</summary>
public sealed record PlanExclusion(int[] Batches, string? Reason, int RevisionId);

/// <summary>The selection a project reuses on every stage: upgrade scripts, skips with reasons, exclusions and post-migration scripts.</summary>
public sealed class ZupProjectPlan
{
    public List<int> Selected { get; set; } = new();
    public Dictionary<int, string> Skipped { get; set; } = new();
    public Dictionary<int, PlanExclusion> Exclusions { get; set; } = new();
    public List<int> Post { get; set; } = new();

    public static ZupProjectPlan? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ZupProjectPlan>(json, ZupText.Json); } catch (JsonException) { return null; }
    }

    /// <summary>What changed in the library since the plan was saved, so the user reviews it instead of trusting it blindly.</summary>
    public static List<string> Warnings(ZupProjectPlan p, IReadOnlyList<(int Id, string File, bool Enabled, int? RevisionId)> lib, ISet<int> postIds)
    {
        var w = new List<string>(); var byId = lib.ToDictionary(l => l.Id);
        var missing = p.Selected.Concat(p.Skipped.Keys).Count(id => !byId.ContainsKey(id));
        if (missing > 0) w.Add($"{missing} script(s) of the saved plan are no longer in the library.");
        foreach (var id in p.Selected.Where(id => byId.TryGetValue(id, out var l) && !l.Enabled)) w.Add($"{byId[id].File} is in the saved plan but disabled in the library.");
        foreach (var (id, ex) in p.Exclusions)
            if (byId.TryGetValue(id, out var l) && l.RevisionId != ex.RevisionId)
                w.Add($"{l.File} changed since the plan was saved: its excluded batches ({string.Join(", ", ex.Batches)}) were not carried over. Review them again.");
        var goneP = p.Post.Count(id => !postIds.Contains(id));
        if (goneP > 0) w.Add($"{goneP} post-migration script(s) of the saved plan were removed from the project.");
        return w;
    }
}

public sealed record ZupProjectBody(string? ClientName, string? Description);
public sealed record ZupEnvBody(string? Stage, string? Ref, string? Database);
public sealed record ZupPlanBody(int[]? Selected, ZupSkip[]? Skipped, ZupExclude[]? Exclusions, int[]? Post);
/// <summary>Save project in one step: name the client (or rename a draft), record this database as a stage and keep the reviewed plan.</summary>
public sealed record ZupSaveProjectBody(int? ProjectId, string? ClientName, string? Description, string? Stage, string? Ref, string? Database, ZupPlanBody? Plan);
public sealed record ZupAzureBody(string? Ref, string? Database, int? ProjectId, string? Stage);
public sealed record ZupCleanupBody(long ScanId, string? Pick);

/// <summary>Client migration projects: create once, add stages (Dev, Stage, Production), save the plan, keep post-migration scripts, follow the cycle.</summary>
public sealed class ZupProjects
{
    private readonly AppDbContext _db; private readonly ZupService _svc; private readonly MonitorAuditor _audit;
    public ZupProjects(AppDbContext db, ZupService svc, MonitorAuditor audit) { _db = db; _svc = svc; _audit = audit; }

    public static readonly string[] Stages = { "Dev", "QA", "Stage", "UAT", "Production" };
    /// <summary>Stages sort in delivery order; a custom stage name goes after the known ones.</summary>
    public static int StageOrder(string stage) { var i = Array.FindIndex(Stages, s => s.Equals(stage, StringComparison.OrdinalIgnoreCase)); return i < 0 ? 50 : i * 10; }

    private static string CleanName(string? s, int max, string what)
    {
        var v = (s ?? "").Trim();
        if (v.Length == 0) throw new ZupException($"Enter the {what}.");
        if (v.Length > max || v.Any(char.IsControl)) throw new ZupException($"The {what} is too long or has invalid characters.");
        return v;
    }

    public async Task<List<object>> ListAsync(CancellationToken ct)
    {
        var projects = await _db.ZupProjects.AsNoTracking().Where(p => !p.IsArchived).OrderBy(p => p.ClientName).ToListAsync(ct);
        var ids = projects.Select(p => p.Id).ToList();
        var envs = await _db.ZupProjectEnvs.AsNoTracking().Where(e => ids.Contains(e.ProjectId)).ToListAsync(ct);
        var runs = await _db.ZupRuns.AsNoTracking().Where(r => r.ProjectId != null && ids.Contains(r.ProjectId!.Value))
            .Select(r => new { r.Id, r.ProjectId, r.Stage, r.Status, r.StartVersion, r.FinalVersion, r.CreatedUtc, r.FinishedUtc, r.DatabaseName }).ToListAsync(ct);
        var scans = await _db.ZupCompatScans.AsNoTracking().Where(s => s.ProjectId != null && ids.Contains(s.ProjectId!.Value))
            .Select(s => new { s.Id, s.ProjectId, s.Stage, s.Blockers, s.Warnings, s.CreatedUtc, s.DatabaseName }).ToListAsync(ct);
        var postCounts = await _db.ZupScripts.AsNoTracking().Where(s => s.ProjectId != null && ids.Contains(s.ProjectId!.Value) && !s.IsArchived)
            .GroupBy(s => s.ProjectId).Select(g => new { g.Key, n = g.Count() }).ToListAsync(ct);
        return projects.Select(p => (object)new
        {
            p.Id, p.ClientName, p.Description, hasPlan = p.PlanJson != null, p.PlanSavedBy, p.PlanSavedUtc, p.CreatedBy, p.CreatedUtc,
            postScripts = postCounts.FirstOrDefault(x => x.Key == p.Id)?.n ?? 0,
            stages = envs.Where(e => e.ProjectId == p.Id).OrderBy(e => e.Seq).ThenBy(e => e.Stage).Select(e => new
            {
                e.Id, e.Stage, @ref = e.ConnRef, e.InstanceName, database = e.DatabaseName,
                lastRun = runs.Where(r => r.ProjectId == p.Id && string.Equals(r.Stage, e.Stage, StringComparison.OrdinalIgnoreCase)).OrderByDescending(r => r.Id).FirstOrDefault(),
                lastScan = scans.Where(s => s.ProjectId == p.Id && string.Equals(s.Stage, e.Stage, StringComparison.OrdinalIgnoreCase)).OrderByDescending(s => s.Id).FirstOrDefault()
            })
        }).ToList();
    }

    public async Task<int> CreateAsync(ZupProjectBody b, string? user, CancellationToken ct)
    {
        var name = CleanName(b.ClientName, 100, "client name");
        if (await _db.ZupProjects.AnyAsync(p => !p.IsArchived && p.ClientName == name, ct)) throw new ZupException($"A project for {name} already exists.");
        var p = new ZupProject { ClientName = name, Description = string.IsNullOrWhiteSpace(b.Description) ? null : b.Description.Trim()[..Math.Min(1000, b.Description.Trim().Length)], CreatedBy = user };
        _db.ZupProjects.Add(p);
        try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { throw new ZupException($"A project for {name} already exists."); }
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeProject", null, true, 0, $"Created migration project {name}");
        return p.Id;
    }

    private async Task<ZupProject> GetAsync(int id, CancellationToken ct) =>
        await _db.ZupProjects.FirstOrDefaultAsync(p => p.Id == id && !p.IsArchived, ct) ?? throw new ZupException("Project not found.");

    public async Task UpdateAsync(int id, ZupProjectBody b, string? user, CancellationToken ct)
    {
        var p = await GetAsync(id, ct);
        if (b.ClientName is not null) p.ClientName = CleanName(b.ClientName, 100, "client name");
        if (b.Description is not null) p.Description = string.IsNullOrWhiteSpace(b.Description) ? null : b.Description.Trim()[..Math.Min(1000, b.Description.Trim().Length)];
        p.ModifiedBy = user; p.ModifiedUtc = DateTime.UtcNow;
        try { await _db.SaveChangesAsync(ct); } catch (DbUpdateException) { throw new ZupException("Another project already has that client name."); }
    }

    public async Task ArchiveAsync(int id, string? user, CancellationToken ct)
    {
        var p = await GetAsync(id, ct);
        p.IsArchived = true; p.ModifiedBy = user; p.ModifiedUtc = DateTime.UtcNow;   // runs and scans keep pointing at it for history
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeProject", null, true, 0, $"Archived migration project {p.ClientName}");
    }

    /// <summary>Adds or changes a stage of the project (one database per stage name).</summary>
    public async Task SaveEnvAsync(int id, ZupEnvBody b, string? user, CancellationToken ct)
    {
        var p = await GetAsync(id, ct);
        var stage = CleanName(b.Stage, 40, "stage name");
        if (!ZupService.IsValidRef(b.Ref)) throw new ZupException("Choose the instance.");
        if (!MonitorTargets.IsValidDatabaseName(b.Database)) throw new ZupException("Choose the database.");
        var env = await _db.ZupProjectEnvs.FirstOrDefaultAsync(e => e.ProjectId == id && e.Stage == stage, ct);
        if (env is null) { env = new ZupProjectEnv { ProjectId = id, Stage = stage }; _db.ZupProjectEnvs.Add(env); }
        env.ConnRef = b.Ref!; env.InstanceName = await _svc.InstanceNameAsync(b.Ref!, ct); env.DatabaseName = b.Database!.Trim(); env.Seq = StageOrder(stage);
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, env.DatabaseName, "ZnodeUpgradeProject", null, true, 0, $"Project {p.ClientName}: stage {stage} = {env.InstanceName} / {env.DatabaseName}");
    }

    public async Task DeleteEnvAsync(int id, int envId, CancellationToken ct)
    {
        await GetAsync(id, ct);
        var env = await _db.ZupProjectEnvs.FirstOrDefaultAsync(e => e.Id == envId && e.ProjectId == id, ct) ?? throw new ZupException("Stage not found.");
        _db.ZupProjectEnvs.Remove(env); await _db.SaveChangesAsync(ct);
    }

    /// <summary>Creates or renames the project, saves this database as the given stage and stores the plan, so UAT and Production reuse the same steps.</summary>
    public async Task<int> SaveAllAsync(ZupSaveProjectBody b, string? user, CancellationToken ct)
    {
        var name = CleanName(b.ClientName, 100, "client name");
        int id;
        if (b.ProjectId is int pid)
        {
            id = pid;
            await UpdateAsync(pid, new ZupProjectBody(name, b.Description), user, ct);
        }
        else id = await CreateAsync(new ZupProjectBody(name, b.Description), user, ct);
        if (!string.IsNullOrWhiteSpace(b.Stage) && ZupService.IsValidRef(b.Ref) && MonitorTargets.IsValidDatabaseName(b.Database))
            await SaveEnvAsync(id, new ZupEnvBody(b.Stage, b.Ref, b.Database), user, ct);
        if (b.Plan is not null) await SavePlanAsync(id, b.Plan, user, ct);
        return id;
    }

    /// <summary>Saves the reviewed selection for the next stages. Exclusions remember the revision they were made on.</summary>
    public async Task SavePlanAsync(int id, ZupPlanBody b, string? user, CancellationToken ct)
    {
        var p = await GetAsync(id, ct);
        var revs = await _db.ZupScripts.AsNoTracking().Where(s => !s.IsArchived).Select(s => new { s.Id, s.CurrentRevisionId, s.ProjectId }).ToDictionaryAsync(s => s.Id, ct);
        var plan = new ZupProjectPlan
        {
            Selected = (b.Selected ?? Array.Empty<int>()).Where(x => revs.TryGetValue(x, out var r) && r.ProjectId == null).Distinct().ToList(),
            Skipped = (b.Skipped ?? Array.Empty<ZupSkip>()).Where(x => revs.ContainsKey(x.Id) && !string.IsNullOrWhiteSpace(x.Reason)).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Reason!.Trim()),
            Exclusions = (b.Exclusions ?? Array.Empty<ZupExclude>()).Where(x => x.Batches is { Length: > 0 } && revs.ContainsKey(x.Id)).GroupBy(x => x.Id)
                .ToDictionary(g => g.Key, g => new PlanExclusion(g.First().Batches!.Distinct().OrderBy(n => n).ToArray(), g.First().Reason?.Trim(), revs[g.Key].CurrentRevisionId)),
            Post = (b.Post ?? Array.Empty<int>()).Where(x => revs.TryGetValue(x, out var r) && r.ProjectId == id).Distinct().ToList()
        };
        p.PlanJson = JsonSerializer.Serialize(plan, ZupText.Json); p.PlanSavedBy = user; p.PlanSavedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeProject", null, true, 0,
            $"Project {p.ClientName}: plan saved ({plan.Selected.Count} upgrade script(s), {plan.Skipped.Count} skipped, {plan.Exclusions.Count} with exclusions, {plan.Post.Count} post-migration)");
    }
}
