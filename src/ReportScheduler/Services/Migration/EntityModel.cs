using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReportScheduler.Services.Migration;

/// <summary>
/// How a child table finds its parent. The parent is matched by its business key (for example UserName), never by the Id, because the Ids differ between databases.
/// </summary>
public sealed class ParentDef
{
    public string Table { get; set; } = "";
    /// <summary>The column in the child that holds the parent's Id (for example UserId).</summary>
    public string Column { get; set; } = "";
    /// <summary>The parent's Id column. Left empty, the parent's single-column primary key is used.</summary>
    public string? ParentColumn { get; set; }
    /// <summary>The parent's business key (for example UserName).</summary>
    public string[] Key { get; set; } = Array.Empty<string>();
}

public sealed class EntityDef
{
    public string Name { get; set; } = "";
    public string Table { get; set; } = "";
    /// <summary>The business key that identifies a row in both databases (for example UserName). Not the Id.</summary>
    public string[] Key { get; set; } = Array.Empty<string>();
    public ParentDef? Parent { get; set; }
    /// <summary>Columns that are expected to differ and must not be reported (for example ModifiedDate).</summary>
    public string[] Ignore { get; set; } = Array.Empty<string>();
    /// <summary>Compare ids that point at other tables too. Off by default: those ids differ between databases even when the data is the same.</summary>
    public bool CompareIdColumns { get; set; }
    /// <summary>Compare CreatedBy / CreatedDate / ModifiedBy / ModifiedDate style columns. Off by default for the same reason.</summary>
    public bool CompareAuditColumns { get; set; }
}

public sealed class ModuleDef
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public List<EntityDef> Entities { get; set; } = new();
}

/// <summary>
/// Starting points for the Znode modules. They are written from the usual Znode table names and are meant to be checked and edited: an entity whose table or column
/// is not found is skipped with a message that lists the real column names, so a wrong guess never produces a wrong comparison.
/// </summary>
public static class ModulePresets
{
    public static List<ModuleDef> Znode() => new()
    {
        new() { Name = "Znode · Users", Description = "Customer and admin accounts, matched by user name. Related rows are matched through the user, not through UserId.", Entities =
        {
            new() { Name = "Users", Table = "ZnodeUser", Key = new[] { "UserName" } },
            new() { Name = "User portals", Table = "ZnodeUserPortal", Parent = new() { Table = "ZnodeUser", Column = "UserId", Key = new[] { "UserName" } } },
            new() { Name = "User addresses", Table = "ZnodeUserAddress", Parent = new() { Table = "ZnodeUser", Column = "UserId", Key = new[] { "UserName" } } },
        } },
        new() { Name = "Znode · Stores", Description = "Stores (portals) matched by store name, with their catalog links.", Entities =
        {
            new() { Name = "Stores", Table = "ZnodePortal", Key = new[] { "StoreName" } },
            new() { Name = "Store catalogs", Table = "ZnodePortalCatalog", Parent = new() { Table = "ZnodePortal", Column = "PortalId", Key = new[] { "StoreName" } } },
        } },
        new() { Name = "Znode · Catalog", Description = "Catalogs matched by catalog name; categories matched by category code.", Entities =
        {
            new() { Name = "Catalogs", Table = "ZnodePimCatalog", Key = new[] { "CatalogName" } },
            new() { Name = "Categories", Table = "ZnodePimCategory", Key = new[] { "CategoryCode" } },
        } },
        new() { Name = "Znode · Orders", Description = "Orders matched by order number, with their line items.", Entities =
        {
            new() { Name = "Orders", Table = "ZnodeOmsOrder", Key = new[] { "OrderNumber" } },
            new() { Name = "Order details", Table = "ZnodeOmsOrderDetails", Parent = new() { Table = "ZnodeOmsOrder", Column = "OmsOrderId", Key = new[] { "OrderNumber" } } },
        } },
    };
}

public enum ValueKind { Text, Number, Float, DateTime, DateTimeOffset, Date, Time, Binary, Xml, Unsupported }

public static class ValueKinds
{
    public static ValueKind Of(string type) => type.ToLowerInvariant() switch
    {
        "char" or "varchar" or "nchar" or "nvarchar" or "uniqueidentifier" => ValueKind.Text,
        "tinyint" or "smallint" or "int" or "bigint" or "bit" or "decimal" or "numeric" or "money" or "smallmoney" => ValueKind.Number,
        "float" or "real" => ValueKind.Float,
        "datetime" or "datetime2" or "smalldatetime" => ValueKind.DateTime,
        "datetimeoffset" => ValueKind.DateTimeOffset,
        "date" => ValueKind.Date,
        "time" => ValueKind.Time,
        "binary" or "varbinary" => ValueKind.Binary,
        "xml" => ValueKind.Xml,
        _ => ValueKind.Unsupported      // text, ntext, image, timestamp, sql_variant, geography, geometry, hierarchyid
    };

