using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Migration;

public sealed class MappedCol
{
    public ColumnInfo S { get; init; } = null!;
    public ColumnInfo D { get; init; } = null!;
    public string? Transform { get; init; }
    public string Name => D.Name;
}

/// <summary>A child column that points at a parent whose ids are being remapped: its new value is looked up on the destination through the parent's business key.</summary>
public sealed class FkTranslation
{
    public int Index { get; init; }
    public MappedCol Col { get; init; } = null!;
    public TableInfo ParentSrc { get; init; } = null!;
    public TableInfo ParentDst { get; init; } = null!;
    public string ParentSrcRefColumn { get; init; } = "";
    public string ParentDstIdColumn { get; init; } = "";
    public List<(string Src, string Dst, ColumnInfo SrcCol, ColumnInfo DstCol)> NaturalKey { get; init; } = new();
    public string Alias => "p" + Index;
}

public sealed class TableJob
{
    public TablePlan Plan { get; init; } = null!;
    public TableInfo Src { get; init; } = null!;
    public TableInfo Dst { get; init; } = null!;
    public List<MappedCol> Cols { get; } = new();
    public List<MappedCol> KeyCols { get; } = new();
    public List<MappedCol> MatchCols { get; } = new();
    public MappedCol? IdentityCol { get; set; }
    public bool Remap { get; set; }
    public List<FkTranslation> Translations { get; } = new();
    public List<string> Warnings { get; } = new();
    public string SrcQ => SchemaSnapshot.Q(Src.Schema, Src.Name);
    public string DstQ => SchemaSnapshot.Q(Dst.Schema, Dst.Name);
    /// <summary>Columns written on insert: everything except a remapped identity (the destination generates it).</summary>
    public IEnumerable<MappedCol> InsertCols => Remap && IdentityCol is not null ? Cols.Where(c => c != IdentityCol) : Cols;
    /// <summary>Columns an UPDATE may change: never the match key and never the identity.</summary>
    public IEnumerable<MappedCol> UpdateCols => Cols.Where(c => c != IdentityCol && !MatchCols.Contains(c) && !KeyCols.Contains(c));
    public bool CanCompareForUpdate => UpdateCols.All(c => ValueKinds.Of(c.D.Type) != ValueKind.Xml);
}

public sealed record JobResult(TableJob? Job, string? Error);

