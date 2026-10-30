using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Migration;

namespace ReportScheduler.Services.Profiler;

public sealed record TargetBody(string? Ref, string? Database, string? Environment, string? Notes);
public sealed record MapBody(string? Entity, string? Operation, string? Kind, string? Pattern, string? Notes);
public sealed record StartBody(int TargetId, string? Name, string? Mode, string[]? Procedures, string[]? FocusProcedures, int[]? EntityMapIds, bool EntityTags, string? AppName, string? Login, int? SessionId, string? Correlation, int Minutes, int MaxEvents, double MinDurationMs, bool CollectPlans, bool IncludeSql = false);
public sealed record SaveBody(string? Name);
public sealed record ClientEvent(string? Correlation, string? Outcome, string? Message);
public sealed record AnalyzeBody(int TargetId, string? Procedure, long? SessionId);
public sealed record CreateFixBody(long AnalysisId, long[]? FindingIds, long? CallId = null);
public sealed record QuickBody(string? Ref, string? Database);
public sealed record CandidateBody(string? Definition, string? Explanation);
public sealed record CaseBody(string? Name, JsonElement? Params, string? CheckQuery, bool OrderSensitive, bool RollbackAfterRun = true, string? Notes = null);
public sealed record TestBody(int TestTargetId);
public sealed record ReviewBody(string? Action, string? Note);
public sealed record ConfirmBody(string? Database, string? Environment, string? Note);

