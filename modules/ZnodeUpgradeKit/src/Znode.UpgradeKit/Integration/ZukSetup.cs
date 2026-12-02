using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.PostMigration;
using Znode.UpgradeKit.ZnodeUpgrade;

namespace Znode.UpgradeKit.Integration;

/// <summary>
/// A setup bundle: a folder with <c>manifest.json</c> and the .sql files of the upgrade script library, the client projects (post-migration
/// scripts and saved plan) and the Post Migration Scripts menus. <see cref="ExportAsync"/> writes one from any kit (or VishAi) database;
/// <see cref="ImportAsync"/> loads one through the normal services, so every file is analysed exactly as an upload would be.
/// Connections, stage databases and scheduled script jobs point at servers, so they are written for reference only and never imported.
/// </summary>
public static class ZukSetup
{
    public const int FormatVersion = 1;
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public sealed class Manifest
    {
        public int Format { get; set; } = FormatVersion;
        public DateTime ExportedUtc { get; set; }
        public string? ExportedFrom { get; set; }
        public List<ScriptEntry> Library { get; set; } = new();
        public List<ProjectEntry> Projects { get; set; } = new();
        public List<MenuEntry> PostMigration { get; set; } = new();
        public List<JobEntry> ScriptJobs { get; set; } = new();
    }

    public sealed class ScriptEntry
    {
        public int Seq { get; set; }
        public string File { get; set; } = "";
        public string FileName { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public string? FromVersion { get; set; }
        public string? ToVersion { get; set; }
        public bool VersionsManual { get; set; }
        public string? Notes { get; set; }
        public string Sha256 { get; set; } = "";
    }

    public sealed class ProjectEntry
    {
        public string ClientName { get; set; } = "";
        public string? Description { get; set; }
        public List<ScriptEntry> PostScripts { get; set; } = new();
        /// <summary>The saved plan by file name: library files selected, skipped (with reason), excluded batches, post scripts.</summary>
        public PlanEntry? Plan { get; set; }
        /// <summary>Stage names and databases, for reference: the instance has to be chosen again on the new installation.</summary>
        public List<StageEntry> Stages { get; set; } = new();
    }

    public sealed class PlanEntry
    {
        public List<string> Selected { get; set; } = new();
        public Dictionary<string, string> Skipped { get; set; } = new();
        public Dictionary<string, ExclusionEntry> Exclusions { get; set; } = new();
        public List<string> Post { get; set; } = new();
    }

    public sealed record ExclusionEntry(int[] Batches, string? Reason);
    public sealed record StageEntry(string Stage, string? Database);

    public sealed class MenuEntry
    {
        public int Seq { get; set; }
        public string Name { get; set; } = "";
        public string? Icon { get; set; }
        public string? Description { get; set; }
        public List<MenuScriptEntry> Scripts { get; set; } = new();
    }

    public sealed class MenuScriptEntry
    {
        public int Seq { get; set; }
        public string File { get; set; } = "";
        public string FileName { get; set; } = "";
        public string RunsOn { get; set; } = "Target";
        public bool Enabled { get; set; } = true;
        public string? Notes { get; set; }
        public string Sha256 { get; set; } = "";
    }

    public sealed class JobEntry
    {
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string? Cron { get; set; }
        public string TimeZoneId { get; set; } = "UTC";
        public string NotifyOn { get; set; } = "failure";
        public string File { get; set; } = "";
    }

    public sealed record ImportResult(List<string> Lines, int Errors);

    /// <summary>A file or folder name made safe for Windows and Linux.</summary>
    public static string SafeName(string s, int max = 80)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        var t = new string((s ?? "").Trim().Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim('.', ' ');
        if (t.Length == 0) t = "unnamed";
        return t.Length <= max ? t : t[..max];
    }

    private static async Task WriteAsync(string root, string rel, string content, CancellationToken ct)
    {
        var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(true), ct);   // BOM: SSMS and sqlcmd read the file as UTF-8
    }

    // ------------------------------------------------------------------ export

    public static async Task<Manifest> ExportAsync(ZukDbContext db, string folder, string? exportedFrom, CancellationToken ct)
    {
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) throw new InvalidOperationException($"The folder {folder} is not empty. Choose a new folder.");
        Directory.CreateDirectory(folder);
        var m = new Manifest { ExportedUtc = DateTime.UtcNow, ExportedFrom = exportedFrom };

