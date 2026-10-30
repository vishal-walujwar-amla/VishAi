using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Migration;

namespace ReportScheduler.Services.Etl;

public sealed record DefaultInfo(string Table, string Column, string Definition);
public sealed record CheckInfo(string Table, string Name, string Definition);
public sealed record UniqueInfo(string Table, string Name, bool Primary, bool Constraint, bool Filtered, string[] Columns);

/// <summary>Everything the ETL Studio reads about one database: the structure (tables, columns, keys, foreign keys, indexes) plus defaults, check constraints and unique keys. Catalog views only; no row data.</summary>
public sealed class CatalogInfo
{
    public SchemaSnapshot Snap { get; init; } = new();
    public string Database { get; init; } = "";
    public int CompatibilityLevel { get; init; }
    public List<DefaultInfo> Defaults { get; } = new();
    public List<CheckInfo> Checks { get; } = new();
    public List<UniqueInfo> Uniques { get; } = new();
    /// <summary>Foreign keys whose delete cascades: the child rows belong to the parent.</summary>
    public HashSet<string> Cascades { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasDefault(string table, string column) => Defaults.Any(d => d.Table.Equals(table, StringComparison.OrdinalIgnoreCase) && d.Column.Equals(column, StringComparison.OrdinalIgnoreCase));

    public static async Task<CatalogInfo> ReadAsync(SqlConnection c, CancellationToken ct, bool withRoutines = false)
    {
        var snap = await SchemaSnapshot.ReadAsync(c, withRoutines, ct);
        int compat; await using (var cmd = new SqlCommand("SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()", c)) compat = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        var info = new CatalogInfo { Snap = snap, Database = c.Database, CompatibilityLevel = compat };
        await using (var cmd = new SqlCommand("SELECT SCHEMA_NAME(t.schema_id), t.name, c.name, dc.definition FROM sys.default_constraints dc JOIN sys.tables t ON t.object_id = dc.parent_object_id JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id WHERE t.is_ms_shipped = 0", c) { CommandTimeout = 120 })
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) info.Defaults.Add(new(r.GetString(0) + "." + r.GetString(1), r.GetString(2), r.GetString(3)));
        await using (var cmd = new SqlCommand("SELECT SCHEMA_NAME(t.schema_id), t.name, cc.name, cc.definition FROM sys.check_constraints cc JOIN sys.tables t ON t.object_id = cc.parent_object_id WHERE t.is_ms_shipped = 0", c) { CommandTimeout = 120 })
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) info.Checks.Add(new(r.GetString(0) + "." + r.GetString(1), r.GetString(2), r.GetString(3)));
        var map = new Dictionary<string, (string T, string N, bool P, bool C, bool F, List<string> Cols)>();
        await using (var cmd = new SqlCommand("""
            SELECT SCHEMA_NAME(t.schema_id), t.name, i.name, i.is_primary_key, i.is_unique_constraint, i.has_filter, c.name, ic.key_ordinal
            FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.is_unique = 1 AND t.is_ms_shipped = 0 AND i.is_disabled = 0 ORDER BY t.object_id, i.index_id, ic.key_ordinal
            """, c) { CommandTimeout = 120 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var key = r.GetString(0) + "." + r.GetString(1) + "|" + r.GetString(2);
                if (!map.TryGetValue(key, out var e)) map[key] = e = (r.GetString(0) + "." + r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4), r.GetBoolean(5), new List<string>());
                e.Cols.Add(r.GetString(6));
            }
        foreach (var e in map.Values) info.Uniques.Add(new(e.T, e.N, e.P, e.C, e.F, e.Cols.ToArray()));
        await using (var cmd = new SqlCommand("SELECT name FROM sys.foreign_keys WHERE delete_referential_action = 1", c)) await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) info.Cascades.Add(r.GetString(0));
        return info;
    }
}