public static class JobBuilder
{
    public static JobResult Build(TablePlan plan, SchemaSnapshot src, SchemaSnapshot dst, IReadOnlyDictionary<string, TablePlan> allPlans)
    {
        var s = src.Find(plan.Table); if (s is null) return new(null, $"{plan.Table}: not found on the source.");
        var d = dst.Find(string.IsNullOrWhiteSpace(plan.DestTable) ? plan.Table : plan.DestTable); if (d is null) return new(null, $"{plan.Table}: not found on the destination (this tool never creates tables).");
        var job = new TableJob { Plan = plan, Src = s, Dst = d, Remap = plan.Identity == IdentityModes.Remap };
        var scols = s.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase); var dcols = d.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        var maps = plan.Columns.Count > 0 ? plan.Columns : s.Columns.Where(c => !c.Computed && !c.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase) && dcols.ContainsKey(c.Name)).Select(c => new ColumnMap { Source = c.Name, Dest = c.Name }).ToList();
        foreach (var m in maps)
        {
            if (!scols.TryGetValue(m.Source, out var sc)) return new(null, $"{plan.Table}: source column {m.Source} does not exist.");
            if (!dcols.TryGetValue(m.Dest, out var dc)) return new(null, $"{plan.Table}: destination column {m.Dest} does not exist.");
            if (dc.Computed) return new(null, $"{plan.Table}: destination column {m.Dest} is computed and cannot be written.");
            if (ValueKinds.Of(sc.Type) == ValueKind.Unsupported || ValueKinds.Of(dc.Type) == ValueKind.Unsupported) return new(null, $"{plan.Table}: column {m.Source} has a type ({sc.Type}) that this tool does not migrate. Leave it out of the mapping.");
            if (!TransformSql.IsValid(m.Transform)) return new(null, $"{plan.Table}: the transform '{m.Transform}' on {m.Source} is not understood. Use trim, upper, lower, default:<value> or constant:<value>.");
            job.Cols.Add(new MappedCol { S = sc, D = dc, Transform = string.IsNullOrWhiteSpace(m.Transform) ? null : m.Transform });
        }
        if (job.Cols.Count == 0) return new(null, $"{plan.Table}: no columns are mapped.");
        if (job.Cols.GroupBy(c => c.D.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) return new(null, $"{plan.Table}: two source columns are mapped to the same destination column.");

        var keyNames = plan.Key.Length > 0 ? plan.Key : s.PrimaryKey;
        if (keyNames.Length == 0) return new(null, $"{plan.Table}: it has no primary key and the plan names no key. A unique key is needed for batching, resume and reconciliation.");
        foreach (var k in keyNames)
        {
            var mc = job.Cols.FirstOrDefault(c => c.S.Name.Equals(k, StringComparison.OrdinalIgnoreCase));
            if (mc is null) return new(null, $"{plan.Table}: key column {k} is not part of the mapping.");
            if (mc.S.Nullable) return new(null, $"{plan.Table}: key column {k} allows NULL, so it cannot order batches.");
            if (ValueKinds.Of(mc.S.Type) is ValueKind.Xml or ValueKind.Binary && mc.S.MaxLength < 0) return new(null, $"{plan.Table}: key column {k} has a type that cannot be used as a key.");
            job.KeyCols.Add(mc);
        }
        if (plan.Mode == Incremental.Filter && FilterGuard.Check(plan.Filter) is { } fe) return new(null, $"{plan.Table}: {fe}");
        if (plan.Mode == Incremental.ModifiedDate && s.Columns.FirstOrDefault(c => c.Name.Equals(plan.Column, StringComparison.OrdinalIgnoreCase)) is { } dcol && ValueKinds.Of(dcol.Type) is not (ValueKind.DateTime))
            return new(null, $"{plan.Table}: selecting by a modified date needs a datetime, smalldatetime or datetime2 column; {plan.Column} is {dcol.Type}.");
        if (plan.Mode == Incremental.PkRange && job.KeyCols.Count != 1) return new(null, $"{plan.Table}: selecting by key range needs a single-column key.");
        job.IdentityCol = job.Cols.FirstOrDefault(c => c.D.Identity);
        if (job.Remap)
        {
            if (job.IdentityCol is null) return new(null, $"{plan.Table}: it has no identity column on the destination, so there is nothing to remap. Use 'preserve'.");
            foreach (var nk in plan.NaturalKey)
            {
                var mc = job.Cols.FirstOrDefault(c => c.S.Name.Equals(nk, StringComparison.OrdinalIgnoreCase));
                if (mc is null) return new(null, $"{plan.Table}: natural key column {nk} is not part of the mapping.");
                job.MatchCols.Add(mc);
            }
        }
        else job.MatchCols.AddRange(job.KeyCols.Select(k => job.Cols.First(c => c.S.Name.Equals(k.S.Name, StringComparison.OrdinalIgnoreCase))));

        // children of a remapped parent: look the new parent id up through the parent's business key
        var idx = 0;
        foreach (var fk in src.ForeignKeys.Where(f => f.Table.Equals(s.Full, StringComparison.OrdinalIgnoreCase) && f.Columns.Length == 1))
        {
            if (!allPlans.TryGetValue(fk.RefTable, out var pp) || pp.Identity != IdentityModes.Remap) continue;
            var col = job.Cols.FirstOrDefault(c => c.S.Name.Equals(fk.Columns[0], StringComparison.OrdinalIgnoreCase)); if (col is null) continue;
            var ps = src.Find(pp.Table); var pd = dst.Find(string.IsNullOrWhiteSpace(pp.DestTable) ? pp.Table : pp.DestTable); if (ps is null || pd is null) return new(null, $"{plan.Table}: the parent {fk.RefTable} is not available on both sides.");
            var pid = pd.Columns.FirstOrDefault(c => c.Identity); if (pid is null) continue;
            var t = new FkTranslation { Index = idx++, Col = col, ParentSrc = ps, ParentDst = pd, ParentSrcRefColumn = fk.RefColumns[0], ParentDstIdColumn = pid.Name };
            foreach (var nk in pp.NaturalKey)
            {
                var psc = ps.Columns.FirstOrDefault(c => c.Name.Equals(nk, StringComparison.OrdinalIgnoreCase)); var pdc = pd.Columns.FirstOrDefault(c => c.Name.Equals(nk, StringComparison.OrdinalIgnoreCase));
                if (psc is null || pdc is null) return new(null, $"{plan.Table}: the parent {fk.RefTable} has no natural key column {nk}.");
                t.NaturalKey.Add((psc.Name, pdc.Name, psc, pdc));
            }
            job.Translations.Add(t);
        }
        return new(job, null);
    }
}

