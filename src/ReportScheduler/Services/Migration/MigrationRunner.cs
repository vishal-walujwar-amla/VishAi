using Microsoft.Data.SqlClient;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.Migration;

public sealed class ColumnDiff { public string Column { get; set; } = ""; public string? Source { get; set; } public string? Destination { get; set; } }
public sealed class ChangedRecord { public string[] Key { get; set; } = Array.Empty<string>(); public List<ColumnDiff> Columns { get; set; } = new(); }

public sealed class EntityResult
{
    public string Name { get; set; } = "";
    public string Table { get; set; } = "";
    public string Status { get; set; } = "ok";        // ok | skipped | failed
    public string? Message { get; set; }
    public string[] KeyColumns { get; set; } = Array.Empty<string>();
    public long SourceRows { get; set; }
    public long DestinationRows { get; set; }
    public int Same { get; set; }
    public int Changed { get; set; }
    public int OnlyInSource { get; set; }
    public int OnlyInDestination { get; set; }
    public int DuplicateKeysSource { get; set; }
    public int DuplicateKeysDestination { get; set; }
    public bool ContentKeyed { get; set; }
    public List<string[]> NewInSource { get; set; } = new();
    public List<string[]> NewInDestination { get; set; } = new();
    public List<ChangedRecord> ChangedRecords { get; set; } = new();
    public List<string> Compared { get; set; } = new();
    public List<string> Ignored { get; set; } = new();
}

/// <summary>Runs the read-only record comparison against two live databases. Both databases are only ever read.</summary>
public static class MigrationRunner
{
    public const int MaxRowsPerSide = 2_000_000, SampleCap = 200, DetailCap = 100, ScriptCap = 1000, Batch = 100;

    public static async Task<SqlConnection> OpenAsync(MonitorTarget t, string database, CancellationToken ct)
    {
        var b = new SqlConnectionStringBuilder(t.Connection.ConnectionString) { InitialCatalog = database, ApplicationName = "VishAi Migration", ConnectTimeout = 20 };
        var c = new SqlConnection(b.ConnectionString);
        try { await c.OpenAsync(ct); return c; } catch { await c.DisposeAsync(); throw; }
    }

