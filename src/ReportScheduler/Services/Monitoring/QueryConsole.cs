using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Monitoring;

public sealed class ConsoleResult
{
    public List<ResultSetDto> Sets { get; set; } = new();
    public string? Error { get; set; }
    /// <summary>The statement was refused before it reached the server (and why).</summary>
    public string? Blocked { get; set; }
    public int DurationMs { get; set; }
    public bool Changed { get; set; }
    public string? Database { get; set; }
    /// <summary>Guardrails: the change needs the person to type <see cref="ConfirmTarget"/> and send it again as confirmText.</summary>
    public bool NeedsConfirm { get; set; }
    public string? ConfirmTarget { get; set; }
    /// <summary>Guardrails decision code when the gate refused (locked, not_allowed, app_db, forbidden, confirm, ...).</summary>
    public string? Guard { get; set; }
}

/// <summary>Writes the audit trail for everything the Monitoring module runs on a server.</summary>
public sealed class MonitorAuditor
{
    private readonly AppDbContext _db;
    private readonly ILogger<MonitorAuditor> _log;
    public MonitorAuditor(AppDbContext db, ILogger<MonitorAuditor> log) { _db = db; _log = log; }

    public async Task WriteAsync(string? user, MonitorTarget? t, string? database, string action, string? statement, bool success, int durationMs, string? detail)
    {
        var entry = new MonitorAuditEntry
        {
            UserName = Trim(user, 100), TargetId = t?.Id, TargetName = Trim(t?.Name, 100), DatabaseName = Trim(database, 128),
            Action = Trim(action, 30)!, Statement = Trim(statement, 20_000), Success = success, DurationMs = durationMs, Detail = Trim(detail, 4000)
        };
        try
        {
            _db.MonitorAudit.Add(entry);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Never let an audit hiccup hide the result of what already ran, but never swallow it silently either. The failed row is detached:
            // left in the shared context it would make every later save of the caller fail too.
            _db.Entry(entry).State = EntityState.Detached;
            _log.LogError(ex, "Could not write the monitoring audit entry for {Action}.", action);
        }
    }

    /// <summary>Like <see cref="WriteAsync"/>, but throws when the row cannot be saved: used where nothing may run without its record (the write gate).</summary>
    public async Task WriteRequiredAsync(string? user, MonitorTarget? t, string? database, string action, string? statement, bool success, int durationMs, string? detail)
    {
        var entry = new MonitorAuditEntry
        {
            UserName = Trim(user, 100), TargetId = t is { Id: not 0 } ? t.Id : null, TargetName = Trim(t?.Name, 100), DatabaseName = Trim(database, 128),
            Action = Trim(action, 30)!, Statement = Trim(statement, 20_000), Success = success, DurationMs = durationMs, Detail = Trim(detail, 4000)
        };
        _db.MonitorAudit.Add(entry);
        try { await _db.SaveChangesAsync(); }
        catch { _db.Entry(entry).State = EntityState.Detached; throw; }
    }

    private static string? Trim(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}

/// <summary>Runs ad-hoc T-SQL on a monitored server: read-only by default, changes only behind two gates, always audited.</summary>
public sealed class QueryConsole
{
    private readonly MonitorTargets _targets;
    private readonly MonitorAuditor _audit;
    private readonly MonitorOptions _opt;
    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;

