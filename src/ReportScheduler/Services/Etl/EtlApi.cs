using Hangfire;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Etl;

public sealed record EpBody(PlanEndpoint? Endpoint, string? Table);
public sealed record KeyBody(PlanEndpoint? Endpoint, string? Table, string[]? Columns);
public sealed record RelationDecisionBody(PlanEndpoint? Endpoint, RelationInfo? Relation, string? Status, string? Kind, string? Note);
public sealed record BrowseBody(PlanEndpoint? Source, string? Table, string? Search, int Take = 100);
public sealed record ResolveBody(PlanEndpoint? Source, string? Root, RecordSelection? Selection, ResolveOptions? Options);
public sealed record EntityRunBody(string? Token, PlanEndpoint? Destination, EntityPlanBuilder.Options? Options, int? ProfileId, bool DryRun, bool SavePlan);
public sealed record PairBody(PlanEndpoint? Source, PlanEndpoint? Destination);
public sealed record ProfileBody(int? Id, MappingProfile? Profile);
public sealed record ScheduleBody(int Id, string? Name, int PlanId, string? Cron, string? TimeZoneId, bool Enabled);
public sealed record TypedBody(string? TypedDatabase);
public sealed record CsvReanalyzeBody(string? Delimiter, bool? HasHeader, string? Encoding);
public sealed record CsvCheckBody(PlanEndpoint? Destination, string? Schema, string? Table);

/// <summary>The ETL Studio backend (/api/etl). Administrators only, every write needs the request header, every action that reads a server or changes anything is audited.</summary>
public static class EtlApi
{
    public static void MapEtlApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/etl").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!ctx.HttpContext.User.IsInRole("Admin")) return Results.Json(new { error = "ETL Studio is for administrators." }, statusCode: 403);
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        static IResult Fail(Exception ex) => Results.BadRequest(new { error = ex is SqlException ? MonitorService.FriendlyError(ex) : ex.Message });
        static string? User(HttpContext h) => h.User.Identity?.Name;

        async Task<(SqlConnection? C, string? Error)> Open(PlanEndpoint? e, EndpointResolver r, CancellationToken ct)
        {
            var ep = await r.ResolveAsync(e, ct); if (ep is null || string.IsNullOrWhiteSpace(e?.Database)) return (null, "Choose a server and a database.");
            try { return (await EndpointResolver.OpenAsync(ep, ct), null); } catch (Exception ex) when (ex is not OperationCanceledException) { return (null, MonitorService.FriendlyError(ex)); }
        }

