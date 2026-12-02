using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Znode.UpgradeKit.Data;
using Znode.UpgradeKit.Host.Users;
using Znode.UpgradeKit.Integration;

namespace Znode.UpgradeKit.Host.Setup;

public sealed record DbBody(string? Server, string? Database, string? Auth, string? User, string? Password, bool? Encrypt, bool? TrustServerCertificate)
{
    public HostSettings.DbSettings ToSettings() => new()
    {
        Server = (Server ?? "").Trim(), Database = string.IsNullOrWhiteSpace(Database) ? "ZnodeUpgradeKit" : Database.Trim(), Auth = (Auth ?? "windows").Trim().ToLowerInvariant(),
        User = string.IsNullOrWhiteSpace(User) ? null : User.Trim(), Encrypt = Encrypt ?? true, TrustServerCertificate = TrustServerCertificate ?? false
    };
}

public sealed record ScriptsBody(string? Kind, string? Folder, DbBody? Source, string? SourceSchema);
public sealed record SetupBody(DbBody? Db, bool? CreateDatabase, string? AdminName, string? AdminPassword, string? AdminEmail, ScriptsBody? Scripts);
public sealed record GeneralBody(string? ProductName, string? PublicBaseUrl, int? HangfireWorkers);
public sealed record SmtpBody(string? Host, int? Port, string? Security, string? UserName, string? Password, string? From, string? TestTo);
public sealed record ChangeDbBody(DbBody? Db, bool? CreateDatabase);

/// <summary>
/// /api/setup (setup mode only: no database yet; from this machine, or from another one with the setup token) and /api/host (administrators:
/// the Configuration page). Passwords are kept encrypted in App_Data and never returned.
/// </summary>
public static class SetupApi
{
    public const string TokenHeader = "X-Setup-Token";

    public static bool IsLocal(HttpContext ctx) => ctx.Connection.RemoteIpAddress is { } ip && (IPAddress.IsLoopback(ip) || ip.Equals(ctx.Connection.LocalIpAddress));

    // ================================================================== setup mode

    public static void MapSetupMode(WebApplication app, HostSettingsStore store)
    {
        // every page except the setup page and its files leads to Setup while nothing is configured
        app.Use(async (ctx, next) =>
        {
            var p = ctx.Request.Path;
            if (p.StartsWithSegments("/Setup") || p.StartsWithSegments("/api/setup") || p.StartsWithSegments("/api/host/mode") || p.StartsWithSegments("/_content")
                || p.StartsWithSegments("/js") || p.StartsWithSegments("/css") || p.StartsWithSegments("/healthz") || p.StartsWithSegments("/Account/Error")) { await next(); return; }
            if (p.StartsWithSegments("/api")) { ctx.Response.StatusCode = 503; await ctx.Response.WriteAsJsonAsync(new { error = "The application is not set up yet. Open /Setup." }); return; }
            ctx.Response.Redirect(ctx.Request.PathBase + "/Setup");
        });
        app.MapRazorPages();
        app.MapGet("/api/host/mode", () => Results.Ok(new { mode = "setup" }));

        var api = app.MapGroup("/api/setup");
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            if (!IsLocal(http) && !string.Equals(http.Request.Headers[TokenHeader].ToString().Trim(), store.SetupToken(), StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "From another machine, enter the setup token (shown in the application log and in App_Data/setup-token.txt).", tokenRequired = true }, statusCode: 403);
            if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.Headers.ContainsKey(ZukSql.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (Exception ex) when (ex is InvalidOperationException or SqlException or IOException) { return Results.BadRequest(new { error = ZukSql.FriendlyError(ex) }); }
        });

        api.MapGet("/state", async (HttpContext http, IWebHostEnvironment env, IConfiguration cfg, CancellationToken ct) => Results.Ok(new
        {
            local = IsLocal(http),
            probes = await SetupDb.ProbeAsync(ct),
            bundles = SetupDb.FindBundles(env.ContentRootPath, cfg).Select(Describe),
            schema = cfg["ZnodeUpgradeKit:Schema"] ?? "zup",
        }));

