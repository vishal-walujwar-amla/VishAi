using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Toolkit;

public sealed record ToolkitTabDto(int Id, string Name, string Kind, int Count);
public sealed record ToolkitItemDto(string Id, int TabId, string Category, string Title, string Description, string? Sql, string? Url, string Scope, bool Changes, bool Custom, string? Source);
public sealed record ToolkitSaveBody(int? Id, int TabId, string? Category, string? Title, string? Description, string? Sql, string? Url, string? Scope);
public sealed record ToolkitTabBody(string? Name);
public sealed record ImportRowsBody(string? Source, List<ImportRowDto>? Rows, Dictionary<string, string>? TabNames);
public sealed record ImportRowDto(string? Sheet, string[]? Cells, bool Truncated);
public sealed class ImportOutcome
{
    public int Created { get; set; } public int Updated { get; set; } public int TabsCreated { get; set; }
    public List<SheetStat> Sheets { get; set; } = new(); public List<ImportSkip> Skipped { get; set; } = new(); public int Redactions { get; set; }
}

/// <summary>Tabs and entries of the Query Toolkit library beyond the built-in queries: what an administrator adds by hand or imports from a spreadsheet.</summary>
public sealed class ToolkitStore
{
    private static readonly System.Text.RegularExpressions.Regex NameRule = new(@"^[^<>\u0000-\u001f]{1,60}$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private readonly AppDbContext _db;
    public ToolkitStore(AppDbContext db) { _db = db; }

    public async Task<ToolkitTab> EnsureLibraryTabAsync(CancellationToken ct)
    {
        var lib = await _db.ToolkitTabs.FirstOrDefaultAsync(t => t.Kind == "library", ct);
        if (lib is not null) return lib;
        _db.ToolkitTabs.Add(lib = new ToolkitTab { Name = "Query library", Kind = "library", Sort = 0 });
        await _db.SaveChangesAsync(ct);
        return lib;
    }

    public async Task<List<ToolkitTabDto>> TabsAsync(CancellationToken ct)
    {
        var lib = await EnsureLibraryTabAsync(ct);
        var counts = await _db.ToolkitQueries.AsNoTracking().GroupBy(q => q.TabId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var tabs = await _db.ToolkitTabs.AsNoTracking().OrderBy(t => t.Kind == "library" ? 0 : 1).ThenBy(t => t.Sort).ThenBy(t => t.Id).ToListAsync(ct);
        return tabs.Select(t => new ToolkitTabDto(t.Id, t.Name, t.Kind, counts.GetValueOrDefault(t.Id) + (t.Id == lib.Id ? QueryToolkitCatalog.All.Count : 0))).ToList();
    }

    public static string? ValidName(string? name) => name is not null && NameRule.IsMatch(name.Trim()) && name.Trim().Length > 0 ? name.Trim() : null;

    public async Task<(string? Error, int Id)> CreateTabAsync(string? name, string? user, CancellationToken ct)
    {
        var n = ValidName(name); if (n is null) return ("Give the tab a name (1 to 60 characters, no < or >).", 0);
        if (await _db.ToolkitTabs.AnyAsync(t => t.Name.ToLower() == n.ToLower(), ct)) return ("There is already a tab with that name.", 0);
        if (await _db.ToolkitTabs.CountAsync(ct) >= 40) return ("40 tabs at most.", 0);
        var tab = new ToolkitTab { Name = n, Kind = "custom", Sort = (await _db.ToolkitTabs.MaxAsync(t => (int?)t.Sort, ct) ?? 0) + 1, CreatedBy = user };
        _db.ToolkitTabs.Add(tab); await _db.SaveChangesAsync(ct);
        return (null, tab.Id);
    }

    public async Task<string?> RenameTabAsync(int id, string? name, CancellationToken ct)
    {
        var n = ValidName(name); if (n is null) return "Give the tab a name (1 to 60 characters, no < or >).";
        var tab = await _db.ToolkitTabs.FirstOrDefaultAsync(t => t.Id == id, ct); if (tab is null) return "That tab no longer exists.";
        if (await _db.ToolkitTabs.AnyAsync(t => t.Name.ToLower() == n.ToLower() && t.Id != id, ct)) return "There is already a tab with that name.";
        tab.Name = n; await _db.SaveChangesAsync(ct); return null;
    }

    public async Task<string?> DeleteTabAsync(int id, CancellationToken ct)
    {
        var tab = await _db.ToolkitTabs.FirstOrDefaultAsync(t => t.Id == id, ct); if (tab is null) return "That tab no longer exists.";
        if (tab.Kind == "library") return "The built-in query library tab can be renamed but not removed.";
        _db.ToolkitQueries.RemoveRange(_db.ToolkitQueries.Where(q => q.TabId == id));
        _db.ToolkitTabs.Remove(tab); await _db.SaveChangesAsync(ct); return null;
    }

    public static ToolkitItemDto ToDto(ToolkitQuery q, bool builtIn = false) =>
        new((builtIn ? "" : "c") + q.Id, q.TabId, q.Category, q.Title, q.Description ?? "", q.Sql, q.Url, q.Scope, q.Sql is not null && ConsoleGuard.FindWriteKeyword(q.Sql) is not null, true, q.Source);

    public async Task<List<ToolkitItemDto>> AllAsync(CancellationToken ct)
    {
        var lib = await EnsureLibraryTabAsync(ct);
        var list = QueryToolkitCatalog.All.Select(q => new ToolkitItemDto(q.Id, lib.Id, q.Category, q.Title, q.Description, q.Sql, null, q.Scope, false, false, null)).ToList();
        foreach (var q in await _db.ToolkitQueries.AsNoTracking().OrderBy(q => q.TabId).ThenBy(q => q.Category).ThenBy(q => q.Title).ToListAsync(ct)) list.Add(ToDto(q));
        return list;
    }

    public async Task<(string? Error, int Id)> SaveAsync(ToolkitSaveBody b, string? user, CancellationToken ct)
    {
        var title = (b.Title ?? "").Trim(); var sql = string.IsNullOrWhiteSpace(b.Sql) ? null : b.Sql!.Trim(); var url = string.IsNullOrWhiteSpace(b.Url) ? null : b.Url!.Trim();
        if (title.Length is 0 or > 200) return ("Give it a title (200 characters at most).", 0);
        if (sql is null && url is null) return ("Add the script text, or a link.", 0);
        if (sql is not null && sql.Length > ToolkitImporter.MaxCell) return ("The script is too long (200,000 characters at most).", 0);
        if (url is not null && !ToolkitImporter.IsHttpsUrl(url)) return ("The link must start with https:// (plain http links are not accepted).", 0);
        if ((b.Description ?? "").Length > 1000 || (b.Category ?? "").Length > 80) return ("The description (1000) or category (80) is too long.", 0);
        var scope = b.Scope is "server" or "database" ? b.Scope : "any";
        if (!await _db.ToolkitTabs.AnyAsync(t => t.Id == b.TabId, ct)) return ("Choose a tab.", 0);
        ToolkitQuery q;
        if (b.Id is int id) { q = await _db.ToolkitQueries.FirstOrDefaultAsync(x => x.Id == id, ct) ?? new ToolkitQuery(); if (q.Id == 0) return ("That entry no longer exists.", 0); }
        else _db.ToolkitQueries.Add(q = new ToolkitQuery());
        q.TabId = b.TabId; q.Title = title; q.Sql = sql; q.Url = url; q.Scope = scope; q.Description = string.IsNullOrWhiteSpace(b.Description) ? null : b.Description!.Trim();
        q.Category = string.IsNullOrWhiteSpace(b.Category) ? (url is not null && sql is null ? "Links and documents" : "General") : b.Category!.Trim();
        q.UpdatedUtc = DateTime.UtcNow; q.UpdatedBy = user; q.Source ??= "added by hand";
        await _db.SaveChangesAsync(ct);
        return (null, q.Id);
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken ct)
    {
        var q = await _db.ToolkitQueries.FirstOrDefaultAsync(x => x.Id == id, ct); if (q is null) return false;
        _db.ToolkitQueries.Remove(q); await _db.SaveChangesAsync(ct); return true;
    }

    /// <summary>Stores a plan. An entry with the same title in the same tab is updated (so importing the complete file again replaces an earlier partial one).</summary>
    public async Task<ImportOutcome> ApplyAsync(ImportPlan plan, string source, string? user, CancellationToken ct)
    {
        var outcome = new ImportOutcome { Sheets = plan.Sheets.Values.ToList(), Skipped = plan.Skipped, Redactions = plan.Items.Sum(i => i.Redactions) };
        var lib = await EnsureLibraryTabAsync(ct);
        var tabs = await _db.ToolkitTabs.ToListAsync(ct);
        var sort = (tabs.Max(t => (int?)t.Sort) ?? 0);
        foreach (var group in plan.Items.GroupBy(i => i.Tab, StringComparer.OrdinalIgnoreCase))
        {
            var tab = tabs.FirstOrDefault(t => string.Equals(t.Name, group.Key, StringComparison.OrdinalIgnoreCase));
            if (tab is null)
            {
                if (tabs.Count >= 40) { foreach (var i in group) outcome.Skipped.Add(new ImportSkip(i.Tab, i.Title, "40 tabs at most: could not create the tab " + i.Tab)); continue; }
                _db.ToolkitTabs.Add(tab = new ToolkitTab { Name = group.Key, Kind = "custom", Sort = ++sort, CreatedBy = user }); tabs.Add(tab);
                await _db.SaveChangesAsync(ct); outcome.TabsCreated++;
            }
            var existing = await _db.ToolkitQueries.Where(q => q.TabId == tab.Id).ToListAsync(ct);
            foreach (var i in group)
            {
                var q = existing.FirstOrDefault(x => string.Equals(x.Title, i.Title, StringComparison.OrdinalIgnoreCase));
                if (q is null) { _db.ToolkitQueries.Add(q = new ToolkitQuery { TabId = tab.Id, Title = i.Title }); outcome.Created++; existing.Add(q); } else outcome.Updated++;
                q.Category = i.Category; q.Description = string.IsNullOrWhiteSpace(i.Description) ? null : i.Description; q.Sql = i.Sql; q.Url = i.Url; q.Scope = "any"; q.Source = source.Length > 120 ? source[..120] : source;
                q.UpdatedUtc = DateTime.UtcNow; q.UpdatedBy = user;
            }
            await _db.SaveChangesAsync(ct);
        }
        return outcome;
    }
}