        // ------------------------------------------------------------ schema & relationship discovery
        api.MapPost("/catalog", async (EpBody b, EndpointResolver r, EtlStore store, CancellationToken ct) =>
        {
            var (c, err) = await Open(b.Endpoint, r, ct); if (c is null) return Results.BadRequest(new { error = err });
            await using (c)
            {
                try
                {
                    var cat = await CatalogInfo.ReadAsync(c, ct); var rels = RelationshipDiscovery.Discover(cat.Snap, await store.RelationsAsync(EtlStore.ScopeOf(b.Endpoint!.Database), ct), cat.Cascades);
                    return Results.Ok(new
                    {
                        database = cat.Database, compatibilityLevel = cat.CompatibilityLevel,
                        tables = cat.Snap.Tables.Values.OrderBy(t => t.Full, StringComparer.OrdinalIgnoreCase).Select(t => new
                        {
                            name = t.Full, rows = t.Rows, columns = t.Columns.Count, primaryKey = t.PrimaryKey, identity = t.Columns.FirstOrDefault(x => x.Identity)?.Name,
                            parents = rels.Count(x => x.ChildTable.Equals(t.Full, StringComparison.OrdinalIgnoreCase) && x.Classification is "verified-fk" or "configured"),
                            children = rels.Count(x => x.ParentTable.Equals(t.Full, StringComparison.OrdinalIgnoreCase) && x.Classification is "verified-fk" or "configured"),
                            uniques = cat.Uniques.Count(u => u.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase) && !u.Primary),
                            junction = t.PrimaryKey.Length > 1 && cat.Snap.ForeignKeys.Count(f => f.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase)) >= 2
                        }),
                        relationships = rels,
                        summary = new { verified = rels.Count(x => x.Classification == "verified-fk"), configured = rels.Count(x => x.Classification == "configured"), inferred = rels.Count(x => x.Classification == "inferred"), rejected = rels.Count(x => x.Classification == "rejected") }
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { return Fail(ex); }
            }
        });

        api.MapPost("/table", async (EpBody b, EndpointResolver r, EtlStore store, CancellationToken ct) =>
        {
            var (c, err) = await Open(b.Endpoint, r, ct); if (c is null) return Results.BadRequest(new { error = err });
            await using (c)
            {
                try
                {
                    var cat = await CatalogInfo.ReadAsync(c, ct); var t = cat.Snap.Find(b.Table) ?? throw new InvalidOperationException($"{b.Table} was not found.");
                    var scope = EtlStore.ScopeOf(b.Endpoint!.Database); var keys = await store.KeysAsync(scope, ct);
                    var rels = RelationshipDiscovery.Discover(cat.Snap, await store.RelationsAsync(scope, ct), cat.Cascades).Where(x => x.ChildTable.Equals(t.Full, StringComparison.OrdinalIgnoreCase) || x.ParentTable.Equals(t.Full, StringComparison.OrdinalIgnoreCase)).ToList();
                    return Results.Ok(new
                    {
                        name = t.Full, rows = t.Rows, primaryKey = t.PrimaryKey,
                        columns = t.Columns.Select(x => new { name = x.Name, type = x.Display, nullable = x.Nullable, identity = x.Identity, computed = x.Computed, @default = cat.Defaults.FirstOrDefault(d => d.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase) && d.Column.Equals(x.Name, StringComparison.OrdinalIgnoreCase))?.Definition }),
                        uniques = cat.Uniques.Where(u => u.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase)),
                        checks = cat.Checks.Where(x => x.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase)),
                        indexes = cat.Snap.Indexes.Where(i => i.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase)),
                        keyCandidates = KeyDiscovery.Discover(t, cat, keys.TryGetValue(t.Full, out var k) ? k : null),
                        approvedKey = keys.TryGetValue(t.Full, out var ak) ? ak : null,
                        relationships = rels
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { return Fail(ex); }
            }
        });