    /// <summary>T-SQL that turns a column into text in one fixed format, so the same value gives the same text on every server and edition.</summary>
    public static string Text(string alias, ColumnInfo c) => TextOf(alias + "." + SchemaSnapshot.Q(c.Name), c);

    /// <summary>The same fixed text format for any expression of the given column type.</summary>
    public static string TextOf(string col, ColumnInfo c)
    {
        return Of(c.Type) switch
        {
            ValueKind.Text or ValueKind.Number or ValueKind.Xml => $"CONVERT(nvarchar(max), {col})",
            ValueKind.Float => $"CONVERT(nvarchar(64), CONVERT(float, {col}), 3)",
            ValueKind.DateTime => $"CONVERT(nvarchar(30), CONVERT(datetime2(3), {col}), 126)",
            ValueKind.DateTimeOffset => $"CONVERT(nvarchar(40), {col}, 127)",
            ValueKind.Date => $"CONVERT(nvarchar(10), {col}, 23)",
            ValueKind.Time => $"CONVERT(nvarchar(16), CONVERT(time(3), {col}), 114)",
            ValueKind.Binary => $"CONVERT(nvarchar(max), {col}, 1)",
            _ => "N''"
        };
    }
}

public sealed class EntityPlan
{
    public string Name { get; init; } = "";
    public TableInfo Src { get; init; } = null!;
    public TableInfo Dst { get; init; } = null!;
    public TableInfo? SrcParent { get; init; }
    public TableInfo? DstParent { get; init; }
    public string[] OwnKey { get; init; } = Array.Empty<string>();
    public string[] ParentKey { get; init; } = Array.Empty<string>();
    public string? Fk { get; init; }
    public string? ParentPk { get; init; }
    public List<ColumnInfo> Data { get; } = new();
    public List<string> Ignored { get; } = new();
    /// <summary>A child without a business key of its own: its rows are told apart by their content, so they can be new or missing but never "changed".</summary>
    public bool KeyIsHash => OwnKey.Length == 0 && Parent;
    public bool Parent => SrcParent is not null;
    public int KeyParts => ParentKey.Length + OwnKey.Length;
    public List<ColumnInfo> Insertable { get; } = new();
}

public sealed record PlanResult(EntityPlan? Plan, string? Error);

public static class EntityPlanner
{
    private static readonly Regex AuditName = new(@"^(created|modified|updated|inserted|changed)(by|date|on|utc|time|at|datetime)?$|^(createdate|moddate|lastmodified|lastupdated|dateupdated|datecreated|datemodified)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public const int MaxDataColumns = 120;

    private static string? Real(TableInfo t, string name) => t.Columns.FirstOrDefault(c => c.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase))?.Name;
    private static string Cols(TableInfo t) => string.Join(", ", t.Columns.Take(40).Select(c => c.Name)) + (t.Columns.Count > 40 ? ", …" : "");

