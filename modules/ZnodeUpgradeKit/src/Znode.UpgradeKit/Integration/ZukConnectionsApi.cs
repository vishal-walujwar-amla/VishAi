using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.PostMigration;
using Znode.UpgradeKit.ScriptJobs;
using Znode.UpgradeKit.ZnodeUpgrade;

namespace Znode.UpgradeKit.Integration;

/// <summary>A connection as typed on the Connections page. The string is built through <see cref="SqlConnectionStringBuilder"/> properties, so no setting can be injected.</summary>
public sealed record ZukConnectionBody(string? Name, string? Group, string? Server, string? Auth, string? User, string? Password, bool? Encrypt,
    bool? TrustServerCertificate, bool? AllowChanges, string? Note);

/// <summary>/api/zuk: saved connections (administrators change them, everyone with a kit right sees the list), the audit trail and the caller's rights.</summary>
public static class ZukConnectionsApi
{
    public static readonly string[] AuthKinds = { "sql", "windows", "entra-password", "entra-default", "entra-msi" };

    public static bool AnyRight(System.Security.Claims.ClaimsPrincipal u) => ZupRights.Has(u, ZupRights.View) || PmRights.Has(u, PmRights.View) || SjRights.Has(u, SjRights.View);

    /// <summary>Builds the connection string, or says what is missing. <paramref name="keepPassword"/> is the stored password when editing without typing a new one.</summary>
    public static (SqlConnectionStringBuilder? Builder, string? Error) Build(ZukConnectionBody b, string? keepPassword = null)
    {
        var server = b.Server?.Trim();
        if (string.IsNullOrWhiteSpace(server) || server.Length > 300 || server.Any(char.IsControl) || server.Contains(';')) return (null, "Enter the server name (for example myserver.database.windows.net or HOST\\INSTANCE,1433).");
        var auth = (b.Auth ?? "sql").Trim().ToLowerInvariant();
        if (!AuthKinds.Contains(auth)) return (null, "Choose how to sign in.");
        var encrypt = b.Encrypt ?? true;
        if (!encrypt && !IsLocal(server)) return (null, "Encryption may only be turned off for a server on this machine.");
        var c = new SqlConnectionStringBuilder { DataSource = server, InitialCatalog = "master", Encrypt = encrypt, TrustServerCertificate = b.TrustServerCertificate ?? false, ConnectTimeout = 30 };
        switch (auth)
        {
            case "windows": c.IntegratedSecurity = true; break;
            case "entra-default": c.Authentication = SqlAuthenticationMethod.ActiveDirectoryDefault; break;
            case "entra-msi": c.Authentication = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity; if (!string.IsNullOrWhiteSpace(b.User)) c.UserID = b.User.Trim(); break;
            default:
                if (string.IsNullOrWhiteSpace(b.User)) return (null, "Enter the login name.");
                var pw = string.IsNullOrEmpty(b.Password) ? keepPassword : b.Password;
                if (string.IsNullOrEmpty(pw)) return (null, "Enter the password.");
                c.UserID = b.User.Trim(); c.Password = pw;
                if (auth == "entra-password") c.Authentication = SqlAuthenticationMethod.ActiveDirectoryPassword;
                break;
        }
        return (c, null);
    }