public static class TransformSql
{
    private static readonly Regex Numeric = new(@"^-?\d{1,38}(\.\d{1,18})?$", RegexOptions.Compiled);
    public static bool IsValid(string? t) =>
        string.IsNullOrWhiteSpace(t) || t is "trim" or "upper" or "lower" || ((t.StartsWith("default:") || t.StartsWith("constant:")) && t.Length > 8 && t.Length < 400 && !t.Any(c => c < ' '));

    private static string Literal(string v) => Numeric.IsMatch(v) ? v : "N'" + v.Replace("'", "''") + "'";

    public static string Apply(string? transform, string expr, ColumnInfo dest)
    {
        if (string.IsNullOrWhiteSpace(transform)) return expr;
        var kind = ValueKinds.Of(dest.Type);
        return transform switch
        {
            "trim" => kind == ValueKind.Text ? $"LTRIM(RTRIM({expr}))" : expr,
            "upper" => kind == ValueKind.Text ? $"UPPER({expr})" : expr,
            "lower" => kind == ValueKind.Text ? $"LOWER({expr})" : expr,
            _ when transform.StartsWith("default:") => $"ISNULL({expr}, CAST({Literal(transform[8..])} AS {dest.Display}))",
            _ when transform.StartsWith("constant:") => $"CAST({Literal(transform[9..])} AS {dest.Display})",
            _ => expr
        };
    }
}

/// <summary>Key values as text, so a checkpoint survives in a table and comes back as the right SQL type.</summary>
public static class KeyCodec
{
    public static string Encode(object?[] values, IReadOnlyList<ColumnInfo> cols)
    {
        var parts = new string[values.Length];
        for (var i = 0; i < values.Length; i++) parts[i] = Format(values[i], cols[i]);
        return JsonSerializer.Serialize(parts);
    }

