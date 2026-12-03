using Hangfire;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Znode.UpgradeKit.Host.Setup;
using Znode.UpgradeKit.Host.Users;
using Znode.UpgradeKit.Integration;

// The application runs in a loop: the Setup and Configuration pages save settings and ask for a restart, which rebuilds it in the same process.
// Without a database it starts in setup mode (only the Setup page); with one it is the normal application.
do
{
    HostRestart.Requested = false;
    var builder = WebApplication.CreateBuilder(args);
    var store = new HostSettingsStore(builder.Environment.ContentRootPath);
    var saved = store.Load();
    builder.Configuration.AddInMemoryCollection(store.ConfigurationFor(saved, builder.Configuration));
    builder.Services.AddSingleton(store);
    var kit = builder.Configuration.GetSection(ZukOptions.Section).Get<ZukOptions>() ?? new ZukOptions();
    var cs = kit.ConnectionString is { Length: > 0 } c ? c : builder.Configuration.GetConnectionString("ZnodeUpgradeKit");

    // ---- command line: user add|reset-password, setup export|import
    if (args.Length >= 2 && args[0] is "user" or "setup")
    {
        if (string.IsNullOrWhiteSpace(cs)) { Console.Error.WriteLine("No database is configured yet: start the application once and finish the Setup page, or set ConnectionStrings__ZnodeUpgradeKit."); return 2; }
        HostWeb.AddNormal(builder, cs, store);
        return args[0] == "user" ? await HostCli.RunAsync(args, builder, cs, kit.Schema) : await HostCli.SetupAsync(args, builder, cs, kit.Schema);
    }

    WebApplication app;
    if (string.IsNullOrWhiteSpace(cs))
    {
        HostWeb.AddCommon(builder);
        builder.Services.Configure<ZukOptions>(builder.Configuration.GetSection(ZukOptions.Section));
        builder.Services.AddRazorPages();
        app = builder.Build();
        HostWeb.UseCommon(app, builder);
        SetupApi.MapSetupMode(app, store);
        var token = store.SetupToken();
        app.Logger.LogWarning("No database is configured. Open /Setup in the browser to set the application up (from another machine the setup token is {Token}, also in App_Data/setup-token.txt).", token);
    }
    else
    {
        HostWeb.AddNormal(builder, cs, store);
        app = builder.Build();
        await HostUserService.EnsureTableAsync(cs, kit.Schema);
        HostWeb.UseCommon(app, builder);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/", (HttpContext ctx) => Results.Redirect(ctx.Request.PathBase + "/ZnodeUpgrade"));
        app.MapGet("/api/host/mode", () => Results.Ok(new { mode = "ready" })).AllowAnonymous();
        app.MapHangfireDashboard("/hangfire", new DashboardOptions { Authorization = new[] { new AdminDashboardFilter() }, DisplayStorageConnectionString = false, AppPath = "/ZnodeUpgrade" });
        app.MapRazorPages();
        app.MapZnodeUpgradeKit();
        SetupApi.MapConfiguration(app);
        store.ClearSetupToken();
        if (!await app.Services.CreateScope().ServiceProvider.GetRequiredService<HostDbContext>().Users.AnyAsync())
            app.Logger.LogWarning("No account exists yet. Create the first administrator: dotnet Znode.UpgradeKit.Host.dll user add --name admin --role Admin");
    }
    await app.RunAsync();
    await app.DisposeAsync();
}
while (HostRestart.Requested);
return 0;

