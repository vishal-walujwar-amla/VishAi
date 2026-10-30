using System.Text.Json;
using ReportScheduler.Services.Migration;

namespace ReportScheduler.Services.Etl;

public sealed class ColumnMapping
{
    public string? Source { get; set; }
    public string Dest { get; set; } = "";
    /// <summary>Same transforms as the migration engine: trim, upper, lower, default:&lt;value&gt;, constant:&lt;value&gt;.</summary>
    public string? Transform { get; set; }
    /// <summary>same, renamed, type-changed, new-required, new-optional, dropped</summary>
    public string Status { get; set; } = "same";
    public string? Note { get; set; }
    public int Score { get; set; } = 100;
}

public sealed class TableMapping
{
    public string Source { get; set; } = "";
    public string? Dest { get; set; }
    /// <summary>same, renamed, missing-in-destination, new-in-destination</summary>
    public string Status { get; set; } = "same";
    public int Score { get; set; } = 100;
    public bool Skip { get; set; }
    public List<ColumnMapping> Columns { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public bool Approved { get; set; }
}

/// <summary>A reusable map from one schema to another (for example a Znode 9x database to a Znode 10x one).</summary>
public sealed class MappingProfile
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public List<TableMapping> Tables { get; set; } = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static MappingProfile? FromJson(string s) { try { return JsonSerializer.Deserialize<MappingProfile>(s, Json); } catch (JsonException) { return null; } }

    public TableMapping? For(string sourceTable) => Tables.FirstOrDefault(t => t.Source.Equals(sourceTable, StringComparison.OrdinalIgnoreCase));

    /// <summary>Applies the map to a table of a migration plan: destination table and column list with transforms. Columns marked dropped are left out.</summary>
    public void ApplyTo(TablePlan tp)
    {
        var m = For(tp.Table); if (m is null || m.Skip) return;
        if (!string.IsNullOrWhiteSpace(m.Dest) && !m.Dest.Equals(tp.Table, StringComparison.OrdinalIgnoreCase)) tp.DestTable = m.Dest;
        var cols = m.Columns.Where(c => c.Status != "dropped" && !string.IsNullOrWhiteSpace(c.Dest) && (c.Source is not null || c.Transform?.StartsWith("constant:") == true)).ToList();
        if (cols.Count == 0) return;
        tp.Columns = cols.Where(c => c.Source is not null).Select(c => new ColumnMap { Source = c.Source!, Dest = c.Dest, Transform = c.Transform }).ToList();
        // a new required column with no source value gets its constant through a source column of the same table: the engine writes it as a computed value
        foreach (var c in cols.Where(c => c.Source is null)) if (tp.Columns.Count > 0) tp.Columns.Add(new ColumnMap { Source = tp.Columns[0].Source, Dest = c.Dest, Transform = c.Transform });
    }
}