    public static string Format(object? v, ColumnInfo c) => v switch
    {
        null or DBNull => "",
        DateTime dt => dt.ToString("o", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("o", CultureInfo.InvariantCulture),
        byte[] b => "0x" + Convert.ToHexString(b),
        Guid g => g.ToString("D"),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        bool bo => bo ? "1" : "0",
        TimeSpan ts => ts.ToString("c", CultureInfo.InvariantCulture),
        IFormattable fm => fm.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    public static string[]? Decode(string? json) { if (string.IsNullOrEmpty(json)) return null; try { return JsonSerializer.Deserialize<string[]>(json); } catch (JsonException) { return null; } }

    public static SqlDbType SqlTypeOf(ColumnInfo c) => c.Type.ToLowerInvariant() switch
    {
        "tinyint" => SqlDbType.TinyInt, "smallint" => SqlDbType.SmallInt, "int" => SqlDbType.Int, "bigint" => SqlDbType.BigInt, "bit" => SqlDbType.Bit,
        "decimal" or "numeric" => SqlDbType.Decimal, "money" => SqlDbType.Money, "smallmoney" => SqlDbType.SmallMoney, "float" => SqlDbType.Float, "real" => SqlDbType.Real,
        "datetime" => SqlDbType.DateTime, "smalldatetime" => SqlDbType.SmallDateTime, "datetime2" => SqlDbType.DateTime2, "date" => SqlDbType.Date, "time" => SqlDbType.Time, "datetimeoffset" => SqlDbType.DateTimeOffset,
        "uniqueidentifier" => SqlDbType.UniqueIdentifier, "binary" => SqlDbType.Binary, "varbinary" => SqlDbType.VarBinary, "timestamp" or "rowversion" => SqlDbType.Binary,
        "char" => SqlDbType.Char, "varchar" => SqlDbType.VarChar, "nchar" => SqlDbType.NChar, _ => SqlDbType.NVarChar
    };

    public static SqlParameter Param(string name, string text, ColumnInfo c)
    {
        var t = SqlTypeOf(c); var p = new SqlParameter(name, t);
        switch (t)
        {
            case SqlDbType.TinyInt: p.Value = byte.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.SmallInt: p.Value = short.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.Int: p.Value = int.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.BigInt: p.Value = long.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.Bit: p.Value = text is "1" or "True" or "true"; break;
            case SqlDbType.Decimal: p.Value = decimal.Parse(text, CultureInfo.InvariantCulture); p.Precision = (byte)c.Precision; p.Scale = (byte)c.Scale; break;
            case SqlDbType.Money or SqlDbType.SmallMoney: p.Value = decimal.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.Float: p.Value = double.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.Real: p.Value = float.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.DateTime or SqlDbType.SmallDateTime or SqlDbType.DateTime2 or SqlDbType.Date: p.Value = DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind); if (t == SqlDbType.DateTime2) p.Scale = (byte)c.Scale; break;
            case SqlDbType.DateTimeOffset: p.Value = DateTimeOffset.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.Time: p.Value = TimeSpan.Parse(text, CultureInfo.InvariantCulture); break;
            case SqlDbType.UniqueIdentifier: p.Value = Guid.Parse(text); break;
            case SqlDbType.Binary or SqlDbType.VarBinary: p.Value = text.StartsWith("0x") ? Convert.FromHexString(text[2..]) : Convert.FromHexString(text); break;
            default: p.Value = text; p.Size = -1; break;
        }
        return p;
    }
}

public sealed class Where
{
    public string Sql { get; set; } = "";
    public List<SqlParameter> Params { get; } = new();
}

/// <summary>The statements that read the source. Identifiers come from the catalog; every value is a parameter.</summary>
public static class SourceSql
{
    public sealed record Bounds(string? LowerText, string? UpperText, string Mode);

    /// <summary>The "from" part: the table, with Change Tracking joined in when the run is incremental by Change Tracking and not a first load.</summary>
    public static string From(TableJob j, bool changeTrackingJoin)
    {
        var sb = new StringBuilder();
        if (changeTrackingJoin)
        {
            sb.Append($"CHANGETABLE(CHANGES {j.SrcQ}, @ctFrom) AS ct JOIN {j.SrcQ} AS t ON ");
            sb.Append(string.Join(" AND ", j.KeyCols.Select(k => $"ct.{SchemaSnapshot.Q(k.S.Name)} = t.{SchemaSnapshot.Q(k.S.Name)}")));
        }
        else sb.Append($"{j.SrcQ} AS t");
        foreach (var tr in j.Translations)
            sb.Append($" LEFT JOIN {SchemaSnapshot.Q(tr.ParentSrc.Schema, tr.ParentSrc.Name)} AS {tr.Alias} ON t.{SchemaSnapshot.Q(tr.Col.S.Name)} = {tr.Alias}.{SchemaSnapshot.Q(tr.ParentSrcRefColumn)}");
        return sb.ToString();
    }

    /// <summary>The select list in the staging table's column order: mapped columns (transformed), then the parent business-key columns used to translate remapped ids.</summary>
    public static string SelectList(TableJob j)
    {
        var parts = j.Cols.Select(c => $"{TransformSql.Apply(c.Transform, "t." + SchemaSnapshot.Q(c.S.Name), c.D)} AS {SchemaSnapshot.Q(c.D.Name)}").ToList();
        foreach (var tr in j.Translations)
            for (var i = 0; i < tr.NaturalKey.Count; i++) parts.Add($"{tr.Alias}.{SchemaSnapshot.Q(tr.NaturalKey[i].Src)} AS {SchemaSnapshot.Q(StageNk(tr, i))}");
        return string.Join(", ", parts);
    }

    public static string StageNk(FkTranslation t, int i) => $"__fk{t.Index}_{i}";