    public static PlanResult Plan(EntityDef e, SchemaSnapshot src, SchemaSnapshot dst)
    {
        var s = src.Find(e.Table); var d = dst.Find(e.Table);
        if (s is null && d is null) return new(null, $"Table {e.Table} was not found in the source or the destination.");
        if (s is null) return new(null, $"Table {e.Table} was not found in the source.");
        if (d is null) return new(null, $"Table {e.Table} does not exist in the destination yet (it is a schema difference).");

        TableInfo? sp = null, dp = null; string? fk = null, ppk = null; var pkey = Array.Empty<string>();
        if (e.Parent is { } p)
        {
            sp = src.Find(p.Table); dp = dst.Find(p.Table);
            if (sp is null || dp is null) return new(null, $"The parent table {p.Table} was not found in the {(sp is null ? "source" : "destination")}.");
            fk = Real(s, p.Column); if (fk is null || Real(d, p.Column) is null) return new(null, $"{e.Table} has no column {p.Column}. Its columns: {Cols(s)}.");
            if (p.Key.Length == 0) return new(null, $"Say which column identifies the parent {p.Table} (for example UserName).");
            var pk = new List<string>();
            foreach (var k in p.Key) { var rs = Real(sp, k); var rd = Real(dp, k); if (rs is null || rd is null) return new(null, $"{p.Table} has no column {k}. Its columns: {Cols(sp)}."); pk.Add(rs); }
            pkey = pk.ToArray();
            ppk = !string.IsNullOrWhiteSpace(p.ParentColumn) ? Real(sp, p.ParentColumn) : sp.PrimaryKey.Length == 1 ? sp.PrimaryKey[0] : null;
            if (ppk is null || Real(dp, ppk) is null) return new(null, $"Say which column of {p.Table} holds its Id ({p.Column} points at it); its primary key is not a single column.");
        }
        var own = new List<string>();
        foreach (var k in e.Key.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            var rs = Real(s, k); var rd = Real(d, k);
            if (rs is null || rd is null) return new(null, $"{e.Table} has no column {k}. Its columns: {Cols(s)}.");
            own.Add(rs);
        }
        if (own.Count == 0 && sp is null) return new(null, $"{e.Name}: say which column identifies a row in both databases (for example UserName). The Id cannot be used, it differs between the databases.");

        var plan = new EntityPlan { Name = e.Name, Src = s, Dst = d, SrcParent = sp, DstParent = dp, OwnKey = own.ToArray(), ParentKey = pkey, Fk = fk, ParentPk = ppk };
        var fkCols = src.ForeignKeys.Where(f => f.Table.Equals(s.Full, StringComparison.OrdinalIgnoreCase)).SelectMany(f => f.Columns).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ignore = e.Ignore.Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dcols = d.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var c in s.Columns)
        {
            string? why = null;
            if (own.Contains(c.Name, StringComparer.OrdinalIgnoreCase)) why = "business key";
            else if (fk is not null && c.Name.Equals(fk, StringComparison.OrdinalIgnoreCase)) why = "points at the parent (matched through its business key)";
            else if (ignore.Contains(c.Name)) why = "ignored by you";
            else if (!dcols.ContainsKey(c.Name)) why = "not in the destination";
            else if (c.Identity) why = "identity (differs between databases)";
            else if (c.Computed) why = "computed";
            else if (ValueKinds.Of(c.Type) == ValueKind.Unsupported) why = $"type {c.Type} cannot be compared";
            else if (!e.CompareAuditColumns && AuditName.IsMatch(c.Name)) why = "audit column (switch on to compare)";
            else if (!e.CompareIdColumns && fkCols.Contains(c.Name)) why = "id of another table (switch on to compare)";

            if (why is not null) { if (why != "business key") plan.Ignored.Add($"{c.Name} ({why})"); }
            else if (plan.Data.Count >= MaxDataColumns) plan.Ignored.Add($"{c.Name} (more than {MaxDataColumns} columns)");
            else plan.Data.Add(c);

            if (!c.Identity && !c.Computed && ValueKinds.Of(c.Type) != ValueKind.Unsupported && dcols.ContainsKey(c.Name) && !c.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase)) plan.Insertable.Add(c);
        }
        return new(plan, null);
    }
}

/// <summary>Builds the read-only SQL the tool runs on each database. Every identifier comes from the catalog of that database (never from the request text), and every value is a parameter.</summary>
public static class EntitySql
{
    private const string Null = "N'~null~'";
    public static string KeyExpr(string alias, string column, TableInfo t) => $"ISNULL({ValueKinds.Text(alias, t.Columns.First(c => c.Name.Equals(column, StringComparison.OrdinalIgnoreCase)))}, {Null})";

