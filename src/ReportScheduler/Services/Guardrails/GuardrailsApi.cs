using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Guardrails;

public sealed record GuardLockBody(bool Lock, string? Reason, string? Confirm);
public sealed record GuardTargetBody(string? Ref, bool? AllowChanges, bool? Production, string? Confirm, bool Confirmed = false);
public sealed record GuardAllBody(bool AllowChanges, bool Confirmed);

/// <summary>/api/admin/guardrails (Admin › Guardrails): the lock switch, Allow changes and production labels of every target, the audit chain check
/// and the gate's recent decisions. Administrators only (policy and <c>ViewerAccess</c> deny on /api/admin); every write needs the request header,
/// a typed confirmation where it loosens a guard, and is audited (fail closed).</summary>
public static class GuardrailsApi
{
    public const string LockWord = "LOCK", UnlockWord = "UNLOCK";
    private static readonly string[] GuardActions = { "GuardAllowed", "GuardRefused", "GuardSetting", "GuardInstalled" };

    public static void MapGuardrailsApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/admin/guardrails").RequireAuthorization("Admin");
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            if (!ctx.HttpContext.User.IsInRole("Admin")) return Results.Json(new { error = "Administrators only." }, statusCode: StatusCodes.Status403Forbidden);
            return await next(ctx);
        });

        api.MapGet("", async (AppDbContext db, GuardState state, MonitorTargets targets, IConfiguration config, CancellationToken ct) =>
        {
            var s = await db.GuardSettings.AsNoTracking().FirstOrDefaultAsync(r => r.Id == 1, ct);
            var labels = await db.GuardTargetLabels.AsNoTracking().ToDictionaryAsync(l => l.Ref, ct);
            var list = new List<object>();
            foreach (var t in await db.TargetDatabases.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync(ct))
            {
                var mt = await targets.GetAsync(t.Id, ct);
                var r = "m:" + t.Id; labels.TryGetValue(r, out var l);
                list.Add(Row(r, t.Name, "Registered server", mt?.Connection.DataSource, t.AllowChanges, l?.Production ?? true, l is not null, null));
            }
            foreach (var v in await db.VaultServers.AsNoTracking().OrderBy(x => x.Sheet).ThenBy(x => x.Name).ToListAsync(ct))
            {
                var r = "v:" + v.Id; labels.TryGetValue(r, out var l);
                list.Add(Row(r, v.Name, "Server Vault · " + v.Sheet, v.Host, v.AllowChanges, l?.Production ?? WriteGate.VaultLooksProduction(v.Environment), l is not null, v.Environment));
            }
            foreach (var c in await db.MigrationConnections.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct))
            {
                var r = "c:" + c.Id; labels.TryGetValue(r, out var l);
                list.Add(Row(r, c.Name, "Saved connection", c.Summary, c.AllowChanges, l?.Production ?? true, l is not null, null));
            }
            var since = DateTime.UtcNow.AddDays(-7);
            var refused7 = await db.MonitorAudit.AsNoTracking().CountAsync(a => a.Action == "GuardRefused" && a.WhenUtc >= since, ct);
            var allowed7 = await db.MonitorAudit.AsNoTracking().CountAsync(a => a.Action == "GuardAllowed" && a.WhenUtc >= since, ct);
            var heads = await db.Database.SqlQueryRaw<HeadRow>("SELECT TableName, LastId, Sealed, UpdatedUtc FROM rpt.GuardAuditHeads").ToListAsync(ct);
            return Results.Ok(new
            {
                locked = s?.ChangesLocked ?? true, lockReason = s?.LockReason, lockedBy = s?.LockedBy, lockedUtc = s?.LockedUtc,
                auditKey = string.IsNullOrWhiteSpace(config["Guard:AuditKey"]) ? "stored" : "configured",
                refused7, allowed7, targets = list,
                chains = AuditChain.Tables.Select(t => new { table = t.Table, label = t.Label, head = heads.FirstOrDefault(h => h.TableName == t.Table) }),
            });
        });

        api.MapPost("/lock", async (GuardLockBody b, AppDbContext db, GuardState state, MonitorAuditor audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var word = b.Lock ? LockWord : UnlockWord;
            if (!string.Equals((b.Confirm ?? "").Trim(), word, StringComparison.Ordinal)) return Results.BadRequest(new { error = $"Type {word} to confirm." });
            var s = await db.GuardSettings.FirstOrDefaultAsync(r => r.Id == 1, ct);
            if (s is null) return Results.BadRequest(new { error = "Guard settings are missing; restart the application so its migrations run." });
            var reason = string.IsNullOrWhiteSpace(b.Reason) ? null : b.Reason.Trim()[..Math.Min(500, b.Reason.Trim().Length)];
            await audit.WriteRequiredAsync(user.Identity?.Name, null, null, "GuardSetting", null, true, 0, (b.Lock ? "Locked all changes" : "Unlocked changes") + (reason is null ? "" : ": " + reason));
            s.ChangesLocked = b.Lock; s.LockReason = b.Lock ? reason : null; s.LockedBy = user.Identity?.Name; s.LockedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            state.Invalidate();
            return Results.Ok(new { locked = s.ChangesLocked });
        });

        api.MapPost("/target", async (GuardTargetBody b, AppDbContext db, MonitorAuditor audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var r = b.Ref ?? "";
            if (r.Length < 3 || !int.TryParse(r.AsSpan(2), out var id) || id <= 0 || !(r.StartsWith("m:") || r.StartsWith("v:") || r.StartsWith("c:")))
                return Results.BadRequest(new { error = "Unknown target." });
            string? name = null; Action<bool>? setAllow = null; bool currentAllow = false;
            if (r.StartsWith("m:")) { var t = await db.TargetDatabases.FirstOrDefaultAsync(x => x.Id == id, ct); if (t is not null) { name = t.Name; currentAllow = t.AllowChanges; setAllow = v => t.AllowChanges = v; } }
            else if (r.StartsWith("v:")) { var v = await db.VaultServers.FirstOrDefaultAsync(x => x.Id == id, ct); if (v is not null) { name = v.Name; currentAllow = v.AllowChanges; setAllow = x => v.AllowChanges = x; } }
            else { var c = await db.MigrationConnections.FirstOrDefaultAsync(x => x.Id == id, ct); if (c is not null) { name = c.Name; currentAllow = c.AllowChanges; setAllow = x => c.AllowChanges = x; } }
            if (name is null || setAllow is null) return Results.NotFound(new { error = "Target not found." });

            // Loosening a guard (allowing changes, or marking a server as not production) is confirmed by the administrator: a Yes in the
            // dialog (Confirmed) or the server name typed (spaces and capitals ignored). This page is administrators only.
            var loosens = b.AllowChanges == true && !currentAllow || b.Production == false;
            if (loosens && !b.Confirmed && !ConfirmText.Matches(b.Confirm, name))
                return Results.BadRequest(new { error = $"Confirm the change for \"{name}\".", needsConfirm = true, confirmTarget = name });

            var changes = new List<string>();
            if (b.AllowChanges is { } allow && allow != currentAllow) { setAllow(allow); changes.Add(allow ? "Allow changes on" : "Allow changes off"); }
            if (b.Production is { } prod)
            {
                var label = await db.GuardTargetLabels.FirstOrDefaultAsync(l => l.Ref == r, ct);
                if (label is null) db.GuardTargetLabels.Add(label = new GuardTargetLabel { Ref = r });
                if (label.Production != prod || db.Entry(label).State == EntityState.Added) changes.Add(prod ? "marked production" : "marked not production");
                label.Production = prod; label.UpdatedBy = user.Identity?.Name; label.UpdatedUtc = DateTime.UtcNow;
            }
            if (changes.Count == 0) return Results.Ok(new { changed = false });
            await audit.WriteRequiredAsync(user.Identity?.Name, null, null, "GuardSetting", null, true, 0, $"{r} \"{name}\": {string.Join(", ", changes)}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { changed = true });
        });

        // Allow changes on (or off) for every registered server, vault server and saved connection at once. Administrators only, audited.
        // The application database is never a target (the write gate refuses it whatever this says), nor are forbidden commands.
        api.MapPost("/targets/all", async (GuardAllBody b, AppDbContext db, MonitorAuditor audit, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (!b.Confirmed) return Results.BadRequest(new { error = "Confirm the change.", needsConfirm = true });
            var n = 0;
            foreach (var t in await db.TargetDatabases.Where(x => x.AllowChanges != b.AllowChanges).ToListAsync(ct)) { t.AllowChanges = b.AllowChanges; n++; }
            foreach (var v in await db.VaultServers.Where(x => x.AllowChanges != b.AllowChanges).ToListAsync(ct)) { v.AllowChanges = b.AllowChanges; n++; }
            foreach (var c in await db.MigrationConnections.Where(x => x.AllowChanges != b.AllowChanges).ToListAsync(ct)) { c.AllowChanges = b.AllowChanges; n++; }
            if (n == 0) return Results.Ok(new { changed = 0 });
            await audit.WriteRequiredAsync(user.Identity?.Name, null, null, "GuardSetting", null, true, 0, $"Allow changes {(b.AllowChanges ? "on" : "off")} on every server ({n} changed)");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { changed = n });
        });

        api.MapGet("/verify", async (AppDbContext db, IConfiguration config, IDataProtectionProvider dp, CancellationToken ct) =>
        {
            var (key, source) = await AuditChain.KeyAsync(db, config, dp, ct);
            await using var conn = new SqlConnection(db.Database.GetConnectionString());
            await conn.OpenAsync(ct);
            var reports = await AuditChain.VerifyAsync(conn, key, ct);
            return Results.Ok(new { key = source, ok = reports.All(r => r.Ok), checkedUtc = DateTime.UtcNow, tables = reports });
        });

        api.MapGet("/events", async (int? take, string? kind, AppDbContext db, CancellationToken ct) =>
        {
            var q = db.MonitorAudit.AsNoTracking().Where(a => GuardActions.Contains(a.Action));
            if (kind == "refused") q = q.Where(a => a.Action == "GuardRefused");
            var rows = await q.OrderByDescending(a => a.Id).Take(Math.Clamp(take ?? 100, 1, 500))
                .Select(a => new { a.Id, a.WhenUtc, a.UserName, a.TargetName, a.DatabaseName, a.Action, a.Success, a.Detail }).ToListAsync(ct);
            return Results.Ok(rows);
        });
    }

    private static object Row(string r, string name, string kind, string? host, bool allow, bool production, bool labelled, string? environment) =>
        new { @ref = r, name, kind, host, allowChanges = allow, production, labelled, environment };

    public sealed class HeadRow
    {
        public string TableName { get; set; } = "";
        public long LastId { get; set; }
        public long Sealed { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }
}
