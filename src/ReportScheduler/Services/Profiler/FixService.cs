using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Profiler;

public sealed record Check(string Name, string Status, string Detail);

/// <summary>
/// The reviewed-fix workflow: work items, candidates (generated or written by a developer), review decisions, apply with a live hash check,
/// post-deployment verification, reviewer acceptance and rollback. Every state change goes through <see cref="FixWorkflow"/> and is written to
/// <c>ProfilerFixEvents</c>.
/// </summary>
public sealed partial class FixService
{
    private readonly AppDbContext _db; private readonly ProfilerConnections _conns; private readonly ProfilerOptions _opt;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public FixService(AppDbContext db, ProfilerConnections conns, IOptions<ProfilerOptions> opt, ReportScheduler.Services.Guardrails.WriteGate? gate = null) { _db = db; _conns = conns; _opt = opt.Value; _gate = gate; }

    /// <summary>Guardrails before the profiler changes a procedure (apply, rollback, copy, drop copy). Null = allowed; else the reason.
    /// The fix workflow's own confirmations (typed database in Production, reviewed and tested candidate) are the confirmation.</summary>
    private async Task<string?> GuardAsync(ProfilerTarget t, string action, string? sql, string? user, long fixId, CancellationToken ct)
    {
        if (_gate is null) return null;
        var d = await _gate.CheckAsync(new("Profiler:" + action, t.ConnRef, t.DatabaseName, sql, null, user, Confirmed: true, Summary: $"fix {fixId}"), ct);
        return d.Allowed ? null : d.Message;
    }

    // ------------------------------------------------------------------ state and history
    private async Task<string?> MoveAsync(ProfilerFix f, string action, string? user, string? note, long? candidateId = null, object? details = null)
    {
        var next = FixWorkflow.Next(f.State, action);
        if (next is null) return $"'{action}' is not possible while the fix is {f.State}.";
        _db.ProfilerFixEvents.Add(new ProfilerFixEvent
        {
            FixId = f.Id, CandidateId = candidateId ?? f.CandidateId, Utc = DateTime.UtcNow, UserName = user, Action = action, FromState = f.State, ToState = next,
            Note = string.IsNullOrWhiteSpace(note) ? null : ProfilerText.Clip(note.Trim(), 2000), Environment = f.Environment, Details = details is null ? null : JsonSerializer.Serialize(details, Json)
        });
        f.State = next; f.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return null;
    }

    private void Note(ProfilerFix f, string action, string? user, string? note, object? details = null) =>
        _db.ProfilerFixEvents.Add(new ProfilerFixEvent { FixId = f.Id, CandidateId = f.CandidateId, Utc = DateTime.UtcNow, UserName = user, Action = action, FromState = f.State, ToState = f.State, Note = note, Environment = f.Environment, Details = details is null ? null : JsonSerializer.Serialize(details, Json) });

    /// <summary>
    /// The live definition annotated for a developer: a "-- TODO [rule]" comment above each line a finding points at (comments only, so the text still
    /// parses and the contract is unchanged until the developer edits it).
    /// </summary>
    public static string Draft(string definition, IEnumerable<ProfilerFinding> findings)
    {
        var nl = definition.Contains("\r\n") ? "\r\n" : "\n";
        var lines = definition.Replace("\r\n", "\n").Split('\n').ToList();
        var notes = findings.Where(x => x.Line is > 0 && x.Line <= lines.Count).GroupBy(x => x.Line!.Value).OrderByDescending(g => g.Key);
        foreach (var g in notes)
        {
            var target = lines[g.Key - 1];
            var indent = new string(target.TakeWhile(char.IsWhiteSpace).ToArray());
            foreach (var x in g.Reverse())
                lines.Insert(g.Key - 1, $"{indent}-- TODO [{x.RuleId}] {x.Title}: {ProfilerText.Clip(x.Recommendation, 160).Replace("\n", " ")}");
        }
        var unplaced = findings.Where(x => x.Line is null or <= 0).Select(x => $"--   [{x.RuleId}] {x.Title}: {ProfilerText.Clip(x.Recommendation, 160).Replace("\n", " ")}").ToList();
        if (unplaced.Count > 0) lines.Insert(0, "-- TODO (no line):" + nl + string.Join(nl, unplaced));
        return string.Join(nl, lines);
    }

    internal static string WithoutTodo(string definition) =>
        string.Join("\n", definition.Replace("\r\n", "\n").Split('\n').Where(l => !l.TrimStart().StartsWith("-- TODO", StringComparison.Ordinal) && !l.TrimStart().StartsWith("--   [", StringComparison.Ordinal)));

