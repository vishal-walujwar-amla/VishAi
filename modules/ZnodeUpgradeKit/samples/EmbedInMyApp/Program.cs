using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Znode.UpgradeKit.Integration;

var builder = WebApplication.CreateBuilder(args);

// ---- what the application already has: its own sign-in (here a cookie) and its own Razor Pages
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o => o.LoginPath = "/dev-login");
builder.Services.AddAuthorization();
builder.Services.AddRazorPages();

// ---- 1. add the kit (its database, Hangfire, pages). Rights come from the application's own role and "perm" claims.
builder.Services.AddZnodeUpgradeKit(builder.Configuration, o => o.AdminRole = "Administrator");

var app = builder.Build();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

// a stand-in for the application's real sign-in: DEVELOPMENT ONLY
if (app.Environment.IsDevelopment())
    app.MapGet("/dev-login", async (HttpContext ctx, string? returnUrl) =>
    {
        var id = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "dev@example.com"), new Claim(ClaimTypes.Role, "Administrator") }, CookieAuthenticationDefaults.AuthenticationScheme);
        await ctx.SignInAsync(new ClaimsPrincipal(id));
        return Results.LocalRedirect(returnUrl is { Length: > 1 } r && r[0] == '/' && r[1] != '/' ? r : "/ZnodeUpgrade");
    });

// ---- 2. the kit's pages are Razor Pages (area "ZnodeUpgrade"); 3. its JSON APIs
app.MapRazorPages();
app.MapZnodeUpgradeKit();
app.MapGet("/", () => Results.Redirect("/ZnodeUpgrade"));
app.Run();