    public static string HashExpr(EntityPlan p, TableInfo t)
    {
        if (p.Data.Count == 0) return "N''";
        var parts = new List<string>();
        foreach (var c in p.Data) { var col = t.Columns.First(x => x.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase)); parts.Add($"ISNULL({ValueKinds.Text("c", col)}, {Null})"); }
        // CONCAT needs at least two arguments, so a table with a single compared column gets a closing separator too
        return $"CONVERT(char(64), HASHBYTES('SHA2_256', CONCAT({string.Join(", N'|', ", parts)}, N'|')), 2)";
    }

    private static string From(EntityPlan p, bool destination)
    {
        var t = destination ? p.Dst : p.Src; var pt = destination ? p.DstParent : p.SrcParent;
        var sql = $"FROM {SchemaSnapshot.Q(t.Schema, t.Name)} c";
        if (pt is not null) sql += $" JOIN {SchemaSnapshot.Q(pt.Schema, pt.Name)} p ON c.{SchemaSnapshot.Q(p.Fk!)} = p.{SchemaSnapshot.Q(p.ParentPk!)}";
        return sql;
    }

    public static List<string> KeyExprs(EntityPlan p, bool destination)
    {
        var t = destination ? p.Dst : p.Src; var pt = destination ? p.DstParent : p.SrcParent;
        var list = new List<string>();
        foreach (var k in p.ParentKey) list.Add(KeyExpr("p", k, pt!));
        foreach (var k in p.OwnKey) list.Add(KeyExpr("c", k, t));
        return list;
    }

    /// <summary>One row per record: its key parts, then a hash of every compared column.</summary>
    public static string Hashes(EntityPlan p, bool destination, int cap)
    {
        var keys = KeyExprs(p, destination).Select((k, i) => $"{k} AS k{i}");
        return $"SELECT TOP ({cap + 1}) {string.Join(", ", keys)}, {HashExpr(p, destination ? p.Dst : p.Src)} AS h {From(p, destination)}";
    }

    /// <summary>The rows with these keys (and, for children told apart by content, these hashes).</summary>
    public static (string Where, List<(string Name, string Value)> Params) Filter(EntityPlan p, bool destination, IReadOnlyList<(string[] Parts, string Hash)> keys)
    {
        var exprs = KeyExprs(p, destination); var ps = new List<(string, string)>(); var ors = new List<string>(); var n = 0;
        foreach (var (parts, hash) in keys)
        {
            var ands = new List<string>();
            for (var i = 0; i < exprs.Count; i++) { var name = "@p" + n++; ps.Add((name, parts[i])); ands.Add($"{exprs[i]} = {name}"); }
            if (p.KeyIsHash) { var name = "@p" + n++; ps.Add((name, hash)); ands.Add($"{HashExpr(p, destination ? p.Dst : p.Src)} = {name}"); }
            ors.Add("(" + string.Join(" AND ", ands) + ")");
        }
        return ("WHERE " + (ors.Count == 0 ? "1 = 0" : string.Join(" OR ", ors)), ps);
    }

    /// <summary>Column values as text for the rows that differ, to show which column changed.</summary>
    public static (string Sql, List<(string Name, string Value)> Params) Details(EntityPlan p, bool destination, IReadOnlyList<(string[] Parts, string Hash)> keys)
    {
        var t = destination ? p.Dst : p.Src;
        var k = KeyExprs(p, destination).Select((x, i) => $"{x} AS k{i}");
        var v = p.Data.Select((c, i) => $"{ValueKinds.Text("c", t.Columns.First(x => x.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase)))} AS v{i}");
        var (where, ps) = Filter(p, destination, keys);
        return ($"SELECT {string.Join(", ", k.Concat(v))} {From(p, destination)} {where}", ps);
    }

    /// <summary>Whole source rows (and the parent's business key) for building an INSERT or UPDATE script.</summary>
    public static (string Sql, List<(string Name, string Value)> Params) Rows(EntityPlan p, IReadOnlyList<(string[] Parts, string Hash)> keys)
    {
        var cols = p.Insertable.Select(c => "c." + SchemaSnapshot.Q(c.Name));
        var kx = KeyExprs(p, false).Select((k, i) => $"{k} AS __k{i}");
        var (where, ps) = Filter(p, false, keys);
        var sel = string.Join(", ", cols.Concat(kx));
        return ($"SELECT {sel} {From(p, false)} {where}", ps);
    }
}

