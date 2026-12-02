using Hangfire;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Znode.UpgradeKit.Host.Users;
using Znode.UpgradeKit.Integration;

var builder = WebApplication.CreateBuilder(args);

// ---- the kit: services, database, Hangfire, pages. The standalone host keeps the Data Protection keys in the kit's database.
builder.Services.AddZnodeUpgradeKit(builder.Configuration, o =>
{
    o.PersistDataProtectionKeys = true;
    o.SignOutPath = "~/Account/Logout";
    o.ExtraNav.Add(new ZukNavLink { Title = "👥 Users", Url = "~/Account/Admin/Users", AdminOnly = true });
    o.ExtraNav.Add(new ZukNavLink { Title = "⚙️ Background jobs", Url = "~/hangfire", AdminOnly = true });
});
builder.Services.AddSingleton<IZukUserDirectory, HostUserDirectory>();

var kit = builder.Configuration.GetSection(ZukOptions.Section).Get<ZukOptions>() ?? new ZukOptions();
var cs = kit.ConnectionString is { Length: > 0 } c ? c : builder.Configuration.GetConnectionString("ZnodeUpgradeKit")!;
builder.Services.AddDbContext<HostDbContext>(o => o.UseSqlServer(cs, s => s.EnableRetryOnFailure()));
builder.Services.AddScoped<HostUserService>();

// ---- command line: dotnet Znode.UpgradeKit.Host.dll user add --name admin --role Admin   (password from ZUK_PASSWORD or typed)
if (args.Length >= 2 && args[0] == "user")
    return await HostCli.RunAsync(args, builder, cs, kit.Schema);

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
builder.Services.AddAntiforgery(o => { o.Cookie.Name = "zuk.af"; o.Cookie.SameSite = SameSiteMode.Strict; o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always; });
builder.Services.AddRazorPages(o => { o.Conventions.AuthorizeFolder("/Account/Admin", "Admin"); o.Conventions.AllowAnonymousToPage("/Account/Login"); });
builder.Services.AddHsts(o => { o.MaxAge = TimeSpan.FromDays(365); o.IncludeSubDomains = true; });
if (builder.Configuration.GetValue<bool>("Hosting:BehindProxy"))
    builder.Services.Configure<ForwardedHeadersOptions>(o => { o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto; o.KnownProxies.Clear(); });

var app = builder.Build();

await HostUserService.EnsureTableAsync(cs, kit.Schema);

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
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", (HttpContext ctx) => Results.Redirect(ctx.Request.PathBase + "/ZnodeUpgrade"));
app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous();
app.MapHangfireDashboard("/hangfire", new DashboardOptions { Authorization = new[] { new AdminDashboardFilter() }, DisplayStorageConnectionString = false, AppPath = "/ZnodeUpgrade" });
app.MapRazorPages();
app.MapZnodeUpgradeKit();

if (!await app.Services.CreateScope().ServiceProvider.GetRequiredService<HostDbContext>().Users.AnyAsync())
    app.Logger.LogWarning("No account exists yet. Create the first administrator: dotnet Znode.UpgradeKit.Host.dll user add --name admin --role Admin");

app.Run();
return 0;

/// <summary>The Hangfire dashboard is for administrators only.</summary>
internal sealed class AdminDashboardFilter : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context) => context.GetHttpContext().User is { Identity.IsAuthenticated: true } u && u.IsInRole("Admin");
}

/// <summary>Account maintenance from the command line (the first administrator, a forgotten password).</summary>
internal static class HostCli
{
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