        var scripts = await db.ZupScripts.AsNoTracking().Where(s => !s.IsArchived).ToListAsync(ct);
        var revIds = scripts.Select(s => s.CurrentRevisionId).ToList();
        var revs = await db.ZupRevisions.AsNoTracking().Where(r => revIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var nameOf = scripts.ToDictionary(s => s.Id, s => s.FileName);

        async Task<ScriptEntry> Script(ZupScript s, int seq, string dir)
        {
            var r = revs[s.CurrentRevisionId];
            var rel = $"{dir}/{seq:000}_{SafeName(s.FileName, 150)}";
            await WriteAsync(folder, rel, r.Content, ct);
            return new ScriptEntry { Seq = seq, File = rel, FileName = s.FileName, Enabled = s.Enabled, FromVersion = s.FromVersion, ToVersion = s.ToVersion, VersionsManual = s.VersionsManual, Notes = s.Notes, Sha256 = r.Sha256 };
        }

        var seq = 0;
        foreach (var s in scripts.Where(s => s.ProjectId == null).OrderBy(s => s.Seq).ThenBy(s => s.Id))
            m.Library.Add(await Script(s, ++seq, "library"));

        var projects = await db.ZupProjects.AsNoTracking().Where(p => !p.IsArchived).OrderBy(p => p.ClientName).ToListAsync(ct);
        var envs = await db.ZupProjectEnvs.AsNoTracking().ToListAsync(ct);
        foreach (var p in projects)
        {
            var e = new ProjectEntry { ClientName = p.ClientName, Description = p.Description };
            var pseq = 0;
            foreach (var s in scripts.Where(s => s.ProjectId == p.Id).OrderBy(s => s.Seq).ThenBy(s => s.Id))
                e.PostScripts.Add(await Script(s, ++pseq, $"projects/{SafeName(p.ClientName)}"));
            if (ZupProjectPlan.Parse(p.PlanJson) is { } plan)
            {
                string? N(int id) => nameOf.GetValueOrDefault(id);
                e.Plan = new PlanEntry
                {
                    Selected = plan.Selected.Select(N).OfType<string>().ToList(),
                    Skipped = plan.Skipped.Where(k => N(k.Key) is not null).ToDictionary(k => N(k.Key)!, k => k.Value),
                    // an exclusion was made on one revision: it is only carried over when that is the revision being exported
                    Exclusions = plan.Exclusions.Where(k => N(k.Key) is not null && scripts.First(s => s.Id == k.Key).CurrentRevisionId == k.Value.RevisionId)
                        .ToDictionary(k => N(k.Key)!, k => new ExclusionEntry(k.Value.Batches, k.Value.Reason)),
                    Post = plan.Post.Select(N).OfType<string>().ToList(),
                };
            }
            e.Stages = envs.Where(x => x.ProjectId == p.Id).OrderBy(x => x.Stage).Select(x => new StageEntry(x.Stage, x.DatabaseName)).ToList();
            m.Projects.Add(e);
        }

        var menus = await db.PmMenus.AsNoTracking().Where(x => !x.IsArchived).OrderBy(x => x.Seq).ThenBy(x => x.Id).ToListAsync(ct);
        var mseq = 0;
        foreach (var menu in menus)
        {
            var me = new MenuEntry { Seq = ++mseq, Name = menu.Name, Icon = menu.Icon, Description = menu.Description };
            var sseq = 0;
            foreach (var s in await db.PmScripts.AsNoTracking().Where(x => x.MenuId == menu.Id).OrderBy(x => x.Seq).ThenBy(x => x.Id).ToListAsync(ct))
            {
                var rel = $"post-migration/{mseq:00}_{SafeName(menu.Name)}/{++sseq:000}_{SafeName(s.FileName, 150)}";
                await WriteAsync(folder, rel, s.Content, ct);
                me.Scripts.Add(new MenuScriptEntry { Seq = sseq, File = rel, FileName = s.FileName, RunsOn = s.RunsOn, Enabled = s.Enabled, Notes = s.Notes, Sha256 = s.Sha256 });
            }
            m.PostMigration.Add(me);
        }

        foreach (var j in await db.SjJobs.AsNoTracking().Where(x => !x.IsArchived).OrderBy(x => x.Name).ToListAsync(ct))
        {
            var steps = await db.SjSteps.AsNoTracking().Where(x => x.JobId == j.Id).OrderBy(x => x.Seq).ToListAsync(ct);
            var rel = $"script-jobs/{SafeName(j.Name)}.json";
            await WriteAsync(folder, rel, JsonSerializer.Serialize(new
            {
                note = "Reference only: steps point at instances of the old installation. Recreate the job on Scheduled script jobs and choose the instances again; it needs a new approval.",
                j.Name, j.Description, j.Cron, j.TimeZoneId, j.NotifyOn,
                steps = steps.Select(s => new { s.Seq, s.Name, oldInstanceRef = s.TargetRef, database = s.TargetDb, s.OnFailure, s.RetryCount, s.RetryDelaySeconds, s.TimeoutSeconds, s.Enabled, s.UseTransaction, script = s.Script })
            }, Json), ct);
            m.ScriptJobs.Add(new JobEntry { Name = j.Name, Description = j.Description, Cron = j.Cron, TimeZoneId = j.TimeZoneId, NotifyOn = j.NotifyOn, File = rel });
        }

        await WriteAsync(folder, "manifest.json", JsonSerializer.Serialize(m, Json), ct);
        return m;
    }