/// <summary>Turns a value read from SQL Server into T-SQL text for a script.</summary>
public static class SqlLiteral
{
    public static string Format(object? v, string sqlType)
    {
        if (v is null or DBNull) return "NULL";
        var kind = ValueKinds.Of(sqlType);
        switch (v)
        {
            case bool b: return b ? "1" : "0";
            case byte or short or int or long: return Convert.ToString(v, CultureInfo.InvariantCulture)!;
            case decimal m: return m.ToString(CultureInfo.InvariantCulture);
            case float f: return f.ToString("R", CultureInfo.InvariantCulture);
            case double dbl: return dbl.ToString("R", CultureInfo.InvariantCulture);
            case Guid g: return $"'{g:D}'";
            case DateTime dt:
                if (kind == ValueKind.Date) return $"'{dt:yyyy-MM-dd}'";
                // datetime only accepts three decimals and smalldatetime none; a longer literal fails with a conversion error
                return sqlType.ToLowerInvariant() switch { "datetime" => $"'{dt:yyyy-MM-ddTHH:mm:ss.fff}'", "smalldatetime" => $"'{dt:yyyy-MM-ddTHH:mm:ss}'", _ => $"'{dt:yyyy-MM-ddTHH:mm:ss.fffffff}'" };
            case DateTimeOffset dto: return $"'{dto:yyyy-MM-ddTHH:mm:ss.fffffffzzz}'";
            case TimeSpan ts: return $"'{ts:hh\\:mm\\:ss\\.fffffff}'";
            case DateOnly d: return $"'{d:yyyy-MM-dd}'";
            case byte[] bytes: return bytes.Length == 0 ? "0x" : "0x" + Convert.ToHexString(bytes);
            case string s: return (kind == ValueKind.Text && sqlType.StartsWith("n", StringComparison.OrdinalIgnoreCase) || kind == ValueKind.Xml ? "N'" : "N'") + s.Replace("'", "''") + "'";
            default: return "N'" + Convert.ToString(v, CultureInfo.InvariantCulture)?.Replace("'", "''") + "'";
        }
    }
}

public sealed record RecordKey(string[] Parts, string Hash);

public sealed class SideData
{
    /// <summary>normalised key -> (original key parts, hash, how many rows share it)</summary>
    public Dictionary<string, (string[] Parts, string Hash, int Count)> Rows { get; } = new(StringComparer.Ordinal);
    public long Total { get; set; }
    public int DuplicateKeys { get; set; }

    public static string Normalise(string[] parts, string hash, bool keyIsHash) =>
        string.Join("\u001f", parts.Select(x => x.Trim().ToUpperInvariant())) + (keyIsHash ? "\u001e" + hash : "");

    public void Add(string[] parts, string hash, bool keyIsHash)
    {
        Total++;
        var key = Normalise(parts, hash, keyIsHash);
        if (Rows.TryGetValue(key, out var e)) { Rows[key] = (e.Parts, e.Hash, e.Count + 1); if (!keyIsHash) DuplicateKeys++; }
        else Rows[key] = (parts, hash, 1);
    }
}

public sealed record RecordDiff(string[] Key, List<string> Columns);
public sealed class MergeResult
{
    public int Same, Changed, OnlyInSource, OnlyInDestination;
    public List<RecordKey> NewInSource { get; } = new();
    public List<RecordKey> NewInDestination { get; } = new();
    public List<RecordKey> ChangedKeys { get; } = new();
}

public static class RecordMerge
{
    /// <summary>Matches rows by business key: in both and equal, in both but different, only in the source (to migrate), only in the destination (created there since).</summary>
    public static MergeResult Compare(SideData s, SideData d, int sampleCap)
    {
        var r = new MergeResult();
        foreach (var (k, a) in s.Rows)
        {
            if (!d.Rows.TryGetValue(k, out var b))
            { r.OnlyInSource += a.Count; if (r.NewInSource.Count < sampleCap) r.NewInSource.Add(new(a.Parts, a.Hash)); continue; }
            if (a.Hash == b.Hash && a.Count == b.Count) { r.Same += a.Count; continue; }
            if (a.Count != b.Count && a.Hash == b.Hash) { r.OnlyInSource += Math.Max(0, a.Count - b.Count); r.OnlyInDestination += Math.Max(0, b.Count - a.Count); r.Same += Math.Min(a.Count, b.Count); continue; }
            r.Changed++; if (r.ChangedKeys.Count < sampleCap) r.ChangedKeys.Add(new(a.Parts, a.Hash));
        }
        foreach (var (k, b) in d.Rows)
            if (!s.Rows.ContainsKey(k)) { r.OnlyInDestination += b.Count; if (r.NewInDestination.Count < sampleCap) r.NewInDestination.Add(new(b.Parts, b.Hash)); }
        return r;
    }
}

