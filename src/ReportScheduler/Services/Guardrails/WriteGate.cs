using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Migration;
using ReportScheduler.Services.Toolkit;

namespace ReportScheduler.Services.Guardrails;

/// <summary>
/// What a module is about to do to a database it manages. <paramref name="Ref"/> is <c>m:N</c> (registered server, <c>m:0</c> = this app's
/// own database), <c>v:N</c> (Server Vault) or <c>c:N</c> (saved connection). <paramref name="Confirmed"/> is true only when the module
/// itself already made the person type the target (approval of a script job, typed destination of a migration) or when a background job runs
/// what was confirmed when it was queued; otherwise <paramref name="ConfirmText"/> must equal the gate's <see cref="GateDecision.ConfirmTarget"/>.
/// </summary>
/// <param name="NoDataChange">The statement changes no data or schema (a backup, verifying a backup file). It is still audited and
/// checked for forbidden commands, but needs neither Allow changes nor an unlocked app, and may target VishAi's own database.</param>
public sealed record WriteRequest(string Module, string Ref, string? Database, string? Sql, ClaimsPrincipal? Principal, string? UserName = null,
    string? ConfirmText = null, bool Confirmed = false, string? Summary = null, bool NoDataChange = false)
{
    public const string ConsoleModule = "Console";
}

public sealed record GuardTarget(string Ref, string Name, bool Exists, bool AllowChanges, bool Production, bool ProductionLabelled, bool Granted,
    SqlConnectionStringBuilder? Connection);

/// <summary>The gate's answer. <see cref="Code"/>: ok | locked | app_db | not_allowed | not_granted | forbidden | confirm | unknown_target | unchecked | audit_failed.</summary>
public sealed record GateDecision(bool Allowed, string Code, string Message, bool NeedsConfirm, string? ConfirmTarget, SqlRiskReport Risk)
{
    public object ToJson() => new
    {
        error = Message, guard = Code, needsConfirm = NeedsConfirm, confirmTarget = ConfirmTarget,
        hits = Risk.Hits.Select(h => new { kind = h.Kind.ToString().ToLowerInvariant(), h.Code, h.Message, h.Line }),
    };
}

/// <summary>Thrown by modules that cannot return an HTTP answer (background jobs) when the gate refuses.</summary>
public sealed class GuardRefusedException(GateDecision decision) : InvalidOperationException(decision.Message)
{
    public GateDecision Decision { get; } = decision;
}

/// <summary>Application-wide guard settings, read often and cached for a few seconds (a lock takes effect within that time on every instance).</summary>
public sealed class GuardState
{
    private readonly IServiceScopeFactory _scopes;
    private (GuardSettingsRow Row, DateTime At)? _cache;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    public GuardState(IServiceScopeFactory scopes) { _scopes = scopes; }

    public async Task<GuardSettingsRow> GetAsync(CancellationToken ct)
    {
        if (_cache is { } c && DateTime.UtcNow - c.At < CacheFor) return c.Row;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache is { } c2 && DateTime.UtcNow - c2.At < CacheFor) return c2.Row;
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // No row (a database the migration has not reached yet) means locked: the gate fails closed.
            var row = await db.GuardSettings.AsNoTracking().FirstOrDefaultAsync(r => r.Id == 1, ct)
                      ?? new GuardSettingsRow { Id = 1, ChangesLocked = true, LockReason = "Guard settings are missing." };
            _cache = (row, DateTime.UtcNow);
            return row;
        }
        finally { _gate.Release(); }
    }

    public void Invalidate() => _cache = null;
}

/// <summary>The one gate every module passes before it changes a database it manages.</summary>
public sealed class WriteGate
{
    private readonly AppDbContext _db;
    private readonly MonitorTargets _targets;
    private readonly ServerVault _vault;
    private readonly MigrationConnectionStore _saved;
    private readonly MonitorAuditor _audit;
    private readonly GuardState _state;
    private readonly IConfiguration _config;
    private readonly ILogger<WriteGate> _log;

