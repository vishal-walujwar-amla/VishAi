using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ReportScheduler.Services;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Pages;

public class LoginModel : PageModel
{
    private readonly UserService _users;
    private readonly LoginThrottle _throttle;
    public LoginModel(UserService users, LoginThrottle throttle) { _users = users; _throttle = throttle; }

    [BindProperty] public string Username { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    /// <summary>The page to go back to after signing in (checked by <see cref="LoginReturn.Pick"/>).</summary>
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    public string? Error { get; set; }
    public string? Notice { get; set; }

    /// <summary>Someone already signed in goes straight to the dashboard; a session that ended says so.</summary>
    public IActionResult OnGet(string? expired = null, string? signedOut = null)
    {
        // "1" and "true" both count: session.js sends expired=1, which a bool parameter silently read as false (the notice never showed).
        static bool On(string? v) => v is "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        if (User.Identity?.IsAuthenticated == true) return LocalRedirect(LoginReturn.Pick(ReturnUrl, User));   // e.g. another tab already signed in again
        Notice = On(expired) ? "Your session has ended. Sign in again to continue where you left off." : On(signedOut) ? "You have signed out." : null;
        if (On(signedOut)) ReturnUrl = null;   // signing out on purpose starts fresh
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrEmpty(Password))
        {
            Error = "Enter your username and password.";
            return Page();
        }
        var client = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        // Two limits: 5 wrong passwords for one user name from one address, and 25 wrong tries of any kind from one address. Typing a wrong user name
        // therefore never locks out the real administrator, and a guesser cannot just rotate names.
        var perUser = client + "|" + (Username ?? "").Trim().ToLowerInvariant();
        var wait = _throttle.RemainingLockout(perUser) ?? _throttle.RemainingLockout(client);
        if (wait is TimeSpan)
        {
            Error = $"Too many failed attempts. Try again in {Math.Max(1, (int)Math.Ceiling(wait!.Value.TotalMinutes))} minute(s). (On your own PC: run scripts\\Reset-Login.ps1 to clear this at once.)";
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return Page();
        }

        var result = await _users.SignInAsync(Username, Password, HttpContext.RequestAborted);
        if (!result.Ok)
        {
            _throttle.RecordFailure(perUser); _throttle.RecordFailure(client, 25);
            await Task.Delay(500);
            Error = result.Error;
            return Page();
        }
        _throttle.RecordSuccess(perUser); _throttle.RecordSuccess(client);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, result.Principal!);
        // Back to the page the session ended on, when it is a page on this site the account may open; otherwise the Dashboard.
        return LocalRedirect(LoginReturn.Pick(ReturnUrl, result.Principal));
    }
}
