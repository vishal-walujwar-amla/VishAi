using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Hangfire;
using Hangfire.States;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;
using ReportScheduler.Services.ScriptJobs;

namespace ReportScheduler.Services.AzureStorage;

public sealed record AzsJobBody(string? Name, string? Description, string? Kind, int AccountId, string? Container, string? Prefix, AzsCriteria? Criteria,
    string? Mode, int? MaxDeletes, int? GraceHours, bool? Enabled, string? Cron, string? TimeZoneId, string? NotifyOn, string? NotifyEmails);
public sealed record AzsPreviewBody(int AccountId, string? Container, string? Prefix, AzsCriteria? Criteria);
/// <summary>One container of a bulk dry run; <see cref="Folders"/> limits it to those folders (prefixes), none = the whole container.</summary>
public sealed record AzsTarget(int AccountId, string? Container, List<string>? Folders = null);
public sealed record AzsBulkPreviewBody(List<AzsTarget>? Targets, string? Prefix, AzsCriteria? Criteria);
/// <summary>A bulk cleanup as the person may see it: its dry runs, the delete runs started from them, and why a dry run cannot be deleted (null = ready).</summary>
public sealed record AzsBatch(string Id, List<AzsRun> Previews, Dictionary<long, AzsRun> Executes, Dictionary<long, string?> Why);
public sealed record AzsConfirmBody(string? Confirm, string? Hash = null);

/// <summary>Storage jobs (inventory scans and cleanups), their approval and schedule, and the runs (previews, executions).</summary>
public sealed class AzsJobService
{
    private readonly AppDbContext _db;
    private readonly AzsService _svc;
    private readonly IBackgroundJobClient _jobs;
    private readonly IRecurringJobManager _recurring;
    private readonly AzureStorageOptions _opt;
    private readonly ILogger<AzsJobService> _log;

    public AzsJobService(AppDbContext db, AzsService svc, IBackgroundJobClient jobs, IRecurringJobManager recurring, IOptions<AzureStorageOptions> opt, ILogger<AzsJobService> log, IServiceProvider? sp = null)
    {
        _db = db; _svc = svc; _jobs = jobs; _recurring = recurring; _opt = opt.Value; _log = log;
        // the job storage registered by AddHangfire (none in tests: then a job's state is "unknown" and never triggers a re-enqueue)
        JobInfoOf = id =>
        {
            try
            {
                if (sp?.GetService(typeof(JobStorage)) is not JobStorage storage) return ("unknown", null);
                using var c = storage.GetConnection();
                var state = c.GetJobData(id)?.State;
                return (state, state == EnqueuedState.StateName && c.GetStateData(id)?.Data is { } d && d.TryGetValue("Queue", out var q) ? q : null);
            }
            catch (Exception) { return ("unknown", null); }
        };
    }

    /// <summary>The Hangfire state of a job id (null = it no longer exists) and, while enqueued, its queue. Replaceable in tests.</summary>
    public Func<string, (string? State, string? Queue)> JobInfoOf { get; set; }

    public static string RecurringId(int id) => $"storage-job-{id}";
    public static string LockOf(int accountId, string? container) => $"del:{accountId}:{(container ?? "").ToLowerInvariant()}";

    // ---------------------------------------------------------------- schedule

    /// <summary>The current fingerprint of the enabled policies and rules (part of every deleting job's approval).</summary>
    public async Task<string> StampAsync(CancellationToken ct) =>
        AzsLogic.RulesStamp(await _db.AzsPolicies.AsNoTracking().ToListAsync(ct), await _db.AzsClassRules.AsNoTracking().ToListAsync(ct));

    public async Task<string> HashAsync(AzsJob j, CancellationToken ct) => AzsLogic.Hash(j, await StampAsync(ct));

    public void Sync(AzsJob j, string stamp)
    {
        try
        {
            var deletingUnapproved = j.Kind == "Cleanup" && j.Mode == "Delete" && j.ApprovedHash != AzsLogic.Hash(j, stamp);
            if (j.IsArchived || !j.Enabled || string.IsNullOrWhiteSpace(j.Cron) || deletingUnapproved || SjLogic.Zone(j.TimeZoneId) is not { } tz) { _recurring.RemoveIfExists(RecurringId(j.Id)); return; }
            var id = j.Id;
            _recurring.AddOrUpdate<AzsRunner>(RecurringId(id), r => r.FireAsync(id, CancellationToken.None), j.Cron.Trim(), new RecurringJobOptions { TimeZone = tz });
        }
        catch (Exception ex) { _log.LogWarning(ex, "Storage job {Id} schedule could not be synchronised.", j.Id); }
    }

    public async Task SyncAllAsync(CancellationToken ct)
    {
        await SweepAsync(ct);
        var stamp = await StampAsync(ct);
        foreach (var j in await _db.AzsJobs.AsNoTracking().ToListAsync(ct)) Sync(j, stamp);
    }

    /// <summary>
    /// Storage runs have their own Hangfire queues and workers (see Program.cs): a bulk delete of many large containers takes hours and used to hold
    /// every shared worker, so dry runs, reports and backups waited behind it. Scans (inventory, dry runs) and deletes are kept apart for the same reason.
    /// </summary>
    public const string ScanQueue = "storage";
    public const string DeleteQueue = "storage_delete";
    public static string QueueFor(AzsRun r) => r.Kind == "Execute" || r.Mode == "Delete" ? DeleteQueue : ScanQueue;

