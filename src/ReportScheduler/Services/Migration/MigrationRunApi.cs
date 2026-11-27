using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Toolkit;

namespace ReportScheduler.Services.Migration;

public sealed record ConnectionBody(string? Name, ConnectionSpec? Spec);
public sealed record EndpointTestBody(string? Ref, string? Database, bool Destination);
public sealed record DiscoverBody(PlanEndpoint? Source, PlanEndpoint? Destination, string[]? Tables);
public sealed record SavePlanBody(int? Id, MigrationPlan? Plan);
public sealed record CreateRunBody(MigrationPlan? Plan, bool DryRun);
public sealed record ApproveBody(string? TypedDatabase, bool AllowDeletes);
public sealed record PreviewBody(MigrationPlan? Plan, string? Table);

/// <summary>The backend of the migration wizard: connections, discovery and recommendations, plans, runs with preflight, approval, progress and reports, and the script packages. Administrators only.</summary>
public static class MigrationRunApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapMigrationRunApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/migration").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!ctx.HttpContext.User.IsInRole("Admin")) return Results.Json(new { error = "The migration tool is for administrators." }, statusCode: 403);
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        // ------------------------------------------------------------ endpoints and connections
        api.MapGet("/ep/servers", async (ServerVault vault, MonitorTargets targets, MigrationConnectionStore saved, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var r = await vault.RightsAsync(http.User.Identity?.Name, true, ct); var list = new List<object>();
            foreach (var c in await saved.ListAsync(ct)) { var o = (dynamic)c; list.Add(new { @ref = (string)o.@ref, name = (string)o.name, group = "Saved connections", host = (string)o.summary }); }
            if (await targets.GetAsync(MonitorTargets.SchedulerDbId, ct) is { } b) list.Add(new { @ref = "m:0", name = b.Name, group = "Registered", host = b.Server });
            foreach (var t in await db.TargetDatabases.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync(ct)) if (await targets.GetAsync(t.Id, ct) is { } tt) list.Add(new { @ref = "m:" + t.Id, name = tt.Name, group = "Registered", host = tt.Server });
            foreach (var s in await vault.ListAsync(r, ct)) list.Add(new { @ref = "v:" + s.Id, name = s.Name, group = "Vault · " + s.Sheet, host = s.Host });
            return Results.Ok(list);
        });

        api.MapGet("/ep/databases", async (string? @ref, EndpointResolver resolver, CancellationToken ct) =>
        {
            var e = await resolver.ResolveAsync(@ref, "master", ct); if (e is null) return Results.NotFound(new { error = "That server is not available." });
            try { await using var c = await EndpointResolver.OpenAsync(e, ct); return Results.Ok(await MigrationCatalog.DatabasesAsync(c, ct)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return Results.BadRequest(new { error = MonitorService.FriendlyError(ex), advice = ConnectivityTester.Advise(ex is SqlException se ? se.Number : 0, ex.Message, e.Server) }); }
        });

        api.MapGet("/connections", async (MigrationConnectionStore s, CancellationToken ct) => Results.Ok(await s.ListAsync(ct)));
        api.MapPost("/connections", async (ConnectionBody b, MigrationConnectionStore s, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            var (error, id) = await s.CreateAsync(b.Name, b.Spec ?? new(), http.User.Identity?.Name, ct); if (error is not null) return Results.BadRequest(new { error });
            await audit.WriteAsync(http.User.Identity?.Name, null, b.Spec?.Database, "MigrationConnection", null, true, 0, $"Saved connection '{b.Name?.Trim()}' (secret stored encrypted)");
            return Results.Ok(new { ok = true, id, @ref = "c:" + id });
        });
        api.MapDelete("/connections/{id:int}", async (int id, MigrationConnectionStore s, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            if (!await s.DeleteAsync(id, ct)) return Results.NotFound(new { error = "Not found." });
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "MigrationConnection", null, true, 0, $"Removed saved connection #{id}"); return Results.Ok(new { ok = true });
        });
        // test a connection typed into the form before saving it, or a registered / saved one
        api.MapPost("/connections/test", async (ConnectionBody b, bool? destination, CancellationToken ct) =>
        {
            var (builder, error) = (b.Spec ?? new()).Build(needPassword: true); if (builder is null) return Results.BadRequest(new { error });
            return Results.Ok(await ConnectivityTester.TestAsync(new ResolvedEndpoint("new", builder), destination == true, ct));
        });
        api.MapPost("/ep/test", async (EndpointTestBody b, EndpointResolver resolver, CancellationToken ct) =>
        {
            var e = await resolver.ResolveAsync(b.Ref, b.Database, ct); if (e is null) return Results.NotFound(new { error = "That server is not available." });
            return Results.Ok(await ConnectivityTester.TestAsync(e, b.Destination, ct));
        });

        // ------------------------------------------------------------ discovery
        api.MapPost("/discover", async (DiscoverBody b, EndpointResolver resolver, CancellationToken ct) =>
        {
            var s = await resolver.ResolveAsync(b.Source, ct); var d = await resolver.ResolveAsync(b.Destination, ct);
            if (s is null || d is null || string.IsNullOrWhiteSpace(b.Source?.Database) || string.IsNullOrWhiteSpace(b.Destination?.Database)) return Results.BadRequest(new { error = "Choose the source and the destination server and database." });
            try
            {
                await using var sc = await EndpointResolver.OpenAsync(s, ct); await using var dc = await EndpointResolver.OpenAsync(d, ct);
                var src = await SchemaSnapshot.ReadAsync(sc, false, ct); var dst = await SchemaSnapshot.ReadAsync(dc, false, ct); var tracking = await TrackingInfo.ReadAsync(sc, ct);
                if (b.Tables is null || b.Tables.Length == 0)
                    return Results.Ok(new { tables = src.Tables.Values.OrderBy(t => t.Full, StringComparer.OrdinalIgnoreCase).Select(t => new { name = t.Full, rows = t.Rows, columns = t.Columns.Count, hasKey = t.PrimaryKey.Length > 0, onDestination = dst.Find(t.Full) is not null, changeTracking = tracking.Tables.TryGetValue(t.Full, out var tr) && tr.ChangeTracking }) });
                var chosen = b.Tables.Select(n => src.Find(n)?.Full ?? n).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var found = PlanDiscovery.Discover(chosen, src, dst, tracking, tracking.DatabaseChangeTracking);
                var order = DependencyOrder.Sort(chosen.Where(n => src.Find(n) is not null), src.ForeignKeys);
                // parents that the chosen tables point at but that were not chosen: offered, never added silently
                var missing = src.ForeignKeys.Where(f => chosen.Contains(f.Table, StringComparer.OrdinalIgnoreCase) && !chosen.Contains(f.RefTable, StringComparer.OrdinalIgnoreCase) && !f.Table.Equals(f.RefTable, StringComparison.OrdinalIgnoreCase)).Select(f => f.RefTable).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return Results.Ok(new
                {
                    platform = new { source = tracking.DatabaseChangeTracking ? "Change Tracking is on for the source database" : "Change Tracking is off for the source database" },
                    levels = order.Levels, cycles = order.Cycles, selfReferencing = order.SelfReferencing, missingParents = missing,
                    tables = found.Select(t => new { t.Table, t.DestTable, t.DestExists, t.Key, t.HasIdentity, t.IdentityColumn, columns = t.Columns, findings = t.Findings, options = t.Options, rows = src.Find(t.Table)?.Rows ?? 0, destinationRows = dst.Find(t.Table)?.Rows ?? 0, sourceColumns = ColumnList(src.Find(t.Table)), destColumns = ColumnList(dst.Find(t.DestTable ?? t.Table)) })
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return Results.BadRequest(new { error = MonitorService.FriendlyError(ex), advice = ConnectivityTester.Advise(ex is SqlException se ? se.Number : 0, ex.Message, "the server") }); }
        });

        api.MapPost("/ep/columns", async (DiscoverBody b, EndpointResolver resolver, CancellationToken ct) =>
        {
            var e = await resolver.ResolveAsync(b.Destination, ct); if (e is null || b.Tables is null || b.Tables.Length == 0) return Results.BadRequest(new { error = "Choose a server, a database and a table." });
            try { await using var c = await EndpointResolver.OpenAsync(e, ct); var snap = await SchemaSnapshot.ReadAsync(c, false, ct); var t = snap.Find(b.Tables[0]); return t is null ? Results.NotFound(new { error = $"{b.Tables[0]} was not found." }) : Results.Ok(new { table = t.Full, columns = ColumnList(t) }); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) }); }
        });

        // ------------------------------------------------------------ SQL preview: what the engine will run, with the first few rows as script
        api.MapPost("/preview", async (PreviewBody b, EndpointResolver resolver, MigrationService svc, CancellationToken ct) =>
        {
            if (b.Plan is null || string.IsNullOrWhiteSpace(b.Table)) return Results.BadRequest(new { error = "Choose a table." });
            var errors = PlanValidation.Validate(b.Plan); if (errors.Count > 0) return Results.BadRequest(new { error = string.Join(" ", errors) });
            var s = await resolver.ResolveAsync(b.Plan.Source, ct); var d = await resolver.ResolveAsync(b.Plan.Destination, ct); if (s is null || d is null) return Results.BadRequest(new { error = "A server is not available." });
            try
            {
                await using var sc = await EndpointResolver.OpenAsync(s, ct); await using var dc = await EndpointResolver.OpenAsync(d, ct);
                var src = await SchemaSnapshot.ReadAsync(sc, false, ct); var dst = await SchemaSnapshot.ReadAsync(dc, false, ct);
                var by = b.Plan.Tables.ToDictionary(t => src.Find(t.Table)?.Full ?? t.Table, StringComparer.OrdinalIgnoreCase);
                var tp = b.Plan.Tables.FirstOrDefault(t => string.Equals(src.Find(t.Table)?.Full ?? t.Table, src.Find(b.Table)?.Full ?? b.Table, StringComparison.OrdinalIgnoreCase)); if (tp is null) return Results.BadRequest(new { error = "That table is not in the plan." });
                var r = JobBuilder.Build(tp, src, dst, by); if (r.Job is null) return Results.BadRequest(new { error = r.Error });
                var preview = await PreviewBuilder.BuildAsync(b.Plan, r.Job, s, d, ct);
                return Results.Ok(new { sql = preview });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) }); }
        });

        // ------------------------------------------------------------ saved plans
        api.MapGet("/plans", async (AppDbContext db, CancellationToken ct) =>
        {
            var rows = await db.MigrationPlans.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);
            return Results.Ok(rows.Select(r => new { id = r.Id, name = r.Name, updatedBy = r.UpdatedBy, updatedUtc = r.UpdatedUtc, plan = MigrationPlan.FromJson(r.PlanJson) }));
        });
        api.MapPut("/plans", async (SavePlanBody b, AppDbContext db, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            if (b.Plan is null) return Results.BadRequest(new { error = "No plan was sent." });
            var errors = PlanValidation.Validate(b.Plan); if (errors.Count > 0) return Results.BadRequest(new { error = string.Join(" ", errors) });
            var name = b.Plan.Name.Trim(); if (await db.MigrationPlans.AnyAsync(p => p.Name == name && p.Id != (b.Id ?? 0), ct)) return Results.BadRequest(new { error = "Another plan already has that name." });
            var row = b.Id is null ? null : await db.MigrationPlans.FirstOrDefaultAsync(p => p.Id == b.Id, ct);
            if (row is null) { row = new MigrationPlanRow(); db.MigrationPlans.Add(row); }
            b.Plan.Name = name; row.Name = name; row.PlanJson = b.Plan.ToJson(); row.UpdatedBy = http.User.Identity?.Name; row.UpdatedUtc = DateTime.UtcNow; await db.SaveChangesAsync(ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "MigrationPlan", null, true, 0, $"Saved plan '{name}'"); return Results.Ok(new { ok = true, id = row.Id });
        });
        api.MapDelete("/plans/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var row = await db.MigrationPlans.FirstOrDefaultAsync(p => p.Id == id, ct); if (row is null) return Results.NotFound(new { error = "Not found." });
            db.MigrationPlans.Remove(row); await db.SaveChangesAsync(ct); return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------ runs
        api.MapGet("/runs", async (AppDbContext db, CancellationToken ct) =>
            Results.Ok((await db.MigrationRuns.AsNoTracking().OrderByDescending(r => r.CreatedUtc).Take(100).Select(r => new { r.Id, r.PlanName, r.Mode, r.DryRun, r.State, r.CreatedBy, r.CreatedUtc, r.ApprovedBy, r.StartedUtc, r.FinishedUtc, r.Error }).ToListAsync(ct))));

        api.MapPost("/runs", async (CreateRunBody b, MigrationService svc, HttpContext http, CancellationToken ct) =>
        {
            if (b.Plan is null) return Results.BadRequest(new { error = "No plan was sent." });
            var r = await svc.CreateRunAsync(b.Plan, b.DryRun, http.User.Identity?.Name, ct); return r.Error is null ? Results.Ok(r.Data) : Results.BadRequest(new { error = r.Error });
        });

        api.MapGet("/runs/{id:guid}", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            var r = await db.MigrationRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (r is null) return Results.NotFound(new { error = "Not found." });
            var tables = await db.MigrationRunTables.AsNoTracking().Where(t => t.RunId == id).OrderBy(t => t.Id).ToListAsync(ct);
            var plan = MigrationPlan.FromJson(r.PlanJson);
            return Results.Ok(new
            {
                run = new { r.Id, r.PlanName, r.Mode, r.DryRun, r.State, r.CreatedBy, r.CreatedUtc, r.ApprovedBy, r.ApprovedUtc, r.AllowDeletes, r.StartedUtc, r.FinishedUtc, r.CancelRequested, r.Error, r.ScriptDir, planMatchesApproval = r.ApprovedHash == r.PlanHash, r.PlanHash },
                plan = plan is null ? null : new { plan.Name, plan.Mode, source = plan.Source.Database, destination = plan.Destination.Database, tables = plan.Tables.Count },
                tables = tables.Select(t => new { table = t.TableName, t.State, t.RowsRead, t.RowsInserted, t.RowsUpdated, t.RowsSkipped, t.RowsDeleted, t.Batches, t.Retries, t.BatchSize, total = t.TotalRows, t.Error, t.StartedUtc, t.FinishedUtc }),
                preflight = r.PreflightJson is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.PreflightJson),
                report = r.ReportJson is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.ReportJson)
            });
        });

        api.MapGet("/runs/{id:guid}/logs", async (Guid id, long? after, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.MigrationRunLogs.AsNoTracking().Where(l => l.RunId == id && l.Id > (after ?? 0)).OrderBy(l => l.Id).Take(500);
            return Results.Ok(await q.Select(l => new { l.Id, l.AtUtc, l.Level, table = l.TableName, l.Message }).ToListAsync(ct));
        });

        api.MapPost("/runs/{id:guid}/preflight", async (Guid id, MigrationService svc, HttpContext http, CancellationToken ct) => { var r = await svc.PreflightAsync(id, http.User.Identity?.Name, ct); return r.Error is null ? Results.Ok(r.Data) : Results.BadRequest(new { error = r.Error }); });
        api.MapPost("/runs/{id:guid}/approve", async (Guid id, ApproveBody b, MigrationService svc, HttpContext http, CancellationToken ct) => { var r = await svc.ApproveAsync(id, http.User.Identity?.Name, b.TypedDatabase, b.AllowDeletes, ct); return r.Error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = r.Error }); });
        api.MapPost("/runs/{id:guid}/start", async (Guid id, MigrationService svc, HttpContext http, CancellationToken ct) => { var r = await svc.StartAsync(id, http.User.Identity?.Name, ct); return r.Error is null ? Results.Ok(r.Data) : Results.BadRequest(new { error = r.Error }); });
        api.MapPost("/runs/{id:guid}/cancel", async (Guid id, MigrationService svc, HttpContext http, CancellationToken ct) => { var r = await svc.CancelAsync(id, http.User.Identity?.Name, ct); return r.Error is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = r.Error }); });
        // ---- retry from the failed point: where it stopped, what to fix, and the actions that continue the same run
        api.MapGet("/runs/{id:guid}/recovery", async (Guid id, MigrationRecoveryService svc, CancellationToken ct) => await svc.InfoAsync(id, ct) is { } info ? Results.Ok(info) : Results.NotFound(new { error = "Not found." }));
        api.MapPost("/runs/{id:guid}/revalidate", async (Guid id, MigrationRecoveryService svc, CancellationToken ct) => { var (ok, issues) = await svc.RevalidateAsync(id, ct); return Results.Ok(new { ok, issues }); });
        api.MapPost("/runs/{id:guid}/retry", async (Guid id, RetryBody b, MigrationRecoveryService svc, HttpContext http, CancellationToken ct) =>
        {
            var kind = b.Kind is "retry-failed" or "resume" or "force" ? b.Kind : null;
            if (kind is null) return Results.BadRequest(new { error = "Unknown recovery action." });
            var r = await svc.RetryAsync(id, kind, http.User.Identity?.Name, ct);
            return r.Error is null ? Results.Ok(r.Data) : Results.BadRequest(new { error = r.Error, detail = r.Data });
        });
        api.MapPost("/runs/{id:guid}/restart-table", async (Guid id, RestartTableBody b, MigrationRecoveryService svc, HttpContext http, CancellationToken ct) =>
        { var r = await svc.RestartTableAsync(id, b.Table, http.User.Identity?.Name, ct); return r.Error is null ? Results.Ok(r.Data) : Results.BadRequest(new { error = r.Error }); });
        api.MapPost("/runs/{id:guid}/watermarks", async (Guid id, MigrationService svc, HttpContext http, CancellationToken ct) => { var r = await svc.RecordWatermarksAsync(id, http.User.Identity?.Name, ct); return r.Error is null ? Results.Ok(r.Data) : Results.BadRequest(new { error = r.Error }); });

        api.MapGet("/runs/{id:guid}/report", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            var r = await db.MigrationRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (r?.ReportJson is null) return Results.NotFound(new { error = "There is no report yet." });
            return Results.File(System.Text.Encoding.UTF8.GetBytes(r.ReportJson), "application/json", $"migration-report-{id:N}.json");
        });

        // ------------------------------------------------------------ script packages
        api.MapGet("/runs/{id:guid}/package", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            var dir = await PackageDir(db, id, ct); if (dir is null) return Results.NotFound(new { error = "This run has no script package on disk." });
            var m = File.Exists(Path.Combine(dir, "manifest.json")) ? ScriptManifest.FromJson(await File.ReadAllTextAsync(Path.Combine(dir, "manifest.json"), ct)) : null;
            return Results.Ok(new { manifest = m, files = Directory.GetFiles(dir).Select(f => new { name = Path.GetFileName(f), bytes = new FileInfo(f).Length }).OrderBy(f => f.name) });
        });
        api.MapGet("/runs/{id:guid}/package/file", async (Guid id, string name, bool? full, AppDbContext db, CancellationToken ct) =>
        {
            var dir = await PackageDir(db, id, ct); if (dir is null) return Results.NotFound(new { error = "No package." });
            var path = Path.GetFullPath(Path.Combine(dir, Path.GetFileName(name ?? ""))); if (!path.StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return Results.NotFound(new { error = "No such file." });
            if (full == true) return Results.File(path, "text/plain", Path.GetFileName(path));
            using var fs = File.OpenRead(path); var buf = new byte[200 * 1024]; var n = await fs.ReadAsync(buf, ct);
            return Results.Ok(new { name = Path.GetFileName(path), bytes = fs.Length, truncated = fs.Length > n, text = System.Text.Encoding.UTF8.GetString(buf, 0, n) });
        });
        // the whole package as one zip, streamed: nothing is built in memory
        api.MapGet("/runs/{id:guid}/package/zip", async (Guid id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var dir = await PackageDir(db, id, ct); if (dir is null) return Results.NotFound(new { error = "No package." });
            http.Response.ContentType = "application/zip"; http.Response.Headers.ContentDisposition = $"attachment; filename=\"migration-{id:N}.zip\"";
            using var zip = new ZipArchive(http.Response.BodyWriter.AsStream(), ZipArchiveMode.Create, leaveOpen: true);
            foreach (var f in Directory.GetFiles(dir).OrderBy(x => x))
            {
                var e = zip.CreateEntry(Path.GetFileName(f), CompressionLevel.Fastest); await using var es = e.Open(); await using var fs = File.OpenRead(f); await fs.CopyToAsync(es, ct);
            }
            return Results.Empty;
        });
    }

    private static object[]? ColumnList(TableInfo? t) => t?.Columns.Select(c => (object)new { name = c.Name, type = c.Display, nullable = c.Nullable, identity = c.Identity, computed = c.Computed || c.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase) }).ToArray();

    private static async Task<string?> PackageDir(AppDbContext db, Guid id, CancellationToken ct)
    {
        var dir = await db.MigrationRuns.AsNoTracking().Where(r => r.Id == id).Select(r => r.ScriptDir).FirstOrDefaultAsync(ct);
        return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? dir : null;
    }
}

