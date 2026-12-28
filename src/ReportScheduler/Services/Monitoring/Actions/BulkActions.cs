using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Monitoring.Actions;

/// <summary>One server and database a bulk action runs on.</summary>
public sealed record BulkTarget(int TargetId, string? Database);

/// <summary>
/// One DBA action for many databases. <c>Values</c> may contain <c>{database}</c>, <c>{server}</c> and <c>{time}</c> (for example a backup file
/// name); they are filled per target with file-name-safe text. <c>ConfirmText</c> must be the number of targets for a run.
/// </summary>
public sealed record BulkActionRequest(string Key, Dictionary<string, string?>? Values, BulkTarget[]? Targets, bool Confirm = false, string? ConfirmText = null);

/// <summary>
/// Runs one DBA action on many databases at once (back up 30 databases, maintain indexes everywhere). Every target goes through the single-database
/// path (<see cref="DbaActionService"/>): its own preview, Allow changes, the write gate, its own run and audit row. Pure helpers are unit-tested.
/// </summary>
public static class BulkActions
{
    public const int MaxTargets = 200;

    /// <summary>
    /// Actions offered for many databases: database-scoped, not disruptive (those need the server name typed, one at a time), not logins/users
    /// (passwords), and no free-text SQL.
    /// </summary>
    public static bool IsBulkable(ActionDef d) =>
        d.NeedsDatabase && !d.Destructive && d.Category != DbaActions.UsersCategory
        && d.Params.Any(p => p.Key == "database")
        && d.Params.All(p => p.Type is not (ParamType.Secret or ParamType.Sql));

    public static IEnumerable<ActionDef> Catalog => DbaActions.Catalog.Where(IsBulkable);

    private static readonly Regex Unsafe = new(@"[^A-Za-z0-9_.\-]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>Text safe inside a file name or URL path: letters, digits, <c>_ . -</c>; anything else becomes <c>_</c>.</summary>
    public static string FileSafe(string? s)
    {
        var t = Unsafe.Replace(s ?? "", "_").Trim('.');
        return t.Length == 0 ? "_" : t.Length > 100 ? t[..100] : t;
    }

    /// <summary>The values for one target: the database set, placeholders filled.</summary>
    public static Dictionary<string, string?> Expand(IReadOnlyDictionary<string, string?>? values, string server, string database, DateTime nowUtc)
    {
        var time = nowUtc.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var outv = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in values ?? new Dictionary<string, string?>())
        {
            if (string.Equals(k, "database", StringComparison.OrdinalIgnoreCase)) continue;
            outv[k] = v?.Replace("{database}", FileSafe(database), StringComparison.OrdinalIgnoreCase)
                        .Replace("{server}", FileSafe(server), StringComparison.OrdinalIgnoreCase)
                        .Replace("{time}", time, StringComparison.OrdinalIgnoreCase);
        }
        outv["database"] = database;
        return outv;
    }

