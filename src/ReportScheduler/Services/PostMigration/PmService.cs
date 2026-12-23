using System.Text.Json;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.ZnodeUpgrade;

namespace ReportScheduler.Services.PostMigration;

public sealed record PmMenuBody(string? Name, string? Icon, string? Description);
public sealed record PmOrderBody(int[]? Ids);
public sealed record PmScriptSettings(bool? Enabled, string? RunsOn, string? Notes);
public sealed record PmConnBody(string? TargetRef, string? TargetDb, string? SourceRef, string? SourceDb);
public sealed record PmRunBody(int MenuId, int[]? ScriptIds, string? TargetRef, string? TargetDb, string? SourceRef, string? SourceDb, string? Confirm);
public sealed record PmSkipBody(string? Reason);

/// <summary>Post 10x Migration: menus, their scripts, and runs (created here, executed by <see cref="PmJob"/>).</summary>
public sealed class PmService
{
    public const string AppName = "VishAi PostMigration";
    private readonly AppDbContext _db; private readonly EndpointResolver _resolver; private readonly IBackgroundJobClient _jobs; private readonly MonitorAuditor _audit;
    private readonly ZupOptions _opt; private readonly PmMenuCache _cache;

    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public PmService(AppDbContext db, EndpointResolver resolver, IBackgroundJobClient jobs, MonitorAuditor audit, Microsoft.Extensions.Options.IOptions<ZupOptions> opt, PmMenuCache cache, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    { _db = db; _resolver = resolver; _jobs = jobs; _audit = audit; _opt = opt.Value; _cache = cache; _gate = gate; }

    /// <summary>Guardrails for one database this module writes to. Throws <see cref="ZupException"/> with the reason when refused.</summary>
    internal async Task GuardAsync(string? connRef, string? database, string? sql, System.Security.Claims.ClaimsPrincipal? user, string? userName, string summary, CancellationToken ct)
    {
        if (_gate is null) return;
        var d = await _gate.CheckAsync(new("PostMigration", connRef ?? "", database, sql, user, userName, Confirmed: true, Summary: summary), ct);
        if (!d.Allowed) throw new ZupException(d.Message);
    }

    public int MaxFileBytes => _opt.MaxFileBytes;
    public int BatchTimeoutSeconds => _opt.BatchTimeoutSeconds;

    // ------------------------------------------------------------------ connections

    /// <summary>A dedicated connection to one database of an added instance, named so the profiler and monitoring leave it out.</summary>
    public async Task<SqlConnection> OpenAsync(string? connRef, string? database, CancellationToken ct)
    {
        if (!ZupService.IsValidRef(connRef)) throw new ZupException("Choose one of the added database instances.");
        if (!MonitorTargets.IsValidDatabaseName(database)) throw new ZupException("Choose a database.");
        var e = await _resolver.ResolveAsync(connRef, database, ct) ?? throw new ZupException("That instance is not available any more.");
        var b = new SqlConnectionStringBuilder(e.Connection.ConnectionString) { ApplicationName = AppName, Pooling = false, InitialCatalog = database!.Trim() };
        var c = new SqlConnection(b.ConnectionString);
        try { await c.OpenAsync(ct); return c; } catch { await c.DisposeAsync(); throw; }
    }

    public async Task<string> InstanceNameAsync(string connRef, CancellationToken ct) => (await _resolver.ResolveAsync(connRef, null, ct))?.Name ?? connRef;

    /// <summary>What the server says about the connected database: its server name, the database, the engine and the version.</summary>
    public static async Task<(PmSide Side, string Fingerprint, string Version)> DescribeAsync(SqlConnection c, CancellationToken ct)
    {
        var fp = await ZupExecutor.FingerprintAsync(c, ct);
        await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int), CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40)), CAST(SERVERPROPERTY('Edition') AS nvarchar(128))", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var parts = fp.Split('|');
        return (new PmSide(parts[0], parts.Length > 1 ? parts[1] : "", r.IsDBNull(0) ? 0 : r.GetInt32(0)), fp, (r.IsDBNull(2) ? "" : r.GetString(2)) + " " + (r.IsDBNull(1) ? "" : r.GetString(1)));
    }

    /// <summary>Connects to the target and, when chosen, the source, and says whether scripts can name one database from the other.</summary>
    public async Task<object> TestAsync(PmConnBody b, CancellationToken ct)
    {
        object Side(string role, PmSide s, string version, string instance) => new { role, instance, server = s.Server, database = s.Database, version, azureSqlDatabase = s.IsAzureSqlDatabase };
        PmSide target; object t;
        await using (var c = await OpenAsync(b.TargetRef, b.TargetDb, ct)) { var d = await DescribeAsync(c, ct); target = d.Side; t = Side("Target", d.Side, d.Version, await InstanceNameAsync(b.TargetRef!, ct)); }
        if (string.IsNullOrWhiteSpace(b.SourceRef)) return new { target = t, source = (object?)null, crossDatabase = (string?)null, sameDatabase = false };
        await using var sc = await OpenAsync(b.SourceRef, b.SourceDb, ct);
        var sd = await DescribeAsync(sc, ct);
        return new { target = t, source = Side("Source", sd.Side, sd.Version, await InstanceNameAsync(b.SourceRef!, ct)), crossDatabase = PmLogic.CrossDatabaseProblem(target, sd.Side), sameDatabase = PmLogic.SameDatabase(target, sd.Side) };
    }

    // ------------------------------------------------------------------ menus

    public async Task<List<object>> MenusAsync(CancellationToken ct)
    {
        var menus = await _db.PmMenus.AsNoTracking().Where(m => !m.IsArchived).OrderBy(m => m.Seq).ThenBy(m => m.Id).ToListAsync(ct);
        var ids = menus.Select(m => m.Id).ToList();
        var counts = await _db.PmScripts.AsNoTracking().Where(s => ids.Contains(s.MenuId)).GroupBy(s => s.MenuId).Select(g => new { g.Key, n = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
        var last = (await _db.PmRuns.AsNoTracking().Where(r => ids.Contains(r.MenuId)).GroupBy(r => r.MenuId).Select(g => g.OrderByDescending(r => r.Id).First()).ToListAsync(ct)).ToDictionary(r => r.MenuId);
        return menus.Select(m => (object)new
        {
            m.Id, m.Name, m.Icon, m.Description, m.Seq, scripts = counts.GetValueOrDefault(m.Id),
            lastRun = last.TryGetValue(m.Id, out var r) ? new { r.Id, r.Status, r.TargetDb, r.TargetInstance, r.CreatedBy, r.CreatedUtc, r.FinishedUtc } : null
        }).ToList();
    }

    public async Task<int> CreateMenuAsync(PmMenuBody b, string? user, CancellationToken ct)
    {
        var name = (b.Name ?? "").Trim();
        if (PmLogic.CheckMenuName(name) is { } bad) throw new ZupException(bad);
        if (await _db.PmMenus.AnyAsync(m => !m.IsArchived && m.Name == name, ct)) throw new ZupException($"A menu named \"{name}\" already exists.");
        var m = new PmMenu { Name = name, Icon = PmLogic.CleanIcon(b.Icon), Description = ZupText.Clip(b.Description?.Trim(), 490), CreatedBy = user,
            Seq = (await _db.PmMenus.Where(x => !x.IsArchived).MaxAsync(x => (int?)x.Seq, ct) ?? 0) + 1 };
        _db.PmMenus.Add(m); await _db.SaveChangesAsync(ct);
        _cache.Invalidate();
        await _audit.WriteAsync(user, null, null, "PostMigrationMenu", null, true, 0, $"Created the Post 10x Migration menu \"{name}\"");
        return m.Id;
    }

    public async Task UpdateMenuAsync(int id, PmMenuBody b, string? user, CancellationToken ct)
    {
        var m = await MenuAsync(id, ct);
        var name = (b.Name ?? m.Name).Trim();
        if (PmLogic.CheckMenuName(name) is { } bad) throw new ZupException(bad);
        if (await _db.PmMenus.AnyAsync(x => !x.IsArchived && x.Id != id && x.Name == name, ct)) throw new ZupException($"A menu named \"{name}\" already exists.");
        var old = m.Name;
        m.Name = name; if (b.Icon is not null) m.Icon = PmLogic.CleanIcon(b.Icon); if (b.Description is not null) m.Description = ZupText.Clip(b.Description.Trim(), 490);
        m.ModifiedBy = user; m.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _cache.Invalidate();
        if (old != name) await _audit.WriteAsync(user, null, null, "PostMigrationMenu", null, true, 0, $"Renamed the Post 10x Migration menu \"{old}\" to \"{name}\"");
    }

    /// <summary>Removes a menu from the list. Its runs stay in the history; a menu with a queued or running run cannot be removed.</summary>
    public async Task ArchiveMenuAsync(int id, string? user, CancellationToken ct)
    {
        var m = await MenuAsync(id, ct);
        if (await _db.PmRuns.AnyAsync(r => r.MenuId == id && (r.Status == "Queued" || r.Status == "Running"), ct)) throw new ZupException("A run of this menu is queued or running. Stop it first.");
        m.IsArchived = true; m.ModifiedBy = user; m.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _cache.Invalidate();
        await _audit.WriteAsync(user, null, null, "PostMigrationMenu", null, true, 0, $"Removed the Post 10x Migration menu \"{m.Name}\" (its run history is kept)");
    }

    public async Task OrderMenusAsync(int[] ids, CancellationToken ct)
    {
        var menus = await _db.PmMenus.Where(m => !m.IsArchived).ToListAsync(ct);
        var seq = 1;
        foreach (var id in ids.Distinct()) if (menus.FirstOrDefault(m => m.Id == id) is { } m) m.Seq = seq++;
        foreach (var m in menus.Where(m => !ids.Contains(m.Id)).OrderBy(m => m.Seq)) m.Seq = seq++;
        await _db.SaveChangesAsync(ct);
        _cache.Invalidate();
    }

    private async Task<PmMenu> MenuAsync(int id, CancellationToken ct) =>
        await _db.PmMenus.FirstOrDefaultAsync(m => m.Id == id && !m.IsArchived, ct) ?? throw new ZupException("That menu does not exist any more.");

    /// <summary>A menu with its scripts (never their text) and the connections last used with it.</summary>
    public async Task<object> MenuDetailAsync(int id, CancellationToken ct)
    {
        var m = await _db.PmMenus.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new ZupException("That menu does not exist.");
        var scripts = await _db.PmScripts.AsNoTracking().Where(s => s.MenuId == id).OrderBy(s => s.Seq).ThenBy(s => s.Id)
            .Select(s => new { s.Id, s.FileName, s.Seq, s.RunsOn, s.Enabled, s.SizeBytes, s.Revision, s.Batches, s.Validation, s.ProblemsJson, s.Notes, s.UploadedBy, s.UploadedUtc, s.Sha256 }).ToListAsync(ct);
        return new
        {
            menu = new { m.Id, m.Name, m.Icon, m.Description, m.IsArchived, m.TargetRef, m.TargetDb, m.SourceRef, m.SourceDb },
            scripts = scripts.Select(s => new { s.Id, s.FileName, s.Seq, s.RunsOn, s.Enabled, s.SizeBytes, s.Revision, s.Batches, s.Validation, problems = Problems(s.ProblemsJson), s.Notes, s.UploadedBy, s.UploadedUtc, sha = s.Sha256[..12] }),
            maxFileMb = _opt.MaxFileBytes / 1024 / 1024
        };
    }

    private static List<ZupProblem> Problems(string? json) { try { return JsonSerializer.Deserialize<List<ZupProblem>>(json ?? "[]", ZupText.Json) ?? new(); } catch (JsonException) { return new(); } }

    public async Task SaveConnectionsAsync(int id, PmConnBody b, CancellationToken ct)
    {
        var m = await MenuAsync(id, ct);
        if (b.TargetRef is { Length: > 0 } && !ZupService.IsValidRef(b.TargetRef) || b.SourceRef is { Length: > 0 } && !ZupService.IsValidRef(b.SourceRef)) throw new ZupException("Choose one of the added database instances.");
        if (b.TargetDb is { Length: > 0 } && !MonitorTargets.IsValidDatabaseName(b.TargetDb) || b.SourceDb is { Length: > 0 } && !MonitorTargets.IsValidDatabaseName(b.SourceDb)) throw new ZupException("Choose a database.");
        m.TargetRef = NullIfEmpty(b.TargetRef); m.TargetDb = NullIfEmpty(b.TargetDb); m.SourceRef = NullIfEmpty(b.SourceRef); m.SourceDb = NullIfEmpty(b.SourceDb);
        await _db.SaveChangesAsync(ct);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ------------------------------------------------------------------ scripts

    public async Task<object> UploadAsync(int menuId, IEnumerable<ZupUpload> files, string? user, CancellationToken ct)
    {
        var menu = await MenuAsync(menuId, ct);
        var added = new List<object>(); var skipped = new List<object>();
        foreach (var f in files.Take(200).OrderBy(f => f.Name ?? "", NaturalComparer.Instance))
        {
            var name = Path.GetFileName((f.Name ?? "").Replace('\\', '/')).Trim();
            if (name.Length == 0 || name.Length > 255 || !name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) { skipped.Add(new { name = f.Name, reason = "Only .sql files are accepted." }); continue; }
            byte[] bytes;
            try { bytes = Convert.FromBase64String(f.Base64 ?? ""); } catch (FormatException) { skipped.Add(new { name, reason = "The file could not be read." }); continue; }
            if (bytes.Length == 0 || bytes.Length > _opt.MaxFileBytes) { skipped.Add(new { name, reason = bytes.Length == 0 ? "The file is empty." : $"Larger than {_opt.MaxFileBytes / 1024 / 1024} MB." }); continue; }
            var content = ScriptInspector.Decode(bytes);
            var sha = ZupText.Sha256(content);
            var a = PmLogic.Analyze(PmLogic.Substitute(content, "TargetDb", "SourceDb"));
            var existing = await _db.PmScripts.FirstOrDefaultAsync(s => s.MenuId == menuId && s.FileName == name, ct);
            if (existing is not null)
            {
                if (existing.Sha256 == sha) { skipped.Add(new { name, reason = "Already in this menu with the same content." }); continue; }
                if (!f.Replace) { skipped.Add(new { name, reason = "A script with this name is already in this menu; it was not replaced.", exists = true }); continue; }
                Fill(existing, content, sha, bytes.Length, a, user); existing.Revision++;
                await _db.SaveChangesAsync(ct);
                added.Add(new { id = existing.Id, name, revision = existing.Revision, validation = existing.Validation, replaced = true });
                continue;
            }
            var (usesT, usesS) = PmLogic.VariablesUsed(content);
            var s = new PmScript { MenuId = menuId, FileName = name, Seq = (await _db.PmScripts.Where(x => x.MenuId == menuId).MaxAsync(x => (int?)x.Seq, ct) ?? 0) + 1, RunsOn = usesT && !usesS ? "Source" : "Target" };
            Fill(s, content, sha, bytes.Length, a, user);
            _db.PmScripts.Add(s); await _db.SaveChangesAsync(ct);
            added.Add(new { id = s.Id, name, revision = 1, validation = s.Validation, runsOn = s.RunsOn });
        }
        if (added.Count > 0) await _audit.WriteAsync(user, null, null, "PostMigrationScripts", null, true, 0, $"Uploaded {added.Count} script(s) to the Post 10x Migration menu \"{menu.Name}\"");
        return new { added, skipped };
    }

    private static void Fill(PmScript s, string content, string sha, int size, ScriptAnalysis a, string? user)
    {
        s.Content = content; s.Sha256 = sha; s.SizeBytes = size; s.Batches = a.ExecutableBatches; s.Validation = a.Validation;
        s.ProblemsJson = JsonSerializer.Serialize(a.Problems, ZupText.Json); s.UploadedBy = user; s.UploadedUtc = DateTime.UtcNow;
    }

    public async Task OrderScriptsAsync(int menuId, int[] ids, CancellationToken ct)
    {
        await MenuAsync(menuId, ct);
        var scripts = await _db.PmScripts.Where(s => s.MenuId == menuId).ToListAsync(ct);
        var seq = 1;
        foreach (var id in ids.Distinct()) if (scripts.FirstOrDefault(s => s.Id == id) is { } s) s.Seq = seq++;
        foreach (var s in scripts.Where(s => !ids.Contains(s.Id)).OrderBy(s => s.Seq)) s.Seq = seq++;
        await _db.SaveChangesAsync(ct);
    }

    public async Task UpdateScriptAsync(int id, PmScriptSettings b, CancellationToken ct)
    {
        var s = await _db.PmScripts.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new ZupException("That script does not exist any more.");
        if (b.Enabled is { } e) s.Enabled = e;
        if (b.RunsOn is not null) s.RunsOn = PmLogic.NormalSide(b.RunsOn);
        if (b.Notes is not null) s.Notes = ZupText.Clip(b.Notes.Trim(), 990);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Deletes a script from its menu. Runs keep their own copy of the text, so the history still shows exactly what ran.</summary>
    public async Task DeleteScriptAsync(int id, string? user, CancellationToken ct)
    {
        var s = await _db.PmScripts.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new ZupException("That script does not exist any more.");
        _db.PmScripts.Remove(s); await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, null, "PostMigrationScripts", null, true, 0, $"Removed the script {s.FileName} from a Post 10x Migration menu");
    }

    // ------------------------------------------------------------------ runs

    private sealed record Prepared(PmMenu Menu, List<PmScript> Scripts, PmSide Target, string TargetFp, PmSide? Source, string? SourceFp, List<PmIssue> Issues);

    private async Task<Prepared> PrepareAsync(PmRunBody b, CancellationToken ct)
    {
        var menu = await MenuAsync(b.MenuId, ct);
        var ids = (b.ScriptIds ?? Array.Empty<int>()).Distinct().ToList();
        var scripts = await _db.PmScripts.AsNoTracking().Where(s => s.MenuId == menu.Id && ids.Contains(s.Id)).OrderBy(s => s.Seq).ThenBy(s => s.Id).ToListAsync(ct);
        if (scripts.Count != ids.Count) throw new ZupException("A chosen script was removed from this menu. Reload the page.");
        PmSide target; string tfp; PmSide? source = null; string? sfp = null;
        await using (var c = await OpenAsync(b.TargetRef, b.TargetDb, ct)) { var d = await DescribeAsync(c, ct); target = d.Side; tfp = d.Fingerprint; }
        if (!string.IsNullOrWhiteSpace(b.SourceRef))
        {
            await using var c = await OpenAsync(b.SourceRef, b.SourceDb, ct); var d = await DescribeAsync(c, ct); source = d.Side; sfp = d.Fingerprint;
        }
        var issues = PmLogic.Validate(scripts.Select(s => new PmPlanScript(s.Id, s.FileName, s.RunsOn, s.Content, s.Enabled)).ToList(), target, source);
        return new Prepared(menu, scripts, target, tfp, source, sfp, issues);
    }

    public async Task<object> ValidateAsync(PmRunBody b, CancellationToken ct)
    {
        var p = await PrepareAsync(b, ct);
        var busy = await _db.PmRuns.AsNoTracking().Where(r => r.TargetKey == ZupExecutor.KeyOf(p.TargetFp) && (r.Status == "Queued" || r.Status == "Running")).Select(r => new { r.Id, r.MenuName }).FirstOrDefaultAsync(ct);
        var issues = p.Issues.ToList();
        if (busy is not null) issues.Insert(0, new PmIssue(null, $"Run #{busy.Id} ({busy.MenuName}) is already queued or running on this database. Wait for it or stop it.", true));
        return new { ok = !issues.Any(i => i.Blocking), issues, target = p.Target, source = p.Source, scripts = p.Scripts.Count, batches = p.Scripts.Sum(s => s.Batches) };
    }

    public async Task<long> StartAsync(PmRunBody b, string? user, CancellationToken ct)
    {
        var p = await PrepareAsync(b, ct);
        if (p.Issues.FirstOrDefault(i => i.Blocking) is { } bad) throw new ZupException((bad.File is null ? "" : bad.File + ": ") + bad.Text);
        if (!string.Equals((b.Confirm ?? "").Trim(), p.Target.Database, StringComparison.OrdinalIgnoreCase))
            throw new ZupException($"Type the target database name ({p.Target.Database}) to confirm.");
        await GuardAsync(b.TargetRef, p.Target.Database, null, null, user, "start: " + p.Menu.Name, ct);
        if (p.Source is not null && p.Scripts.Any(s => s.RunsOn == "Source")) await GuardAsync(b.SourceRef, p.Source.Database, null, null, user, "start (source scripts): " + p.Menu.Name, ct);
        var run = new PmRun
        {
            MenuId = p.Menu.Id, MenuName = p.Menu.Name, TargetRef = b.TargetRef!, TargetInstance = ZupText.Clip(await InstanceNameAsync(b.TargetRef!, ct), 190), TargetDb = p.Target.Database,
            TargetKey = ZupExecutor.KeyOf(p.TargetFp), TargetFingerprint = p.TargetFp, CreatedBy = user, Status = "Queued", HeartbeatUtc = DateTime.UtcNow
        };
        if (p.Source is not null) { run.SourceRef = b.SourceRef; run.SourceInstance = ZupText.Clip(await InstanceNameAsync(b.SourceRef!, ct), 190); run.SourceDb = p.Source.Database; run.SourceFingerprint = p.SourceFp; }
        var seq = 1;
        var steps = p.Scripts.Select(s => new PmRunStep { ScriptId = s.Id, Seq = seq++, FileName = s.FileName, Revision = s.Revision, RunsOn = s.RunsOn, Content = s.Content, Sha256 = s.Sha256, BatchesTotal = s.Batches }).ToList();
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                _db.PmRuns.Add(run); await _db.SaveChangesAsync(ct);
                foreach (var s in steps) s.RunId = run.Id;
                _db.PmRunSteps.AddRange(steps);
                _db.PmRunLogs.Add(new PmRunLog { RunId = run.Id, Message = $"Run created by {user}: {steps.Count} script(s) of \"{p.Menu.Name}\" on {run.TargetDb} ({run.TargetInstance})" + (run.SourceDb is null ? "" : $", source {run.SourceDb} ({run.SourceInstance})") + "." });
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            });
        }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); throw new ZupException("Another run is already queued or running on this database."); }
        var menu = await _db.PmMenus.FirstAsync(m => m.Id == p.Menu.Id, ct);
        menu.TargetRef = b.TargetRef; menu.TargetDb = p.Target.Database; menu.SourceRef = p.Source is null ? null : b.SourceRef; menu.SourceDb = p.Source?.Database;
        await _db.SaveChangesAsync(ct);
        await EnqueueAsync(run, ct);
        await _audit.WriteAsync(user, null, run.TargetDb, "PostMigrationRun", null, true, 0, $"Started Post 10x Migration run #{run.Id} ({run.MenuName}) with {steps.Count} script(s)");
        return run.Id;
    }

    /// <summary>Saves the run as Queued before the job exists: a job only claims a Queued run, so it can never run twice.</summary>
    private async Task EnqueueAsync(PmRun run, CancellationToken ct)
    {
        run.Status = "Queued"; run.StopRequested = false; run.HangfireJobId = null; run.HeartbeatUtc = DateTime.UtcNow; run.FinishedUtc = null; run.Error = null;
        await _db.SaveChangesAsync(ct);
        var id = run.Id;
        run.HangfireJobId = _jobs.Enqueue<PmJob>(j => j.RunAsync(id, CancellationToken.None));
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Asks a queued or running run to stop. A running script is cancelled on the server and rolled back when it ran in a transaction.</summary>
    public async Task StopAsync(long id, string? user, CancellationToken ct)
    {
        var run = await _db.PmRuns.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new ZupException("That run does not exist.");
        if (run.Status == "Queued")
        {
            run.Status = "Stopped"; run.FinishedUtc = DateTime.UtcNow;
            _db.PmRunLogs.Add(new PmRunLog { RunId = id, Level = "warn", Message = $"Stopped by {user} before it started." });
            await _db.SaveChangesAsync(ct);
            if (run.HangfireJobId is not null) try { _jobs.Delete(run.HangfireJobId); } catch { /* the job finds the run Stopped and does nothing */ }
        }
        else if (run.Status == "Running")
        {
            run.StopRequested = true;
            _db.PmRunLogs.Add(new PmRunLog { RunId = id, Level = "warn", Message = $"Stop requested by {user}." });
            await _db.SaveChangesAsync(ct);
        }
        else if (run.Status == "Failed")
        {
            run.Status = "Stopped"; run.FinishedUtc = DateTime.UtcNow;
            _db.PmRunLogs.Add(new PmRunLog { RunId = id, Level = "warn", Message = $"Closed by {user} after the failure (it can still be continued later)." });
            await _db.SaveChangesAsync(ct);
        }
        else throw new ZupException("The run is already finished.");
        await _audit.WriteAsync(user, null, run.TargetDb, "PostMigrationStop", null, true, 0, $"Stop of Post 10x Migration run #{id}");
    }

    /// <summary>
    /// Continues a failed or stopped run as the same run, from the first script that did not complete (completed scripts are never run again).
    /// Refused when a newer run of the same menu exists for the database or the connection now reaches another database.
    /// </summary>
    public async Task ContinueAsync(long id, string? user, CancellationToken ct)
    {
        var run = await _db.PmRuns.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new ZupException("That run does not exist.");
        var steps = await _db.PmRunSteps.Where(s => s.RunId == id).OrderBy(s => s.Seq).ToListAsync(ct);
        var next = PmLogic.NextSeq(steps.Select(s => (s.Seq, s.Status)));
        var newer = await _db.PmRuns.AnyAsync(r => r.MenuId == run.MenuId && r.TargetKey == run.TargetKey && r.Id > run.Id, ct);
        if (PmLogic.CanContinue(run.Status, next, newer) is { } why) throw new ZupException(why);
        await CheckSameDatabasesAsync(run, ct);
        foreach (var s in steps.Where(s => s.Status is "Failed" or "Running")) { s.Status = "Pending"; s.Error = null; s.FailureKind = null; }
        _db.PmRunLogs.Add(new PmRunLog { RunId = id, Message = $"Continued by {user} from step {next}." });
        try { await EnqueueAsync(run, ct); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); throw new ZupException("Another run is already queued or running on this database."); }
        await _audit.WriteAsync(user, null, run.TargetDb, "PostMigrationContinue", null, true, 0, $"Continued Post 10x Migration run #{id} from step {next}");
    }

    /// <summary>Skips the failed (or next) script of a failed or stopped run, with a reason, and continues with the following one.</summary>
    public async Task SkipAsync(long id, string? reason, string? user, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ZupException("Say why this script is skipped.");
        var run = await _db.PmRuns.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new ZupException("That run does not exist.");
        var steps = await _db.PmRunSteps.Where(s => s.RunId == id).OrderBy(s => s.Seq).ToListAsync(ct);
        var next = PmLogic.NextSeq(steps.Select(s => (s.Seq, s.Status)));
        var newer = await _db.PmRuns.AnyAsync(r => r.MenuId == run.MenuId && r.TargetKey == run.TargetKey && r.Id > run.Id, ct);
        if (PmLogic.CanContinue(run.Status, next, newer) is { } why) throw new ZupException(why);
        var step = steps.First(s => s.Seq == next);
        if (step.BatchesDone > 0 && !step.Atomic)
            _db.PmRunLogs.Add(new PmRunLog { RunId = id, StepId = step.Id, Level = "warn", Message = $"Step {step.Seq} ({step.FileName}) is skipped although {step.BatchesDone} of its batches were already committed." });
        step.Status = "Skipped"; step.SkipReason = ZupText.Clip(reason, 490); step.SkippedBy = user; step.FinishedUtc = DateTime.UtcNow;
        _db.PmRunLogs.Add(new PmRunLog { RunId = id, StepId = step.Id, Level = "warn", Message = $"Step {step.Seq} ({step.FileName}) skipped by {user}: {step.SkipReason}" });
        if (PmLogic.NextSeq(steps.Select(s => (s.Seq, s.Status))) is null)
        {
            run.Status = "Completed"; run.FinishedUtc = DateTime.UtcNow; await _db.SaveChangesAsync(ct);
        }
        else
        {
            await CheckSameDatabasesAsync(run, ct);
            try { await EnqueueAsync(run, ct); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); throw new ZupException("Another run is already queued or running on this database."); }
        }
        await _audit.WriteAsync(user, null, run.TargetDb, "PostMigrationSkip", null, true, 0, $"Skipped step {step.Seq} of Post 10x Migration run #{id}: {step.SkipReason}");
    }

    private async Task CheckSameDatabasesAsync(PmRun run, CancellationToken ct)
    {
        await using (var c = await OpenAsync(run.TargetRef, run.TargetDb, ct))
            if (await ZupExecutor.FingerprintAsync(c, ct) != run.TargetFingerprint) throw new ZupException("The target connection now reaches a different database than when this run started. Start a new run.");
        if (run.SourceRef is null) return;
        await using var s = await OpenAsync(run.SourceRef, run.SourceDb, ct);
        if (await ZupExecutor.FingerprintAsync(s, ct) != run.SourceFingerprint) throw new ZupException("The source connection now reaches a different database than when this run started. Start a new run.");
    }

    /// <summary>A run that says Running but whose worker stopped reporting (crash, restart, killed process) is marked interrupted so it can be continued.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var limit = DateTime.UtcNow.AddMinutes(-Math.Max(2, _opt.StaleMinutes));
        foreach (var r in await _db.PmRuns.Where(r => r.Status == "Running" && r.HeartbeatUtc < limit).ToListAsync(ct))
            await MarkInterruptedAsync(r, "The worker stopped reporting", ct);
    }

    internal async Task MarkInterruptedAsync(PmRun run, string why, CancellationToken ct)
    {
        var step = await _db.PmRunSteps.Where(s => s.RunId == run.Id && s.Status == "Running").FirstOrDefaultAsync(ct);
        if (step is not null)
        {
            step.Status = "Failed"; step.FailureKind = "interrupted"; step.FinishedUtc = DateTime.UtcNow;
            step.Error = why + (step.Atomic ? ": the script ran in a transaction, so SQL Server rolled it back." : ": batches that finished before it stay committed; continuing starts at the batch that was running.");
            if (step.Atomic) { step.StartBatch = 1; step.BatchesDone = 0; } else step.StartBatch = Math.Max(1, step.BatchesDone + 1);
        }
        run.Status = "Failed"; run.Error = why; run.FinishedUtc = DateTime.UtcNow;
        _db.PmRunLogs.Add(new PmRunLog { RunId = run.Id, StepId = step?.Id, Level = "error", Message = why + ". Continue the run to carry on." });
        await _db.SaveChangesAsync(ct);
    }

    public async Task<object> RunDetailAsync(long id, long afterLog, CancellationToken ct)
    {
        await SweepAsync(ct);
        var r = await _db.PmRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new ZupException("That run does not exist.");
        var steps = await _db.PmRunSteps.AsNoTracking().Where(s => s.RunId == id).OrderBy(s => s.Seq)
            .Select(s => new { s.Id, s.ScriptId, s.Seq, s.FileName, s.Revision, s.RunsOn, s.Status, s.Atomic, s.BatchesTotal, s.BatchesDone, s.StartBatch, s.RowsAffected, s.Attempts, s.FailureKind, s.Error, s.ErrorBatch, s.ErrorLine, s.SkipReason, s.SkippedBy, s.StartedUtc, s.FinishedUtc, s.TotalMs })
            .ToListAsync(ct);
        var logs = await _db.PmRunLogs.AsNoTracking().Where(l => l.RunId == id && l.Id > afterLog).OrderBy(l => l.Id).Take(500).ToListAsync(ct);
        var next = PmLogic.NextSeq(steps.Select(s => (s.Seq, s.Status)));
        var newer = await _db.PmRuns.AnyAsync(x => x.MenuId == r.MenuId && x.TargetKey == r.TargetKey && x.Id > r.Id, ct);
        var why = PmLogic.CanContinue(r.Status, next, newer);
        var running = r.Status == "Running" ? r.ExecMs + (long)(DateTime.UtcNow - (r.StartedUtc ?? DateTime.UtcNow)).TotalMilliseconds : r.ExecMs;
        return new
        {
            run = new
            {
                r.Id, r.MenuId, r.MenuName, r.TargetRef, r.TargetInstance, r.TargetDb, r.SourceRef, r.SourceInstance, r.SourceDb, r.Status, r.StopRequested, r.Error, r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc,
                execMs = running, completed = steps.Count(s => s.Status == "Completed"), skipped = steps.Count(s => s.Status == "Skipped"), total = steps.Count,
                queuedMs = r.Status == "Queued" ? (long?)(DateTime.UtcNow - (r.HeartbeatUtc ?? r.CreatedUtc)).TotalMilliseconds : null
            },
            next = new { can = why is null, why = r.Status is "Failed" or "Stopped" ? why : null, seq = next },
            steps,
            logs = logs.Select(l => new { l.Id, l.StepId, l.Utc, l.Level, l.Message })
        };
    }

    public async Task<List<object>> RunsAsync(int? menuId, CancellationToken ct)
    {
        await SweepAsync(ct);
        var q = _db.PmRuns.AsNoTracking().AsQueryable();
        if (menuId is { } m) q = q.Where(r => r.MenuId == m);
        var runs = await q.OrderByDescending(r => r.Id).Take(200).ToListAsync(ct);
        var ids = runs.Select(r => r.Id).ToList();
        var counts = await _db.PmRunSteps.AsNoTracking().Where(s => ids.Contains(s.RunId)).GroupBy(s => s.RunId)
            .Select(g => new { g.Key, total = g.Count(), done = g.Count(s => s.Status == "Completed"), skipped = g.Count(s => s.Status == "Skipped"), failed = g.Count(s => s.Status == "Failed") }).ToDictionaryAsync(x => x.Key, ct);
        return runs.Select(r => { var c = counts.GetValueOrDefault(r.Id); return (object)new { r.Id, r.MenuId, r.MenuName, r.TargetInstance, r.TargetDb, r.SourceDb, r.Status, r.CreatedBy, r.CreatedUtc, r.FinishedUtc, r.ExecMs, total = c?.total ?? 0, done = c?.done ?? 0, skipped = c?.skipped ?? 0, failed = c?.failed ?? 0 }; }).ToList();
    }

    public async Task<(string Name, string Content)> StepScriptAsync(long stepId, CancellationToken ct)
    {
        var s = await _db.PmRunSteps.AsNoTracking().Where(x => x.Id == stepId).Select(x => new { x.FileName, x.Content }).FirstOrDefaultAsync(ct) ?? throw new ZupException("That step does not exist.");
        return (s.FileName, s.Content);
    }
}

/// <summary>The menu names for the left menu, read once and kept until a menu changes (every page renders the menu).</summary>
public sealed class PmMenuCache
{
    private readonly IServiceScopeFactory _scopes; private volatile IReadOnlyList<(int Id, string Name, string Icon)>? _menus; private DateTime _at;
    public PmMenuCache(IServiceScopeFactory scopes) { _scopes = scopes; }

    public void Invalidate() => _menus = null;

    public async Task<IReadOnlyList<(int Id, string Name, string Icon)>> GetAsync()
    {
        var m = _menus;
        if (m is not null && DateTime.UtcNow - _at < TimeSpan.FromMinutes(5)) return m;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            m = (await db.PmMenus.AsNoTracking().Where(x => !x.IsArchived).OrderBy(x => x.Seq).ThenBy(x => x.Id).Select(x => new { x.Id, x.Name, x.Icon }).ToListAsync())
                .Select(x => (x.Id, x.Name, x.Icon)).ToList();
            _menus = m; _at = DateTime.UtcNow;
            return m;
        }
        catch (Exception) { return m ?? Array.Empty<(int, string, string)>(); }   // the menu must render even when the database is briefly unreachable
    }
}
