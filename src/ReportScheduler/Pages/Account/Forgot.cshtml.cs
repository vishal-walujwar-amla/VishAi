using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ReportScheduler.Services;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Pages;

public class ForgotModel : PageModel
{
    private readonly AccountLinks _links;
    private readonly LoginThrottle _throttle;
    public ForgotModel(AccountLinks links, LoginThrottle throttle) { _links = links; _throttle = throttle; }

    public bool Sent { get; private set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(string? identifier)
    {
        // The answer is always the same, so this form cannot be used to find out which accounts exist. Requests count against the same per-address throttle as wrong passwords.
        var client = "forgot:" + (HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        if (_throttle.RemainingLockout(client) is null)
        {
            _throttle.RecordFailure(client);
            try { await _links.RequestResetAsync(identifier, _links.BaseUrl(Request), HttpContext.RequestAborted); }
            catch (Exception ex) when (ex is not OperationCanceledException) { HttpContext.RequestServices.GetRequiredService<ILogger<ForgotModel>>().LogWarning(ex, "Could not send a password reset e-mail."); }
        }
        Sent = true;
        return Page();
    }
}
