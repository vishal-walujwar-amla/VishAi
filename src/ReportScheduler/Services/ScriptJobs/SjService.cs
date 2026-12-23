using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.ZnodeUpgrade;

namespace ReportScheduler.Services.ScriptJobs;

public sealed record SjStepBody(int? Id, string? Name, string? TargetRef, string? TargetDb, string? Script, string? OnFailure, int? RetryCount, int? RetryDelaySeconds, int? TimeoutSeconds, bool? Enabled, bool? UseTransaction = null);
public sealed record SjJobBody(string? Name, string? Description, bool? Enabled, string? Cron, string? TimeZoneId, string? NotifyOn, string? NotifyEmails, SjStepBody[]? Steps);
/// <summary>Approval: the typed job name and the hash of the job exactly as the approver was shown it.</summary>
public sealed record SjConfirmBody(string? Confirm, string? Hash = null);
public sealed record SjEnabledBody(bool Enabled);
public sealed record SjTestBody(string? TargetRef, string? TargetDb);

/// <summary>
/// Scheduled script jobs: ordered T-SQL steps on databases of added instances, run one after another on a cron schedule or on demand.
/// A job runs only after an administrator approved exactly its current steps (typing the job name); editing a step, its target or its script
/// withdraws the approval. Registered servers must have "Allow changes" on. Runs are executed by <see cref="SjRunner"/>.
/// </summary>
public sealed class SjService
{
    public const string AppName = "VishAi ScriptJobs";
    public static string RecurringId(int jobId) => "script-job-" + jobId;