public sealed record KeyCandidate(string[] Columns, string Source, int Score, bool Surrogate, bool Nullable, string Why)
{
    public bool? Unique { get; set; }
    public long? Rows { get; set; }
    public long? NullRows { get; set; }
    public long? DuplicateGroups { get; set; }
    public bool Recommended { get; set; }
    public string? ValidationNote { get; set; }
}

/// <summary>
/// Finds the columns that identify a row of a table across databases (a business key), from what the database declares first and from column names last.
/// An identity primary key identifies a row only inside one database, so it is listed but never recommended as the business key. Pure; validation against data is separate.
/// </summary>
public static class KeyDiscovery
{
    private static readonly Regex NaturalName = new(@"(^|_)(sku|code|number|no|num|email|emailaddress|username|login|loginname|key|guid|uuid|externalid|external_id|slug|url|seourl|isocode|abbreviation)$|(sku|code|number|email|username|guid|externalid|slug)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NameName = new(@"(^|_)?(name|title)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<KeyCandidate> Discover(TableInfo t, CatalogInfo cat, string[]? configured)
    {
        var list = new List<KeyCandidate>(); var cols = t.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        bool Nullable(string[] cs) => cs.Any(c => cols.TryGetValue(c, out var ci) && ci.Nullable);
        bool Same(string[] a, string[] b) => a.Length == b.Length && a.All(x => b.Contains(x, StringComparer.OrdinalIgnoreCase));
        if (configured is { Length: > 0 } && configured.All(cols.ContainsKey))
            list.Add(new(configured.Select(c => cols[c].Name).ToArray(), "configured", 100, false, Nullable(configured), "Approved earlier for this table."));
        if (t.PrimaryKey.Length > 0)
        {
            var surrogate = t.PrimaryKey.Length == 1 && cols.TryGetValue(t.PrimaryKey[0], out var pk) && pk.Identity;
            list.Add(new(t.PrimaryKey, "primary key", surrogate ? 20 : 80, surrogate, false, surrogate ? "Identity primary key: unique in this database only; the same row has a different value in another database." : "Declared primary key without identity: the same value identifies the row in every database."));
        }
        foreach (var u in cat.Uniques.Where(u => u.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase) && !u.Primary))
        {
            if (list.Any(k => Same(k.Columns, u.Columns))) continue;
            var nullable = Nullable(u.Columns); var identity = u.Columns.Any(c => cols.TryGetValue(c, out var ci) && ci.Identity);
            var score = (u.Constraint ? 90 : 85) - (u.Filtered ? 30 : 0) - (nullable ? 15 : 0) - (identity ? 60 : 0);
            list.Add(new(u.Columns, u.Constraint ? "unique constraint" : "unique index", score, identity, nullable,
                $"Declared unique ({u.Name}){(u.Filtered ? ", but filtered: rows outside the filter may repeat" : "")}{(nullable ? "; a column allows NULL" : "")}."));
        }
        foreach (var c in t.Columns.Where(c => !c.Identity && !c.Computed && ValueKinds.Of(c.Type) is ValueKind.Text or ValueKind.Number && (c.MaxLength < 0 ? false : true)))
        {
            if (list.Any(k => k.Columns.Length == 1 && k.Columns[0].Equals(c.Name, StringComparison.OrdinalIgnoreCase))) continue;
            var natural = NaturalName.IsMatch(c.Name); var named = NameName.IsMatch(c.Name);
            if (!natural && !named) continue;
            if (c.Type.Equals("bit", StringComparison.OrdinalIgnoreCase)) continue;
            var score = (natural ? 55 : 30) - (c.Nullable ? 15 : 0);
            list.Add(new(new[] { c.Name }, "candidate", score, false, c.Nullable, $"Column name looks like a business key ({c.Name}); not declared unique: validate it against the data before use."));
        }
        var best = list.Where(k => !k.Surrogate).OrderByDescending(k => k.Score).FirstOrDefault();
        if (best is not null && (best.Source != "candidate")) best.Recommended = true;
        return list.OrderByDescending(k => k.Score).ToList();
    }

