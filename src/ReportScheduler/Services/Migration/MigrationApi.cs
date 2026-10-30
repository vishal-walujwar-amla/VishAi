using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Operations;
using ReportScheduler.Services.Toolkit;

namespace ReportScheduler.Services.Migration;

public sealed record MigrationEndpoint(string? Ref, string? Database);
public sealed record MigrationPair(MigrationEndpoint? Source, MigrationEndpoint? Destination);
public sealed record SchemaBody(MigrationEndpoint? Source, MigrationEndpoint? Destination, bool Routines = true);
public sealed record RowCountBody(MigrationEndpoint? Source, MigrationEndpoint? Destination, bool OnlyDifferent = false, bool Exact = false);
public sealed record CleanupBody(MigrationEndpoint? Destination, string[]? Tables, string? Mode);
public sealed record CompareBody(MigrationEndpoint? Source, MigrationEndpoint? Destination, ModuleDef? Module);
public sealed record ScriptBody(MigrationEndpoint? Source, MigrationEndpoint? Destination, EntityDef? Entity, string? Kind);
public sealed record DiagramBody(MigrationEndpoint? Endpoint, ModuleDef[]? Modules);
public sealed record SaveModuleBody(int? Id, ModuleDef? Module);

/// <summary>Saved module definitions (which tables belong together and how their rows are matched).</summary>
public sealed class MigrationStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly AppDbContext _db;
    public MigrationStore(AppDbContext db) { _db = db; }

    public async Task<List<(int Id, ModuleDef Module, DateTime UpdatedUtc, string? UpdatedBy)>> ListAsync(CancellationToken ct)
    {
        var rows = await _db.MigrationModules.AsNoTracking().OrderBy(m => m.Name).ToListAsync(ct);
        var list = new List<(int, ModuleDef, DateTime, string?)>();
        foreach (var r in rows)
        {
            try { var m = JsonSerializer.Deserialize<ModuleDef>(r.DefinitionJson, Json) ?? new(); m.Name = r.Name; list.Add((r.Id, m, r.UpdatedUtc, r.UpdatedBy)); }
            catch (JsonException) { /* a damaged definition is left out of the list rather than breaking the page */ }
        }
        return list;
    }

    public static string? Validate(ModuleDef? m)
    {
        if (m is null) return "No module was sent.";
        if (string.IsNullOrWhiteSpace(m.Name) || m.Name.Trim().Length > 80) return "Give the module a name (80 characters at most).";
        if (m.Entities.Count == 0) return "Add at least one table.";
        if (m.Entities.Count > 60) return "A module can hold 60 tables at most.";
        foreach (var e in m.Entities)
        {
            if (string.IsNullOrWhiteSpace(e.Table) || e.Table.Length > 260) return "Every row needs a table name.";
            if (string.IsNullOrWhiteSpace(e.Name)) e.Name = e.Table;
            if (e.Name.Length > 120 || e.Key.Length > 8 || e.Ignore.Length > 60) return $"{e.Name}: too many columns or too long a name.";
            if (e.Key.Concat(e.Ignore).Any(c => c.Length > 128)) return $"{e.Name}: a column name is too long.";
            if (e.Parent is { } p && (string.IsNullOrWhiteSpace(p.Table) || string.IsNullOrWhiteSpace(p.Column) || p.Key.Length == 0 || p.Key.Length > 8)) return $"{e.Name}: a parent needs its table, the column that points at it and its business key.";
            if (e.Key.Length == 0 && e.Parent is null) return $"{e.Name}: name the business key (for example UserName). The Id cannot be used because it differs between the databases.";
        }
        return null;
    }

    public async Task<(string? Error, int Id)> SaveAsync(int? id, ModuleDef m, string? user, CancellationToken ct)
    {
        var error = Validate(m); if (error is not null) return (error, 0);
        var name = m.Name.Trim();
        var clash = await _db.MigrationModules.AnyAsync(x => x.Name == name && x.Id != (id ?? 0), ct);
        if (clash) return ("Another module already has that name.", 0);
        var row = id is null ? null : await _db.MigrationModules.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) { row = new MigrationModule(); _db.MigrationModules.Add(row); }
        m.Name = name; row.Name = name; row.DefinitionJson = JsonSerializer.Serialize(m, Json); row.UpdatedBy = user; row.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return (null, row.Id);
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken ct)
    {
        var row = await _db.MigrationModules.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return false;
        _db.MigrationModules.Remove(row); await _db.SaveChangesAsync(ct); return true;
    }
}