    public QueryConsole(MonitorTargets targets, MonitorAuditor audit, IOptions<MonitorOptions> opt, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    {
        _targets = targets; _audit = audit; _opt = opt.Value; _gate = gate;
    }

    public async Task<ConsoleResult> RunAsync(string? user, int targetId, string? database, string sql, bool allowChanges, CancellationToken ct,
        System.Security.Claims.ClaimsPrincipal? principal = null, string? confirmText = null)
    {
        var target = await _targets.GetAsync(targetId, ct);
        if (target is null) return new ConsoleResult { Database = database, Error = "Server not found." };
        return await RunOnAsync(user, target, database, sql, allowChanges, ct, principal, confirmText);
    }

    /// <summary>Same guarded run for a target the caller already resolved and authorised (a registered server or a Server Vault entry).</summary>
    public async Task<ConsoleResult> RunOnAsync(string? user, MonitorTarget target, string? database, string sql, bool allowChanges, CancellationToken ct,
        System.Security.Claims.ClaimsPrincipal? principal = null, string? confirmText = null)
    {
        var res = new ConsoleResult { Database = database };
        if (string.IsNullOrWhiteSpace(sql)) { res.Error = "Enter a statement to run."; return res; }
        if (sql.Length > 200_000) { res.Error = "The statement is too long (200,000 characters at most)."; return res; }

        if (ConsoleGuard.FindForbidden(sql) is { } forbidden) { res.Blocked = forbidden; return await Refused(user, target, database, sql, res); }
        // Also refused when hidden in dynamic SQL, brackets or concatenation, read-only runs included: a rolled-back transaction does not undo an OS command.
        var risk = ReportScheduler.Services.Guardrails.SqlRisk.Assess(sql);
        if (risk.Forbidden) { res.Blocked = "Refused, never allowed from this tool: " + risk.Describe(ReportScheduler.Services.Guardrails.SqlRiskKind.Forbidden) + "."; res.Guard = "forbidden"; return await Refused(user, target, database, sql, res); }

        if (allowChanges)
        {
            if (!target.AllowChanges)
            {
                res.Blocked = $"Changes are switched off for '{target.Name}'. An admin can allow them on the Databases page (Allow changes).";
                res.Guard = "not_allowed";
                return await Refused(user, target, database, sql, res);
            }
            if (_gate is not null)
            {
                var d = await _gate.CheckAsync(new(ReportScheduler.Services.Guardrails.WriteRequest.ConsoleModule, ReportScheduler.Services.Guardrails.WriteGate.RefOf(target), database, sql, principal, user, confirmText), ct);
                if (!d.Allowed) { res.Blocked = d.Message; res.Guard = d.Code; res.NeedsConfirm = d.NeedsConfirm; res.ConfirmTarget = d.ConfirmTarget; return res; }
            }
        }
        else if (ConsoleGuard.FindWriteKeyword(sql) is { } kw)
        {
            res.Blocked = $"The statement contains '{kw}'. The console is read-only unless you tick 'Allow changes' (and the server allows it).";
            return await Refused(user, target, database, sql, res);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? error = null;
        try
        {
            await using var conn = await _targets.OpenAsync(target, database, ct);
            // Read-only runs happen inside a transaction that is always rolled back: a last line of defence if something slips through the keyword guard.
            await using SqlTransaction? tx = allowChanges ? null : (SqlTransaction)await conn.BeginTransactionAsync(ct);
            foreach (var batch in ConsoleGuard.SplitBatches(sql))
            {
                var sets = await SqlRunner.RunAsync(conn, batch, null, _opt.ConsoleTimeoutSeconds, _opt.ConsoleMaxRows, ct, tx);
                res.Sets.AddRange(sets);
                if (res.Sets.Count >= 20) break;
            }
            if (tx is not null) await tx.RollbackAsync(ct);
            res.Changed = allowChanges;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            error = MonitorService.FriendlyError(ex);
            res.Error = error;
        }
        res.DurationMs = (int)sw.ElapsedMilliseconds;
        await _audit.WriteAsync(user, target, database, allowChanges ? "ConsoleWrite" : "Console", sql, error is null, res.DurationMs,
            error ?? $"{res.Sets.Sum(s => s.Rows.Count)} row(s) in {res.Sets.Count} result set(s)");
        return res;
    }

    private async Task<ConsoleResult> Refused(string? user, MonitorTarget target, string? database, string sql, ConsoleResult res)
    {
        await _audit.WriteAsync(user, target, database, "Console", sql, false, 0, "Refused: " + res.Blocked);
        return res;
    }

    /// <summary>Ends a session (KILL). Needs the server's Allow changes gate; the id is validated as a number, never concatenated from text.</summary>
    public async Task<ConsoleResult> KillSessionAsync(string? user, int targetId, int sessionId, CancellationToken ct, string? database = null, System.Security.Claims.ClaimsPrincipal? principal = null)
    {
        var res = new ConsoleResult();
        var target = await _targets.GetAsync(targetId, ct);
        if (target is null) { res.Error = "Server not found."; return res; }
        if (!target.AllowChanges)
        {
            res.Blocked = $"Changes are switched off for '{target.Name}'. An admin can allow them on the Databases page (Allow changes).";
            return await Refused(user, target, null, $"KILL {sessionId}", res);
        }
        if (sessionId <= 50) { res.Blocked = "Session ids up to 50 are system sessions and cannot be killed."; return await Refused(user, target, null, $"KILL {sessionId}", res); }
        if (_gate is not null)
        {
            // The kill dialog is the confirmation; the gate still applies the lock switch, the application-database rule and Allow changes.
            var d = await _gate.CheckAsync(new("KillSession", ReportScheduler.Services.Guardrails.WriteGate.RefOf(target), database, $"KILL {sessionId}", principal, user, Confirmed: true), ct);
            if (!d.Allowed) { res.Blocked = d.Message; res.Guard = d.Code; return res; }
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? error = null;
        try
        {
            // Azure SQL Database: KILL only reaches sessions of the database you are connected to, so connect to the one the session belongs to.
            await using var conn = await _targets.OpenAsync(target, database, ct);
            var own = Convert.ToInt32(await SqlRunner.ScalarAsync(conn, "SELECT @@SPID", 15, ct));
            if (own == sessionId) throw new InvalidOperationException("That is this tool's own session.");
            await using var cmd = new SqlCommand($"KILL {sessionId.ToString(System.Globalization.CultureInfo.InvariantCulture)}", conn) { CommandTimeout = 30 };
            await cmd.ExecuteNonQueryAsync(ct);
            res.Changed = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { error = MonitorService.FriendlyError(ex); res.Error = error; }
        res.DurationMs = (int)sw.ElapsedMilliseconds;
        await _audit.WriteAsync(user, target, null, "KillSession", $"KILL {sessionId}", error is null, res.DurationMs, error);
        return res;
    }
}
