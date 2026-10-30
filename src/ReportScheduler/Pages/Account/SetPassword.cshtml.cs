using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Pages;

/// <summary>Where an invitation or reset link lands. Anonymous by design: the single-use token is the credential.</summary>
public class SetPasswordModel : PageModel
{
    private readonly AccountLinks _links;
    public SetPasswordModel(AccountLinks links) => _links = links;

    public bool Valid { get; private set; }
    public bool Done { get; private set; }
    public bool IsInvite { get; private set; }
    public string UserName { get; private set; } = "";
    public string Token { get; private set; } = "";
    public string? Error { get; private set; }

    public async Task OnGetAsync(string? token) => await LoadAsync(token);

    public async Task<IActionResult> OnPostAsync(string? token, string? newPassword, string? confirm)
    {
        await LoadAsync(token);
        if (!Valid) return Page();
        if (newPassword != confirm) { Error = "The two passwords do not match."; return Page(); }
        Error = await _links.CompleteAsync(token, newPassword, HttpContext.RequestAborted);
        if (Error is null) { Done = true; Valid = false; }
        return Page();
    }

    private async Task LoadAsync(string? token)
    {
        Token = token ?? "";
        var f = await _links.FindAsync(token, HttpContext.RequestAborted);
        if (f is null) return;
        Valid = true; UserName = f.Value.User.UserName; IsInvite = f.Value.Token.Purpose == "invite";
    }
}
