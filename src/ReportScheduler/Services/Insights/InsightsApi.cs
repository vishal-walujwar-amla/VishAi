using Hangfire;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Monitoring.Ai;

namespace ReportScheduler.Services.Insights;

public sealed record AssistantBody(int TargetId, string? Database, string? Mode, string? Request, string? Sql, string? Error);
public sealed record StartRunBody(string? Kind, int TargetId, string? Database);
public sealed record RuleBody(int? Id, int TargetId, string? Database, string? Name, string? Description, string? Sql, string? Severity, long? MaxViolations, bool? Enabled);
public sealed record RuleTestBody(int TargetId, string? Database, string? Sql);
public sealed record IdBody(long Id);
public sealed record KeyHintBody(int TargetId, string? Database, string? Table, string? Column, string? Mode, string[]? KeyColumns, string? Note);

/// <summary>Hangfire entry point shared by the rule-based insight modules (data quality scan, performance advisor).</summary>
public sealed class InsightJob
{
    private readonly DataQualityService _quality;
    private readonly PerformanceAdvisor _advisor;
    private readonly ReportScheduler.Services.Operations.OperationTracker _tracker;
    private readonly AppDbContext _db;
    public InsightJob(DataQualityService quality, PerformanceAdvisor advisor, ReportScheduler.Services.Operations.OperationTracker tracker, AppDbContext db)
    { _quality = quality; _advisor = advisor; _tracker = tracker; _db = db; }

    [AutomaticRetry(Attempts = 0)]
    [Queue("default")]
    public async Task RunAsync(long runId, string kind, CancellationToken ct)
    {
        var owner = await _db.InsightRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.TriggeredBy).FirstOrDefaultAsync(ct);
        using var op = _tracker.Begin("insight:" + runId, kind, kind == "advisor" ? "Performance review" : "Data quality scan", owner, kind);
        void Progress(int pct, string msg) => op.Report(percent: pct, message: msg);
        if (kind == "advisor") await _advisor.ExecuteRunAsync(runId, ct, Progress); else await _quality.ExecuteRunAsync(runId, ct, Progress);
    }
}

/// <summary>JSON endpoints behind the AI Query Assistant, Data Quality Monitor and Performance Advisor pages. Sign-in required; writes need the CSRF header.</summary>
public static class InsightsApi
{
    private static readonly string[] Kinds = { "quality", "advisor" };