    /// <summary>Why a bulk request cannot start, or null.</summary>
    public static string? Validate(BulkActionRequest r, bool run)
    {
        var def = DbaActions.Find(r.Key ?? "");
        if (def is null) return "Unknown action.";
        if (!IsBulkable(def)) return $"'{def.Label}' runs on one database at a time (it is disruptive, manages logins, or takes free SQL).";
        var targets = r.Targets ?? Array.Empty<BulkTarget>();
        if (targets.Length == 0) return "Choose at least one database.";
        if (targets.Length > MaxTargets) return $"At most {MaxTargets} databases at once.";
        if (targets.Any(t => !MonitorTargets.IsValidDatabaseName(t.Database ?? ""))) return "Every target needs a valid database name.";
        if (targets.Select(t => (t.TargetId, (t.Database ?? "").ToLowerInvariant())).Distinct().Count() != targets.Length) return "A database is listed twice.";
        if (run)
        {
            if (!r.Confirm) return "Confirm that you reviewed the SQL before running it.";
            if (!string.Equals(r.ConfirmText?.Trim(), targets.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
                return $"Type the number of databases ({targets.Length}) to confirm.";
        }
        return null;
    }

    public static void MapBulkActions(this RouteGroupBuilder api)
    {
        api.MapGet("/actions/bulk/catalog", (HttpContext http) => Results.Ok(Catalog.Where(a => DbaApi.MayUse(http.User, a.Key)).Select(a => new
        {
            a.Key, a.Label, a.Category, a.Description, a.ChangesData,
            @params = a.Params.Where(p => p.Key != "database").Select(p => new { p.Key, p.Label, type = p.Type.ToString().ToLowerInvariant(), p.Required, p.Default, p.Options, p.Help, p.Min, p.Max })
        })));

        api.MapPost("/actions/bulk/preview", async (HttpContext http, BulkActionRequest body, DbaActionService svc, MonitorTargets targets, CancellationToken ct) =>
        {
            if (!DbaApi.MayUse(http.User, body.Key)) return Results.Json(new { error = "Running DBA actions needs the permission \"Run DBA actions and one-click fixes\"." }, statusCode: 403);
            if (Validate(body, run: false) is { } why) return Results.BadRequest(new { error = why });
            var now = DateTime.UtcNow;
            var items = new List<object>();
            foreach (var t in body.Targets!)
            {
                var target = await targets.GetAsync(t.TargetId, ct);
                if (target is null || t.TargetId == MonitorTargets.SchedulerDbId) { items.Add(new { t.TargetId, server = "#" + t.TargetId, t.Database, ok = false, error = "Server not found." }); continue; }
                var p = await svc.PreviewAsync(new ActionRequest(t.TargetId, body.Key, Expand(body.Values, target.Name, t.Database!, now), t.Database, false, null), ct);
                items.Add(new { t.TargetId, server = target.Name, t.Database, ok = p.Error is null, error = p.Error, sql = p.Sql, summary = p.Summary, allowChanges = target.AllowChanges, warnings = p.Warnings });
            }
            return Results.Ok(new { items });
        });

        api.MapPost("/actions/bulk/run", async (HttpContext http, BulkActionRequest body, DbaActionService svc, MonitorTargets targets, CancellationToken ct) =>
        {
            if (!DbaApi.MayUse(http.User, body.Key)) return Results.Json(new { error = "Running DBA actions needs the permission \"Run DBA actions and one-click fixes\"." }, statusCode: 403);
            if (Validate(body, run: true) is { } why) return Results.BadRequest(new { error = why });
            var now = DateTime.UtcNow;
            var items = new List<object>();
            foreach (var t in body.Targets!)
            {
                var target = await targets.GetAsync(t.TargetId, ct);
                if (target is null || t.TargetId == MonitorTargets.SchedulerDbId) { items.Add(new { t.TargetId, t.Database, runId = (long?)null, error = "Server not found.", blocked = (string?)null }); continue; }
                // Each database is its own reviewed, gated and audited run; one refusal never stops the others.
                var (runId, error, blocked) = await svc.EnqueueAsync(http.User.Identity?.Name, new ActionRequest(t.TargetId, body.Key, Expand(body.Values, target.Name, t.Database!, now), t.Database, true, null), ct);
                items.Add(new { t.TargetId, server = target.Name, t.Database, runId, error, blocked });
            }
            return Results.Ok(new { items });
        });

        api.MapGet("/actions/bulk/status", async (string ids, ReportScheduler.Data.AppDbContext db, CancellationToken ct) =>
        {
            var list = (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => long.TryParse(s, out var v) ? v : 0).Where(v => v > 0).Distinct().Take(MaxTargets).ToList();
            var rows = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                db.DbaActionRuns.Where(r => list.Contains(r.Id)).Select(r => new { r.Id, r.TargetName, r.DatabaseName, r.Status, r.Error, r.DurationMs, r.FinishedUtc }), ct);
            return Results.Ok(rows);
        });
    }
}