    public static async Task<SideData> ReadSideAsync(SqlConnection c, EntityPlan p, bool destination, CancellationToken ct)
    {
        var data = new SideData();
        await using var cmd = new SqlCommand(EntitySql.Hashes(p, destination, MaxRowsPerSide), c) { CommandTimeout = 900 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var n = p.KeyParts;
        while (await r.ReadAsync(ct))
        {
            if (data.Total >= MaxRowsPerSide) throw new InvalidOperationException($"{p.Name} has more than {MaxRowsPerSide:N0} rows on one side. Compare it in smaller parts (split the module) or ask for a higher limit.");
            var parts = new string[n];
            for (var i = 0; i < n; i++) parts[i] = r.IsDBNull(i) ? "~null~" : r.GetString(i);
            data.Add(parts, r.IsDBNull(n) ? "" : r.GetString(n), p.KeyIsHash);
        }
        return data;
    }

    public static async Task<EntityResult> CompareAsync(EntityDef def, SchemaSnapshot src, SchemaSnapshot dst, SqlConnection sc, SqlConnection dc, CancellationToken ct)
    {
        var res = new EntityResult { Name = def.Name, Table = def.Table };
        var plan = EntityPlanner.Plan(def, src, dst);
        if (plan.Plan is null) { res.Status = "skipped"; res.Message = plan.Error; return res; }
        var p = plan.Plan;
        res.KeyColumns = p.ParentKey.Select(k => (def.Parent!.Table.Split('.').Last()) + "." + k).Concat(p.OwnKey).ToArray();
        res.ContentKeyed = p.KeyIsHash;
        res.Compared = p.Data.Select(c => c.Name).ToList(); res.Ignored = p.Ignored;
        try
        {
            var s = await ReadSideAsync(sc, p, false, ct);
            var d = await ReadSideAsync(dc, p, true, ct);
            res.SourceRows = s.Total; res.DestinationRows = d.Total; res.DuplicateKeysSource = s.DuplicateKeys; res.DuplicateKeysDestination = d.DuplicateKeys;
            var m = RecordMerge.Compare(s, d, SampleCap);
            res.Same = m.Same; res.Changed = m.Changed; res.OnlyInSource = m.OnlyInSource; res.OnlyInDestination = m.OnlyInDestination;
            res.NewInSource = m.NewInSource.Select(k => k.Parts).ToList(); res.NewInDestination = m.NewInDestination.Select(k => k.Parts).ToList();
            if (m.ChangedKeys.Count > 0) res.ChangedRecords = await DetailsAsync(p, m.ChangedKeys.Take(DetailCap).ToList(), sc, dc, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { res.Status = "failed"; res.Message = MonitorService.FriendlyError(ex); }
        return res;
    }

    private static async Task<Dictionary<string, string?[]>> ReadDetailsAsync(SqlConnection c, EntityPlan p, bool destination, IReadOnlyList<RecordKey> keys, CancellationToken ct)
    {
        var rows = new Dictionary<string, string?[]>(StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i += Batch)
        {
            var (sql, ps) = EntitySql.Details(p, destination, keys.Skip(i).Take(Batch).Select(k => (k.Parts, k.Hash)).ToList());
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 600 };
            foreach (var (name, value) in ps) cmd.Parameters.Add(new SqlParameter(name, System.Data.SqlDbType.NVarChar, -1) { Value = value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var n = p.KeyParts;
            while (await r.ReadAsync(ct))
            {
                var parts = Enumerable.Range(0, n).Select(x => r.IsDBNull(x) ? "~null~" : r.GetString(x)).ToArray();
                rows[SideData.Normalise(parts, "", false)] = Enumerable.Range(0, p.Data.Count).Select(x => r.IsDBNull(n + x) ? null : r.GetString(n + x)).ToArray();
            }
        }
        return rows;
    }

    private static string? Cut(string? v) => v is { Length: > 200 } ? v[..200] + "…" : v;

    private static async Task<List<ChangedRecord>> DetailsAsync(EntityPlan p, List<RecordKey> keys, SqlConnection sc, SqlConnection dc, CancellationToken ct)
    {
        var a = await ReadDetailsAsync(sc, p, false, keys, ct); var b = await ReadDetailsAsync(dc, p, true, keys, ct);
        var list = new List<ChangedRecord>();
        foreach (var k in keys)
        {
            var nk = SideData.Normalise(k.Parts, "", false);
            if (!a.TryGetValue(nk, out var x) || !b.TryGetValue(nk, out var y)) continue;
            var rec = new ChangedRecord { Key = k.Parts };
            for (var i = 0; i < p.Data.Count; i++) if (!string.Equals(x[i], y[i], StringComparison.Ordinal)) rec.Columns.Add(new ColumnDiff { Column = p.Data[i].Name, Source = Cut(x[i]), Destination = Cut(y[i]) });
            if (rec.Columns.Count > 0) list.Add(rec);
        }
        return list;
    }

    /// <summary>Builds an INSERT script for the records that exist only in the source, or an UPDATE script for the records that differ.</summary>
    public static async Task<(string? Script, string? Error, int Rows)> ScriptAsync(EntityDef def, string kind, SchemaSnapshot src, SchemaSnapshot dst, SqlConnection sc, SqlConnection dc, string destDatabase, CancellationToken ct)
    {
        var plan = EntityPlanner.Plan(def, src, dst);
        if (plan.Plan is null) return (null, plan.Error, 0);
        var p = plan.Plan;
        if (kind == "update" && p.KeyIsHash) return (null, "This table has no business key of its own, so rows cannot be matched for an update. Only new rows can be scripted.", 0);
        var s = await ReadSideAsync(sc, p, false, ct); var d = await ReadSideAsync(dc, p, true, ct);
        var m = RecordMerge.Compare(s, d, ScriptCap);
        var keys = kind == "update" ? m.ChangedKeys : m.NewInSource;
        if (keys.Count == 0) return ($"-- Nothing to {(kind == "update" ? "update" : "insert")} for {p.Name}: the destination already has every matching record.\n", null, 0);

        var rows = new List<Dictionary<string, object?>>(); var parentKeys = new List<string[]>(); var ownKeys = new List<string[]>();
        for (var i = 0; i < keys.Count; i += Batch)
        {
            var (sql, ps) = EntitySql.Rows(p, keys.Skip(i).Take(Batch).Select(k => (k.Parts, k.Hash)).ToList());
            await using var cmd = new SqlCommand(sql, sc) { CommandTimeout = 600 };
            foreach (var (name, value) in ps) cmd.Parameters.Add(new SqlParameter(name, System.Data.SqlDbType.NVarChar, -1) { Value = value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var x = 0; x < r.FieldCount; x++) { var name = r.GetName(x); if (!name.StartsWith("__k")) row[name] = r.IsDBNull(x) ? null : r.GetValue(x); }
                var kp = Enumerable.Range(0, p.KeyParts).Select(x => Convert.ToString(r["__k" + x]) ?? "").ToArray();
                rows.Add(row); parentKeys.Add(kp[..p.ParentKey.Length]); ownKeys.Add(kp[p.ParentKey.Length..]);
            }
        }
        var script = kind == "update" ? MigrationScriptBuilder.Update(p, destDatabase, rows, parentKeys.ToArray(), ownKeys) : MigrationScriptBuilder.Insert(p, destDatabase, rows, parentKeys.ToArray());
        return (script, null, rows.Count);
    }
}
