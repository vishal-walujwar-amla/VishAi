using System.IO.Compression;
using System.Net;
using System.Text;
using Hangfire;
using Hangfire.Server;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Operations;

namespace ReportScheduler.Services.ZnodeUpgrade;

public sealed class ZupOptions
{
    /// <summary>Command timeout of one batch (seconds). Upgrade scripts may rebuild large tables.</summary>
    public int BatchTimeoutSeconds { get; set; } = 3600;
    /// <summary>Largest upgrade script accepted (one file per upload request).</summary>
    public int MaxFileBytes { get; set; } = 50 * 1024 * 1024;
    /// <summary>A running run whose worker has not reported for this long is treated as interrupted (outcome of the active step unknown).</summary>
    public int StaleMinutes { get; set; } = 3;
}

/// <summary>One uploaded file. <see cref="Replace"/>: the user confirmed that a library file with the same name is replaced.</summary>
public sealed record ZupUpload(string? Name, string? Base64, bool Replace = false);
public sealed record ZupScriptSettings(bool? Enabled, string? FromVersion, string? ToVersion, bool? UseDetected, string? Notes);
public sealed record ZupRevisionBody(string? Content, string? Comment);
public sealed record ZupOrderBody(int[]? Ids);
public sealed record ZupSkip(int Id, string? Reason);
public sealed record ZupExclude(int Id, int[]? Batches, string? Reason);
/// <summary>A reviewed run. <see cref="Post"/>: post-migration scripts of <see cref="ProjectId"/>, run after the upgrade scripts in their own order.</summary>
public sealed record ZupRunBody(string? Ref, string? Database, int[]? Selected, ZupSkip[]? Skipped, ZupExclude[]? Exclusions, string? ExpectedVersion,
    int? ProjectId = null, string? Stage = null, int[]? Post = null, string? ConfirmText = null);
/// <summary><c>NoTransaction</c>: run the step without the protecting transaction (for a statement SQL Server refuses inside one).</summary>
public sealed record ZupRetryBody(int? RevisionId, int? StartBatch, bool RerunAcknowledged, bool NoTransaction = false);
public sealed record ZupIgnoreBody(string? Scope, string? Reason, bool Confirm);
public sealed record ZupClearBody(long[]? RunIds);

public sealed class ZupService
{
    private readonly AppDbContext _db; private readonly EndpointResolver _resolver; private readonly IBackgroundJobClient _jobs; private readonly MonitorAuditor _audit;
    private readonly Microsoft.Extensions.Options.IOptions<ZupOptions> _opt;

    public ZupService(AppDbContext db, EndpointResolver resolver, IBackgroundJobClient jobs, MonitorAuditor audit, Microsoft.Extensions.Options.IOptions<ZupOptions> opt, IServiceProvider? sp = null)
    {
        _db = db; _resolver = resolver; _jobs = jobs; _audit = audit; _opt = opt;
        // the job storage registered by AddHangfire (none in tests: then a job's state is "unknown" and never triggers a re-enqueue)
        JobStateOf = id =>
        {
            try
            {
                if (sp?.GetService(typeof(JobStorage)) is not JobStorage storage) return "unknown";
                using var c = storage.GetConnection(); return c.GetJobData(id)?.State;
            }
            catch (Exception) { return "unknown"; }
        };
    }

    public ZupOptions Options => _opt.Value;

    public static bool IsValidRef(string? r) => r is not null && r.Length > 2 && (r.StartsWith("m:") || r.StartsWith("v:") || r.StartsWith("c:")) && int.TryParse(r.AsSpan(2), out _);

    /// <summary>A dedicated, unpooled connection to the selected database (closing it ends the session and its application lock).</summary>
    public async Task<SqlConnection> OpenAsync(string? connRef, string? database, CancellationToken ct)
    {
        if (!IsValidRef(connRef)) throw new ZupException("Choose one of the added database instances.");
        if (!MonitorTargets.IsValidDatabaseName(database)) throw new ZupException("Choose a database.");
        var e = await _resolver.ResolveAsync(connRef, database, ct) ?? throw new ZupException("That instance is not available any more.");
        var b = new SqlConnectionStringBuilder(e.Connection.ConnectionString) { ApplicationName = ZupText.AppName, Pooling = false, InitialCatalog = database!.Trim() };
        var c = new SqlConnection(b.ConnectionString);
        try { await c.OpenAsync(ct); return c; } catch { await c.DisposeAsync(); throw; }
    }

    public async Task<string> InstanceNameAsync(string connRef, CancellationToken ct) => (await _resolver.ResolveAsync(connRef, null, ct))?.Name ?? connRef;

    // The database list of an instance, kept 30 s: every ZnodeUpgrade, Post Migration and Script Jobs page asks for it, and listing with
    // HAS_DBACCESS wakes every database (auto-closed ones too), which takes seconds on a large or idle server. A finished restore clears it.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, List<string> List)> DbListCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DbListFor = TimeSpan.FromSeconds(30);
    public static void ForgetDatabaseLists() => DbListCache.Clear();

    public async Task<List<string>> DatabasesAsync(string? connRef, CancellationToken ct)
    {
        if (!IsValidRef(connRef)) throw new ZupException("Choose one of the added database instances.");
        if (DbListCache.TryGetValue(connRef!, out var hit) && DateTime.UtcNow - hit.At < DbListFor) return hit.List.ToList();
        var fresh = await ReadDatabasesAsync(connRef!, ct);
        DbListCache[connRef!] = (DateTime.UtcNow, fresh);
        return fresh.ToList();
    }

    private async Task<List<string>> ReadDatabasesAsync(string connRef, CancellationToken ct)
    {
        var e = await _resolver.ResolveAsync(connRef, null, ct) ?? throw new ZupException("That instance is not available any more.");
        var b = new SqlConnectionStringBuilder(e.Connection.ConnectionString) { ApplicationName = ZupText.AppName };
        await using var c = new SqlConnection(b.ConnectionString); await c.OpenAsync(ct);
        var list = new List<string>();
        // Azure SQL Database connected to a user database sees only that database; elsewhere every online user database the login may open
        await using var cmd = new SqlCommand("IF CAST(SERVERPROPERTY('EngineEdition') AS int) = 5 AND DB_NAME() <> N'master' SELECT DB_NAME() ELSE SELECT name FROM sys.databases WHERE state = 0 AND database_id > 4 AND HAS_DBACCESS(name) = 1 ORDER BY name", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
        return list;
    }

    // ------------------------------------------------------------------ shared script library

    private async Task<List<ZupScript>> LibraryAsync(CancellationToken ct) =>
        await _db.ZupScripts.AsNoTracking().Where(s => !s.IsArchived && s.ProjectId == null).OrderBy(s => s.Seq).ThenBy(s => s.Id).ToListAsync(ct);

    /// <summary>What lists need from a revision. Never the script text: the library can hold many large files.</summary>
    public sealed record RevMeta(int Id, int ScriptId, int RevisionNo, string Sha256, string Validation, string? DetectedFrom, string? DetectedTo, int SizeBytes);

    private async Task<Dictionary<int, RevMeta>> CurrentRevisionsAsync(IEnumerable<ZupScript> scripts, CancellationToken ct)
    {
        var ids = scripts.Select(s => s.CurrentRevisionId).ToList();
        return await _db.ZupRevisions.AsNoTracking().Where(r => ids.Contains(r.Id))
            .Select(r => new RevMeta(r.Id, r.ScriptId, r.RevisionNo, r.Sha256, r.Validation, r.DetectedFrom, r.DetectedTo, r.SizeBytes)).ToDictionaryAsync(r => r.ScriptId, ct);
    }

    private async Task<Dictionary<int, string>> ContentsAsync(IEnumerable<int> revisionIds, CancellationToken ct)
    {
        var ids = revisionIds.Distinct().ToList();
        return ids.Count == 0 ? new() : await _db.ZupRevisions.AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Content, ct);
    }

    internal static LibItem Item(ZupScript s, RevMeta? r) => new(s.Id, s.FileName, s.Seq, s.Enabled, ZupVersion.Known(s.FromVersion), ZupVersion.Known(s.ToVersion), r?.Validation ?? "Blocked");

    public async Task<List<object>> ScriptListAsync(CancellationToken ct)
    {
        var lib = await LibraryAsync(ct); var revs = await CurrentRevisionsAsync(lib, ct);
        return lib.Select((s, i) => (object)new
        {
            s.Id, order = i + 1, s.FileName, s.Enabled, s.FromVersion, s.ToVersion, s.VersionsManual, s.Notes, s.RevisionCount,
            revisionNo = revs.GetValueOrDefault(s.Id)?.RevisionNo, revisionId = s.CurrentRevisionId, sha = revs.GetValueOrDefault(s.Id)?.Sha256,
            validation = revs.GetValueOrDefault(s.Id)?.Validation, detectedFrom = revs.GetValueOrDefault(s.Id)?.DetectedFrom, detectedTo = revs.GetValueOrDefault(s.Id)?.DetectedTo,
            modifiedBy = s.ModifiedBy ?? s.CreatedBy, modifiedUtc = s.ModifiedUtc ?? s.CreatedUtc
        }).ToList();
    }