/// <summary>
/// Compares two schemas that are meant to hold the same data in different shapes (Znode 9x and 10x, or a customised copy) and proposes a map:
/// renamed tables (similar name and similar columns), renamed columns (similar name, compatible type), changed types, new required columns that need a value, and dropped columns.
/// Deterministic scoring, no AI; every proposal is a suggestion to approve.
/// </summary>
public static class SchemaMapper
{
    public static double NameSimilarity(string a, string b)
    {
        static string Norm(string x) { x = x.Contains('.') ? x[(x.IndexOf('.') + 1)..] : x; x = x.ToLowerInvariant().Replace("_", ""); return x.StartsWith("znode") && x.Length > 5 ? x[5..] : x; }
        a = Norm(a); b = Norm(b);
        if (a == b) return 1;
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i; for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++) for (var j = 1; j <= b.Length; j++) d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        var lev = 1.0 - (double)d[a.Length, b.Length] / Math.Max(a.Length, b.Length);
        var contains = a.Contains(b) || b.Contains(a) ? 0.85 : 0;
        var prefix = 0; while (prefix < Math.Min(a.Length, b.Length) && a[prefix] == b[prefix]) prefix++;
        var pre = prefix >= 4 ? 0.9 * prefix / Math.Max(3, Math.Min(a.Length, b.Length)) : 0;     // EmailId / EmailAddress: same stem, different ending
        return Math.Max(Math.Max(lev, contains), pre);
    }

    private static double ColumnOverlap(TableInfo a, TableInfo b)
    {
        var x = a.Columns.Select(c => c.Name.ToLowerInvariant()).ToHashSet(); var y = b.Columns.Select(c => c.Name.ToLowerInvariant()).ToHashSet();
        var inter = x.Intersect(y).Count(); var union = x.Union(y).Count();
        return union == 0 ? 0 : (double)inter / union;
    }

    public static MappingProfile Recommend(CatalogInfo src, CatalogInfo dst, string name = "Recommended")
    {
        var p = new MappingProfile { Name = name, Description = $"{src.Database} → {dst.Database}" };
        var unmatchedDst = dst.Snap.Tables.Values.Where(t => src.Snap.Find(t.Full) is null).ToList();
        foreach (var s in src.Snap.Tables.Values.OrderBy(t => t.Full, StringComparer.OrdinalIgnoreCase))
        {
            var d = dst.Snap.Find(s.Full); var tm = new TableMapping { Source = s.Full };
            if (d is not null) { tm.Dest = d.Full; tm.Status = "same"; }
            else
            {
                var best = unmatchedDst.Select(x => (T: x, Score: 0.6 * NameSimilarity(s.Name, x.Name) + 0.4 * ColumnOverlap(s, x))).OrderByDescending(x => x.Score).FirstOrDefault();
                if (best.T is not null && best.Score >= 0.55) { d = best.T; tm.Dest = d.Full; tm.Status = "renamed"; tm.Score = (int)Math.Round(best.Score * 100); unmatchedDst.Remove(d); tm.Warnings.Add($"Proposed: {s.Full} was renamed to {d.Full} (name and columns are {tm.Score}% alike). Approve or change it."); }
                else { tm.Status = "missing-in-destination"; tm.Skip = true; tm.Warnings.Add("No matching table on the destination; it is left out unless you map it."); }
            }
            if (d is not null) MapColumns(s, d, dst, tm);
            p.Tables.Add(tm);
        }
        foreach (var d in unmatchedDst) p.Tables.Add(new TableMapping { Source = "", Dest = d.Full, Status = "new-in-destination", Skip = true, Warnings = { "Exists only on the destination (new in the target version). Nothing is copied into it unless you map a source table." } });
        return p;
    }

    private static void MapColumns(TableInfo s, TableInfo d, CatalogInfo dstCat, TableMapping tm)
    {
        var dcols = d.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase); var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmatched = new List<ColumnInfo>();
        foreach (var c in s.Columns.Where(c => !c.Computed && !c.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase)))
        {
            if (dcols.TryGetValue(c.Name, out var dc) && !dc.Computed)
            {
                used.Add(dc.Name);
                var chk = TypeCompatibility.Check(c, dc);
                tm.Columns.Add(new ColumnMapping { Source = c.Name, Dest = dc.Name, Status = chk is null ? "same" : "type-changed", Note = chk?.Message });
                if (chk?.Level == "error") tm.Warnings.Add($"{c.Name}: {chk.Message}.");
            }
            else unmatched.Add(c);
        }
        foreach (var c in unmatched)
        {
            var cand = d.Columns.Where(x => !used.Contains(x.Name) && !x.Computed && TypeCompatibility.Check(c, x)?.Level != "error").Select(x => (C: x, S: NameSimilarity(c.Name, x.Name))).OrderByDescending(x => x.S).FirstOrDefault();
            if (cand.C is not null && cand.S >= 0.6) { used.Add(cand.C.Name); tm.Columns.Add(new ColumnMapping { Source = c.Name, Dest = cand.C.Name, Status = "renamed", Score = (int)Math.Round(cand.S * 100), Note = $"Proposed rename ({(int)Math.Round(cand.S * 100)}% alike)." }); }
            else tm.Columns.Add(new ColumnMapping { Source = c.Name, Dest = "", Status = "dropped", Note = "Not on the destination: not migrated (deprecated in the target?)." });
        }
        foreach (var dc in d.Columns.Where(x => !used.Contains(x.Name) && !x.Computed && !x.Identity && !x.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase)))
        {
            var required = !dc.Nullable && !dstCat.HasDefault(d.Full, dc.Name);
            tm.Columns.Add(new ColumnMapping { Source = null, Dest = dc.Name, Status = required ? "new-required" : "new-optional", Note = required ? "New and required on the destination, with no default: give it a constant value or inserts will fail." : "New on the destination; it gets its default or NULL." });
            if (required) tm.Warnings.Add($"{dc.Name} is new and required on the destination: set a value for it.");
        }
        if (!s.PrimaryKey.SequenceEqual(d.PrimaryKey, StringComparer.OrdinalIgnoreCase)) tm.Warnings.Add($"The primary key differs: ({string.Join(", ", s.PrimaryKey)}) on the source, ({string.Join(", ", d.PrimaryKey)}) on the destination.");
        var sid = s.Columns.FirstOrDefault(c => c.Identity)?.Name; var did = d.Columns.FirstOrDefault(c => c.Identity)?.Name;
        if (!string.Equals(sid, did, StringComparison.OrdinalIgnoreCase)) tm.Warnings.Add($"Identity column differs ({sid ?? "none"} / {did ?? "none"}).");
    }
}