/// <summary>
/// The data migration tool: compare two databases (records matched by business key, schema, row counts), write the scripts that bring the destination in line,
/// and draw the database as modules. Administrators only. Both databases are only read; scripts are returned as text and never run by this tool.
/// </summary>
public static class MigrationApi
{
    public static void MapMigrationApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/migration").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!ctx.HttpContext.User.IsInRole("Admin")) return Results.Json(new { error = "The migration tool is for administrators." }, statusCode: 403);
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader))
                return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        api.MapGet("/servers", async (ServerVault vault, MonitorTargets targets, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, true, ct);
            var list = new List<object>();
            if (await targets.GetAsync(MonitorTargets.SchedulerDbId, ct) is { } builtIn)
                list.Add(new { @ref = "m:0", name = builtIn.Name, group = "Registered", host = builtIn.Server });
            foreach (var t in await db.TargetDatabases.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync(ct))
                if (await targets.GetAsync(t.Id, ct) is { } tt) list.Add(new { @ref = "m:" + t.Id, name = tt.Name, group = "Registered", host = tt.Server });
            foreach (var s in await vault.ListAsync(r, ct)) list.Add(new { @ref = "v:" + s.Id, name = s.Name, group = "Vault · " + s.Sheet, host = s.Host });
            return Results.Ok(list);
        });

        api.MapGet("/databases", async (string? @ref, ServerVault vault, MonitorTargets targets, HttpContext http, CancellationToken ct) =>
        {
            var t = await ResolveAsync(@ref, vault, targets, http, ct);
            if (t is null) return Results.NotFound(new { error = "That server is not available." });
            try
            {
                await using var c = await MigrationRunner.OpenAsync(t, "master", ct);
                return Results.Ok(await MigrationCatalog.DatabasesAsync(c, ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) }); }
        });

        // table and column names, so the module editor can suggest real names
        api.MapPost("/tables", async (MigrationEndpoint body, ServerVault vault, MonitorTargets targets, HttpContext http, CancellationToken ct) =>
        {
            var (snap, error) = await ReadOneAsync(body, vault, targets, http, false, ct);
            if (snap is null) return Results.BadRequest(new { error });
            return Results.Ok(snap.Tables.Values.OrderBy(t => t.Full, StringComparer.OrdinalIgnoreCase).Select(t => new { name = t.Full, rows = t.Rows, key = t.PrimaryKey, columns = t.Columns.Select(c => new { name = c.Name, type = c.Display, identity = c.Identity }) }));
        });

        // ------------------------------------------------------------ schema
        api.MapPost("/schema", async (SchemaBody body, ServerVault vault, MonitorTargets targets, MonitorAuditor audit, OperationTracker tracker, HttpContext http, CancellationToken ct) =>
        {
            using var op = tracker.BeginFor(http, "migration-schema", "Comparing the table structure and stored procedures", "migration");
            op.Report(percent: 10, message: "Reading the source structure…");
            var (pair, error) = await ReadPairAsync(body.Source, body.Destination, body.Routines, vault, targets, http, ct);
            if (pair is null) { op.Fail(error!); return Results.BadRequest(new { error }); }
            op.Report(percent: 80, message: "Comparing…");
            var diffs = SchemaComparer.Compare(pair.Value.Src, pair.Value.Dst);
            await audit.WriteAsync(http.User.Identity?.Name, null, body.Destination?.Database, "MigrationSchema", null, true, diffs.Count, $"Schema compare {body.Source?.Database} → {body.Destination?.Database}: {diffs.Count} difference(s)");
            return Results.Ok(new
            {
                sourceTables = pair.Value.Src.Tables.Count, destinationTables = pair.Value.Dst.Tables.Count, sourceRoutines = pair.Value.Src.Routines.Count, destinationRoutines = pair.Value.Dst.Routines.Count,
                summary = diffs.GroupBy(d => d.Area + "|" + d.Kind).Select(g => new { area = g.First().Area, kind = g.First().Kind, count = g.Count() }),
                differences = diffs.Take(5000)
            });
        });

        // ------------------------------------------------------------ row counts and clean-up
        api.MapPost("/rowcounts", async (RowCountBody body, ServerVault vault, MonitorTargets targets, MonitorAuditor audit, OperationTracker tracker, HttpContext http, CancellationToken ct) =>
        {
            using var op = tracker.BeginFor(http, "migration-rows", "Counting rows in every table", "migration");
            op.Report(percent: 10, message: "Reading both databases…");
            var (pair, error) = await ReadPairAsync(body.Source, body.Destination, false, vault, targets, http, ct);
            if (pair is null) { op.Fail(error!); return Results.BadRequest(new { error }); }
            var (src, dst) = pair.Value;
            if (body.Exact)
            {
                op.Report(percent: 30, message: "Counting exactly (this reads every table)…");
                var s = await ResolveAsync(body.Source!.Ref, vault, targets, http, ct); var d = await ResolveAsync(body.Destination!.Ref, vault, targets, http, ct);
                await using var sc = await MigrationRunner.OpenAsync(s!, body.Source.Database!, ct); await using var dc = await MigrationRunner.OpenAsync(d!, body.Destination.Database!, ct);
                await ExactCountsAsync(sc, src, ct); await ExactCountsAsync(dc, dst, ct);
            }
            var rows = RowCountComparer.Compare(src, dst, body.OnlyDifferent);
            await audit.WriteAsync(http.User.Identity?.Name, null, body.Destination?.Database, "MigrationRowCounts", null, true, rows.Count, $"Row counts {body.Source?.Database} vs {body.Destination?.Database}");
            return Results.Ok(new { exact = body.Exact, rows, suspects = rows.Count(r => r.Suspect is not null) });
        });

        api.MapPost("/cleanup-script", async (CleanupBody body, ServerVault vault, MonitorTargets targets, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            var (snap, error) = await ReadOneAsync(body.Destination, vault, targets, http, false, ct);
            if (snap is null) return Results.BadRequest(new { error });
            var tables = (body.Tables ?? Array.Empty<string>()).Take(500).ToArray();
            if (tables.Length == 0) return Results.BadRequest(new { error = "Tick at least one table." });
            var result = CleanupScriptBuilder.Build(snap, tables, body.Mode ?? "drop", body.Destination!.Database!);
            await audit.WriteAsync(http.User.Identity?.Name, null, body.Destination.Database, "MigrationCleanupScript", null, true, tables.Length, $"Clean-up script written for {tables.Length} table(s); not executed");
            return Results.Ok(new { script = result.Script, skipped = result.Skipped });
        });

        // ------------------------------------------------------------ modules
        api.MapGet("/modules", async (MigrationStore store, CancellationToken ct) =>
            Results.Ok(new
            {
                saved = (await store.ListAsync(ct)).Select(m => new { id = m.Id, module = m.Module, updatedUtc = m.UpdatedUtc, updatedBy = m.UpdatedBy }),
                presets = ModulePresets.Znode()
            }));

        api.MapPut("/modules", async (SaveModuleBody body, MigrationStore store, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            var (error, id) = await store.SaveAsync(body.Id, body.Module!, http.User.Identity?.Name, ct);
            if (error is not null) return Results.BadRequest(new { error });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "MigrationModule", null, true, 0, $"Saved module '{body.Module!.Name}'");
            return Results.Ok(new { ok = true, id });
        });

        api.MapDelete("/modules/{id:int}", async (int id, MigrationStore store, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            if (!await store.DeleteAsync(id, ct)) return Results.NotFound(new { error = "Not found." });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "MigrationModule", null, true, 0, $"Removed module #{id}");
            return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------ record comparison
        api.MapPost("/compare", async (CompareBody body, ServerVault vault, MonitorTargets targets, MonitorAuditor audit, OperationTracker tracker, HttpContext http, CancellationToken ct) =>
        {
            var bad = MigrationStore.Validate(body.Module); if (bad is not null) return Results.BadRequest(new { error = bad });
            var s = await ResolveAsync(body.Source?.Ref, vault, targets, http, ct); var d = await ResolveAsync(body.Destination?.Ref, vault, targets, http, ct);
            if (s is null || d is null || string.IsNullOrWhiteSpace(body.Source?.Database) || string.IsNullOrWhiteSpace(body.Destination?.Database)) return Results.BadRequest(new { error = "Choose the source and the destination server and database." });
            var m = body.Module!;
            using var op = tracker.BeginFor(http, "migration-records", $"Comparing {m.Name}: records matched by business key", "migration");
            try
            {
                op.Report(step: 0, total: m.Entities.Count, message: "Reading both databases' structure…");
                await using var sc = await MigrationRunner.OpenAsync(s, body.Source!.Database!, ct); await using var dc = await MigrationRunner.OpenAsync(d, body.Destination!.Database!, ct);
                var src = await SchemaSnapshot.ReadAsync(sc, false, ct); var dst = await SchemaSnapshot.ReadAsync(dc, false, ct);
                var results = new List<EntityResult>(); var i = 0;
                foreach (var e in m.Entities)
                {
                    op.Report(step: i++, total: m.Entities.Count, message: $"Comparing {e.Name} ({i} of {m.Entities.Count})…");
                    results.Add(await MigrationRunner.CompareAsync(e, src, dst, sc, dc, ct));
                }
                op.Report(step: m.Entities.Count, total: m.Entities.Count, message: "Done");
                await audit.WriteAsync(http.User.Identity?.Name, null, body.Destination.Database, "MigrationCompare", null, true, results.Sum(r => r.OnlyInSource + r.Changed), $"Module '{m.Name}' {body.Source.Database} → {body.Destination.Database}: {results.Sum(r => r.OnlyInSource)} new, {results.Sum(r => r.Changed)} changed");
                return Results.Ok(new { module = m.Name, results });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { op.Fail(MonitorService.FriendlyError(ex)); return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) }); }
        });

        api.MapPost("/script", async (ScriptBody body, ServerVault vault, MonitorTargets targets, MonitorAuditor audit, OperationTracker tracker, HttpContext http, CancellationToken ct) =>
        {
            if (body.Entity is null) return Results.BadRequest(new { error = "No table was sent." });
            var kind = body.Kind == "update" ? "update" : "insert";
            var bad = MigrationStore.Validate(new ModuleDef { Name = "x", Entities = { body.Entity } }); if (bad is not null) return Results.BadRequest(new { error = bad });
            var s = await ResolveAsync(body.Source?.Ref, vault, targets, http, ct); var d = await ResolveAsync(body.Destination?.Ref, vault, targets, http, ct);
            if (s is null || d is null || string.IsNullOrWhiteSpace(body.Source?.Database) || string.IsNullOrWhiteSpace(body.Destination?.Database)) return Results.BadRequest(new { error = "Choose the source and the destination server and database." });
            using var op = tracker.BeginFor(http, "migration-script", $"Writing the {kind} script for {body.Entity.Name}", "migration");
            try
            {
                await using var sc = await MigrationRunner.OpenAsync(s, body.Source!.Database!, ct); await using var dc = await MigrationRunner.OpenAsync(d, body.Destination!.Database!, ct);
                var src = await SchemaSnapshot.ReadAsync(sc, false, ct); var dst = await SchemaSnapshot.ReadAsync(dc, false, ct);
                var (script, error, rows) = await MigrationRunner.ScriptAsync(body.Entity, kind, src, dst, sc, dc, body.Destination.Database!, ct);
                if (script is null) { op.Fail(error ?? "failed"); return Results.BadRequest(new { error }); }
                await audit.WriteAsync(http.User.Identity?.Name, null, body.Destination.Database, "MigrationScript", null, true, rows, $"{kind} script written for {body.Entity.Name}: {rows} row(s); not executed");
                return Results.Ok(new { script, rows, capped = rows >= MigrationRunner.ScriptCap });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { op.Fail(MonitorService.FriendlyError(ex)); return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) }); }
        });

        // ------------------------------------------------------------ diagram
        api.MapPost("/diagram", async (DiagramBody body, ServerVault vault, MonitorTargets targets, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            var (snap, error) = await ReadOneAsync(body.Endpoint, vault, targets, http, false, ct);
            if (snap is null) return Results.BadRequest(new { error });
            var user = body.Modules?.Where(m => m.Entities.Count > 0).ToDictionary(m => m.Name, m => m.Entities.SelectMany(e => new[] { e.Table }.Concat(e.Parent is null ? Array.Empty<string>() : new[] { e.Parent.Table })).Distinct().ToArray());
            var model = DiagramBuilder.Build(snap, user);
            await audit.WriteAsync(http.User.Identity?.Name, null, body.Endpoint!.Database, "MigrationDiagram", null, true, model.TableCount, $"Diagram of {body.Endpoint.Database}: {model.Groups.Count} module(s)");
            return Results.Ok(model);
        });
    }

    private static async Task<MonitorTarget?> ResolveAsync(string? reference, ServerVault vault, MonitorTargets targets, HttpContext http, CancellationToken ct)
    {
        if (reference is null || reference.Length < 3 || !int.TryParse(reference.AsSpan(2), out var id)) return null;
        if (reference.StartsWith("v:")) { var s = await vault.GetAsync(id, ct); return s is null ? null : vault.ToTarget(s); }
        return reference.StartsWith("m:") ? await targets.GetAsync(id, ct) : null;
    }

    private static async Task<(SchemaSnapshot? Snap, string? Error)> ReadOneAsync(MigrationEndpoint? e, ServerVault vault, MonitorTargets targets, HttpContext http, bool routines, CancellationToken ct)
    {
        var t = await ResolveAsync(e?.Ref, vault, targets, http, ct);
        if (t is null || string.IsNullOrWhiteSpace(e?.Database)) return (null, "Choose a server and a database.");
        try { await using var c = await MigrationRunner.OpenAsync(t, e.Database!, ct); return (await SchemaSnapshot.ReadAsync(c, routines, ct), null); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (null, MonitorService.FriendlyError(ex)); }
    }

    private static async Task<((SchemaSnapshot Src, SchemaSnapshot Dst)? Pair, string? Error)> ReadPairAsync(MigrationEndpoint? s, MigrationEndpoint? d, bool routines, ServerVault vault, MonitorTargets targets, HttpContext http, CancellationToken ct)
    {
        var (a, ea) = await ReadOneAsync(s, vault, targets, http, routines, ct); if (a is null) return (null, "Source: " + ea);
        var (b, eb) = await ReadOneAsync(d, vault, targets, http, routines, ct); if (b is null) return (null, "Destination: " + eb);
        return ((a, b), null);
    }

    private static async Task ExactCountsAsync(SqlConnection c, SchemaSnapshot snap, CancellationToken ct)
    {
        foreach (var t in snap.Tables.Values.Take(2000))
        {
            try { await using var cmd = new SqlCommand($"SELECT COUNT_BIG(*) FROM {SchemaSnapshot.Q(t.Schema, t.Name)}", c) { CommandTimeout = 300 }; t.Rows = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)); }
            catch (SqlException) { /* a table the login cannot read keeps its approximate count */ }
        }
    }
}
