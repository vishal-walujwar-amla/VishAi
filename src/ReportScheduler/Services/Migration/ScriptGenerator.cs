using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace ReportScheduler.Services.Migration;

public sealed class ManifestFile
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "data";
    public int Batch { get; set; }
    public long Rows { get; set; }
    public long Bytes { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class ManifestTable
{
    public string Table { get; set; } = "";
    public string DestTable { get; set; } = "";
    public int Order { get; set; }
    public string Strategy { get; set; } = "";
    public string Identity { get; set; } = "";
    public string SelectionMode { get; set; } = "";
    public string? SelectionFrom { get; set; }
    public string? SelectionUpper { get; set; }
    public long ExpectedRows { get; set; }
    public List<ManifestFile> Files { get; set; } = new();
    public List<string> Notes { get; set; } = new();
}

public sealed class ScriptManifest
{
    public string RunId { get; set; } = "";
    public string PlanName { get; set; } = "";
    public string PlanHash { get; set; } = "";
    public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public string Note { get; set; } = "No credentials are stored in this folder. Each batch file is one transaction and can be run again safely: it inserts only rows that are missing.";
    public List<ManifestTable> Tables { get; set; } = new();
    public long TotalRows => Tables.Sum(t => t.ExpectedRows);
    public int TotalFiles => Tables.Sum(t => t.Files.Count);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static ScriptManifest? FromJson(string json) { try { return JsonSerializer.Deserialize<ScriptManifest>(json, Json); } catch (JsonException) { return null; } }
}

/// <summary>Forwards to a file while hashing what passes through, so the checksum is known without reading the file back.</summary>
internal sealed class HashingStream : Stream
{
    private readonly Stream _inner; private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); public long Count { get; private set; }
    public HashingStream(Stream inner) { _inner = inner; }
    public string Hex() => Convert.ToHexString(_hash.GetHashAndReset());
    public override void Write(byte[] buffer, int offset, int count) { _hash.AppendData(buffer, offset, count); _inner.Write(buffer, offset, count); Count += count; }
    public override void Write(ReadOnlySpan<byte> buffer) { _hash.AppendData(buffer); _inner.Write(buffer); Count += buffer.Length; }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { _hash.AppendData(buffer.Span); await _inner.WriteAsync(buffer, ct); Count += buffer.Length; }
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
    public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] b, int o, int c) => throw new NotSupportedException(); public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) { _inner.Dispose(); _hash.Dispose(); } base.Dispose(disposing); }
}

/// <summary>
/// Mode A. Reads the source and writes SQL files to disk, one file per batch, never holding more than one row in memory (large text and binary values are streamed).
/// Each file is a single transaction that loads a temp table and applies it idempotently, so it can be run again, in any environment, with nothing but a SQL client.
/// </summary>
public sealed class ScriptGenerator
{
    public const string CommitMarker = "-- @@COMMIT@@";
    private readonly MigrationContext _x; private readonly string _dir;
    public ScriptGenerator(MigrationContext x, string directory) { _x = x; _dir = directory; }

    public static string SafeName(string s) { var sb = new StringBuilder(); foreach (var ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '_'); return sb.ToString(); }

    public async Task<ScriptManifest> GenerateAsync(IReadOnlyList<TableJob> ordered, MigrationPlan plan, string runId, CancellationToken ct, int? maxBatchesPerTable = null)
    {
        Directory.CreateDirectory(_dir);
        var manifest = new ScriptManifest { RunId = runId, PlanName = plan.Name, PlanHash = plan.Hash(), Source = $"{_x.Source.Server} / {_x.Source.Database}", Destination = $"{_x.Destination.Server} / {_x.Destination.Database}" };
        var order = 0;
        foreach (var job in ordered)
        {
            ct.ThrowIfCancellationRequested();
            if (await _x.Store.CancelRequestedAsync(_x.RunId, ct)) throw new RunCancelledException();
            var mt = await GenerateTableAsync(job, ++order, maxBatchesPerTable, ct);
            manifest.Tables.Add(mt);
        }
        await File.WriteAllTextAsync(Path.Combine(_dir, "manifest.json"), manifest.ToJson(), new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(_dir, "run-all.sqlcmd"), RunAll(manifest), new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(_dir, "verify.sql"), Verify(manifest, ordered), new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(_dir, "README.txt"), Readme(manifest), new UTF8Encoding(false), ct);
        return manifest;
    }