        api.MapPost("/keys/validate", async (KeyBody b, EndpointResolver r, CancellationToken ct) =>
        {
            var (c, err) = await Open(b.Endpoint, r, ct); if (c is null) return Results.BadRequest(new { error = err });
            await using (c)
            {
                try
                {
                    var cat = await CatalogInfo.ReadAsync(c, ct); var t = cat.Snap.Find(b.Table) ?? throw new InvalidOperationException("Table not found.");
                    var cols = (b.Columns ?? Array.Empty<string>()).Select(x => t.Columns.FirstOrDefault(y => y.Name.Equals(x, StringComparison.OrdinalIgnoreCase))?.Name ?? throw new InvalidOperationException($"No column {x}.")).ToArray();
                    if (cols.Length == 0) throw new InvalidOperationException("Choose at least one column.");
                    var k = new KeyCandidate(cols, "manual", 0, false, cols.Any(x => t.Columns.First(y => y.Name == x).Nullable), "Checked against the data.");
                    await KeyDiscovery.ValidateAsync(c, t, k, 120, ct); return Results.Ok(k);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { return Fail(ex); }
            }
        });

        api.MapPut("/keys", async (KeyBody b, EtlStore store, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            if (b.Endpoint?.Database is null || string.IsNullOrWhiteSpace(b.Table)) return Results.BadRequest(new { error = "Choose the database and the table." });
            var cols = (b.Columns ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 128).ToArray();
            await store.SetKeyAsync(EtlStore.ScopeOf(b.Endpoint.Database), b.Table, cols, User(http), ct);
            await audit.WriteAsync(User(http), null, b.Endpoint.Database, "EtlBusinessKey", null, true, 0, $"Business key of {b.Table}: {(cols.Length == 0 ? "cleared" : string.Join(", ", cols))}");
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/relationships/evidence", async (RelationDecisionBody b, EndpointResolver r, CancellationToken ct) =>
        {
            var (c, err) = await Open(b.Endpoint, r, ct); if (c is null || b.Relation is null) return Results.BadRequest(new { error = err ?? "No relationship." });
            await using (c) { try { var s = await SchemaSnapshot.ReadAsync(c, false, ct); return Results.Ok(new { matchRate = await RelationshipDiscovery.MatchRateAsync(c, s, b.Relation, ct) }); } catch (Exception ex) when (ex is not OperationCanceledException) { return Fail(ex); } }
        });

        api.MapPut("/relationships", async (RelationDecisionBody b, EtlStore store, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            if (b.Endpoint?.Database is null || b.Relation is null) return Results.BadRequest(new { error = "No relationship." });
            if (b.Status is not ("approved" or "rejected") || b.Kind is not (RelationKinds.Ownership or RelationKinds.Reference or RelationKinds.Audit)) return Results.BadRequest(new { error = "Choose approve or reject, and the kind." });
            await store.DecideRelationAsync(EtlStore.ScopeOf(b.Endpoint.Database), b.Relation, b.Status, b.Kind, b.Note?.Length > 500 ? b.Note[..500] : b.Note, User(http), ct);
            await audit.WriteAsync(User(http), null, b.Endpoint.Database, "EtlRelationship", null, true, 0, $"{b.Status} {b.Kind}: {b.Relation.ChildTable}({string.Join(",", b.Relation.ChildColumns)}) -> {b.Relation.ParentTable}");
            return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------ smart entity migration
        api.MapPost("/entity/browse", async (BrowseBody b, EndpointResolver r, CancellationToken ct) =>
        {
            var (c, err) = await Open(b.Source, r, ct); if (c is null) return Results.BadRequest(new { error = err });
            await using (c) { try { var s = await SchemaSnapshot.ReadAsync(c, false, ct); var (cols, rows) = await EntityResolver.BrowseAsync(c, s, b.Table ?? "", b.Search, b.Take, ct); return Results.Ok(new { columns = cols, rows, keyCount = s.Find(b.Table)?.PrimaryKey.Length ?? 0 }); } catch (Exception ex) when (ex is not OperationCanceledException) { return Fail(ex); } }
        });

        api.MapPost("/entity/resolve", async (ResolveBody b, EndpointResolver r, EtlStore store, MonitorAuditor audit, ReportScheduler.Services.Operations.OperationTracker tracker, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (b.Selection is null || string.IsNullOrWhiteSpace(b.Root)) return Results.BadRequest(new { error = "Choose the root table and the records." });
            var (c, err) = await Open(b.Source, r, ct); if (c is null) return Results.BadRequest(new { error = err });
            using var op = tracker.BeginFor(http, "etl-resolve", "Finding the related rows", "migration");
            await using (c)
            {
                try
                {
                    var settings = await EtlSettings.LoadAsync(db, ct);
                    var o = b.Options ?? new ResolveOptions(); o.MaxRowsPerTable = Math.Min(o.MaxRowsPerTable, settings.MaxRowsPerTable); o.MaxRowsTotal = Math.Min(o.MaxRowsTotal, settings.MaxRowsTotal);
                    var cat = await CatalogInfo.ReadAsync(c, ct);
                    var rels = RelationshipDiscovery.Discover(cat.Snap, await store.RelationsAsync(EtlStore.ScopeOf(b.Source!.Database), ct), cat.Cascades);
                    op.Report(percent: 10, message: "Selecting the root rows…");
                    var keys = await EntityResolver.SelectRootAsync(c, cat.Snap, b.Root, b.Selection, ct);
                    if (keys.Count == 0) return Results.BadRequest(new { error = "No root rows match the selection." });
                    op.Report(percent: 30, message: $"Following the relationships of {keys.Count:N0} row(s)…");
                    var scope = await new EntityResolver(c, cat.Snap, rels, o).ResolveAsync(b.Root, keys, ct);
                    var inferred = rels.Where(x => x.Classification == "inferred" && scope.Tables.Any(t => t.Table.Equals(x.ChildTable, StringComparison.OrdinalIgnoreCase) || t.Table.Equals(x.ParentTable, StringComparison.OrdinalIgnoreCase))).ToList();
                    var token = ScopeCache.Put(scope, b.Source!, User(http));
                    await audit.WriteAsync(User(http), null, b.Source!.Database, "EtlResolve", null, true, (int)Math.Min(int.MaxValue, scope.TotalRows), $"Entity scope from {scope.Root}: {keys.Count:N0} root row(s), {scope.Tables.Count} table(s), {scope.TotalRows:N0} row(s)");
                    return Results.Ok(new
                    {
                        token, root = scope.Root, rootRows = keys.Count, total = scope.TotalRows, queries = scope.Queries,
                        tables = scope.Tables.Select(t => new { t.Table, t.Role, t.Depth, t.Rows, t.OwnedRows, t.ReferenceRows, t.Order, t.KeyColumns, sample = t.Keys.Take(20) }),
                        edges = scope.Edges, missing = scope.Missing, cycles = scope.Cycles, selfReferencing = scope.SelfReferencing, excluded = scope.Excluded, unresolved = scope.Unresolved, notes = scope.Notes,
                        inferredCandidates = inferred
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { op.Fail(ex.Message); return Fail(ex); }
            }
        });

        // plan from the scope: every table in "keys" mode; then the run goes through the normal preflight / approval / execution
        api.MapPost("/entity/run", async (EntityRunBody b, EndpointResolver r, EtlStore store, MigrationService svc, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var cached = ScopeCache.Get(b.Token, User(http)); if (cached is null) return Results.BadRequest(new { error = "The selection expired. Find the related rows again." });
            if (b.Destination?.Ref is null || string.IsNullOrWhiteSpace(b.Destination.Database)) return Results.BadRequest(new { error = "Choose the destination." });
            var (c, err) = await Open(cached.Value.Source, r, ct); if (c is null) return Results.BadRequest(new { error = err });
            await using (c)
            {
                try
                {
                    var settings = await EtlSettings.LoadAsync(db, ct);
                    var o = b.Options ?? new EntityPlanBuilder.Options { Strategy = settings.Strategy, Identity = settings.Identity, UpdateReferences = settings.UpdateReferences };
                    o.PlanOptions ??= new PlanOptions(); o.PlanOptions.BatchSize = Math.Clamp(o.PlanOptions.BatchSize <= 0 ? settings.BatchSize : o.PlanOptions.BatchSize, 1, 500_000);
                    var s = await SchemaSnapshot.ReadAsync(c, false, ct);
                    // business keys: approved ones, else a declared unique key that is not the identity column
                    var cat = await CatalogInfo.ReadAsync(c, ct); var approved = await store.KeysAsync(EtlStore.ScopeOf(cached.Value.Source.Database), ct);
                    foreach (var t in cached.Value.Scope.Tables)
                    {
                        if (o.BusinessKeys.ContainsKey(t.Table)) continue;
                        if (approved.TryGetValue(t.Table, out var k)) { o.BusinessKeys[t.Table] = k; continue; }
                        var rec = KeyDiscovery.Discover(cat.Snap.Find(t.Table)!, cat, null).FirstOrDefault(x => x.Recommended && !x.Surrogate && !x.Nullable);
                        if (rec is not null) o.BusinessKeys[t.Table] = rec.Columns;
                    }
                    if (string.IsNullOrWhiteSpace(o.Name)) o.Name = $"{cached.Value.Scope.Root} × {cached.Value.Scope.RootRequested} ({DateTime.Now:yyyy-MM-dd HH:mm})";
                    MappingProfile? profile = null;
                    if (b.ProfileId is { } pid) { var pr = await db.EtlMappingProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == pid, ct); profile = pr is null ? null : MappingProfile.FromJson(pr.ProfileJson); }
                    var (plan, notes) = EntityPlanBuilder.Build(cached.Value.Scope, cached.Value.Source, b.Destination, s, o, profile);
                    var created = await svc.CreateRunAsync(plan, b.DryRun, User(http), ct); if (created.Error is not null) return Results.BadRequest(new { error = created.Error });
                    var runId = (Guid)created.Data!.GetType().GetProperty("id")!.GetValue(created.Data)!;
                    if (b.SavePlan && !await db.MigrationPlans.AnyAsync(p => p.Name == plan.Name, ct)) { db.MigrationPlans.Add(new MigrationPlanRow { Name = plan.Name, PlanJson = plan.ToJson(), UpdatedBy = User(http) }); await db.SaveChangesAsync(ct); }
                    return Results.Ok(new { runId, notes, plan = new { plan.Name, plan.Mode, tables = plan.Tables.Select(t => new { t.Table, t.DestTable, t.Strategy, t.Identity, t.NaturalKey, rows = t.Keys.Count }) } });
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { return Fail(ex); }
            }
        });

        api.MapPost("/entity/verification-script", async (EntityRunBody b, EndpointResolver r, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var cached = ScopeCache.Get(b.Token, User(http)); if (cached is null) return Results.BadRequest(new { error = "The selection expired. Find the related rows again." });
            var (c, err) = await Open(cached.Value.Source, r, ct); if (c is null) return Results.BadRequest(new { error = err });
            await using (c)
            {
                var s = await SchemaSnapshot.ReadAsync(c, false, ct);
                var (plan, _) = EntityPlanBuilder.Build(cached.Value.Scope, cached.Value.Source, b.Destination ?? new PlanEndpoint(), s, b.Options ?? new EntityPlanBuilder.Options(), null);
                var expected = new Dictionary<string, (string[], List<object?[]>)>(StringComparer.OrdinalIgnoreCase);
                foreach (var tp in plan.Tables)
                {
                    var t = s.Find(tp.Table)!; var match = tp.Identity == IdentityModes.Remap && tp.NaturalKey.Length > 0 ? tp.NaturalKey : t.PrimaryKey;
                    var vals = new List<object?[]>(); var pk = t.PrimaryKey.Select(k => t.Columns.First(x => x.Name.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList();
                    foreach (var chunk in tp.Keys.Chunk(Math.Max(1, 2000 / pk.Count)))
                    {
                        var ps = new List<SqlParameter>(); var rows = new List<string>(); var n = 0;
                        foreach (var key in chunk) { var vs = new List<string>(); for (var i = 0; i < pk.Count; i++) { var name = "@k" + n++; ps.Add(KeyCodec.Param(name, key[i], pk[i])); vs.Add(name); } rows.Add("(" + string.Join(",", vs) + ")"); }
                        var on = string.Join(" AND ", pk.Select((p, i) => $"t.{SchemaSnapshot.Q(p.Name)} = s.k{i}"));
                        await using var cmd = new SqlCommand($"SELECT {string.Join(", ", match.Select(m => "CONVERT(nvarchar(450), t." + SchemaSnapshot.Q(m) + ")"))} FROM {SchemaSnapshot.Q(t.Schema, t.Name)} t WHERE EXISTS (SELECT 1 FROM (VALUES {string.Join(",", rows)}) s({string.Join(",", pk.Select((_, i) => "k" + i))}) WHERE {on})", c);
                        cmd.Parameters.AddRange(ps.ToArray()); await using var rd = await cmd.ExecuteReaderAsync(ct);
                        while (await rd.ReadAsync(ct)) vals.Add(Enumerable.Range(0, match.Length).Select(i => rd.IsDBNull(i) ? null : (object?)rd.GetString(i)).ToArray());
                    }
                    expected[tp.Table] = (match, vals);
                }
                return Results.Ok(new { script = VerificationScripts.Build(plan, expected) });
            }
        });

        // ------------------------------------------------------------ 9x -> 10x mapping
        api.MapPost("/mapping/recommend", async (PairBody b, EndpointResolver r, CancellationToken ct) =>
        {
            var (sc, e1) = await Open(b.Source, r, ct); if (sc is null) return Results.BadRequest(new { error = "Source: " + e1 });
            var (dc, e2) = await Open(b.Destination, r, ct); if (dc is null) { await sc.DisposeAsync(); return Results.BadRequest(new { error = "Destination: " + e2 }); }
            await using (sc) await using (dc)
            {
                try { var p = SchemaMapper.Recommend(await CatalogInfo.ReadAsync(sc, ct), await CatalogInfo.ReadAsync(dc, ct), $"{b.Source!.Database} to {b.Destination!.Database}"); return Results.Ok(p); }
                catch (Exception ex) when (ex is not OperationCanceledException) { return Fail(ex); }
            }
        });
        api.MapGet("/mapping/profiles", async (AppDbContext db, CancellationToken ct) => Results.Ok((await db.EtlMappingProfiles.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct)).Select(p => new { id = p.Id, name = p.Name, updatedBy = p.UpdatedBy, updatedUtc = p.UpdatedUtc, profile = MappingProfile.FromJson(p.ProfileJson) })));
        api.MapPut("/mapping/profiles", async (ProfileBody b, AppDbContext db, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            if (b.Profile is null || string.IsNullOrWhiteSpace(b.Profile.Name) || b.Profile.Name.Length > 100) return Results.BadRequest(new { error = "Give the profile a name." });
            var name = b.Profile.Name.Trim(); if (await db.EtlMappingProfiles.AnyAsync(p => p.Name == name && p.Id != (b.Id ?? 0), ct)) return Results.BadRequest(new { error = "Another profile has that name." });
            foreach (var t in b.Profile.Tables) foreach (var c in t.Columns) if (!TransformSql.IsValid(c.Transform)) return Results.BadRequest(new { error = $"{t.Source}.{c.Dest}: the transform is not understood." });
            var row = b.Id is null ? null : await db.EtlMappingProfiles.FirstOrDefaultAsync(p => p.Id == b.Id, ct);
            if (row is null) { row = new EtlMappingProfile(); db.EtlMappingProfiles.Add(row); }
            b.Profile.Name = name; row.Name = name; row.ProfileJson = b.Profile.ToJson(); row.UpdatedBy = User(http); row.UpdatedUtc = DateTime.UtcNow; await db.SaveChangesAsync(ct);
            await audit.WriteAsync(User(http), null, null, "EtlMappingProfile", null, true, 0, $"Saved mapping profile '{name}' ({b.Profile.Tables.Count} tables)"); return Results.Ok(new { ok = true, id = row.Id });
        });
        api.MapDelete("/mapping/profiles/{id:int}", async (int id, AppDbContext db, CancellationToken ct) => { var row = await db.EtlMappingProfiles.FirstOrDefaultAsync(p => p.Id == id, ct); if (row is null) return Results.NotFound(); db.EtlMappingProfiles.Remove(row); await db.SaveChangesAsync(ct); return Results.Ok(new { ok = true }); });

        // ------------------------------------------------------------ row count & data verification
        api.MapPost("/verify", async (VerificationRequest b, EndpointResolver r, AppDbContext db, MonitorAuditor audit, ReportScheduler.Services.Operations.OperationTracker tracker, HttpContext http, CancellationToken ct) =>
        {
            var s = await r.ResolveAsync(b.Source, ct); var d = await r.ResolveAsync(b.Destination, ct); if (s is null || d is null) return Results.BadRequest(new { error = "Choose the source and the destination." });
            if (b.Mode is not ("metadata" or "exact")) return Results.BadRequest(new { error = "Choose fast or exact counts." });
            using var op = tracker.BeginFor(http, "etl-verify", "Verifying row counts and data", "migration");
            try
            {
                var rows = await VerificationService.RunAsync(b, s, d, t => op.Report(message: "Checking " + t), ct);
                var run = new EtlVerificationRun { Source = $"{s.Server} / {s.Database}", Destination = $"{d.Server} / {d.Database}", Mode = b.Mode + (b.RowLevel ? "+rows" : "") + (b.ForeignKeys ? "+fk" : ""), Tables = rows.Count, Mismatches = rows.Count(x => x.Status != "match"), ResultJson = JsonSerializer.Serialize(rows, CsvImportService.Json), RunBy = User(http) };
                db.EtlVerificationRuns.Add(run); await db.SaveChangesAsync(ct);
                await audit.WriteAsync(User(http), null, b.Destination?.Database, "EtlVerify", null, run.Mismatches == 0, rows.Count, $"Verification #{run.Id}: {rows.Count} table(s), {run.Mismatches} mismatch(es), {run.Mode}");
                return Results.Ok(new { id = run.Id, rows });
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { op.Fail(ex.Message); return Fail(ex); }
        });
        api.MapGet("/verify/history", async (AppDbContext db, CancellationToken ct) => Results.Ok(await db.EtlVerificationRuns.AsNoTracking().OrderByDescending(v => v.RunUtc).Take(100).Select(v => new { v.Id, v.Source, v.Destination, v.Mode, v.Tables, v.Mismatches, v.RunBy, v.RunUtc }).ToListAsync(ct)));
        api.MapGet("/verify/{id:int}", async (int id, AppDbContext db, CancellationToken ct) => { var v = await db.EtlVerificationRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); return v is null ? Results.NotFound() : Results.Ok(new { v.Id, v.Source, v.Destination, v.Mode, v.RunUtc, v.RunBy, rows = JsonSerializer.Deserialize<JsonElement>(v.ResultJson) }); });
        api.MapGet("/verify/{id:int}/export", async (int id, string? format, AppDbContext db, CancellationToken ct) =>
        {
            var v = await db.EtlVerificationRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (v is null) return Results.NotFound();
            var rows = JsonSerializer.Deserialize<List<CountRow>>(v.ResultJson, CsvImportService.Json) ?? new();
            var header = new[] { "Source", "Destination", "Table", "Destination table", "Source rows", "Destination rows", "Scoped source", "Scoped destination", "Difference", "Status", "Mode", "Checked (UTC)", "Note" };
            var data = rows.Select(x => new object?[] { v.Source, v.Destination, x.Table, x.DestTable, x.SourceCount, x.DestinationCount, x.ScopedSource, x.ScopedDestination, x.Difference, x.Status, x.Mode, x.CheckedUtc.ToString("u"), x.Note + (x.ForeignKeyNotes.Count > 0 ? " " + string.Join(" ", x.ForeignKeyNotes) : "") });
            return format == "xlsx" ? Results.File(SafeCsv.Excel("Verification", header, data), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"verification-{id}.xlsx")
                                    : Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(SafeCsv.Write(header, data))).ToArray(), "text/csv", $"verification-{id}.csv");
        });

        // ------------------------------------------------------------ CSV import studio
        api.MapPost("/csv/upload", async (HttpContext http, string? name, CsvImportService svc, AppDbContext db, CancellationToken ct) =>
        {
            CsvImportService.Policy.MaxBytes = (await EtlSettings.LoadAsync(db, ct)).Csv.MaxBytes;
            try { var (row, a) = await svc.UploadAsync(http.Request.Body, name ?? "upload.csv", http.Request.ContentLength, User(http), ct); return Results.Ok(new { id = row.Id, state = row.State, analysis = a }); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        api.MapPost("/csv/{id:int}/reanalyze", async (int id, CsvReanalyzeBody b, CsvImportService svc, CancellationToken ct) =>
        {
            char? d = b.Delimiter switch { "tab" => '\t', null or "" => null, var x => x[0] };
            var a = await svc.ReanalyzeAsync(id, d, b.HasHeader, b.Encoding, ct); return a is null ? Results.NotFound(new { error = "The upload is no longer available." }) : Results.Ok(new { analysis = a });
        });
        api.MapPost("/csv/{id:int}/destination", async (int id, CsvCheckBody b, EndpointResolver r, CancellationToken ct) =>
        {
            if (CsvDdl.ValidateName(b.Table) is { } e1) return Results.BadRequest(new { error = "Table name: " + e1 });
            if (CsvDdl.ValidateName(b.Schema ?? "dbo") is { } e2) return Results.BadRequest(new { error = "Schema: " + e2 });
            var (c, err) = await Open(b.Destination, r, ct); if (c is null) return Results.BadRequest(new { error = err });
            await using (c)
            {
                var s = await SchemaSnapshot.ReadAsync(c, false, ct); var t = s.Find((b.Schema ?? "dbo") + "." + b.Table);
                var versioned = b.Table!; for (var i = 2; s.Find((b.Schema ?? "dbo") + "." + versioned) is not null && i < 1000; i++) versioned = b.Table + "_v" + i;
                return Results.Ok(new { exists = t is not null, rows = t?.Rows, columns = t?.Columns.Select(x => new { name = x.Name, type = x.Display }), versionedName = versioned, canWrite = true });
            }
        });
        api.MapPost("/csv/{id:int}/import", async (int id, CsvImportRequest b, CsvImportService svc, HttpContext http, CancellationToken ct) =>
        {
            var err = await svc.StartAsync(id, b, User(http), ct); return err is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = err });
        });
        api.MapGet("/csv", async (AppDbContext db, CancellationToken ct) => Results.Ok(await db.EtlCsvImports.AsNoTracking().OrderByDescending(x => x.CreatedUtc).Take(100).Select(x => new { x.Id, x.FileName, x.FileBytes, x.FileSha256, x.Destination, x.TableName, x.State, x.TotalRows, x.ValidRows, x.RejectedRows, x.InsertedRows, x.FailedRows, x.DestinationCount, x.DurationMs, x.SecurityResult, x.ImportedBy, x.CreatedUtc }).ToListAsync(ct)));
        api.MapGet("/csv/{id:int}", async (int id, AppDbContext db, CancellationToken ct) =>
        {
            var x = await db.EtlCsvImports.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct); if (x is null) return Results.NotFound();
            return Results.Ok(new { x.Id, x.FileName, x.FileBytes, x.FileSha256, x.Destination, x.TableName, x.State, x.TotalRows, x.ValidRows, x.RejectedRows, x.InsertedRows, x.FailedRows, x.DestinationCount, x.DurationMs, x.SecurityResult, x.ImportedBy, x.CreatedUtc, result = x.ResultJson is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(x.ResultJson) });
        });

        // ------------------------------------------------------------ scheduler & settings
        api.MapGet("/schedules", async (AppDbContext db, CancellationToken ct) => Results.Ok(await db.EtlSchedules.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct)));
        api.MapPut("/schedules", async (ScheduleBody b, EtlScheduleService svc, HttpContext http, CancellationToken ct) =>
        {
            var (err, id) = await svc.SaveAsync(new EtlSchedule { Id = b.Id, Name = b.Name ?? "", PlanId = b.PlanId, Cron = b.Cron ?? "", TimeZoneId = b.TimeZoneId ?? "UTC", Enabled = b.Enabled }, User(http), ct);
            return err is null ? Results.Ok(new { ok = true, id }) : Results.BadRequest(new { error = err });
        });
        api.MapPost("/schedules/{id:int}/approve", async (int id, TypedBody b, EtlScheduleService svc, HttpContext http, CancellationToken ct) => { var err = await svc.ApproveAsync(id, b.TypedDatabase, User(http), ct); return err is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = err }); });
        api.MapPost("/schedules/{id:int}/run-now", (int id, Hangfire.IBackgroundJobClient jobs) => { jobs.Enqueue<EtlScheduleJob>(j => j.RunAsync(id, CancellationToken.None)); return Results.Ok(new { ok = true }); });
        api.MapDelete("/schedules/{id:int}", async (int id, AppDbContext db, Hangfire.IRecurringJobManager rec, CancellationToken ct) => { var s = await db.EtlSchedules.FirstOrDefaultAsync(x => x.Id == id, ct); if (s is null) return Results.NotFound(); db.EtlSchedules.Remove(s); await db.SaveChangesAsync(ct); rec.RemoveIfExists(EtlScheduleService.JobId(id)); return Results.Ok(new { ok = true }); });
        api.MapGet("/settings", async (AppDbContext db, CancellationToken ct) => Results.Ok(await EtlSettings.LoadAsync(db, ct)));
        api.MapPut("/settings", async (EtlSettings b, AppDbContext db, MonitorAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            if (b.Validate() is { } e) return Results.BadRequest(new { error = e });
            await EtlSettings.SaveAsync(db, b, User(http), ct); CsvImportService.Policy.MaxBytes = b.Csv.MaxBytes; CsvImportService.Policy.SqlLike = b.Csv.SqlLike; CsvImportService.Policy.Html = b.Csv.Html; CsvImportService.Policy.Formula = b.Csv.Formula; CsvImportService.Policy.MaxRows = b.Csv.MaxRows; CsvImportService.Policy.MaxColumns = b.Csv.MaxColumns;
            await audit.WriteAsync(User(http), null, null, "EtlSettings", null, true, 0, "ETL Studio settings saved"); return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------ overview
        api.MapGet("/overview", async (AppDbContext db, CancellationToken ct) => Results.Ok(new
        {
            runs = await db.MigrationRuns.AsNoTracking().OrderByDescending(r => r.CreatedUtc).Take(8).Select(r => new { r.Id, r.PlanName, r.Mode, r.DryRun, r.State, r.CreatedUtc }).ToListAsync(ct),
            counts = new { runs = await db.MigrationRuns.CountAsync(ct), running = await db.MigrationRuns.CountAsync(r => r.State == "running" || r.State == "queued", ct), plans = await db.MigrationPlans.CountAsync(ct), connections = await db.MigrationConnections.CountAsync(ct), profiles = await db.EtlMappingProfiles.CountAsync(ct), imports = await db.EtlCsvImports.CountAsync(ct), schedules = await db.EtlSchedules.CountAsync(ct), verifications = await db.EtlVerificationRuns.CountAsync(ct) }
        }));
    }
}