    /// <summary>The incremental part of the WHERE clause, and its parameters. <paramref name="lower"/> is the saved watermark (or the plan's explicit start), <paramref name="upper"/> the bound fixed when the table was started.</summary>
    public static Where Predicate(TableJob j, string? lower, string? upper, int overlapMinutes)
    {
        var w = new Where(); var p = j.Plan; var parts = new List<string>();
        ColumnInfo? Col() => j.Src.Columns.FirstOrDefault(c => c.Name.Equals(p.Column, StringComparison.OrdinalIgnoreCase));
        switch (p.Mode)
        {
            case Incremental.ModifiedDate:
            {
                var c = Col()!; var col = "t." + SchemaSnapshot.Q(c.Name);
                // the parameters have the column's own type: a datetime column counts in 1/300 s, so comparing it with a datetime2 value printed to seven decimals can be off by a hair and miss the very row that set the bound
                SqlParameter Dt(string name, DateTime v) => c.Type.ToLowerInvariant() switch
                {
                    "datetime" => new SqlParameter(name, SqlDbType.DateTime) { Value = v },
                    "smalldatetime" => new SqlParameter(name, SqlDbType.SmallDateTime) { Value = v },
                    _ => new SqlParameter(name, SqlDbType.DateTime2) { Value = v, Scale = (byte)Math.Clamp(c.Scale, 0, 7) }
                };
                if (lower is not null)
                {
                    var lo = DateTime.Parse(lower, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).AddMinutes(-Math.Max(0, overlapMinutes));
                    parts.Add($"{col} > @incLo"); w.Params.Add(Dt("@incLo", lo));
                }
                if (upper is not null) { parts.Add($"{col} <= @incHi"); w.Params.Add(Dt("@incHi", DateTime.Parse(upper, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))); }
                break;
            }
            case Incremental.RowVersion:
            {
                var col = "t." + SchemaSnapshot.Q(Col()!.Name);
                if (lower is not null) { parts.Add($"{col} >= @incLo"); w.Params.Add(new SqlParameter("@incLo", SqlDbType.Binary, 8) { Value = Convert.FromHexString(lower[2..]) }); }
                if (upper is not null) { parts.Add($"{col} < @incHi"); w.Params.Add(new SqlParameter("@incHi", SqlDbType.Binary, 8) { Value = Convert.FromHexString(upper[2..]) }); }
                break;
            }
            case Incremental.PkRange:
            {
                var k = j.KeyCols[0]; var col = "t." + SchemaSnapshot.Q(k.S.Name);
                if (lower is not null) { parts.Add($"{col} >= @incLo"); w.Params.Add(KeyCodec.Param("@incLo", lower, k.S)); }
                if (upper is not null) { parts.Add($"{col} <= @incHi"); w.Params.Add(KeyCodec.Param("@incHi", upper, k.S)); }
                break;
            }
            case Incremental.ChangeTracking:
                if (upper is not null && lower is not null) { parts.Add("ct.SYS_CHANGE_VERSION <= @ctTo"); w.Params.Add(new SqlParameter("@ctTo", SqlDbType.BigInt) { Value = long.Parse(upper, CultureInfo.InvariantCulture) }); }
                break;
            case Incremental.Filter:
                parts.Add("(" + p.Filter + ")");
                break;
        }
        w.Sql = string.Join(" AND ", parts);
        return w;
    }

    private static string KeyList(TableJob j, string alias, bool desc = false) => string.Join(", ", j.KeyCols.Select(k => $"{alias}.{SchemaSnapshot.Q(k.S.Name)}{(desc ? " DESC" : "")}"));

    /// <summary>"key is greater than the checkpoint" for a one- or many-column key.</summary>
    public static string KeyAfter(TableJob j, string prefix, string alias = "t")
    {
        var ors = new List<string>();
        for (var i = 0; i < j.KeyCols.Count; i++)
        {
            var ands = new List<string>();
            for (var e = 0; e < i; e++) ands.Add($"{alias}.{SchemaSnapshot.Q(j.KeyCols[e].S.Name)} = {prefix}{e}");
            ands.Add($"{alias}.{SchemaSnapshot.Q(j.KeyCols[i].S.Name)} > {prefix}{i}");
            ors.Add("(" + string.Join(" AND ", ands) + ")");
        }
        return "(" + string.Join(" OR ", ors) + ")";
    }

    public static IEnumerable<SqlParameter> KeyParams(TableJob j, string prefix, string[] values) => j.KeyCols.Select((k, i) => KeyCodec.Param(prefix + i, values[i], k.S));