    /// <summary>Checks a candidate against the data: how many rows, how many with a NULL, how many values repeat. Bounded by a timeout; large tables may be slow.</summary>
    public static async Task ValidateAsync(SqlConnection c, TableInfo t, KeyCandidate k, int timeoutSeconds, CancellationToken ct)
    {
        var q = SchemaSnapshot.Q(t.Schema, t.Name); var cols = string.Join(", ", k.Columns.Select(SchemaSnapshot.Q));
        var anyNull = string.Join(" OR ", k.Columns.Select(x => SchemaSnapshot.Q(x) + " IS NULL"));
        try
        {
            await using var cmd = new SqlCommand($"SELECT COUNT_BIG(*), SUM(CASE WHEN {anyNull} THEN 1 ELSE 0 END), (SELECT COUNT_BIG(*) FROM (SELECT {cols} FROM {q} WHERE NOT ({anyNull}) GROUP BY {cols} HAVING COUNT_BIG(*) > 1) d) FROM {q}", c) { CommandTimeout = timeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) { k.Rows = r.GetInt64(0); k.NullRows = r.IsDBNull(1) ? 0 : Convert.ToInt64(r.GetValue(1)); k.DuplicateGroups = r.GetInt64(2); }
            k.Unique = k.DuplicateGroups == 0 && k.NullRows == 0;
            k.ValidationNote = k.Unique == true ? "Unique and never empty in the data." : $"{k.DuplicateGroups:N0} repeated value(s), {k.NullRows:N0} empty row(s): not a safe business key as it is.";
        }
        catch (SqlException ex) when (ex.Number == -2) { k.ValidationNote = "The check took too long and was stopped."; }
    }
}

public static class RelationKinds
{
    public const string Ownership = "ownership", Reference = "reference", Audit = "audit";
}

public sealed record RelationInfo(string ChildTable, string[] ChildColumns, string ParentTable, string[] ParentColumns, string Classification, string Kind, string? Name, string Evidence)
{
    public string Id => $"{ChildTable}({string.Join(",", ChildColumns)})>{ParentTable}({string.Join(",", ParentColumns)})".ToLowerInvariant();
    public double? MatchRate { get; set; }
}

/// <summary>
/// The relationships between tables: declared foreign keys (verified), relationships a person approved (configured), and candidates inferred from column names that must be approved
/// before anything follows them. Each has a kind: ownership (the child belongs to the parent, so selecting the parent brings its children), reference (only the referenced parent row is needed),
/// audit (CreatedBy / ModifiedBy: never followed as ownership).
/// </summary>
public static class RelationshipDiscovery
{
    private static readonly Regex Audit = new(@"^(created|modified|updated|deleted|changed|inserted|approved|last_?modified|last_?updated)_?(by|byuser|user|userid|byid)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Words = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+", RegexOptions.Compiled);

    public static bool IsAuditColumn(string name) => Audit.IsMatch(name);

    /// <summary>Ownership when the child table's name continues the parent's (ZnodeUserAddress under ZnodeUser), when the foreign key is part of the child's primary key (a junction or detail row), or when deleting the parent cascades.</summary>
    public static string KindOf(string childTable, string[] childCols, string parentTable, TableInfo? child, bool cascade)
    {
        if (childCols.Length == 1 && IsAuditColumn(childCols[0])) return RelationKinds.Audit;
        if (childTable.Equals(parentTable, StringComparison.OrdinalIgnoreCase)) return RelationKinds.Reference;
        var c = childTable[(childTable.IndexOf('.') + 1)..]; var p = parentTable[(parentTable.IndexOf('.') + 1)..];
        if (c.Length > p.Length && c.StartsWith(p, StringComparison.OrdinalIgnoreCase) && char.IsUpper(c[p.Length])) return RelationKinds.Ownership;
        if (cascade) return RelationKinds.Ownership;
        if (child is not null && child.PrimaryKey.Length > 1 && childCols.All(x => child.PrimaryKey.Contains(x, StringComparer.OrdinalIgnoreCase))) return RelationKinds.Ownership;
        return RelationKinds.Reference;
    }

