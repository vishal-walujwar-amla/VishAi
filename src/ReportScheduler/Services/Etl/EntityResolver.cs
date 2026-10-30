using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Migration;

namespace ReportScheduler.Services.Etl;

/// <summary>How the root rows are chosen.</summary>
public sealed class RecordSelection
{
    /// <summary>top, keys, range, date, filter, all</summary>
    public string Mode { get; set; } = "top";
    public int Top { get; set; } = 10;
    /// <summary>Mode keys: one key per line; a composite key separated by commas (pasted or from a CSV).</summary>
    public List<string[]> Keys { get; set; } = new();
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Column { get; set; }
    public string? Filter { get; set; }
    public int Limit { get; set; } = 100_000;
}

public sealed class ResolveOptions
{
    public bool FollowOwnership { get; set; } = true;
    public bool IncludeReferences { get; set; } = true;
    public int MaxDepth { get; set; } = 12;
    public int MaxRowsPerTable { get; set; } = 500_000;
    public int MaxRowsTotal { get; set; } = 2_000_000;
    /// <summary>Tables never brought in (for example log or history tables).</summary>
    public List<string> ExcludeTables { get; set; } = new();
}

public sealed class ScopedTable
{
    public string Table { get; set; } = "";
    /// <summary>root, owned (selected because it belongs to a selected row), reference (needed because a selected row points at it)</summary>
    public string Role { get; set; } = "";
    public int Depth { get; set; }
    public string[] KeyColumns { get; set; } = Array.Empty<string>();
    public int Rows => Keys.Count;
    public int OwnedRows { get; set; }
    public int ReferenceRows { get; set; }
    public List<string[]> Keys { get; set; } = new();
    public int Order { get; set; }
}

public sealed record ScopeEdge(string Child, string Parent, string Columns, string Kind, string Classification, int Rows, string Direction);
public sealed record MissingDependency(string Table, string Columns, string ParentTable, int Count, string Example);

public sealed class EntityScope
{
    public string Root { get; set; } = "";
    public int RootRequested { get; set; }
    public List<ScopedTable> Tables { get; set; } = new();
    public List<ScopeEdge> Edges { get; set; } = new();
    public List<MissingDependency> Missing { get; set; } = new();
    public List<List<string>> Cycles { get; set; } = new();
    public List<string> SelfReferencing { get; set; } = new();
    public List<string> Excluded { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    public List<string> Unresolved { get; set; } = new();
    public long TotalRows => Tables.Sum(t => (long)t.Rows);
    public int Queries { get; set; }
}

/// <summary>
/// Row-level dependency resolution. From the selected root rows it finds the exact rows that belong to them (children, grandchildren… through ownership relationships)
/// and the exact parent rows they need (through every relationship, recursively), deduplicated per table. It only reads the source, a parameter-sized chunk of keys at a time.
/// Only declared foreign keys and relationships a person approved are followed; inferred candidates are reported, never used.
/// </summary>
public sealed class EntityResolver
{
    private readonly SqlConnection _c; private readonly SchemaSnapshot _s; private readonly List<RelationInfo> _rels; private readonly ResolveOptions _o;
    private readonly Dictionary<string, Dictionary<string, string[]>> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Role, int Depth)> _meta = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _owned = new(StringComparer.OrdinalIgnoreCase);
    private readonly EntityScope _scope = new();
    private const int MaxParams = 2000;

    public EntityResolver(SqlConnection source, SchemaSnapshot s, List<RelationInfo> relations, ResolveOptions? options = null)
    { _c = source; _s = s; _rels = relations.Where(r => r.Classification is "verified-fk" or "configured").ToList(); _o = options ?? new(); }

    private static string Norm(string[] k) => string.Join("\u001f", k);