    public static void MapInsightsApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/insights").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader))
                return Results.BadRequest(new { error = "Missing request header." });
            return await next(ctx);
        });

        // Every server the user may analyse: the built-in scheduler database plus each active registered database.
        api.MapGet("/targets", async (MonitorTargets targets, AppDbContext db, CancellationToken ct) =>
        {
            var list = new List<object>();
            if (await targets.GetAsync(MonitorTargets.SchedulerDbId, ct) is { } builtIn)
                list.Add(new { id = builtIn.Id, name = builtIn.Name, group = builtIn.Group, server = builtIn.Server, database = builtIn.Connection.InitialCatalog });
            foreach (var t in await db.TargetDatabases.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync(ct))
            {
                var tt = await targets.GetAsync(t.Id, ct);
                if (tt is null) continue;
                list.Add(new { id = tt.Id, name = tt.Name, group = tt.Group, server = tt.Server, database = tt.Connection.InitialCatalog });
            }
            return Results.Ok(list);
        });

        // What the DBA decided about repeated values: this column may repeat, skip this table, or this is the real key. The next scan respects it.
        api.MapGet("/rules/hints", async (int targetId, string? database, AppDbContext db, CancellationToken ct) =>
            Results.Ok(await db.DataQualityKeyHints.AsNoTracking().Where(h => h.TargetId == targetId && (database == null || database == "" || h.DatabaseName == null || h.DatabaseName == database)).OrderBy(h => h.TableName).ThenBy(h => h.ColumnName).ToListAsync(ct)));

        api.MapPost("/rules/hints", async (HttpContext http, KeyHintBody body, AppDbContext db, MonitorAuditor audit, CancellationToken ct) =>
        {
            var mode = body.Mode == "key" ? "key" : "ignore";
            var table = (body.Table ?? "").Trim(); var column = string.IsNullOrWhiteSpace(body.Column) ? null : body.Column.Trim();
            var key = (body.KeyColumns ?? Array.Empty<string>()).Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (!System.Text.RegularExpressions.Regex.IsMatch(table, @"^[^\[\]'"";<>]{1,300}$")) return Results.BadRequest(new { error = "Give the table as schema.table." });
            if (column is not null && (column.Length > 128 || column.Any(char.IsControl))) return Results.BadRequest(new { error = "That column name is not valid." });
            if (mode == "key" && (key.Count is 0 or > 8 || key.Any(c => c.Length > 128 || c.Contains(',') || c.Any(char.IsControl)))) return Results.BadRequest(new { error = "Name 1 to 8 columns that identify a row." });
            if (await db.DataQualityKeyHints.CountAsync(h => h.TargetId == body.TargetId, ct) >= 500) return Results.BadRequest(new { error = "500 decisions per server at most." });
            db.DataQualityKeyHints.Add(new DataQualityKeyHint { TargetId = body.TargetId, DatabaseName = string.IsNullOrWhiteSpace(body.Database) ? null : body.Database.Trim(), TableName = table, ColumnName = column, Mode = mode, KeyColumns = mode == "key" ? string.Join(",", key) : null, Note = body.Note is { Length: > 0 } n ? n[..Math.Min(500, n.Length)] : null, CreatedBy = http.User.Identity?.Name });
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, body.Database, "QualityHint", null, true, 0, mode == "key" ? $"Declared key ({string.Join(", ", key)}) on {table}" : $"Repeats allowed: {table}{(column is null ? "" : "." + column)}");
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/rules/hints/delete", async (IdBody body, AppDbContext db, CancellationToken ct) =>
            await db.DataQualityKeyHints.Where(h => h.Id == body.Id).ExecuteDeleteAsync(ct) > 0 ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Not found." }));

        api.MapGet("/status", async (AiConfig ai, CancellationToken ct) =>
        {
            var c = await ai.GetAsync(ct);
            return Results.Ok(new { aiConfigured = !string.IsNullOrWhiteSpace(c.ApiKey), model = c.Model });
        });

        // Table and column names only (never data): powers the assistant's schema browser.
        api.MapGet("/schema", async (int targetId, string? database, MonitorTargets targets, Microsoft.Extensions.Options.IOptions<MonitorOptions> opt, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(targetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            try
            {
                await using var conn = await targets.OpenAsync(t, database, ct);
                var s = await SchemaCatalog.ReadAsync(conn, opt.Value.PanelTimeoutSeconds, ct);
                return Results.Ok(new
                {
                    truncated = s.Truncated,
                    tables = s.Tables.Select(x => new { schema = x.Schema, name = x.Name, rows = x.Rows, columns = x.Columns.Select(c => new { name = c.Name, type = c.Type, pk = c.IsPrimaryKey, nullable = c.Nullable }) })
                });
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) { return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) }); }
        });

        // ---------------- AI query assistant ----------------
        api.MapPost("/assistant", async (HttpContext http, AssistantBody b, QueryAssistant assistant, CancellationToken ct) =>
        {
            try { return Results.Ok(await assistant.AskAsync(http.User.Identity?.Name, b.TargetId, b.Database, b.Mode ?? "generate", b.Request, b.Sql, b.Error, ct)); }
            catch (Exception ex) when (ex is InvalidOperationException or ClaudeApiException or System.Text.Json.JsonException)
            { return Results.BadRequest(new { error = ex.Message }); }
            catch (HttpRequestException ex) { return Results.BadRequest(new { error = "Could not reach the Anthropic API: " + ex.Message }); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return Results.BadRequest(new { error = "The AI request timed out. Try again." }); }
            catch (Microsoft.Data.SqlClient.SqlException ex) { return Results.BadRequest(new { error = MonitorService.FriendlyError(ex) }); }
        });

        // ---------------- runs (data quality + performance advisor) ----------------
        api.MapPost("/runs/start", async (HttpContext http, StartRunBody b, MonitorTargets targets, DataQualityService quality, PerformanceAdvisor advisor,
            IBackgroundJobClient jobs, CancellationToken ct) =>
        {
            var kind = (b.Kind ?? "").ToLowerInvariant();
            if (!Kinds.Contains(kind)) return Results.BadRequest(new { error = "Unknown module." });
            var t = await targets.GetAsync(b.TargetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            var user = http.User.Identity?.Name;
            var run = kind == "advisor" ? await advisor.CreateRunAsync(user, t, b.Database, ct) : await quality.CreateRunAsync(user, t, b.Database, ct);
            jobs.Enqueue<InsightJob>(j => j.RunAsync(run.Id, kind, CancellationToken.None));
            return Results.Ok(new { run.Id });
        });

        api.MapGet("/runs", async (string kind, int? targetId, string? database, int? take, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.InsightRuns.AsNoTracking().Where(r => r.Kind == kind);
            if (targetId is { } id) q = q.Where(r => r.TargetId == id);
            if (!string.IsNullOrWhiteSpace(database)) q = q.Where(r => r.DatabaseName == database);
            var runs = await q.OrderByDescending(r => r.Id).Take(Math.Clamp(take ?? 30, 1, 200))
                .Select(r => new { r.Id, r.Kind, r.TargetId, r.TargetName, r.DatabaseName, r.CreatedUtc, r.Status, r.Score, r.Summary, r.Error, r.DurationMs, r.TriggeredBy }).ToListAsync(ct);
            return Results.Ok(runs);
        });

        api.MapGet("/runs/{id:long}", async (long id, AppDbContext db, CancellationToken ct) =>
        {
            var r = await db.InsightRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return Results.NotFound(new { error = "Run not found." });
            object? report = r.Kind == "advisor" ? PerformanceAdvisor.ReadReport(r) : DataQualityService.ReadReport(r);
            return Results.Ok(new { r.Id, r.Kind, r.TargetId, r.TargetName, r.DatabaseName, r.CreatedUtc, r.Status, r.Score, r.Summary, r.Error, r.DurationMs, r.TriggeredBy, report });
        });

        api.MapPost("/runs/delete", async (IdBody b, AppDbContext db, CancellationToken ct) =>
        {
            var r = await db.InsightRuns.FirstOrDefaultAsync(x => x.Id == b.Id, ct);
            if (r is null) return Results.NotFound(new { error = "Run not found." });
            db.InsightRuns.Remove(r);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });

        // ---------------- data quality rules ----------------
        api.MapGet("/rules", async (int targetId, string? database, AppDbContext db, CancellationToken ct) =>
            Results.Ok(await db.DataQualityRules.AsNoTracking().Where(r => r.TargetId == targetId && (r.DatabaseName == null || r.DatabaseName == database)).OrderBy(r => r.Name).ToListAsync(ct)));

        api.MapPost("/rules/test", async (RuleTestBody b, MonitorTargets targets, DataQualityService quality, CancellationToken ct) =>
        {
            var t = await targets.GetAsync(b.TargetId, ct);
            if (t is null) return Results.NotFound(new { error = "Server not found." });
            return Results.Ok(await quality.TestRuleAsync(t, b.Database, b.Sql, ct));
        });

        api.MapPost("/rules/save", async (HttpContext http, RuleBody b, MonitorTargets targets, AppDbContext db, CancellationToken ct) =>
        {
            if (await targets.GetAsync(b.TargetId, ct) is null) return Results.NotFound(new { error = "Server not found." });
            var name = (b.Name ?? "").Trim();
            if (name.Length == 0 || name.Length > 150) return Results.BadRequest(new { error = "Give the rule a name (150 characters at most)." });
            var (ok, reason) = DataQualityService.ValidateRuleSql(b.Sql);
            if (!ok) return Results.BadRequest(new { error = reason });
            var severity = b.Severity is "crit" or "warn" or "info" ? b.Severity : "warn";
            DataQualityRule rule;
            if (b.Id is { } id and > 0)
            {
                var existing = await db.DataQualityRules.FirstOrDefaultAsync(r => r.Id == id, ct);
                if (existing is null) return Results.NotFound(new { error = "Rule not found." });
                rule = existing;
            }
            else { rule = new DataQualityRule { CreatedBy = http.User.Identity?.Name }; db.DataQualityRules.Add(rule); }
            var description = b.Description?.Trim();
            rule.TargetId = b.TargetId;
            rule.DatabaseName = string.IsNullOrWhiteSpace(b.Database) ? null : b.Database.Trim();
            rule.Name = name;
            rule.Description = string.IsNullOrEmpty(description) ? null : description[..Math.Min(500, description.Length)];
            rule.Sql = b.Sql!.Trim();
            rule.Severity = severity;
            rule.MaxViolations = Math.Max(0, b.MaxViolations ?? 0);
            rule.Enabled = b.Enabled ?? true;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { rule.Id });
        });

        api.MapPost("/rules/delete", async (IdBody b, AppDbContext db, CancellationToken ct) =>
        {
            var r = await db.DataQualityRules.FirstOrDefaultAsync(x => x.Id == (int)b.Id, ct);
            if (r is null) return Results.NotFound(new { error = "Rule not found." });
            db.DataQualityRules.Remove(r);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { ok = true });
        });
    }
}