/// <summary>Writes INSERT and UPDATE scripts from source rows. Text only: the tool never runs them.</summary>
public static class MigrationScriptBuilder
{
    public static string Insert(EntityPlan p, string destDatabase, List<Dictionary<string, object?>> rows, string[][] parentKeys)
    {
        var sb = new StringBuilder();
        var cols = p.Insertable.Select(c => c.Name).ToList();
        var other = p.Src.Columns.Where(c => !c.Identity).Select(c => c.Name).Count();
        sb.AppendLine($"-- New records for {p.Name} ({p.Dst.Full}) taken from the source, matched by business key. Generated by VishAi; review, then run it yourself.");
        sb.AppendLine($"-- Destination database: [{destDatabase.Replace("]", "]]")}]. {rows.Count:N0} row(s).");
        if (p.Parent) sb.AppendLine($"-- {p.Fk} is looked up from {p.DstParent!.Full} by ({string.Join(", ", p.ParentKey)}). A row whose parent does not exist yet is skipped by the NOT NULL check or fails: migrate the parent first.");
        var idLike = p.Ignored.Where(i => i.Contains("id of another table")).ToList();
        if (idLike.Count > 0) sb.AppendLine($"-- Check these columns: they hold ids of other tables and are copied as they are in the source: {string.Join(", ", idLike.Select(i => i[..i.IndexOf(' ')]))}.");
        sb.AppendLine("SET XACT_ABORT ON;"); sb.AppendLine("BEGIN TRANSACTION;");
        for (var r = 0; r < rows.Count; r++)
        {
            var vals = new List<string>();
            foreach (var c in p.Insertable)
            {
                if (p.Fk is not null && c.Name.Equals(p.Fk, StringComparison.OrdinalIgnoreCase)) { vals.Add(ParentLookup(p, parentKeys[r])); continue; }
                vals.Add(SqlLiteral.Format(rows[r].GetValueOrDefault(c.Name), c.Type));
            }
            sb.AppendLine($"INSERT INTO {SchemaSnapshot.Q(p.Dst.Schema, p.Dst.Name)} ({string.Join(", ", cols.Select(SchemaSnapshot.Q))}) VALUES ({string.Join(", ", vals)});");
        }
        sb.AppendLine("-- Check the row count, then run COMMIT TRANSACTION; or ROLLBACK TRANSACTION;");
        sb.AppendLine("-- COMMIT TRANSACTION;");
        return sb.ToString();
    }

    public static string Update(EntityPlan p, string destDatabase, List<Dictionary<string, object?>> rows, string[][] parentKeys, List<string[]> ownKeys)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"-- Changed records for {p.Name} ({p.Dst.Full}): values from the source, matched by business key. Generated by VishAi; review, then run it yourself.");
        sb.AppendLine($"-- Destination database: [{destDatabase.Replace("]", "]]")}]. {rows.Count:N0} row(s). Compared columns only; ignored columns are left alone.");
        sb.AppendLine("SET XACT_ABORT ON;"); sb.AppendLine("BEGIN TRANSACTION;");
        for (var r = 0; r < rows.Count; r++)
        {
            var sets = p.Data.Select(c => $"c.{SchemaSnapshot.Q(c.Name)} = {SqlLiteral.Format(rows[r].GetValueOrDefault(c.Name), c.Type)}").ToList();
            if (sets.Count == 0) continue;
            var where = new List<string>();
            for (var i = 0; i < p.ParentKey.Length; i++) where.Add($"p.{SchemaSnapshot.Q(p.ParentKey[i])} = N'{parentKeys[r][i].Replace("'", "''")}'");
            for (var i = 0; i < p.OwnKey.Length; i++) where.Add($"c.{SchemaSnapshot.Q(p.OwnKey[i])} = N'{ownKeys[r][i].Replace("'", "''")}'");
            var from = $"FROM {SchemaSnapshot.Q(p.Dst.Schema, p.Dst.Name)} c" + (p.Parent ? $" JOIN {SchemaSnapshot.Q(p.DstParent!.Schema, p.DstParent.Name)} p ON c.{SchemaSnapshot.Q(p.Fk!)} = p.{SchemaSnapshot.Q(p.ParentPk!)}" : "");
            sb.AppendLine($"UPDATE c SET {string.Join(", ", sets)} {from} WHERE {string.Join(" AND ", where)};");
        }
        sb.AppendLine("-- Check the row counts, then run COMMIT TRANSACTION; or ROLLBACK TRANSACTION;");
        sb.AppendLine("-- COMMIT TRANSACTION;");
        return sb.ToString();
    }

    private static string ParentLookup(EntityPlan p, string[] key)
    {
        var where = string.Join(" AND ", p.ParentKey.Select((k, i) => $"pp.{SchemaSnapshot.Q(k)} = N'{key[i].Replace("'", "''")}'"));
        return $"(SELECT TOP (1) pp.{SchemaSnapshot.Q(p.ParentPk!)} FROM {SchemaSnapshot.Q(p.DstParent!.Schema, p.DstParent.Name)} pp WHERE {where})";
    }
}
