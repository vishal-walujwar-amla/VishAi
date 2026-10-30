using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Migration;

public sealed class ColumnDifference { public string Column { get; set; } = ""; public string? Source { get; set; } public string? Destination { get; set; } }
public sealed class DifferentRow { public string Key { get; set; } = ""; public List<ColumnDifference> Columns { get; set; } = new(); }

public sealed class ReconcileTable
{
    public string Table { get; set; } = "";
    public string KeyColumns { get; set; } = "";
    public long SourceRowsInScope { get; set; }
    public long DestinationMatched { get; set; }
    public long MissingOnDestination { get; set; }
    public long Different { get; set; }
    public long DestinationDuplicates { get; set; }
    public long DestinationOnly { get; set; }
    public bool Ok => MissingOnDestination == 0 && Different == 0 && DestinationDuplicates == 0 && Error is null;
    public string? Error { get; set; }
    public List<string> MissingSample { get; set; } = new();
    public List<DifferentRow> DifferentSample { get; set; } = new();
    public List<string> ComparedColumns { get; set; } = new();
    public List<string> LeftOut { get; set; } = new();
}

/// <summary>
/// Proves a table arrived: reads both sides in key order and compares them in step, one row at a time, so even a table of millions of rows needs almost no memory.
/// Rows are matched by the plan's key (the primary key, or the natural key when ids were remapped) and compared by a hash of every migrated column,
/// converted to the same text on both sides. Rows that differ are then read again to name the columns.
/// </summary>
public static class Reconciler
{
    public const int SampleCap = 25;

    private static bool NativeOrder(ColumnInfo c) => ValueKinds.Of(c.Type) is ValueKind.DateTime or ValueKind.Date or ValueKind.DateTimeOffset || (ValueKinds.Of(c.Type) == ValueKind.Number && !c.Type.Equals("bit", StringComparison.OrdinalIgnoreCase) && !c.Type.Equals("decimal", StringComparison.OrdinalIgnoreCase) && !c.Type.Equals("numeric", StringComparison.OrdinalIgnoreCase) && !c.Type.Contains("money", StringComparison.OrdinalIgnoreCase));

    /// <summary>The key value in a form that sorts the same way on every server: integers and dates natively, everything else as text in binary collation.</summary>
    public static string KeyExpr(string expr, ColumnInfo c) => NativeOrder(c) ? expr : $"CONVERT(nvarchar(450), {expr}{(ValueKinds.Of(c.Type) == ValueKind.Binary ? ", 1" : "")}) COLLATE Latin1_General_BIN2";

    private static string Text(string expr, ColumnInfo type, ColumnInfo other)
    {
        // decimals with different scales on the two sides would print differently ("1.50" / "1.5000"); compare them at a fixed scale
        if (type.Type.ToLowerInvariant() is "decimal" or "numeric" or "money" or "smallmoney" && other.Type.ToLowerInvariant() is "decimal" or "numeric" or "money" or "smallmoney" && (type.Scale != other.Scale || type.Type != other.Type)) return $"CONVERT(nvarchar(64), CONVERT(decimal(38, 6), {expr}))";
        return ValueKinds.TextOf(expr, type);
    }

    private static bool Compared(TableJob j, MappedCol c) => !j.Translations.Any(t => t.Col == c) && !(j.Remap && c == j.IdentityCol);

    public static string HashExpr(TableJob j, bool destination)
    {
        var parts = new List<string>();
        foreach (var c in j.Cols.Where(c => Compared(j, c)))
        {
            var expr = destination ? "t." + SchemaSnapshot.Q(c.D.Name) : TransformSql.Apply(c.Transform, "t." + SchemaSnapshot.Q(c.S.Name), c.D);
            var type = destination || c.Transform is not null ? c.D : c.S;
            parts.Add($"ISNULL({Text(expr, type, destination ? c.S : c.D)}, N'~null~')");
        }
        return parts.Count == 0 ? "CONVERT(binary(16), 0x0)" : $"CONVERT(binary(16), HASHBYTES('SHA2_256', CONCAT({string.Join(", N'|', ", parts)}, N'|')))";
    }

    private static string Sorts(TableJob j, bool destination) => string.Join(", ", j.MatchCols.Select(c => KeyExpr("t." + SchemaSnapshot.Q(destination ? c.D.Name : c.S.Name), destination ? c.D : c.S)));