        api.MapPost("/test", async (DbBody b, IConfiguration cfg, CancellationToken ct) => Results.Ok(await SetupDb.TestAsync(b.ToSettings(), b.Password, cfg["ZnodeUpgradeKit:Schema"] ?? "zup", ct)));

        api.MapPost("/upload", async (HttpRequest req, CancellationToken ct) =>
        {
            var into = Path.Combine(store.Dir, "import", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-upload");
            await using var buf = new MemoryStream(); await req.Body.CopyToAsync(buf, ct); buf.Position = 0;
            var folder = SetupDb.ExtractBundle(buf, into);
            return Results.Ok(Describe(folder));
        });

        api.MapPost("/complete", async (SetupBody b, IConfiguration cfg, IHostApplicationLifetime life, ILoggerFactory lf, CancellationToken ct) =>
        {
            if (b.Db is null) return Results.BadRequest(new { error = "Choose the database server." });
            var d = b.Db.ToSettings();
            if (SetupDb.CheckDatabaseName(d.Database) is { } bad) return Results.BadRequest(new { error = bad });
            var schema = cfg["ZnodeUpgradeKit:Schema"] ?? "zup";
            var test = await SetupDb.TestAsync(d, b.Db.Password, schema, ct);
            if (!test.Ok) return Results.BadRequest(new { error = test.Error });
            if (!test.DatabaseExists && b.CreateDatabase == false) return Results.BadRequest(new { error = $"The database {d.Database} does not exist. Tick \"Create the database\" or create it first." });
            if (test.Admins == 0)
            {
                if (HostUserService.CheckName(b.AdminName) is { } e1) return Results.BadRequest(new { error = "Administrator: " + e1 });
                if (HostUserService.CheckPassword(b.AdminPassword) is { } e2) return Results.BadRequest(new { error = "Administrator: " + e2 });
            }
            var pending = Pending(b.Scripts, store);
            if (pending.Error is not null) return Results.BadRequest(new { error = pending.Error });

            var created = await SetupDb.EnsureDatabaseAsync(d, b.Db.Password, ct);
            var (target, _) = HostSettingsStore.Build(d, b.Db.Password, d.Database);
            var adminError = await SetupDb.InitializeAsync(target!.ConnectionString, schema, b.AdminName, b.AdminPassword, b.AdminEmail, lf.CreateLogger("Setup"), ct);
            if (adminError is not null) return Results.BadRequest(new { error = "Administrator: " + adminError });

            var s = store.Load();
            d.PasswordProtected = store.Protect(b.Db.Password);
            s.Database = d; s.PendingImport = pending.Import; s.ConfiguredUtc = DateTime.UtcNow; s.ConfiguredBy = test.Admins == 0 ? b.AdminName?.Trim() : "setup";
            store.Save(s);
            HostRestart.Request(life);
            return Results.Ok(new { ok = true, created, restarting = true, underIis = HostRestart.UnderIis, scripts = pending.Import is not null });
        });
    }

    private static object Describe(string folder)
    {
        try
        {
            var m = System.Text.Json.JsonSerializer.Deserialize<ZukSetup.Manifest>(File.ReadAllText(Path.Combine(folder, "manifest.json")), ZukSetup.Json)!;
            return new { folder, library = m.Library.Count, projects = m.Projects.Count, menus = m.PostMigration.Count, jobs = m.ScriptJobs.Count, exportedUtc = m.ExportedUtc, first = m.Library.FirstOrDefault()?.FileName, last = m.Library.LastOrDefault()?.FileName };
        }
        catch { return new { folder, library = 0, projects = 0, menus = 0, jobs = 0, exportedUtc = (DateTime?)null, first = (string?)null, last = (string?)null }; }
    }