    public static List<RelationInfo> Discover(SchemaSnapshot s, IReadOnlyCollection<EtlRelationship> decisions, ISet<string>? cascades = null)
    {
        var list = new List<RelationInfo>(); var seen = new HashSet<string>();
        RelationInfo? Decide(RelationInfo r)
        {
            var d = decisions.FirstOrDefault(x => x.ChildTable.Equals(r.ChildTable, StringComparison.OrdinalIgnoreCase) && x.ParentTable.Equals(r.ParentTable, StringComparison.OrdinalIgnoreCase) && x.ChildColumns.Equals(string.Join(",", r.ChildColumns), StringComparison.OrdinalIgnoreCase));
            if (d is null) return r;
            if (d.Status == "rejected") return r with { Classification = r.Classification == "verified-fk" ? "verified-fk" : "rejected", Kind = r.Classification == "verified-fk" ? r.Kind : r.Kind, Evidence = r.Evidence + " Rejected by " + d.DecidedBy + "." };
            return r with { Classification = r.Classification == "verified-fk" ? "verified-fk" : "configured", Kind = d.Kind, Evidence = r.Evidence + $" Kind set to {d.Kind} by {d.DecidedBy}." };
        }
        foreach (var f in s.ForeignKeys)
        {
            var r = new RelationInfo(f.Table, f.Columns, f.RefTable, f.RefColumns, "verified-fk", KindOf(f.Table, f.Columns, f.RefTable, s.Find(f.Table), cascades?.Contains(f.Name) == true), f.Name, $"Declared foreign key {f.Name}.");
            var rr = Decide(r)!; if (seen.Add(rr.Id)) list.Add(rr);
        }
        foreach (var d in decisions.Where(d => d.Status == "approved"))
        {
            var r = new RelationInfo(d.ChildTable, d.ChildColumns.Split(','), d.ParentTable, d.ParentColumns.Split(','), "configured", d.Kind, null, $"Approved by {d.DecidedBy}." + (d.Note is null ? "" : " " + d.Note));
            if (s.Find(r.ChildTable) is null || s.Find(r.ParentTable) is null) continue;
            if (seen.Add(r.Id)) list.Add(r);
        }
        // candidates from names: a column named like another table's single-column primary key, of a compatible type, with no foreign key on it
        var pkByName = s.Tables.Values.Where(t => t.PrimaryKey.Length == 1).GroupBy(t => t.PrimaryKey[0], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var t in s.Tables.Values)
            foreach (var c in t.Columns.Where(c => !c.Computed && !(t.PrimaryKey.Length == 1 && t.PrimaryKey[0].Equals(c.Name, StringComparison.OrdinalIgnoreCase))))
            {
                if (s.ForeignKeys.Any(f => f.Table.Equals(t.Full, StringComparison.OrdinalIgnoreCase) && f.Columns.Contains(c.Name, StringComparer.OrdinalIgnoreCase))) continue;
                if (!pkByName.TryGetValue(c.Name, out var parents)) continue;
                foreach (var p in parents.Where(p => !p.Full.Equals(t.Full, StringComparison.OrdinalIgnoreCase)))
                {
                    var pc = p.Columns.First(x => x.Name.Equals(p.PrimaryKey[0], StringComparison.OrdinalIgnoreCase));
                    if (ValueKinds.Of(pc.Type) != ValueKinds.Of(c.Type)) continue;
                    var r = Decide(new RelationInfo(t.Full, new[] { c.Name }, p.Full, new[] { pc.Name }, "inferred", KindOf(t.Full, new[] { c.Name }, p.Full, t, false), null,
                        $"Column {c.Name} has the name and type of {p.Full}'s primary key, but no foreign key is declared. Approve it to let the tool follow it."));
                    if (r is not null && seen.Add(r.Id)) list.Add(r);
                }
            }
        return list;
    }