    public static List<long> Ids(ProfilerFix f) => f.FindingIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => long.TryParse(x, out var v) ? v : 0).Where(v => v > 0).ToList();

    public async Task<ProfilerFix?> GetAsync(long id, CancellationToken ct) => await _db.ProfilerFixes.FirstOrDefaultAsync(f => f.Id == id, ct);

    // ------------------------------------------------------------------ create from findings
    /// <summary>
    /// Creates a fix from findings. When it comes from a captured call and the caller may see raw values, the call's parameter values become the first
    /// test case. When a non-production database is known (the fix's own, or one with the same name), the test starts automatically; the returned run id
    /// must then be queued by the caller.
    /// </summary>
    public async Task<(ProfilerFix? Fix, string? Error, long? RunId)> CreateAsync(long analysisId, long[] findingIds, string? user, CancellationToken ct, long? callId = null, bool rawAllowed = false, ConnectionProtector? protector = null)
    {
        var (fix, error) = await CreateCoreAsync(analysisId, findingIds, user, ct);
        if (fix is null) return (null, error, null);
        if (callId is long cid)
        {
            var call = await _db.ProfilerCalls.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid, ct);
            if (call is not null)
            {
                fix.CallId = call.Id; fix.SessionId = call.SessionId; await _db.SaveChangesAsync(ct);
                if (rawAllowed && protector is not null && await RawStatementAsync(call, protector, ct) is { } raw && SpModule.ExecParameters(raw) is { } pars)
                {
                    _db.ProfilerTestCases.Add(new ProfilerTestCase { FixId = fix.Id, Name = $"Captured call #{call.Id} ({call.Utc:yyyy-MM-dd HH:mm:ss} UTC)", ParamsJson = JsonSerializer.Serialize(pars), RollbackAfterRun = true, Notes = "Parameter values of the captured call.", CreatedBy = user, CreatedUtc = DateTime.UtcNow });
                    Note(fix, "test-case-added", user, "Test case from captured call #" + call.Id);
                    await _db.SaveChangesAsync(ct);
                }
            }
        }
        long? runId = null;
        if (fix.State == FixState.CandidateReady && await _db.ProfilerTestCases.AnyAsync(c => c.FixId == fix.Id, ct) && await AutoTestTargetAsync(fix, ct) is int tt)
        {
            var (rid, err) = await StartTestAsync(fix.Id, tt, user, ct);
            if (err is null) runId = rid;
        }
        return (fix, null, runId);
    }

    /// <summary>The fix's own database when it is not Production, else a non-production database with the same name.</summary>
    public async Task<int?> AutoTestTargetAsync(ProfilerFix f, CancellationToken ct)
    {
        var own = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == f.TargetId, ct);
        if (own.Environment != "Production") return own.Id;
        var copy = await _db.ProfilerTargets.AsNoTracking().Where(t => t.Environment != "Production" && t.DatabaseName == own.DatabaseName && t.Id != own.Id).OrderBy(t => t.Id).FirstOrDefaultAsync(ct);
        return copy?.Id;
    }

    private async Task<string?> RawStatementAsync(ProfilerCall call, ConnectionProtector protector, CancellationToken ct)
    {
        if (call.DetailJson is null) return null;
        long id;
        using (var doc = JsonDocument.Parse(call.DetailJson))
        {
            if (!doc.RootElement.TryGetProperty("rpcEventId", out var r) || r.ValueKind != JsonValueKind.Number) return null;
            id = r.GetInt64();
        }
        var e = await _db.ProfilerEvents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e?.StatementProtected is null) return null;
        try { return protector.Unprotect(e.StatementProtected); } catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    private async Task<(ProfilerFix? Fix, string? Error)> CreateCoreAsync(long analysisId, long[] findingIds, string? user, CancellationToken ct)
    {
        var a = await _db.ProfilerAnalyses.AsNoTracking().FirstOrDefaultAsync(x => x.Id == analysisId, ct);
        if (a is null) return (null, "Analysis not found.");
        var findings = await _db.ProfilerFindings.AsNoTracking().Where(x => x.AnalysisId == analysisId && findingIds.Contains(x.Id)).ToListAsync(ct);
        if (findings.Count == 0) return (null, "Select at least one finding.");
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == a.TargetId, ct);
        var top = findings.OrderBy(x => SpAnalyzer.Rank(x.Severity)).First();
        var fix = new ProfilerFix
        {
            TargetId = a.TargetId, SchemaName = a.SchemaName, ProcName = a.ProcName, AnalysisId = a.Id, Environment = target.Environment, CreatedBy = user, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
            State = FixState.Detected, Severity = top.Severity, FindingIds = string.Join(",", findings.Select(x => x.Id)),
            Title = ProfilerText.Clip($"{a.SchemaName}.{a.ProcName}: " + string.Join("; ", findings.Select(x => x.Title).Distinct()), 300)
        };
        _db.ProfilerFixes.Add(fix); await _db.SaveChangesAsync(ct);
        _db.ProfilerFixEvents.Add(new ProfilerFixEvent { FixId = fix.Id, Utc = DateTime.UtcNow, UserName = user, Action = "detected", ToState = FixState.Detected, Environment = fix.Environment, Note = $"From analysis #{a.Id} ({findings.Count} finding(s))", Details = JsonSerializer.Serialize(findings.Select(x => new { x.Id, x.RuleId, x.RuleVersion, x.Severity, x.Confidence, x.Evidence }), Json) });
        await _db.SaveChangesAsync(ct);
        await MoveAsync(fix, FixWorkflow.Investigate, user, null);

        if (findings.Any(x => x.FixSupport == "auto"))
        {
            var (_, err) = await GenerateAsync(fix.Id, user, ct);
            if (err is not null) { await MoveAsync(fix, FixWorkflow.MarkManual, user, "Automatic candidate not generated: " + err); }
        }
        else await MoveAsync(fix, FixWorkflow.MarkManual, user, "No fix-capable rule among the selected findings; a developer has to write the candidate.");
        return (fix, null);
    }

    // ------------------------------------------------------------------ candidates
    public async Task<(ProfilerCandidate? Candidate, string? Error)> GenerateAsync(long fixId, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return (null, "Fix not found.");
        var ids = Ids(f);
        var rules = await _db.ProfilerFindings.AsNoTracking().Where(x => ids.Contains(x.Id) && x.FixSupport == "auto").Select(x => x.RuleId).Distinct().ToListAsync(ct);
        if (rules.Count == 0) return (null, "None of the findings has an automatic transformation.");
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == f.TargetId, ct);
        await using var c = await _conns.OpenAsync(target, ct);
        var proc = await SpEvidenceLoader.ProcAsync(c, f.SchemaName, f.ProcName, ct);
        if (proc is null) return (null, "The procedure no longer exists.");
        if (proc.Unsupported is { } why) return (null, why);
        var ctx = await SpEvidenceLoader.ContextAsync(c, proc, ct);
        var r = SpFixer.Apply(ctx, rules);
        if (r.Definition is null) return (null, string.Join(" ", r.Refused.DefaultIfEmpty("No transformation applied.")));
        var explanation = "Generated by " + SpFixer.FixEngineVersion + " (rules " + string.Join(", ", rules) + "):\n- " + string.Join("\n- ", r.Changes) + (r.Refused.Count > 0 ? "\nNot changed:\n- " + string.Join("\n- ", r.Refused) : "");
        return await SaveCandidateAsync(f, c, proc, r.Definition, "auto", string.Join(",", rules), explanation, user, ct);
    }

    public async Task<(ProfilerCandidate? Candidate, string? Error)> SaveManualAsync(long fixId, string? proposed, string? explanation, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return (null, "Fix not found.");
        if (string.IsNullOrWhiteSpace(proposed)) return (null, "Paste the proposed procedure definition.");
        if (string.IsNullOrWhiteSpace(explanation)) return (null, "Explain what the change does and which finding it addresses.");
        if (!FixWorkflow.Can(f.State, FixWorkflow.SaveCandidate)) return (null, $"A candidate cannot be saved while the fix is {f.State}.");
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == f.TargetId, ct);
        await using var c = await _conns.OpenAsync(target, ct);
        var proc = await SpEvidenceLoader.ProcAsync(c, f.SchemaName, f.ProcName, ct);
        if (proc is null) return (null, "The procedure no longer exists.");
        if (proc.Unsupported is { } why) return (null, why);
        var ids = Ids(f);
        var rules = await _db.ProfilerFindings.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => x.RuleId).Distinct().ToListAsync(ct);
        var nl = proc.Definition!.Contains("\r\n") ? "\r\n" : "\n";
        return await SaveCandidateAsync(f, c, proc, proposed.Replace("\r\n", "\n").Replace("\n", nl), "manual", string.Join(",", rules), explanation.Trim(), user, ct);
    }

    private async Task<(ProfilerCandidate?, string?)> SaveCandidateAsync(ProfilerFix f, SqlConnection c, ProcInfo proc, string proposed, string kind, string rules, string explanation, string? user, CancellationToken ct)
    {
        var invalid = SpFixer.ValidateCandidate(proc.Definition!, proposed, proc.QuotedIdentifier, proc.Compatibility);
        if (invalid is not null) return (null, invalid);
        if (SpModule.Hash(proposed) == proc.Hash) return (null, "The proposal is identical to the current definition.");
        if (SpModule.Hash(WithoutTodo(proposed)) == SpModule.Hash(WithoutTodo(proc.Definition!))) return (null, "The proposal only adds the TODO notes: make the actual change first.");
        var checks = await ChecksAsync(c, proc, proposed, ct);
        var version = (await _db.ProfilerCandidates.Where(x => x.FixId == f.Id).MaxAsync(x => (int?)x.Version, ct) ?? 0) + 1;
        var title = $"VishAi fix #{f.Id} v{version}";
        var cand = new ProfilerCandidate
        {
            FixId = f.Id, Version = version, Kind = kind, Author = user, CreatedUtc = DateTime.UtcNow, OriginalDefinition = proc.Definition!, OriginalHash = proc.Hash,
            ProposedDefinition = proposed, ProposedHash = SpModule.Hash(proposed), AnsiNulls = proc.AnsiNulls, QuotedIdentifier = proc.QuotedIdentifier,
            ForwardScript = SpModule.Script(title + " · forward", proc.Schema, proc.Name, proposed, proc.AnsiNulls, proc.QuotedIdentifier, proc.Hash),
            RollbackScript = SpModule.Script(title + " · rollback (restores the original definition)", proc.Schema, proc.Name, proc.Definition!, proc.AnsiNulls, proc.QuotedIdentifier, SpModule.Hash(proposed)),
            RollbackLimits = "ALTER keeps permissions and extended properties. The rollback restores the definition only: data changed by the new version is not reverted"
                + (proc.Signed ? "; the module signature is removed by ALTER and must be re-added by its owner" : "") + ".",
            Explanation = explanation, RuleIds = rules, Checks = JsonSerializer.Serialize(checks, Json),
            Expectations = JsonSerializer.Serialize(new
            {
                benefits = kind == "auto" ? "See the linked findings; benefits are measured by the test run, not assumed." : "As described by the author; measured by the test run.",
                risks = "Behaviour must stay identical for every input; the test cases decide.",
                validation = $"Results, output parameters, return codes and errors identical for every test case; duration, CPU and reads not worse than {_opt.MaxDurationRegressionPct}% / {_opt.MaxCpuRegressionPct}% / {_opt.MaxReadsRegressionPct}%.",
                permissions = "ALTER on the procedure (or its schema). Reading needs VIEW DEFINITION."
            }, Json)
        };
        _db.ProfilerCandidates.Add(cand); await _db.SaveChangesAsync(ct);
        f.CandidateId = cand.Id; f.ApprovedCandidateId = null;
        var err = await MoveAsync(f, FixWorkflow.SaveCandidate, user, $"Candidate v{version} ({kind})", cand.Id, new { checks = checks.Count(x => x.Status == "fail") + " failed check(s)" });
        return err is null ? (cand, null) : (cand, err);
    }

    /// <summary>Checks a candidate against the target before anyone tests or applies it.</summary>
    public static async Task<List<Check>> ChecksAsync(SqlConnection c, ProcInfo proc, string proposed, CancellationToken ct)
    {
        var list = new List<Check>();
        var p = SpModule.Parse(proposed, proc.QuotedIdentifier, proc.Compatibility);
        list.Add(p.Errors.Count == 0 ? new("Compatibility", "pass", $"Parses with the parser for compatibility level {proc.Compatibility}.") : new("Compatibility", "fail", p.Errors[0].Message));
        list.Add(new("Contract", "pass", "Same procedure name, parameters (names, types, OUTPUT, defaults) and options as the original."));
        list.Add(proc.Signed ? new("Module signature", "fail", "The procedure is signed; ALTER removes the signature. Not supported for automatic apply.") : new("Module signature", "pass", "Not signed."));
        var refs = new RefFinder(); p.Body?.Accept(refs);
        var missing = new List<string>(); var cross = new List<string>();
        foreach (var r in refs.Names.DistinctBy(x => x.Full, StringComparer.OrdinalIgnoreCase))
        {
            if (r.Db is not null) { cross.Add(r.Full); continue; }
            await using var cmd = new SqlCommand("SELECT OBJECT_ID(@n)", c); cmd.Parameters.AddWithValue("@n", r.Full);
            if (await cmd.ExecuteScalarAsync(ct) is DBNull or null) missing.Add(r.Full);
        }
        list.Add(missing.Count == 0 ? new("Dependencies", "pass", $"{refs.Names.Count} referenced object(s) exist.") : new("Dependencies", "fail", "Not found: " + string.Join(", ", missing)));
        if (cross.Count > 0) list.Add(new("Cross-database references", "warn", string.Join(", ", cross) + " (not supported on Azure SQL Database)."));
        await using (var cmd = new SqlCommand("SELECT HAS_PERMS_BY_NAME(@o, 'OBJECT', 'ALTER')", c))
        {
            cmd.Parameters.AddWithValue("@o", ProfilerText.Quote(proc.Schema, proc.Name));
            var ok = await cmd.ExecuteScalarAsync(ct) is int i && i == 1;
            list.Add(ok ? new("Permissions", "pass", "This login has ALTER on the procedure.") : new("Permissions", "warn", "This login lacks ALTER on the procedure here; the deploying login needs it."));
        }
        return list;
    }

    private sealed class RefFinder : TSqlFragmentVisitor
    {
        private readonly HashSet<string> _ctes = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Full, string? Db)> Names { get; } = new();
        public override void Visit(CommonTableExpression node) => _ctes.Add(node.ExpressionName.Value);
        public override void Visit(NamedTableReference node) => Add(node.SchemaObject);
        public override void Visit(ExecutableProcedureReference node) { if (node.ProcedureReference?.ProcedureReference?.Name is { } n) Add(n); }
        private void Add(SchemaObjectName n)
        {
            var b = n.BaseIdentifier?.Value; if (string.IsNullOrEmpty(b) || b.StartsWith('#') || b.StartsWith('@') || _ctes.Contains(b) || n.SchemaIdentifier is null && b.StartsWith("sp_", StringComparison.OrdinalIgnoreCase)) return;
            if (n.SchemaIdentifier?.Value is "sys" or "INFORMATION_SCHEMA") return;
            Names.Add((ProfilerText.Quote(n.SchemaIdentifier?.Value ?? "dbo", b), n.DatabaseIdentifier?.Value));
        }
    }

    // ------------------------------------------------------------------ tests
    /// <summary>Queues a comparison test of the current candidate on a non-production database. The caller runs <see cref="FixTestRunner.RunAsync"/>.</summary>
    public async Task<(long RunId, string? Error)> StartTestAsync(long fixId, int testTargetId, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return (0, "Fix not found.");
        if (f.CandidateId is null) return (0, "There is no candidate to test.");
        var t = await _db.ProfilerTargets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == testTargetId, ct);
        if (t is null) return (0, "Choose a test database.");
        if (t.Environment == "Production") return (0, "Tests never run against a database labelled Production. Use a non-production database or a restored copy.");
        if (!await _db.ProfilerTestCases.AnyAsync(c => c.FixId == fixId, ct)) return (0, "Add at least one reviewed test case first.");
        if (!FixWorkflow.Can(f.State, FixWorkflow.StartTest)) return (0, $"A test cannot start while the fix is {f.State}.");
        var run = new ProfilerTestRun { FixId = fixId, CandidateId = f.CandidateId.Value, TestTargetId = t.Id, StartedUtc = DateTime.UtcNow, By = user, Status = "Queued" };
        _db.ProfilerTestRuns.Add(run); await _db.SaveChangesAsync(ct);
        await MoveAsync(f, FixWorkflow.StartTest, user, $"Test run #{run.Id} on {t.DatabaseName} ({t.Environment}){(t.Id == f.TargetId ? ", the fix's own non-production database" : "")}");
        return (run.Id, null);
    }

    // ------------------------------------------------------------------ review
    public async Task<string?> ReviewAsync(long fixId, string action, string? note, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return "Fix not found.";
        if (action is not (FixWorkflow.Approve or FixWorkflow.Reject or FixWorkflow.RequestChanges)) return "Unknown review action.";
        if (action != FixWorkflow.Approve && string.IsNullOrWhiteSpace(note)) return "Write a note for the author.";
        var cand = f.CandidateId is long cid ? await _db.ProfilerCandidates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == cid, ct) : null;
        if (action == FixWorkflow.Approve)
        {
            if (cand is null) return "There is no candidate to approve.";
            var run = await _db.ProfilerTestRuns.AsNoTracking().Where(r => r.CandidateId == cand.Id && r.Status == "Finished").OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct);
            if (run is null || !run.Passed) return "The current candidate has no passed test run.";
            if (_opt.RequireDifferentReviewerInProduction && f.Environment == "Production" && string.Equals(cand.Author, user, StringComparison.OrdinalIgnoreCase))
                return "In Production the reviewer must be someone other than the candidate's author.";
            f.ApprovedCandidateId = cand.Id;
        }
        else f.ApprovedCandidateId = null;
        return await MoveAsync(f, action, user, note, cand?.Id, cand is null ? null : new { candidate = cand.Version, proposedHash = cand.ProposedHash });
    }

    // ------------------------------------------------------------------ apply, verify, accept, rollback
    /// <summary>
    /// Applies the approved candidate. A copy of the current procedure is created first in the same database (name__bak_yyyyMMdd_HHmmss), in the same
    /// transaction as the ALTER. Production needs the database name typed; other environments need only the explicit action.
    /// </summary>
    public async Task<(bool Ok, string Message)> ApplyAsync(long fixId, string? typedDatabase, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return (false, "Fix not found.");
        if (!FixWorkflow.Can(f.State, FixWorkflow.Applied)) return (false, $"Only an approved fix can be applied (this one is {f.State}).");
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == f.TargetId, ct);
        if (target.Environment == "Production" && !string.Equals(typedDatabase?.Trim(), target.DatabaseName, StringComparison.Ordinal)) return (false, "Production: type the database name exactly to confirm.");
        if (target.Environment != f.Environment) return (false, $"The target's environment label changed from {f.Environment} to {target.Environment} after the fix was created. Review it again.");
        var cand = f.CandidateId is long cid ? await _db.ProfilerCandidates.FirstOrDefaultAsync(x => x.Id == cid, ct) : null;
        if (cand is null || f.ApprovedCandidateId != cand.Id) return (false, "The current candidate is not the approved one.");
        var tested = await _db.ProfilerTestRuns.AsNoTracking().Where(r => r.CandidateId == cand.Id && r.Status == "Finished" && r.Passed).OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        if (tested is null) return (false, "No passed test run for this candidate.");
        if (await GuardAsync(target, "apply", cand.ProposedDefinition, user, f.Id, ct) is { } refused) return (false, refused);

        await using var c = await _conns.OpenAsync(target, ct, ProfilerText.AppName + " Deploy");
        var proc = await SpEvidenceLoader.ProcAsync(c, f.SchemaName, f.ProcName, ct);
        if (proc?.Definition is null) return (false, "The procedure is missing or its definition is not visible.");
        if (proc.Hash != cand.OriginalHash)
        {
            await MoveAsync(f, FixWorkflow.Stale, user, "Blocked: the live procedure changed after the candidate was made and tested (hash " + proc.Hash[..12] + " ≠ " + cand.OriginalHash[..12] + "). Make a new candidate from the current definition.");
            return (false, "Blocked: the procedure changed after testing. The fix went back to Investigating.");
        }
        var checks = await ChecksAsync(c, proc, cand.ProposedDefinition, ct);
        if (checks.FirstOrDefault(x => x.Status == "fail") is { } bad) { Note(f, "apply-blocked", user, bad.Name + ": " + bad.Detail); await _db.SaveChangesAsync(ct); return (false, "Blocked by a check: " + bad.Name + ": " + bad.Detail); }
        var before = await SnapshotAsync(c, proc.ObjectId, ct);

        var backup = SpModule.BackupName(f.ProcName, DateTime.UtcNow);
        var dep = new ProfilerDeployment { FixId = f.Id, CandidateId = cand.Id, Kind = "apply", TargetId = target.Id, DatabaseName = target.DatabaseName, Environment = target.Environment, Utc = DateTime.UtcNow, By = user, HashBefore = proc.Hash, DefinitionBefore = proc.Definition, BackupName = f.SchemaName + "." + backup };
        try
        {
            var copy = SpModule.RenamedCopy(proc.Definition, f.SchemaName, backup) ?? throw new InvalidOperationException("Could not prepare the backup copy of the procedure.");
            await DeployDefinitionAsync(c, cand.ProposedDefinition, cand.AnsiNulls, cand.QuotedIdentifier, f.SchemaName, f.ProcName, cand.ProposedHash, ct, backupDefinition: copy);
            dep.Outcome = "Applied"; dep.HashAfter = cand.ProposedHash;
            _db.ProfilerDeployments.Add(dep); await _db.SaveChangesAsync(ct);
            await MoveAsync(f, FixWorkflow.Applied, user, $"Applied candidate v{cand.Version} to {target.DatabaseName} ({target.Environment}). Backup of the previous version: {dep.BackupName}.", cand.Id, new { deployment = dep.Id, backup = dep.BackupName });
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            dep.Outcome = "Failed"; dep.Error = ProfilerText.Clip(ex.Message, 2000);
            _db.ProfilerDeployments.Add(dep); await _db.SaveChangesAsync(CancellationToken.None);
            await MoveAsync(f, FixWorkflow.ApplyFailed, user, "Deployment failed and was rolled back by the transaction: " + ex.Message);
            return (false, "Deployment failed (nothing was changed): " + ex.Message);
        }
        var v = await VerifyAsync(f, cand, c, before, dep, user, ct);
        return (true, v ? "Applied. Post-deployment checks passed; waiting for reviewer acceptance." : "Applied, but post-deployment checks failed. Review them and roll back if needed.");
    }

    /// <summary>ALTER in one transaction with the module settings; the stored definition must hash to <paramref name="expectedHash"/> or the transaction is rolled back.</summary>
    public static async Task DeployDefinitionAsync(SqlConnection c, string definition, bool ansiNulls, bool quotedIdentifier, string schema, string name, string expectedHash, CancellationToken ct, string? backupDefinition = null)
    {
        var alter = SpModule.AsAlter(definition) ?? throw new InvalidOperationException("The definition has no CREATE/ALTER PROCEDURE header.");
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        try
        {
            await using (var set = new SqlCommand($"SET ANSI_NULLS {(ansiNulls ? "ON" : "OFF")}; SET QUOTED_IDENTIFIER {(quotedIdentifier ? "ON" : "OFF")};", c, tx)) await set.ExecuteNonQueryAsync(ct);
            if (backupDefinition is not null) await using (var bak = new SqlCommand(backupDefinition, c, tx) { CommandTimeout = 120 }) await bak.ExecuteNonQueryAsync(ct);
            await using (var cmd = new SqlCommand(alter, c, tx) { CommandTimeout = 120 }) await cmd.ExecuteNonQueryAsync(ct);
            await using (var chk = new SqlCommand("SELECT m.definition FROM sys.sql_modules m WHERE m.object_id = OBJECT_ID(@n)", c, tx))
            {
                chk.Parameters.AddWithValue("@n", ProfilerText.Quote(schema, name));
                var now = await chk.ExecuteScalarAsync(ct) as string;
                if (SpModule.Hash(now) != expectedHash) throw new InvalidOperationException("After ALTER the stored definition does not match the expected text; rolled back.");
            }
            await tx.CommitAsync(ct);
        }
        catch { try { await tx.RollbackAsync(CancellationToken.None); } catch (InvalidOperationException) { } throw; }
        finally
        {
            await using var reset = new SqlCommand("SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;", c);
            try { await reset.ExecuteNonQueryAsync(CancellationToken.None); } catch (SqlException) { }
        }
    }

    /// <summary>Contract facts compared before and after a deployment.</summary>
    public sealed record Snapshot(string Parameters, string? ResultShape, string? ResultShapeError, string Permissions, int Unresolved, bool AnsiNulls, bool QuotedIdentifier);

    public static async Task<Snapshot> SnapshotAsync(SqlConnection c, int objectId, CancellationToken ct)
    {
        async Task<string> Rows(string sql)
        {
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 }; cmd.Parameters.AddWithValue("@id", objectId);
            await using var r = await cmd.ExecuteReaderAsync(ct); var sb = new System.Text.StringBuilder();
            while (await r.ReadAsync(ct)) { for (var i = 0; i < r.FieldCount; i++) sb.Append(r.IsDBNull(i) ? "∅" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append('|'); sb.Append('\n'); }
            return sb.ToString();
        }
        var pars = await Rows("SELECT p.parameter_id, p.name, TYPE_NAME(p.user_type_id), p.max_length, p.precision, p.scale, p.is_output, p.has_default_value, p.is_readonly FROM sys.parameters p WHERE p.object_id = @id ORDER BY p.parameter_id");
        string? shape = null, shapeErr = null;
        try { shape = await Rows("SELECT column_ordinal, name, system_type_name, is_nullable, error_number FROM sys.dm_exec_describe_first_result_set_for_object(@id, 0) ORDER BY column_ordinal"); }
        catch (SqlException ex) { shapeErr = ex.Message; }
        var perms = await Rows("SELECT class, grantee_principal_id, type, state FROM sys.database_permissions WHERE major_id = @id AND class = 1 ORDER BY grantee_principal_id, type");
        int unresolved; await using (var u = new SqlCommand("SELECT COUNT(*) FROM sys.sql_expression_dependencies WHERE referencing_id = @id AND referenced_id IS NULL AND is_ambiguous = 0 AND referenced_database_name IS NULL AND referenced_schema_name IS NOT NULL", c)) { u.Parameters.AddWithValue("@id", objectId); unresolved = Convert.ToInt32(await u.ExecuteScalarAsync(ct)); }
        bool an, qi; await using (var m = new SqlCommand("SELECT uses_ansi_nulls, uses_quoted_identifier FROM sys.sql_modules WHERE object_id = @id", c)) { m.Parameters.AddWithValue("@id", objectId); await using var r = await m.ExecuteReaderAsync(ct); await r.ReadAsync(ct); an = r.GetBoolean(0); qi = r.GetBoolean(1); }
        return new Snapshot(pars, shape, shapeErr, perms, unresolved, an, qi);
    }

    private async Task<bool> VerifyAsync(ProfilerFix f, ProfilerCandidate cand, SqlConnection c, Snapshot before, ProfilerDeployment dep, string? user, CancellationToken ct)
    {
        var checks = new List<Check>();
        var proc = await SpEvidenceLoader.ProcAsync(c, f.SchemaName, f.ProcName, ct);
        if (proc is null) checks.Add(new("Definition", "fail", "The procedure is missing."));
        else
        {
            checks.Add(proc.Hash == cand.ProposedHash ? new("Definition", "pass", "The live definition is the approved candidate.") : new("Definition", "fail", "The live definition differs from the approved candidate."));
            var after = await SnapshotAsync(c, proc.ObjectId, ct);
            checks.Add(after.Parameters == before.Parameters ? new("Parameters", "pass", "Parameter list unchanged.") : new("Parameters", "fail", "The parameter list changed."));
            checks.Add(before.ResultShape is null && after.ResultShape is null ? new("Result shape", "pass", "Not determinable before or after (for example temporary tables or dynamic SQL); covered by the test run.")
                : after.ResultShape == before.ResultShape ? new("Result shape", "pass", "First result set shape unchanged.") : new("Result shape", "fail", "The first result set shape changed" + (after.ResultShapeError is { } e ? ": " + e : ".")));
            checks.Add(after.Permissions == before.Permissions ? new("Permissions", "pass", "Object permissions unchanged.") : new("Permissions", "fail", "Object permissions changed."));
            checks.Add(after.Unresolved <= before.Unresolved ? new("Dependencies", "pass", $"{after.Unresolved} unresolved reference(s), as before.") : new("Dependencies", "fail", $"Unresolved references went from {before.Unresolved} to {after.Unresolved}."));
            checks.Add(after.AnsiNulls == cand.AnsiNulls && after.QuotedIdentifier == cand.QuotedIdentifier ? new("Module settings", "pass", "ANSI_NULLS and QUOTED_IDENTIFIER as before.") : new("Module settings", "fail", "ANSI_NULLS / QUOTED_IDENTIFIER changed."));
        }
        dep.Checks = JsonSerializer.Serialize(new { before, checks }, Json); await _db.SaveChangesAsync(ct);
        var ok = checks.All(x => x.Status != "fail");
        await MoveAsync(f, ok ? FixWorkflow.ChecksPassed : FixWorkflow.ChecksFailed, user, ok ? "Post-deployment checks passed." : "Post-deployment checks failed: " + string.Join("; ", checks.Where(x => x.Status == "fail").Select(x => x.Name)), cand.Id, new { checks });
        return ok;
    }

    public async Task<(bool Ok, string Message)> ReverifyAsync(long fixId, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return (false, "Fix not found.");
        if (f.State is not (FixState.Applied or FixState.Verifying or FixState.VerificationFailed)) return (false, "Only an applied fix can be verified.");
        var dep = await _db.ProfilerDeployments.Where(d => d.FixId == f.Id && d.Kind == "apply" && d.Outcome == "Applied").OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct);
        if (dep?.Checks is null) return (false, "No deployment found.");
        var before = JsonDocument.Parse(dep.Checks).RootElement.GetProperty("before").Deserialize<Snapshot>(Json)!;
        var cand = await _db.ProfilerCandidates.FirstAsync(x => x.Id == dep.CandidateId, ct);
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == f.TargetId, ct);
        await using var c = await _conns.OpenAsync(target, ct);
        var ok = await VerifyAsync(f, cand, c, before, dep, user, ct);
        return (ok, ok ? "Checks passed." : "Checks failed.");
    }

    public async Task<string?> AcceptAsync(long fixId, string? note, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return "Fix not found.";
        if (f.State != FixState.Verifying) return "Only a fix whose post-deployment checks passed (Verifying) can be accepted.";
        var dep = await _db.ProfilerDeployments.AsNoTracking().Where(d => d.FixId == f.Id && d.Kind == "apply" && d.Outcome == "Applied" && d.CandidateId == f.CandidateId).OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct);
        if (dep is null || dep.Checks is null || dep.Checks.Contains("\"fail\"")) return "There is no deployment of this candidate with passed checks.";
        return await MoveAsync(f, FixWorkflow.Accept, user, string.IsNullOrWhiteSpace(note) ? $"Accepted for {f.Environment}." : note);
    }

    public async Task<string?> RejectVerificationAsync(long fixId, string? note, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return "Fix not found.";
        if (string.IsNullOrWhiteSpace(note)) return "Say why the verification is not accepted.";
        return await MoveAsync(f, FixWorkflow.RejectVerification, user, note);
    }

    public async Task<(bool Ok, string Message)> RollbackAsync(long fixId, string? typedDatabase, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return (false, "Fix not found.");
        if (!FixWorkflow.Can(f.State, FixWorkflow.RolledBack)) return (false, $"Nothing to roll back while the fix is {f.State}.");
        var target = await _db.ProfilerTargets.AsNoTracking().FirstAsync(t => t.Id == f.TargetId, ct);
        if (!string.Equals(typedDatabase?.Trim(), target.DatabaseName, StringComparison.Ordinal)) return (false, "Type the target database name exactly to confirm.");
        var dep = await _db.ProfilerDeployments.AsNoTracking().Where(d => d.FixId == f.Id && d.Kind == "apply" && d.Outcome == "Applied").OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct);
        if (dep?.DefinitionBefore is null) return (false, "No stored original version for this fix.");
        var cand = await _db.ProfilerCandidates.AsNoTracking().FirstAsync(x => x.Id == dep.CandidateId, ct);
        if (await GuardAsync(target, "rollback", dep.DefinitionBefore, user, f.Id, ct) is { } refused) return (false, refused);
        await using var c = await _conns.OpenAsync(target, ct, ProfilerText.AppName + " Deploy");
        var proc = await SpEvidenceLoader.ProcAsync(c, f.SchemaName, f.ProcName, ct);
        if (proc is null) return (false, "The procedure is missing.");
        if (proc.Hash != cand.ProposedHash) return (false, "The procedure changed after the fix was applied; an automatic rollback would overwrite someone else's change. Roll back manually after review.");
        var rb = new ProfilerDeployment { FixId = f.Id, CandidateId = cand.Id, Kind = "rollback", TargetId = target.Id, DatabaseName = target.DatabaseName, Environment = target.Environment, Utc = DateTime.UtcNow, By = user, HashBefore = proc.Hash, DefinitionBefore = proc.Definition };
        try
        {
            await DeployDefinitionAsync(c, dep.DefinitionBefore, cand.AnsiNulls, cand.QuotedIdentifier, f.SchemaName, f.ProcName, SpModule.Hash(dep.DefinitionBefore), ct);
            rb.Outcome = "Rolled back"; rb.HashAfter = SpModule.Hash(dep.DefinitionBefore);
            _db.ProfilerDeployments.Add(rb); await _db.SaveChangesAsync(ct);
            await MoveAsync(f, FixWorkflow.RolledBack, user, "Original definition restored; live hash matches the stored original.", cand.Id);
            return (true, "Rolled back: the original definition is live again.");
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            rb.Outcome = "Rollback failed"; rb.Error = ProfilerText.Clip(ex.Message, 2000);
            _db.ProfilerDeployments.Add(rb); Note(f, "rollback-failed", user, ex.Message); await _db.SaveChangesAsync(CancellationToken.None);
            return (false, "Rollback failed (nothing was changed): " + ex.Message);
        }
    }

    public async Task<string?> ReopenAsync(long fixId, string? note, string? user, CancellationToken ct)
    {
        var f = await GetAsync(fixId, ct); if (f is null) return "Fix not found.";
        return await MoveAsync(f, FixWorkflow.Reopen, user, note);
    }
}