/// <summary>Service and pipeline setup shared by setup mode and the normal application.</summary>
internal static class HostWeb
{
    public static void AddCommon(WebApplicationBuilder builder)
    {
        builder.Services.AddAntiforgery(o => { o.Cookie.Name = "zuk.af"; o.Cookie.SameSite = SameSiteMode.Strict; o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always; });
        builder.Services.AddHsts(o => { o.MaxAge = TimeSpan.FromDays(365); o.IncludeSubDomains = true; });
        // scripts, styles and API JSON are compressed; pages are not (they carry the anti-forgery token: BREACH)
        builder.Services.AddResponseCompression(o => { o.EnableForHttps = true; o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>(); o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>(); });
        builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
        builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
        // setup uploads a setup zip (the scripts are about 40 MB compressed)
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 300L * 1024 * 1024);
        if (builder.Configuration.GetValue<bool>("Hosting:BehindProxy"))
            builder.Services.Configure<ForwardedHeadersOptions>(o => { o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto; o.KnownProxies.Clear(); });
    }

    public static void AddNormal(WebApplicationBuilder builder, string cs, HostSettingsStore store)
    {
        AddCommon(builder);
        // ---- the kit: services, database, Hangfire, pages. The standalone host keeps the Data Protection keys in the kit's database.
        builder.Services.AddZnodeUpgradeKit(builder.Configuration, o =>
        {
            o.PersistDataProtectionKeys = true;
            o.SignOutPath = "~/Account/Logout";
            o.ExtraNav.Add(new ZukNavLink { Title = "👥 Users", Url = "~/Account/Admin/Users", AdminOnly = true });
            o.ExtraNav.Add(new ZukNavLink { Title = "⚙️ Configuration", Url = "~/Account/Admin/Configuration", AdminOnly = true });
            o.ExtraNav.Add(new ZukNavLink { Title = "🛠️ Background jobs", Url = "~/hangfire", AdminOnly = true });
        });
        builder.Services.AddSingleton<IZukUserDirectory, HostUserDirectory>();
        var kit = builder.Configuration.GetSection(ZukOptions.Section).Get<ZukOptions>() ?? new ZukOptions();
        builder.Services.AddDbContext<HostDbContext>(o => o.UseSqlServer(cs, s => s.EnableRetryOnFailure()));
        builder.Services.AddScoped<HostUserService>();
        builder.Services.AddSingleton<ImportRunner>();
        builder.Services.AddHostedService<PendingImportStarter>();   // after the kit's startup work (migrations)
        builder.Services.AddDataProtection().SetApplicationName("Znode.UpgradeKit");
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.LoginPath = "/Account/Login"; o.LogoutPath = "/Account/Logout"; o.AccessDeniedPath = "/Account/Login";
            o.Cookie.Name = "zuk.auth"; o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            o.ExpireTimeSpan = TimeSpan.FromHours(8); o.SlidingExpiration = true;
            o.Events.OnRedirectToLogin = ctx => { if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = 401; else ctx.Response.Redirect(ctx.RedirectUri); return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = ctx => { if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = 403; else ctx.Response.Redirect(ctx.RedirectUri); return Task.CompletedTask; };
            // A disabled, demoted or re-passworded account loses its session within 30 seconds.
            o.Events.OnValidatePrincipal = async ctx =>
            {
                var checkedAt = ctx.Properties.Items.TryGetValue("checked", out var v) && long.TryParse(v, out var t) ? t : 0;
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (now - checkedAt < 30) return;
                var ok = ctx.Principal is not null && await ctx.HttpContext.RequestServices.GetRequiredService<HostUserService>().StillValidAsync(ctx.Principal, ctx.HttpContext.RequestAborted);
                if (!ok) { ctx.RejectPrincipal(); await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme); return; }
                ctx.Properties.Items["checked"] = now.ToString(); ctx.ShouldRenew = true;
            };
        });
        builder.Services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("Admin")));
        builder.Services.AddRazorPages(o => { o.Conventions.AuthorizeFolder("/Account/Admin", "Admin"); o.Conventions.AllowAnonymousToPage("/Account/Login"); o.Conventions.AllowAnonymousToPage("/Setup/Index"); });
    }

    public static void UseCommon(WebApplication app, WebApplicationBuilder builder)
    {
        if (builder.Configuration.GetValue<bool>("Hosting:BehindProxy")) app.UseForwardedHeaders();
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Account/Error");
            app.UseHsts();
            if (builder.Configuration.GetValue("Hosting:RequireHttps", true)) app.UseHttpsRedirection();
        }
        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff"; h["X-Frame-Options"] = "DENY"; h["Referrer-Policy"] = "same-origin";
            h["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
            await next();
        });
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/_content") || ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/hangfire/js") || ctx.Request.Path.StartsWithSegments("/hangfire/css"), b => b.UseResponseCompression());
        // a URL with ?v= (asp-append-version) changes with the file: kept a year; anything else is revalidated
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = c.Context.Request.Query.ContainsKey("v") ? "public, max-age=31536000, immutable" : "no-cache" });
        app.UseRouting();
        app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous();
    }
}