    /// <summary>What to load after the restart: a bundle folder on this machine (found, or an uploaded zip) or another database.</summary>
    private static (HostSettings.ImportRequest? Import, string? Error) Pending(ScriptsBody? sc, HostSettingsStore store)
    {
        switch (sc?.Kind)
        {
            case null or "" or "none": return (null, null);
            case "folder":
                if (string.IsNullOrWhiteSpace(sc.Folder) || !File.Exists(Path.Combine(sc.Folder, "manifest.json"))) return (null, "The scripts folder has no manifest.json.");
                return (new HostSettings.ImportRequest { Kind = "folder", Folder = Path.GetFullPath(sc.Folder) }, null);
            case "vishai":
                if (sc.Source is null) return (null, "Enter the database to load the scripts from.");
                var schema = string.IsNullOrWhiteSpace(sc.SourceSchema) ? "rpt" : sc.SourceSchema.Trim();
                try { ZukMigrations.CheckSchema(schema); } catch (InvalidOperationException ex) { return (null, ex.Message); }
                var (b, err) = HostSettingsStore.Build(sc.Source.ToSettings(), sc.Source.Password, sc.Source.Database);
                if (b is null) return (null, "Scripts source: " + err);
                return (new HostSettings.ImportRequest { Kind = "vishai", SourceProtected = store.Protect(b.ConnectionString), SourceSchema = schema }, null);
            default: return (null, "Unknown scripts source.");
        }
    }

    // ================================================================== Configuration page (administrators)