/// <summary>Backend of SQL Profiler, SP Diagnostics, Fix Review and Fix History. Every handler checks its own permission (<see cref="ProfilerRights"/>).</summary>
public static partial class ProfilerApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,100}$")] private static partial Regex NameRx();
    [GeneratedRegex(@"^[0-9a-fA-F]{16}$")] private static partial Regex FpRx();

    private static IResult Denied(string what) => Results.Json(new { error = $"Your account does not allow {what}. Ask an administrator for the profiler permission." }, statusCode: 403);
    private static string? User(HttpContext h) => h.User.Identity?.Name;

    public static void MapProfilerApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/profiler").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            if (!ProfilerRights.Has(http.User, ProfilerRights.View)) return Denied("the SQL profiler");
            if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (SqlException ex) { return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) }); }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        api.MapGet("/me", (HttpContext h) => Results.Ok(ProfilerRights.All.ToDictionary(p => p, p => ProfilerRights.Has(h.User, p))));
        api.MapGet("/badge", async (AppDbContext db, CancellationToken ct) => Results.Ok(new { awaitingReview = await db.ProfilerFixes.CountAsync(f => f.State == FixState.AwaitingReview, ct) }));

        // ------------------------------------------------------------ connections, databases, targets
        api.MapGet("/connections", async (AppDbContext db, MonitorTargets targets, MigrationConnectionStore saved, CancellationToken ct) =>
        {
            var list = new List<object>();
            if (await targets.GetAsync(MonitorTargets.SchedulerDbId, ct) is { } own) list.Add(new { @ref = "m:0", name = own.Name + " (its server)", group = "Registered servers", host = own.Server });
            foreach (var t in await db.TargetDatabases.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync(ct))
                if (await targets.GetAsync(t.Id, ct) is { } tt) list.Add(new { @ref = "m:" + t.Id, name = tt.Name, group = "Registered servers", host = tt.Server });
            foreach (var c in await saved.ListAsync(ct)) { var o = JsonSerializer.SerializeToElement(c, Json); list.Add(new { @ref = o.GetProperty("ref").GetString(), name = o.GetProperty("name").GetString(), group = "Saved connections", host = o.GetProperty("summary").GetString() }); }
            return Results.Ok(list);
        });

        api.MapGet("/databases", async (string? @ref, ProfilerConnections conns, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture) && !ProfilerRights.Has(h.User, ProfilerRights.Analyze)) return Denied("browsing databases");
            await using var c = await conns.OpenAsync(@ref ?? "", null, ct);
            var list = new List<string>();
            await using var cmd = new SqlCommand("IF CAST(SERVERPROPERTY('EngineEdition') AS int) = 5 AND DB_NAME() <> N'master' SELECT DB_NAME() ELSE SELECT name FROM sys.databases WHERE state = 0 AND database_id > 4 ORDER BY name", c);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
            return Results.Ok(list);
        });

        api.MapGet("/targets", async (AppDbContext db, ProfilerConnections conns, CancellationToken ct) =>
        {
            var rows = await db.ProfilerTargets.AsNoTracking().OrderBy(t => t.DatabaseName).ToListAsync(ct);
            var list = new List<object>();
            foreach (var t in rows) list.Add(new { t.Id, t.ConnRef, t.DatabaseName, t.Environment, t.Notes, server = await conns.ServerNameAsync(t.ConnRef, ct) ?? "(connection removed)" });
            return Results.Ok(list);
        });

        api.MapPost("/targets", async (TargetBody b, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture) && !ProfilerRights.Has(h.User, ProfilerRights.Analyze)) return Denied("adding databases");
            if (!ProfilerConnections.IsValidRef(b.Ref)) return Results.BadRequest(new { error = "Choose an existing connection." });
            if (!MonitorTargets.IsValidDatabaseName(b.Database)) return Results.BadRequest(new { error = "Choose a database." });
            var env = ProfilerEnvironments.Normalize(b.Environment);
            if (env is null) return Results.BadRequest(new { error = "Choose the environment: Development, Test, Staging or Production." });
            var row = await db.ProfilerTargets.FirstOrDefaultAsync(t => t.ConnRef == b.Ref && t.DatabaseName == b.Database!.Trim(), ct);
            if (row is null) { row = new ProfilerTarget { ConnRef = b.Ref!, DatabaseName = b.Database!.Trim(), Environment = env, CreatedBy = User(h), CreatedUtc = DateTime.UtcNow }; db.ProfilerTargets.Add(row); }
            else if (row.Environment != env)
            {
                // the label decides where tests may run and what confirmation applying needs: only deployers may change it
                if (!ProfilerRights.Has(h.User, ProfilerRights.Deploy)) return Denied("changing a database's environment label");
                row.Environment = env;
            }
            row.Notes = string.IsNullOrWhiteSpace(b.Notes) ? row.Notes : ProfilerText.Clip(b.Notes.Trim(), 500);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { row.Id, row.Environment });
        });

        // Opened from a database tab: find or register that database (environment from the DBA profile of the server, else Production).
        api.MapPost("/quick", async (QuickBody b, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerConnections.IsValidRef(b.Ref) || !MonitorTargets.IsValidDatabaseName(b.Database)) return Results.BadRequest(new { error = "Unknown database." });
            var name = b.Database!.Trim();
            var row = await db.ProfilerTargets.FirstOrDefaultAsync(t => t.ConnRef == b.Ref && t.DatabaseName == name, ct);
            if (row is null)
            {
                if (!ProfilerRights.Has(h.User, ProfilerRights.Capture) && !ProfilerRights.Has(h.User, ProfilerRights.Analyze)) return Denied("adding databases");
                string? env = null;
                if (b.Ref!.StartsWith("m:") && int.TryParse(b.Ref.AsSpan(2), out var tid))
                    env = ProfilerEnvironments.Normalize((await db.DbaTargetProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.TargetId == tid, ct))?.Environment);
                row = new ProfilerTarget { ConnRef = b.Ref!, DatabaseName = name, Environment = env ?? "Production", CreatedBy = User(h), CreatedUtc = DateTime.UtcNow, Notes = env is null ? "Environment assumed Production (no label on the server); change it on SQL Profiler if this is not production." : null };
                db.ProfilerTargets.Add(row); await db.SaveChangesAsync(ct);
            }
            return Results.Ok(new { row.Id, row.Environment });
        });

        api.MapPost("/targets/{id:int}/check", async (int id, AppDbContext db, ProfilerConnections conns, CancellationToken ct) =>
        {
            var t = await db.ProfilerTargets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (t is null) return Results.NotFound();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await using var c = await conns.OpenAsync(t, ct);
            var cap = await XeDiscovery.DiscoverAsync(c, ct);
            return Results.Ok(new
            {
                ms = sw.ElapsedMilliseconds, cap.Platform, cap.Version, cap.DatabaseName, cap.Compatibility, scope = cap.DatabaseScoped ? "database" : "server", cap.CanCreateSession, cap.CanReadState, cap.CanViewDefinition,
                events = cap.Events.OrderBy(x => x), actions = cap.Actions.OrderBy(x => x), cap.QueryStore, cap.Problems, cap.Notes, ok = cap.Problems.Count == 0, cap.Login, cap.DatabaseUser, grantScript = cap.GrantScript()
            });
        });

        api.MapGet("/targets/{id:int}/procedures", async (int id, string? q, AppDbContext db, ProfilerConnections conns, CancellationToken ct) =>
        {
            var t = await db.ProfilerTargets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (t is null) return Results.NotFound();
            await using var c = await conns.OpenAsync(t, ct);
            return Results.Ok(await XeDiscovery.ListProceduresAsync(c, q, ct));
        });

        api.MapPost("/targets/{id:int}/cleanup", async (int id, AppDbContext db, CaptureService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture)) return Denied("capture cleanup");
            var t = await db.ProfilerTargets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (t is null) return Results.NotFound();
            var dropped = await svc.CleanupAsync(t, ct);
            return Results.Ok(new { dropped, note = "Only sessions named VishAi_Prof_* that this application is not running were removed. Other event sessions (system_health, DBA sessions) are never touched." });
        });

        // ------------------------------------------------------------ entity mappings
        api.MapGet("/targets/{id:int}/maps", async (int id, AppDbContext db, CancellationToken ct) => Results.Ok(await db.ProfilerEntityMaps.AsNoTracking().Where(m => m.TargetId == id).OrderBy(m => m.Entity).ThenBy(m => m.Operation).ToListAsync(ct)));
        api.MapPost("/targets/{id:int}/maps", async (int id, MapBody b, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture)) return Denied("editing entity mappings");
            if (!await db.ProfilerTargets.AnyAsync(t => t.Id == id, ct)) return Results.NotFound();
            if (!NameRx().IsMatch(b.Entity ?? "") || !NameRx().IsMatch(b.Operation ?? "")) return Results.BadRequest(new { error = "Entity and operation: letters, digits, '_', '.', '-' (up to 100)." });
            var kind = b.Kind?.Trim().ToLowerInvariant(); var pattern = b.Pattern?.Trim() ?? "";
            var err = kind switch
            {
                "procedure" => ProfilerText.SplitName(pattern) is null ? "Procedure mapping: give schema.name." : null,
                "text" => pattern.Length is < 6 or > 200 ? "Text mapping: give a distinctive piece of the query (6 to 200 characters), for example 'FROM dbo.Orders o WHERE o.OrderId ='." : null,
                "fingerprint" => FpRx().IsMatch(pattern) ? null : "Fingerprint mapping: the 16-character fingerprint shown on a captured call.",
                _ => "Kind must be procedure, text or fingerprint."
            };
            if (err is not null) return Results.BadRequest(new { error = err });
            var row = new ProfilerEntityMap { TargetId = id, Entity = b.Entity!, Operation = b.Operation!, Kind = kind!, Pattern = pattern, Notes = ProfilerText.Clip(b.Notes, 500), Enabled = true, CreatedBy = User(h), CreatedUtc = DateTime.UtcNow };
            db.ProfilerEntityMaps.Add(row); await db.SaveChangesAsync(ct);
            return Results.Ok(row);
        });
        api.MapDelete("/maps/{id:int}", async (int id, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture)) return Denied("editing entity mappings");
            await db.ProfilerEntityMaps.Where(m => m.Id == id).ExecuteDeleteAsync(ct);
            return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------ capture sessions
        api.MapGet("/sessions", async (int? targetId, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.ProfilerSessions.AsNoTracking().AsQueryable();
            if (targetId is int t) q = q.Where(s => s.TargetId == t);
            var rows = await q.OrderByDescending(s => s.Id).Take(200).ToListAsync(ct);
            return Results.Ok(rows.Select(SessionDto));
        });

        api.MapPost("/sessions", async (StartBody b, CaptureService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture)) return Denied("starting a capture");
            var scope = new CaptureScope
            {
                Mode = b.Mode == "focused" ? "focused" : "standard", FocusProcedures = (b.FocusProcedures ?? Array.Empty<string>()).ToList(), EntityMapIds = (b.EntityMapIds ?? Array.Empty<int>()).ToList(),
                EntityTags = b.EntityTags, IncludeSql = b.IncludeSql, AppName = b.AppName, Login = b.Login, SessionId = b.SessionId, Correlation = b.Correlation, Minutes = b.Minutes <= 0 ? 15 : b.Minutes, MaxEvents = b.MaxEvents,
                MinDurationUs = (long)Math.Max(0, b.MinDurationMs * 1000), CollectPlans = b.CollectPlans
            };
            var (s, error, notes) = await svc.StartAsync(b.TargetId, b.Name, scope, (b.Procedures ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList(), User(h), ct);
            return s is null ? Results.BadRequest(new { error, notes }) : Results.Ok(new { session = SessionDto(s), notes });
        });

        api.MapGet("/sessions/{id:long}", async (long id, AppDbContext db, CancellationToken ct) =>
        {
            var s = await db.ProfilerSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return s is null ? Results.NotFound() : Results.Ok(new { session = SessionDto(s), scope = CaptureService.ScopeOf(s), ddl = s.DdlText });
        });

        api.MapPost("/sessions/{id:long}/stop", async (long id, AppDbContext db, CaptureService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture)) return Denied("stopping a capture");
            var s = await db.ProfilerSessions.FirstOrDefaultAsync(x => x.Id == id, ct); if (s is null) return Results.NotFound();
            await svc.StopAsync(s, "Stopped by " + User(h), User(h), ct);
            return Results.Ok(SessionDto(s));
        });

        api.MapPost("/sessions/{id:long}/save", async (long id, SaveBody b, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture)) return Denied("saving a capture");
            var s = await db.ProfilerSessions.FirstOrDefaultAsync(x => x.Id == id, ct); if (s is null) return Results.NotFound();
            s.Saved = true; if (!string.IsNullOrWhiteSpace(b.Name)) s.Name = ProfilerText.Clip(b.Name.Trim(), 150);
            await db.SaveChangesAsync(ct);
            return Results.Ok(SessionDto(s));
        });

        api.MapDelete("/sessions/{id:long}", async (long id, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture)) return Denied("deleting a capture");
            var s = await db.ProfilerSessions.FirstOrDefaultAsync(x => x.Id == id, ct); if (s is null) return Results.NotFound();
            if (s.State is "Running" or "Starting" or "Stopping") return Results.BadRequest(new { error = "Stop the capture first." });
            await db.ProfilerEvents.Where(e => e.SessionId == id).ExecuteDeleteAsync(ct);
            await db.ProfilerCalls.Where(e => e.SessionId == id).ExecuteDeleteAsync(ct);
            db.ProfilerSessions.Remove(s); await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/sessions/{id:long}/calls", async (long id, string? status, string? q, string? source, string? correlation, string? sort, string? dir, int? page, int? size, double? minMs, string? since, AppDbContext db, CancellationToken ct) =>
        {
            var s = await db.ProfilerSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (s is null) return Results.NotFound();
            var scope = CaptureService.ScopeOf(s);
            var minUs = minMs is double m ? (long)(m * 1000) : scope.MinDurationUs;
            var all = db.ProfilerCalls.AsNoTracking().Where(c => c.SessionId == id);
            if (!string.IsNullOrWhiteSpace(status)) all = all.Where(c => c.Status == status);
            if (!string.IsNullOrWhiteSpace(source)) all = all.Where(c => c.Source == source);
            if (!string.IsNullOrWhiteSpace(correlation)) all = all.Where(c => c.Correlation == correlation);
            if (!string.IsNullOrWhiteSpace(q)) { var t = q.Trim(); all = all.Where(c => (c.SchemaName + "." + c.ProcName).Contains(t) || (c.Entity + "." + c.Operation).Contains(t) || (c.Path ?? "").Contains(t) || (c.App ?? "").Contains(t) || (c.Login ?? "").Contains(t) || (c.ErrorSummary ?? "").Contains(t) || (c.Correlation ?? "").Contains(t)); }
            if (DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var sinceUtc)) all = all.Where(c => c.Utc > sinceUtc);
            // fast successful calls are hidden only from the view (counted), never discarded; failures, cancellations and incomplete calls always show
            var hidden = minUs > 0 ? await all.CountAsync(c => c.Status == CallStatus.Completed && c.DurationUs < minUs, ct) : 0;
            var view = minUs > 0 ? all.Where(c => c.Status != CallStatus.Completed || c.DurationUs == null || c.DurationUs >= minUs) : all;
            var total = await view.CountAsync(ct);
            var desc = dir != "asc";
            view = (sort ?? "utc") switch
            {
                "duration" => desc ? view.OrderByDescending(c => c.DurationUs) : view.OrderBy(c => c.DurationUs),
                "cpu" => desc ? view.OrderByDescending(c => c.CpuUs) : view.OrderBy(c => c.CpuUs),
                "reads" => desc ? view.OrderByDescending(c => c.Reads) : view.OrderBy(c => c.Reads),
                "writes" => desc ? view.OrderByDescending(c => c.Writes) : view.OrderBy(c => c.Writes),
                "rows" => desc ? view.OrderByDescending(c => c.Rows) : view.OrderBy(c => c.Rows),
                "proc" => desc ? view.OrderByDescending(c => c.SchemaName + "." + c.ProcName + c.Entity) : view.OrderBy(c => c.SchemaName + "." + c.ProcName + c.Entity),
                "status" => desc ? view.OrderByDescending(c => c.Status) : view.OrderBy(c => c.Status),
                _ => desc ? view.OrderByDescending(c => c.Utc).ThenByDescending(c => c.Id) : view.OrderBy(c => c.Utc).ThenBy(c => c.Id)
            };
            var sz = Math.Clamp(size ?? 50, 10, 200); var pg = Math.Max(1, page ?? 1);
            var rows = await view.Skip((pg - 1) * sz).Take(sz).Select(c => new
            {
                c.Id, c.Utc, c.Source, c.SchemaName, c.ProcName, c.Entity, c.Operation, c.EntityBasis, c.Correlation, c.DurationUs, c.CpuUs, c.Reads, c.Writes, c.Rows, c.MetricBasis, c.Status, c.ErrorSummary,
                c.App, c.Login, c.Spid, c.NestedCalls, c.Statements, c.Fingerprint, c.Path
            }).ToListAsync(ct);
            var counts = await all.GroupBy(c => c.Status).Select(g => new { status = g.Key, n = g.Count() }).ToListAsync(ct);
            return Results.Ok(new { total, hidden, page = pg, size = sz, rows, counts, session = SessionDto(s) });
        });

        api.MapGet("/sessions/{id:long}/groups", async (long id, AppDbContext db, CancellationToken ct) =>
        {
            var calls = await db.ProfilerCalls.AsNoTracking().Where(c => c.SessionId == id).Select(c => new { key = c.Source == "procedure" ? c.SchemaName + "." + c.ProcName : c.Entity + "." + c.Operation, c.Source, c.Entity, c.Operation, c.Status, c.DurationUs, c.CpuUs, c.Reads }).ToListAsync(ct);
            return Results.Ok(calls.GroupBy(c => (c.key, c.Source)).Select(g =>
            {
                var d = g.Where(x => x.DurationUs is not null).Select(x => x.DurationUs!.Value).OrderBy(x => x).ToList();
                return new
                {
                    key = g.Key.key, source = g.Key.Source, entity = g.Select(x => x.Entity).FirstOrDefault(x => x is not null), calls = g.Count(), failed = g.Count(x => x.Status == CallStatus.Failed),
                    cancelled = g.Count(x => x.Status is CallStatus.Cancelled or CallStatus.TimedOut), incomplete = g.Count(x => x.Status is CallStatus.Incomplete or CallStatus.Running),
                    medianUs = d.Count == 0 ? (long?)null : d[d.Count / 2], maxUs = d.Count == 0 ? (long?)null : d[^1], cpuUs = g.Sum(x => x.CpuUs ?? 0), reads = g.Sum(x => x.Reads ?? 0)
                };
            }).OrderByDescending(x => x.calls));
        });

        api.MapGet("/sessions/{id:long}/calls/{callId:long}", async (long id, long callId, bool? raw, AppDbContext db, ProfilerConnections conns, ConnectionProtector protector, HttpContext h, CancellationToken ct) =>
        {
            var call = await db.ProfilerCalls.AsNoTracking().FirstOrDefaultAsync(c => c.Id == callId && c.SessionId == id, ct); if (call is null) return Results.NotFound();
            var s = await db.ProfilerSessions.AsNoTracking().FirstAsync(x => x.Id == id, ct);
            using var detail = JsonDocument.Parse(call.DetailJson ?? "{}");
            var ids = new List<long>();
            if (detail.RootElement.TryGetProperty("events", out var ev)) ids.AddRange(ev.EnumerateArray().Select(x => x.GetInt64()));
            if (detail.RootElement.TryGetProperty("statements", out var st)) ids.AddRange(st.EnumerateArray().Select(x => x.GetInt64()));
            var events = await db.ProfilerEvents.AsNoTracking().Where(e => e.SessionId == id && ids.Contains(e.Id)).OrderBy(e => e.ActivitySeq).ThenBy(e => e.Seq).ToListAsync(ct);
            var canRaw = raw == true && ProfilerRights.Has(h.User, ProfilerRights.Capture);
            string? rawText = null;
            if (canRaw)
            {
                var rpcId = detail.RootElement.TryGetProperty("rpcEventId", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt64() : 0;
                var rpc = events.FirstOrDefault(e => e.Id == rpcId);
                if (rpc?.StatementProtected is { } p) try { rawText = protector.Unprotect(p); } catch (System.Security.Cryptography.CryptographicException) { rawText = null; }
            }
            object? parameters = null;
            if (call.Source == "procedure" && call.SchemaName is not null)
            {
                try
                {
                    var t = await db.ProfilerTargets.AsNoTracking().FirstAsync(x => x.Id == s.TargetId, ct);
                    await using var c = await conns.OpenAsync(t, ct);
                    var list = new List<object>();
                    await using var cmd = new SqlCommand("SELECT p.name, TYPE_NAME(p.user_type_id), p.max_length, p.is_output, p.has_default_value FROM sys.parameters p WHERE p.object_id = OBJECT_ID(@n) AND p.parameter_id > 0 ORDER BY p.parameter_id", c);
                    cmd.Parameters.AddWithValue("@n", ProfilerText.Quote(call.SchemaName, call.ProcName!));
                    await using var rd = await cmd.ExecuteReaderAsync(ct);
                    while (await rd.ReadAsync(ct)) list.Add(new { name = rd.GetString(0), type = rd.GetString(1), maxLength = rd.GetInt16(2), direction = rd.GetBoolean(3) ? "input/output" : "input", hasDefault = rd.GetBoolean(4) });
                    parameters = new { source = "procedure metadata (sys.parameters, read now)", list };
                }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException) { parameters = new { source = "unavailable", error = MonitorService.FriendlyError(ex) }; }
            }
            return Results.Ok(new
            {
                call, detail = detail.RootElement.Clone(), parameters,
                values = new { redacted = call.ParamsRedacted, raw = rawText, note = call.ParamsRedacted is null ? "No parameter values were captured for this call (module events carry none; the RPC completion carries the values as sent)." : "Literals replaced by ? unless raw values are requested by someone with the capture permission." },
                events = events.Select(e => new { e.Id, e.Kind, e.Utc, e.ObjectName, e.DurationUs, e.CpuUs, e.Reads, e.Writes, e.Rows, e.Result, e.ErrorNumber, e.Severity, e.Message, e.Statement, e.Line, e.OffsetStart, e.QueryHash, e.PlanHandle, e.ActivitySeq })
            });
        });

        api.MapGet("/sessions/{id:long}/plan", async (long id, string? handle, AppDbContext db, ProfilerConnections conns, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture) && !ProfilerRights.Has(h.User, ProfilerRights.Analyze)) return Denied("reading plans");
            if (string.IsNullOrEmpty(handle) || !Regex.IsMatch(handle, "^0x[0-9A-Fa-f]{2,128}$")) return Results.BadRequest(new { error = "Bad plan handle." });
            var s = await db.ProfilerSessions.AsNoTracking().FirstAsync(x => x.Id == id, ct);
            var t = await db.ProfilerTargets.AsNoTracking().FirstAsync(x => x.Id == s.TargetId, ct);
            await using var c = await conns.OpenAsync(t, ct);
            await using var cmd = new SqlCommand("SELECT CAST(query_plan AS nvarchar(max)) FROM sys.dm_exec_query_plan(CONVERT(varbinary(64), @h, 1))", c);
            cmd.Parameters.AddWithValue("@h", handle);
            var xml = await cmd.ExecuteScalarAsync(ct) as string;
            return xml is null ? Results.Ok(new { found = false, note = "The plan is no longer in the plan cache." })
                : Results.Ok(new { found = true, kind = "cached plan (estimated, no runtime values)", summary = FixTestRunner.Summarize(new List<string> { xml }), xml });
        });

        api.MapPost("/sessions/{id:long}/client-events", async (long id, ClientEvent[] events, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Capture)) return Denied("adding client outcomes");
            var n = 0;
            foreach (var e in events.Take(5000).Where(e => !string.IsNullOrWhiteSpace(e.Correlation)))
            {
                if (!string.Equals(e.Outcome, "timeout", StringComparison.OrdinalIgnoreCase)) continue;
                n += await db.ProfilerCalls.Where(c => c.SessionId == id && c.Correlation == e.Correlation && (c.Status == CallStatus.Cancelled || c.Status == CallStatus.Incomplete))
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.Status, CallStatus.TimedOut).SetProperty(c => c.ErrorSummary, "Timed out (reported by the client): " + ProfilerText.Clip(e.Message, 300)), ct);
            }
            return Results.Ok(new { updated = n, note = "Only calls the server saw as cancelled or incomplete are marked as timed out; a completed call is never changed by a client report." });
        });

        api.MapGet("/sessions/{id:long}/export", async (long id, string? format, AppDbContext db, CancellationToken ct) =>
        {
            var s = await db.ProfilerSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (s is null) return Results.NotFound();
            var rows = await db.ProfilerCalls.AsNoTracking().Where(c => c.SessionId == id).OrderBy(c => c.Utc).ToListAsync(ct);
            var safe = rows.Select(c => new { c.Utc, c.Source, procedure = c.SchemaName is null ? null : c.SchemaName + "." + c.ProcName, c.Entity, c.Operation, c.EntityBasis, c.Correlation, durationMs = c.DurationUs / 1000.0, cpuMs = c.CpuUs / 1000.0, c.Reads, c.Writes, c.Rows, c.Status, c.ErrorSummary, c.MetricBasis, c.App, c.Spid, c.NestedCalls, c.Statements, c.Fingerprint, parametersRedacted = c.ParamsRedacted }).ToList();
            var name = $"capture-{id}";
            if (format == "json")
                return Results.File(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { capture = SessionDto(s), note = "Parameter values redacted (literals replaced by ?).", calls = safe }, Json)), "application/json", name + ".json");
            var sb = new StringBuilder("utc,source,procedure,entity,operation,entity_basis,correlation,duration_ms,cpu_ms,reads,writes,rows,status,error,metric_basis,app,spid,nested_calls,statements,fingerprint,parameters_redacted\n");
            foreach (var r in safe)
                sb.AppendLine(string.Join(",", new object?[] { r.Utc.ToString("O"), r.Source, r.procedure, r.Entity, r.Operation, r.EntityBasis, r.Correlation, r.durationMs, r.cpuMs, r.Reads, r.Writes, r.Rows, r.Status, r.ErrorSummary, r.MetricBasis, r.App, r.Spid, r.NestedCalls, r.Statements, r.Fingerprint, r.parametersRedacted }.Select(Csv)));
            return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", name + ".csv");
        });

        // ------------------------------------------------------------ diagnostics
        api.MapGet("/rules", () => Results.Ok(new { engine = SpRuleCatalog.EngineVersion, fixEngine = SpFixer.FixEngineVersion, rules = SpRuleCatalog.All }));

        api.MapPost("/analyze", async (AnalyzeBody b, DiagnosticsService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Analyze)) return Denied("running an analysis");
            var (a, error) = await svc.AnalyzeAsync(b.TargetId, b.Procedure ?? "", b.SessionId, User(h), ct);
            return a is null ? Results.BadRequest(new { error }) : Results.Ok(new { a.Id });
        });

        api.MapGet("/analyses", async (int? targetId, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.ProfilerAnalyses.AsNoTracking().AsQueryable(); if (targetId is int t) q = q.Where(a => a.TargetId == t);
            var rows = await q.OrderByDescending(a => a.Id).Take(100).ToListAsync(ct);
            var ids = rows.Select(r => r.Id).ToList();
            var counts = await db.ProfilerFindings.AsNoTracking().Where(f => ids.Contains(f.AnalysisId)).GroupBy(f => f.AnalysisId).Select(g => new { g.Key, n = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.n, ct);
            return Results.Ok(rows.Select(a => new { a.Id, a.TargetId, procedure = a.SchemaName + "." + a.ProcName, a.Utc, a.By, a.SessionId, a.EngineVersion, a.Unsupported, findings = counts.GetValueOrDefault(a.Id) }));
        });

        api.MapGet("/analyses/{id:long}", async (long id, AppDbContext db, ProfilerConnections conns, CancellationToken ct) =>
        {
            var a = await db.ProfilerAnalyses.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (a is null) return Results.NotFound();
            var findings = await db.ProfilerFindings.AsNoTracking().Where(f => f.AnalysisId == id).OrderBy(f => f.Id).ToListAsync(ct);
            string? definition = null; string? defNote = null;
            try
            {
                var t = await db.ProfilerTargets.AsNoTracking().FirstAsync(x => x.Id == a.TargetId, ct);
                await using var c = await conns.OpenAsync(t, ct);
                var p = await SpEvidenceLoader.ProcAsync(c, a.SchemaName, a.ProcName, ct);
                definition = p?.Definition; if (p is not null && p.Definition is not null && p.Hash != a.DefinitionHash) defNote = "The procedure changed after this analysis; line numbers refer to the analysed version.";
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException) { defNote = "Definition not available now: " + MonitorService.FriendlyError(ex); }
            var fixes = await db.ProfilerFixes.AsNoTracking().Where(f => f.AnalysisId == id).Select(f => new { f.Id, f.State, f.Title }).ToListAsync(ct);
            return Results.Ok(new { analysis = a, summary = JsonDocument.Parse(a.Summary).RootElement, findings, definition, definitionNote = defNote, fixes });
        });

        // ------------------------------------------------------------ fixes
        api.MapPost("/fixes", async (CreateFixBody b, FixService svc, ConnectionProtector protector, IBackgroundJobClient jobs, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Edit) && !ProfilerRights.Has(h.User, ProfilerRights.Analyze)) return Denied("preparing a fix");
            // captured parameter values become a test case only for people who may see raw values
            var (f, error, runId) = await svc.CreateAsync(b.AnalysisId, b.FindingIds ?? Array.Empty<long>(), User(h), ct, b.CallId, ProfilerRights.Has(h.User, ProfilerRights.Capture), protector);
            if (f is null) return Results.BadRequest(new { error });
            if (runId is long rid) jobs.Enqueue<ProfilerTestJob>(j => j.RunAsync(rid, CancellationToken.None));
            return Results.Ok(new { f.Id, State = runId is null ? f.State : FixState.Testing, testRun = runId });
        });

        api.MapGet("/fixes", async (string? state, string? queue, string? q, AppDbContext db, CancellationToken ct) =>
        {
            var x = db.ProfilerFixes.AsNoTracking().AsQueryable();
            if (queue == "review") x = x.Where(f => FixState.ReviewQueue.Contains(f.State));
            if (!string.IsNullOrWhiteSpace(state)) x = x.Where(f => f.State == state);
            if (!string.IsNullOrWhiteSpace(q)) x = x.Where(f => f.Title.Contains(q) || f.ProcName.Contains(q));
            var rows = await x.OrderByDescending(f => f.UpdatedUtc).Take(500).ToListAsync(ct);
            var targets = await db.ProfilerTargets.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
            var candIds = rows.Where(r => r.CandidateId is not null).Select(r => r.CandidateId!.Value).ToList();
            var cands = await db.ProfilerCandidates.AsNoTracking().Where(c => candIds.Contains(c.Id)).Select(c => new { c.Id, c.Version, c.Author, c.Kind }).ToDictionaryAsync(c => c.Id, ct);
            return Results.Ok(rows.Select(f => new
            {
                f.Id, f.Title, procedure = f.SchemaName + "." + f.ProcName, f.Severity, f.State, f.Environment, f.CreatedBy, f.CreatedUtc, f.UpdatedUtc,
                database = targets.GetValueOrDefault(f.TargetId)?.DatabaseName, connRef = targets.GetValueOrDefault(f.TargetId)?.ConnRef,
                candidate = f.CandidateId is long cid && cands.TryGetValue(cid, out var c) ? new { c.Version, c.Author, c.Kind } : null
            }));
        });

        api.MapGet("/fixes/{id:long}", async (long id, AppDbContext db, ProfilerConnections conns, HttpContext h, CancellationToken ct) =>
        {
            var f = await db.ProfilerFixes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct); if (f is null) return Results.NotFound();
            var t = await db.ProfilerTargets.AsNoTracking().FirstAsync(x => x.Id == f.TargetId, ct);
            var ids = FixService.Ids(f);
            var findings = await db.ProfilerFindings.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(ct);
            var cands = await db.ProfilerCandidates.AsNoTracking().Where(c => c.FixId == id).OrderByDescending(c => c.Version).ToListAsync(ct);
            var cur = cands.FirstOrDefault(c => c.Id == f.CandidateId);
            var runs = await db.ProfilerTestRuns.AsNoTracking().Where(r => r.FixId == id).OrderByDescending(r => r.Id).ToListAsync(ct);
            var cases = await db.ProfilerTestCases.AsNoTracking().Where(c => c.FixId == id).OrderBy(c => c.Id).ToListAsync(ct);
            var events = await db.ProfilerFixEvents.AsNoTracking().Where(e => e.FixId == id).OrderBy(e => e.Id).ToListAsync(ct);
            var deps = await db.ProfilerDeployments.AsNoTracking().Where(d => d.FixId == id).OrderBy(d => d.Id).Select(d => new { d.Id, d.BackupName, d.Kind, d.CandidateId, d.DatabaseName, d.Environment, d.Utc, d.By, d.HashBefore, d.HashAfter, d.Outcome, d.Error, d.Checks }).ToListAsync(ct);
            var targets = await db.ProfilerTargets.AsNoTracking().Where(x => x.Environment != "Production").Select(x => new { x.Id, x.DatabaseName, x.Environment, x.ConnRef }).ToListAsync(ct);
            string? live = null, liveDefinition = null;
            try { await using var c = await conns.OpenAsync(t, ct); var lp = await SpEvidenceLoader.ProcAsync(c, f.SchemaName, f.ProcName, ct); live = lp?.Hash; liveDefinition = lp?.Definition; } catch (Exception ex) when (ex is SqlException or InvalidOperationException) { }
            var rights = ProfilerRights.All.ToDictionary(p => p, p => ProfilerRights.Has(h.User, p));
            var origin = f.CallId is long ocid ? await db.ProfilerCalls.AsNoTracking().Where(c => c.Id == ocid).Select(c => new { c.Id, c.SessionId, c.Utc, c.Status, c.DurationUs, c.CpuUs, c.Reads, c.Path, c.ParamsRedacted, c.ErrorSummary, c.App }).FirstOrDefaultAsync(ct) : null;
            return Results.Ok(new
            {
                fix = f, target = new { t.Id, t.DatabaseName, t.Environment, t.ConnRef, server = await conns.ServerNameAsync(t.ConnRef, ct) }, findings,
                candidate = cur is null ? null : new
                {
                    cur.Id, cur.Version, cur.Kind, cur.Author, cur.CreatedUtc, cur.OriginalDefinition, cur.OriginalHash, cur.ProposedDefinition, cur.ProposedHash, cur.ForwardScript, cur.RollbackScript, cur.RollbackLimits,
                    cur.Explanation, cur.RuleIds, checks = JsonDocument.Parse(cur.Checks).RootElement, expectations = JsonDocument.Parse(cur.Expectations).RootElement,
                    diff = SpModule.Diff(cur.OriginalDefinition, cur.ProposedDefinition).Select(d => new { op = d.Op.ToString(), line = d.Line }),
                    liveMatchesOriginal = live is null ? (bool?)null : live == cur.OriginalHash, liveMatchesProposed = live is null ? (bool?)null : live == cur.ProposedHash
                },
                versions = cands.Select(c => new { c.Id, c.Version, c.Kind, c.Author, c.CreatedUtc, c.ProposedHash }),
                cases, runs = runs.Select(r => new { r.Id, r.CandidateId, r.TestTargetId, r.StartedUtc, r.FinishedUtc, r.By, r.Status, r.Passed, result = JsonDocument.Parse(r.Result).RootElement }),
                events, deployments = deps, testTargets = targets, rights, call = origin,
                actions = FixWorkflow.ActionsFrom(f.State), liveHash = live,
                // starting point for a hand-written candidate: the live definition with a comment above every line a finding points at
                draft = cur is null && liveDefinition is not null ? FixService.Draft(liveDefinition, findings) : null
            });
        });

        api.MapPost("/fixes/{id:long}/generate", async (long id, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Edit)) return Denied("generating a candidate");
            var (c, error) = await svc.GenerateAsync(id, User(h), ct);
            return c is null ? Results.BadRequest(new { error }) : Results.Ok(new { c.Id, c.Version });
        });
        api.MapPost("/fixes/{id:long}/candidate", async (long id, CandidateBody b, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Edit)) return Denied("editing a candidate");
            var (c, error) = await svc.SaveManualAsync(id, b.Definition, b.Explanation, User(h), ct);
            return c is null ? Results.BadRequest(new { error }) : Results.Ok(new { c.Id, c.Version });
        });

        string[] caseEditable = { FixState.Investigating, FixState.ManualFixRequired, FixState.CandidateReady, FixState.TestFailed, FixState.Detected };
        api.MapPost("/fixes/{id:long}/cases", async (long id, CaseBody b, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Edit)) return Denied("editing test cases");
            var f = await db.ProfilerFixes.FirstOrDefaultAsync(x => x.Id == id, ct); if (f is null) return Results.NotFound();
            if (!caseEditable.Contains(f.State)) return Results.BadRequest(new { error = $"Test cases are fixed while the fix is {f.State}; request changes first." });
            if (string.IsNullOrWhiteSpace(b.Name)) return Results.BadRequest(new { error = "Name the test case." });
            var json = b.Params is { ValueKind: JsonValueKind.Object } p ? p.GetRawText() : "{}";
            if (!string.IsNullOrWhiteSpace(b.CheckQuery) && Insights.QueryAssistant.CheckReadOnly(b.CheckQuery) is (false, var why)) return Results.BadRequest(new { error = "The check query must be read-only: " + why });
            var row = new ProfilerTestCase { FixId = id, Name = ProfilerText.Clip(b.Name.Trim(), 150), ParamsJson = json, CheckQuery = string.IsNullOrWhiteSpace(b.CheckQuery) ? null : b.CheckQuery.Trim(), OrderSensitive = b.OrderSensitive, RollbackAfterRun = b.RollbackAfterRun, Notes = ProfilerText.Clip(b.Notes, 1000), CreatedBy = User(h), CreatedUtc = DateTime.UtcNow };
            db.ProfilerTestCases.Add(row);
            db.ProfilerFixEvents.Add(new ProfilerFixEvent { FixId = id, CandidateId = f.CandidateId, Utc = DateTime.UtcNow, UserName = User(h), Action = "test-case-added", FromState = f.State, ToState = f.State, Note = row.Name, Environment = f.Environment });
            await db.SaveChangesAsync(ct);
            return Results.Ok(row);
        });
        api.MapDelete("/fixes/{id:long}/cases/{caseId:long}", async (long id, long caseId, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Edit)) return Denied("editing test cases");
            var f = await db.ProfilerFixes.FirstOrDefaultAsync(x => x.Id == id, ct); if (f is null) return Results.NotFound();
            if (!caseEditable.Contains(f.State)) return Results.BadRequest(new { error = $"Test cases are fixed while the fix is {f.State}." });
            await db.ProfilerTestCases.Where(c => c.Id == caseId && c.FixId == id).ExecuteDeleteAsync(ct);
            db.ProfilerFixEvents.Add(new ProfilerFixEvent { FixId = id, CandidateId = f.CandidateId, Utc = DateTime.UtcNow, UserName = User(h), Action = "test-case-removed", FromState = f.State, ToState = f.State, Note = "#" + caseId, Environment = f.Environment });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/fixes/{id:long}/test", async (long id, TestBody b, FixService svc, IBackgroundJobClient jobs, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Edit)) return Denied("running tests");
            var (runId, error) = await svc.StartTestAsync(id, b.TestTargetId, User(h), ct);
            if (error is not null) return Results.BadRequest(new { error });
            jobs.Enqueue<ProfilerTestJob>(j => j.RunAsync(runId, CancellationToken.None));
            return Results.Ok(new { id = runId });
        });

        // ---- copy procedure next to the original, compare both, share the files
        async Task<IResult?> CopyAllowed(long id, AppDbContext db, HttpContext h, CancellationToken ct)
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Edit)) return Denied("creating copy procedures");
            var f = await db.ProfilerFixes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (f is null) return Results.NotFound();
            // a copy is a new object in the database: in Production it needs the deploy permission too
            if (f.Environment == "Production" && !ProfilerRights.Has(h.User, ProfilerRights.Deploy)) return Denied("creating objects in a Production database (needs deploy)");
            return null;
        }
        api.MapPost("/fixes/{id:long}/copy", async (long id, FixService svc, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (await CopyAllowed(id, db, h, ct) is { } no) return no;
            var (ok, msg, name) = await svc.CreateCopyAsync(id, User(h), ct);
            return ok ? Results.Ok(new { ok, message = msg, name }) : Results.BadRequest(new { error = msg });
        });
        api.MapDelete("/fixes/{id:long}/copy", async (long id, FixService svc, AppDbContext db, HttpContext h, CancellationToken ct) =>
        {
            if (await CopyAllowed(id, db, h, ct) is { } no) return no;
            var (ok, msg) = await svc.DropCopyAsync(id, User(h), ct);
            return ok ? Results.Ok(new { ok, message = msg }) : Results.BadRequest(new { error = msg });
        });
        api.MapGet("/fixes/{id:long}/compare", async (long id, FixService svc, CancellationToken ct) =>
        {
            var c = await svc.CompareAsync(id, ct);
            return Results.Ok(new { c.Original, c.Copy, c.CopyExists, live = c.OriginalDefinition is not null, diff = c.Diff.Select(d => new { op = d.Op.ToString(), line = d.Line }), c.Unified, changed = c.Diff.Count(d => d.Op != ' ') });
        });
        api.MapGet("/fixes/{id:long}/compare.html", async (long id, FixService svc, AppDbContext db, CancellationToken ct) =>
        {
            var f = await db.ProfilerFixes.AsNoTracking().FirstAsync(x => x.Id == id, ct);
            var c = await db.ProfilerCandidates.AsNoTracking().FirstAsync(x => x.Id == f.CandidateId, ct);
            var t = await db.ProfilerTargets.AsNoTracking().FirstAsync(x => x.Id == f.TargetId, ct);
            var ids = FixService.Ids(f);
            var html = FixService.CompareHtml(f, c, t, await svc.CompareAsync(id, ct), await db.ProfilerFindings.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(ct));
            return Results.File(Encoding.UTF8.GetBytes(html), "text/html", $"fix-{id}-{f.ProcName}-compare.html");
        });
        api.MapGet("/fixes/{id:long}/scripts.sql", async (long id, AppDbContext db, CancellationToken ct) =>
        {
            var f = await db.ProfilerFixes.AsNoTracking().FirstAsync(x => x.Id == id, ct);
            var c = await db.ProfilerCandidates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == f.CandidateId, ct);
            if (c is null) return Results.BadRequest(new { error = "There is no candidate yet." });
            var t = await db.ProfilerTargets.AsNoTracking().FirstAsync(x => x.Id == f.TargetId, ct);
            return Results.File(Encoding.UTF8.GetBytes(FixService.ScriptsSql(f, c, t)), "application/sql", $"fix-{id}-{f.ProcName}-v{c.Version}.sql");
        });

        api.MapPost("/fixes/{id:long}/review", async (long id, ReviewBody b, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Review)) return Denied("reviewing fixes");
            var err = await svc.ReviewAsync(id, b.Action ?? "", b.Note, User(h), ct);
            return err is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = err });
        });
        api.MapPost("/fixes/{id:long}/apply", async (long id, ConfirmBody b, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Deploy)) return Denied("applying fixes");
            var (ok, msg) = await svc.ApplyAsync(id, b.Database, User(h), ct);
            return ok ? Results.Ok(new { ok, message = msg }) : Results.BadRequest(new { error = msg });
        });
        // one action: approve the tested candidate and apply it at once (backup procedure first, then verification)
        api.MapPost("/fixes/{id:long}/approve-apply", async (long id, ConfirmBody b, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Review) || !ProfilerRights.Has(h.User, ProfilerRights.Deploy)) return Denied("approving and applying in one step (needs review and deploy)");
            var err = await svc.ReviewAsync(id, FixWorkflow.Approve, b.Note, User(h), ct);
            if (err is not null) return Results.BadRequest(new { error = err });
            var (ok, msg) = await svc.ApplyAsync(id, b.Database, User(h), ct);
            return ok ? Results.Ok(new { ok, message = msg }) : Results.BadRequest(new { error = "Approved, but not applied: " + msg });
        });
        api.MapPost("/fixes/{id:long}/verify", async (long id, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Deploy) && !ProfilerRights.Has(h.User, ProfilerRights.Review)) return Denied("verifying fixes");
            var (ok, msg) = await svc.ReverifyAsync(id, User(h), ct);
            return Results.Ok(new { ok, message = msg });
        });
        api.MapPost("/fixes/{id:long}/accept", async (long id, ConfirmBody b, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Review)) return Denied("accepting a deployment");
            var err = await svc.AcceptAsync(id, b.Note, User(h), ct);
            return err is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = err });
        });
        api.MapPost("/fixes/{id:long}/reject-verification", async (long id, ConfirmBody b, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Review)) return Denied("rejecting a verification");
            var err = await svc.RejectVerificationAsync(id, b.Note, User(h), ct);
            return err is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = err });
        });
        api.MapPost("/fixes/{id:long}/rollback", async (long id, ConfirmBody b, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Rollback)) return Denied("rolling back fixes");
            var (ok, msg) = await svc.RollbackAsync(id, b.Database, User(h), ct);
            return ok ? Results.Ok(new { ok, message = msg }) : Results.BadRequest(new { error = msg });
        });
        api.MapPost("/fixes/{id:long}/reopen", async (long id, ConfirmBody b, FixService svc, HttpContext h, CancellationToken ct) =>
        {
            if (!ProfilerRights.Has(h.User, ProfilerRights.Edit)) return Denied("reopening fixes");
            var err = await svc.ReopenAsync(id, b.Note, User(h), ct);
            return err is null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = err });
        });
    }

    private static string Csv(object? v)
    {
        var s = v switch { null => "", double d => d.ToString(CultureInfo.InvariantCulture), _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" };
        if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s;                  // no formula injection when opened in a spreadsheet
        return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    private static object SessionDto(ProfilerSession s) => new
    {
        s.Id, s.TargetId, s.Name, s.XeName, s.Mode, s.Platform, s.XeScope, s.State, s.CreatedUtc, s.StartedUtc, s.EndsUtc, s.StoppedUtc, s.LastPollUtc,
        s.EventsRead, s.EventsKept, s.EventsExcluded, s.Dropped, s.Lost, s.Truncated, s.MaxEvents, s.Saved, s.Error, s.CreatedBy, s.StoppedBy, s.StopReason
    };
}
