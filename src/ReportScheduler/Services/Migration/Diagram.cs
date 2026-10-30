using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Migration;

public sealed record DiagramColumn(string Name, string Type, bool Pk, bool Fk, bool Nullable);
public sealed record DiagramTable(string Name, long Rows, List<DiagramColumn> Columns, int ReferencedBy);
public sealed record DiagramRelation(string From, string To, string Columns);
public sealed record DiagramGroup(string Name, string Description, List<DiagramTable> Tables, List<DiagramRelation> Relations, List<string> LinksTo);
public sealed record DiagramLink(string From, string To, int Count);
public sealed record DiagramModel(List<DiagramGroup> Groups, List<DiagramLink> GroupLinks, int TableCount);

/// <summary>
/// Groups a database's tables into modules and describes how they connect, for the diagram view. Pure: it only reads the schema snapshot.
/// Tables are grouped by a module definition when one lists them, otherwise by the first word of the name after the common prefix (ZnodePimProduct -> Pim),
/// and a table that stands alone joins the module it is linked to most.
/// </summary>
public static class DiagramBuilder
{
    private static readonly Regex Word = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+", RegexOptions.Compiled);

    private static List<string> Words(string name) => Word.Matches(name).Select(m => m.Value).ToList();

    /// <summary>The leading word shared by at least half of the tables ("Znode"), or null.</summary>
    public static string? CommonPrefix(IEnumerable<string> names)
    {
        var list = names.Select(n => Words(n).FirstOrDefault()).Where(w => w is not null).ToList();
        if (list.Count < 4) return null;
        var top = list.GroupBy(w => w!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).First();
        return top.Count() * 2 >= list.Count && top.Key.Length >= 3 ? top.Key : null;
    }

    public static string ModuleOf(string table, string? prefix)
    {
        var name = table.Contains('.') ? table[(table.IndexOf('.') + 1)..] : table;
        var w = Words(name);
        if (prefix is not null && w.Count > 1 && w[0].Equals(prefix, StringComparison.OrdinalIgnoreCase)) w.RemoveAt(0);
        return w.Count == 0 ? "Other" : w[0];
    }

    public static DiagramModel Build(SchemaSnapshot s, IReadOnlyDictionary<string, string[]>? userModules = null, int minGroup = 3)
    {
        var prefix = CommonPrefix(s.Tables.Values.Select(t => t.Name));
        var assign = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (userModules is not null)
            foreach (var (module, tables) in userModules)
                foreach (var t in tables) { var tt = s.Find(t); if (tt is not null) assign[tt.Full] = module; }
        foreach (var t in s.Tables.Values) if (!assign.ContainsKey(t.Full)) assign[t.Full] = ModuleOf(t.Name, prefix);

        // a group that is too small joins the group it is linked to most; with no link it goes to "Other"
        var sizes = assign.GroupBy(a => a.Value).ToDictionary(g => g.Key, g => g.Count());
        var userNames = userModules?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>();
        foreach (var small in sizes.Where(x => x.Value < minGroup && !userNames.Contains(x.Key)).Select(x => x.Key).ToList())
        {
            var members = assign.Where(a => a.Value == small).Select(a => a.Key).ToList();
            var votes = new Dictionary<string, int>();
            foreach (var f in s.ForeignKeys)
            {
                string? other = null;
                if (members.Contains(f.Table, StringComparer.OrdinalIgnoreCase) && assign.TryGetValue(f.RefTable, out var g1)) other = g1;
                else if (members.Contains(f.RefTable, StringComparer.OrdinalIgnoreCase) && assign.TryGetValue(f.Table, out var g2)) other = g2;
                if (other is not null && other != small && sizes.GetValueOrDefault(other) >= minGroup) votes[other] = votes.GetValueOrDefault(other) + 1;
            }
            var target = votes.Count > 0 ? votes.OrderByDescending(v => v.Value).First().Key : "Other";
            foreach (var m in members) assign[m] = target;
        }

        var refBy = s.ForeignKeys.Where(f => !f.Table.Equals(f.RefTable, StringComparison.OrdinalIgnoreCase)).GroupBy(f => f.RefTable, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(f => f.Table).Distinct(StringComparer.OrdinalIgnoreCase).Count(), StringComparer.OrdinalIgnoreCase);
        var fkCols = s.ForeignKeys.GroupBy(f => f.Table, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.SelectMany(f => f.Columns).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

        var groups = new List<DiagramGroup>(); var links = new Dictionary<(string, string), int>();
        foreach (var f in s.ForeignKeys)
            if (assign.TryGetValue(f.Table, out var a) && assign.TryGetValue(f.RefTable, out var b) && a != b) links[(a, b)] = links.GetValueOrDefault((a, b)) + 1;

        foreach (var g in assign.GroupBy(a => a.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var tables = g.Select(x => s.Tables[x.Key]).OrderByDescending(t => refBy.GetValueOrDefault(t.Full)).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var dts = tables.Select(t => new DiagramTable(t.Full, t.Rows,
                t.Columns.Select(c => new DiagramColumn(c.Name, c.Display, t.PrimaryKey.Contains(c.Name, StringComparer.OrdinalIgnoreCase), fkCols.TryGetValue(t.Full, out var fc) && fc.Contains(c.Name), c.Nullable)).ToList(),
                refBy.GetValueOrDefault(t.Full))).ToList();
            var names = tables.Select(t => t.Full).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rels = s.ForeignKeys.Where(f => names.Contains(f.Table) && names.Contains(f.RefTable)).Select(f => new DiagramRelation(f.Table, f.RefTable, string.Join(", ", f.Columns))).ToList();
            var linksTo = links.Where(l => l.Key.Item1 == g.Key).OrderByDescending(l => l.Value).Select(l => $"{l.Key.Item2} ({l.Value})").ToList();
            var central = dts.Where(t => t.ReferencedBy > 0).Take(3).Select(t => $"{t.Name} (used by {t.ReferencedBy} table{(t.ReferencedBy == 1 ? "" : "s")})").ToList();
            var desc = $"{dts.Count} table{(dts.Count == 1 ? "" : "s")}, {rels.Count} relationship{(rels.Count == 1 ? "" : "s")} inside the module."
                + (central.Count > 0 ? $" Core tables: {string.Join(", ", central)}." : " No table in this module is referenced by another.")
                + (linksTo.Count > 0 ? $" Depends on: {string.Join(", ", linksTo.Take(5))}." : " It does not depend on other modules.");
            groups.Add(new DiagramGroup(g.Key, desc, dts, rels, linksTo));
        }
        return new DiagramModel(groups, links.Select(l => new DiagramLink(l.Key.Item1, l.Key.Item2, l.Value)).OrderByDescending(l => l.Count).ToList(), s.Tables.Count);
    }
}