    /// <summary>For an inferred candidate: how many distinct child values exist in the parent (sampled). A high rate supports the relationship; it is never proof.</summary>
    public static async Task<double?> MatchRateAsync(SqlConnection c, SchemaSnapshot s, RelationInfo r, CancellationToken ct)
    {
        var child = s.Find(r.ChildTable); var parent = s.Find(r.ParentTable); if (child is null || parent is null || r.ChildColumns.Length != 1) return null;
        var cc = SchemaSnapshot.Q(r.ChildColumns[0]); var pc = SchemaSnapshot.Q(r.ParentColumns[0]);
        await using var cmd = new SqlCommand($"SELECT COUNT_BIG(*), SUM(CASE WHEN EXISTS (SELECT 1 FROM {SchemaSnapshot.Q(parent.Schema, parent.Name)} p WHERE p.{pc} = v.x) THEN 1 ELSE 0 END) FROM (SELECT DISTINCT TOP (10000) {cc} AS x FROM {SchemaSnapshot.Q(child.Schema, child.Name)} WHERE {cc} IS NOT NULL) v", c) { CommandTimeout = 60 };
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        var total = rd.GetInt64(0); var hit = rd.IsDBNull(1) ? 0 : Convert.ToInt64(rd.GetValue(1));
        return total == 0 ? null : Math.Round(100.0 * hit / total, 1);
    }
}

/// <summary>Saved decisions: approved or rejected relationships and approved business keys, per source database.</summary>
public sealed class EtlStore
{
    private readonly AppDbContext _db;
    public EtlStore(AppDbContext db) { _db = db; }
    public static string ScopeOf(string? database) => (database ?? "").Trim().ToLowerInvariant();

    public Task<List<EtlRelationship>> RelationsAsync(string scope, CancellationToken ct) => _db.EtlRelationships.AsNoTracking().Where(r => r.Scope == scope).ToListAsync(ct);

    public async Task DecideRelationAsync(string scope, RelationInfo r, string status, string kind, string? note, string? user, CancellationToken ct)
    {
        var cols = string.Join(",", r.ChildColumns);
        var row = await _db.EtlRelationships.FirstOrDefaultAsync(x => x.Scope == scope && x.ChildTable == r.ChildTable && x.ParentTable == r.ParentTable && x.ChildColumns == cols, ct);
        if (row is null) { row = new EtlRelationship { Scope = scope, ChildTable = r.ChildTable, ChildColumns = cols, ParentTable = r.ParentTable, ParentColumns = string.Join(",", r.ParentColumns) }; _db.EtlRelationships.Add(row); }
        row.Status = status; row.Kind = kind; row.Note = note; row.DecidedBy = user; row.DecidedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<Dictionary<string, string[]>> KeysAsync(string scope, CancellationToken ct) =>
        (await _db.EtlKeyProfiles.AsNoTracking().Where(k => k.Scope == scope).ToListAsync(ct)).ToDictionary(k => k.TableName, k => k.Columns.Split(','), StringComparer.OrdinalIgnoreCase);

    public async Task SetKeyAsync(string scope, string table, string[] columns, string? user, CancellationToken ct)
    {
        var row = await _db.EtlKeyProfiles.FirstOrDefaultAsync(k => k.Scope == scope && k.TableName == table, ct);
        if (columns.Length == 0) { if (row is not null) { _db.EtlKeyProfiles.Remove(row); await _db.SaveChangesAsync(ct); } return; }
        if (row is null) { row = new EtlKeyProfile { Scope = scope, TableName = table }; _db.EtlKeyProfiles.Add(row); }
        row.Columns = string.Join(",", columns); row.DecidedBy = user; row.DecidedUtc = DateTime.UtcNow; await _db.SaveChangesAsync(ct);
    }
}