    /// <summary>
    /// The shared library as a zip to hand to someone else: each current script under its own file name, prefixed with its step
    /// ("001_", "002_"...) so the run order survives, plus a README listing order, versions, revision and SHA-256.
    /// <paramref name="ids"/> limits it to some scripts; null or empty means the whole library (disabled scripts included and marked).
    /// </summary>
    public async Task<(byte[] Zip, int Count)> LibraryZipAsync(IReadOnlyCollection<int>? ids, string? user, CancellationToken ct)
    {
        var lib = await LibraryAsync(ct);
        var picked = lib.Select((s, i) => (S: s, Step: i + 1)).Where(x => ids is null || ids.Count == 0 || ids.Contains(x.S.Id)).ToList();
        if (picked.Count == 0) throw new ZupException(lib.Count == 0 ? "The library has no scripts yet." : "None of the chosen scripts is in the library.");
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            async Task Add(string name, string text) { await using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(true)); await w.WriteAsync(text); }
            var readme = new StringBuilder()
                .AppendLine("ZnodeUpgrade 9x -> 10x: upgrade scripts")
                .AppendLine($"Exported {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC by {user ?? "?"}. {picked.Count} of {lib.Count} library script(s).")
                .AppendLine("Run them in the step order below (the number in front of each file name). To load them into another VishAi,")
                .AppendLine("upload the files under ZnodeUpgrade > Manage Upgrade Scripts, then check the order there.")
                .AppendLine()
                .AppendLine("Step  File  |  From -> To  |  Enabled  |  Revision  |  SHA-256");
            var width = Math.Max(3, lib.Count.ToString().Length);
            foreach (var (s, step) in picked)
            {
                // one script at a time: the library can hold many large files
                var r = await _db.ZupRevisions.AsNoTracking().Where(x => x.Id == s.CurrentRevisionId).Select(x => new { x.RevisionNo, x.Sha256, x.Content }).FirstOrDefaultAsync(ct);
                if (r is null) continue;
                await Add($"{step.ToString().PadLeft(width, '0')}_{s.FileName}", r.Content);
                readme.AppendLine($"{step,4}  {s.FileName}  |  {s.FromVersion ?? "?"} -> {s.ToVersion ?? "?"}  |  {(s.Enabled ? "yes" : "NO (disabled)")}  |  r{r.RevisionNo}  |  {r.Sha256}");
            }
            await Add("README.txt", readme.ToString());
        }
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeScripts", null, true, 0, $"Downloaded {picked.Count} upgrade script(s) from the shared library as a zip");
        return (ms.ToArray(), picked.Count);
    }

    /// <summary>One revision with its batches and what each does (objects, temporary tables, version writes), for View/Edit and exclusions.</summary>
    public async Task<object?> RevisionDtoAsync(int revisionId, CancellationToken ct)
    {
        var r = await _db.ZupRevisions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == revisionId, ct);
        if (r is null) return null;
        var s = await _db.ZupScripts.AsNoTracking().FirstAsync(x => x.Id == r.ScriptId, ct);
        var a = BatchSplitter.Split(r.Content); var f = ZupFacts.Of(a);
        var revisions = await _db.ZupRevisions.AsNoTracking().Where(x => x.ScriptId == r.ScriptId).OrderByDescending(x => x.RevisionNo)
            .Select(x => new { x.Id, x.RevisionNo, x.Sha256, x.Comment, x.CreatedBy, x.CreatedUtc, x.Validation }).ToListAsync(ct);
        return new
        {
            scriptId = s.Id, projectId = s.ProjectId, s.FileName, s.FromVersion, s.ToVersion, s.Enabled, s.VersionsManual, currentRevisionId = s.CurrentRevisionId,
            revision = new { r.Id, r.RevisionNo, r.Sha256, r.Comment, r.CreatedBy, r.CreatedUtc, r.Validation, r.DetectedFrom, r.DetectedTo },
            r.Content, problems = a.Problems, compared = f.Compared,
            batches = f.Batches.Where(b => !b.Empty).Select(b => new { b.Index, b.StartLine, b.Repeat, b.Creates, temp = b.TempCreated, b.WritesVersion, b.Preview }),
            revisions
        };
    }

    private static ZupRevision NewRevision(int scriptId, int no, string content, int size, string? comment, string? user)
    {
        var a = BatchSplitter.Split(content); var f = ZupFacts.Of(a);
        a.UseTargets = f.Batches.SelectMany(b => b.UseTargets).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new ZupRevision
        {
            ScriptId = scriptId, RevisionNo = no, Content = content, Sha256 = ZupText.Sha256(content), SizeBytes = size, DetectedFrom = f.From, DetectedTo = f.To,
            AnalysisJson = new ScriptAnalysis { Problems = a.Problems, Variables = a.Variables, UseTargets = a.UseTargets, Batches = a.Batches.Select(b => b with { Text = "" }).ToList() }.ToJson(), Validation = a.Validation, Comment = comment, CreatedBy = user, CreatedUtc = DateTime.UtcNow
        };
    }

    public async Task<object> UploadAsync(IEnumerable<ZupUpload> files, string? user, CancellationToken ct, int? projectId = null)
    {
        var added = new List<object>(); var skipped = new List<object>();
        // inside one upload the files are appended in natural name order; the user sets the real order afterwards
        foreach (var f in files.Take(200).OrderBy(f => f.Name ?? "", NaturalComparer.Instance))
        {
            var name = Path.GetFileName((f.Name ?? "").Replace('\\', '/')).Trim();
            if (name.Length == 0 || name.Length > 255 || !name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) { skipped.Add(new { name = f.Name, reason = "Only .sql files are accepted." }); continue; }
            byte[] bytes;
            try { bytes = Convert.FromBase64String(f.Base64 ?? ""); } catch (FormatException) { skipped.Add(new { name, reason = "The file could not be read." }); continue; }
            if (bytes.Length == 0 || bytes.Length > _opt.Value.MaxFileBytes) { skipped.Add(new { name, reason = bytes.Length == 0 ? "The file is empty." : $"Larger than {_opt.Value.MaxFileBytes / 1024 / 1024} MB." }); continue; }
            var content = ScriptInspector.Decode(bytes);
            var sha = ZupText.Sha256(content);
            var existing = await _db.ZupScripts.FirstOrDefaultAsync(s => s.FileName == name && !s.IsArchived && s.ProjectId == projectId, ct);
            if (existing is not null)
            {
                var cur = await _db.ZupRevisions.AsNoTracking().FirstAsync(r => r.Id == existing.CurrentRevisionId, ct);
                if (cur.Sha256 == sha) { skipped.Add(new { name, reason = "Already in the library with the same content." }); continue; }
                if (!f.Replace) { skipped.Add(new { name, reason = "A file with this name is already in the library; it was not replaced." }); continue; }
                var (rev, kept) = await ReplaceAsync(existing, content, bytes.Length, user, ct);
                added.Add(new { id = existing.Id, name, revision = rev.RevisionNo, validation = rev.Validation, replaced = true,
                    note = "Replaced (its place in the order is kept)." + (kept ? " The previous text stays only in the history of the upgrade runs that used it." : "") });
                continue;
            }
            var s = new ZupScript { FileName = name, Seq = (await _db.ZupScripts.Where(x => !x.IsArchived && x.ProjectId == projectId).MaxAsync(x => (int?)x.Seq, ct) ?? 0) + 1, ProjectId = projectId, CreatedBy = user, CreatedUtc = DateTime.UtcNow };
            _db.ZupScripts.Add(s); await _db.SaveChangesAsync(ct);
            var r1 = await AddRevisionAsync(s, content, bytes.Length, "Uploaded", user, ct);
            if (projectId is null) await PlaceByVersionAsync(s, ct);   // post-migration scripts keep the order they were uploaded in
            added.Add(new { id = s.Id, name, revision = 1, validation = r1.Validation, from = s.FromVersion, to = s.ToVersion });
        }
        if (added.Count > 0) await _audit.WriteAsync(user, null, null, "ZnodeUpgradeScripts", null, true, 0, $"Uploaded {added.Count} upgrade file(s) to the shared library");
        return new { added, skipped };
    }

    /// <summary>
    /// Replaces a library file with a newly uploaded one of the same name. The library keeps one text: earlier texts are deleted, except a text
    /// an upgrade run used, which stays (hidden from the library) so that run's history and report still show exactly what ran.
    /// </summary>
    private async Task<(ZupRevision Rev, bool KeptForHistory)> ReplaceAsync(ZupScript s, string content, int size, string? user, CancellationToken ct)
    {
        var used = (await _db.ZupRunSteps.Where(x => x.ScriptId == s.Id).Select(x => x.RevisionId).ToListAsync(ct))
            .Concat(await _db.ZupIssues.Where(x => x.ScriptId == s.Id).Select(x => x.RevisionId).ToListAsync(ct)).ToHashSet();
        var cur = await _db.ZupRevisions.FirstAsync(r => r.Id == s.CurrentRevisionId, ct);
        ZupRevision rev;
        if (used.Contains(cur.Id)) rev = await AddRevisionAsync(s, content, size, "Replaced by upload", user, ct);
        else
        {
            var fresh = NewRevision(s.Id, cur.RevisionNo, content, size, "Replaced by upload", user);
            cur.Content = fresh.Content; cur.Sha256 = fresh.Sha256; cur.SizeBytes = fresh.SizeBytes; cur.DetectedFrom = fresh.DetectedFrom; cur.DetectedTo = fresh.DetectedTo;
            cur.AnalysisJson = fresh.AnalysisJson; cur.Validation = fresh.Validation; cur.Comment = fresh.Comment; cur.CreatedBy = user; cur.CreatedUtc = DateTime.UtcNow;
            rev = cur;
        }
        var others = await _db.ZupRevisions.Where(r => r.ScriptId == s.Id && r.Id != rev.Id).ToListAsync(ct);
        _db.ZupRevisions.RemoveRange(others.Where(r => !used.Contains(r.Id)));
        await _db.SaveChangesAsync(ct);
        s.RevisionCount = await _db.ZupRevisions.CountAsync(r => r.ScriptId == s.Id, ct);
        if (!s.VersionsManual) { s.FromVersion = ZupVersion.Known(rev.DetectedFrom); s.ToVersion = ZupVersion.Known(rev.DetectedTo); }
        s.ModifiedBy = user; s.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeScripts", null, true, 0, $"Replaced upgrade script {s.FileName} by upload (sha {rev.Sha256[..12]})");
        return (rev, used.Count > 0);
    }

    private async Task<ZupRevision> AddRevisionAsync(ZupScript s, string content, int size, string? comment, string? user, CancellationToken ct)
    {
        var no = (await _db.ZupRevisions.Where(r => r.ScriptId == s.Id).MaxAsync(r => (int?)r.RevisionNo, ct) ?? 0) + 1;
        var rev = NewRevision(s.Id, no, content, size, comment, user);
        _db.ZupRevisions.Add(rev); await _db.SaveChangesAsync(ct);
        s.CurrentRevisionId = rev.Id; s.RevisionCount = no;
        if (!s.VersionsManual) { s.FromVersion = ZupVersion.Known(rev.DetectedFrom); s.ToVersion = ZupVersion.Known(rev.DetectedTo); }
        if (no > 1) { s.ModifiedBy = user; s.ModifiedUtc = DateTime.UtcNow; }
        await _db.SaveChangesAsync(ct);
        return rev;
    }

    /// <summary>Edit = a new revision. Runs keep the revision they were created with until the user attaches another one to a retry.</summary>
    public async Task<object> SaveRevisionAsync(int scriptId, ZupRevisionBody b, string? user, CancellationToken ct)
    {
        var s = await _db.ZupScripts.FirstOrDefaultAsync(x => x.Id == scriptId && !x.IsArchived, ct) ?? throw new ZupException("Script not found.");
        var content = (b.Content ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (string.IsNullOrWhiteSpace(content)) throw new ZupException("The script is empty.");
        if (Encoding.UTF8.GetByteCount(content) > _opt.Value.MaxFileBytes) throw new ZupException("The script is too large.");
        var cur = await _db.ZupRevisions.AsNoTracking().FirstAsync(r => r.Id == s.CurrentRevisionId, ct);
        if (cur.Sha256 == ZupText.Sha256(content)) throw new ZupException("Nothing changed: the text is the same as revision " + cur.RevisionNo + ".");
        var rev = await AddRevisionAsync(s, content, Encoding.UTF8.GetByteCount(content), string.IsNullOrWhiteSpace(b.Comment) ? null : b.Comment.Trim()[..Math.Min(500, b.Comment.Trim().Length)], user, ct);
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeScripts", null, true, 0, $"Saved revision {rev.RevisionNo} of upgrade script {s.FileName} (sha {rev.Sha256[..12]})");
        return new { id = rev.Id, rev.RevisionNo, rev.Sha256, rev.Validation, s.FromVersion, s.ToVersion };
    }

    public async Task UpdateSettingsAsync(int id, ZupScriptSettings b, string? user, CancellationToken ct)
    {
        var s = await _db.ZupScripts.FirstOrDefaultAsync(x => x.Id == id && !x.IsArchived, ct) ?? throw new ZupException("Script not found.");
        if (b.Enabled is bool en) s.Enabled = en;
        if (b.UseDetected == true)
        {
            var r = await _db.ZupRevisions.AsNoTracking().FirstAsync(x => x.Id == s.CurrentRevisionId, ct);
            s.VersionsManual = false; s.FromVersion = ZupVersion.Known(r.DetectedFrom); s.ToVersion = ZupVersion.Known(r.DetectedTo);
        }
        else if (b.FromVersion is not null || b.ToVersion is not null)
        {
            s.VersionsManual = true; s.FromVersion = Clean(b.FromVersion, 200); s.ToVersion = Clean(b.ToVersion, 200);
        }
        if (b.Notes is not null) s.Notes = Clean(b.Notes, 1000);
        s.ModifiedBy = user; s.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A new file goes right after the last library file whose target version sorts before its own (numbers compared as numbers), so uploads
    /// land in version order. Files already in the library keep their order; a file without a detected target version goes to the end.
    /// </summary>
    private async Task PlaceByVersionAsync(ZupScript s, CancellationToken ct)
    {
        if (s.ToVersion is null) return;
        var lib = await _db.ZupScripts.Where(x => !x.IsArchived && x.ProjectId == null && x.Id != s.Id).OrderBy(x => x.Seq).ThenBy(x => x.Id).ToListAsync(ct);
        var after = lib.FindLastIndex(x => x.ToVersion is not null && NaturalComparer.Instance.Compare(x.ToVersion, s.ToVersion) <= 0);
        if (after == lib.Count - 1) return;                       // already last
        lib.Insert(after + 1, s);
        for (var i = 0; i < lib.Count; i++) lib[i].Seq = i + 1;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Suggested order: by target version (numbers compared as numbers); files without one keep their relative place at the end.</summary>
    public static List<ZupScript> ByVersion(IEnumerable<ZupScript> lib) =>
        lib.Select((s, i) => (s, i)).OrderBy(x => x.s.ToVersion is null ? 1 : 0).ThenBy(x => x.s.ToVersion ?? "", NaturalComparer.Instance).ThenBy(x => x.i).Select(x => x.s).ToList();

    public async Task ArrangeByVersionAsync(string? user, CancellationToken ct)
    {
        var lib = ByVersion(await _db.ZupScripts.Where(s => !s.IsArchived && s.ProjectId == null).OrderBy(s => s.Seq).ThenBy(s => s.Id).ToListAsync(ct));
        for (var i = 0; i < lib.Count; i++) lib[i].Seq = i + 1;
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeScripts", null, true, 0, "Arranged the upgrade script library by target version");
    }

    public async Task OrderAsync(int[] ids, string? user, CancellationToken ct, int? projectId = null)
    {
        var lib = await _db.ZupScripts.Where(s => !s.IsArchived && s.ProjectId == projectId).ToListAsync(ct);
        if (ids.Length != lib.Count || ids.Distinct().Count() != ids.Length || ids.Any(i => lib.All(s => s.Id != i))) throw new ZupException("The order must list every library script once. Reload the page and try again.");
        for (var i = 0; i < ids.Length; i++) lib.First(s => s.Id == ids[i]).Seq = i + 1;
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeScripts", null, true, 0, "Changed the execution order of the upgrade script library");
    }

    public async Task<bool> ArchiveAsync(int id, string? user, CancellationToken ct)
    {
        var s = await _db.ZupScripts.FirstOrDefaultAsync(x => x.Id == id && !x.IsArchived, ct);
        if (s is null) return false;
        s.IsArchived = true; s.ModifiedBy = user; s.ModifiedUtc = DateTime.UtcNow;   // revisions stay: history points at them
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "ZnodeUpgradeScripts", null, true, 0, $"Removed upgrade script {s.FileName} from the library (its revisions are kept for history)");
        return true;
    }

    private static string? Clean(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length > max ? s.Trim()[..max] : s.Trim();

    /// <summary>The post-migration scripts of a project, in their order.</summary>
    public async Task<List<ZupScript>> ProjectScriptsAsync(int projectId, CancellationToken ct) =>
        await _db.ZupScripts.AsNoTracking().Where(s => !s.IsArchived && s.ProjectId == projectId).OrderBy(s => s.Seq).ThenBy(s => s.Id).ToListAsync(ct);

    public async Task<List<object>> ProjectScriptListAsync(int projectId, CancellationToken ct)
    {
        var list = await ProjectScriptsAsync(projectId, ct); var revs = await CurrentRevisionsAsync(list, ct);
        return list.Select((s, i) => (object)new
        {
            s.Id, order = i + 1, s.FileName, s.Enabled, s.Notes, revisionNo = revs.GetValueOrDefault(s.Id)?.RevisionNo, revisionId = s.CurrentRevisionId,
            validation = revs.GetValueOrDefault(s.Id)?.Validation, sizeBytes = revs.GetValueOrDefault(s.Id)?.SizeBytes, modifiedBy = s.ModifiedBy ?? s.CreatedBy, modifiedUtc = s.ModifiedUtc ?? s.CreatedUtc
        }).ToList();
    }

    /// <summary>Stops a project request from touching a script of the shared library or of another project.</summary>
    public async Task EnsureProjectScriptAsync(int projectId, int scriptId, CancellationToken ct)
    {
        if (!await _db.ZupScripts.AnyAsync(s => s.Id == scriptId && s.ProjectId == projectId && !s.IsArchived, ct)) throw new ZupException("That script does not belong to this project.");
    }

    // ------------------------------------------------------------------ check version + proposal

    /// <summary>Finished steps of earlier runs (newest first): the measured duration and size of each script, for time estimates.</summary>
    public async Task<List<StepSample>> HistoryAsync(CancellationToken ct) =>
        await (from st in _db.ZupRunSteps.AsNoTracking() join r in _db.ZupRevisions.AsNoTracking() on st.RevisionId equals r.Id
               where st.Status == "Completed" && st.DurationMs != null && st.BatchesDone > 0
               orderby st.FinishedUtc descending
               select new StepSample(st.ScriptId, (long)st.DurationMs!, r.SizeBytes)).Take(2000).ToListAsync(ct);

    /// <summary>Size, last full backup and other connections of the target. Each fact is read on its own; one that cannot be read stays null.</summary>
    private static async Task<DbFacts> FactsAsync(SqlConnection c, CancellationToken ct)
    {
        async Task<object?> One(string sql) { try { await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 15 }; var v = await cmd.ExecuteScalarAsync(ct); return v is DBNull ? null : v; } catch (SqlException) { return "error"; } }
        var size = await One("SELECT SUM(CAST(size AS bigint)) * 8 / 1024 FROM sys.database_files");
        var azure = await One("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)") is int e && e == 5;
        var backup = azure ? null : await One("SELECT DATEDIFF(MINUTE, MAX(backup_finish_date), GETDATE()) FROM msdb.dbo.backupset WHERE database_name = DB_NAME() AND type = 'D'");
        // differential and log backups after that full count too: with them the database restores to the minute before the upgrade
        var diff = azure || backup is not int ? null : await One("SELECT DATEDIFF(MINUTE, MAX(backup_finish_date), GETDATE()) FROM msdb.dbo.backupset WHERE database_name = DB_NAME() AND type = 'I'");
        var log = azure || backup is not int ? null : await One("SELECT DATEDIFF(MINUTE, MAX(backup_finish_date), GETDATE()) FROM msdb.dbo.backupset WHERE database_name = DB_NAME() AND type = 'L'");
        var sessions = await One("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE database_id = DB_ID() AND is_user_process = 1 AND session_id <> @@SPID AND ISNULL(program_name, '') NOT LIKE 'VishAi%'");
        return new DbFacts(size is long l ? l : null, azure, backup is int m ? m : null, !Equals(backup, "error"), sessions is int n ? n : null,
            diff is int di ? di : null, log is int lg ? lg : null);
    }

    public async Task<object> CheckAsync(string? connRef, string? database, CancellationToken ct, bool canManage = true, int? projectId = null)
    {
        await SweepAsync(ct);
        await using var c = await OpenAsync(connRef, database, ct);
        var fp = await ZupExecutor.FingerprintAsync(c, ct);
        var key = ZupExecutor.KeyOf(fp);
        ZupVersionInfo? v = null; string? versionError = null;
        try { v = await ZupVersion.ReadAsync(c, ct); } catch (ZupException ex) { versionError = ex.Message; }

        var lib = await LibraryAsync(ct); var revs = await CurrentRevisionsAsync(lib, ct);
        var items = lib.Select(s => Item(s, revs.GetValueOrDefault(s.Id))).ToList();
        var proposal = ZupApplicability.Propose(v?.VersionName, items);
        // runs of this database that completed a script with the same text
        var doneHere = await (from st in _db.ZupRunSteps.AsNoTracking() join r in _db.ZupRuns.AsNoTracking() on st.RunId equals r.Id
                              where r.TargetKey == key && st.Status == "Completed" select new { st.ScriptId, st.Sha256, r.Id, st.FinishedUtc }).ToListAsync(ct);
        var active = await _db.ZupRuns.AsNoTracking().Where(r => r.TargetKey == key && r.HoldsLock).Select(r => (long?)r.Id).FirstOrDefaultAsync(ct);
        var stoppedRun = active is null ? await _db.ZupRuns.AsNoTracking().Where(r => r.TargetKey == key).OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct) : null;
        if (stoppedRun is not null && stoppedRun.Status != "Stopped") stoppedRun = null;
        var resumeInfo = stoppedRun is null ? null : await ResumeInfoAsync(stoppedRun, ct);
        var est = ZupEstimate.For(lib.Select(s => (s.Id, revs.GetValueOrDefault(s.Id)?.SizeBytes ?? 0)), await HistoryAsync(ct));
        var facts = await FactsAsync(c, ct);
        var proposed = proposal.Rows.Where(r => r.Checked).Select(r => est[r.Id]).ToList();
        var proposedMs = proposed.Count > 0 && proposed.All(e => e.Ms is not null) ? proposed.Sum(e => e.Ms!.Value) : (long?)null;
        var outOfOrder = !ByVersion(lib).Select(x => x.Id).SequenceEqual(lib.Select(x => x.Id));
        var post = projectId is int pid ? await ProjectScriptsAsync(pid, ct) : new List<ZupScript>();
        var postRevs = await CurrentRevisionsAsync(post, ct);
        var postEst = ZupEstimate.For(post.Select(s => (s.Id, postRevs.GetValueOrDefault(s.Id)?.SizeBytes ?? 0)), await HistoryAsync(ct));
        var plan = projectId is int pp ? await _db.ZupProjects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == pp, ct) : null;
        var savedPlan = ZupProjectPlan.Parse(plan?.PlanJson);
        return new
        {
            post = post.Select((s, i) => new { s.Id, order = i + 1, s.FileName, s.Enabled, revisionNo = postRevs.GetValueOrDefault(s.Id)?.RevisionNo, validation = postRevs.GetValueOrDefault(s.Id)?.Validation,
                estimateMs = postEst[s.Id].Ms, estimateSource = postEst[s.Id].Source }),
            plan = savedPlan is null ? null : new
            {
                savedPlan.Selected, savedPlan.Skipped, savedPlan.Post, savedBy = plan!.PlanSavedBy, savedUtc = plan.PlanSavedUtc,
                // exclusions only stay when the script still has the revision they were made on (batch numbers may differ in another text)
                exclusions = savedPlan.Exclusions.Where(e => revs.TryGetValue(e.Key, out var r) && r.Id == e.Value.RevisionId).ToDictionary(e => e.Key, e => new { e.Value.Batches, e.Value.Reason }),
                warnings = ZupProjectPlan.Warnings(savedPlan, lib.Select(x => (x.Id, x.FileName, x.Enabled, revs.GetValueOrDefault(x.Id)?.Id)).ToList(), post.Select(x => x.Id).ToHashSet())
            },
            facts = new { facts.SizeMb, facts.Azure, facts.LastFullBackupMinutesAgo, facts.LastDiffBackupMinutesAgo, facts.LastLogBackupMinutesAgo, facts.OtherSessions },
            advice = ZupAdvice.For(facts, proposedMs, outOfOrder, canManage).Select(a => new { level = a.Level, text = a.Text }),
            instance = await InstanceNameAsync(connRef!, ct), database = database!.Trim(), server = fp.Split('|')[0],
            query = v?.Query, orderedBy = v?.OrderedBy, version = v is null ? null : new { versionName = v.VersionName, descriptions = v.Descriptions }, versionError,
            proposal = new { proposal.Determined, proposal.Message, proposal.StartId },
            scripts = proposal.Rows.Select(row =>
            {
                var s = lib.First(x => x.Id == row.Id); var r = revs.GetValueOrDefault(s.Id);
                var ran = doneHere.Where(d => d.ScriptId == s.Id && d.Sha256 == r?.Sha256).OrderByDescending(d => d.FinishedUtc).FirstOrDefault();
                return new { row.Id, row.Order, row.Selectable, row.Checked, row.Status, s.FileName, s.FromVersion, s.ToVersion, revisionNo = r?.RevisionNo, revisionId = r?.Id, validation = r?.Validation, ranInRun = ran?.Id,
                    estimateMs = est[s.Id].Ms, estimateSource = est[s.Id].Source };
            }),
            activeRunId = active,
            // the latest run of this database was stopped with work left: offer to continue it instead of starting over from Step 1
            stoppedRun = stoppedRun is null || resumeInfo is null || !resumeInfo.Can ? null
                : new { id = stoppedRun.Id, nextSeq = resumeInfo.NextSeq, left = resumeInfo.Left, total = stoppedRun.TotalSteps, completed = stoppedRun.CompletedSteps, stoppedRun.FinishedUtc, stoppedRun.CreatedBy, resumeInfo.NeedsDecision }
        };
    }

    // ------------------------------------------------------------------ runs

    private async Task<(ZupVersionInfo Version, string Fingerprint, List<ZupScript> Lib, Dictionary<int, RevMeta> Revs, Proposal Proposal, (List<string> Errors, List<string> Warnings) Check, List<ZupScript> Post)>
        PrepareAsync(ZupRunBody b, CancellationToken ct)
    {
        await using var c = await OpenAsync(b.Ref, b.Database, ct);
        var fp = await ZupExecutor.FingerprintAsync(c, ct);
        var v = await ZupVersion.ReadAsync(c, ct);   // no run without the original version
        var lib = await LibraryAsync(ct); var revs = await CurrentRevisionsAsync(lib, ct);
        var items = lib.Select(s => Item(s, revs.GetValueOrDefault(s.Id))).ToList();
        var proposal = ZupApplicability.Propose(v.VersionName, items);
        var sel = new ZupApplicability.Selection(b.Selected ?? Array.Empty<int>(),
            (b.Skipped ?? Array.Empty<ZupSkip>()).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Reason ?? ""),
            (b.Exclusions ?? Array.Empty<ZupExclude>()).Where(x => x.Batches is { Length: > 0 }).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => new ZupApplicability.Exclusion(g.First().Batches!.Distinct().ToArray(), g.First().Reason)));
        // only scripts with exclusions are read in full (their batches are checked)
        var texts = await ContentsAsync(sel.Exclusions.Keys.Where(revs.ContainsKey).Select(id => revs[id].Id), ct);
        // post-migration scripts: of this project, enabled, runnable; a run may consist of them alone (for example an Azure SQL cleanup)
        var postIds = (b.Post ?? Array.Empty<int>()).Distinct().ToList();
        var post = postIds.Count == 0 ? new List<ZupScript>() : b.ProjectId is int pid
            ? (await ProjectScriptsAsync(pid, ct)).Where(x => postIds.Contains(x.Id)).ToList() : throw new ZupException("Post-migration scripts belong to a project: choose the project first.");
        foreach (var (k, r) in await CurrentRevisionsAsync(post, ct)) revs[k] = r;
        var postErrors = new List<string>();
        if (post.Count != postIds.Count) postErrors.Add("A selected post-migration script is not part of this project any more. Check the version again.");
        foreach (var x in post.Where(x => !x.Enabled || revs.GetValueOrDefault(x.Id)?.Validation == "Blocked")) postErrors.Add($"Post-migration script {x.FileName} cannot run: {(x.Enabled ? "open it to see why it is blocked" : "it is disabled")}.");
        var onlyPost = sel.Selected.Count == 0 && sel.Skipped.Count == 0 && post.Count > 0;
        (List<string> Errors, List<string> Warnings) check = onlyPost ? (new List<string>(), new List<string>()) : ZupApplicability.Validate(proposal, items, v.VersionName, sel, id =>
        {
            if (!revs.TryGetValue(id, out var r) || !texts.TryGetValue(r.Id, out var text)) return null;
            var a = BatchSplitter.Split(text); return (ZupFacts.Of(a), a);
        });
        check.Errors.AddRange(postErrors);
        if (b.ExpectedVersion is not null && !string.Equals(b.ExpectedVersion.Trim(), v.VersionName ?? "", StringComparison.OrdinalIgnoreCase))
            check.Errors.Insert(0, $"The database version changed since you checked it (now {ZupVersion.Show(v.VersionName)}). Check the version again.");
        return (v, fp, lib, revs, proposal, check, post);
    }

    public async Task<object> ValidateAsync(ZupRunBody b, CancellationToken ct)
    {
        var p = await PrepareAsync(b, ct);
        return new { ok = p.Check.Errors.Count == 0, errors = p.Check.Errors, warnings = p.Check.Warnings };
    }

    public async Task<(long? Id, List<string> Errors, List<string> Warnings)> CreateRunAsync(ZupRunBody b, string? user, CancellationToken ct)
    {
        await SweepAsync(ct);
        var p = await PrepareAsync(b, ct);
        if (p.Check.Errors.Count > 0) return (null, p.Check.Errors, p.Check.Warnings);
        var key = ZupExecutor.KeyOf(p.Fingerprint);
        var holder = await _db.ZupRuns.AsNoTracking().Where(r => r.TargetKey == key && r.HoldsLock).Select(r => (long?)r.Id).FirstOrDefaultAsync(ct);
        if (holder is not null) return (null, new() { $"Run #{holder} is still open on this database (queued, running or waiting for a decision). Finish or stop it first." }, new());

        var selected = (b.Selected ?? Array.Empty<int>()).ToHashSet();
        var skipped = (b.Skipped ?? Array.Empty<ZupSkip>()).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Reason!.Trim());
        var excl = (b.Exclusions ?? Array.Empty<ZupExclude>()).Where(x => x.Batches is { Length: > 0 }).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        var chosen = p.Lib.Where(s => selected.Contains(s.Id) || skipped.ContainsKey(s.Id)).Concat(p.Post).ToList();
        var run = new ZupRun
        {
            ConnRef = b.Ref!, InstanceName = await InstanceNameAsync(b.Ref!, ct), DatabaseName = b.Database!.Trim(), TargetKey = key, TargetFingerprint = p.Fingerprint,
            ProjectId = b.ProjectId, Stage = string.IsNullOrWhiteSpace(b.Stage) ? null : b.Stage.Trim(),
            StartVersion = p.Version.VersionName, StartDescription = ZupText.Clip(p.Version.Descriptions, 1990), Status = "Queued", HoldsLock = true,
            TotalSteps = chosen.Count, CreatedBy = user, CreatedUtc = DateTime.UtcNow
        };
        _db.ZupRuns.Add(run);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { _db.Entry(run).State = EntityState.Detached; return (null, new() { "Another run was started on this database at the same moment. Only one run per database is allowed." }, new()); }

        var texts = await ContentsAsync(chosen.Where(s => excl.ContainsKey(s.Id)).Select(s => p.Revs[s.Id].Id), ct);
        var seq = 0; var steps = new List<(ZupRunStep Step, RevMeta Rev)>();
        foreach (var s in chosen)
        {
            var r = p.Revs[s.Id];
            var st = new ZupRunStep
            {
                RunId = run.Id, Seq = ++seq, ScriptId = s.Id, RevisionId = r.Id, RevisionNo = r.RevisionNo, FileName = s.FileName, Sha256 = r.Sha256, FromVersion = ZupVersion.Known(s.FromVersion), ToVersion = ZupVersion.Known(s.ToVersion),
                Status = skipped.ContainsKey(s.Id) ? "Skipped" : "Pending", Note = skipped.GetValueOrDefault(s.Id)   // BatchesTotal is set when the step runs
            };
            if (excl.TryGetValue(s.Id, out var ex)) { st.ExcludedBatches = string.Join(",", ex.Batches!.Distinct().OrderBy(x => x)); st.ExclusionReason = ex.Reason!.Trim(); }
            _db.ZupRunSteps.Add(st); steps.Add((st, r));
        }
        await _db.SaveChangesAsync(ct);
        foreach (var (st, r) in steps)
        {
            if (st.Status == "Skipped")
                _db.ZupIssues.Add(Issue(run, st, "SkippedScript", null, null, null, st.Note, user, "Skipped"));
            foreach (var bi in ZupExecutor.ParseBatches(st.ExcludedBatches))
                _db.ZupIssues.Add(Issue(run, st, "Excluded", bi, (texts.TryGetValue(r.Id, out var text) ? BatchSplitter.Split(text).Batches.FirstOrDefault(x => x.Index == bi)?.Text : null), null, st.ExclusionReason, user, "Skipped"));
        }
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = run.Id, Text = $"Run created by {user} on {run.InstanceName} / {run.DatabaseName}. Original version: {ZupVersion.Show(run.StartVersion)} ({ZupText.Clip(run.StartDescription, 300)}). {chosen.Count} step(s), {skipped.Count} skipped by the user." });
        foreach (var w in p.Check.Warnings) _db.ZupRunLogs.Add(new ZupRunLog { RunId = run.Id, Level = "warn", Text = "Reviewed warning: " + w });
        await EnqueueAsync(run, ct);
        await _audit.WriteAsync(user, null, run.DatabaseName, "ZnodeUpgradeStarted", null, true, 0,
            $"Run #{run.Id} on {run.InstanceName}/{run.DatabaseName} from {ZupVersion.Show(run.StartVersion)}: " + string.Join(", ", steps.Select(x => $"{x.Step.Seq}. {x.Step.FileName} r{x.Step.RevisionNo}{(x.Step.Status == "Skipped" ? " (skipped)" : "")}")));
        return (run.Id, new(), p.Check.Warnings);
    }

    private static ZupIssue Issue(ZupRun run, ZupRunStep st, string kind, int? batch, string? sql, string? error, string? reason, string? user, string resolution) => new()
    {
        RunId = run.Id, StepId = st.Id, Seq = st.Seq, ScriptId = st.ScriptId, RevisionId = st.RevisionId, RevisionNo = st.RevisionNo, FileName = st.FileName,
        Kind = kind, Batch = batch, SqlText = sql, Error = error, Reason = reason, UserName = user, Resolution = resolution, Utc = DateTime.UtcNow
    };

    /// <summary>
    /// Saves the run as Queued (with whatever else the caller changed) BEFORE handing it to Hangfire: the job only claims a run that is Queued in the
    /// database, and a worker can pick the job up within milliseconds. Enqueueing first let a retried run be seen as still Paused and left Queued forever.
    /// </summary>
    private async Task EnqueueAsync(ZupRun run, CancellationToken ct)
    {
        run.Status = "Queued"; run.CancelRequested = false; run.Error = null; run.FinishedUtc = null; run.HangfireJobId = null; run.HeartbeatUtc = DateTime.UtcNow;   // "queued since"
        await _db.SaveChangesAsync(ct);
        run.HangfireJobId = _jobs.Enqueue<ZupJob>(j => j.RunAsync(run.Id, null, CancellationToken.None));
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<(ZupRun Run, ZupRunStep? Failed)> PausedAsync(long runId, CancellationToken ct)
    {
        var run = await _db.ZupRuns.FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw new ZupException("Run not found.");
        if (run.Status != "Paused") throw new ZupException($"Run #{runId} is {run.Status}: this action needs a run that stopped on an error.");
        var failed = await _db.ZupRunSteps.Where(s => s.RunId == runId && s.Status == "Failed").OrderBy(s => s.Seq).FirstOrDefaultAsync(ct);
        return (run, failed);
    }

    private static StepState StateOf(ZupRunStep s) => new(s.FailureKind, s.StartBatch, s.FailedBatch, s.BatchesDone, s.TranOpenAtFailure, s.TranStartBatch, ZupExecutor.ParseBatches(s.ExcludedBatches), s.Atomic);

    public async Task<object> RetryPlanAsync(long runId, int? revisionId, CancellationToken ct)
    {
        var (run, step) = await PausedAsync(runId, ct);
        if (step is null) return new { resume = true, notes = new[] { "No step failed: the run stopped before a step (" + run.Error + "). Retry resumes it." } };
        var latest = await _db.ZupScripts.AsNoTracking().Where(s => s.Id == step.ScriptId).Select(s => (int?)s.CurrentRevisionId).FirstOrDefaultAsync(ct);
        // the user re-uploaded or edited the file to fix it: offer that text by default (unless it cannot run as it is)
        var latestOk = latest is int li && li != step.RevisionId && await _db.ZupRevisions.AnyAsync(r => r.Id == li && r.Validation != "Blocked", ct);
        var useId = revisionId ?? (latestOk ? latest!.Value : step.RevisionId);
        var (oldRev, newRev) = await RevisionsForRetryAsync(step, useId, ct);
        var oldA = BatchSplitter.Split(oldRev.Content); var newA = BatchSplitter.Split(newRev.Content); var newF = ZupFacts.Of(newA);
        var plan = ZupRecovery.Propose(StateOf(step), oldA, newA, newRev.Id != oldRev.Id);
        var check = plan.DefaultStart is int d ? ZupRecovery.Validate(plan, newF, newA, d, false, newRev.Id == oldRev.Id ? ZupExecutor.ParseBatches(step.ExcludedBatches) : new HashSet<int>()) : (new List<string>(), new List<string>());
        return new
        {
            resume = false, stepSeq = step.Seq, step.FileName, attachedRevision = new { oldRev.Id, oldRev.RevisionNo }, useRevision = new { newRev.Id, newRev.RevisionNo, newRev.Validation },
            latestRevisionId = latest, plan.DefaultStart, plan.MaxStart, plan.CommittedThrough, plan.PrefixChanged, plan.Notes, errors = check.Item1, warnings = check.Item2,
            batches = newF.Batches.Where(b => !b.Empty).Select(b => new { b.Index, b.StartLine, b.Preview, b.Creates, temp = b.TempCreated }),
            step.Atomic, step.NoTransaction, cannotBeAtomic = ZupAtomic.Blockers(newA),
            suggestNoTransaction = step.ErrorNumber is int en && ZupAtomic.NotInTransactionErrors.Contains(en)
        };
    }

    /// <summary>
    /// Steps of this run that have not started yet take the library's current text of their script, so a file replaced or edited while the
    /// run waited (paused, stopped) is what runs. A step that already ran a batch, has batch exclusions chosen for its old text, or whose new
    /// text is Blocked keeps its revision (logged).
    /// </summary>
    private async Task RefreshPendingStepsAsync(long runId, long? exceptStepId, CancellationToken ct)
    {
        var steps = await _db.ZupRunSteps.Where(s => s.RunId == runId && s.Status == "Pending" && s.Attempts == 0 && s.BatchesDone == 0 && s.Id != exceptStepId).ToListAsync(ct);
        if (steps.Count == 0) return;
        var ids = steps.Select(s => s.ScriptId).Distinct().ToList();
        var scripts = await _db.ZupScripts.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var revIds = scripts.Values.Select(s => s.CurrentRevisionId).ToList();
        var revs = await _db.ZupRevisions.AsNoTracking().Where(r => revIds.Contains(r.Id))
            .Select(r => new { r.Id, r.RevisionNo, r.Sha256, r.Validation }).ToDictionaryAsync(r => r.Id, ct);
        foreach (var st in steps)
        {
            if (!scripts.TryGetValue(st.ScriptId, out var s) || s.CurrentRevisionId == st.RevisionId || !revs.TryGetValue(s.CurrentRevisionId, out var r) || r.Sha256 == st.Sha256) continue;
            string text;
            if (r.Validation == "Blocked") text = $"Step {st.Seq} ({st.FileName}) keeps revision {st.RevisionNo}: the latest revision {r.RevisionNo} cannot run as it is (see its problems).";
            else if (st.ExcludedBatches is not null) text = $"Step {st.Seq} ({st.FileName}) keeps revision {st.RevisionNo} because batches {st.ExcludedBatches} were excluded for that text. Start a new run to use revision {r.RevisionNo}.";
            else
            {
                text = $"Step {st.Seq} ({st.FileName}) now uses the latest revision {r.RevisionNo} (was {st.RevisionNo}): the file was replaced or edited after the run was created.";
                st.RevisionId = r.Id; st.RevisionNo = r.RevisionNo; st.Sha256 = r.Sha256; st.FromVersion = ZupVersion.Known(s.FromVersion); st.ToVersion = ZupVersion.Known(s.ToVersion); st.BatchesTotal = 0;
            }
            _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Seq = st.Seq, Level = "warn", Text = text });
        }
    }

    private async Task<(ZupRevision Old, ZupRevision New)> RevisionsForRetryAsync(ZupRunStep step, int useId, CancellationToken ct)
    {
        var oldRev = await _db.ZupRevisions.AsNoTracking().FirstAsync(r => r.Id == step.RevisionId, ct);
        var newRev = useId == oldRev.Id ? oldRev : await _db.ZupRevisions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == useId && r.ScriptId == step.ScriptId, ct)
            ?? throw new ZupException("That revision does not belong to this script.");
        if (newRev.Validation == "Blocked") throw new ZupException($"Revision {newRev.RevisionNo} cannot run as it is (see its problems). Edit the script again.");
        return (oldRev, newRev);
    }

    public async Task<(bool Ok, List<string> Errors, List<string> Warnings)> RetryAsync(long runId, ZupRetryBody b, string? user, CancellationToken ct)
    {
        var (run, step) = await PausedAsync(runId, ct);
        if (step is null)
        {
            _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Level = "warn", Text = $"{user} resumed the run." });
            await RefreshPendingStepsAsync(runId, null, ct);
            await EnqueueAsync(run, ct);
            return (true, new(), new());
        }
        var (oldRev, newRev) = await RevisionsForRetryAsync(step, b.RevisionId ?? step.RevisionId, ct);
        var changed = newRev.Id != oldRev.Id;
        var oldA = BatchSplitter.Split(oldRev.Content); var newA = BatchSplitter.Split(newRev.Content); var newF = ZupFacts.Of(newA);
        var plan = ZupRecovery.Propose(StateOf(step), oldA, newA, changed);
        var start = b.StartBatch ?? plan.DefaultStart;
        if (start is null) return (false, new() { "Choose the batch to continue from." }, new());
        var excluded = changed ? new HashSet<int>() : ZupExecutor.ParseBatches(step.ExcludedBatches);
        var (errors, warnings) = ZupRecovery.Validate(plan, newF, newA, start.Value, b.RerunAcknowledged, excluded);
        if (errors.Count > 0) return (false, errors, warnings);

        foreach (var i in await _db.ZupIssues.Where(i => i.StepId == step.Id && i.Kind == "Failed" && i.Resolution == "Open").ToListAsync(ct)) { i.Resolution = "Retried"; i.ResolvedBy = user; i.ResolvedUtc = DateTime.UtcNow; }
        var note = $"{user} chose Retry after fix for step {step.Seq} ({step.FileName}): revision {newRev.RevisionNo}{(changed ? $" attached (was {oldRev.RevisionNo})" : "")}, " +
                   (start == plan.MaxStart ? "re-check the version only." : $"from batch {start}.");
        if (changed && step.ExcludedBatches is not null) { note += $" The exclusions of revision {oldRev.RevisionNo} (batches {step.ExcludedBatches}) no longer apply to the edited text."; step.ExcludedBatches = null; }
        if (changed) { step.RevisionId = newRev.Id; step.RevisionNo = newRev.RevisionNo; step.Sha256 = newRev.Sha256; step.BatchesTotal = newA.ExecutableBatches; }
        step.StartBatch = start.Value; step.Status = "Pending";
        if (b.NoTransaction != step.NoTransaction) note += b.NoTransaction ? " Runs without the protecting transaction." : " Runs as one transaction again.";
        step.NoTransaction = b.NoTransaction;
        // a re-check only: the batches already ran, only the checkpoint after them is repeated
        if (start == plan.MaxStart && step.FailureKind == "check" && ZupVersion.Known(step.FromVersion) is not null) note += " (The prerequisite check is skipped because batches already ran.)";
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Seq = step.Seq, Level = "warn", Text = note });
        foreach (var w in warnings) _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Seq = step.Seq, Level = "warn", Text = "Accepted: " + w });
        await RefreshPendingStepsAsync(runId, step.Id, ct);
        await EnqueueAsync(run, ct);
        await _audit.WriteAsync(user, null, run.DatabaseName, "ZnodeUpgradeRetry", null, true, 0, $"Run #{runId}: " + note);
        return (true, new(), warnings);
    }

    public async Task<object> IgnoreCheckAsync(long runId, CancellationToken ct)
    {
        var (run, step) = await PausedAsync(runId, ct);
        if (step is null) throw new ZupException("No step failed in this run.");
        var (c, rev, a, f, later) = await IgnoreContextAsync(step, ct);
        var batch = step.FailedBatch is int fb ? a.Batches.FirstOrDefault(x => x.Index == fb) : null;
        return new
        {
            stepSeq = step.Seq, step.FileName, revisionNo = rev.RevisionNo, step.FailedBatch, failedLine = batch?.StartLine, failedSql = batch?.Text, step.Error,
            c.BatchAllowed, c.ScriptAllowed, c.BatchBlockers, c.ScriptBlockers, c.Notes
        };
    }

    private async Task<(ZupRecovery.IgnoreCheck Check, ZupRevision Rev, ScriptAnalysis A, ScriptFacts F, List<(int, string, string?)> Later)> IgnoreContextAsync(ZupRunStep step, CancellationToken ct)
    {
        var rev = await _db.ZupRevisions.AsNoTracking().FirstAsync(r => r.Id == step.RevisionId, ct);
        var a = BatchSplitter.Split(rev.Content); var f = ZupFacts.Of(a);
        var later = (await _db.ZupRunSteps.AsNoTracking().Where(s => s.RunId == step.RunId && s.Seq > step.Seq && s.Status == "Pending").OrderBy(s => s.Seq).ToListAsync(ct))
            .Select(s => (s.Seq, s.FileName, s.FromVersion)).ToList();
        return (ZupRecovery.CheckIgnore(StateOf(step), f, a, step.ToVersion, later), rev, a, f, later);
    }

    public async Task IgnoreAsync(long runId, ZupIgnoreBody b, string? user, CancellationToken ct)
    {
        var (run, step) = await PausedAsync(runId, ct);
        if (step is null) throw new ZupException("No step failed in this run.");
        if (!b.Confirm) throw new ZupException("Confirm that this change will not be applied.");
        var reason = (b.Reason ?? "").Trim();
        if (reason.Length < 3) throw new ZupException("Give a brief reason for skipping this change.");
        if (reason.Length > 1000) reason = reason[..1000];
        var (c, rev, a, _, _) = await IgnoreContextAsync(step, ct);
        var scope = b.Scope == "batch" ? "batch" : "script";
        if (scope == "batch" && !c.BatchAllowed) throw new ZupException("This batch cannot be skipped on its own: " + string.Join(" ", c.BatchBlockers));
        if (scope == "script" && !c.ScriptAllowed) throw new ZupException("This script cannot be skipped: " + string.Join(" ", c.ScriptBlockers));

        var failedSql = step.FailedBatch is int fb ? a.Batches.FirstOrDefault(x => x.Index == fb)?.Text : null;
        foreach (var i in await _db.ZupIssues.Where(i => i.StepId == step.Id && i.Kind == "Failed" && i.Resolution == "Open").ToListAsync(ct)) { i.Resolution = "Ignored"; i.ResolvedBy = user; i.ResolvedUtc = DateTime.UtcNow; }
        string note;
        if (scope == "batch")
        {
            _db.ZupIssues.Add(Issue(run, step, "IgnoredBatch", step.FailedBatch, failedSql, step.Error, reason, user, "Skipped"));
            note = $"{user} chose Ignore this change & continue: batch {step.FailedBatch} of step {step.Seq} ({step.FileName}, revision {rev.RevisionNo}) is skipped. Reason: {reason}";
            if (step.Atomic && step.TranOpenAtFailure && step.TranStartBatch is int ts && ts < step.FailedBatch)
            {
                // the attempt was rolled back as a whole: run the script again from where the attempt began, leaving the failed batch out
                step.ExcludedBatches = string.Join(",", ZupExecutor.ParseBatches(step.ExcludedBatches).Append(step.FailedBatch!.Value).Distinct().OrderBy(x => x));
                step.ExclusionReason = ZupText.Clip(string.IsNullOrEmpty(step.ExclusionReason) ? reason : step.ExclusionReason + " / " + reason, 490);
                step.StartBatch = ts;
                note += $" The script ran as one transaction and was rolled back, so it runs again from batch {ts} without batch {step.FailedBatch}.";
            }
            else step.StartBatch = step.FailedBatch!.Value + 1;
            step.Status = "Pending";
            step.Note = $"Batch {step.FailedBatch} skipped by {user}: {reason}";
        }
        else
        {
            _db.ZupIssues.Add(Issue(run, step, "IgnoredScript", step.FailedBatch, failedSql ?? rev.Content, step.Error, reason, user, "Skipped"));
            note = $"{user} chose Ignore this change & continue: the rest of step {step.Seq} ({step.FileName}, revision {rev.RevisionNo}) is skipped. Reason: {reason}";
            step.Status = "Skipped"; step.Note = $"Skipped by {user} after an error: {reason}";
        }
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Seq = step.Seq, Level = "warn", Text = note });
        await RefreshPendingStepsAsync(runId, step.Id, ct);
        await EnqueueAsync(run, ct);
        await _audit.WriteAsync(user, null, run.DatabaseName, "ZnodeUpgradeIgnore", null, true, 0, $"Run #{runId}: {note}");
    }

    /// <summary>
    /// Clear history: deletes finished runs with their steps, logs and failure records, in one transaction. A run that still holds its
    /// database (queued, running or waiting for a decision) is never deleted. Returns how many runs were deleted and how many were kept.
    /// </summary>
    public async Task<(int Deleted, int Kept)> ClearHistoryAsync(long[] runIds, string? user, CancellationToken ct)
    {
        var ids = runIds.Distinct().Take(1000).ToArray();
        if (ids.Length == 0) throw new ZupException("Choose the runs to delete.");
        var finished = await _db.ZupRuns.Where(r => ids.Contains(r.Id) && !r.HoldsLock).Select(r => new { r.Id, r.DatabaseName }).ToListAsync(ct);
        var del = finished.Select(r => r.Id).ToArray();
        if (del.Length > 0)
        {
            // the app's context retries on transient errors, which only allows a transaction run through its execution strategy (as one retriable unit)
            await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await _db.ZupRunLogs.Where(x => del.Contains(x.RunId)).ExecuteDeleteAsync(ct);
                await _db.ZupIssues.Where(x => del.Contains(x.RunId)).ExecuteDeleteAsync(ct);
                await _db.ZupRunSteps.Where(x => del.Contains(x.RunId)).ExecuteDeleteAsync(ct);
                // finished runs never reopen; HoldsLock is checked again here only as a safety net
                await _db.ZupRuns.Where(r => del.Contains(r.Id) && !r.HoldsLock).ExecuteDeleteAsync(ct);
                await tx.CommitAsync(ct);
            });
            await _audit.WriteAsync(user, null, string.Join(", ", finished.Select(r => r.DatabaseName).Distinct().Take(5)), "ZnodeUpgradeHistoryCleared", null, true, 0,
                $"Deleted {del.Length} finished upgrade run(s) with their steps, logs and failure records: #{string.Join(", #", del.OrderBy(x => x).Take(50))}");
        }
        return (del.Length, ids.Length - del.Length);
    }

    /// <summary>Whether this stopped run can be resumed as the same run (no database access: the version is checked when Resume is pressed).</summary>
    public async Task<ResumeCheck> ResumeInfoAsync(ZupRun run, CancellationToken ct)
    {
        var steps = await _db.ZupRunSteps.AsNoTracking().Where(s => s.RunId == run.Id).Select(s => new ResumeStep(s.Seq, s.Status, s.FailureKind)).ToListAsync(ct);
        var newer = await _db.ZupRuns.AnyAsync(r => r.TargetKey == run.TargetKey && r.Id > run.Id, ct);
        var open = await _db.ZupRuns.AnyAsync(r => r.TargetKey == run.TargetKey && r.HoldsLock && r.Id != run.Id, ct);
        return ZupResume.Check(run.Status, steps, newer, open);
    }

    /// <summary>
    /// Resume: the stopped run continues as the same run, from the step it stopped at (counter, attempts, execution time and history carry on).
    /// The step that was cancelled by Stop starts again where its rolled-back work began (a protected script runs again as a whole); steps that
    /// completed are never run again. A run stopped while it waited for a decision on a real failure goes back to waiting for that decision.
    /// Refused when a newer run was started on the database, another run holds it, it is no longer the same database, or its version changed.
    /// </summary>
    public async Task<string> ResumeAsync(long runId, string? user, CancellationToken ct)
    {
        await SweepAsync(ct);
        var run = await _db.ZupRuns.FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw new ZupException("Run not found.");
        var check = await ResumeInfoAsync(run, ct);
        if (!check.Can) throw new ZupException(check.Why!);
        string? now;
        await using (var c = await OpenAsync(run.ConnRef, run.DatabaseName, ct))
        {
            var fp = await ZupExecutor.FingerprintAsync(c, ct);
            if (!fp.Equals(run.TargetFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new ZupException("The connection no longer reaches the database this run was created for (it was recreated, restored or renamed). Start a new run.");
            now = (await ZupVersion.ReadAsync(c, ct)).VersionName;
        }
        if (ZupResume.VersionGuard(run.FinalVersion, run.FinalError, now) is string moved) throw new ZupException(moved);

        var steps = await _db.ZupRunSteps.Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync(ct);
        var failed = steps.FirstOrDefault(s => s.Status == "Failed");
        var issues = failed is null ? new List<ZupIssue>() : await _db.ZupIssues.Where(i => i.StepId == failed.Id && i.Kind == "Failed" && i.Resolution == "Stopped").ToListAsync(ct);
        var note = $"{user} resumed run #{runId} at Step {check.NextSeq} of {steps.Count} ({check.Left} step(s) left). Database version {ZupVersion.Show(now)}.";
        if (failed is not null && !check.NeedsDecision)
        {
            var rev = await _db.ZupRevisions.AsNoTracking().FirstAsync(r => r.Id == failed.RevisionId, ct);
            var a = BatchSplitter.Split(rev.Content);
            var plan = ZupRecovery.Propose(StateOf(failed), a, a, false);
            var start = plan.DefaultStart ?? failed.FailedBatch ?? failed.StartBatch;
            note += failed.Atomic && failed.TranOpenAtFailure
                ? $" Step {failed.Seq} was rolled back when it was stopped, so it runs again from batch {start}."
                : $" Step {failed.Seq} ran without the protecting transaction: batches before {start} stay applied and it continues from batch {start} (the batch that was cancelled).";
            failed.StartBatch = start; failed.Status = "Pending";
            foreach (var i in issues) { i.Resolution = "Resumed"; i.ResolvedBy = user; i.ResolvedUtc = DateTime.UtcNow; }
        }
        run.HoldsLock = true; run.FinishedUtc = null; run.CancelRequested = false; run.CancelRequestedBy = null; run.Error = null;
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Seq = check.NextSeq, Level = "warn", Text = note });
        try
        {
            if (check.NeedsDecision)
            {
                // the failure is the same as before the stop: the user decides again (Retry After Fix / Ignore), nothing runs now
                foreach (var i in issues) { i.Resolution = "Open"; i.ResolvedBy = null; i.ResolvedUtc = null; }
                run.Status = "Paused";
                run.Notification = ZupNotify.Paused(run.DatabaseName, failed!.Seq, steps.Count, failed.FileName, failed.FailedBatch, failed.Error, now, null);
                await _db.SaveChangesAsync(ct);
            }
            else { await RefreshPendingStepsAsync(runId, null, ct); await EnqueueAsync(run, ct); }
        }
        catch (DbUpdateException)
        {
            throw new ZupException("Another run took this database at the same moment. Only one run per database is allowed.");
        }
        await _audit.WriteAsync(user, null, run.DatabaseName, "ZnodeUpgradeResumed", null, true, 0, $"Run #{runId}: " + note);
        return check.NeedsDecision ? $"Run #{runId} is open again at Step {check.NextSeq}: decide how to continue (Retry After Fix or Ignore)." : $"Run #{runId} continues at Step {check.NextSeq} of {steps.Count}.";
    }

    /// <summary>
    /// The Hangfire state of a job id (null = the job no longer exists). Replaceable in tests; a storage that cannot be read returns "unknown",
    /// which never triggers a re-enqueue.
    /// </summary>
    public Func<string, string?> JobStateOf { get; set; }

    /// <summary>Stop: a queued or paused run stops now (remaining steps stay pending, the database is released); a running one: its current batch is cancelled at once.</summary>
    public async Task<string> StopAsync(long runId, string? user, CancellationToken ct)
    {
        var run = await _db.ZupRuns.FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw new ZupException("Run not found.");
        if (run.Status == "Running")
        {
            run.CancelRequested = true; run.CancelRequestedBy = user;
            _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Level = "warn", Text = $"{user} pressed Stop: the running batch is being cancelled." });
            await _db.SaveChangesAsync(ct);
            return "Stopping now: the running batch is cancelled within a few seconds. A script protected by a transaction is rolled back; the run report shows exactly where it stopped.";
        }
        if (run.Status is not ("Queued" or "Paused")) throw new ZupException($"Run #{runId} is already {run.Status}.");
        if (run.Status == "Queued" && run.HangfireJobId is not null) _jobs.Delete(run.HangfireJobId);
        foreach (var i in await _db.ZupIssues.Where(i => i.RunId == runId && i.Kind == "Failed" && i.Resolution == "Open").ToListAsync(ct)) { i.Resolution = "Stopped"; i.ResolvedBy = user; i.ResolvedUtc = DateTime.UtcNow; }
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = runId, Level = "warn", Text = $"{user} stopped the upgrade." });
        await _db.SaveChangesAsync(ct);
        await FinalizeAsync(run, "Stopped", ct);
        await _audit.WriteAsync(user, null, run.DatabaseName, "ZnodeUpgradeStopped", null, true, 0, $"Run #{runId}: {run.Notification}");
        return run.Notification ?? "Stopped.";
    }

    /// <summary>Reads the version again with the same query and writes the final status and message. Never reuses an earlier value as current.</summary>
    internal async Task FinalizeAsync(ZupRun run, string status, CancellationToken ct)
    {
        try { await using var c = await OpenAsync(run.ConnRef, run.DatabaseName, ct); var v = await ZupVersion.ReadAsync(c, ct); run.FinalVersion = v.VersionName; run.FinalDescription = ZupText.Clip(v.Descriptions, 1990); run.FinalError = null; }
        catch (Exception ex) when (ex is ZupException or SqlException or InvalidOperationException) { run.FinalVersion = null; run.FinalDescription = null; run.FinalError = ZupText.Sanitize(ex is SqlException s ? MonitorService.FriendlyError(s) : ex.Message, 990); }
        run.FinalReadUtc = DateTime.UtcNow;
        var steps = await _db.ZupRunSteps.Where(s => s.RunId == run.Id).OrderBy(s => s.Seq).ToListAsync(ct);
        run.CompletedSteps = steps.Count(s => s.Status == "Completed");
        var failed = steps.FirstOrDefault(s => s.Status == "Failed");
        var exclusions = steps.Any(s => s.Status == "Skipped") || await _db.ZupIssues.AnyAsync(i => i.RunId == run.Id && i.Kind != "Failed", ct);
        switch (status)
        {
            case "Completed":
                run.Status = exclusions ? "CompletedWithExclusions" : "Completed"; run.HoldsLock = false; run.FinishedUtc = DateTime.UtcNow;
                run.Notification = ZupNotify.Completed(run.DatabaseName, run.StartVersion, run.FinalVersion, run.FinalError, exclusions);
                break;
            case "Paused":
                run.Status = "Paused"; run.HoldsLock = true; run.FinishedUtc = null;
                run.Notification = failed is null
                    ? $"Upgrade of database {run.DatabaseName} could not continue: {run.Error} Current version: {ZupNotify.Version(run.FinalVersion, run.FinalError)}. Retry (resume) or stop."
                    : ZupNotify.Paused(run.DatabaseName, failed.Seq, steps.Count, failed.FileName, failed.FailedBatch, failed.Error, run.FinalVersion, run.FinalError);
                break;
            default:
                var at = failed ?? steps.FirstOrDefault(s => s.Status == "Pending");
                run.Status = "Stopped"; run.HoldsLock = false; run.FinishedUtc = DateTime.UtcNow;
                run.Notification = ZupNotify.Stopped(run.DatabaseName, run.StartVersion, at?.Seq, steps.Count, at?.FileName, run.FinalVersion, run.FinalError);
                break;
        }
        run.ActiveSeq = null; run.ActiveFile = null; run.CancelRequested = false;
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = run.Id, Level = run.Status.StartsWith("Completed") ? "info" : run.Status == "Paused" ? "error" : "warn", Text = ZupText.Sanitize(run.Notification, 3900) });
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = run.Id, Text = $"Version read again with the same query: {ZupNotify.Version(run.FinalVersion, run.FinalError)}{(run.FinalDescription is null ? "" : " — " + ZupText.Clip(run.FinalDescription, 300))}." });
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>A running run whose worker stopped reporting: the active step's outcome is unknown, the run waits for a decision.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var limit = DateTime.UtcNow.AddMinutes(-Math.Max(1, _opt.Value.StaleMinutes));
        var stale = await _db.ZupRuns.Where(r => r.Status == "Running" && (r.HeartbeatUtc ?? r.StartedUtc ?? r.CreatedUtc) < limit).ToListAsync(ct);
        foreach (var r in stale) await MarkInterruptedAsync(r, "The worker stopped reporting", ct);
        // a queued run waits for its Hangfire job; when that job can never run (deleted on the dashboard, failed before it claimed the run,
        // finished without claiming it, or lost with the storage) the run would wait forever. The job only claims a Queued run, so a new job is safe.
        // (no job id yet = EnqueueAsync is between saving the run and handing it to Hangfire: never touched, or the run would get two jobs)
        foreach (var r in await _db.ZupRuns.Where(r => r.Status == "Queued" && r.HangfireJobId != null).ToListAsync(ct))
        {
            var state = JobStateOf(r.HangfireJobId!);
            if (state is "Enqueued" or "Processing" or "Scheduled" or "Awaiting" or "unknown") continue;
            _db.ZupRunLogs.Add(new ZupRunLog { RunId = r.Id, Level = "warn", Text = $"The background job of this queued run {(state is null ? "no longer exists" : "is " + state)}: it was queued again." });
            await EnqueueAsync(r, ct);
        }
    }

    internal async Task MarkInterruptedAsync(ZupRun r, string why, CancellationToken ct)
    {
        foreach (var s in await _db.ZupRunSteps.Where(s => s.RunId == r.Id && s.Status == "Running").ToListAsync(ct))
        {
            s.Status = "Failed"; s.FailureKind = "interrupted"; s.FailedBatch = s.FailedBatch ?? (s.StartBatch + s.BatchesDone); s.TranOpenAtFailure = true; s.TranStartBatch ??= s.Atomic ? s.StartBatch : s.FailedBatch;
            s.Error = s.Atomic ? $"{why} during this script (batch {s.FailedBatch}). It ran as one transaction that was never committed, so SQL Server rolled it back when the session ended."
                               : $"{why} during this script: the outcome of batch {s.FailedBatch} is unknown."; s.FinishedUtc = DateTime.UtcNow;
            _db.ZupIssues.Add(Issue(r, s, "Failed", s.FailedBatch, null, s.Error, null, r.CreatedBy, "Open"));
        }
        r.Error = $"{why} during {r.ActiveFile ?? "the run"}.";
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = r.Id, Level = "error", Text = r.Error });
        await _db.SaveChangesAsync(ct);
        await FinalizeAsync(r, "Paused", ct);
    }

    /// <summary>The write gate refused the run before anything ran: it stops (resumable once the reason is fixed, e.g. Allow changes ticked).</summary>
    internal async Task MarkGuardRefusedAsync(ZupRun r, string why, CancellationToken ct)
    {
        r.Error = "Guardrails refused the run before anything ran: " + why;
        _db.ZupRunLogs.Add(new ZupRunLog { RunId = r.Id, Level = "error", Text = r.Error });
        await _db.SaveChangesAsync(ct);
        await FinalizeAsync(r, "Stopped", ct);
    }

    // ------------------------------------------------------------------ report

    public sealed record IssueRow(long Id, int Seq, string FileName, int RevisionNo, int RevisionId, int ScriptId, string Kind, int? Batch, int? Line, string? Error, string? Reason, string? UserName, DateTime Utc, string Resolution, string Status);

    public static string StatusOf(ZupIssue i) => i.Kind switch
    {
        "Failed" => i.Resolution switch { "Retried" => "Failed, then retried", "Ignored" => "Failed, then skipped by user", "Stopped" => "Failed (run stopped)", "Resumed" => "Stopped by user, then resumed", _ => "Failed (waiting for a decision)" },
        "IgnoredBatch" => "Skipped by user (batch)", "IgnoredScript" => "Skipped by user (rest of script)", "Excluded" => "Excluded for this run", "SkippedScript" => "Skipped by user (script)", _ => i.Kind
    };

    /// <summary>Changes not applied: every exclusion and skip, and failures that were not retried successfully. Retried failures stay as history.</summary>
    public static bool NotApplied(ZupIssue i) => i.Kind != "Failed" || i.Resolution is "Open" or "Stopped";

    public async Task<(ZupRun Run, List<ZupRunStep> Steps, List<ZupIssue> Issues)> ReportDataAsync(long runId, CancellationToken ct)
    {
        var run = await _db.ZupRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw new ZupException("Run not found.");
        return (run, await _db.ZupRunSteps.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Seq).ToListAsync(ct),
            await _db.ZupIssues.AsNoTracking().Where(i => i.RunId == runId).OrderBy(i => i.Id).ToListAsync(ct));
    }

    /// <summary>"7 min 05 s (total elapsed 1 h 02 min, of which 55 min waiting for a decision)" for reports and e-mails.</summary>
    public static string TimingText(ZupRun run)
    {
        var t = ZupTiming.Of(run.ExecMs, run.Status == "Running", run.StartedUtc, run.FirstStartedUtc, run.FinishedUtc, DateTime.UtcNow);
        if (t.ExecMs == 0 && t.ElapsedMs is null) return "not started";
        return ZupNotify.Exact(t.ExecMs) + (t.ElapsedMs is long e && t.WaitingMs >= 1000 ? $" (total elapsed {ZupNotify.Exact(e)}, of which {ZupNotify.Exact(t.WaitingMs)} waiting for a decision)" : "");
    }

    public static string ReportHtml(ZupRun run, List<ZupRunStep> steps, List<ZupIssue> issues)
    {
        string E(object? o) => WebUtility.HtmlEncode(Convert.ToString(o) ?? "");
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>Znode upgrade run ").Append(run.Id).Append("</title><style>body{font-family:Segoe UI,Arial,sans-serif;font-size:13px;margin:24px}table{border-collapse:collapse;width:100%;margin:8px 0 20px}td,th{border:1px solid #ccc;padding:4px 6px;text-align:left;vertical-align:top}th{background:#f2f2f2}pre{white-space:pre-wrap;margin:0;font-size:12px}</style></head><body>");
        sb.Append("<h2>Znode upgrade — run #").Append(run.Id).Append("</h2><p><b>").Append(E(run.Notification)).Append("</b></p>");
        sb.Append("<table><tr><th>Instance</th><td>").Append(E(run.InstanceName)).Append("</td></tr><tr><th>Database</th><td>").Append(E(run.DatabaseName))
          .Append("</td></tr><tr><th>Previous version</th><td>").Append(E(run.StartVersion)).Append(" — ").Append(E(run.StartDescription))
          .Append("</td></tr><tr><th>Current version</th><td>").Append(E(ZupNotify.Version(run.FinalVersion, run.FinalError))).Append(run.FinalDescription is null ? "" : " — " + E(run.FinalDescription))
          .Append("</td></tr><tr><th>Status</th><td>").Append(E(run.Status)).Append("</td></tr><tr><th>Started by</th><td>").Append(E(run.CreatedBy)).Append(", ").Append(E(run.CreatedUtc.ToString("u")))
          .Append("</td></tr><tr><th>Execution time</th><td>").Append(E(TimingText(run))).Append("</td></tr></table>");
        sb.Append("<h3>Steps</h3><table><tr><th>Order</th><th>Script</th><th>Revision</th><th>Status</th><th>Time</th><th>Note / error</th></tr>");
        foreach (var s in steps) sb.Append("<tr><td>").Append(s.Seq).Append("</td><td>").Append(E(s.FileName)).Append("</td><td>").Append(s.RevisionNo).Append("</td><td>").Append(E(s.Status == "Skipped" ? "Skipped by User" : s.Status))
          .Append("</td><td>").Append(s.TotalMs > 0 ? E(ZupNotify.Exact(s.TotalMs) + (s.Attempts > 1 ? $" ({s.Attempts} attempts)" : "")) : "").Append("</td><td>").Append(E(s.Error ?? s.Note)).Append("</td></tr>");
        sb.Append("</table><h3>Changes not applied</h3><table><tr><th>Script</th><th>Revision</th><th>Batch</th><th>Statement / batch</th><th>Error</th><th>User's reason</th><th>Execution status</th><th>By / when</th></tr>");
        foreach (var i in issues.Where(NotApplied))
            sb.Append("<tr><td>").Append(E(i.FileName)).Append("</td><td>").Append(i.RevisionNo).Append("</td><td>").Append(i.Batch).Append(i.Line is null ? "" : $" (line {i.Line})").Append("</td><td><pre>").Append(E(ZupText.Clip(i.SqlText, 4000)))
              .Append("</pre></td><td>").Append(E(i.Error)).Append("</td><td>").Append(E(i.Reason)).Append("</td><td>").Append(E(StatusOf(i))).Append("</td><td>").Append(E(i.UserName)).Append(", ").Append(E(i.Utc.ToString("u"))).Append("</td></tr>");
        sb.Append("</table>");
        var history = issues.Where(i => !NotApplied(i)).ToList();
        if (history.Count > 0)
        {
            sb.Append("<h3>Resolved failures (history)</h3><table><tr><th>Script</th><th>Revision</th><th>Batch</th><th>Error</th><th>Status</th><th>Resolved by</th></tr>");
            foreach (var i in history) sb.Append("<tr><td>").Append(E(i.FileName)).Append("</td><td>").Append(i.RevisionNo).Append("</td><td>").Append(i.Batch).Append("</td><td>").Append(E(i.Error)).Append("</td><td>").Append(E(StatusOf(i))).Append("</td><td>").Append(E(i.ResolvedBy)).Append("</td></tr>");
            sb.Append("</table>");
        }
        return sb.Append("</body></html>").ToString();
    }

    public static string ReportCsv(List<ZupIssue> issues)
    {
        static string C(object? o) { var s = Convert.ToString(o) ?? ""; if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s; return "\"" + s.Replace("\"", "\"\"") + "\""; }
        var sb = new StringBuilder("Order,Script,Revision,Batch,Line,Statement or batch,Error,User's reason,Execution status,User,UTC\r\n");
        foreach (var i in issues.Where(NotApplied))
            sb.Append(string.Join(",", C(i.Seq), C(i.FileName), C(i.RevisionNo), C(i.Batch), C(i.Line), C(ZupText.Clip(i.SqlText, 4000)), C(i.Error), C(i.Reason), C(StatusOf(i)), C(i.UserName), C(i.Utc.ToString("u")))).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>Report plus the exact revision of every affected script, so it can be reviewed and edited outside the tool.</summary>
    public async Task<byte[]> ReportZipAsync(long runId, CancellationToken ct)
    {
        var (run, steps, issues) = await ReportDataAsync(runId, ct);
        var revIds = issues.Where(NotApplied).Select(i => i.RevisionId).Concat(steps.Where(s => s.Status is "Pending" or "Failed").Select(s => s.RevisionId)).Distinct().ToList();
        var revs = await _db.ZupRevisions.AsNoTracking().Where(r => revIds.Contains(r.Id)).ToListAsync(ct);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            async Task Add(string name, string text) { await using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(true)); await w.WriteAsync(text); }
            await Add("changes-not-applied.html", ReportHtml(run, steps, issues));
            await Add("changes-not-applied.csv", ReportCsv(issues));
            foreach (var r in revs)
            {
                var st = steps.FirstOrDefault(s => s.RevisionId == r.Id) ?? steps.FirstOrDefault(s => s.ScriptId == r.ScriptId);
                var file = Path.GetFileNameWithoutExtension(st?.FileName ?? $"script{r.ScriptId}");
                await Add($"scripts/{st?.Seq ?? 0:00}_{file}_r{r.RevisionNo}.sql", r.Content);
            }
        }
        return ms.ToArray();
    }
}

