using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Znode.UpgradeKit.Host.Users;

namespace Znode.UpgradeKit.Host.Pages.Account;

public sealed class LoginModel : PageModel
{
    private readonly HostUserService _users;
    public LoginModel(HostUserService users) => _users = users;

    [BindProperty] public string? UserName { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    [BindProperty(SupportsGet = true)] public bool Expired { get; set; }
    public string? Error { get; private set; }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var (u, error) = await _users.SignInAsync(UserName, Password, ct);
        if (u is null) { Error = error; Password = null; return Page(); }
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, HostUserService.Principal(u, CookieAuthenticationDefaults.AuthenticationScheme));
        return LocalRedirect(SafeReturn(ReturnUrl));
    }

    /// <summary>Only a plain local path of this application; never another host, "//", "/\", or the sign-in pages.</summary>
    public static string SafeReturn(string? r) =>
        r is { Length: > 1 } && r[0] == '/' && r[1] != '/' && r[1] != '\\' &&!r.Contains("..") && !r.Contains('%') && !r.StartsWith("/Account/", StringComparison.OrdinalIgnoreCase) && !r.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
            ? r : "/ZnodeUpgrade";
}