    public static bool IsLocal(string server)
    {
        var h = server.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',')[0].Split('\\')[0].Trim().ToLowerInvariant();
        return h is "." or "localhost" or "127.0.0.1" or "::1" or "(local)" or "(localdb)" || h.StartsWith("(localdb)");
    }

    public static string Summary(SqlConnectionStringBuilder b, string auth) =>
        $"{b.DataSource} · {auth switch { "windows" => "Windows login", "sql" => "SQL login " + b.UserID, "entra-password" => "Microsoft Entra password " + b.UserID, "entra-default" => "Microsoft Entra default", "entra-msi" => "Managed identity", _ => auth }} · {(b.Encrypt == SqlConnectionEncryptOption.Optional ? "NOT encrypted" : "encrypted")}";

    private static string AuthOf(SqlConnectionStringBuilder b) =>
        b.IntegratedSecurity ? "windows" : b.Authentication switch
        {
            SqlAuthenticationMethod.ActiveDirectoryPassword => "entra-password", SqlAuthenticationMethod.ActiveDirectoryDefault => "entra-default",
            SqlAuthenticationMethod.ActiveDirectoryManagedIdentity => "entra-msi", _ => "sql"
        };

    public static void MapZukApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/zuk").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext; var req = http.Request;
            var adminOnly = !HttpMethods.IsGet(req.Method) || req.Path.StartsWithSegments("/api/zuk/audit");
            if (adminOnly ? !ZukAccess.IsAdmin(http.User) : !AnyRight(http.User))
                return Results.Json(new { error = adminOnly ? "Only administrators can change connections or read the audit trail." : "Your role may not open ZnodeUpgrade." }, statusCode: 403);
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(ZukSql.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (SqlException ex) { return Results.BadRequest(new { error = ZukSql.FriendlyError(ex) }); }
        });

        api.MapGet("/me", (HttpContext http) => Results.Ok(new
        {
            name = http.User.Identity?.Name, admin = ZukAccess.IsAdmin(http.User),
            znode = new { view = ZupRights.Has(http.User, ZupRights.View), run = ZupRights.Has(http.User, ZupRights.Run), manage = ZupRights.Has(http.User, ZupRights.Manage) },
            postMigration = new { view = PmRights.Has(http.User, PmRights.View), run = PmRights.Has(http.User, PmRights.Run), manage = PmRights.Has(http.User, PmRights.Manage) },
            scriptJobs = new { view = SjRights.Has(http.User, SjRights.View), edit = SjRights.Has(http.User, SjRights.Edit), run = SjRights.Has(http.User, SjRights.Run), approve = SjRights.Has(http.User, SjRights.Approve) },
        }));

        // Every instance the person can pick, from whichever source is registered (saved, configured, or the host's own).
        api.MapGet("/instances", async (IZukConnectionSource source, HttpContext http, CancellationToken ct) => Results.Ok(await source.ListAsync(http.User, ct)));

        api.MapGet("/connections", async (ZukDbContext db, IOptions<ZukOptions> o, CancellationToken ct) =>
        {
            var saved = await db.ZukConnections.AsNoTracking().OrderBy(c => c.GroupName).ThenBy(c => c.Name).ToListAsync(ct);
            return Results.Ok(new
            {
                saved = saved.Select(c => new { id = c.Id, @ref = "c:" + c.Id, name = c.Name, group = c.GroupName, summary = c.Summary, allowChanges = c.AllowChanges, note = c.Note, createdBy = c.CreatedBy, createdUtc = c.CreatedUtc, modifiedUtc = c.ModifiedUtc }),
                configured = o.Value.Connections.Where(c => ZukConnectionStore.IsKey(c.Key)).Select(c => new { @ref = "s:" + c.Key, name = c.Name, group = c.Group, host = ZukConnectionStore.HostOf(c.ConnectionString), allowChanges = c.AllowChanges }),
            });
        });

        api.MapGet("/connections/{id:int}", async (int id, ZukDbContext db, ConnectionProtector p, CancellationToken ct) =>
        {
            var c = await db.ZukConnections.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (c is null) return Results.NotFound(new { error = "Connection not found." });
            SqlConnectionStringBuilder b; try { b = new SqlConnectionStringBuilder(p.Unprotect(c.Protected)); } catch { return Results.BadRequest(new { error = "The saved connection cannot be read (the encryption keys changed). Enter it again." }); }
            // never the password
            return Results.Ok(new { id = c.Id, name = c.Name, group = c.GroupName, server = b.DataSource, auth = AuthOf(b), user = b.UserID, encrypt = b.Encrypt != SqlConnectionEncryptOption.Optional, trustServerCertificate = b.TrustServerCertificate, allowChanges = c.AllowChanges, note = c.Note, hasPassword = !string.IsNullOrEmpty(b.Password) });
        });

        api.MapPost("/connections", async (ZukConnectionBody body, ZukDbContext db, ConnectionProtector p, ZukAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            var name = body.Name?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return Results.BadRequest(new { error = "Give the connection a name (100 characters at most)." });
            if (await db.ZukConnections.AnyAsync(c => c.Name == name, ct)) return Results.BadRequest(new { error = "Another connection already has that name." });
            var (b, error) = Build(body); if (b is null) return Results.BadRequest(new { error });
            var row = new ZukConnection { Name = name, GroupName = Clip(body.Group, 100), Protected = p.Protect(b.ConnectionString), Summary = Summary(b, (body.Auth ?? "sql").ToLowerInvariant()), AllowChanges = body.AllowChanges ?? false, Note = Clip(body.Note, 500), CreatedBy = http.User.Identity?.Name };
            db.ZukConnections.Add(row); await db.SaveChangesAsync(ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ConnectionAdded", null, true, 0, $"Connection \"{name}\" ({row.Summary}), allow changes {(row.AllowChanges ? "on" : "off")}");
            return Results.Ok(new { id = row.Id, @ref = "c:" + row.Id });
        });

        api.MapPut("/connections/{id:int}", async (int id, ZukConnectionBody body, ZukDbContext db, ConnectionProtector p, ZukAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            var row = await db.ZukConnections.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (row is null) return Results.NotFound(new { error = "Connection not found." });
            var name = body.Name?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 100) return Results.BadRequest(new { error = "Give the connection a name (100 characters at most)." });
            if (await db.ZukConnections.AnyAsync(c => c.Name == name && c.Id != id, ct)) return Results.BadRequest(new { error = "Another connection already has that name." });
            string? keep = null; try { keep = new SqlConnectionStringBuilder(p.Unprotect(row.Protected)).Password; } catch { }
            var (b, error) = Build(body, keep); if (b is null) return Results.BadRequest(new { error });
            row.Name = name; row.GroupName = Clip(body.Group, 100); row.Protected = p.Protect(b.ConnectionString); row.Summary = Summary(b, (body.Auth ?? "sql").ToLowerInvariant());
            row.AllowChanges = body.AllowChanges ?? false; row.Note = Clip(body.Note, 500); row.ModifiedBy = http.User.Identity?.Name; row.ModifiedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ConnectionChanged", null, true, 0, $"Connection \"{name}\" ({row.Summary}), allow changes {(row.AllowChanges ? "on" : "off")}");
            return Results.Ok(new { ok = true });
        });

        api.MapDelete("/connections/{id:int}", async (int id, ZukDbContext db, ZukAuditor audit, HttpContext http, CancellationToken ct) =>
        {
            var row = await db.ZukConnections.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (row is null) return Results.NotFound(new { error = "Connection not found." });
            var r = "c:" + id;
            if (await db.SjSteps.AnyAsync(s => s.TargetRef == r, ct)) return Results.BadRequest(new { error = "A scheduled script job still uses this connection. Change its steps first." });
            db.ZukConnections.Remove(row); await db.SaveChangesAsync(ct);
            await audit.WriteAsync(http.User.Identity?.Name, null, null, "ConnectionRemoved", null, true, 0, $"Connection \"{row.Name}\"");
            return Results.Ok(new { ok = true });
        });

        // Test typed settings (id: keep that connection's stored password when none was typed) or a stored/configured reference.
        api.MapPost("/connections/test", async (ZukConnectionBody body, int? id, string? @ref, ZukDbContext db, ConnectionProtector p, IZukConnectionSource source, CancellationToken ct) =>
        {
            SqlConnectionStringBuilder? b;
            if (!string.IsNullOrWhiteSpace(@ref))
            {
                b = ZukConnections.IsValidRef(@ref) ? (await source.ResolveAsync(@ref!, ct))?.Connection : null;
                if (b is null) return Results.BadRequest(new { error = "That connection does not exist any more." });
            }
            else
            {
                string? keep = null;
                if (id is int i && await db.ZukConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == i, ct) is { } row) { try { keep = new SqlConnectionStringBuilder(p.Unprotect(row.Protected)).Password; } catch { } }
                string? error; (b, error) = Build(body, keep); if (b is null) return Results.BadRequest(new { error });
            }
            var t = new SqlConnectionStringBuilder(b.ConnectionString) { ApplicationName = "ZnodeUpgradeKit Test", ConnectTimeout = 15, Pooling = false };
            var sw = Stopwatch.StartNew();
            try
            {
                await using var c = new SqlConnection(t.ConnectionString);
                await c.OpenAsync(ct);
                await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)), CAST(SERVERPROPERTY('Edition') AS nvarchar(128)), CAST(SERVERPROPERTY('EngineEdition') AS int), SUSER_SNAME()", c);
                await using var r = await cmd.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
                return Results.Ok(new { ok = true, ms = sw.ElapsedMilliseconds, version = r.GetString(0), edition = r.GetString(1), azureSqlDatabase = r.GetInt32(2) == 5, login = r.IsDBNull(3) ? null : r.GetString(3) });
            }
            catch (Exception ex) { return Results.Ok(new { ok = false, ms = sw.ElapsedMilliseconds, error = ZukSql.FriendlyError(ex) }); }
        });

        api.MapGet("/audit", async (int? take, string? q, ZukDbContext db, CancellationToken ct) =>
        {
            var query = db.ZukAudit.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(q)) { var s = q.Trim(); query = query.Where(a => a.Action.Contains(s) || (a.UserName != null && a.UserName.Contains(s)) || (a.DatabaseName != null && a.DatabaseName.Contains(s)) || (a.Detail != null && a.Detail.Contains(s))); }
            return Results.Ok(await query.OrderByDescending(a => a.Id).Take(Math.Clamp(take ?? 200, 1, 1000)).ToListAsync(ct));
        });
    }

    private static string? Clip(string? s, int n) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length <= n ? s.Trim() : s.Trim()[..n];
}