/// <summary>"step2.sql" before "step10.sql".</summary>
internal sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();
    public int Compare(string? x, string? y)
    {
        x ??= ""; y ??= ""; int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int si = i, sj = j; while (i < x.Length && char.IsDigit(x[i])) i++; while (j < y.Length && char.IsDigit(y[j])) j++;
                var a = x[si..i].TrimStart('0'); var b = y[sj..j].TrimStart('0');
                var c = a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
                if (c != 0) return c;
            }
            else { var c = char.ToLowerInvariant(x[i]).CompareTo(char.ToLowerInvariant(y[j])); if (c != 0) return c; i++; j++; }
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}

/// <summary>Hangfire job of one run. Never retried automatically: a script that changes the database is only re-run by a user's reviewed decision.</summary>
public sealed class ZupJob
{
    private readonly AppDbContext _db; private readonly ZupService _svc; private readonly IServiceScopeFactory _scopes; private readonly OperationTracker _tracker;
    private readonly MonitorAuditor _audit; private readonly EmailSender _email; private readonly ILogger<ZupJob> _log;

    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public ZupJob(AppDbContext db, ZupService svc, IServiceScopeFactory scopes, OperationTracker tracker, MonitorAuditor audit, EmailSender email, ILogger<ZupJob> log, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    { _db = db; _svc = svc; _scopes = scopes; _tracker = tracker; _audit = audit; _email = email; _log = log; _gate = gate; }

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("Znode upgrade run {0}")]
    public async Task RunAsync(long runId, PerformContext? context, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var claimed = await _db.ZupRuns.Where(r => r.Id == runId && r.Status == "Queued")
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Running").SetProperty(r => r.StartedUtc, now).SetProperty(r => r.FirstStartedUtc, r => r.FirstStartedUtc ?? now).SetProperty(r => r.HeartbeatUtc, now), CancellationToken.None);
        var run = await _db.ZupRuns.FirstOrDefaultAsync(r => r.Id == runId, CancellationToken.None);
        if (run is null) return;
        if (claimed == 0)
        {
            // the worker that ran it is gone (crash, restart) and Hangfire started the job again: never re-run, ask the user
            if (run.Status == "Running") await _svc.MarkInterruptedAsync(run, "The application restarted", CancellationToken.None);
            return;
        }
        await _db.Entry(run).ReloadAsync(CancellationToken.None);
        if (_gate is not null)
        {
            // Every start (first run, retry, ignore, resume) passes the gate again: the lock switch, Allow changes and the application-database
            // rule may have changed while the run waited. A refusal pauses the run with the reason; nothing was executed.
            var d = await _gate.CheckAsync(new("ZnodeUpgrade", run.ConnRef, run.DatabaseName, null, null, run.CreatedBy, Confirmed: true, Summary: "run " + run.Id), CancellationToken.None);
            if (!d.Allowed) { await _svc.MarkGuardRefusedAsync(run, d.Message, CancellationToken.None); return; }
        }
        // the same id as the run-table entry in OperationsApi ("znode:"), so the progress card shows one upgrade once, with live detail
        using var op = _tracker.Begin("znode:" + runId, "znode-upgrade", $"Znode upgrade: {run.DatabaseName}", run.CreatedBy, "upgrade", link: "/ZnodeUpgrade?run=" + runId);
        using var beat = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var heartbeat = HeartbeatAsync(runId, beat.Token);
        var watcher = WatchStopAsync(runId, stop, beat.Token);
        var exec = new ZupExecutor(_db, t => _svc.OpenAsync(run.ConnRef, run.DatabaseName, t))
        {
            BatchTimeoutSeconds = _svc.Options.BatchTimeoutSeconds,
            Progress = (i, n, file) => op.Report(percent: ZupNotify.Percent(i, n, 0, 0), step: i, total: n, message: ZupNotify.Progress(i, n, file)),
            BatchProgress = (i, n, file, done, of) => op.Report(percent: ZupNotify.Percent(i, n, done, of), step: i, total: n, message: ZupNotify.Progress(i, n, file) + (of > 0 ? $" · batch {done} of {of}" : "")),
            StopToken = stop.Token,
        };
        string outcome;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { outcome = await exec.RunAsync(runId, ct); }
        catch (Exception ex)
        {
            outcome = "Paused";
            _db.ChangeTracker.Clear();
            var r = await _db.ZupRuns.FirstAsync(x => x.Id == runId, CancellationToken.None);
            if (await _db.ZupRunSteps.AnyAsync(s => s.RunId == runId && s.Status == "Running", CancellationToken.None))
            {
                beat.Cancel();
                await _svc.MarkInterruptedAsync(r, "The run stopped unexpectedly (" + ZupText.Sanitize(ex.Message, 300) + ")", CancellationToken.None);
                op.Fail(r.Error); await NotifyAsync(r); return;
            }
            r.Error = ex is ZupException or SqlException ? ZupText.Sanitize(ex.Message, 1990) : "The run stopped unexpectedly: " + ZupText.Sanitize(ex.Message, 1900);
            await _db.SaveChangesAsync(CancellationToken.None);
            if (ex is not ZupException) _log.LogError(ex, "Znode upgrade run {Id} stopped unexpectedly.", runId);
        }
        finally
        {
            beat.Cancel(); try { await heartbeat; } catch (OperationCanceledException) { } try { await watcher; } catch (OperationCanceledException) { }
            // execution time adds up over every start of the run (retry, resume); the time it waited for a person is not counted
            var ran = clock.ElapsedMilliseconds;
            await _db.ZupRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u.SetProperty(r => r.ExecMs, r => r.ExecMs + ran), CancellationToken.None);
        }

