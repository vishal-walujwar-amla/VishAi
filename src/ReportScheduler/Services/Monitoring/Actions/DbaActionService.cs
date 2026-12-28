using System.Text.Json;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring.Actions;

public sealed record ActionRequest(int TargetId, string Key, Dictionary<string, string?>? Values, string? Database, bool Confirm, string? ConfirmName);

public sealed class PreviewResult
{
    public string? Error { get; set; }
    public string? Sql { get; set; }
    public string? Summary { get; set; }
    public string[]? Warnings { get; set; }
    public bool Destructive { get; set; }
    public bool AllowChanges { get; set; }
    public string ServerName { get; set; } = "";
}

/// <summary>Validates, previews, queues and executes the DBA toolbox actions. Nothing runs without the server's "Allow changes" gate, an explicit confirmation, and an audit entry.</summary>
public sealed class DbaActionService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly AppDbContext _db;
    private readonly MonitorTargets _targets;
    private readonly MonitorService _monitor;
    private readonly MonitorAuditor _audit;
    private readonly IBackgroundJobClient _jobs;
    private readonly ILogger<DbaActionService> _log;
    private readonly ConnectionProtector _protector;

    public DbaActionService(AppDbContext db, MonitorTargets targets, MonitorService monitor, MonitorAuditor audit, IBackgroundJobClient jobs, ILogger<DbaActionService> log, ConnectionProtector protector, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    {
        _db = db; _targets = targets; _monitor = monitor; _audit = audit; _jobs = jobs; _log = log; _protector = protector; _gate = gate;
    }
    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;

    /// <summary>The keys of an action's password fields.</summary>
    public static HashSet<string> SecretKeys(string key) =>
        (DbaActions.Find(key)?.Params ?? Array.Empty<ActionParam>()).Where(p => p.Type == ParamType.Secret).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The actions that exist on this server's platform, for the toolbox UI.</summary>
    public async Task<object> ListAsync(int targetId, CancellationToken ct)
    {
        var t = await _targets.GetAsync(targetId, ct) ?? throw new InvalidOperationException("Server not found.");
        var platform = await _monitor.DetectPlatformAsync(t, ct);
        return new
        {
            platform = platform.Label(), allowChanges = t.AllowChanges, serverName = t.Name,
            actions = DbaActions.Catalog.Where(a => a.Supports(platform)).Select(a => new
            {
                a.Key, a.Label, a.Category, a.Description, a.NeedsDatabase, a.Destructive, a.ChangesData,
                @params = a.Params.Select(p => new { p.Key, p.Label, type = p.Type.ToString().ToLowerInvariant(), p.Required, p.Default, p.Options, p.Help, p.Min, p.Max })
            }),
            unavailable = DbaActions.Catalog.Where(a => !a.Supports(platform)).Select(a => new { a.Key, a.Label, a.Category })
        };
    }

    private async Task<(MonitorTarget? Target, ActionDef? Def, ActionPlan? Plan, string? Error)> BuildAsync(ActionRequest r, CancellationToken ct)
    {
        var t = await _targets.GetAsync(r.TargetId, ct);
        if (t is null) return (null, null, null, "Server not found.");
        var def = DbaActions.Find(r.Key);
        if (def is null) return (t, null, null, "Unknown action.");
        SqlPlatform platform;
        try { platform = await _monitor.DetectPlatformAsync(t, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return (t, def, null, MonitorService.FriendlyError(ex)); }
        if (!def.Supports(platform)) return (t, def, null, $"'{def.Label}' is not available on {platform.Label()}.");
        try
        {
            var plan = def.Build(new ActionInput { Platform = platform, ContextDatabase = r.Database, Values = r.Values ?? new Dictionary<string, string?>() });
            if (ConsoleGuard.FindForbidden(plan.Sql) is { } forbidden) return (t, def, null, forbidden);
            return (t, def, plan, null);
        }
        catch (ActionValidationException ex) { return (t, def, null, ex.Message); }
    }

    public async Task<PreviewResult> PreviewAsync(ActionRequest r, CancellationToken ct)
    {
        var (t, def, plan, error) = await BuildAsync(r, ct);
        return new PreviewResult
        {
            Error = error, Sql = plan?.Sql, Summary = plan?.Summary, Warnings = plan?.Warnings, Destructive = def?.Destructive ?? false,
            AllowChanges = t?.AllowChanges ?? false, ServerName = t?.Name ?? ""
        };
    }

    /// <summary>Checks every gate, records the run and hands it to Hangfire. Returns the run id, or an error / block message.</summary>
    public async Task<(long? RunId, string? Error, string? Blocked)> EnqueueAsync(string? user, ActionRequest r, CancellationToken ct)
    {
        var (t, def, plan, error) = await BuildAsync(r, ct);
        if (error is not null || t is null || def is null || plan is null) return (null, error ?? "Could not prepare the action.", null);

        if (!t.AllowChanges && def.ChangesData)
        {
            var msg = $"Changes are switched off for '{t.Name}'. An administrator can allow them on Admin › Guardrails (Allow changes). Backups can always be taken.";
            await _audit.WriteAsync(user, t, plan.Database, "DbaAction", plan.Sql, false, 0, "Refused: " + msg);
            return (null, null, msg);
        }
        if (!r.Confirm) return (null, "Confirm that you reviewed the SQL before running it.", null);
        if (def.Destructive && !ReportScheduler.Services.Guardrails.ConfirmText.Matches(r.ConfirmName, t.Name))
        {
            var msg = $"This action is disruptive. Type the server name ('{t.Name}') to confirm; spaces and capitals do not matter.";
            await _audit.WriteAsync(user, t, plan.Database, "DbaAction", plan.Sql, false, 0, "Refused: server name not confirmed.");
            return (null, null, msg);
        }
        if (_gate is not null)
        {
            // The action dialog is the confirmation (reviewed SQL, server name typed for disruptive ones); the gate adds the lock switch,
            // the application-database rule and the forbidden-command check.
            var d = await _gate.CheckAsync(new("DbaAction:" + def.Key, ReportScheduler.Services.Guardrails.WriteGate.RefOf(t), plan.Database, plan.Sql, null, user, Confirmed: true, Summary: plan.Summary, NoDataChange: !def.ChangesData), ct);
            if (!d.Allowed) return (null, null, d.Message);
        }

        // Passwords never go to Hangfire (its job arguments are stored in plain text): they are kept encrypted with the run until the job uses them.
        var secretKeys = SecretKeys(def.Key);
        var values = r.Values ?? new Dictionary<string, string?>();
        var secrets = values.Where(kv => secretKeys.Contains(kv.Key) && !string.IsNullOrEmpty(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var safeValues = values.Where(kv => !secretKeys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var run = new DbaActionRun
        {
            TargetId = t.Id, TargetName = t.Name, ActionKey = def.Key, Summary = plan.Summary.Length > 500 ? plan.Summary[..500] : plan.Summary,
            DatabaseName = plan.Database, Sql = plan.Sql, Status = "Queued", TriggeredBy = user,
            SecretsProtected = secrets.Count == 0 ? null : _protector.Protect(JsonSerializer.Serialize(secrets))
        };
        _db.DbaActionRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        // An encrypted password left by a run that never started (worker gone) is not kept for long.
        var cutoff = DateTime.UtcNow.AddHours(-1);
        var stale = await _db.DbaActionRuns.Where(x => x.SecretsProtected != null && x.Id != run.Id && x.CreatedUtc < cutoff).ToListAsync(ct);
        if (stale.Count > 0) { foreach (var x in stale) x.SecretsProtected = null; await _db.SaveChangesAsync(ct); }
        _jobs.Enqueue<DbaActionJob>(j => j.RunAsync(run.Id, r.Key, safeValues, r.Database, CancellationToken.None));
        return (run.Id, null, null);
    }

    /// <summary>The job body. Re-validates everything (the gate may have changed since it was queued) and records the outcome.</summary>
    public async Task ExecuteAsync(long runId, string key, Dictionary<string, string?>? values, string? database, CancellationToken ct)
    {
        var run = await _db.DbaActionRuns.FirstOrDefaultAsync(x => x.Id == runId, ct);
        if (run is null) return;
        if (run.Status != "Queued")
        {
            // Hangfire delivers a job again after a crashed worker. A half-finished backup or shrink must never be repeated behind the user's back,
            // and a run that already finished must not be touched at all.
            run.SecretsProtected = null;
            if (run.Status == "Running")
            {
                run.Status = "Failed"; run.FinishedUtc = DateTime.UtcNow;
                run.Error = "The application restarted while this was running. It was not started again automatically: check the server and run it again if needed.";
            }
            await _db.SaveChangesAsync(CancellationToken.None);
            return;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        MonitorTarget? target = null;
        var messages = new List<string>();
        string? error = null;
        try
        {
            var merged = new Dictionary<string, string?>(values ?? new Dictionary<string, string?>(), StringComparer.OrdinalIgnoreCase);
            if (run.SecretsProtected is { } sp)
                foreach (var kv in JsonSerializer.Deserialize<Dictionary<string, string?>>(_protector.Unprotect(sp)) ?? new()) merged[kv.Key] = kv.Value;
            run.SecretsProtected = null;   // used once: from here on the password exists only in this process' memory
            run.Status = "Running"; run.StartedUtc = DateTime.UtcNow; await _db.SaveChangesAsync(ct);
            var (t, def, plan, buildError) = await BuildAsync(new ActionRequest(run.TargetId, key, merged, database, true, null), ct);
            target = t;
            if (buildError is not null || t is null || plan is null) throw new InvalidOperationException(buildError ?? "Could not prepare the action.");
            if (!t.AllowChanges && (def?.ChangesData ?? true)) throw new InvalidOperationException("Changes were switched off for this server before the action started.");
            if (plan.Sql != run.Sql) throw new InvalidOperationException("The action changed since it was confirmed (the server's platform or settings differ). Nothing was run.");
            if (_gate is not null)
                await _gate.EnsureAsync(new("DbaAction:" + key, ReportScheduler.Services.Guardrails.WriteGate.RefOf(t), plan.Database, plan.Sql, null, run.TriggeredBy, Confirmed: true, Summary: "run " + run.Id, NoDataChange: !(def?.ChangesData ?? true)), ct);

            await using var conn = await _targets.OpenAsync(t, plan.Database, ct);
            conn.InfoMessage += (_, e) => { foreach (SqlError m in e.Errors) lock (messages) messages.Add(m.Message); };
            var prm = plan.Parameters?.Select(kv => new SqlParameter("@" + kv.Key, System.Data.SqlDbType.NVarChar, 128) { Value = kv.Value }).ToList();
            var sets = await SqlRunner.RunAsync(conn, plan.Sql, prm, plan.TimeoutSeconds, 200, ct);
            run.ResultJson = sets.Count == 0 ? null : JsonSerializer.Serialize(sets, Json);
            run.Status = "Succeeded";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { error = "Cancelled."; run.Status = "Failed"; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "DBA action {Key} (run {RunId}) failed.", key, runId);
            error = ex is InvalidOperationException ? ex.Message : MonitorService.FriendlyError(ex);
            run.Status = "Failed";
        }
        run.Error = error; run.FinishedUtc = DateTime.UtcNow; run.DurationMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);
        lock (messages) run.Messages = messages.Count == 0 ? null : string.Join("\n", messages);
        await _db.SaveChangesAsync(CancellationToken.None);
        await _audit.WriteAsync(run.TriggeredBy, target, run.DatabaseName, "DbaAction", run.Sql, error is null, run.DurationMs, error ?? run.Summary);
    }

    public async Task<List<DbaActionRun>> RunsAsync(int? targetId, int take, CancellationToken ct)
    {
        var q = _db.DbaActionRuns.AsNoTracking().AsQueryable();
        if (targetId is { } id) q = q.Where(r => r.TargetId == id);
        var runs = await q.OrderByDescending(r => r.Id).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct);
        // A run whose process died stays "Running" forever: say so instead.
        foreach (var r in runs.Where(r => r.Status is "Queued" or "Running" && r.CreatedUtc < DateTime.UtcNow.AddHours(-12)))
        { r.Status = "Failed"; r.Error ??= "No result was recorded (the application probably restarted)."; }
        return runs;
    }
}

public sealed class DbaActionJob
{
    private readonly DbaActionService _svc;
    private readonly ReportScheduler.Services.Operations.OperationTracker _tracker;
    private readonly AppDbContext _db;
    public DbaActionJob(DbaActionService svc, ReportScheduler.Services.Operations.OperationTracker tracker, AppDbContext db) { _svc = svc; _tracker = tracker; _db = db; }

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(long runId, string key, Dictionary<string, string?>? values, string? database, CancellationToken ct)
    {
        var owner = await _db.DbaActionRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.TriggeredBy).FirstOrDefaultAsync(ct);
        using var op = _tracker.Begin("dba:" + runId, "dba:" + key, "DBA action " + key, owner, "dba");
        op.Report(message: "Running on the server…");
        await _svc.ExecuteAsync(runId, key, values, database, ct);
    }
}