    private TableInfo Table(string name) => _s.Find(name) ?? throw new InvalidOperationException($"Table {name} was not found.");
    private ColumnInfo Col(TableInfo t, string name) => t.Columns.First(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    // ---------------------------------------------------------------- choosing the root rows
    public static async Task<List<string[]>> SelectRootAsync(SqlConnection c, SchemaSnapshot s, string root, RecordSelection sel, CancellationToken ct)
    {
        var t = s.Find(root) ?? throw new InvalidOperationException($"Table {root} was not found.");
        if (t.PrimaryKey.Length == 0) throw new InvalidOperationException($"{t.Full} has no primary key, so its rows cannot be selected one by one.");
        var pk = t.PrimaryKey.Select(k => t.Columns.First(c => c.Name.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList();
        var q = SchemaSnapshot.Q(t.Schema, t.Name); var keys = string.Join(", ", pk.Select(k => "t." + SchemaSnapshot.Q(k.Name)));
        var cmd = new SqlCommand { Connection = c, CommandTimeout = 300 };
        var limit = Math.Clamp(sel.Limit, 1, 2_000_000);
        switch (sel.Mode)
        {
            case "top": cmd.CommandText = $"SELECT TOP ({Math.Clamp(sel.Top, 1, limit)}) {keys} FROM {q} AS t ORDER BY {keys}"; break;      // ordered by the key: the same N rows every time
            case "all": cmd.CommandText = $"SELECT TOP ({limit}) {keys} FROM {q} AS t ORDER BY {keys}"; break;
            case "range":
                if (pk.Count != 1) throw new InvalidOperationException("A key range needs a single-column primary key.");
                cmd.CommandText = $"SELECT TOP ({limit}) {keys} FROM {q} AS t WHERE {keys} >= @a AND {keys} <= @b ORDER BY {keys}";
                cmd.Parameters.Add(KeyCodec.Param("@a", sel.From ?? "", pk[0])); cmd.Parameters.Add(KeyCodec.Param("@b", sel.To ?? "", pk[0])); break;
            case "date":
            {
                var col = t.Columns.FirstOrDefault(x => x.Name.Equals(sel.Column, StringComparison.OrdinalIgnoreCase) && ValueKinds.Of(x.Type) == ValueKind.DateTime) ?? throw new InvalidOperationException("Choose a date column of the table.");
                cmd.CommandText = $"SELECT TOP ({limit}) {keys} FROM {q} AS t WHERE t.{SchemaSnapshot.Q(col.Name)} >= @a AND t.{SchemaSnapshot.Q(col.Name)} < @b ORDER BY {keys}";
                cmd.Parameters.Add(new SqlParameter("@a", SqlDbType.DateTime2) { Value = DateTime.Parse(sel.From ?? "", CultureInfo.InvariantCulture) });
                cmd.Parameters.Add(new SqlParameter("@b", SqlDbType.DateTime2) { Value = DateTime.Parse(sel.To ?? "", CultureInfo.InvariantCulture) }); break;
            }
            case "filter":
                if (FilterGuard.Check(sel.Filter) is { } fe) throw new InvalidOperationException(fe);
                cmd.CommandText = $"SELECT TOP ({limit}) {keys} FROM {q} AS t WHERE ({sel.Filter}) ORDER BY {keys}"; break;
            case "keys":
            {
                // validate the pasted keys against the table: only keys that exist are kept
                var found = new List<string[]>();
                foreach (var chunk in sel.Keys.Where(k => k.Length == pk.Count).Chunk(Math.Max(1, MaxParams / pk.Count)))
                {
                    var (where, ps) = KeysWhere(pk, chunk, "t", "@k");
                    await using var kc = new SqlCommand($"SELECT {keys} FROM {q} AS t WHERE {where} ORDER BY {keys}", c) { CommandTimeout = 300 };
                    kc.Parameters.AddRange(ps.ToArray());
                    await using var r = await kc.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct)) found.Add(Enumerable.Range(0, pk.Count).Select(i => KeyCodec.Format(r.GetValue(i), pk[i])).ToArray());
                }
                return found;
            }
            default: throw new InvalidOperationException("Unknown selection.");
        }
        await using (cmd)
        {
            var list = new List<string[]>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(Enumerable.Range(0, pk.Count).Select(i => KeyCodec.Format(r.GetValue(i), pk[i])).ToArray());
            return list;
        }
    }

    /// <summary>A row-preview grid for picking root rows: the key plus a few readable columns, searchable over text columns (parameterised LIKE).</summary>
    public static async Task<(List<string> Columns, List<string?[]> Rows)> BrowseAsync(SqlConnection c, SchemaSnapshot s, string root, string? search, int take, CancellationToken ct)
    {
        var t = s.Find(root) ?? throw new InvalidOperationException($"Table {root} was not found.");
        var shown = t.PrimaryKey.Select(k => t.Columns.First(x => x.Name.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var col in t.Columns.Where(x => !shown.Contains(x) && ValueKinds.Of(x.Type) is ValueKind.Text or ValueKind.Number or ValueKind.DateTime && x.MaxLength is > 0 and <= 1000 || (!shown.Contains(x) && ValueKinds.Of(x.Type) is ValueKind.Number or ValueKind.DateTime)).Take(Math.Max(0, 7 - shown.Count))) shown.Add(col);
        var textCols = t.Columns.Where(x => ValueKinds.Of(x.Type) == ValueKind.Text && x.MaxLength is > 0 and <= 2000).Take(8).ToList();
        var where = string.IsNullOrWhiteSpace(search) || textCols.Count == 0 ? "" : " WHERE " + string.Join(" OR ", textCols.Select(x => $"t.{SchemaSnapshot.Q(x.Name)} LIKE @q"));
        var order = string.Join(", ", t.PrimaryKey.Select(k => "t." + SchemaSnapshot.Q(k)));
        await using var cmd = new SqlCommand($"SELECT TOP ({Math.Clamp(take, 1, 500)}) {string.Join(", ", shown.Select(x => ValueKinds.Text("t", x) + " AS " + SchemaSnapshot.Q(x.Name)))} FROM {SchemaSnapshot.Q(t.Schema, t.Name)} AS t{where} ORDER BY {(order.Length > 0 ? order : "(SELECT NULL)")}", c) { CommandTimeout = 120 };
        if (where.Length > 0) cmd.Parameters.Add(new SqlParameter("@q", SqlDbType.NVarChar, 4000) { Value = "%" + search!.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%" });
        var rows = new List<string?[]>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) rows.Add(Enumerable.Range(0, shown.Count).Select(i => r.IsDBNull(i) ? null : r.GetString(i)).ToArray());
        return (shown.Select(x => x.Name).ToList(), rows);
    }

    private static (string Where, List<SqlParameter> Ps) KeysWhere(IReadOnlyList<ColumnInfo> cols, IReadOnlyList<string[]> chunk, string alias, string prefix)
    {
        var ps = new List<SqlParameter>(); var rows = new List<string>(); var n = 0;
        foreach (var key in chunk)
        {
            var vals = new List<string>();
            for (var i = 0; i < cols.Count; i++) { var name = prefix + n++; ps.Add(KeyCodec.Param(name, key[i], cols[i])); vals.Add(name); }
            rows.Add("(" + string.Join(", ", vals) + ")");
        }
        var on = string.Join(" AND ", cols.Select((c, i) => $"{alias}.{SchemaSnapshot.Q(c.Name)} = s.k{i}"));
        return ($"EXISTS (SELECT 1 FROM (VALUES {string.Join(", ", rows)}) AS s({string.Join(", ", cols.Select((_, i) => "k" + i))}) WHERE {on})", ps);
    }

    // ---------------------------------------------------------------- resolving
    public async Task<EntityScope> ResolveAsync(string root, List<string[]> rootKeys, CancellationToken ct)
    {
        var rt = Table(root); _scope.Root = rt.Full; _scope.RootRequested = rootKeys.Count;
        foreach (var e in _o.ExcludeTables) if (_s.Find(e) is { } et) _scope.Excluded.Add(et.Full);
        if (rt.PrimaryKey.Length == 0) throw new InvalidOperationException($"{rt.Full} has no primary key.");
        Add(rt.Full, "root", 0, rootKeys, owned: true);

        // 1. ownership downwards: children, grandchildren… of the selected rows (and of rows that belong to them)
        var frontier = new Dictionary<string, List<string[]>>(StringComparer.OrdinalIgnoreCase) { [rt.Full] = rootKeys };
        for (var depth = 1; depth <= _o.MaxDepth && frontier.Count > 0 && _o.FollowOwnership; depth++)
        {
            var next = new Dictionary<string, List<string[]>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (parent, keys) in frontier)
                foreach (var rel in _rels.Where(r => r.Kind == RelationKinds.Ownership && r.ParentTable.Equals(parent, StringComparison.OrdinalIgnoreCase) && !r.ChildTable.Equals(parent, StringComparison.OrdinalIgnoreCase)))
                {
                    if (_scope.Excluded.Contains(rel.ChildTable, StringComparer.OrdinalIgnoreCase)) continue;
                    var child = Table(rel.ChildTable);
                    if (child.PrimaryKey.Length == 0) { Unresolved($"{child.Full} belongs to {parent} but has no primary key, so its rows cannot be scoped one by one; migrate it whole or add a key."); continue; }
                    var parentValues = await ValuesOfAsync(Table(parent), keys, rel.ParentColumns, ct);
                    var found = await RowsWhereAsync(child, rel.ChildColumns, rel.ParentColumns.Select(pc => Col(Table(parent), pc)).ToArray(), parentValues, ct);
                    var added = Add(child.Full, "owned", depth, found, owned: true);
                    Edge(rel, found.Count, "down");
                    if (added.Count > 0) { if (!next.TryGetValue(child.Full, out var l)) next[child.Full] = l = new(); l.AddRange(added); }
                }
            frontier = next;
            if (depth == _o.MaxDepth && frontier.Count > 0) _scope.Notes.Add($"Stopped following ownership after {_o.MaxDepth} levels.");
        }

        // 2. references upwards: every parent row a selected row points at, recursively, until nothing new is needed
        if (_o.IncludeReferences)
        {
            var pending = _rows.Keys.ToDictionary(k => k, k => _rows[k].Values.ToList(), StringComparer.OrdinalIgnoreCase);
            for (var round = 0; round < 50 && pending.Count > 0; round++)
            {
                var next = new Dictionary<string, List<string[]>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (childName, keys) in pending)
                    foreach (var rel in _rels.Where(r => r.ChildTable.Equals(childName, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (rel.Kind == RelationKinds.Audit && rel.Classification != "verified-fk") continue;     // CreatedBy-style columns are only followed when a foreign key forces it
                        if (_scope.Excluded.Contains(rel.ParentTable, StringComparer.OrdinalIgnoreCase)) { Unresolved($"{childName} points at the excluded table {rel.ParentTable}; those rows must already exist on the destination."); continue; }
                        var parent = Table(rel.ParentTable);
                        if (parent.PrimaryKey.Length == 0) { Unresolved($"{childName} points at {parent.Full}, which has no primary key."); continue; }
                        var child = Table(childName);
                        var fkValues = await DistinctValuesAsync(child, keys, rel.ChildColumns, ct);
                        if (fkValues.Count == 0) continue;
                        var found = await RowsWhereAsync(parent, rel.ParentColumns, rel.ChildColumns.Select(cc => Col(child, cc)).ToArray(), fkValues, ct, returnMatchedValues: true);
                        var matched = found.Matched;
                        var missing = fkValues.Where(v => !matched.Contains(Norm(v))).ToList();
                        if (missing.Count > 0) _scope.Missing.Add(new MissingDependency(childName, string.Join(",", rel.ChildColumns), parent.Full, missing.Count, string.Join(", ", missing[0])));
                        var added = Add(parent.Full, "reference", Meta(childName).Depth + 1, found.Keys, owned: false);
                        Edge(rel, found.Keys.Count, "up");
                        if (added.Count > 0) { if (!next.TryGetValue(parent.Full, out var l)) next[parent.Full] = l = new(); l.AddRange(added); }
                    }
                pending = next;
            }
        }

        // 3. order and report
        var names = _rows.Keys.ToList();
        var fks = _rels.Select(r => new ForeignKeyInfo(r.Name ?? "configured", r.ChildTable, r.ChildColumns, r.ParentTable, r.ParentColumns)).ToList();
        var order = DependencyOrder.Sort(names, fks);
        _scope.Cycles = order.Cycles; _scope.SelfReferencing = order.SelfReferencing;
        var pos = 0; var levelOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var level in order.Levels) foreach (var n in level) levelOf[n] = ++pos;
        foreach (var (name, rows) in _rows)
        {
            var t = Table(name); var m = Meta(name); var owned = _owned.TryGetValue(name, out var o) ? o.Count : 0;
            _scope.Tables.Add(new ScopedTable { Table = name, Role = m.Role, Depth = m.Depth, KeyColumns = t.PrimaryKey, Keys = rows.Values.OrderBy(k => Norm(k), StringComparer.Ordinal).ToList(), OwnedRows = owned, ReferenceRows = rows.Count - owned, Order = levelOf.GetValueOrDefault(name, 9999) });
        }
        _scope.Tables.Sort((a, b) => a.Order.CompareTo(b.Order));
        if (_scope.TotalRows == 0) _scope.Notes.Add("No rows were selected.");
        return _scope;
    }

    private (string Role, int Depth) Meta(string t) => _meta.TryGetValue(t, out var m) ? m : ("reference", 0);
    private void Unresolved(string m) { if (!_scope.Unresolved.Contains(m)) _scope.Unresolved.Add(m); }

    private void Edge(RelationInfo r, int rows, string dir)
    {
        var cols = string.Join(",", r.ChildColumns);
        var existing = _scope.Edges.FirstOrDefault(e => e.Child.Equals(r.ChildTable, StringComparison.OrdinalIgnoreCase) && e.Parent.Equals(r.ParentTable, StringComparison.OrdinalIgnoreCase) && e.Columns == cols && e.Direction == dir);
        if (existing is not null) { _scope.Edges.Remove(existing); rows += existing.Rows; }
        _scope.Edges.Add(new ScopeEdge(r.ChildTable, r.ParentTable, cols, r.Kind, r.Classification, rows, dir));
    }

    /// <summary>Adds rows to a table's set and returns the ones that were new. Owned rows are remembered separately: references never pull in children.</summary>
    private List<string[]> Add(string table, string role, int depth, IEnumerable<string[]> keys, bool owned)
    {
        if (!_rows.TryGetValue(table, out var set)) { _rows[table] = set = new(StringComparer.Ordinal); _meta[table] = (role, depth); }
        else if (role == "owned" && _meta[table].Role == "reference") _meta[table] = ("owned", Math.Min(depth, _meta[table].Depth));
        if (owned && !_owned.ContainsKey(table)) _owned[table] = new(StringComparer.Ordinal);
        var added = new List<string[]>();
        foreach (var k in keys)
        {
            var n = Norm(k);
            if (set.TryAdd(n, k)) added.Add(k);
            if (owned) _owned[table].Add(n);
        }
        if (set.Count > _o.MaxRowsPerTable) throw new InvalidOperationException($"{table} would bring {set.Count:N0} rows (the limit is {_o.MaxRowsPerTable:N0}). Select fewer root rows, exclude the table, or migrate it as a whole table instead.");
        if (_rows.Values.Sum(v => (long)v.Count) > _o.MaxRowsTotal) throw new InvalidOperationException($"The selection grew past {_o.MaxRowsTotal:N0} rows in total. Select fewer root rows or exclude large tables.");
        return added;
    }

    /// <summary>The values of some columns for the given rows of a table (by primary key).</summary>
    private async Task<List<string[]>> ValuesOfAsync(TableInfo t, List<string[]> keys, string[] columns, CancellationToken ct)
    {
        if (columns.SequenceEqual(t.PrimaryKey, StringComparer.OrdinalIgnoreCase)) return keys;
        return await DistinctValuesAsync(t, keys, columns, ct);
    }

    private async Task<List<string[]>> DistinctValuesAsync(TableInfo t, List<string[]> keys, string[] columns, CancellationToken ct)
    {
        var pk = t.PrimaryKey.Select(k => Col(t, k)).ToList(); var cols = columns.Select(c => Col(t, c)).ToList();
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var sel = string.Join(", ", cols.Select(c => "t." + SchemaSnapshot.Q(c.Name)));
        var notNull = string.Join(" AND ", cols.Select(c => "t." + SchemaSnapshot.Q(c.Name) + " IS NOT NULL"));
        foreach (var chunk in keys.Chunk(Math.Max(1, MaxParams / pk.Count)))
        {
            var (where, ps) = KeysWhere(pk, chunk, "t", "@k");
            await using var cmd = new SqlCommand($"SELECT DISTINCT {sel} FROM {SchemaSnapshot.Q(t.Schema, t.Name)} AS t WHERE {notNull} AND {where}", _c) { CommandTimeout = 300 };
            cmd.Parameters.AddRange(ps.ToArray()); _scope.Queries++;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { var v = Enumerable.Range(0, cols.Count).Select(i => KeyCodec.Format(r.GetValue(i), cols[i])).ToArray(); result.TryAdd(Norm(v), v); }
        }
        return result.Values.ToList();
    }

    private sealed record Found(List<string[]> Keys, HashSet<string> Matched);

    /// <summary>The primary keys of the rows of <paramref name="t"/> whose <paramref name="columns"/> equal one of the value tuples.</summary>
    private async Task<List<string[]>> RowsWhereAsync(TableInfo t, string[] columns, ColumnInfo[] valueTypes, List<string[]> values, CancellationToken ct) => (await RowsWhereAsync(t, columns, valueTypes, values, ct, false)).Keys;

    private async Task<Found> RowsWhereAsync(TableInfo t, string[] columns, ColumnInfo[] valueTypes, List<string[]> values, CancellationToken ct, bool returnMatchedValues)
    {
        var pk = t.PrimaryKey.Select(k => Col(t, k)).ToList(); var cols = columns.Select(c => Col(t, c)).ToList();
        var keys = new Dictionary<string, string[]>(StringComparer.Ordinal); var matched = new HashSet<string>(StringComparer.Ordinal);
        if (values.Count == 0) return new Found(new(), matched);
        var sel = string.Join(", ", pk.Select(c => "t." + SchemaSnapshot.Q(c.Name)).Concat(cols.Select(c => "t." + SchemaSnapshot.Q(c.Name))));
        foreach (var chunk in values.Chunk(Math.Max(1, MaxParams / cols.Count)))
        {
            var (where, ps) = KeysWhere(valueTypes.Select((vt, i) => vt with { Name = cols[i].Name }).ToList(), chunk, "t", "@v");
            await using var cmd = new SqlCommand($"SELECT {sel} FROM {SchemaSnapshot.Q(t.Schema, t.Name)} AS t WHERE {where}", _c) { CommandTimeout = 300 };
            cmd.Parameters.AddRange(ps.ToArray()); _scope.Queries++;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var k = Enumerable.Range(0, pk.Count).Select(i => KeyCodec.Format(r.GetValue(i), pk[i])).ToArray(); keys.TryAdd(Norm(k), k);
                if (returnMatchedValues) matched.Add(Norm(Enumerable.Range(0, cols.Count).Select(i => KeyCodec.Format(r.GetValue(pk.Count + i), valueTypes[i])).ToArray()));
            }
        }
        return new Found(keys.Values.ToList(), matched);
    }
}