    public WriteGate(AppDbContext db, MonitorTargets targets, ServerVault vault, MigrationConnectionStore saved, MonitorAuditor audit, GuardState state,
        IConfiguration config, ILogger<WriteGate> log)
    {
        _db = db; _targets = targets; _vault = vault; _saved = saved; _audit = audit; _state = state; _config = config; _log = log;
    }

    public static string RefOf(MonitorTarget t) => t.Id > 0 ? "m:" + t.Id : t.Id < 0 ? "v:" + (-t.Id) : "m:0";

    /// <summary>Checks, writes the audit row (refused or allowed) and answers. Never throws for a refusal; see <see cref="EnsureAsync"/>.</summary>
    public async Task<GateDecision> CheckAsync(WriteRequest req, CancellationToken ct)
    {
        var (d, target, risk) = await EvaluateAsync(req, ct);
        var user = req.UserName ?? req.Principal?.Identity?.Name;
        var detail = $"{req.Module} · {req.Ref}{(string.IsNullOrEmpty(req.Database) ? "" : " · " + req.Database)} · {d.Code}: {d.Message}" +
                     (req.Summary is null ? "" : " · " + req.Summary) +
                     (risk.Hits.Count == 0 ? "" : " · " + string.Join(", ", risk.Hits.Select(h => h.Code).Distinct()));
        var mt = new MonitorTarget(0, target.Name, "Guard", new SqlConnectionStringBuilder(), target.AllowChanges, false);
        try
        {
            // The audit row is written BEFORE the change. If it cannot be written, nothing runs (fail closed).
            await _audit.WriteRequiredAsync(user, mt, req.Database, d.Allowed ? "GuardAllowed" : "GuardRefused", req.Sql, d.Allowed, 0, detail);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "The guard audit row could not be written; the change to {Ref} is refused.", req.Ref);
            if (d.Allowed) return new GateDecision(false, "audit_failed", "The change was refused because its audit record could not be written. Try again; if it keeps failing, check the application database.", false, null, risk);
        }
        return d;
    }

    /// <summary>The same decision without an audit row: for showing in an editor whether a target could be written (nothing runs).</summary>
    public async Task<GateDecision> PeekAsync(WriteRequest req, CancellationToken ct) => (await EvaluateAsync(req, ct)).Decision;

    private async Task<(GateDecision Decision, GuardTarget Target, SqlRiskReport Risk)> EvaluateAsync(WriteRequest req, CancellationToken ct)
    {
        var target = await ResolveAsync(req.Ref, req.Principal, ct);
        var risk = SqlRisk.Assess(req.Sql);
        var settings = await _state.GetAsync(ct);
        var appDb = target.Exists && await IsApplicationDatabaseAsync(req.Ref, target, req.Database, ct);
        return (Decide(req, target, risk, settings.ChangesLocked, settings.LockReason, appDb), target, risk);
    }

    /// <summary>For background jobs: throws <see cref="GuardRefusedException"/> when the gate refuses.</summary>
    public async Task EnsureAsync(WriteRequest req, CancellationToken ct)
    {
        var d = await CheckAsync(req, ct);
        if (!d.Allowed) throw new GuardRefusedException(d);
    }

    /// <summary>The pure decision, unit-tested. Order matters: the most fundamental refusal is the one reported.</summary>
    public static GateDecision Decide(WriteRequest req, GuardTarget target, SqlRiskReport risk, bool locked, string? lockReason, bool isApplicationDatabase)
    {
        GateDecision No(string code, string msg) => new(false, code, msg, false, null, risk);
        if (req.NoDataChange)
        {
            // A backup protects data and changes none: DBAs can always take one. Only an unknown target, a missing vault grant,
            // forbidden commands or a statement that does change something stop it.
            if (!target.Exists) return No("unknown_target", "The server could not be found, or you may not use it.");
            if (!target.Granted) return No("not_granted", $"You have not been granted run rights on \"{target.Name}\" in the Server Vault.");
            if (risk.Forbidden) return No("forbidden", "Refused, never allowed from this tool: " + risk.Describe(SqlRiskKind.Forbidden) + ".");
            if (risk.Destructive) return No("not_read_only", "This statement changes data, so it needs Allow changes like any other change: " + risk.Describe(SqlRiskKind.Destructive) + ".");
            return new GateDecision(true, "ok", "Allowed (changes no data).", false, null, risk);
        }
        if (locked) return No("locked", "All changes are locked by an administrator" + (string.IsNullOrWhiteSpace(lockReason) ? "." : ": " + lockReason) + " Nothing is written to any database until they are unlocked (Admin › Guardrails).");
        if (!target.Exists) return No("unknown_target", "The server could not be found, or you may not use it.");
        if (req.Ref == "m:0" || isApplicationDatabase) return No("app_db", "This is VishAi's own application database. The app never runs changes on it from a module: its audit trail and settings live there.");
        if (!target.Granted) return No("not_granted", $"You have not been granted run rights on \"{target.Name}\" in the Server Vault.");
        if (!target.AllowChanges) return No("not_allowed", $"\"{target.Name}\" does not allow changes. An administrator must tick \"Allow changes\" on it first (Admin › Guardrails).");
        if (risk.Forbidden) return No("forbidden", "Refused, never allowed from this tool: " + risk.Describe(SqlRiskKind.Forbidden) + ".");
        var needs = target.Production || risk.Destructive;
        var confirmTarget = string.IsNullOrWhiteSpace(req.Database) ? target.Name : req.Database!.Trim();
        if (needs && !req.Confirmed && !string.Equals((req.ConfirmText ?? "").Trim(), confirmTarget, StringComparison.OrdinalIgnoreCase))
        {
            var why = (target.Production ? $"\"{target.Name}\" is a production server" : "") +
                      (target.Production && risk.Destructive ? ", and " : "") +
                      (risk.Destructive ? "the change is destructive: " + risk.Describe(SqlRiskKind.Destructive) : "");
            return new GateDecision(false, "confirm", $"Type \"{confirmTarget}\" to confirm: {why}.", true, confirmTarget, risk);
        }
        return new GateDecision(true, "ok", "Allowed.", false, confirmTarget, risk);
    }

    /// <summary>Finds what the gate needs to know about a target, including the person's vault grant (skipped for background jobs, which were checked when queued).</summary>
    public async Task<GuardTarget> ResolveAsync(string? reference, ClaimsPrincipal? principal, CancellationToken ct)
    {
        var missing = new GuardTarget(reference ?? "", reference ?? "(none)", false, false, true, false, false, null);
        if (reference is null || reference.Length < 3 || !int.TryParse(reference.AsSpan(2), out var id) || id < 0) return missing;
        var label = await _db.GuardTargetLabels.AsNoTracking().FirstOrDefaultAsync(l => l.Ref == reference, ct);
        if (reference.StartsWith("m:"))
        {
            var t = await _targets.GetAsync(id, ct);
            if (t is null) return missing with { Name = id == 0 ? "VishAi application database" : reference };
            return new GuardTarget(reference, t.Name, true, id != 0 && t.AllowChanges, label?.Production ?? true, label is not null, true, t.Connection);
        }
        if (reference.StartsWith("v:"))
        {
            var s = await _vault.GetAsync(id, ct);
            if (s is null) return missing;
            var granted = true;
            if (principal is not null && !principal.IsInRole("Admin"))
            {
                var rights = await _vault.RightsAsync(principal.Identity?.Name, false, ct);
                granted = rights.CanRun && rights.SeesSheet(s.Sheet);
            }
            var production = label?.Production ?? VaultLooksProduction(s.Environment);
            return new GuardTarget(reference, s.Name, true, s.AllowChanges, production, label is not null, granted, _vault.ToTarget(s).Connection);
        }
        if (reference.StartsWith("c:"))
        {
            var row = await _db.MigrationConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            if (row is null) return missing;
            var ep = await _saved.GetAsync(id, ct);
            return new GuardTarget(reference, row.Name, true, row.AllowChanges, label?.Production ?? true, label is not null, true, ep?.Connection);
        }
        return missing;
    }

    /// <summary>A vault entry is production unless its environment text clearly says otherwise. Unlabelled = production (safe default).</summary>
    public static bool VaultLooksProduction(string? environment)
    {
        if (string.IsNullOrWhiteSpace(environment)) return true;
        var e = environment.Trim().ToLowerInvariant();
        if (e.Contains("non-prod") || e.Contains("nonprod") || e.Contains("non prod") || e.Contains("not prod")) return false;
        if (e.Contains("prod") || e.Contains("live")) return true;
        return !(e.Contains("dev") || e.Contains("test") || e.Contains("qa") || e.Contains("uat") || e.Contains("stag") || e.Contains("sandbox") || e.Contains("local") || e.Contains("non"));
    }

    private static readonly ConcurrentDictionary<string, (bool App, DateTime At)> Fingerprints = new();

    /// <summary>
    /// True when the target database is a VishAi application database: the same server and database as this app's connection, or any
    /// database that holds VishAi's own tables (rpt.SchemaMigrations + rpt.MonitorAudit), which also catches a second registration of it
    /// under another host name. A database that does not exist yet (a restore to a new name) is not one.
    /// </summary>
    private async Task<bool> IsApplicationDatabaseAsync(string reference, GuardTarget target, string? database, CancellationToken ct)
    {
        if (target.Connection is null) return false;
        var b = new SqlConnectionStringBuilder(target.Connection.ConnectionString);
        if (!string.IsNullOrWhiteSpace(database)) b.InitialCatalog = database.Trim();
        var app = _config.GetConnectionString("SchedulerDb");
        if (!string.IsNullOrWhiteSpace(app) && SameDatabase(b, new SqlConnectionStringBuilder(app))) return true;
        var key = reference + "|" + b.InitialCatalog.ToLowerInvariant();
        if (Fingerprints.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(10)) return hit.App;
        b.ConnectTimeout = Math.Min(b.ConnectTimeout <= 0 ? 15 : b.ConnectTimeout, 15);
        b.ApplicationName = "VishAi Guard";
        try
        {
            await using var conn = new SqlConnection(b.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'rpt.SchemaMigrations') IS NOT NULL AND OBJECT_ID(N'rpt.MonitorAudit') IS NOT NULL THEN 1 ELSE 0 END", conn) { CommandTimeout = 15 };
            var isApp = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            Fingerprints[key] = (isApp, DateTime.UtcNow);
            return isApp;
        }
        catch (SqlException ex) when (ex.Number == 4060)
        {
            return false;   // the database does not exist (yet): it cannot be the app's database
        }
        catch (Exception ex)
        {
            // The module's own connection would fail the same way; the fingerprint is only a second line behind the name comparison.
            _log.LogWarning(ex, "Could not check whether {Ref}/{Database} is a VishAi application database.", reference, b.InitialCatalog);
            return false;
        }
    }

    /// <summary>Same server (host names normalised: tcp:, default port, local aliases) and same database.</summary>
    public static bool SameDatabase(SqlConnectionStringBuilder a, SqlConnectionStringBuilder b) =>
        string.Equals(a.InitialCatalog, b.InitialCatalog, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(a.InitialCatalog) &&
        string.Equals(NormaliseHost(a.DataSource), NormaliseHost(b.DataSource), StringComparison.OrdinalIgnoreCase);

    public static string NormaliseHost(string? dataSource)
    {
        var s = (dataSource ?? "").Trim().ToLowerInvariant();
        if (s.StartsWith("tcp:")) s = s[4..];
        if (s.EndsWith(",1433")) s = s[..^5];
        var parts = s.Split('\\', 2);
        var host = parts[0];
        if (host is "." or "(local)" or "localhost" or "127.0.0.1" or "::1") host = Environment.MachineName.ToLowerInvariant();
        return parts.Length > 1 ? host + "\\" + parts[1] : host;
    }
}