/// <summary>The "SQL preview" step: the exact statements the engine runs for a table, and the first rows as they would appear in a script.</summary>
public sealed record RetryBody(string? Kind);
public sealed record RestartTableBody(string? Table);

public static class PreviewBuilder
{
    public static async Task<string> BuildAsync(MigrationPlan plan, TableJob j, ResolvedEndpoint src, ResolvedEndpoint dst, CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"-- {j.Src.Full} -> {j.Dst.Full}   strategy: {j.Plan.Strategy}   identity: {j.Plan.Identity}   selection: {j.Plan.Mode}");
        sb.AppendLine($"-- Batches of up to {plan.Options.BatchSize:N0} rows. Each batch is read from the source by key range, loaded into a temp table on the destination and applied in one transaction.");
        sb.AppendLine(); sb.AppendLine("-- 1. read the next batch from the SOURCE (read-only)");
        var inc = SourceSql.Predicate(j, j.Plan.From, null, j.Plan.OverlapMinutes);
        var (boundary, _) = SourceSql.Boundary(j, false, inc, null, plan.Options.BatchSize); sb.AppendLine("-- find the batch's last key:"); sb.AppendLine(boundary + ";");
        sb.AppendLine("-- read the rows up to it (streamed):"); sb.AppendLine(SourceSql.Batch(j, false, inc, null, j.KeyCols.Select(k => Dummy(k.S)).ToArray()).Sql + ";");
        sb.AppendLine(); sb.AppendLine("-- 2. load the batch into a temp table on the DESTINATION (SqlBulkCopy), then apply it in one transaction"); sb.AppendLine(DestSql.CreateStage(j));
        sb.AppendLine(DestSql.Apply(j, j.Plan.Strategy, DestSql.NeedsIdentityInsert(j)));
        sb.AppendLine("-- COMMIT, then save the checkpoint. A repeated batch inserts only rows that are missing.");
        // the first rows, as a script would carry them
        var tmp = Path.Combine(Path.GetTempPath(), "vishai-preview-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var opts = new PlanOptions { BatchSize = 5, MinBatchSize = 1, MaxBatchSize = 5, ScriptRowsPerStatement = 5, UseWatermarks = false };
            var x = new MigrationContext { RunId = Guid.NewGuid(), Source = src, Destination = dst, Options = opts, Store = new NullStore(), Scope = "preview" };
            var gen = new ScriptGenerator(x, tmp);
            var m = await gen.GenerateAsync(new[] { j }, plan, "preview", ct, maxBatchesPerTable: 1);
            if (m.Tables.Count > 0 && m.Tables[0].Files.Count > 0)
            {
                sb.AppendLine(); sb.AppendLine("-- 3. the first rows as a script file would carry them (file 1 of the package):");
                sb.AppendLine((await File.ReadAllTextAsync(Path.Combine(tmp, m.Tables[0].Files[0].Name), ct)));
            }
        }
        finally { try { Directory.Delete(tmp, true); } catch { /* temp */ } }
        return sb.ToString();
    }

    private static string Dummy(ColumnInfo c) => KeyCodec.SqlTypeOf(c) switch { System.Data.SqlDbType.UniqueIdentifier => Guid.Empty.ToString(), System.Data.SqlDbType.DateTime or System.Data.SqlDbType.DateTime2 or System.Data.SqlDbType.SmallDateTime or System.Data.SqlDbType.Date => "2000-01-01T00:00:00", System.Data.SqlDbType.DateTimeOffset => "2000-01-01T00:00:00+00:00", System.Data.SqlDbType.Time => "00:00:00", System.Data.SqlDbType.Binary or System.Data.SqlDbType.VarBinary => "0x00", System.Data.SqlDbType.NVarChar or System.Data.SqlDbType.VarChar or System.Data.SqlDbType.Char or System.Data.SqlDbType.NChar => "x", _ => "0" };

    private sealed class NullStore : IRunStore
    {
        public Task<RunTableState> GetTableAsync(Guid run, string table, CancellationToken ct) => Task.FromResult(new RunTableState { RunId = run, Table = table });
        public Task SaveTableAsync(RunTableState state, CancellationToken ct) => Task.CompletedTask;
        public Task LogAsync(Guid run, string level, string? table, string message, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> CancelRequestedAsync(Guid run, CancellationToken ct) => Task.FromResult(false);
        public Task<string?> GetWatermarkAsync(string scope, string table, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task SetWatermarkAsync(string scope, string table, string kind, string value, CancellationToken ct) => Task.CompletedTask;
    }
}
