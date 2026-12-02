using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Znode.UpgradeKit.Host.Users;
using Znode.UpgradeKit.Integration;

namespace Znode.UpgradeKit.Host.Pages.Account.Admin;

/// <summary>Accounts of the standalone host (administrators only, enforced by the folder convention in Program.cs).</summary>
public sealed class UsersModel : PageModel
{
    private readonly HostUserService _users; private readonly ZukAuditor _audit;
    public UsersModel(HostUserService users, ZukAuditor audit) { _users = users; _audit = audit; }

    public List<HostUser> List { get; private set; } = new();
    public string? Message { get; private set; }
    public bool Ok { get; private set; }

    public async Task OnGetAsync(CancellationToken ct) => List = await _users.ListAsync(ct);

    public async Task<IActionResult> OnPostCreateAsync(string? name, string? newPassword, string? role, string[]? perms, string? email, CancellationToken ct) =>
        await Done(await _users.CreateAsync(name, newPassword, role, perms, email, ct), $"User {name} added.", "UserAdded", ct);

    public async Task<IActionResult> OnPostUpdateAsync(int id, string? role, string[]? perms, string? email, bool enabled, CancellationToken ct) =>
        await Done(await _users.UpdateAsync(id, role, perms, email, enabled, ct), "Saved.", "UserChanged", ct, $"user #{id}: role {role}, permissions {HostUserService.CleanPermissions(perms)}, enabled {enabled}");

    public async Task<IActionResult> OnPostPasswordAsync(string name, string? newPassword, CancellationToken ct) =>
        await Done(await _users.SetPasswordAsync(name, newPassword, ct), $"Password of {name} changed.", "UserPassword", ct, name);

    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct) =>
        await Done(await _users.DeleteAsync(id, ct), "User deleted.", "UserDeleted", ct, $"user #{id}");

    private async Task<IActionResult> Done(string? error, string ok, string action, CancellationToken ct, string? detail = null)
    {
        Ok = error is null; Message = error ?? ok;
        await _audit.WriteAsync(User.Identity?.Name, null, null, action, null, Ok, 0, detail ?? ok);
        List = await _users.ListAsync(ct);
        return Page();
    }
}