/// <summary>Turns a resolved entity scope into a migration plan for the existing engine: every table in "keys" mode with exactly the selected rows.</summary>
public static class EntityPlanBuilder
{
    public sealed class Options
    {
        public string Name { get; set; } = "";
        public string Mode { get; set; } = ExecModes.Direct;
        /// <summary>insert (never overwrite) or upsert (update rows that already exist on the destination).</summary>
        public string Strategy { get; set; } = Strategies.Insert;
        /// <summary>Reference rows (parents brought in only because a selected row points at them) are inserted when missing but never overwritten, unless this is set.</summary>
        public bool UpdateReferences { get; set; }
        /// <summary>auto (new ids on the destination when a business key is known, else keep), preserve, remap</summary>
        public string Identity { get; set; } = "auto";
        public Dictionary<string, string[]> BusinessKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public PlanOptions PlanOptions { get; set; } = new();
    }

    public static (MigrationPlan Plan, List<string> Notes) Build(EntityScope scope, PlanEndpoint src, PlanEndpoint dst, SchemaSnapshot s, Options o, MappingProfile? profile)
    {
        var plan = new MigrationPlan { Name = o.Name, Mode = o.Mode, Source = src, Destination = dst, Options = o.PlanOptions }; var notes = new List<string>();
        foreach (var t in scope.Tables.OrderBy(t => t.Order))
        {
            if (profile?.For(t.Table) is { Skip: true }) { notes.Add($"{t.Table} is skipped by the mapping profile."); continue; }
            var ti = s.Find(t.Table)!; var identity = ti.Columns.FirstOrDefault(c => c.Identity);
            var tp = new TablePlan { Table = t.Table, Mode = Incremental.Keys, Keys = t.Keys, Key = ti.PrimaryKey, Strategy = t.Role == "reference" && !o.UpdateReferences ? Strategies.Insert : o.Strategy };
            o.BusinessKeys.TryGetValue(t.Table, out var bk);
            var bkUsable = bk is { Length: > 0 } && !(identity is not null && bk.Length == 1 && bk[0].Equals(identity.Name, StringComparison.OrdinalIgnoreCase));
            if (identity is null) tp.Identity = IdentityModes.None;
            else if (o.Identity == "preserve") tp.Identity = IdentityModes.Preserve;
            else if (o.Identity == "remap" || (o.Identity == "auto" && bkUsable))
            {
                if (bkUsable) { tp.Identity = IdentityModes.Remap; tp.NaturalKey = bk!; }
                else { tp.Identity = IdentityModes.Preserve; notes.Add($"{t.Table}: no business key is approved, so its ids are kept as they are. Approve a business key to match rows on the destination instead."); }
            }
            else tp.Identity = IdentityModes.Preserve;
            if (identity is not null && tp.Identity == IdentityModes.Preserve) notes.Add($"{t.Table}: ids are kept; a destination row with the same id is treated as the same row.");
            profile?.ApplyTo(tp);
            plan.Tables.Add(tp);
        }
        return (plan, notes);
    }
}