    private async Task<ManifestTable> GenerateTableAsync(TableJob j, int order, int? maxBatches, CancellationToken ct)
    {
        var t = j.Plan.Table; var mode = j.Plan.Mode;
        var mt = new ManifestTable { Table = t, DestTable = j.Dst.Full, Order = order, Strategy = j.Plan.Strategy, Identity = j.Plan.Identity, SelectionMode = mode };
        string? lower = j.Plan.From;
        if (lower is null && _x.Options.UseWatermarks && mode is Incremental.ModifiedDate or Incremental.RowVersion or Incremental.ChangeTracking or Incremental.PkRange) lower = await _x.Store.GetWatermarkAsync(_x.Scope, t, ct);
        if (mode == Incremental.Cdc) { mt.Notes.Add("Change Data Capture is not generated by this build."); return mt; }
        var ctJoin = mode == Incremental.ChangeTracking && lower is not null;
        string? upper = null; var up = SourceSql.UpperSql(j);
        await using (var c0 = await EndpointResolver.OpenAsync(_x.Source, ct, _x.ReadOnlyIntentOnSource))
        {
            if (up is not null) { await using var cmd = new SqlCommand(up, c0) { CommandTimeout = _x.Options.CommandTimeoutSeconds }; var v = await cmd.ExecuteScalarAsync(ct); upper = v is null or DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture); if (upper == "") upper = null; }
            else if (mode == Incremental.PkRange) upper = j.Plan.To;
        }
        mt.SelectionFrom = lower; mt.SelectionUpper = upper;
        var inc = SourceSql.Predicate(j, lower, upper, j.Plan.OverlapMinutes);
        if (mode != Incremental.Full && mode != Incremental.Filter && lower is not null) mt.Notes.Add("Rows deleted on the source are not in these scripts. Deleting on the destination is a separate, explicit step.");

