using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Pages.Admin;

public class RolesModel : PageModel
{
    private static readonly Regex NameRule = new(@"^[A-Za-z0-9][A-Za-z0-9 ._-]{1,39}$", RegexOptions.Compiled);
    private readonly AppDbContext _db;
    private readonly UserService _users;
    public RolesModel(AppDbContext db, UserService users) { _db = db; _users = users; }

    public List<AppRole> Roles { get; private set; } = new();
    public Dictionary<string, int> Members { get; private set; } = new();

    public async Task OnGetAsync()
    {
        Roles = await _db.AppRoles.AsNoTracking().OrderBy(r => r.Name).ToListAsync(HttpContext.RequestAborted);
        Members = await _db.AppUsers.AsNoTracking().GroupBy(u => u.Role).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, HttpContext.RequestAborted);
    }

    public async Task<IActionResult> OnPostSaveAsync(int? id, string? name, string? description, string[]? permissions)
    {
        var ct = HttpContext.RequestAborted;
        name = (name ?? "").Trim();
        var perms = Permissions.Clean(permissions);
        if (perms.Length == 0) { TempData["Err"] = "Tick at least one permission, otherwise the role cannot open anything."; return RedirectToPage(); }
        if (id is null)
        {
            if (!NameRule.IsMatch(name)) { TempData["Err"] = "The role name must be 2-40 characters: letters, digits, space and . _ -"; return RedirectToPage(); }
            if (Services.Users.Roles.All.Any(r => r.Equals(name, StringComparison.OrdinalIgnoreCase)) || await _db.AppRoles.AnyAsync(r => r.Name.ToLower() == name.ToLower(), ct))
            { TempData["Err"] = "A role with that name already exists."; return RedirectToPage(); }
            _db.AppRoles.Add(new AppRole { Name = name, Description = Trim(description), Permissions = Permissions.Join(perms), CreatedBy = User.Identity?.Name });
            TempData["Ok"] = $"Role '{name}' created. Assign it to people on the Users page.";
        }
        else
        {
            var r = await _db.AppRoles.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) { TempData["Err"] = "Role not found."; return RedirectToPage(); }
            r.Description = Trim(description); r.Permissions = Permissions.Join(perms);   // the name is not editable: people are linked to it by name
            _users.ForgetRole(r.Name);
            TempData["Ok"] = $"Role '{r.Name}' updated. People with this role get the change within about 30 seconds.";
        }
        await _db.SaveChangesAsync(ct);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id)
    {
        var ct = HttpContext.RequestAborted;
        var r = await _db.AppRoles.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) { TempData["Err"] = "Role not found."; return RedirectToPage(); }
        var n = await _db.AppUsers.CountAsync(u => u.Role == r.Name, ct);
        if (n > 0) { TempData["Err"] = $"{n} account(s) still use '{r.Name}'. Move them to another role first."; return RedirectToPage(); }
        _db.AppRoles.Remove(r); await _db.SaveChangesAsync(ct); _users.ForgetRole(r.Name);
        TempData["Ok"] = $"Role '{r.Name}' deleted.";
        return RedirectToPage();
    }

    private static string? Trim(string? s) { s = s?.Trim(); return string.IsNullOrEmpty(s) ? null : s[..Math.Min(300, s.Length)]; }
}