    public static void MapConfiguration(WebApplication app)
    {
        var api = app.MapGroup("/api/host").RequireAuthorization("Admin");
        api.AddEndpointFilter(async (ctx, next) =>
        {
            if (!HttpMethods.IsGet(ctx.HttpContext.Request.Method) && !ctx.HttpContext.Request.Headers.ContainsKey(ZukSql.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (Exception ex) when (ex is InvalidOperationException or SqlException or IOException or MailKit.Net.Smtp.SmtpCommandException or MailKit.ServiceNotConnectedException or System.Net.Sockets.SocketException or MailKit.Security.AuthenticationException)
            { return Results.BadRequest(new { error = ZukSql.FriendlyError(ex) }); }
        });

        api.MapGet("/config", async (HostSettingsStore store, IConfiguration cfg, IOptions<ZukOptions> kit, IWebHostEnvironment env, ImportRunner runner, ZukDbContext db, CancellationToken ct) =>
        {
            var s = store.Load(); var o = kit.Value;
            var current = new SqlConnectionStringBuilder(o.ConnectionString);
            var fromFile = s.Database is not null && string.Equals(store.ConnectionString(s), o.ConnectionString, StringComparison.Ordinal);
            return Results.Ok(new
            {
                database = new
                {
                    server = current.DataSource, database = current.InitialCatalog, schema = o.Schema, fromFile,
                    auth = fromFile ? s.Database!.Auth : null, user = fromFile ? s.Database!.User : (string.IsNullOrEmpty(current.UserID) ? null : current.UserID),
                    encrypt = fromFile ? s.Database!.Encrypt : current.Encrypt != SqlConnectionEncryptOption.Optional, trustServerCertificate = current.TrustServerCertificate,
                },
                general = new { productName = o.ProductName, publicBaseUrl = o.PublicBaseUrl, hangfireWorkers = o.HangfireWorkers },
                smtp = new { host = o.Smtp.Host, port = o.Smtp.Port, security = o.Smtp.Security, userName = o.Smtp.UserName, from = o.Smtp.From, hasPassword = !string.IsNullOrEmpty(o.Smtp.Password) },
                bundles = SetupDb.FindBundles(env.ContentRootPath, cfg).Select(Describe),
                import = runner.Current,
                activeRuns = await SetupDb.ActiveRunsAsync(db, ct),
                settingsFile = store.FilePath, underIis = HostRestart.UnderIis, configuredUtc = s.ConfiguredUtc,
            });
        });

        api.MapPost("/config/database/test", async (DbBody b, HostSettingsStore store, IOptions<ZukOptions> kit, CancellationToken ct) =>
            Results.Ok(await SetupDb.TestAsync(KeepPassword(b, store), PasswordOrKept(b, store), kit.Value.Schema, ct)));

        api.MapPut("/config/database", async (ChangeDbBody b, HostSettingsStore store, IOptions<ZukOptions> kit, HostDbContext users, ZukDbContext db, IHostApplicationLifetime life, ILoggerFactory lf, HttpContext http, CancellationToken ct) =>
        {
            if (b.Db is null) return Results.BadRequest(new { error = "Enter the database server." });
            if (await SetupDb.ActiveRunsAsync(db, ct) is > 0 and var n) return Results.BadRequest(new { error = $"{n} run(s) are queued or running. Change the database when they have finished." });
            var d = KeepPassword(b.Db, store); var pw = PasswordOrKept(b.Db, store); var schema = kit.Value.Schema;
            var test = await SetupDb.TestAsync(d, pw, schema, ct);
            if (!test.Ok) return Results.BadRequest(new { error = test.Error });
            if (!test.DatabaseExists && b.CreateDatabase == false) return Results.BadRequest(new { error = $"The database {d.Database} does not exist. Tick \"Create the database\"." });
            await SetupDb.EnsureDatabaseAsync(d, pw, ct);
            var (target, _) = HostSettingsStore.Build(d, pw, d.Database);
            await ZukMigrations.ApplyAsync(target!.ConnectionString, schema, lf.CreateLogger("Setup"), ct);
            await HostUserService.EnsureTableAsync(target.ConnectionString, schema, ct);
            // the accounts come along when the new database has none, so nobody is locked out
            await using (var to = new HostDbContext(new DbContextOptionsBuilder<HostDbContext>().UseSqlServer(target.ConnectionString).Options, Options.Create(new ZukOptions { Schema = schema })))
                if (!await to.Users.AnyAsync(ct))
                {
                    foreach (var u in await users.Users.AsNoTracking().ToListAsync(ct)) { u.Id = 0; to.Users.Add(u); }
                    await to.SaveChangesAsync(ct);
                }
            var s = store.Load(); d.PasswordProtected = store.Protect(pw); s.Database = d; s.ConfiguredUtc = DateTime.UtcNow; s.ConfiguredBy = http.User.Identity?.Name;
            store.Save(s);
            await Audit(http, "HostDatabaseChanged", $"{d.Server} / {d.Database}");
            HostRestart.Request(life);
            return Results.Ok(new { ok = true, restarting = true, underIis = HostRestart.UnderIis });
        });

        api.MapPut("/config/general", async (GeneralBody b, HostSettingsStore store, IHostApplicationLifetime life, HttpContext http) =>
        {
            if (b.PublicBaseUrl is { Length: > 0 } u && !(Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.IsLoopback))) return Results.BadRequest(new { error = "The public address must be an https URL." });
            if (b.HangfireWorkers is < 1 or > 50) return Results.BadRequest(new { error = "Background workers: 1 to 50." });
            var s = store.Load();
            s.ProductName = string.IsNullOrWhiteSpace(b.ProductName) ? null : b.ProductName.Trim()[..Math.Min(b.ProductName.Trim().Length, 60)];
            s.PublicBaseUrl = string.IsNullOrWhiteSpace(b.PublicBaseUrl) ? null : b.PublicBaseUrl.Trim(); s.HangfireWorkers = b.HangfireWorkers;
            store.Save(s);
            await Audit(http, "HostGeneralChanged", $"name {s.ProductName}, address {s.PublicBaseUrl}, workers {s.HangfireWorkers}");
            HostRestart.Request(life);
            return Results.Ok(new { ok = true, restarting = true, underIis = HostRestart.UnderIis });
        });

        api.MapPut("/config/smtp", async (SmtpBody b, HostSettingsStore store, IHostApplicationLifetime life, HttpContext http) =>
        {
            var s = store.Load();
            s.Smtp = Smtp(b, s.Smtp, store);
            store.Save(s);
            await Audit(http, "HostSmtpChanged", string.IsNullOrWhiteSpace(s.Smtp.Host) ? "e-mail off" : $"{s.Smtp.Host}:{s.Smtp.Port} {s.Smtp.Security}");
            HostRestart.Request(life);
            return Results.Ok(new { ok = true, restarting = true, underIis = HostRestart.UnderIis });
        });

        api.MapPost("/config/smtp/test", async (SmtpBody b, HostSettingsStore store, IOptions<ZukOptions> kit, ILogger<EmailSender> log, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(b.TestTo) || !b.TestTo.Contains('@')) return Results.BadRequest(new { error = "Enter the address to send the test to." });
            var smtp = Smtp(b, store.Load().Smtp, store);
            if (string.IsNullOrWhiteSpace(smtp.Host)) return Results.BadRequest(new { error = "Enter the SMTP server." });
            var o = new ZukOptions { Smtp = new ZukSmtpOptions { Host = smtp.Host, Port = smtp.Port, Security = smtp.Security, UserName = smtp.UserName, Password = store.Unprotect(smtp.PasswordProtected), From = smtp.From } };
            await new EmailSender(Options.Create(o), log).SendAsync(new[] { b.TestTo.Trim() }, Array.Empty<string>(), $"[{kit.Value.ProductName}] Test e-mail", "<p>The e-mail settings work.</p>", Array.Empty<EmailAttachment>(), ct);
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/import", (ImportRunner runner) => Results.Ok(runner.Current));

        api.MapPost("/import", (ScriptsBody b, ImportRunner runner, HostSettingsStore store, HttpContext http) =>
        {
            var (p, err) = Pending(b, store);
            if (err is not null || p is null) return Results.BadRequest(new { error = err ?? "Choose where the scripts come from." });
            var user = http.User.Identity?.Name ?? "admin";
            var started = p.Kind == "vishai"
                ? runner.Start("database", ct => runner.ExportFromDatabaseAsync(store.Unprotect(p.SourceProtected)!, p.SourceSchema ?? "rpt", ct), user)
                : runner.Start("bundle " + p.Folder, _ => Task.FromResult(p.Folder!), user);
            return started ? Results.Ok(runner.Current) : Results.BadRequest(new { error = "A script import is already running." });
        });

        api.MapPost("/import/upload", async (HttpRequest req, HostSettingsStore store, CancellationToken ct) =>
        {
            var into = Path.Combine(store.Dir, "import", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-upload");
            await using var buf = new MemoryStream(); await req.Body.CopyToAsync(buf, ct); buf.Position = 0;
            return Results.Ok(Describe(SetupDb.ExtractBundle(buf, into)));
        });

        api.MapPost("/restart", async (IHostApplicationLifetime life, ZukDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (await SetupDb.ActiveRunsAsync(db, ct) is > 0 and var n) return Results.BadRequest(new { error = $"{n} run(s) are queued or running. Restart when they have finished." });
            await Audit(http, "HostRestarted", "from the Configuration page");
            HostRestart.Request(life);
            return Results.Ok(new { ok = true, restarting = true, underIis = HostRestart.UnderIis });
        });
    }

    private static HostSettings.SmtpSettings Smtp(SmtpBody b, HostSettings.SmtpSettings old, HostSettingsStore store) => new()
    {
        Host = string.IsNullOrWhiteSpace(b.Host) ? null : b.Host.Trim(), Port = b.Port is > 0 and < 65536 ? b.Port.Value : 587,
        Security = b.Security is "StartTls" or "SslOnConnect" or "None" ? b.Security : "Auto", UserName = string.IsNullOrWhiteSpace(b.UserName) ? null : b.UserName.Trim(),
        PasswordProtected = string.IsNullOrEmpty(b.Password) ? old.PasswordProtected : store.Protect(b.Password), From = string.IsNullOrWhiteSpace(b.From) ? null : b.From.Trim()
    };

    /// <summary>On the Configuration page an empty password keeps the saved one (same server and login).</summary>
    private static HostSettings.DbSettings KeepPassword(DbBody b, HostSettingsStore store) => b.ToSettings();
    private static string? PasswordOrKept(DbBody b, HostSettingsStore store)
    {
        if (!string.IsNullOrEmpty(b.Password)) return b.Password;
        var d = store.Load().Database;
        return d is not null && string.Equals(d.Server, b.Server?.Trim(), StringComparison.OrdinalIgnoreCase) && string.Equals(d.User, b.User?.Trim(), StringComparison.OrdinalIgnoreCase) ? store.Unprotect(d.PasswordProtected) : null;
    }

    private static Task Audit(HttpContext http, string action, string detail) =>
        http.RequestServices.GetRequiredService<ZukAuditor>().WriteAsync(http.User.Identity?.Name, null, null, action, null, true, 0, detail);
}
