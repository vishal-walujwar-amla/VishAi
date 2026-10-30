using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Pages.Admin;

public class UsersModel : PageModel
{
    private readonly UserService _users;
    private readonly AccountLinks _links;
    private readonly AppDbContext _db;
    public UsersModel(UserService users, AccountLinks links, AppDbContext db) { _users = users; _links = links; _db = db; }

    public List<string> CustomRoles { get; private set; } = new();

    public List<AppUser> Users { get; private set; } = new();

    public async Task OnGetAsync()
    {
        Users = await _users.ListAsync(HttpContext.RequestAborted);
        CustomRoles = await _db.AppRoles.AsNoTracking().OrderBy(r => r.Name).Select(r => r.Name).ToListAsync(HttpContext.RequestAborted);
    }

    public async Task<IActionResult> OnPostCreateAsync(string? userName, string? displayName, string? email, string? role, string? password)
    {
        var (user, error) = await _users.CreateAsync(User.Identity?.Name, userName, displayName, email, role, password, HttpContext.RequestAborted);
        if (error is not null) { TempData["Err"] = error; return RedirectToPage(); }
        if (string.IsNullOrEmpty(password))
            await ReportLinkAsync(user!, "invite", $"Created {user!.Role} account '{user.UserName}'.");
        else TempData["Ok"] = $"Created {user!.Role} account '{user.UserName}' with the password you typed.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostUpdateAsync(int id, string? displayName, string? email, string? role, bool isActive)
    {
        var error = await _users.UpdateAsync(id, displayName, email, role, isActive, HttpContext.RequestAborted);
        if (error is null) TempData["Ok"] = "Account updated. A role or status change applies within about 30 seconds.";
        else TempData["Err"] = error;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostResetAsync(int id, string? newPassword)
    {
        var error = await _users.ResetPasswordAsync(id, newPassword, HttpContext.RequestAborted);
        if (error is null) TempData["Ok"] = "Password reset. Tell the user the new password in person; they can change it under My account.";
        else TempData["Err"] = error;
        return RedirectToPage();
    }

    /// <summary>Sends a password-reset link by e-mail (a new link cancels older ones).</summary>
    public async Task<IActionResult> OnPostSendLinkAsync(int id, string? kind)
    {
        var u = await _db.AppUsers.FirstOrDefaultAsync(x => x.Id == id, HttpContext.RequestAborted);
        if (u is null) TempData["Err"] = "User not found.";
        else if (!u.IsActive) TempData["Err"] = "This account is disabled. Enable it first.";
        else await ReportLinkAsync(u, kind == "invite" ? "invite" : "reset", kind == "invite" ? $"Invitation for '{u.UserName}'." : $"Reset link for '{u.UserName}'.");
        return RedirectToPage();
    }

    private async Task ReportLinkAsync(AppUser u, string purpose, string prefix)
    {
        var (sent, link, err) = await _links.SendAsync(u, purpose, _links.BaseUrl(Request), User.Identity?.Name, HttpContext.RequestAborted);
        if (sent) TempData["Ok"] = $"{prefix} An e-mail with a {(purpose == "invite" ? "3-day" : "1-hour")} single-use link was sent to {u.Email}.";
        else TempData["Err"] = string.IsNullOrEmpty(link) ? $"{prefix} Nothing was sent: {err}" : $"{prefix} The e-mail was NOT sent ({err}). Set up e-mail on the Configure page, or give the person this single-use link yourself: {link}";
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id)
    {
        var error = await _users.DeleteAsync(id, User.Identity?.Name, HttpContext.RequestAborted);
        if (error is null) TempData["Ok"] = "Account deleted.";
        else TempData["Err"] = error;
        return RedirectToPage();
    }
}
