using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services.Guardrails;

/// <summary>An audit table protected by the chain: its key column, the columns that are sealed (in this order, never changed once deployed) and its time column.</summary>
public sealed record AuditTableSpec(string Table, string Label, string[] Columns, string TimeColumn);

/// <summary>Result of checking one audit table's chain.</summary>
public sealed record ChainReport(string Table, string Label, long Rows, long Sealed, long Unsealed, long? FirstBrokenId, string Verdict, bool Ok);

/// <summary>
/// Tamper evidence for the audit trails. Every row gets <c>RowHash = HMAC-SHA256(key, previous RowHash || canonical row)</c>, sealed in Id
/// order a few seconds after it was written (<see cref="AuditSealer"/>); the newest sealed row of each table is kept in
/// <c>rpt.GuardAuditHeads</c>. Changing, deleting or inserting a row in the middle breaks the chain from that row on; removing rows at the
/// end no longer matches the head. Triggers refuse UPDATE (except sealing an unsealed row) and DELETE, and a foreign key from
/// <c>rpt.GuardAuditPins</c> makes TRUNCATE fail. The key comes from <c>Guard:AuditKey</c> (base64, kept outside the database: strongest)
/// or, when that is not set, a random key stored protected in <c>rpt.GuardSettings</c> (someone holding both the database and the Data
/// Protection keys could re-seal; the Guardrails page says which one is in use).
/// </summary>
public static class AuditChain
{
    public static readonly AuditTableSpec[] Tables =
    {
        new("rpt.MonitorAudit", "Monitoring and guardrail audit",
            new[] { "Id", "WhenUtc", "UserName", "TargetId", "TargetName", "DatabaseName", "Action", "Statement", "Success", "DurationMs", "Detail" }, "WhenUtc"),
        new("rpt.AzsAudit", "Azure Storage audit",
            new[] { "Id", "WhenUtc", "UserName", "Role", "AccountId", "AccountName", "Container", "BlobName", "Operation", "JobId", "RunId", "Success", "Detail", "Error" }, "WhenUtc"),
        new("rpt.ProfilerFixEvents", "SQL Profiler fix history",
            new[] { "Id", "FixId", "CandidateId", "Utc", "UserName", "Action", "FromState", "ToState", "Note", "Environment", "Details" }, "Utc"),
    };

    /// <summary>The trigger that refuses changes and deletes. Only sealing (RowHash from NULL to a value, nothing else) is let through.</summary>
    public static string TriggerSql(AuditTableSpec t)
    {
        var name = "TR_" + t.Table.Split('.')[1] + "_Protect";
        var changed = string.Join(" OR ", t.Columns.Skip(1).Select(c => $"UPDATE([{c}])"));
        return $"""
            CREATE TRIGGER rpt.{name} ON {t.Table} AFTER UPDATE, DELETE AS
            BEGIN
                SET NOCOUNT ON;
                IF NOT EXISTS (SELECT 1 FROM inserted)
                BEGIN
                    IF EXISTS (SELECT 1 FROM deleted) BEGIN ROLLBACK TRANSACTION; THROW 51001, 'Audit rows cannot be deleted (VishAi guardrails).', 1; END
                    RETURN;
                END
                IF {changed} OR EXISTS (SELECT 1 FROM deleted WHERE RowHash IS NOT NULL)
                BEGIN ROLLBACK TRANSACTION; THROW 51002, 'Audit rows cannot be changed (VishAi guardrails).', 1; END
            END
            """;
    }