    private static string Select(TableJob j, bool destination) =>
        string.Join(", ", j.MatchCols.Select((c, i) => KeyExpr("t." + SchemaSnapshot.Q(destination ? c.D.Name : c.S.Name), destination ? c.D : c.S) + $" AS k{i}")) + ", " + HashExpr(j, destination) + " AS h";

    private static int Compare(object? a, object? b)
    {
        if (a is string sa && b is string sb) return string.CompareOrdinal(sa, sb);
        if (a is DateTime da && b is DateTime db) return da.CompareTo(db);
        if (a is DateTimeOffset oa && b is DateTimeOffset ob) return oa.CompareTo(ob);
        if (a is decimal ma && b is decimal mb) return ma.CompareTo(mb);
        try { return Convert.ToInt64(a, CultureInfo.InvariantCulture).CompareTo(Convert.ToInt64(b, CultureInfo.InvariantCulture)); }
        catch { return string.CompareOrdinal(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture)); }
    }

    private static int CompareKeys(object?[] a, object?[] b) { for (var i = 0; i < a.Length; i++) { var c = Compare(a[i], b[i]); if (c != 0) return c; } return 0; }
    private static object?[] ReadKey(SqlDataReader r, int n) { var k = new object?[n]; for (var i = 0; i < n; i++) k[i] = r.GetValue(i); return k; }
    private static string KeyText(object?[] k) => string.Join(" · ", k.Select(v => v switch { DateTime d => d.ToString("o", CultureInfo.InvariantCulture), byte[] b => "0x" + Convert.ToHexString(b), _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" }));

    public static async Task<ReconcileTable> RunAsync(TableJob j, MigrationContext x, string? lower, string? upper, CancellationToken ct)
    {
        var res = new ReconcileTable { Table = j.Plan.Table, KeyColumns = string.Join(", ", j.MatchCols.Select(c => c.D.Name)) };
        res.ComparedColumns = j.Cols.Where(c => Compared(j, c)).Select(c => c.D.Name).ToList();
        res.LeftOut = j.Cols.Where(c => !Compared(j, c)).Select(c => c.D.Name + (j.Remap && c == j.IdentityCol ? " (new id on the destination)" : " (parent id re-pointed)")).ToList();
        if (j.Plan.Mode == Incremental.Keys) return await RunKeysAsync(j, x, res, ct);
        try
        {
            var ctJoin = j.Plan.Mode == Incremental.ChangeTracking && lower is not null;
            var inc = SourceSql.Predicate(j, lower, upper, j.Plan.OverlapMinutes);
            var n = j.MatchCols.Count;
            await using var sc = await EndpointResolver.OpenAsync(x.Source, ct, x.ReadOnlyIntentOnSource);
            await using var dc = await EndpointResolver.OpenAsync(x.Destination, ct);
            var from = SourceSql.From(j, ctJoin);
            var where = inc.Sql.Length > 0 ? " WHERE " + inc.Sql : "";
            await using var scmd = new SqlCommand($"SELECT {Select(j, false)} FROM {from}{where} ORDER BY {Sorts(j, false)}", sc) { CommandTimeout = x.Options.CommandTimeoutSeconds };
            foreach (var p in inc.Params) scmd.Parameters.Add(new SqlParameter(p.ParameterName, p.SqlDbType) { Value = p.Value, Size = p.Size, Precision = p.Precision, Scale = p.Scale });
            if (ctJoin) scmd.Parameters.Add(new SqlParameter("@ctFrom", SqlDbType.BigInt) { Value = long.Parse(lower!, CultureInfo.InvariantCulture) });
            await using var dcmd = new SqlCommand($"SELECT {Select(j, true)} FROM {j.DstQ} AS t ORDER BY {Sorts(j, true)}", dc) { CommandTimeout = x.Options.CommandTimeoutSeconds };
            await using var sr = await scmd.ExecuteReaderAsync(ct); await using var dr = await dcmd.ExecuteReaderAsync(ct);

            var diffKeys = new List<object?[]>();
            var sHas = await sr.ReadAsync(ct); var dHas = await dr.ReadAsync(ct); object?[]? lastD = null;
            while (sHas)
            {
                var sk = ReadKey(sr, n); var sh = (byte[])sr.GetValue(n);
                res.SourceRowsInScope++;
                while (dHas)
                {
                    var dk = ReadKey(dr, n);
                    if (lastD is not null && CompareKeys(lastD, dk) == 0) { res.DestinationDuplicates++; dHas = await dr.ReadAsync(ct); continue; }
                    var c = CompareKeys(sk, dk);
                    if (c > 0) { res.DestinationOnly++; lastD = dk; dHas = await dr.ReadAsync(ct); continue; }
                    break;
                }
                if (!dHas) { res.MissingOnDestination++; if (res.MissingSample.Count < SampleCap) res.MissingSample.Add(KeyText(sk)); sHas = await sr.ReadAsync(ct); continue; }
                var dk2 = ReadKey(dr, n);
                if (CompareKeys(sk, dk2) == 0)
                {
                    var dh = (byte[])dr.GetValue(n);
                    if (sh.AsSpan().SequenceEqual(dh)) res.DestinationMatched++;
                    else { res.Different++; if (diffKeys.Count < SampleCap) diffKeys.Add(sk); }
                    lastD = dk2; dHas = await dr.ReadAsync(ct);
                }
                else { res.MissingOnDestination++; if (res.MissingSample.Count < SampleCap) res.MissingSample.Add(KeyText(sk)); }
                sHas = await sr.ReadAsync(ct);
            }
            while (dHas) { res.DestinationOnly++; dHas = await dr.ReadAsync(ct); }
            await sr.DisposeAsync(); await dr.DisposeAsync();
            if (diffKeys.Count > 0) res.DifferentSample = await DetailsAsync(j, x, diffKeys, sc, dc, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { res.Error = ex.Message.Length > 400 ? ex.Message[..400] : ex.Message; }
        return res;
    }

    /// <summary>Mode "keys": the selected rows only, a chunk at a time. The destination is looked up by the match key (the natural key when ids were remapped).</summary>
    private static async Task<ReconcileTable> RunKeysAsync(TableJob j, MigrationContext x, ReconcileTable res, CancellationToken ct)
    {
        try
        {
            var n = j.MatchCols.Count; var diffKeys = new List<object?[]>();
            await using var sc = await EndpointResolver.OpenAsync(x.Source, ct, x.ReadOnlyIntentOnSource);
            await using var dc = await EndpointResolver.OpenAsync(x.Destination, ct);
            foreach (var chunk in SourceSql.KeyChunks(j, 2000))
            {
                var (where, ps) = SourceSql.KeysWhere(j, chunk);
                var src = new List<(object?[] Key, byte[] Hash)>();
                await using (var cmd = new SqlCommand($"SELECT {Select(j, false)} FROM {j.SrcQ} AS t WHERE {where}", sc) { CommandTimeout = x.Options.CommandTimeoutSeconds })
                {
                    cmd.Parameters.AddRange(ps.ToArray());
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct)) src.Add((ReadKey(r, n), (byte[])r.GetValue(n)));
                }
                res.SourceRowsInScope += src.Count;
                if (src.Count == 0) continue;
                var dst = new Dictionary<string, (byte[] Hash, int Count)>();
                foreach (var part in src.Chunk(Math.Max(1, 2000 / n)))
                {
                    var dps = new List<SqlParameter>(); var rows = new List<string>(); var pi = 0;
                    foreach (var (key, _) in part)
                    {
                        var vals = new List<string>();
                        for (var i = 0; i < n; i++) { var name = "@d" + pi++; dps.Add(key[i] is DateTime dtv ? new SqlParameter(name, SqlDbType.DateTime2) { Value = dtv } : new SqlParameter(name, key[i] ?? DBNull.Value)); vals.Add(name); }
                        rows.Add("(" + string.Join(", ", vals) + ")");
                    }
                    var on = string.Join(" AND ", j.MatchCols.Select((m, i) => $"{KeyExpr("t." + SchemaSnapshot.Q(m.D.Name), m.D)} = s.k{i}"));
                    await using var cmd = new SqlCommand($"SELECT {Select(j, true)} FROM {j.DstQ} AS t WHERE EXISTS (SELECT 1 FROM (VALUES {string.Join(", ", rows)}) AS s({string.Join(", ", Enumerable.Range(0, n).Select(i => "k" + i))}) WHERE {on})", dc) { CommandTimeout = x.Options.CommandTimeoutSeconds };
                    cmd.Parameters.AddRange(dps.ToArray());
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    while (await r.ReadAsync(ct)) { var k = KeyText(ReadKey(r, n)); dst[k] = dst.TryGetValue(k, out var e) ? (e.Hash, e.Count + 1) : ((byte[])r.GetValue(n), 1); }
                }
                foreach (var (key, hash) in src)
                {
                    var kt = KeyText(key);
                    if (!dst.TryGetValue(kt, out var d)) { res.MissingOnDestination++; if (res.MissingSample.Count < SampleCap) res.MissingSample.Add(kt); continue; }
                    if (d.Count > 1) res.DestinationDuplicates += d.Count - 1;
                    if (hash.AsSpan().SequenceEqual(d.Hash)) res.DestinationMatched++; else { res.Different++; if (diffKeys.Count < SampleCap) diffKeys.Add(key); }
                }
            }
            if (diffKeys.Count > 0) res.DifferentSample = await DetailsAsync(j, x, diffKeys, sc, dc, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { res.Error = ex.Message.Length > 400 ? ex.Message[..400] : ex.Message; }
        return res;
    }

    private static async Task<List<DifferentRow>> DetailsAsync(TableJob j, MigrationContext x, List<object?[]> keys, SqlConnection sc, SqlConnection dc, CancellationToken ct)
    {
        var cols = j.Cols.Where(c => Compared(j, c)).ToList();
        async Task<Dictionary<string, string?[]>> Read(SqlConnection c, bool dest)
        {
            var sel = string.Join(", ", cols.Select((m, i) => (dest ? Text("t." + SchemaSnapshot.Q(m.D.Name), m.D, m.S) : Text(TransformSql.Apply(m.Transform, "t." + SchemaSnapshot.Q(m.S.Name), m.D), m.Transform is not null ? m.D : m.S, m.D)) + $" AS v{i}"));
            var k = string.Join(", ", j.MatchCols.Select((m, i) => KeyExpr("t." + SchemaSnapshot.Q(dest ? m.D.Name : m.S.Name), dest ? m.D : m.S) + $" AS k{i}"));
            var ors = new List<string>(); var ps = new List<SqlParameter>(); var pi = 0;
            foreach (var key in keys)
            {
                var ands = new List<string>();
                for (var i = 0; i < j.MatchCols.Count; i++) { var name = "@p" + pi++; ands.Add($"{KeyExpr("t." + SchemaSnapshot.Q(dest ? j.MatchCols[i].D.Name : j.MatchCols[i].S.Name), dest ? j.MatchCols[i].D : j.MatchCols[i].S)} = {name}"); ps.Add(key[i] is DateTime dtv ? new SqlParameter(name, SqlDbType.DateTime2) { Value = dtv } : new SqlParameter(name, key[i] ?? DBNull.Value)); }
                ors.Add("(" + string.Join(" AND ", ands) + ")");
            }
            var rows = new Dictionary<string, string?[]>();
            await using var cmd = new SqlCommand($"SELECT {k}, {sel} FROM {(dest ? j.DstQ : j.SrcQ)} AS t WHERE {string.Join(" OR ", ors)}", c) { CommandTimeout = x.Options.CommandTimeoutSeconds };
            cmd.Parameters.AddRange(ps.ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { var key = KeyText(ReadKey(r, j.MatchCols.Count)); rows[key] = Enumerable.Range(0, cols.Count).Select(i => r.IsDBNull(j.MatchCols.Count + i) ? null : r.GetString(j.MatchCols.Count + i)).ToArray(); }
            return rows;
        }
        var a = await Read(sc, false); var b = await Read(dc, true); var list = new List<DifferentRow>();
        foreach (var key in keys)
        {
            var kt = KeyText(key); if (!a.TryGetValue(kt, out var x1) || !b.TryGetValue(kt, out var y1)) continue;
            var row = new DifferentRow { Key = kt };
            for (var i = 0; i < cols.Count; i++) if (!string.Equals(Norm(x1[i], cols[i]), Norm(y1[i], cols[i]), StringComparison.Ordinal)) row.Columns.Add(new ColumnDifference { Column = cols[i].D.Name, Source = Cut(x1[i]), Destination = Cut(y1[i]) });
            list.Add(row);
        }
        return list;
    }

    private static string? Norm(string? v, MappedCol c) => v;
    private static string? Cut(string? v) => v is { Length: > 200 } ? v[..200] + "…" : v;
}