    /// <summary>
    /// Every queued run must have a live job on its own queue. A run waiting in another queue (queued before the storage queues existed) is moved;
    /// a run whose job no longer waits (it failed while the application shut down, was deleted, or vanished) gets a new job. Without this such a run
    /// showed "Queued" for ever. A job that is processing, or whose state cannot be read, is left alone: the run's own claim decides.
    /// </summary>
    public async Task RequeueAsync(CancellationToken ct)
    {
        foreach (var r in await _db.AzsRuns.Where(r => r.Active && r.Status == "Queued").ToListAsync(ct))
        {
            var (state, queue) = r.HangfireJobId is null ? ((string?)null, (string?)null) : JobInfoOf(r.HangfireJobId);
            if (state is "Processing" or "Scheduled" or "Awaiting" or "unknown") continue;
            if (state == EnqueuedState.StateName)
            {
                if (queue is not null && queue != QueueFor(r))
                    try { _jobs.ChangeState(r.HangfireJobId!, new EnqueuedState(QueueFor(r)), EnqueuedState.StateName); } catch (Exception) { }
                continue;
            }
            if (r.HangfireJobId is null && r.CreatedUtc > DateTime.UtcNow.AddMinutes(-1)) continue;   // CreateRunAsync is between saving the run and handing it over
            var id = r.Id;
            r.HangfireJobId = _jobs.Enqueue<AzsRunner>(QueueFor(r), x => x.RunAsync(id, CancellationToken.None));
            _log.LogWarning("Storage run {Id} was queued but its background job was {State}: queued again.", r.Id, state ?? "missing");
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>A run whose process died (no heartbeat for 3 minutes) is marked interrupted. It is never re-run on its own.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var stale = DateTime.UtcNow.AddMinutes(-3);
        await _db.AzsRuns.Where(r => r.Active && r.Status == "Running" && (r.HeartbeatUtc == null || r.HeartbeatUtc < stale))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Failed").SetProperty(r => r.Active, false).SetProperty(r => r.FinishedUtc, DateTime.UtcNow)
                .SetProperty(r => r.Error, "Interrupted: the application stopped while this run was working. Nothing is re-run automatically; start it again."), ct);
        var queuedStale = DateTime.UtcNow.AddHours(-6);
        // a delete waiting behind a long bulk cleanup is not stale: it is bounded by its dry run's validity instead (checked when it starts)
        await _db.AzsRuns.Where(r => r.Active && r.Status == "Queued" && r.Kind != "Execute" && r.CreatedUtc < queuedStale)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Failed").SetProperty(r => r.Active, false).SetProperty(r => r.FinishedUtc, DateTime.UtcNow)
                .SetProperty(r => r.Error, "The run never started (queued for more than 6 hours)."), ct);
        await RequeueAsync(ct);
    }

    // ---------------------------------------------------------------- jobs

    public async Task<object> JobsAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var accounts = (await _svc.AccountsAsync(user, ct)).ToDictionary(a => a.Id);
        var jobs = await _db.AzsJobs.AsNoTracking().Where(j => !j.IsArchived).OrderBy(j => j.Name).ToListAsync(ct);
        var ids = jobs.Select(j => j.Id).ToList();
        var last = (await _db.AzsRuns.AsNoTracking().Where(r => r.JobId != null && ids.Contains(r.JobId.Value)).GroupBy(r => r.JobId).Select(g => g.OrderByDescending(r => r.Id).First()).ToListAsync(ct))
            .ToDictionary(r => r.JobId!.Value);
        var stamp = await StampAsync(ct);
        return jobs.Where(j => accounts.ContainsKey(j.AccountId)).Select(j => JobDto(j, accounts[j.AccountId], last.GetValueOrDefault(j.Id), stamp)).ToList();
    }

    public object JobDto(AzsJob j, AzsAccount? a, AzsRun? last, string stamp)
    {
        var hash = AzsLogic.Hash(j, stamp);
        var needsApproval = j.Kind == "Cleanup" && j.Mode == "Delete";
        var approved = !needsApproval || j.ApprovedHash == hash;
        DateTime? next = null;
        if (j.Enabled && approved && SjLogic.Occurrences(j.Cron, j.TimeZoneId, DateTime.UtcNow, DateTime.UtcNow.AddDays(400), 1) is { Count: > 0 } occ) next = occ[0];
        return new
        {
            j.Id, j.Name, j.Description, j.Kind, j.AccountId, account = a?.Name, j.Container, j.Prefix, criteria = AzsCriteria.Parse(j.CriteriaJson), j.Mode, j.MaxDeletes, j.GraceHours,
            j.Enabled, j.Cron, schedule = string.IsNullOrWhiteSpace(j.Cron) ? "On demand" : SjLogic.Describe(j.Cron), j.TimeZoneId, j.NotifyOn, j.NotifyEmails,
            needsApproval, approved, wasApproved = j.ApprovedBy != null, j.ApprovedBy, j.ApprovedUtc, hash, next, j.CreatedBy, j.CreatedUtc, j.ModifiedBy, j.ModifiedUtc,
            lastRun = last is null ? null : new { last.Id, last.Status, last.Mode, last.CreatedUtc, last.FinishedUtc, last.Eligible, last.Deleted, last.BytesReclaimed, last.Error }
        };
    }

    public async Task<(AzsJob? Job, List<string> Errors)> SaveJobAsync(int? id, AzsJobBody b, ClaimsPrincipal user, CancellationToken ct)
    {
        var e = new List<string>();
        var a = await _svc.AccountAsync(b.AccountId, user, ct, allowDisabled: true);
        var kind = b.Kind is "Inventory" ? "Inventory" : "Cleanup";
        var crit = b.Criteria ?? new AzsCriteria();
        var mode = kind == "Inventory" ? "DryRun" : b.Mode is "Delete" ? "Delete" : "DryRun";
        if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Trim().Length > 200) e.Add("Give the job a name (up to 200 characters).");
        if (kind == "Cleanup")
        {
            e.AddRange(AzsLogic.ValidateCleanup(b.Container, crit, mode, b.MaxDeletes ?? 500, b.GraceHours ?? 0));
            if (b.Container is { Length: > 0 } c && !AzsLogic.IsContainerName(c)) e.Add("That is not a valid container name.");
        }
        if (SjLogic.CheckCron(b.Cron) is { } ce) e.Add(ce);
        if (SjLogic.Zone(b.TimeZoneId ?? "UTC") is null) e.Add("Unknown time zone.");
        var (_, mailErr) = SjLogic.ParseEmails(b.NotifyEmails);
        if (mailErr is not null) e.Add(mailErr);
        if (e.Count > 0) return (null, e);

        var j = id is null ? new AzsJob { CreatedBy = user.Identity?.Name } : await _db.AzsJobs.FirstOrDefaultAsync(x => x.Id == id && !x.IsArchived, ct);
        if (j is null) return (null, new() { "That job does not exist." });
        if (id is not null) await _svc.AccountAsync(j.AccountId, user, ct, allowDisabled: true);   // the job's current account too, not only the new one
        j.Name = b.Name!.Trim(); j.Description = AzsService.Clip(b.Description?.Trim(), 1000); j.Kind = kind; j.AccountId = a.Id;
        j.Container = kind == "Cleanup" ? b.Container!.Trim() : null; j.Prefix = kind == "Cleanup" ? AzsService.Clip(string.IsNullOrWhiteSpace(b.Prefix) ? null : b.Prefix.Trim(), 500) : null;
        j.CriteriaJson = kind == "Cleanup" ? crit.ToJson() : null; j.Mode = mode; j.MaxDeletes = b.MaxDeletes ?? 500; j.GraceHours = b.GraceHours ?? 0;
        j.Enabled = b.Enabled ?? true; j.Cron = string.IsNullOrWhiteSpace(b.Cron) ? null : b.Cron.Trim(); j.TimeZoneId = b.TimeZoneId ?? "UTC";
        j.NotifyOn = b.NotifyOn is "never" or "always" ? b.NotifyOn : "failure"; j.NotifyEmails = AzsService.Clip(b.NotifyEmails?.Trim(), 1000);
        if (id is null) _db.AzsJobs.Add(j); else { j.ModifiedBy = user.Identity?.Name; j.ModifiedUtc = DateTime.UtcNow; }
        var stamp = await StampAsync(ct);
        if (j.ApprovedHash is not null && j.ApprovedHash != AzsLogic.Hash(j, stamp)) j.ApprovedHash = null;   // ApprovedBy/Utc stay as history
        await _db.SaveChangesAsync(ct);
        Sync(j, stamp);
        await _svc.AuditAsync(user, a, j.Container, null, id is null ? "JobAdd" : "JobEdit", true, $"{j.Name}: {j.Kind}, {j.Mode}", jobId: j.Id);
        return (j, e);
    }

    public async Task<AzsJob> JobAsync(int id, ClaimsPrincipal user, CancellationToken ct)
    {
        var j = await _db.AzsJobs.FirstOrDefaultAsync(x => x.Id == id && !x.IsArchived, ct) ?? throw new AzsException("That job does not exist.");
        await _svc.AccountAsync(j.AccountId, user, ct, allowDisabled: true);
        return j;
    }

    /// <summary>Approves what the administrator saw (<paramref name="reviewedHash"/>) by typing the job name; refused when the job changed meanwhile.</summary>
    public async Task ApproveAsync(int id, string? confirm, string? reviewedHash, ClaimsPrincipal user, CancellationToken ct)
    {
        var j = await JobAsync(id, user, ct);
        var a = await _db.AzsAccounts.AsNoTracking().FirstAsync(x => x.Id == j.AccountId, ct);
        if (!string.Equals(confirm?.Trim(), j.Name, StringComparison.Ordinal)) throw new AzsException("Type the job's name exactly to approve it.");
        var stamp = await StampAsync(ct);
        var hash = AzsLogic.Hash(j, stamp);
        if (!string.Equals(reviewedHash, hash, StringComparison.OrdinalIgnoreCase)) throw new AzsException("The job, or a retention policy or classification rule, changed after you opened it. Reload the page, review it again and approve.");
        j.ApprovedHash = hash; j.ApprovedBy = user.Identity?.Name; j.ApprovedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        Sync(j, stamp);
        await _svc.AuditAsync(user, a, j.Container, null, "JobApprove", true, $"{j.Name}: deletes up to {j.MaxDeletes} file(s) per run, grace {j.GraceHours} h", jobId: j.Id);
    }

    public async Task SetEnabledAsync(int id, bool enabled, ClaimsPrincipal user, CancellationToken ct)
    {
        var j = await JobAsync(id, user, ct);
        j.Enabled = enabled; j.ModifiedBy = user.Identity?.Name; j.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct); Sync(j, await StampAsync(ct));
        await _svc.AuditAsync(user, await AccountOf(j.AccountId, ct), j.Container, null, enabled ? "JobResume" : "JobPause", true, j.Name, jobId: j.Id);
    }

    public async Task ArchiveAsync(int id, ClaimsPrincipal user, CancellationToken ct)
    {
        var j = await JobAsync(id, user, ct);
        j.IsArchived = true; j.Enabled = false; j.ModifiedBy = user.Identity?.Name; j.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct); Sync(j, await StampAsync(ct));
        await _db.AzsMarks.Where(m => m.JobId == id).ExecuteDeleteAsync(ct);
        await _svc.AuditAsync(user, await AccountOf(j.AccountId, ct), j.Container, null, "JobRemove", true, j.Name, jobId: j.Id);
    }

    private Task<AzsAccount?> AccountOf(int id, CancellationToken ct) => _db.AzsAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);

    /// <summary>After a policy or rule change: deleting jobs lose their approval, so their schedules are removed until re-approved.</summary>
    public async Task ResyncAsync(CancellationToken ct)
    {
        var stamp = await StampAsync(ct);
        foreach (var j in await _db.AzsJobs.AsNoTracking().Where(j => !j.IsArchived).ToListAsync(ct)) Sync(j, stamp);
    }

    // ---------------------------------------------------------------- runs

    /// <summary>Saves a Queued run (one deleting run per account and container) and enqueues it.</summary>
    public async Task<AzsRun> CreateRunAsync(AzsRun run, CancellationToken ct)
    {
        run.Status = "Queued"; run.Active = true; run.CreatedUtc = DateTime.UtcNow;
        run.LockKey = run.Mode == "Delete" ? LockOf(run.AccountId, run.Container) : null;
        // the usual case (a second click, a bulk delete over a container still busy) is answered without a failed insert; the unique index below
        // still decides a true race
        if (run.LockKey is { } lk && await _db.AzsRuns.AnyAsync(r => r.LockKey == lk && r.Active, ct))
            throw new AzsException("Another deleting run is already active on this container. Wait for it to finish.");
        _db.AzsRuns.Add(run);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            _db.Entry(run).State = EntityState.Detached;
            throw new AzsException("Another deleting run is already active on this container. Wait for it to finish.");
        }
        var id = run.Id;
        run.HangfireJobId = _jobs.Enqueue<AzsRunner>(QueueFor(run), r => r.RunAsync(id, CancellationToken.None));
        await _db.SaveChangesAsync(CancellationToken.None);
        return run;
    }

    public async Task<AzsRun> PreviewAsync(AzsPreviewBody b, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = await _svc.AccountAsync(b.AccountId, user, ct);
        AzsService.Container(b.Container);
        var crit = b.Criteria ?? new AzsCriteria();
        var e = AzsLogic.ValidateCleanup(b.Container, crit, "DryRun", 1, 0);
        if (e.Count > 0) throw new AzsException(string.Join(" ", e));
        var run = await CreateRunAsync(new AzsRun { Kind = "Preview", Mode = "DryRun", AccountId = a.Id, AccountName = a.Name, Container = b.Container, Prefix = string.IsNullOrWhiteSpace(b.Prefix) ? null : b.Prefix.Trim(),
            CriteriaJson = crit.ToJson(), Trigger = "Manual", CreatedBy = user.Identity?.Name }, ct);
        await _svc.AuditAsync(user, a, b.Container, b.Prefix, "PreviewStart", true, crit.ToJson(), runId: run.Id);
        return run;
    }

    public async Task<AzsRun> InventoryAsync(int accountId, ClaimsPrincipal user, CancellationToken ct, int? jobId = null, string trigger = "Manual")
    {
        var a = await _svc.AccountAsync(accountId, user, ct);
        if (await _db.AzsRuns.AnyAsync(r => r.AccountId == accountId && r.Kind == "Inventory" && r.Active, ct)) throw new AzsException("An inventory scan of this account is already running.");
        var run = await CreateRunAsync(new AzsRun { Kind = "Inventory", Mode = "DryRun", AccountId = a.Id, AccountName = a.Name, JobId = jobId, Trigger = trigger, CreatedBy = user.Identity?.Name }, ct);
        await _svc.AuditAsync(user, a, null, null, "InventoryStart", true, runId: run.Id, jobId: jobId);
        return run;
    }

    /// <summary>Deletes exactly the eligible files of a finished preview (administrators, typed container name, ETag-checked, within the validity window).</summary>
    public async Task<AzsRun> ExecuteAsync(long previewId, string? confirm, ClaimsPrincipal user, CancellationToken ct)
    {
        var p = await _db.AzsRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == previewId, ct) ?? throw new AzsException("That preview does not exist.");
        var a = await _svc.AccountAsync(p.AccountId, user, ct);
        var why = WhyNotExecutable(p, await _db.AzsRuns.AnyAsync(r => r.SourceRunId == previewId && r.Kind == "Execute" && (r.Active || r.Status == "Succeeded" || r.Status == "CompletedWithErrors"), ct))
            ?? (!string.Equals(confirm?.Trim(), p.Container, StringComparison.Ordinal) ? "Type the container name to confirm." : null);
        if (why is not null) { await _svc.AuditAsync(user, a, p.Container, null, "ExecuteRefused", false, error: why, runId: previewId); throw new AzsException(why); }
        return await StartExecuteAsync(p, a, user, ct);
    }

    /// <summary>Why a dry run cannot be deleted (null = it can): finished, complete, fresh, found something, not executed before.</summary>
    /// <summary>
    /// An execute that is still active or ran to its end uses up the preview. One that was interrupted (Failed) or stopped does not: executing the
    /// preview again continues with the files that were not deleted yet (each delete is still ETag-checked).
    /// </summary>
    internal static bool ExecutedFully(AzsRun e) => e.Active || e.Status is "Succeeded" or "CompletedWithErrors";

    private string? WhyNotExecutable(AzsRun p, bool alreadyExecuted) =>
        p.Kind != "Preview" && !(p.Kind == "Cleanup" && p.Mode == "DryRun") ? "Only a dry run can be executed."
        : p.Active ? "The dry run is still running."
        : p.Status != "Succeeded" ? "The preview did not finish successfully."
        : p.Truncated ? "The preview stopped at the scan limit, so it is not complete. Narrow it with a folder prefix."
        : p.FinishedUtc < DateTime.UtcNow.AddHours(-_opt.PreviewValidHours) ? $"The preview is older than {_opt.PreviewValidHours} hours. Run it again."
        : p.Eligible == 0 ? "The preview found nothing to delete."
        : alreadyExecuted ? "This preview was already executed." : null;

    private async Task<AzsRun> StartExecuteAsync(AzsRun p, AzsAccount a, ClaimsPrincipal user, CancellationToken ct)
    {
        var run = await CreateRunAsync(new AzsRun { Kind = "Execute", Mode = "Delete", AccountId = a.Id, AccountName = a.Name, Container = p.Container, Prefix = p.Prefix, CriteriaJson = p.CriteriaJson,
            SourceRunId = p.Id, BatchId = p.BatchId, Trigger = "Manual", CreatedBy = user.Identity?.Name }, ct);
        await _svc.AuditAsync(user, a, p.Container, null, "ExecuteStart", true, $"delete {p.Eligible} file(s) of preview #{p.Id} ({AzsLogic.Size(p.BytesEligible)})" + (p.BatchId is null ? "" : $", bulk {p.BatchId}"), runId: run.Id);
        return run;
    }

    // ---------------------------------------------------------------- bulk cleanup (many containers, one confirmation)

    public const int MaxBulkTargets = 200;

    /// <summary>Starts one dry run per chosen container with the same criteria, grouped by a new batch id. Nothing is deleted.</summary>
    public async Task<string> PreviewBulkAsync(AzsBulkPreviewBody b, ClaimsPrincipal user, CancellationToken ct)
    {
        var targets = (b.Targets ?? new()).Where(t => !string.IsNullOrWhiteSpace(t.Container)).GroupBy(t => (t.AccountId, Container: t.Container!.Trim()))
            .Select(g => new AzsTarget(g.Key.AccountId, g.Key.Container, g.SelectMany(t => t.Folders ?? new()).ToList())).ToList();
        if (targets.Count == 0) throw new AzsException("Choose at least one container.");
        if (targets.Count > MaxBulkTargets) throw new AzsException($"Choose at most {MaxBulkTargets} containers in one bulk cleanup.");
        foreach (var t in targets) AzsService.Container(t.Container);
        var crit = b.Criteria ?? new AzsCriteria();
        var e = AzsLogic.ValidateCleanup("bulk", crit, "DryRun", 1, 0);
        if (e.Count > 0) throw new AzsException(string.Join(" ", e));
        // Every account is checked (role scope, switched on) before anything is queued, so a refusal never leaves half a batch.
        var accounts = new Dictionary<int, AzsAccount>();
        foreach (var id in targets.Select(t => t.AccountId).Distinct()) accounts[id] = await _svc.AccountAsync(id, user, ct);
        var batch = "b" + Guid.NewGuid().ToString("N")[..16];
        var common = string.IsNullOrWhiteSpace(b.Prefix) ? null : b.Prefix.Trim();
        // folders chosen for a container win; otherwise the common folder prefix (if any); otherwise the whole container
        var scopes = new Dictionary<AzsTarget, string?>();
        foreach (var t in targets)
        {
            var (field, err) = AzsLogic.JoinPrefixes(t.Folders is { Count: > 0 } f ? f : new List<string> { common ?? "" });
            if (err is not null) throw new AzsException($"{t.Container}: {err}");
            scopes[t] = field;
        }
        foreach (var t in targets)
        {
            var a = accounts[t.AccountId]; var prefix = scopes[t];
            var run = await CreateRunAsync(new AzsRun { Kind = "Preview", Mode = "DryRun", AccountId = a.Id, AccountName = a.Name, Container = t.Container, Prefix = prefix,
                CriteriaJson = crit.ToJson(), BatchId = batch, Trigger = "Manual", CreatedBy = user.Identity?.Name }, ct);
            await _svc.AuditAsync(user, a, t.Container, prefix, "PreviewStart", true, $"bulk {batch}: {crit.ToJson()}", runId: run.Id);
        }
        return batch;
    }

    /// <summary>
    /// Files the dry runs of a bulk cleanup found protected by Azure (lease, legal hold, immutability). The app never deletes or releases them; the
    /// list says per file how an Azure administrator can, so the people who own the lease or the hold can decide.
    /// </summary>
    public async Task<List<object>> ProtectedAsync(string batch, ClaimsPrincipal user, int take, CancellationToken ct)
    {
        var b = await BatchAsync(batch, user, ct);
        var ids = b.Previews.Select(p => p.Id).ToList();
        var accounts = await _db.AzsAccounts.AsNoTracking().Where(a => b.Previews.Select(p => p.AccountId).Contains(a.Id)).ToDictionaryAsync(a => a.Id, ct);
        var runAccount = b.Previews.ToDictionary(p => p.Id, p => p.AccountId);
        var items = await _db.AzsRunItems.AsNoTracking().Where(i => ids.Contains(i.RunId) && i.Decision == "Protected").OrderBy(i => i.Container).ThenBy(i => i.BlobName).Take(Math.Clamp(take, 1, 50_000)).ToListAsync(ct);
        return items.Select(i =>
        {
            var a = accounts.GetValueOrDefault(runAccount[i.RunId]);
            var until = Until(i.Reason);
            var (kind, portal, cli) = AzsLogic.Release(i.Reason, a?.AccountName, i.Container, i.BlobName, until);
            return (object)new { account = a?.Name, storageAccount = a?.AccountName, i.Container, blob = i.BlobName, i.Size, i.LastModifiedUtc, reason = i.Reason, kind, portal, cli, portalUrl = PortalUrl(a) };
        }).ToList();
    }

    public static DateTime? Until(string? reason) =>
        reason is not null && System.Text.RegularExpressions.Regex.Match(reason, @"until (\d{4}-\d{2}-\d{2} \d{2}:\d{2})") is { Success: true } m && DateTime.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    /// <summary>The storage account in the Azure portal, when its subscription id and resource group are known (else null: search for it in the portal).</summary>
    public static string? PortalUrl(AzsAccount? a) =>
        a is { AccountName: { Length: > 0 } n, ResourceGroup: { Length: > 0 } rg } && Guid.TryParse(a.Subscription, out var sub)
            ? $"https://portal.azure.com/#@/resource/subscriptions/{sub}/resourceGroups/{Uri.EscapeDataString(rg)}/providers/Microsoft.Storage/storageAccounts/{Uri.EscapeDataString(n)}/containersList"
            : null;

    /// <summary>Accounts this person may use (role scope); bulk lists and actions only include their runs.</summary>
    private async Task<HashSet<int>> UsableAccountsAsync(ClaimsPrincipal user, CancellationToken ct) =>
        (await _db.AzsAccounts.AsNoTracking().ToListAsync(ct)).Where(a => AzsRights.CanUse(user, a)).Select(a => a.Id).ToHashSet();

    public async Task<AzsBatch> BatchAsync(string batch, ClaimsPrincipal user, CancellationToken ct)
    {
        var usable = await UsableAccountsAsync(user, ct);
        var previews = (await _db.AzsRuns.AsNoTracking().Where(r => r.BatchId == batch && r.Kind == "Preview").ToListAsync(ct))
            .Where(r => usable.Contains(r.AccountId)).OrderBy(r => r.AccountName).ThenBy(r => r.Container).ToList();
        if (previews.Count == 0) throw new AzsException("That bulk cleanup does not exist or is not available to your role.");
        var ids = previews.Select(p => p.Id).ToList();
        var execs = (await _db.AzsRuns.AsNoTracking().Where(r => r.Kind == "Execute" && r.SourceRunId != null && ids.Contains(r.SourceRunId.Value)).ToListAsync(ct))
            .GroupBy(r => r.SourceRunId!.Value).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Id).First());
        return new AzsBatch(batch, previews, execs, previews.ToDictionary(p => p.Id, p => WhyNotExecutable(p, execs.TryGetValue(p.Id, out var e) && ExecutedFully(e))));
    }

    /// <summary>The recent bulk cleanups, newest first, counted over the accounts this person may use.</summary>
    public async Task<List<object>> BatchesAsync(ClaimsPrincipal user, int take, CancellationToken ct)
    {
        var usable = await UsableAccountsAsync(user, ct);
        var rows = await _db.AzsRuns.AsNoTracking().Where(r => r.BatchId != null && r.Kind == "Preview" && usable.Contains(r.AccountId))
            .GroupBy(r => r.BatchId!)
            .Select(g => new { batch = g.Key, createdUtc = g.Min(r => r.CreatedUtc), createdBy = g.Max(r => r.CreatedBy), containers = g.Count(), running = g.Count(r => r.Active),
                eligible = g.Sum(r => r.Eligible), bytesEligible = g.Sum(r => r.BytesEligible) })
            .OrderByDescending(x => x.createdUtc).Take(Math.Clamp(take, 1, 100)).ToListAsync(ct);
        return rows.Cast<object>().ToList();
    }

    /// <summary>The number to type to delete a bulk cleanup: the files all its ready dry runs listed.</summary>
    public static string BulkConfirmText(AzsBatch b) => b.Previews.Where(p => b.Why[p.Id] is null).Sum(p => p.Eligible).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Deletes what every ready dry run of the batch listed, with one confirmation: the total number of files typed. Each container still gets its own
    /// delete run (same lock, ETag checks, protected files skipped, audit); one that cannot start is reported and the others go on.
    /// </summary>
    public async Task<(List<AzsRun> Started, List<(AzsRun Preview, string Why)> Refused)> ExecuteBulkAsync(string batch, string? confirm, ClaimsPrincipal user, CancellationToken ct)
    {
        var b = await BatchAsync(batch, user, ct);
        var first = await _svc.AccountAsync(b.Previews[0].AccountId, user, ct, allowDisabled: true);
        string? why = b.Previews.Any(p => p.Active) ? "Wait until every dry run of this bulk cleanup has finished."
            : b.Previews.All(p => b.Why[p.Id] is not null) ? "None of these dry runs can be deleted: " + string.Join(" ", b.Why.Values.Where(v => v is not null).Distinct().Take(3))
            : !string.Equals(confirm?.Trim(), BulkConfirmText(b), StringComparison.Ordinal) ? $"Type {BulkConfirmText(b)} (the number of files) to confirm." : null;
        if (why is not null) { await _svc.AuditAsync(user, first, null, null, "ExecuteRefused", false, error: $"bulk {batch}: {why}"); throw new AzsException(why); }
        var started = new List<AzsRun>(); var refused = new List<(AzsRun, string)>();
        foreach (var p in b.Previews)
        {
            if (b.Why[p.Id] is { } w) { if (p.Eligible > 0 && !b.Executes.ContainsKey(p.Id)) refused.Add((p, w)); continue; }   // "found nothing" and "already deleted" are not refusals
            try { started.Add(await StartExecuteAsync(p, await _svc.AccountAsync(p.AccountId, user, ct), user, ct)); }
            catch (AzsException ex) { refused.Add((p, ex.Message)); }
        }
        return (started, refused);
    }

    /// <summary>Stops every queued or running dry run and delete run of the batch.</summary>
    public async Task<int> StopBulkAsync(string batch, ClaimsPrincipal user, CancellationToken ct)
    {
        var usable = await UsableAccountsAsync(user, ct);
        var ids = await _db.AzsRuns.AsNoTracking().Where(r => r.BatchId == batch && r.Active && usable.Contains(r.AccountId)).Select(r => r.Id).ToListAsync(ct);
        var n = 0;
        foreach (var id in ids) { try { await StopAsync(id, user, ct); n++; } catch (AzsException) { /* finished meanwhile */ } }
        return n;
    }

    public async Task<AzsRun> RunJobNowAsync(int id, ClaimsPrincipal user, CancellationToken ct)
    {
        var j = await JobAsync(id, user, ct);
        if (j.Kind == "Inventory") return await InventoryAsync(j.AccountId, user, ct, j.Id);
        var a = await _svc.AccountAsync(j.AccountId, user, ct);
        if (j.Mode == "Delete" && j.ApprovedHash != await HashAsync(j, ct)) throw new AzsException("This deleting job waits for an administrator's approval.");
        if (await _db.AzsRuns.AnyAsync(r => r.JobId == id && r.Active, ct)) throw new AzsException("The previous run of this job is still active.");
        var run = await CreateRunAsync(new AzsRun { Kind = "Cleanup", Mode = j.Mode, JobId = j.Id, AccountId = a.Id, AccountName = a.Name, Container = j.Container, Prefix = j.Prefix,
            CriteriaJson = j.CriteriaJson, Trigger = "Manual", CreatedBy = user.Identity?.Name }, ct);
        await _svc.AuditAsync(user, a, j.Container, null, "JobRunNow", true, $"{j.Name} ({j.Mode})", jobId: j.Id, runId: run.Id);
        return run;
    }

    public async Task StopAsync(long id, ClaimsPrincipal user, CancellationToken ct)
    {
        var r = await _db.AzsRuns.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new AzsException("That run does not exist.");
        await _svc.AccountAsync(r.AccountId, user, ct, allowDisabled: true);
        if (!r.Active) throw new AzsException("The run has already finished.");
        if (r.Status == "Queued")
        {
            r.Status = "Stopped"; r.Active = false; r.FinishedUtc = DateTime.UtcNow; r.Error = "Stopped before it started.";
            if (r.HangfireJobId is not null) try { _jobs.Delete(r.HangfireJobId); } catch { /* the job finds the run Stopped */ }
        }
        else r.StopRequested = true;
        await _db.SaveChangesAsync(ct);
        await _svc.AuditAsync(user, await AccountOf(r.AccountId, ct), r.Container, null, "RunStop", true, runId: r.Id, jobId: r.JobId);
    }

    public async Task<List<AzsRun>> RunsAsync(ClaimsPrincipal user, int? jobId, int? accountId, string? kind, int take, CancellationToken ct)
    {
        await SweepAsync(ct);
        var allowed = (await _svc.AccountsAsync(user, ct)).Select(a => a.Id).ToList();
        var q = _db.AzsRuns.AsNoTracking().Where(r => allowed.Contains(r.AccountId));
        if (jobId is { } j) q = q.Where(r => r.JobId == j);
        if (accountId is { } a) q = q.Where(r => r.AccountId == a);
        if (!string.IsNullOrWhiteSpace(kind)) q = q.Where(r => r.Kind == kind);
        return await q.OrderByDescending(r => r.Id).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
    }

    public async Task<AzsRun> RunAsync(long id, ClaimsPrincipal user, CancellationToken ct)
    {
        var r = await _db.AzsRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new AzsException("That run does not exist.");
        await _svc.AccountAsync(r.AccountId, user, ct, allowDisabled: true);
        return r;
    }

    public IQueryable<AzsRunItem> Items(long runId, string? decision) =>
        _db.AzsRunItems.AsNoTracking().Where(i => i.RunId == runId && (decision == null || decision == "" || i.Decision == decision || i.Result == decision));
}