    private readonly AppDbContext _db; private readonly EndpointResolver _resolver; private readonly MonitorTargets _targets;
    private readonly IBackgroundJobClient _jobs; private readonly IRecurringJobManager _recurring; private readonly MonitorAuditor _audit; private readonly ILogger<SjService> _log;

    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public SjService(AppDbContext db, EndpointResolver resolver, MonitorTargets targets, IBackgroundJobClient jobs, IRecurringJobManager recurring, MonitorAuditor audit, ILogger<SjService> log, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    { _db = db; _resolver = resolver; _targets = targets; _jobs = jobs; _recurring = recurring; _audit = audit; _log = log; _gate = gate; }

    /// <summary>A running run whose worker has not reported for this long is treated as interrupted.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(3);

    // ------------------------------------------------------------------ connections

    /// <summary>A dedicated, unpooled connection to one database of an added instance, named so monitoring and the profiler leave it out.</summary>
    public async Task<SqlConnection> OpenAsync(string? connRef, string? database, CancellationToken ct)
    {
        if (!ZupService.IsValidRef(connRef)) throw new ZupException("Choose one of the added instances.");
        if (!MonitorTargets.IsValidDatabaseName(database)) throw new ZupException("Choose a database.");
        var e = await _resolver.ResolveAsync(connRef, database, ct) ?? throw new ZupException("That instance is not available any more.");
        var b = new SqlConnectionStringBuilder(e.Connection.ConnectionString) { ApplicationName = AppName, Pooling = false, InitialCatalog = database!.Trim() };
        var c = new SqlConnection(b.ConnectionString);
        try { await c.OpenAsync(ct); return c; } catch { await c.DisposeAsync(); throw; }
    }

    public async Task<string> InstanceNameAsync(string connRef, CancellationToken ct)
    {
        try { return (await _resolver.ResolveAsync(connRef, null, ct))?.Name ?? connRef; } catch (Exception) { return connRef; }
    }

    /// <summary>@@SERVERNAME, the platform and the version of the connected server.</summary>
    public static async Task<(string Server, string Platform, string Version)> DescribeAsync(SqlConnection c, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT CAST(@@SERVERNAME AS nvarchar(256)), CAST(SERVERPROPERTY('EngineEdition') AS int), CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) + N' ' + CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40))", c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return (r.IsDBNull(0) ? c.DataSource : r.GetString(0), SjLogic.PlatformOf(r.IsDBNull(1) ? 0 : r.GetInt32(1)), r.IsDBNull(2) ? "" : r.GetString(2));
    }

    /// <summary>Connects to the step's database and says what it is, and whether a job may write there.</summary>
    public async Task<object> TestAsync(SjTestBody b, CancellationToken ct)
    {
        await using var c = await OpenAsync(b.TargetRef, b.TargetDb, ct);
        var d = await DescribeAsync(c, ct);
        return new { instance = await InstanceNameAsync(b.TargetRef!, ct), server = d.Server, database = c.Database, platform = d.Platform, version = d.Version, gate = await GateAsync(b.TargetRef, ct) };
    }

    /// <summary>Null when jobs may write to the instance; else why not. Registered servers need their "Allow changes" flag; the application database is never a target.</summary>
    public async Task<string?> GateAsync(string? connRef, CancellationToken ct, string? database = null, string? sql = null, string? user = null, bool audited = false)
    {
        if (_gate is not null)
        {
            // Guardrails: lock switch, application database, Allow changes on every kind of target (registered, vault, saved), forbidden commands.
            // The approval (typed job name over the hashed steps) is the confirmation.
            var req = new ReportScheduler.Services.Guardrails.WriteRequest("ScriptJobs", connRef ?? "", database, sql, null, user, Confirmed: true);
            var d = audited ? await _gate.CheckAsync(req, ct) : await _gate.PeekAsync(req, ct);
            return d.Allowed ? null : d.Message;
        }
        if (connRef is null || !connRef.StartsWith("m:") || !int.TryParse(connRef.AsSpan(2), out var id)) return null;
        if (id == MonitorTargets.SchedulerDbId) return "The VishAi application database cannot be a job target.";
        var t = await _targets.GetAsync(id, ct);
        if (t is null) return "That registered server does not exist any more.";
        return t.AllowChanges ? null : $"The registered server \"{t.Name}\" does not allow changes. Turn on \"Allow changes\" for it on the Databases page first.";
    }

    // ------------------------------------------------------------------ jobs

    private static SjStepDef Def(SjStepBody s, int seq) => new(seq, s.Name?.Trim(), s.TargetRef, s.TargetDb?.Trim(), s.Script, SjLogic.NormalFailure(s.OnFailure),
        s.RetryCount ?? 0, s.RetryDelaySeconds ?? 60, s.TimeoutSeconds ?? 3600, s.Enabled ?? true, s.UseTransaction ?? true);
    internal static SjStepDef Def(SjStep s) => new(s.Seq, s.Name, s.TargetRef, s.TargetDb, s.Script, s.OnFailure, s.RetryCount, s.RetryDelaySeconds, s.TimeoutSeconds, s.Enabled, s.UseTransaction);

    /// <summary>The rules plus the per-instance gates (Allow changes), for the editor and for approval.</summary>
    public async Task<List<SjIssue>> IssuesAsync(SjJobBody b, CancellationToken ct)
    {
        var defs = (b.Steps ?? Array.Empty<SjStepBody>()).Select((s, i) => Def(s, i + 1)).ToList();
        var issues = SjLogic.Validate(b.Name, b.Cron, b.TimeZoneId, b.NotifyOn, b.NotifyEmails, defs);
        foreach (var s in defs.Where(s => s.Enabled && ZupService.IsValidRef(s.TargetRef)))
            if (await GateAsync(s.TargetRef, ct, s.TargetDb, s.Script) is { } why) issues.Add(new(s.Seq, why, true));
        return issues;
    }

    public async Task<object> ValidateAsync(SjJobBody b, CancellationToken ct)
    {
        var issues = await IssuesAsync(b, ct);
        var defs = (b.Steps ?? Array.Empty<SjStepBody>()).Select((s, i) => Def(s, i + 1)).ToList();
        return new { issues, hash = SjLogic.Hash(defs, b.Cron, b.TimeZoneId, b.NotifyEmails), schedule = SjLogic.Describe(b.Cron, b.TimeZoneId), next = SjLogic.Occurrences(b.Cron, b.TimeZoneId, DateTime.UtcNow, DateTime.UtcNow.AddDays(31), 5) };
    }

    /// <summary>
    /// Creates or updates a job and its steps. Problems in the job itself are refused; a target whose server does not allow changes is saved
    /// but blocks approval. The approval stays only when the steps are exactly what was approved.
    /// </summary>
    public async Task<(int Id, bool Approved, List<SjIssue> Issues)> SaveAsync(int? id, SjJobBody b, string? user, CancellationToken ct, ISet<string>? allowedRefs = null)
    {
        var defs = (b.Steps ?? Array.Empty<SjStepBody>()).Select((s, i) => Def(s, i + 1)).ToList();
        var issues = SjLogic.Validate(b.Name, b.Cron, b.TimeZoneId, b.NotifyOn, b.NotifyEmails, defs);
        if (issues.FirstOrDefault(i => i.Blocking) is { } first) throw new ZupException((first.Step is { } n ? $"Step {n}: " : "") + first.Text);
        var name = b.Name!.Trim();
        if (await _db.SjJobs.AnyAsync(j => !j.IsArchived && j.Name == name && j.Id != (id ?? 0), ct)) throw new ZupException($"A job named \"{name}\" already exists.");

        SjJob job;
        if (id is { } existing)
        {
            job = await _db.SjJobs.FirstOrDefaultAsync(j => j.Id == existing && !j.IsArchived, ct) ?? throw new ZupException("That job does not exist any more.");
            job.ModifiedBy = user; job.ModifiedUtc = DateTime.UtcNow;
        }
        else { job = new SjJob { CreatedBy = user }; _db.SjJobs.Add(job); }
        job.Name = name; job.Description = ZupText.Clip(b.Description?.Trim(), 490); job.Enabled = b.Enabled ?? true;
        job.Cron = string.IsNullOrWhiteSpace(b.Cron) ? null : b.Cron.Trim(); job.TimeZoneId = string.IsNullOrWhiteSpace(b.TimeZoneId) ? "UTC" : b.TimeZoneId.Trim();
        job.NotifyOn = (b.NotifyOn ?? "failure").ToLowerInvariant(); job.NotifyEmails = string.Join("; ", SjLogic.ParseEmails(b.NotifyEmails).Emails);
        await _db.SaveChangesAsync(ct);

        var old = await _db.SjSteps.Where(s => s.JobId == job.Id).ToListAsync(ct);
        var keep = new HashSet<int>();
        var names = new Dictionary<string, string>();
        var input = b.Steps ?? Array.Empty<SjStepBody>();
        for (var i = 0; i < input.Length; i++)
        {
            var d = defs[i];
            var row = input[i].Id is { } sid ? old.FirstOrDefault(o => o.Id == sid) : null;
            // a new or re-targeted step may only use an instance this person may use (vault grants); unchanged steps keep theirs
            if (allowedRefs is not null && (row is null || row.TargetRef != d.TargetRef) && !allowedRefs.Contains(d.TargetRef!))
            {
                _db.ChangeTracker.Clear();
                throw new ZupException($"Step {d.Seq}: you may not use that instance (it is not in your list of instances).");
            }
            if (row is null) { row = new SjStep { JobId = job.Id }; _db.SjSteps.Add(row); } else keep.Add(row.Id);
            if (row.TargetRef != d.TargetRef || row.TargetInstance.Length == 0)
            {
                if (!names.TryGetValue(d.TargetRef!, out var inst)) names[d.TargetRef!] = inst = ZupText.Clip(await InstanceNameAsync(d.TargetRef!, ct), 190) ?? d.TargetRef!;
                if (row.TargetRef != d.TargetRef) row.Platform = null;
                row.TargetInstance = inst;
            }
            row.Seq = d.Seq; row.Name = d.Name!; row.TargetRef = d.TargetRef!; row.TargetDb = d.TargetDb!; row.Script = d.Script!.Replace("\r\n", "\n");
            row.OnFailure = d.OnFailure!; row.RetryCount = d.RetryCount; row.RetryDelaySeconds = d.RetryDelaySeconds; row.TimeoutSeconds = d.TimeoutSeconds; row.Enabled = d.Enabled; row.UseTransaction = d.UseTransaction;
        }
        _db.SjSteps.RemoveRange(old.Where(o => !keep.Contains(o.Id)));
        await _db.SaveChangesAsync(ct);

        var hash = await HashAsync(job.Id, ct);
        var approved = job.ApprovedHash == hash;
        // the approver and time stay as a record of the last approval; only the hash (what may run) is withdrawn
        if (!approved && job.ApprovedHash is not null) { job.ApprovedHash = null; await _db.SaveChangesAsync(ct); }
        Sync(job);
        await _audit.WriteAsync(user, null, null, "ScriptJobSave", null, true, 0, $"Saved script job \"{job.Name}\" ({input.Length} step(s), {SjLogic.Describe(job.Cron, job.TimeZoneId)}{(approved ? "" : ", waiting for approval")})");
        return (job.Id, approved, await IssuesAsync(b, ct));
    }

    private async Task<string> HashAsync(int jobId, CancellationToken ct)
    {
        var job = await _db.SjJobs.AsNoTracking().FirstAsync(j => j.Id == jobId, ct);
        return JobHash(job, await _db.SjSteps.AsNoTracking().Where(s => s.JobId == jobId).OrderBy(s => s.Seq).ToListAsync(ct));
    }

    /// <summary>What an approval covers for this job: its steps, schedule and e-mail recipients (<see cref="SjLogic.Hash"/>).</summary>
    internal static string JobHash(SjJob j, IEnumerable<SjStep> steps) => SjLogic.Hash(steps.Select(Def), j.Cron, j.TimeZoneId, j.NotifyEmails);

    private async Task<SjJob> JobAsync(int id, CancellationToken ct) =>
        await _db.SjJobs.FirstOrDefaultAsync(j => j.Id == id && !j.IsArchived, ct) ?? throw new ZupException("That job does not exist any more.");

    /// <summary>Approves exactly the current steps. The administrator types the job name; every blocking problem (including a server that does not allow changes) refuses.</summary>
    public async Task ApproveAsync(int id, string? confirm, string? reviewedHash, string? user, CancellationToken ct)
    {
        var job = await JobAsync(id, ct);
        if (!string.Equals((confirm ?? "").Trim(), job.Name, StringComparison.Ordinal)) throw new ZupException($"Type the job name exactly ({job.Name}) to approve it.");
        var steps = await _db.SjSteps.AsNoTracking().Where(s => s.JobId == id).OrderBy(s => s.Seq).ToListAsync(ct);
        var current = JobHash(job, steps);
        // the approver approves what they were shown: a change saved by someone else meanwhile is refused, never approved unseen
        if (!string.Equals(reviewedHash, current, StringComparison.OrdinalIgnoreCase))
            throw new ZupException("The job changed after you opened it. Reload the page, review the steps again and approve.");
        var issues = await IssuesAsync(BodyOf(job, steps), ct);
        if (issues.FirstOrDefault(i => i.Blocking) is { } first) throw new ZupException("Cannot approve: " + (first.Step is { } n ? $"step {n}: " : "") + first.Text);
        job.ApprovedHash = current; job.ApprovedBy = user; job.ApprovedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        Sync(job);
        await _audit.WriteAsync(user, null, null, "ScriptJobApprove", null, true, 0, $"Approved script job \"{job.Name}\" ({steps.Count} step(s) on {string.Join(", ", steps.Select(s => s.TargetInstance + "/" + s.TargetDb).Distinct())})");
    }

    public async Task SetEnabledAsync(int id, bool enabled, string? user, CancellationToken ct)
    {
        var job = await JobAsync(id, ct);
        job.Enabled = enabled; job.ModifiedBy = user; job.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        Sync(job);
        await _audit.WriteAsync(user, null, null, "ScriptJobSchedule", null, true, 0, $"Schedule of script job \"{job.Name}\" turned {(enabled ? "on" : "off")}");
    }

    /// <summary>Removes a job from the list (its runs stay in the history). Refused while a run is queued or running.</summary>
    public async Task ArchiveAsync(int id, string? user, CancellationToken ct)
    {
        var job = await JobAsync(id, ct);
        if (await _db.SjRuns.AnyAsync(r => r.JobId == id && (r.Status == "Queued" || r.Status == "Running"), ct)) throw new ZupException("A run of this job is queued or running. Stop it first.");
        job.IsArchived = true; job.Enabled = false; job.ModifiedBy = user; job.ModifiedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        Sync(job);
        await _audit.WriteAsync(user, null, null, "ScriptJobRemove", null, true, 0, $"Removed script job \"{job.Name}\" (its run history is kept)");
    }

    private static SjJobBody BodyOf(SjJob j, IEnumerable<SjStep> steps) => new(j.Name, j.Description, j.Enabled, j.Cron, j.TimeZoneId, j.NotifyOn, j.NotifyEmails,
        steps.OrderBy(s => s.Seq).Select(s => new SjStepBody(s.Id, s.Name, s.TargetRef, s.TargetDb, s.Script, s.OnFailure, s.RetryCount, s.RetryDelaySeconds, s.TimeoutSeconds, s.Enabled, s.UseTransaction)).ToArray());

    /// <summary>One job with its steps (scripts included: the editor shows them), approval state, problems and next run.</summary>
    public async Task<object> JobDetailAsync(int id, CancellationToken ct)
    {
        var j = await _db.SjJobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && !x.IsArchived, ct) ?? throw new ZupException("That job does not exist.");
        var steps = await _db.SjSteps.AsNoTracking().Where(s => s.JobId == id).OrderBy(s => s.Seq).ToListAsync(ct);
        var hash = JobHash(j, steps);
        var last = await _db.SjRuns.AsNoTracking().Where(r => r.JobId == id).OrderByDescending(r => r.Id).Select(r => new { r.Id, r.Status }).FirstOrDefaultAsync(ct);
        var lastSteps = last is null ? new() : await _db.SjRunSteps.AsNoTracking().Where(s => s.RunId == last.Id).Select(s => new { s.StepId, s.Status, s.DurationMs }).ToListAsync(ct);
        return new
        {
            job = new { j.Id, j.Name, j.Description, j.Enabled, j.Cron, j.TimeZoneId, j.NotifyOn, j.NotifyEmails, j.ApprovedBy, j.ApprovedUtc, j.CreatedBy, j.CreatedUtc, j.ModifiedBy, j.ModifiedUtc,
                hash, approved = j.ApprovedHash == hash, wasApproved = j.ApprovedBy is not null, schedule = SjLogic.Describe(j.Cron, j.TimeZoneId),
                next = j.Enabled ? SjLogic.Occurrences(j.Cron, j.TimeZoneId, DateTime.UtcNow, DateTime.UtcNow.AddDays(31), 5) : new() },
            steps = steps.Select(s => new { s.Id, s.Seq, s.Name, s.TargetRef, s.TargetInstance, s.TargetDb, s.Platform, s.Script, s.OnFailure, s.RetryCount, s.RetryDelaySeconds, s.TimeoutSeconds, s.Enabled, s.UseTransaction,
                last = lastSteps.FirstOrDefault(x => x.StepId == s.Id) }),
            lastRun = last,
            issues = await IssuesAsync(BodyOf(j, steps), ct)
        };
    }

    // ------------------------------------------------------------------ schedule

    /// <summary>Puts the job's cron into Hangfire, or removes it (off, archived, not approved, on demand only).</summary>
    public void Sync(SjJob j)
    {
        try
        {
            if (j.IsArchived || !j.Enabled || string.IsNullOrWhiteSpace(j.Cron) || j.ApprovedHash is null || SjLogic.Zone(j.TimeZoneId) is not { } tz) { _recurring.RemoveIfExists(RecurringId(j.Id)); return; }
            var id = j.Id;
            _recurring.AddOrUpdate<SjRunner>(RecurringId(id), r => r.FireAsync(id, CancellationToken.None), j.Cron, new RecurringJobOptions { TimeZone = tz });
        }
        catch (Exception ex) { _log.LogWarning(ex, "Script job {Id}: the schedule could not be synchronised.", j.Id); }
    }

    public async Task SyncAllAsync(CancellationToken ct)
    {
        foreach (var j in await _db.SjJobs.AsNoTracking().ToListAsync(ct)) Sync(j);
    }

    // ------------------------------------------------------------------ runs

    /// <summary>Starts a run of the approved job now (as the user).</summary>
    public async Task<long> RunNowAsync(int id, string? user, CancellationToken ct)
    {
        var job = await JobAsync(id, ct);
        var steps = await _db.SjSteps.AsNoTracking().Where(s => s.JobId == id).OrderBy(s => s.Seq).ToListAsync(ct);
        if (job.ApprovedHash != JobHash(job, steps)) throw new ZupException("The job is not approved in its current form. Approve it first.");
        var runId = await CreateRunAsync(job, steps, "Manual", user, 1, null, ct);
        await _audit.WriteAsync(user, null, null, "ScriptJobRun", null, true, 0, $"Started script job \"{job.Name}\" (run #{runId})");
        return runId;
    }

    /// <summary>
    /// Creates a Queued run with a copy of each step, then enqueues it. Steps before <paramref name="fromSeq"/> are recorded as Skipped
    /// (they completed in the run being retried). At most one queued or running run per job (unique index).
    /// </summary>
    internal async Task<long> CreateRunAsync(SjJob job, List<SjStep> steps, string trigger, string? user, int fromSeq, long? retryOf, CancellationToken ct)
    {
        var run = new SjRun { JobId = job.Id, JobName = job.Name, Trigger = trigger, JobHash = job.ApprovedHash ?? "", CreatedBy = user, Status = "Queued", HeartbeatUtc = DateTime.UtcNow, RetryOfRunId = retryOf };
        _db.SjRuns.Add(run);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); throw new ZupException("A run of this job is already queued or running."); }
        foreach (var s in steps)
        {
            var before = s.Seq < fromSeq;
            _db.SjRunSteps.Add(new SjRunStep
            {
                RunId = run.Id, StepId = s.Id, Seq = s.Seq, Name = s.Name, TargetRef = s.TargetRef, TargetInstance = s.TargetInstance, TargetDb = s.TargetDb, Platform = s.Platform,
                Script = s.Script, OnFailure = s.OnFailure, RetryCount = s.RetryCount, RetryDelaySeconds = s.RetryDelaySeconds, TimeoutSeconds = s.TimeoutSeconds, UseTransaction = s.UseTransaction,
                Status = before || !s.Enabled ? "Skipped" : "Pending",
                Note = before ? $"Completed in run #{retryOf}; this retry starts at step {fromSeq}." : !s.Enabled ? "The step is disabled." : null
            });
        }
        _db.SjRunLogs.Add(new SjRunLog { RunId = run.Id, Message = trigger switch
        {
            "Schedule" => "Queued by the schedule.",
            "Retry" => $"Queued by {user}: retry of run #{retryOf} from step {fromSeq}.",
            _ => $"Queued by {user}."
        } });
        await _db.SaveChangesAsync(ct);
        var id = run.Id;
        run.HangfireJobId = _jobs.Enqueue<SjRunner>(r => r.RunAsync(id, CancellationToken.None));
        await _db.SaveChangesAsync(ct);
        return id;
    }

    /// <summary>The schedule fired but the run cannot start (not approved, still running): kept as a Skipped run so the history says why.</summary>
    internal async Task RecordSkippedAsync(SjJob job, string why, CancellationToken ct)
    {
        var run = new SjRun { JobId = job.Id, JobName = job.Name, Trigger = "Schedule", Status = "Skipped", Error = ZupText.Clip(why, 1990), JobHash = job.ApprovedHash ?? "", CreatedBy = "schedule", FinishedUtc = DateTime.UtcNow };
        _db.SjRuns.Add(run);
        await _db.SaveChangesAsync(ct);
        _db.SjRunLogs.Add(new SjRunLog { RunId = run.Id, Level = "warn", Message = "The schedule fired but nothing ran: " + why });
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Retries a failed or stopped run as a new run that starts at the step that failed (the approved job must still be the same).</summary>
    public async Task<long> RetryAsync(long runId, string? user, CancellationToken ct)
    {
        var run = await _db.SjRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw new ZupException("That run does not exist.");
        if (run.Status is not ("Failed" or "Stopped" or "CompletedWithErrors")) throw new ZupException("Only a failed, stopped or partly failed run can be retried.");
        var job = await JobAsync(run.JobId, ct);
        var steps = await _db.SjSteps.AsNoTracking().Where(s => s.JobId == job.Id).OrderBy(s => s.Seq).ToListAsync(ct);
        var hash = JobHash(job, steps);
        if (job.ApprovedHash != hash) throw new ZupException("The job is not approved in its current form. Approve it first.");
        if (run.JobHash != hash) throw new ZupException("The job changed since this run, so its steps no longer match. Use Run now instead.");
        var runSteps = await _db.SjRunSteps.AsNoTracking().Where(s => s.RunId == runId).Select(s => new { s.Seq, s.Status }).ToListAsync(ct);
        var from = SjLogic.RetryFrom(runSteps.Select(s => (s.Seq, s.Status))) ?? throw new ZupException("No step of this run failed.");
        var id = await CreateRunAsync(job, steps, "Retry", user, from, runId, ct);
        await _audit.WriteAsync(user, null, null, "ScriptJobRetry", null, true, 0, $"Retried script job \"{job.Name}\" run #{runId} from step {from} (run #{id})");
        return id;
    }

    /// <summary>Stops a queued run at once, or asks a running one to stop (the running batch is cancelled on the server and rolled back).</summary>
    public async Task StopAsync(long id, string? user, CancellationToken ct)
    {
        var run = await _db.SjRuns.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new ZupException("That run does not exist.");
        if (run.Status == "Queued")
        {
            run.Status = "Stopped"; run.FinishedUtc = DateTime.UtcNow;
            foreach (var s in await _db.SjRunSteps.Where(s => s.RunId == id && s.Status == "Pending").ToListAsync(ct)) { s.Status = "Cancelled"; s.Note = "Stopped before it started."; }
            _db.SjRunLogs.Add(new SjRunLog { RunId = id, Level = "warn", Message = $"Stopped by {user} before it started." });
            await _db.SaveChangesAsync(ct);
            if (run.HangfireJobId is not null) try { _jobs.Delete(run.HangfireJobId); } catch { /* the job finds the run Stopped and does nothing */ }
        }
        else if (run.Status == "Running")
        {
            run.StopRequested = true;
            _db.SjRunLogs.Add(new SjRunLog { RunId = id, Level = "warn", Message = $"Stop requested by {user}." });
            await _db.SaveChangesAsync(ct);
        }
        else throw new ZupException("The run is already finished.");
        await _audit.WriteAsync(user, null, null, "ScriptJobStop", null, true, 0, $"Stop of script job run #{id} ({run.JobName})");
    }

    /// <summary>A run that says Running but whose worker stopped reporting is marked Failed (interrupted); its running step's transaction was rolled back by SQL Server.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var limit = DateTime.UtcNow - StaleAfter;
        foreach (var r in await _db.SjRuns.Where(r => r.Status == "Running" && r.HeartbeatUtc < limit).ToListAsync(ct))
            await MarkInterruptedAsync(r, "The worker stopped reporting (application restart or crash)", ct);
    }

    internal async Task MarkInterruptedAsync(SjRun run, string why, CancellationToken ct)
    {
        foreach (var s in await _db.SjRunSteps.Where(s => s.RunId == run.Id && (s.Status == "Running" || s.Status == "Pending")).ToListAsync(ct))
        {
            if (s.Status == "Running") { s.Status = "Failed"; s.Error = why + (s.Atomic ? ": the step ran in a transaction, so SQL Server rolled it back." : ": batches that finished before it stay committed."); }
            else { s.Status = "Cancelled"; s.Note = "Not run: the run was interrupted."; }
            s.FinishedUtc = DateTime.UtcNow;
        }
        run.Status = "Failed"; run.Error = ZupText.Clip(why, 1990); run.FinishedUtc = DateTime.UtcNow;
        _db.SjRunLogs.Add(new SjRunLog { RunId = run.Id, Level = "error", Message = why + ". Retry the run to carry on from the interrupted step." });
        await _db.SaveChangesAsync(ct);
    }

    public async Task<object> RunDetailAsync(long id, long afterLog, CancellationToken ct)
    {
        await SweepAsync(ct);
        var r = await _db.SjRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new ZupException("That run does not exist.");
        var steps = await _db.SjRunSteps.AsNoTracking().Where(s => s.RunId == id).OrderBy(s => s.Seq)
            .Select(s => new { s.Id, s.StepId, s.Seq, s.Name, s.TargetInstance, s.TargetDb, s.Server, s.Platform, s.OnFailure, s.RetryCount, s.UseTransaction, s.Status, s.Atomic, s.Attempts, s.BatchesTotal, s.BatchesDone, s.RowsAffected, s.Error, s.ErrorBatch, s.ErrorLine, s.Note, s.StartedUtc, s.FinishedUtc, s.DurationMs })
            .ToListAsync(ct);
        var logs = await _db.SjRunLogs.AsNoTracking().Where(l => l.RunId == id && l.Id > afterLog).OrderBy(l => l.Id).Take(500).ToListAsync(ct);
        var job = await _db.SjJobs.AsNoTracking().Where(j => j.Id == r.JobId).Select(j => new { j.Id, j.IsArchived, j.ApprovedHash }).FirstOrDefaultAsync(ct);
        var retryFrom = r.Status is "Failed" or "Stopped" or "CompletedWithErrors" ? SjLogic.RetryFrom(steps.Select(s => (s.Seq, s.Status))) : null;
        var canRetry = retryFrom is not null && job is { IsArchived: false } && job.ApprovedHash == r.JobHash
            && !await _db.SjRuns.AnyAsync(x => x.JobId == r.JobId && (x.Status == "Queued" || x.Status == "Running"), ct);
        var exec = r.Status == "Running" ? r.ExecMs + (long)(DateTime.UtcNow - (r.StartedUtc ?? DateTime.UtcNow)).TotalMilliseconds : r.ExecMs;
        return new
        {
            run = new { r.Id, r.JobId, r.JobName, r.Trigger, r.Status, r.StopRequested, r.Error, r.RetryOfRunId, r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc, execMs = exec, jobExists = job is { IsArchived: false } },
            retry = new { can = canRetry, from = retryFrom },
            steps,
            logs = logs.Select(l => new { l.Id, l.StepId, l.Utc, l.Level, l.Message })
        };
    }

    public async Task<List<object>> RunsAsync(int? jobId, int take, CancellationToken ct)
    {
        await SweepAsync(ct);
        var q = _db.SjRuns.AsNoTracking().AsQueryable();
        if (jobId is { } j) q = q.Where(r => r.JobId == j);
        var runs = await q.OrderByDescending(r => r.Id).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
        var ids = runs.Select(r => r.Id).ToList();
        var counts = await _db.SjRunSteps.AsNoTracking().Where(s => ids.Contains(s.RunId)).GroupBy(s => s.RunId)
            .Select(g => new { g.Key, total = g.Count(), ok = g.Count(s => s.Status == "Succeeded"), failed = g.Count(s => s.Status == "Failed"), running = g.Where(s => s.Status == "Running").Select(s => (int?)s.Seq).FirstOrDefault() })
            .ToDictionaryAsync(x => x.Key, ct);
        return runs.Select(r => { var c = counts.GetValueOrDefault(r.Id); return (object)new { r.Id, r.JobId, r.JobName, r.Trigger, r.Status, r.Error, r.CreatedBy, r.CreatedUtc, r.StartedUtc, r.FinishedUtc, r.ExecMs,
            total = c?.total ?? 0, ok = c?.ok ?? 0, failed = c?.failed ?? 0, runningStep = c?.running }; }).ToList();
    }

    /// <summary>
    /// Everything the overview shows in one call: the jobs with their steps (no scripts), last run and next fire time, the counters, the runs
    /// now going, and the timeline (runs of the last 24 hours and fire times of the next 24).
    /// </summary>
    public async Task<object> OverviewAsync(CancellationToken ct)
    {
        await SweepAsync(ct);
        var now = DateTime.UtcNow;
        var jobs = await _db.SjJobs.AsNoTracking().Where(j => !j.IsArchived).OrderBy(j => j.Name).ToListAsync(ct);
        var ids = jobs.Select(j => j.Id).ToList();
        var steps = await _db.SjSteps.AsNoTracking().Where(s => ids.Contains(s.JobId)).OrderBy(s => s.Seq).ToListAsync(ct);
        var lastRuns = (await _db.SjRuns.AsNoTracking().Where(r => ids.Contains(r.JobId) && r.Status != "Skipped").GroupBy(r => r.JobId).Select(g => g.OrderByDescending(r => r.Id).First()).ToListAsync(ct)).ToDictionary(r => r.JobId);
        var since = now.AddHours(-24);
        var recent = await _db.SjRuns.AsNoTracking().Where(r => r.CreatedUtc >= since || r.Status == "Queued" || r.Status == "Running").OrderBy(r => r.Id).Take(2000)
            .Select(r => new { r.Id, r.JobId, r.Status, r.Trigger, r.CreatedUtc, r.StartedUtc, r.FinishedUtc }).ToListAsync(ct);
        var weekAgo = now.AddDays(-7);
        var week = await _db.SjRuns.AsNoTracking().Where(r => r.CreatedUtc >= weekAgo && r.Status != "Queued" && r.Status != "Running").GroupBy(r => r.Status).Select(g => new { g.Key, n = g.Count() }).ToListAsync(ct);
        var active = recent.Where(r => r.Status is "Queued" or "Running").Select(r => r.Id).ToList();
        var activeSteps = await _db.SjRunSteps.AsNoTracking().Where(s => active.Contains(s.RunId))
            .Select(s => new { s.RunId, s.Seq, s.Name, s.Status, s.TargetInstance, s.TargetDb }).ToListAsync(ct);

        var list = jobs.Select(j =>
        {
            var js = steps.Where(s => s.JobId == j.Id).ToList();
            var approved = j.ApprovedHash is not null && j.ApprovedHash == JobHash(j, js);
            var next = j.Enabled && approved ? SjLogic.Next(j.Cron, j.TimeZoneId, now) : null;
            lastRuns.TryGetValue(j.Id, out var lr);
            return new
            {
                j.Id, j.Name, j.Description, j.Enabled, j.Cron, j.TimeZoneId, schedule = SjLogic.Describe(j.Cron, j.TimeZoneId), approved, wasApproved = j.ApprovedBy is not null, next,
                upcoming = j.Enabled && approved ? SjLogic.Occurrences(j.Cron, j.TimeZoneId, now, now.AddHours(24), 96) : new List<DateTime>(),
                steps = js.Select(s => new { s.Id, s.Seq, s.Name, s.TargetInstance, s.TargetDb, s.Platform, s.Enabled, s.OnFailure }),
                lastRun = lr is null ? null : new { lr.Id, lr.Status, lr.Trigger, lr.CreatedUtc, lr.FinishedUtc, lr.ExecMs }
            };
        }).ToList();

        var failed24 = recent.Count(r => r.Status is "Failed" or "CompletedWithErrors" && r.CreatedUtc >= since);
        return new
        {
            now,
            counts = new
            {
                jobs = jobs.Count, scheduled = list.Count(j => j.next is not null), waitingApproval = list.Count(j => !j.approved), running = recent.Count(r => r.Status == "Running"),
                queued = recent.Count(r => r.Status == "Queued"), failed24, succeeded24 = recent.Count(r => r.Status == "Succeeded" && r.CreatedUtc >= since),
                week = week.ToDictionary(w => w.Key, w => w.n),
                nextRun = list.Where(j => j.next is not null).OrderBy(j => j.next).Select(j => new { j.Id, j.Name, at = j.next }).FirstOrDefault()
            },
            jobs = list,
            active = recent.Where(r => r.Status is "Queued" or "Running").Select(r => new
            {
                r.Id, r.JobId, jobName = jobs.FirstOrDefault(j => j.Id == r.JobId)?.Name, r.Status, r.Trigger, r.StartedUtc, r.CreatedUtc,
                steps = activeSteps.Where(s => s.RunId == r.Id).OrderBy(s => s.Seq).Select(s => new { s.Seq, s.Name, s.Status, s.TargetInstance, s.TargetDb })
            }),
            timeline = recent.Where(r => r.CreatedUtc >= since || r.Status is "Running" or "Queued").Select(r => new { r.Id, r.JobId, r.Status, r.Trigger, start = r.StartedUtc ?? r.CreatedUtc, end = r.FinishedUtc })
        };
    }

    public async Task<(string Name, string Content)> StepScriptAsync(long runStepId, CancellationToken ct)
    {
        var s = await _db.SjRunSteps.AsNoTracking().Where(x => x.Id == runStepId).Select(x => new { x.Seq, x.Name, x.Script }).FirstOrDefaultAsync(ct) ?? throw new ZupException("That step does not exist.");
        var file = string.Concat($"step{s.Seq}-{s.Name}".Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        return (file + ".sql", s.Script);
    }
}