    private static string Combine(params string[] parts) { var p = parts.Where(x => !string.IsNullOrEmpty(x)).ToArray(); return p.Length == 0 ? "" : " WHERE " + string.Join(" AND ", p); }

    /// <summary>The last key of the next batch: the batch is the next <paramref name="n"/> rows after the checkpoint, ordered by key. Reading is then done by key range, so rows added meanwhile cannot shift the batch.</summary>
    public static (string Sql, List<SqlParameter> Params) Boundary(TableJob j, bool ctJoin, Where inc, string[]? after, int n)
    {
        var ps = new List<SqlParameter>(inc.Params);
        var cond = Combine(inc.Sql, after is null ? "" : KeyAfter(j, "@after"));
        if (after is not null) ps.AddRange(KeyParams(j, "@after", after));
        var cols = string.Join(", ", j.KeyCols.Select((k, i) => $"t.{SchemaSnapshot.Q(k.S.Name)} AS k{i}"));
        var outer = string.Join(", ", j.KeyCols.Select((k, i) => $"k{i}"));
        var outerDesc = string.Join(", ", j.KeyCols.Select((k, i) => $"k{i} DESC"));
        return ($"SELECT TOP (1) {outer} FROM (SELECT TOP ({n}) {cols} FROM {From(j, ctJoin)}{cond} ORDER BY {KeyList(j, "t")}) AS b ORDER BY {outerDesc}", ps);
    }

    /// <summary>The rows of one batch: key after the checkpoint and not after the batch's last key.</summary>
    public static (string Sql, List<SqlParameter> Params) Batch(TableJob j, bool ctJoin, Where inc, string[]? after, string[] upTo)
    {
        var ps = new List<SqlParameter>(inc.Params);
        var cond = Combine(inc.Sql, after is null ? "" : KeyAfter(j, "@after"), "NOT " + KeyAfter(j, "@upto"));
        if (after is not null) ps.AddRange(KeyParams(j, "@after", after));
        ps.AddRange(KeyParams(j, "@upto", upTo));
        return ($"SELECT {SelectList(j)} FROM {From(j, ctJoin)}{cond} ORDER BY {KeyList(j, "t")}", ps);
    }

    /// <summary>How many selected keys fit in one statement: SQL Server takes at most 2,100 parameters.</summary>
    public static int KeysPerChunk(TableJob j, int batchSize) => Math.Max(1, Math.Min(Math.Max(1, batchSize), 2000 / Math.Max(1, j.KeyCols.Count)));

    public static IEnumerable<string[][]> KeyChunks(TableJob j, int batchSize) => j.Plan.Keys.Chunk(KeysPerChunk(j, batchSize));

    /// <summary>"the row's key is one of these" for a chunk of selected keys; every value is a typed parameter.</summary>
    public static (string Sql, List<SqlParameter> Params) KeysWhere(TableJob j, IReadOnlyList<string[]> chunk, string alias = "t", string prefix = "@q")
    {
        var ps = new List<SqlParameter>(); var rows = new List<string>(); var n = 0;
        foreach (var key in chunk)
        {
            var vals = new List<string>();
            for (var i = 0; i < j.KeyCols.Count; i++) { var name = prefix + n++; ps.Add(KeyCodec.Param(name, key[i], j.KeyCols[i].S)); vals.Add(name); }
            rows.Add("(" + string.Join(", ", vals) + ")");
        }
        var cols = string.Join(", ", j.KeyCols.Select((_, i) => "k" + i));
        var on = string.Join(" AND ", j.KeyCols.Select((k, i) => $"{alias}.{SchemaSnapshot.Q(k.S.Name)} = s.k{i}"));
        return ($"EXISTS (SELECT 1 FROM (VALUES {string.Join(", ", rows)}) AS s({cols}) WHERE {on})", ps);
    }

    public static (string Sql, List<SqlParameter> Params) KeysBatch(TableJob j, IReadOnlyList<string[]> chunk)
    {
        var (where, ps) = KeysWhere(j, chunk);
        return ($"SELECT {SelectList(j)} FROM {From(j, false)} WHERE {where} ORDER BY {string.Join(", ", j.KeyCols.Select(k => "t." + SchemaSnapshot.Q(k.S.Name)))}", ps);
    }