/// <summary>Hangfire jobs of the Command Center. Never retried automatically; a crash is reported by the sweep, never silently re-run.</summary>
public sealed class AzsRunner
{
    private readonly AppDbContext _db;
    private readonly AzsService _svc;
    private readonly AzsJobService _jobs;
    private readonly IServiceScopeFactory _scopes;
    private readonly EmailSender _email;
    private readonly AzureStorageOptions _opt;
    private readonly ILogger<AzsRunner> _log;

    public AzsRunner(AppDbContext db, AzsService svc, AzsJobService jobs, IServiceScopeFactory scopes, EmailSender email, IOptions<AzureStorageOptions> opt, ILogger<AzsRunner> log)
    { _db = db; _svc = svc; _jobs = jobs; _scopes = scopes; _email = email; _opt = opt.Value; _log = log; }

    /// <summary>Test hook: the clock the retention rules use.</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [DisableConcurrentExecution(120)]
    [JobDisplayName("Storage job schedule {0}")]
    public async Task FireAsync(int jobId, CancellationToken ct)
    {
        var j = await _db.AzsJobs.FirstOrDefaultAsync(x => x.Id == jobId, CancellationToken.None);
        if (j is null || j.IsArchived || !j.Enabled || string.IsNullOrWhiteSpace(j.Cron)) { if (j is not null) _jobs.Sync(j, await _jobs.StampAsync(CancellationToken.None)); return; }
        var a = await _db.AzsAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == j.AccountId, CancellationToken.None);
        await _jobs.SweepAsync(CancellationToken.None);
        string? skip = a is null ? "its storage account was removed" : !a.Enabled ? "its storage account is switched off"
            : j.Kind == "Cleanup" && j.Mode == "Delete" && j.ApprovedHash != await _jobs.HashAsync(j, CancellationToken.None) ? "the job, a retention policy or a classification rule changed after it was approved; approve it again"
            : await _db.AzsRuns.AnyAsync(r => r.JobId == jobId && r.Active, CancellationToken.None) ? "the previous run is still active" : null;
        if (skip is not null)
        {
            _db.AzsRuns.Add(new AzsRun { JobId = j.Id, Kind = j.Kind, Mode = j.Mode, AccountId = j.AccountId, AccountName = a?.Name, Container = j.Container, Status = "Skipped", Active = false,
                Trigger = "Schedule", CreatedBy = "schedule", Error = "Skipped: " + skip + ".", FinishedUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync(CancellationToken.None);
            return;
        }
        try
        {
            await _jobs.CreateRunAsync(new AzsRun { JobId = j.Id, Kind = j.Kind == "Inventory" ? "Inventory" : "Cleanup", Mode = j.Mode, AccountId = a!.Id, AccountName = a.Name, Container = j.Container,
                Prefix = j.Prefix, CriteriaJson = j.CriteriaJson, Trigger = "Schedule", CreatedBy = "schedule" }, CancellationToken.None);
        }
        catch (AzsException ex) { _log.LogWarning("Storage job {Id} not started: {Why}", jobId, ex.Message); }
    }

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("Storage run {0}")]
    public async Task RunAsync(long runId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var claimed = await _db.AzsRuns.Where(r => r.Id == runId && r.Status == "Queued")
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, "Running").SetProperty(r => r.StartedUtc, now).SetProperty(r => r.HeartbeatUtc, now), CancellationToken.None);
        if (claimed == 0) return;   // stopped, or another worker has it
        var run = await _db.AzsRuns.FirstAsync(r => r.Id == runId, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        using var bgStop = new CancellationTokenSource();
        var swept = new StrongBox<bool>();
        var bg = BackgroundAsync(runId, stop, swept, bgStop.Token);
        try
        {
            var a = await _db.AzsAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == run.AccountId, CancellationToken.None) ?? throw new AzsException("The storage account was removed.");
            if (!a.Enabled) throw new AzsException("The storage account is switched off.");
            var store = _svc.Store(a);
            switch (run.Kind)
            {
                case "Inventory": await InventoryAsync(run, store, stop.Token); break;
                case "Execute": await ExecuteAsync(run, a, store, stop.Token); break;
                default: await SelectAndMaybeDeleteAsync(run, a, store, stop.Token); break;
            }
            if (run.Status == "Running") run.Status = stop.IsCancellationRequested ? "Stopped" : run.FailedCount > 0 ? "CompletedWithErrors" : "Succeeded";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { run.Status = "Stopped"; run.Error ??= "Stopped by a user."; }
        catch (Exception ex)
        {
            run.Status = "Failed"; run.Error = AzsService.Clip(AzsService.Friendly(ex), 2000);
            _log.LogWarning("Storage run {Id} failed: {Error}", runId, run.Error);
        }
        finally
        {
            bgStop.Cancel();
            try { await bg; } catch (OperationCanceledException) { }
            if (swept.Value || await _db.AzsRuns.AsNoTracking().AnyAsync(r => r.Id == runId && r.Status != "Running", CancellationToken.None))
            {
                // The sweep marked this run interrupted (and freed the container) while it was still working: keep it failed.
                run.Status = "Failed";
                run.Error = AzsService.Clip("Interrupted: lost contact with the application database for several minutes, so the run was stopped. " + (run.Error ?? ""), 2000);
            }
            run.Active = false; run.FinishedUtc = DateTime.UtcNow; run.StopRequested = false;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        await NotifyAsync(run);
    }

    // ---------------------------------------------------------------- scan + select (+ delete for approved cleanup jobs)

    private AzsContainerProtection? _containerProtection;

    private async Task<List<AzsFile>?> ScanAsync(AzsRun run, IAzsStore store, CancellationToken ct)
    {
        var files = new List<AzsFile>(); var now = Now(); var seen = new HashSet<string>(StringComparer.Ordinal);
        // only the chosen folders are listed (Azure filters by prefix on the server), never the whole container when folders were chosen
        foreach (var prefix in AzsLogic.Prefixes(run.Prefix))
        {
            await foreach (var i in store.ScanAsync(run.Container!, prefix, ct))
            {
                if (files.Count >= _opt.MaxScanBlobs) { run.Truncated = true; break; }
                if (!seen.Add(i.Name)) continue;
                files.Add(i.ToFile(now)); run.Scanned++; run.BytesScanned += i.Size;
                if (run.Scanned % 5000 == 0) await _db.SaveChangesAsync(CancellationToken.None);
            }
            if (run.Truncated) break;
        }
        // a legal hold on the container blocks every delete in it, whatever the blob says
        AzsContainerProtection? cp = null;
        try { cp = await store.ContainerProtectionAsync(run.Container!, ct); } catch (Exception) { /* a SAS without container rights cannot read it: the blob-level flags still apply */ }
        _containerProtection = cp;
        if (cp is { LegalHold: true }) files = files.Select(f => f.AzureProtection is null ? f with { AzureProtection = "container legal hold (Azure)" } : f).ToList();
        return files;
    }

    private async Task SelectAndMaybeDeleteAsync(AzsRun run, AzsAccount a, IAzsStore store, CancellationToken ct)
    {
        var crit = AzsCriteria.Parse(run.CriteriaJson);
        var files = (await ScanAsync(run, store, ct))!;
        var policies = await _db.AzsPolicies.AsNoTracking().ToListAsync(CancellationToken.None);
        var rules = await _db.AzsClassRules.AsNoTracking().ToListAsync(CancellationToken.None);
        var now = Now();
        var plan = AzsLogic.Plan(files, policies, a.Id, now, rules);
        var decisions = AzsLogic.Cleanup(crit, files, policies, a.Id, now, rules);
        run.Matched = decisions.Count; run.Eligible = decisions.Count(d => d.Decision == "Delete"); run.Protected = decisions.Count(d => d.Decision == "Protected");
        run.BytesEligible = decisions.Where(d => d.Decision == "Delete").Sum(d => d.File.Size);
        run.SummaryJson = JsonSerializer.Serialize(new { conflicts = plan.Conflicts, policies = policies.Count(p => p.Enabled), softDelete = a.SoftDeleteEnabled, softDeleteDays = a.SoftDeleteDays,
            containerLegalHold = _containerProtection?.LegalHold, containerRetentionPolicy = _containerProtection?.RetentionPolicy,
            folders = AzsLogic.Prefixes(run.Prefix).Where(p => p is not null).ToList(),
            note = _containerProtection is { RetentionPolicy: true, LegalHold: false } ? "The container has a time-based retention policy: Azure refuses to delete blobs younger than its period; such deletes are reported as failed, never forced." : null }, AzsLogic.Json);
        await _db.SaveChangesAsync(CancellationToken.None);   // the page shows the counts while files are being processed

        var deleting = run.Kind == "Cleanup" && run.Mode == "Delete";
        AzsJob? job = run.JobId is { } jid ? await _db.AzsJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jid, CancellationToken.None) : null;
        if (deleting)
        {
            string? refuse = job is null ? "The job was removed."
                : job.ApprovedHash != AzsLogic.Hash(job, AzsLogic.RulesStamp(policies, rules)) ? "The job, a retention policy or a classification rule changed after it was approved. Nothing was deleted."
                : run.Truncated ? $"The scan stopped at {_opt.MaxScanBlobs:N0} files, so the decision is not complete. Nothing was deleted; narrow the job with a folder prefix."
                : run.Eligible > job.MaxDeletes ? $"{run.Eligible:N0} files are eligible, more than the job's limit of {job.MaxDeletes:N0} per run. Nothing was deleted; check the selection or raise the limit (needs a new approval)."
                : null;
            if (refuse is not null) { run.Status = "Failed"; run.Error = refuse; deleting = false; }
        }

        // Grace period: a file is deleted only once it has been eligible, unchanged, for the job's grace hours.
        Dictionary<string, AzsMark>? marks = null;
        if (deleting && job!.GraceHours > 0)
            marks = (await _db.AzsMarks.Where(m => m.JobId == job.Id).ToListAsync(CancellationToken.None)).GroupBy(m => m.Container + "/" + m.BlobName).ToDictionary(g => g.Key, g => g.First());

        var kept = 0; var batch = 0;
        var seen = new HashSet<string>();
        foreach (var d in decisions)
        {
            ct.ThrowIfCancellationRequested();
            var item = new AzsRunItem { RunId = run.Id, Container = d.File.Container, BlobName = d.File.Name, Size = d.File.Size, LastModifiedUtc = d.File.LastModifiedUtc, ETag = d.File.ETag,
                Category = d.Class.Category, SetKey = AzsService.Clip(d.Class.SetKey, 400), Decision = d.Decision, Reason = AzsService.Clip(d.Reason, 500) };
            if (d.Decision == "Keep" && ++kept > _opt.MaxStoredKeptItems) continue;
            if (deleting && d.Decision == "Delete")
            {
                var key = d.File.Container + "/" + d.File.Name; seen.Add(key);
                if (marks is not null)
                {
                    if (!marks.TryGetValue(key, out var m) || m.ETag != d.File.ETag)
                    {
                        if (m is null) { m = new AzsMark { JobId = job!.Id, Container = d.File.Container, BlobName = d.File.Name }; _db.AzsMarks.Add(m); marks[key] = m; }
                        m.ETag = d.File.ETag; m.FirstSeenUtc = now;
                        item.Decision = "Marked"; item.Reason = $"eligible; deleted after the {job.GraceHours} h grace period if unchanged";
                    }
                    else if (now - m.FirstSeenUtc < TimeSpan.FromHours(job!.GraceHours))
                    { item.Decision = "Marked"; item.Reason = $"in the grace period until {m.FirstSeenUtc.AddHours(job.GraceHours):yyyy-MM-dd HH:mm} UTC"; }
                }
                if (item.Decision == "Delete")
                {
                    await DeleteOneAsync(run, a, store, item, job?.Id);
                    if (item.Result == "Deleted" && marks is not null && marks.TryGetValue(key, out var done) && done.Id != 0) _db.AzsMarks.Remove(done);
                }
            }
            _db.AzsRunItems.Add(item);
            if (++batch % 200 == 0) await _db.SaveChangesAsync(CancellationToken.None);
        }
        if (marks is not null)
            foreach (var (k, m) in marks) if (!seen.Contains(k) && _db.Entry(m).State != EntityState.Deleted) _db.AzsMarks.Remove(m);   // no longer eligible: the grace clock restarts
        if (deleting) await _svc.AuditAsync(null, a, run.Container, null, "CleanupRun", run.FailedCount == 0, $"deleted {run.Deleted}, skipped {run.Skipped}, failed {run.FailedCount}, reclaimed {AzsLogic.Size(run.BytesReclaimed)}", jobId: run.JobId, runId: run.Id);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ExecuteAsync(AzsRun run, AzsAccount a, IAzsStore store, CancellationToken ct)
    {
        var preview = await _db.AzsRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == run.SourceRunId, CancellationToken.None);
        if (preview is null || preview.Status != "Succeeded" || preview.Truncated || preview.FinishedUtc < DateTime.UtcNow.AddHours(-_opt.PreviewValidHours))
            throw new AzsException($"The dry run is no longer valid (older than {_opt.PreviewValidHours} hours, or incomplete). Nothing was deleted; run the dry run again.");
        var source = await _db.AzsRunItems.AsNoTracking().Where(i => i.RunId == run.SourceRunId && i.Decision == "Delete").OrderBy(i => i.Id).ToListAsync(CancellationToken.None);
        // an earlier execute of this preview that was interrupted already deleted part of it: continue with the rest
        var earlier = await _db.AzsRuns.AsNoTracking().Where(r => r.SourceRunId == run.SourceRunId && r.Kind == "Execute" && r.Id != run.Id).Select(r => r.Id).ToListAsync(CancellationToken.None);
        var done = earlier.Count == 0 ? new HashSet<string>()
            : (await _db.AzsRunItems.AsNoTracking().Where(i => earlier.Contains(i.RunId) && i.Result == "Deleted").Select(i => i.Container + "/" + i.BlobName).ToListAsync(CancellationToken.None)).ToHashSet();
        var todo = source.Where(s => !done.Contains(s.Container + "/" + s.BlobName)).ToList();
        run.Matched = source.Count; run.Eligible = todo.Count; run.BytesEligible = todo.Sum(i => i.Size);
        await _db.SaveChangesAsync(CancellationToken.None);
        // Deletes are independent calls to Azure, so a group of them runs at once; the results are recorded one by one (the DbContext is not thread-safe).
        var parallel = Math.Clamp(_opt.DeleteParallelism, 1, 64);
        foreach (var group in todo.Chunk(parallel))
        {
            ct.ThrowIfCancellationRequested();
            var results = await Task.WhenAll(group.Select(s => TryDeleteAsync(store, s.Container, s.BlobName, s.ETag)));
            for (var i = 0; i < group.Length; i++)
            {
                var s = group[i];
                var item = new AzsRunItem { RunId = run.Id, Container = s.Container, BlobName = s.BlobName, Size = s.Size, LastModifiedUtc = s.LastModifiedUtc, ETag = s.ETag, Category = s.Category,
                    SetKey = s.SetKey, Decision = "Delete", Reason = s.Reason };
                Record(run, a, item, results[i], null);
                _db.AzsRunItems.Add(item);
            }
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        await _svc.AuditAsync(null, a, run.Container, null, "ExecuteRun", run.FailedCount == 0, $"preview #{run.SourceRunId}: deleted {run.Deleted}, skipped {run.Skipped}, failed {run.FailedCount}, reclaimed {AzsLogic.Size(run.BytesReclaimed)}" +
            (done.Count > 0 ? $"; {done.Count} file(s) had already been deleted by an earlier interrupted run" : ""), runId: run.Id);
    }

    /// <summary>One delete, only if the ETag still matches what was checked. Azure's protections (lease, legal hold, immutability) are reported, never bypassed.</summary>
    private async Task DeleteOneAsync(AzsRun run, AzsAccount a, IAzsStore store, AzsRunItem item, int? jobId)
        => Record(run, a, item, await TryDeleteAsync(store, item.Container, item.BlobName, item.ETag), jobId);

    private static async Task<AzsDeleteResult> TryDeleteAsync(IAzsStore store, string container, string name, string? etag)
    {
        try { return await store.DeleteAsync(container, name, etag, CancellationToken.None); }
        catch (Exception ex) { return new("Failed", AzsService.Friendly(ex)); }
    }

    private void Record(AzsRun run, AzsAccount a, AzsRunItem item, AzsDeleteResult r, int? jobId)
    {
        switch (r.Result)
        {
            case "Deleted": item.Result = "Deleted"; run.Deleted++; run.BytesReclaimed += item.Size; break;
            case "Failed": item.Result = "Failed"; run.FailedCount++; break;
            default: item.Result = "Skipped"; run.Skipped++; break;
        }
        item.ResultNote = AzsService.Clip(r.Note, 500);
        _db.AzsAudit.Add(new AzsAuditEntry { UserName = run.CreatedBy ?? "schedule", AccountId = a.Id, AccountName = a.Name, Container = item.Container, BlobName = AzsService.Clip(item.BlobName, 1024),
            Operation = "BlobDelete", JobId = jobId, RunId = run.Id, Success = r.Result == "Deleted", Detail = AzsService.Clip($"{r.Result}: {item.Reason}", 2000), Error = r.Result is "Failed" ? AzsService.Clip(r.Note, 1000) : null });
    }

    // ---------------------------------------------------------------- inventory

    private sealed record Top(string Container, string Name, long Size, DateTime? When);
    private sealed record Hit(string Container, AzsItem Item, string? Category, string? SetKey);

    /// <summary>Largest and oldest files stored per inventory for Blob insights (the overview summary keeps the first 25).</summary>
    public const int InsightTop = 200;

    private async Task InventoryAsync(AzsRun run, IAzsStore store, CancellationToken ct)
    {
        var rules = await _db.AzsClassRules.AsNoTracking().ToListAsync(CancellationToken.None);
        var now = Now();
        var containers = new List<(string Name, long Count, long Bytes, long BackupBytes, long BackupCount)>();
        var ext = new Dictionary<string, (long C, long B)>(); var tiers = new Dictionary<string, (long C, long B)>(); var cats = new Dictionary<string, (long C, long B)>();
        var largest = new PriorityQueue<Hit, long>(); var oldest = new PriorityQueue<Hit, long>(); var newest = new PriorityQueue<Top, long>();
        static void Keep<T>(PriorityQueue<T, long> q, T t, long prio, int max) { q.Enqueue(t, prio); if (q.Count > max) q.Dequeue(); }
        // files Azure would refuse to delete (lease, legal hold, time-based immutability): all counted, listed up to MaxInsightItems
        var prot = new List<Hit>(); long protCount = 0, protBytes = 0, leased = 0, held = 0, immutable = 0, leasedBackups = 0;
        var heldContainers = new List<object>();
        var names = new List<string>(); string? next = null;
        do { var p = await store.ContainersAsync(null, next, 500, ct); names.AddRange(p.Items.Select(c => c.Name)); next = p.Next; } while (next is not null && names.Count < 5000);
        foreach (var c in names)
        {
            long n = 0, bytes = 0, bb = 0, bc = 0;
            await foreach (var i in store.ScanAsync(c, null, ct))
            {
                if (run.Scanned >= _opt.MaxScanBlobs) { run.Truncated = true; break; }
                run.Scanned++; run.BytesScanned += i.Size; n++; bytes += i.Size;
                var e = AzsLogic.Extension(i.Name); e = e.Length == 0 ? "(none)" : e;
                ext[e] = ext.TryGetValue(e, out var x) ? (x.C + 1, x.B + i.Size) : (1, i.Size);
                var t = i.Tier ?? "(default)"; tiers[t] = tiers.TryGetValue(t, out var y) ? (y.C + 1, y.B + i.Size) : (1, i.Size);
                var cls = AzsLogic.Classify(c, i.Name, rules, run.AccountId); var cat = cls.Category;
                if (cat is not null) { bb += i.Size; bc++; cats[cat] = cats.TryGetValue(cat, out var z) ? (z.C + 1, z.B + i.Size) : (1, i.Size); }
                var hit = new Hit(c, i, cat, cat is null ? null : cls.SetKey);
                Keep(largest, hit, i.Size, InsightTop);
                var ticks = (i.LastModifiedUtc ?? DateTime.MinValue).Ticks;
                Keep(oldest, hit, -ticks, InsightTop); Keep(newest, new Top(c, i.Name, i.Size, i.LastModifiedUtc), ticks, 25);
                if (i.Protection(now) is { } why)
                {
                    protCount++; protBytes += i.Size;
                    switch (AzsLogic.ProtectionKind(why)) { case "leased": leased++; if (cat is not null) leasedBackups++; break; case "hold": held++; break; case "immutable": immutable++; break; }
                    if (prot.Count < _opt.MaxInsightItems) prot.Add(hit);
                }
                if (run.Scanned % 5000 == 0) { run.HeartbeatUtc = DateTime.UtcNow; await _db.SaveChangesAsync(CancellationToken.None); }
            }
            containers.Add((c, n, bytes, bb, bc));
            // a legal hold or retention policy on the container protects every file in it (listed once per container, not file by file)
            AzsContainerProtection? cp = null;
            try { cp = await store.ContainerProtectionAsync(c, ct); } catch (Exception) when (!ct.IsCancellationRequested) { /* a SAS without container rights: blob flags still apply */ }
            if (cp is not null && (cp.LegalHold || cp.RetentionPolicy))
                heldContainers.Add(new { name = c, legalHold = cp.LegalHold, retentionPolicy = cp.RetentionPolicy, versionLevelWorm = cp.VersionLevelWorm, files = n, bytes });
            if (run.Truncated) break;
        }
        static List<T> Drain<T>(PriorityQueue<T, long> q) { var l = new List<T>(); while (q.Count > 0) l.Add(q.Dequeue()); return l; }
        var big = Drain(largest).OrderByDescending(h => h.Item.Size).ToList();
        var old = Drain(oldest).OrderBy(h => h.Item.LastModifiedUtc ?? DateTime.MinValue).ToList();
        static Top T(Hit h) => new(h.Container, h.Item.Name, h.Item.Size, h.Item.LastModifiedUtc);
        var backupBytes = cats.Values.Sum(v => v.B);
        run.Protected = protCount;
        run.SummaryJson = JsonSerializer.Serialize(new
        {
            source = "Listed from Azure by VishAi (sizes are blob content lengths; snapshots, versions and deleted blobs are not counted)",
            containersTotal = names.Count, blobs = run.Scanned, bytes = run.BytesScanned, backupBytes, backupCount = cats.Values.Sum(v => v.C), truncated = run.Truncated,
            containers = containers.OrderByDescending(c => c.Bytes).Select(c => new { name = c.Name, count = c.Count, bytes = c.Bytes, backupBytes = c.BackupBytes, backupCount = c.BackupCount }),
            extensions = ext.OrderByDescending(k => k.Value.B).Take(30).Select(k => new { ext = k.Key, count = k.Value.C, bytes = k.Value.B }),
            tiers = tiers.Select(k => new { tier = k.Key, count = k.Value.C, bytes = k.Value.B }),
            categories = cats.Select(k => new { category = k.Key, count = k.Value.C, bytes = k.Value.B }),
            largest = big.Take(25).Select(T), oldest = old.Take(25).Select(T), newest = Drain(newest).OrderByDescending(t => t.When),
            insights = new { @protected = protCount, protectedBytes = protBytes, leased, legalHold = held, immutable, leasedBackups, listed = prot.Count, listLimit = _opt.MaxInsightItems, heldContainers }
        }, AzsLogic.Json);
        await _db.SaveChangesAsync(CancellationToken.None);

        // Blob insights read these rows of the latest finished inventory; rows of older inventories of the account are removed (their summary stays for the trend)
        var added = 0;
        foreach (var (list, decision) in new[] { (prot, "Protected"), (big, "Largest"), (old, "Oldest") })
            foreach (var h in list)
            {
                _db.AzsRunItems.Add(new AzsRunItem { RunId = run.Id, Container = h.Container, BlobName = AzsService.Clip(h.Item.Name, 1024)!, Size = h.Item.Size, LastModifiedUtc = h.Item.LastModifiedUtc,
                    ETag = AzsService.Clip(h.Item.ETag, 100), Category = h.Category, SetKey = AzsService.Clip(h.SetKey, 400), Decision = decision, Reason = AzsService.Clip(h.Item.Protection(now), 500) });
                if (++added % 500 == 0) await _db.SaveChangesAsync(CancellationToken.None);
            }
        await _db.SaveChangesAsync(CancellationToken.None);
        var older = _db.AzsRuns.Where(r => r.AccountId == run.AccountId && r.Kind == "Inventory" && r.Id < run.Id).Select(r => r.Id);
        await _db.AzsRunItems.Where(i => older.Contains(i.RunId)).ExecuteDeleteAsync(CancellationToken.None);
    }

    // ---------------------------------------------------------------- background + notify

    private async Task BackgroundAsync(long runId, CancellationTokenSource stop, StrongBox<bool> swept, CancellationToken ct)
    {
        var lastBeat = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var state = await db.AzsRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => new { r.StopRequested, r.Status }).FirstOrDefaultAsync(ct);
                if (state is not null && state.Status != "Running") { swept.Value = true; stop.Cancel(); }
                else if (!stop.IsCancellationRequested && state?.StopRequested == true) stop.Cancel();
                if (DateTime.UtcNow - lastBeat >= TimeSpan.FromSeconds(15))
                {
                    await db.AzsRuns.Where(r => r.Id == runId && r.Status == "Running").ExecuteUpdateAsync(u => u.SetProperty(r => r.HeartbeatUtc, DateTime.UtcNow), ct);
                    lastBeat = DateTime.UtcNow;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _log.LogWarning(ex, "Background check of storage run {Id} failed.", runId); }
        }
    }

    private async Task NotifyAsync(AzsRun run)
    {
        try
        {
            if (run.JobId is null) return;
            var job = await _db.AzsJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == run.JobId);
            if (job is null || job.NotifyOn == "never" || (job.NotifyOn == "failure" && run.Status == "Succeeded")) return;
            var (to, _) = SjLogic.ParseEmails(job.NotifyEmails);
            if (to.Count == 0) return;
            string H(string? s) => WebUtility.HtmlEncode(s ?? "");
            var sb = new StringBuilder();
            sb.Append($"<h3 style=\"font-family:Segoe UI,Arial\">Storage job \"{H(job.Name)}\": {H(run.Status)}</h3><table style=\"font-family:Segoe UI,Arial;font-size:13px\" cellpadding=\"4\">");
            void Row(string k, string v) => sb.Append($"<tr><td><b>{H(k)}</b></td><td>{H(v)}</td></tr>");
            Row("Account / container", $"{run.AccountName} / {run.Container ?? "(all)"}"); Row("Mode", run.Mode == "Delete" ? "Delete (approved)" : "Dry run (nothing deleted)");
            Row("Files scanned", run.Scanned.ToString("N0")); Row("Eligible", $"{run.Eligible:N0} ({AzsLogic.Size(run.BytesEligible)})");
            Row("Deleted", $"{run.Deleted:N0} ({AzsLogic.Size(run.BytesReclaimed)} reclaimed)"); Row("Skipped / failed", $"{run.Skipped:N0} / {run.FailedCount:N0}");
            if (run.Error is not null) Row("Note", run.Error);
            sb.Append("</table><p style=\"font-family:Segoe UI,Arial;font-size:12px;color:#666\">Details: Azure Storage › Scheduled jobs › run #" + run.Id + ".</p>");
            await _email.SendAsync(to, Array.Empty<string>(), $"[VishAi] Storage job {job.Name}: {run.Status}", sb.ToString(), Array.Empty<EmailAttachment>(), CancellationToken.None);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Storage run {Id}: notification e-mail failed.", run.Id); }
    }
}
