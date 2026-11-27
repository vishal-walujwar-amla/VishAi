using System.Security.Claims;
using ReportScheduler.Pages;

namespace ReportScheduler.Services.Users;

/// <summary>
/// Where sign-in sends someone. After a session ended, people go back to the page they were on (session.js and the cookie redirect pass it
/// as ReturnUrl). Only a plain path on this site that the account may open is accepted; anything else (another host, //host, /\host, a scheme,
/// control characters, the sign-in pages themselves, the API, a page the role cannot open) falls back to the Dashboard, so a crafted link
/// can never send someone off-site or to an error page.
/// </summary>
public static class LoginReturn
{
    public const string Default = "/Dashboard";
    private static readonly string[] Never = { "/Login", "/Logout", "/Index", "/Error", "/AccessDenied", "/Account/SetPassword", "/Account/Forgot", "/api", "/_local", "/hangfire", "/healthz" };

    public static string Pick(string? returnUrl, ClaimsPrincipal? user)
    {
        var u = returnUrl?.Trim();
        if (string.IsNullOrEmpty(u) || u.Length > 1000 || u[0] != '/') return Default;
        if (u.Length > 1 && (u[1] == '/' || u[1] == '\\')) return Default;           // //host and /\host are other sites
        if (u.Any(c => c == '\\' || char.IsControl(c) || char.IsWhiteSpace(c))) return Default;
        var cut = u.IndexOfAny(new[] { '?', '#' });
        var path = cut < 0 ? u : u[..cut];
        if (path.Contains(':') || path.Contains("..") || path.Contains('%')) return Default;   // no encoded tricks in the path itself
        if (path == "/") return Default;
        foreach (var n in Never)
            if (path.Equals(n, StringComparison.OrdinalIgnoreCase) || path.StartsWith(n + "/", StringComparison.OrdinalIgnoreCase)) return Default;
        if (!NavCatalog.CanCall(user, "GET", path)) return Default;
        if (user?.IsInRole(Roles.Admin) != true && path.StartsWith("/Admin", StringComparison.OrdinalIgnoreCase)) return Default;
        return u;
    }
}