    public static (string Sql, List<SqlParameter> Params) Count(TableJob j, bool ctJoin, Where inc) =>
        ($"SELECT COUNT_BIG(*) FROM {From(j, ctJoin)}{Combine(inc.Sql)}", new List<SqlParameter>(inc.Params));

    /// <summary>The keys of rows deleted on the source since the version (Change Tracking only).</summary>
    public static (string Sql, List<SqlParameter> Params) Deleted(TableJob j, long from, long to) =>
        ($"SELECT {string.Join(", ", j.KeyCols.Select(k => $"ct.{SchemaSnapshot.Q(k.S.Name)} AS {SchemaSnapshot.Q(k.D.Name)}"))} FROM CHANGETABLE(CHANGES {j.SrcQ}, @ctFrom) AS ct WHERE ct.SYS_CHANGE_OPERATION = 'D' AND ct.SYS_CHANGE_VERSION <= @ctTo ORDER BY {KeyList(j, "ct")}",
            new List<SqlParameter> { new("@ctFrom", SqlDbType.BigInt) { Value = from }, new("@ctTo", SqlDbType.BigInt) { Value = to } });

    /// <summary>The value to fix as the upper bound when a table starts, so a restart reads exactly the same set.</summary>
    public static string? UpperSql(TableJob j) => j.Plan.Mode switch
    {
        Incremental.ModifiedDate => $"SELECT CONVERT(nvarchar(40), CONVERT(datetime2(7), MAX({SchemaSnapshot.Q(j.Src.Columns.First(c => c.Name.Equals(j.Plan.Column, StringComparison.OrdinalIgnoreCase)).Name)})), 126) FROM {j.SrcQ}",     // datetime2(7) keeps the exact value: a datetime column has 1/300 s steps that three printed decimals would round away
        Incremental.RowVersion => "SELECT CONVERT(varchar(20), MIN_ACTIVE_ROWVERSION(), 1)",
        Incremental.ChangeTracking => "SELECT CONVERT(varchar(30), CHANGE_TRACKING_CURRENT_VERSION())",
        Incremental.PkRange => j.Plan.To is null ? $"SELECT CONVERT(nvarchar(100), MAX({SchemaSnapshot.Q(j.KeyCols[0].S.Name)})) FROM {j.SrcQ}" : null,
        _ => null
    };
}

/// <summary>The statements that run on the destination for one batch. The batch is first loaded into a session temp table, then applied in one transaction; applying is idempotent, so a repeated batch changes nothing.</summary>
public static class DestSql
{
    public const string Stage = "#stg", DelStage = "#del";

    private static string Type(ColumnInfo c)
    {
        var d = c.Display;
        return ValueKinds.Of(c.Type) == ValueKind.Text && c.Type != "uniqueidentifier" ? d + " COLLATE DATABASE_DEFAULT" : d;
    }

    public static string CreateStage(TableJob j)
    {
        var cols = j.Cols.Select(c => $"{SchemaSnapshot.Q(c.D.Name)} {Type(c.D)} NULL").ToList();
        foreach (var t in j.Translations)
            for (var i = 0; i < t.NaturalKey.Count; i++) cols.Add($"{SchemaSnapshot.Q(SourceSql.StageNk(t, i))} {Type(t.NaturalKey[i].DstCol)} NULL");
        foreach (var t in j.Translations) cols.Add($"[__ok{t.Index}] bit NOT NULL DEFAULT 0");
        return $"CREATE TABLE {Stage} ({string.Join(", ", cols)});";
    }

    public static string CreateDeleteStage(TableJob j) => $"CREATE TABLE {DelStage} ({string.Join(", ", j.MatchCols.Select(c => $"{SchemaSnapshot.Q(c.D.Name)} {Type(c.D)} NOT NULL"))});";

    private static string Eq(string a, string b, bool nullSafe) => nullSafe ? $"({a} = {b} OR ({a} IS NULL AND {b} IS NULL))" : $"{a} = {b}";
    private static string MatchOn(TableJob j, string stage, string dest = "d") => string.Join(" AND ", j.MatchCols.Select(c => Eq($"{dest}.{SchemaSnapshot.Q(c.D.Name)}", $"{stage}.{SchemaSnapshot.Q(c.D.Name)}", c.S.Nullable || c.D.Nullable)));