        var rowsPerBatch = Math.Clamp(_x.Options.BatchSize, _x.Options.MinBatchSize, _x.Options.MaxBatchSize);
        string[]? after = null; var batch = 0;
        var prefix = $"{order:D4}_{SafeName(j.Dst.Full)}";
        if (mode == Incremental.Keys)
        {
            foreach (var chunk in SourceSql.KeyChunks(j, rowsPerBatch))
            {
                ct.ThrowIfCancellationRequested();
                if (maxBatches is { } mbk && batch >= mbk) break;
                batch++;
                var (ksql, kps) = SourceSql.KeysBatch(j, chunk);
                mt.ExpectedRows += await WriteFileAsync(j, mt, $"{prefix}_b{batch:D5}.sql", batch, ksql, kps, false, null, ct);
                _x.Progress?.Invoke(t, mt.ExpectedRows, j.Plan.Keys.Count);
            }
            await _x.Store.LogAsync(_x.RunId, "info", t, $"Scripted {mt.ExpectedRows:N0} selected row(s) in {mt.Files.Count} file(s).", ct);
            return mt;
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (maxBatches is { } mb && batch >= mb) break;
            string[]? upTo;
            await using (var c = await EndpointResolver.OpenAsync(_x.Source, ct, _x.ReadOnlyIntentOnSource))
            {
                var (sql, ps) = SourceSql.Boundary(j, ctJoin, inc, after, rowsPerBatch);
                await using var cmd = Cmd(c, sql, ps, ctJoin, lower);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) break;
                upTo = new string[j.KeyCols.Count]; for (var i = 0; i < upTo.Length; i++) upTo[i] = KeyCodec.Format(r.GetValue(i), j.KeyCols[i].S);
            }
            batch++;
            var name = $"{prefix}_b{batch:D5}.sql"; var path = Path.Combine(_dir, name);
            long rows;
            await using (var src = await EndpointResolver.OpenAsync(_x.Source, ct, _x.ReadOnlyIntentOnSource))
            {
                var (sql, ps) = SourceSql.Batch(j, ctJoin, inc, after, upTo);
                await using var cmd = Cmd(src, sql, ps, ctJoin, lower);
                await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
                await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                await using var hs = new HashingStream(fs);
                await using var w = new StreamWriter(hs, new UTF8Encoding(false), 1 << 16);
                rows = await WriteBatchAsync(w, j, reader, mt, batch, ct);
                await w.FlushAsync(ct);
                mt.Files.Add(new ManifestFile { Name = name, Batch = batch, Rows = rows, Bytes = hs.Count, Sha256 = hs.Hex() });
            }
            mt.ExpectedRows += rows; after = upTo;
            _x.Progress?.Invoke(t, mt.ExpectedRows, null);
            if (rows == 0) { File.Delete(path); mt.Files.RemoveAt(mt.Files.Count - 1); break; }
        }
        await _x.Store.LogAsync(_x.RunId, "info", t, $"Scripted {mt.ExpectedRows:N0} row(s) in {mt.Files.Count} file(s).", ct);
        return mt;
    }

    private async Task<long> WriteFileAsync(TableJob j, ManifestTable mt, string name, int batch, string sql, List<SqlParameter> ps, bool ctJoin, string? lower, CancellationToken ct)
    {
        var path = Path.Combine(_dir, name); long rows;
        await using (var src = await EndpointResolver.OpenAsync(_x.Source, ct, _x.ReadOnlyIntentOnSource))
        {
            await using var cmd = Cmd(src, sql, ps, ctJoin, lower);
            await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            await using var hs = new HashingStream(fs);
            await using var w = new StreamWriter(hs, new UTF8Encoding(false), 1 << 16);
            rows = await WriteBatchAsync(w, j, reader, mt, batch, ct);
            await w.FlushAsync(ct);
            if (rows > 0) mt.Files.Add(new ManifestFile { Name = name, Batch = batch, Rows = rows, Bytes = hs.Count, Sha256 = hs.Hex() });
        }
        if (rows == 0) File.Delete(path);
        return rows;
    }

    private SqlCommand Cmd(SqlConnection c, string sql, List<SqlParameter> ps, bool ct, string? ctFrom)
    {
        var cmd = new SqlCommand(sql, c) { CommandTimeout = _x.Options.CommandTimeoutSeconds };
        foreach (var p in ps) cmd.Parameters.Add(new SqlParameter(p.ParameterName, p.SqlDbType) { Value = p.Value, Size = p.Size, Precision = p.Precision, Scale = p.Scale });
        if (ct && !cmd.Parameters.Contains("@ctFrom")) cmd.Parameters.Add(new SqlParameter("@ctFrom", SqlDbType.BigInt) { Value = long.Parse(ctFrom!, CultureInfo.InvariantCulture) });
        return cmd;
    }

    private async Task<long> WriteBatchAsync(StreamWriter w, TableJob j, SqlDataReader r, ManifestTable mt, int batch, CancellationToken ct)
    {
        var cols = new List<(string Name, ColumnInfo? Dest, bool Lob)>();
        for (var i = 0; i < r.FieldCount; i++)
        {
            var n = r.GetName(i); var d = j.Cols.FirstOrDefault(c => c.D.Name == n)?.D ?? j.Translations.SelectMany(t => t.NaturalKey.Select((k, idx) => (Name: SourceSql.StageNk(t, idx), Col: k.DstCol))).FirstOrDefault(x => x.Name == n).Col;
            cols.Add((n, d, d is not null && d.MaxLength < 0 && ValueKinds.Of(d.Type) is ValueKind.Text or ValueKind.Binary or ValueKind.Xml));
        }
        await w.WriteLineAsync($"-- VishAi migration script. Table {j.Src.Full} -> {j.Dst.Full}, batch {batch}, strategy {j.Plan.Strategy}, identity {j.Plan.Identity}.");
        await w.WriteLineAsync("-- No credentials are stored here. One transaction; running it again inserts only what is missing.");
        await w.WriteLineAsync("SET NOCOUNT ON; SET XACT_ABORT ON;");
        await w.WriteLineAsync("DECLARE @ins bigint = 0, @upd bigint = 0, @skip bigint = 0;");
        await w.WriteLineAsync("BEGIN TRANSACTION;");
        await w.WriteLineAsync(DestSql.CreateStage(j));
        var colList = string.Join(", ", cols.Select(c => SchemaSnapshot.Q(c.Name)));
        long rows = 0; var inStmt = 0; long stmtChars = 0; var limit = _x.Options.ScriptMaxStatementKb * 1024L;
        while (await r.ReadAsync(ct))
        {
            if (inStmt == 0) { await w.WriteLineAsync($"INSERT INTO {DestSql.Stage} ({colList}) VALUES"); stmtChars = 0; }
            else await w.WriteLineAsync(",");
            await w.WriteAsync("(");
            for (var i = 0; i < cols.Count; i++)
            {
                if (i > 0) await w.WriteAsync(", ");
                await WriteValueAsync(w, r, i, cols[i].Dest, cols[i].Lob, ct);
            }
            await w.WriteAsync(")");
            rows++; inStmt++; stmtChars += 64;
            if (inStmt >= _x.Options.ScriptRowsPerStatement || stmtChars >= limit) { await w.WriteLineAsync(";"); inStmt = 0; }
        }
        if (inStmt > 0) await w.WriteLineAsync(";");
        if (rows == 0) { await w.WriteLineAsync("ROLLBACK TRANSACTION;"); return 0; }
        await w.WriteLineAsync($"IF (SELECT COUNT_BIG(*) FROM {DestSql.Stage}) <> {rows} THROW 51001, N'The batch was not loaded completely: expected {rows} row(s).', 1;");
        await w.WriteAsync(DestSql.Apply(j, j.Plan.Strategy, DestSql.NeedsIdentityInsert(j)));
        await w.WriteLineAsync($"DROP TABLE {DestSql.Stage};");
        await w.WriteLineAsync(CommitMarker);
        await w.WriteLineAsync("COMMIT TRANSACTION;");
        await w.WriteLineAsync($"SELECT N'{j.Dst.Full.Replace("'", "''")}' AS [table], {batch} AS batch, {rows} AS rows_in_file, @ins AS inserted, @upd AS updated, @skip AS already_there;");
        return rows;
    }

    /// <summary>One value as T-SQL text. Large text and binary values are copied in pieces so a 100 MB JSON never sits in memory whole.</summary>
    private static async Task WriteValueAsync(StreamWriter w, SqlDataReader r, int i, ColumnInfo? dest, bool lob, CancellationToken ct)
    {
        if (await r.IsDBNullAsync(i, ct)) { await w.WriteAsync("NULL"); return; }
        var type = dest?.Type ?? "nvarchar"; var kind = ValueKinds.Of(type);
        if (lob && kind is ValueKind.Text or ValueKind.Xml)
        {
            await w.WriteAsync("N'");
            using var tr = r.GetTextReader(i); var buf = new char[8192]; int n;
            while ((n = await tr.ReadAsync(buf, 0, buf.Length)) > 0) { var s = new string(buf, 0, n); await w.WriteAsync(s.Replace("'", "''")); }
            await w.WriteAsync("'"); return;
        }
        if (lob && kind == ValueKind.Binary)
        {
            await w.WriteAsync("0x");
            await using var st = r.GetStream(i); var buf = new byte[8192]; int n;
            while ((n = await st.ReadAsync(buf, 0, buf.Length, ct)) > 0) await w.WriteAsync(Convert.ToHexString(buf, 0, n));
            return;
        }
        var v = r.GetValue(i);
        await w.WriteAsync(SqlLiteral.Format(v, type));
    }

    private static string RunAll(ScriptManifest m)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- SQLCMD package generated by VishAi. Run it from THIS folder, connected to the destination database:");
        sb.AppendLine("--   sqlcmd -S <server> -d <database> -U <user> -i run-all.sqlcmd -b");
        sb.AppendLine("-- Parents come before children. Each file is one transaction and can be repeated safely.");
        sb.AppendLine(":on error exit");
        foreach (var t in m.Tables) foreach (var f in t.Files) { sb.AppendLine($":r {f.Name}"); sb.AppendLine("GO"); }
        sb.AppendLine("PRINT N'All batch files finished. Now run verify.sql and compare with manifest.json.';");
        return sb.ToString();
    }

    private static string Verify(ScriptManifest m, IReadOnlyList<TableJob> jobs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("-- Row counts of the destination tables after the scripts ran. The scripted rows are a subset of a table when the destination already held data.");
        sb.AppendLine("SET NOCOUNT ON;");
        foreach (var t in m.Tables)
        {
            var j = jobs.FirstOrDefault(x => x.Plan.Table == t.Table); if (j is null) continue;
            sb.AppendLine($"SELECT N'{t.DestTable.Replace("'", "''")}' AS [table], {t.ExpectedRows} AS scripted_rows, COUNT_BIG(*) AS destination_rows FROM {j.DstQ};");
        }
        return sb.ToString();
    }

    private static string Readme(ScriptManifest m) => $"""
        VishAi migration package
        Run: {m.RunId}   Plan: {m.PlanName}
        Generated (UTC): {m.GeneratedUtc:u}
        Source: {m.Source}
        Destination: {m.Destination}
        Tables: {m.Tables.Count}   Files: {m.TotalFiles}   Rows: {m.TotalRows:N0}

        How to run
          1. Take a backup of the destination (or use a copy first).
          2. Connect to the DESTINATION database and run run-all.sqlcmd with sqlcmd (needs -b so it stops on the first error),
             or open the files in order (the number in the name is the order) in SSMS / Azure Data Studio.
          3. Run verify.sql and compare the counts with manifest.json.
        Every file is one transaction. If a file fails, fix the cause and run it again; rows already there are skipped.
        manifest.json lists every file with its row count and SHA-256 checksum. Check a file before running it:
          PowerShell: Get-FileHash <file> -Algorithm SHA256
        No credentials are stored in this folder.
        """;
}
