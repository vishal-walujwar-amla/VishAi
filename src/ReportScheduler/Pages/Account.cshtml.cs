using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Pages;

public class AccountModel : PageModel
{
    private readonly UserService _users;
    public AccountModel(UserService users) => _users = users;

    public string Role => User.FindFirst("kind")?.Value == "custom" ? (User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "Custom role") + " (custom role)"
        : User.IsInRole(Roles.Admin) ? "Administrator" : User.IsInRole(Roles.Operator) ? "DBA Operator" : "Viewer (read-only)";
    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(string? current, string? newPassword, string? confirm)
    {
        if (newPassword != confirm) TempData["Err"] = "The two new passwords do not match.";
        else
        {
            var error = await _users.ChangeOwnPasswordAsync(User.Identity?.Name ?? "", current, newPassword, HttpContext.RequestAborted);
            if (error is null)
            {
                // The new security stamp ends every session, this one included: issue this browser a fresh cookie so only the others are signed out.
                if (await _users.FindAsync(User.Identity?.Name ?? "", HttpContext.RequestAborted) is { } me)
                    await HttpContext.SignInAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme, await _users.PrincipalForAsync(me, HttpContext.RequestAborted));
                TempData["Ok"] = "Password changed. Your other sessions have been signed out.";
            }
            else TempData["Err"] = error;
        }
        return RedirectToPage();
    }
}