    /// <summary>One batch applied: translate parent ids, update what changed, insert what is missing. Returns the counts in @ins, @upd and @skip.</summary>
    public static string Apply(TableJob j, string strategy, bool identityInsert)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SET NOCOUNT ON;");
        foreach (var t in j.Translations)
        {
            var on = string.Join(" AND ", t.NaturalKey.Select((n, i) => Eq($"p.{SchemaSnapshot.Q(n.Dst)}", $"s.{SchemaSnapshot.Q(SourceSql.StageNk(t, i))}", n.SrcCol.Nullable || n.DstCol.Nullable)));
            sb.AppendLine($"UPDATE s SET s.{SchemaSnapshot.Q(t.Col.D.Name)} = p.{SchemaSnapshot.Q(t.ParentDstIdColumn)}, s.[__ok{t.Index}] = 1 FROM {Stage} s JOIN {SchemaSnapshot.Q(t.ParentDst.Schema, t.ParentDst.Name)} p ON {on} WHERE s.{SchemaSnapshot.Q(t.Col.D.Name)} IS NOT NULL;");
            sb.AppendLine($"UPDATE {Stage} SET [__ok{t.Index}] = 1 WHERE {SchemaSnapshot.Q(t.Col.D.Name)} IS NULL;");
            sb.AppendLine($"IF EXISTS (SELECT 1 FROM {Stage} WHERE [__ok{t.Index}] = 0) THROW 51000, N'A parent row was not found on the destination for {t.Col.D.Name.Replace("'", "''")} (table {t.ParentDst.Full.Replace("'", "''")}). Migrate the parent table first.', 1;");
        }
        sb.AppendLine("SET @ins = 0; SET @upd = 0; SET @skip = 0;");
        if (strategy is Strategies.Update or Strategies.Upsert && j.UpdateCols.Any())
        {
            var set = string.Join(", ", j.UpdateCols.Select(c => $"d.{SchemaSnapshot.Q(c.D.Name)} = s.{SchemaSnapshot.Q(c.D.Name)}"));
            var diff = j.CanCompareForUpdate ? $" WHERE EXISTS (SELECT {string.Join(", ", j.UpdateCols.Select(c => "s." + SchemaSnapshot.Q(c.D.Name)))} EXCEPT SELECT {string.Join(", ", j.UpdateCols.Select(c => "d." + SchemaSnapshot.Q(c.D.Name)))})" : "";
            sb.AppendLine($"UPDATE d SET {set} FROM {j.DstQ} d JOIN {Stage} s ON {MatchOn(j, "s")}{diff}; SET @upd = @@ROWCOUNT;");
        }
        if (strategy is Strategies.Insert or Strategies.Upsert)
        {
            var cols = j.InsertCols.ToList(); var list = string.Join(", ", cols.Select(c => SchemaSnapshot.Q(c.D.Name)));
            if (identityInsert) sb.AppendLine($"SET IDENTITY_INSERT {j.DstQ} ON;");
            sb.AppendLine($"INSERT INTO {j.DstQ} ({list}) SELECT {string.Join(", ", cols.Select(c => "s." + SchemaSnapshot.Q(c.D.Name)))} FROM {Stage} s WHERE NOT EXISTS (SELECT 1 FROM {j.DstQ} d WHERE {MatchOn(j, "s")}); SET @ins = @@ROWCOUNT;");
            if (identityInsert) sb.AppendLine($"SET IDENTITY_INSERT {j.DstQ} OFF;");
        }
        sb.AppendLine($"SET @skip = (SELECT COUNT_BIG(*) FROM {Stage}) - @ins - @upd;");
        if (strategy == Strategies.Update) sb.AppendLine("IF @skip < 0 SET @skip = 0;");
        return sb.ToString();
    }

    public static string ApplyDeletes(TableJob j) => $"SET NOCOUNT ON; DELETE d FROM {j.DstQ} d JOIN {DelStage} s ON {MatchOn(j, "s")}; SET @del = @@ROWCOUNT;";
    public static bool NeedsIdentityInsert(TableJob j) => !j.Remap && j.IdentityCol is not null && j.Plan.Identity == IdentityModes.Preserve;
}