/// <summary>The Hangfire dashboard is for administrators only.</summary>
internal sealed class AdminDashboardFilter : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context) => context.GetHttpContext().User is { Identity.IsAuthenticated: true } u && u.IsInRole("Admin");
}

/// <summary>Account maintenance from the command line (the first administrator, a forgotten password).</summary>
internal static class HostCli
{
    /// <summary>Setup bundle: export the script library, projects and Post Migration menus to a folder, or import such a folder.</summary>
    public static async Task<int> SetupAsync(string[] args, WebApplicationBuilder builder, string cs, string schema)
    {
        string? Arg(string n) { var i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var folder = args[1] == "export" ? Arg("--out") : Arg("--folder");
        if (folder is null || args[1] is not ("export" or "import"))
        {
            Console.Error.WriteLine("Usage: setup export --out <new folder>  |  setup import --folder <bundle folder> [--no-projects] [--no-menus] [--user <name>]");
            return 2;
        }
        folder = Path.GetFullPath(folder);
        using var app = builder.Build();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Setup");
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Znode.UpgradeKit.Data.ZukDbContext>();
        try
        {
            if (args[1] == "export")
            {
                var m = await ZukSetup.ExportAsync(db, folder, $"{db.Database.GetDbConnection().DataSource} / {db.Database.GetDbConnection().Database} (schema {schema})", CancellationToken.None);
                Console.WriteLine($"Exported to {folder}: {m.Library.Count} library file(s), {m.Projects.Count} project(s), {m.PostMigration.Count} Post Migration menu(s), {m.ScriptJobs.Count} script job(s) for reference.");
                return 0;
            }
            await Znode.UpgradeKit.Data.ZukMigrations.ApplyAsync(cs, schema, log);
            var r = await ZukSetup.ImportAsync(scope.ServiceProvider, folder, Arg("--user") ?? "setup", !args.Contains("--no-projects"), !args.Contains("--no-menus"), CancellationToken.None);
            foreach (var l in r.Lines) Console.WriteLine(l);
            Console.WriteLine(r.Errors == 0 ? "Done." : $"Done with {r.Errors} problem(s) (listed above).");
            return r.Errors == 0 ? 0 : 1;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.SqlClient.SqlException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    public static async Task<int> RunAsync(string[] args, WebApplicationBuilder builder, string cs, string schema)
    {
        string? Arg(string n) { var i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var name = Arg("--name");
        if (name is null) { Console.Error.WriteLine("Usage: user add --name <name> [--role Admin|User] [--perm view.znode,znode.run] [--email x@y]  |  user reset-password --name <name>"); return 2; }
        await HostUserService.EnsureTableAsync(cs, schema);
        var password = Environment.GetEnvironmentVariable("ZUK_PASSWORD");
        if (string.IsNullOrEmpty(password)) { Console.Write("Password (10+ characters, a letter and a digit): "); password = ReadHidden(); }
        using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<HostUserService>();
        var error = args[1] switch
        {
            "add" => await users.CreateAsync(name, password, Arg("--role") ?? "User", (Arg("--perm") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries), Arg("--email"), CancellationToken.None),
            "reset-password" => await users.SetPasswordAsync(name, password, CancellationToken.None),
            _ => "Unknown command (add, reset-password)."
        };
        Console.WriteLine(error ?? "Done.");
        return error is null ? 0 : 1;
    }

    private static string ReadHidden()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var s = new System.Text.StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(true);
            if (k.Key == ConsoleKey.Enter) { Console.WriteLine(); return s.ToString(); }
            if (k.Key == ConsoleKey.Backspace) { if (s.Length > 0) s.Length--; continue; }
            s.Append(k.KeyChar);
        }
    }
}