    // ------------------------------------------------------------------ import

    /// <summary>Loads a bundle. Same name = new revision of that script (never a duplicate); unchanged files are left as they are. Safe to run twice.</summary>
    public static async Task<ImportResult> ImportAsync(IServiceProvider sp, string folder, string user, bool includeProjects, bool includeMenus, CancellationToken ct)
    {
        var lines = new List<string>(); var errors = 0;
        var mf = Path.Combine(folder, "manifest.json");
        if (!File.Exists(mf)) throw new InvalidOperationException($"No manifest.json in {folder}.");
        var m = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(mf, ct), Json) ?? throw new InvalidOperationException("manifest.json is empty.");
        if (m.Format > FormatVersion) throw new InvalidOperationException($"The bundle has format {m.Format}; this kit reads format {FormatVersion} or older.");

        var db = sp.GetRequiredService<ZukDbContext>();
        var zup = sp.GetRequiredService<ZupService>();

        string Base64(string rel)
        {
            var full = Path.GetFullPath(Path.Combine(folder, rel));
            if (!full.StartsWith(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"{rel} points outside the bundle.");
            return Convert.ToBase64String(File.ReadAllBytes(full));
        }

        async Task<Dictionary<string, int>> LoadScripts(List<ScriptEntry> list, int? projectId, string what)
        {
            foreach (var e in list.OrderBy(e => e.Seq))
            {
                var r = await zup.UploadAsync(new[] { new ZupUpload(e.FileName, Base64(e.File), Replace: true) }, user, ct, projectId);
                var o = JsonSerializer.SerializeToElement(r, ZupText.Json);
                if (o.TryGetProperty("skipped", out var sk) && sk.GetArrayLength() > 0 && sk[0].TryGetProperty("reason", out var why) && !(why.GetString() ?? "").Contains("same content", StringComparison.OrdinalIgnoreCase))
                { errors++; lines.Add($"  ! {what} {e.FileName}: {why.GetString()}"); }
            }
            var names = list.Select(e => e.FileName).ToList();
            var ids = await db.ZupScripts.AsNoTracking().Where(s => !s.IsArchived && s.ProjectId == projectId && names.Contains(s.FileName)).ToDictionaryAsync(s => s.FileName, s => s.Id, StringComparer.OrdinalIgnoreCase, ct);
            // the bundle's order first, then files that were already there
            var others = await db.ZupScripts.AsNoTracking().Where(s => !s.IsArchived && s.ProjectId == projectId && !names.Contains(s.FileName)).OrderBy(s => s.Seq).Select(s => s.Id).ToListAsync(ct);
            await zup.OrderAsync(list.OrderBy(e => e.Seq).Where(e => ids.ContainsKey(e.FileName)).Select(e => ids[e.FileName]).Concat(others).ToArray(), user, ct, projectId);
            foreach (var e in list.Where(e => ids.ContainsKey(e.FileName)))
                await zup.UpdateSettingsAsync(ids[e.FileName], new ZupScriptSettings(e.Enabled, e.VersionsManual ? e.FromVersion : null, e.VersionsManual ? e.ToVersion : null, e.VersionsManual ? null : true, e.Notes), user, ct);
            return ids;
        }

        var lib = await LoadScripts(m.Library, null, "library");
        lines.Add($"Upgrade script library: {lib.Count} of {m.Library.Count} file(s) in place, in the bundle's order.");

        if (includeProjects)
        {
            var projects = sp.GetRequiredService<ZupProjects>();
            foreach (var p in m.Projects)
            {
                var existing = await db.ZupProjects.AsNoTracking().FirstOrDefaultAsync(x => !x.IsArchived && x.ClientName == p.ClientName, ct);
                var id = existing?.Id ?? await projects.CreateAsync(new ZupProjectBody(p.ClientName, p.Description), user, ct);
                var post = await LoadScripts(p.PostScripts, id, $"project {p.ClientName}");
                if (p.Plan is { } plan)
                {
                    var allLib = await db.ZupScripts.AsNoTracking().Where(s => !s.IsArchived && s.ProjectId == null).ToDictionaryAsync(s => s.FileName, s => s.Id, StringComparer.OrdinalIgnoreCase, ct);
                    int? L(string n) => allLib.TryGetValue(n, out var v) ? v : null;
                    await projects.SavePlanAsync(id, new ZupPlanBody(
                        plan.Selected.Select(L).OfType<int>().ToArray(),
                        plan.Skipped.Where(k => L(k.Key) is not null).Select(k => new ZupSkip(L(k.Key)!.Value, k.Value)).ToArray(),
                        plan.Exclusions.Where(k => L(k.Key) is not null).Select(k => new ZupExclude(L(k.Key)!.Value, k.Value.Batches, k.Value.Reason)).ToArray(),
                        plan.Post.Where(post.ContainsKey).Select(n => post[n]).ToArray()), user, ct);
                }
                lines.Add($"Project {p.ClientName}: {(existing is null ? "created" : "updated")}, {post.Count} post-migration script(s){(p.Plan is null ? "" : ", plan saved")}"
                    + (p.Stages.Count > 0 ? $"; stages to set up again: {string.Join(", ", p.Stages.Select(s => s.Stage + (s.Database is null ? "" : " (" + s.Database + ")")))}" : "") + ".");
            }
        }

        if (includeMenus)
        {
            var pm = sp.GetRequiredService<PmService>();
            foreach (var menu in m.PostMigration.OrderBy(x => x.Seq))
            {
                var existing = await db.PmMenus.AsNoTracking().FirstOrDefaultAsync(x => !x.IsArchived && x.Name == menu.Name, ct);
                var id = existing?.Id ?? await pm.CreateMenuAsync(new PmMenuBody(menu.Name, menu.Icon, menu.Description), user, ct);
                foreach (var s in menu.Scripts.OrderBy(x => x.Seq))
                    await pm.UploadAsync(id, new[] { new ZupUpload(s.FileName, Base64(s.File), Replace: true) }, user, ct);
                var ids = await db.PmScripts.AsNoTracking().Where(x => x.MenuId == id).ToDictionaryAsync(x => x.FileName, x => x.Id, StringComparer.OrdinalIgnoreCase, ct);
                var order = menu.Scripts.OrderBy(x => x.Seq).Where(x => ids.ContainsKey(x.FileName)).Select(x => ids[x.FileName]).ToList();
                await pm.OrderScriptsAsync(id, order.Concat(ids.Values.Except(order)).ToArray(), ct);
                foreach (var s in menu.Scripts.Where(x => ids.ContainsKey(x.FileName)))
                    await pm.UpdateScriptAsync(ids[s.FileName], new PmScriptSettings(s.Enabled, s.RunsOn, s.Notes), ct);
                lines.Add($"Post Migration menu {menu.Name}: {(existing is null ? "created" : "updated")}, {menu.Scripts.Count} script(s).");
            }
        }

        if (m.ScriptJobs.Count > 0)
            lines.Add($"Scheduled script jobs ({m.ScriptJobs.Count}) are in script-jobs/*.json for reference: recreate them and choose the instances again (they need a new approval).");
        await sp.GetRequiredService<ZukAuditor>().WriteAsync(user, null, null, "SetupImported", null, errors == 0, 0, $"Setup bundle imported: {m.Library.Count} library file(s), {m.Projects.Count} project(s), {m.PostMigration.Count} menu(s), {errors} problem(s)");
        return new ImportResult(lines, errors);
    }
}