        _db.ChangeTracker.Clear();
        var final = await _db.ZupRuns.FirstAsync(r => r.Id == runId, CancellationToken.None);
        await _svc.FinalizeAsync(final, outcome, CancellationToken.None);
        if (outcome != "Completed") op.Fail(final.Notification);
        await _audit.WriteAsync(final.CreatedBy, null, final.DatabaseName, final.Status == "CompletedWithExclusions" ? "ZnodeUpgradeDoneWithExclusions" : "ZnodeUpgrade" + final.Status, null, final.Status.StartsWith("Completed"), 0, $"Run #{runId}: {final.Notification}");
        await NotifyAsync(final);
    }

    private async Task NotifyAsync(ZupRun run)
    {
        try
        {
            var to = await _db.AppUsers.AsNoTracking().Where(u => u.UserName == run.CreatedBy && u.Email != null).Select(u => u.Email!).FirstOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(to)) return;
            var html = $"<p>{WebUtility.HtmlEncode(run.Notification)}</p><p>Instance: {WebUtility.HtmlEncode(run.InstanceName)}<br/>Database: {WebUtility.HtmlEncode(run.DatabaseName)}<br/>Execution time: {WebUtility.HtmlEncode(ZupService.TimingText(run))}<br/>Run #{run.Id}</p>";
            await _email.SendAsync(new[] { to }, Array.Empty<string>(), $"Znode upgrade {run.Status}: {run.DatabaseName}", html, Array.Empty<EmailAttachment>(), CancellationToken.None);
            _db.ZupRunLogs.Add(new ZupRunLog { RunId = run.Id, Text = "Notification e-mailed to the person who started the run." });
        }
        catch (Exception ex) { _db.ZupRunLogs.Add(new ZupRunLog { RunId = run.Id, Level = "warn", Text = "The e-mail notification was not sent: " + ZupText.Sanitize(ex.Message, 300) }); }
        try { await _db.SaveChangesAsync(CancellationToken.None); } catch (Exception ex) { _log.LogWarning(ex, "Could not log the upgrade notification."); }
    }

    /// <summary>
    /// Watches the run's stop flag (set by the Stop button, possibly from another process) every two seconds and cancels the executor's
    /// stop token, which cancels the running batch on the server. Reading the database keeps it correct whichever instance runs the job.
    /// </summary>
    private async Task WatchStopAsync(long runId, CancellationTokenSource stop, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                if (await db.ZupRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.CancelRequested).FirstOrDefaultAsync(ct)) { stop.Cancel(); return; }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogWarning(ex, "Stop check of upgrade run {Id} failed.", runId); }
        }
    }

    private async Task HeartbeatAsync(long runId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.ZupRuns.Where(r => r.Id == runId && r.Status == "Running").ExecuteUpdateAsync(u => u.SetProperty(r => r.HeartbeatUtc, DateTime.UtcNow), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogWarning(ex, "Heartbeat of upgrade run {Id} failed.", runId); }
        }
    }
}