    /// <summary>Unambiguous bytes of a row: every value length-prefixed, nulls marked, dates in round-trip form, numbers invariant.</summary>
    public static byte[] Canonical(IReadOnlyList<object?> values)
    {
        var sb = new StringBuilder();
        foreach (var v in values)
        {
            var s = v switch
            {
                null or DBNull => null,
                DateTime d => DateTime.SpecifyKind(d, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
                bool b => b ? "1" : "0",
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => v.ToString(),
            };
            if (s is null) sb.Append("~;");
            else sb.Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s).Append(';');
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static byte[] Seal(byte[] key, byte[]? previous, IReadOnlyList<object?> values)
    {
        using var h = new HMACSHA256(key);
        var body = Canonical(values);
        var prev = previous ?? Array.Empty<byte>();
        var buf = new byte[prev.Length + body.Length];
        prev.CopyTo(buf, 0); body.CopyTo(buf, prev.Length);
        return h.ComputeHash(buf);
    }

    /// <summary>The chain key: configured (outside the database) or created once and stored protected.</summary>
    public static async Task<(byte[] Key, string Source)> KeyAsync(AppDbContext db, IConfiguration config, IDataProtectionProvider dp, CancellationToken ct)
    {
        var configured = config["Guard:AuditKey"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try { var k = Convert.FromBase64String(configured.Trim()); if (k.Length >= 32) return (k, "configured"); } catch (FormatException) { }
        }
        var protector = dp.CreateProtector("VishAi.Guard.AuditKey.v1");
        var row = await db.GuardSettings.FirstOrDefaultAsync(r => r.Id == 1, ct) ?? throw new InvalidOperationException("Guard settings are missing.");
        if (string.IsNullOrEmpty(row.AuditKeyProtected))
        {
            row.AuditKeyProtected = protector.Protect(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            await db.SaveChangesAsync(ct);
        }
        return (Convert.FromBase64String(protector.Unprotect(row.AuditKeyProtected)), "stored");
    }

    /// <summary>Seals the waiting rows of every table, oldest first. Rows younger than a few seconds wait, so a transaction that commits late keeps the Id order.</summary>
    /// <param name="minAgeSeconds">A row is sealed only once it is this old (by the database clock), and sealing stops at the first younger row, so the
    /// chain never jumps over a row that is still being committed.</param>
    public static async Task<int> SealAsync(SqlConnection conn, byte[] key, CancellationToken ct, int batch = 1000, int minAgeSeconds = 5)
    {
        var total = 0;
        foreach (var t in Tables)
        {
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            await using (var lk = new SqlCommand("EXEC sp_getapplock @Resource = N'vishai-audit-chain', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000;", conn, tx))
                await lk.ExecuteNonQueryAsync(ct);
            var (lastId, lastHash) = await HeadAsync(conn, tx, t, ct);
            var cols = string.Join(", ", t.Columns.Select(c => "[" + c + "]"));
            var rows = new List<object?[]>();
            // Ripe = older than the minimum age; a row dated more than a minute in the future does not hold the chain up for ever.
            await using (var cmd = new SqlCommand($"SELECT TOP (@n) {cols}, CASE WHEN [{t.TimeColumn}] < DATEADD(SECOND, -@age, SYSUTCDATETIME()) OR [{t.TimeColumn}] > DATEADD(MINUTE, 1, SYSUTCDATETIME()) THEN 1 ELSE 0 END FROM {t.Table} WHERE Id > @last ORDER BY Id", conn, tx))
            {
                cmd.Parameters.AddWithValue("@n", batch); cmd.Parameters.AddWithValue("@last", lastId); cmd.Parameters.AddWithValue("@age", minAgeSeconds);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    if (r.GetInt32(t.Columns.Length) == 0) break;   // too young: stop here, never seal past it
                    var v = new object?[t.Columns.Length];
                    for (var i = 0; i < v.Length; i++) v[i] = r.IsDBNull(i) ? null : r.GetValue(i);
                    rows.Add(v);
                }
            }
            foreach (var v in rows)
            {
                var hash = Seal(key, lastHash, v);
                await using var up = new SqlCommand($"UPDATE {t.Table} SET RowHash = @h WHERE Id = @id AND RowHash IS NULL", conn, tx);
                up.Parameters.Add("@h", System.Data.SqlDbType.VarBinary, 32).Value = hash; up.Parameters.AddWithValue("@id", Convert.ToInt64(v[0]));
                await up.ExecuteNonQueryAsync(ct);
                lastId = Convert.ToInt64(v[0]); lastHash = hash; total++;
            }
            if (rows.Count > 0)
            {
                await using var head = new SqlCommand("""
                    MERGE rpt.GuardAuditHeads AS h USING (SELECT @t AS TableName) s ON h.TableName = s.TableName
                    WHEN MATCHED THEN UPDATE SET LastId = @id, LastHash = @h, Sealed = h.Sealed + @n, UpdatedUtc = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN INSERT (TableName, LastId, LastHash, Sealed, UpdatedUtc) VALUES (@t, @id, @h, @n, SYSUTCDATETIME());
                    """, conn, tx);
                head.Parameters.AddWithValue("@t", t.Table); head.Parameters.AddWithValue("@id", lastId);
                head.Parameters.Add("@h", System.Data.SqlDbType.VarBinary, 32).Value = lastHash!; head.Parameters.AddWithValue("@n", (long)rows.Count);
                await head.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        return total;
    }

    private static async Task<(long LastId, byte[]? LastHash)> HeadAsync(SqlConnection conn, SqlTransaction? tx, AuditTableSpec t, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT LastId, LastHash FROM rpt.GuardAuditHeads WHERE TableName = @t", conn, tx);
        cmd.Parameters.AddWithValue("@t", t.Table);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (0, null);
        return (r.GetInt64(0), r.IsDBNull(1) ? null : (byte[])r[1]);
    }

    /// <summary>Recomputes every chain from the first sealed row. Streams; never loads a whole table.</summary>
    public static async Task<List<ChainReport>> VerifyAsync(SqlConnection conn, byte[] key, CancellationToken ct)
    {
        var list = new List<ChainReport>();
        foreach (var t in Tables)
        {
            var (headId, headHash) = await HeadAsync(conn, null, t, ct);
            var cols = string.Join(", ", t.Columns.Select(c => "[" + c + "]"));
            long rows = 0, sealedRows = 0, unsealedInside = 0; long? broken = null; byte[]? prev = null; long lastSealedId = 0; byte[]? lastSealedHash = null;
            await using (var cmd = new SqlCommand($"SELECT {cols}, RowHash FROM {t.Table} ORDER BY Id", conn) { CommandTimeout = 600 })
            await using (var r = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct))
            {
                while (await r.ReadAsync(ct))
                {
                    rows++;
                    var v = new object?[t.Columns.Length];
                    for (var i = 0; i < v.Length; i++) v[i] = await r.IsDBNullAsync(i, ct) ? null : r.GetValue(i);
                    var stored = await r.IsDBNullAsync(v.Length, ct) ? null : (byte[])r.GetValue(v.Length);
                    var id = Convert.ToInt64(v[0]);
                    if (stored is null) { if (id <= headId) unsealedInside++; continue; }
                    sealedRows++;
                    var expect = Seal(key, prev, v);
                    if (broken is null && !CryptographicOperations.FixedTimeEquals(expect, stored)) broken = id;
                    prev = stored; lastSealedId = id; lastSealedHash = stored;
                }
            }
            string verdict; bool ok;
            if (broken is { } b) { verdict = $"Changed: the chain breaks at row {b}. That row, or one before it, was edited, deleted or inserted after it was sealed."; ok = false; }
            else if (headId > 0 && (lastSealedId != headId || lastSealedHash is null || !CryptographicOperations.FixedTimeEquals(lastSealedHash, headHash!)))
            { verdict = $"Rows are missing at the end: the last sealed row should be {headId}, the table's last sealed row is {lastSealedId}."; ok = false; }
            else if (unsealedInside > 0) { verdict = $"{unsealedInside} row(s) inside the sealed range were never sealed (written late or added afterwards)."; ok = false; }
            else { verdict = sealedRows == 0 ? "No sealed rows yet." : "Intact."; ok = true; }
            list.Add(new ChainReport(t.Table, t.Label, rows, sealedRows, rows - sealedRows, broken, verdict, ok));
        }
        return list;
    }
}

/// <summary>Seals new audit rows every few seconds on the instance that gets the lock.</summary>
public sealed class AuditSealer : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<AuditSealer> _log;
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15);
    public AuditSealer(IServiceScopeFactory scopes, ILogger<AuditSealer> log) { _scopes = scopes; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SealOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Sealing the audit trail failed; it is retried."); }
            await Task.Delay(Every, stoppingToken);
        }
    }

    public async Task<int> SealOnceAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var (key, _) = await AuditChain.KeyAsync(db, sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IDataProtectionProvider>(), ct);
        await using var conn = new SqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        return await AuditChain.SealAsync(conn, key, ct);
    }
}
