using System.Data;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;
using Hangfire.Server;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;

namespace ReportScheduler.Services.ZnodeUpgrade;

// Optional backup before an upgrade and restore from a URL or a path on the SQL Server. Native BACKUP/RESTORE run by the server itself
// (Azure Blob URLs through a SAS credential); nothing streams through this app. Not available on Azure SQL Database (automatic backups).

/// <summary>Where a backup file is: an Azure Blob URL (with its SAS token kept apart) or a path the SQL Server can read.</summary>
public sealed record BackupLocation(bool IsUrl, string Target, string? CredentialName, string? Sas, string Display)
{
    private static readonly Regex AbsPath = new(@"^([A-Za-z]:\\|\\\\[^\\]+\\|/)", RegexOptions.Compiled);

    /// <summary>
    /// Parses what the user pasted. A URL must be https on Azure Blob Storage (host contains ".blob.") and carry a SAS token (sig=);
    /// the credential is named after the container, as SQL Server requires. A path must be absolute on the SQL Server.
    /// </summary>
    public static BackupLocation Parse(string? input, bool container = false)
    {
        var s = (input ?? "").Trim();
        if (s.Length == 0) throw new ZupException(container ? "Paste the container URL with its SAS token, or a folder on the SQL Server." : "Paste the backup file URL (with its SAS token) or a path on the SQL Server.");
        if (s.Contains('\n') || s.Contains('\r') || s.Length > 2000) throw new ZupException("That location is not valid.");
        if (s.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) throw new ZupException("Only https URLs are supported.");
            if (!u.Host.Contains(".blob.", StringComparison.OrdinalIgnoreCase)) throw new ZupException("SQL Server restores from Azure Blob Storage URLs (https://<account>.blob.core.windows.net/<container>/<file>). Download other files to a folder the SQL Server can read and paste that path.");
            var parts = u.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || (!container && parts.Length < 2)) throw new ZupException(container ? "The URL must name a container." : "The URL must name the container and the backup file.");
            var sas = u.Query.TrimStart('?');
            if (!sas.Contains("sig=", StringComparison.OrdinalIgnoreCase)) throw new ZupException("The URL has no SAS token (…?sv=…&sig=…). Create a SAS for the container or file with read (restore) or write (backup) permission.");
            var baseUrl = $"https://{u.Host}{u.AbsolutePath.TrimEnd('/')}";
            return new BackupLocation(true, baseUrl, $"https://{u.Host}/{parts[0]}", sas, baseUrl);
        }
        if (!AbsPath.IsMatch(s)) throw new ZupException("A path must be a full path on the SQL Server, for example D:\\Backups\\Shop.bak or /var/opt/mssql/backup/Shop.bak.");
        return new BackupLocation(false, s, null, null, s);
    }

    /// <summary>The file inside a container URL or folder for a new backup.</summary>
    public BackupLocation Child(string fileName) => IsUrl
        ? this with { Target = Target + "/" + Uri.EscapeDataString(fileName), Display = Target + "/" + fileName }
        : this with { Target = Join(Target, fileName), Display = Join(Target, fileName) };

    private static string Join(string folder, string file) => folder.TrimEnd('\\', '/') + (folder.Contains('/') && !folder.Contains('\\') ? "/" : "\\") + file;

    public string Clause => (IsUrl ? "URL = " : "DISK = ") + ZupSql.Lit(Target);
}

/// <summary>One file inside a backup (RESTORE FILELISTONLY).</summary>
public sealed record BackupFile(string LogicalName, string PhysicalName, string Type, long SizeBytes);

/// <summary>The backup set a restore uses (RESTORE HEADERONLY: the last full backup in the file) and its files.</summary>
public sealed record BackupInfo(int Position, string DatabaseName, string? ServerName, DateTime? Started, DateTime? Finished, long BackupSize, long? CompressedSize,
    int SoftwareMajor, bool HasChecksums, List<BackupFile> Files)
{
    public long DataSize => Files.Sum(f => f.SizeBytes);
    public long? BackupDurationMs => Started is DateTime a && Finished is DateTime b && b >= a ? (long)(b - a).TotalMilliseconds : null;
}

/// <summary>SQL text of the backup and restore commands. Pure, so every option is pinned by tests.</summary>
public static class ZupSql
{
    public static string Lit(string s) => "N'" + s.Replace("'", "''") + "'";

    /// <summary>Points SQL Server at the SAS token: the credential is named after the container. Returns whether it existed before (then it is altered, never dropped).</summary>
    public static string Credential(string name, string sas) => $"""
        DECLARE @existed bit = CASE WHEN EXISTS (SELECT 1 FROM sys.credentials WHERE name = {Lit(name)}) THEN 1 ELSE 0 END;
        IF @existed = 1 ALTER CREDENTIAL {ZupText.Quote(name)} WITH IDENTITY = 'SHARED ACCESS SIGNATURE', SECRET = {Lit(sas)};
        ELSE CREATE CREDENTIAL {ZupText.Quote(name)} WITH IDENTITY = 'SHARED ACCESS SIGNATURE', SECRET = {Lit(sas)};
        SELECT @existed;
        """;

    public static string DropCredential(string name) => $"IF EXISTS (SELECT 1 FROM sys.credentials WHERE name = {Lit(name)}) DROP CREDENTIAL {ZupText.Quote(name)};";

    /// <summary>A copy-only backup (does not disturb the regular backup chain), compressed where the edition allows, with page checksums.</summary>
    public static string Backup(string database, BackupLocation to, bool compression)
    {
        var opts = new List<string> { "COPY_ONLY" };
        if (compression) opts.Add("COMPRESSION");
        opts.Add("CHECKSUM");
        if (to.IsUrl) { opts.Add("MAXTRANSFERSIZE = 4194304"); opts.Add("BLOCKSIZE = 65536"); }   // block blobs: larger transfers are faster
        opts.Add("STATS = 5");
        return $"BACKUP DATABASE {ZupText.Quote(database)} TO {to.Clause} WITH {string.Join(", ", opts)};";
    }

    /// <summary>
    /// Restore into <paramref name="target"/>. SQL Server: every file is moved to the given folders as target_logical.ext; REPLACE only when
    /// replacing an existing database. Managed Instance places files itself and cannot replace, so only FROM URL is used there.
    /// </summary>
    public static string Restore(string target, BackupLocation from, BackupInfo info, bool replace, bool managedInstance, string? dataDir, string? logDir)
    {
        if (managedInstance) return $"RESTORE DATABASE {ZupText.Quote(target)} FROM {from.Clause};";
        var opts = new List<string> { $"FILE = {info.Position}" };
        var dataNo = 0;
        foreach (var f in info.Files)
        {
            var log = f.Type == "L";
            var dir = log ? logDir ?? dataDir : dataDir;
            if (dir is null) continue;   // no folder known: the file keeps its original path
            var ext = f.Type switch { "L" => ".ldf", "S" or "F" => "", _ => dataNo++ == 0 ? ".mdf" : ".ndf" };
            opts.Add($"MOVE {Lit(f.LogicalName)} TO {Lit(PathJoin(dir, Safe(target) + "_" + Safe(f.LogicalName) + ext))}");
        }
        if (replace) opts.Add("REPLACE");
        if (info.HasChecksums) opts.Add("CHECKSUM");
        opts.Add("RECOVERY"); opts.Add("STATS = 5");
        return $"RESTORE DATABASE {ZupText.Quote(target)} FROM {from.Clause} WITH {string.Join(", ", opts)};";
    }

    private static string Safe(string s) => Regex.Replace(s, @"[^A-Za-z0-9_.-]", "_");
    private static string PathJoin(string dir, string file) => dir.TrimEnd('\\', '/') + (dir.Contains('/') && !dir.Contains('\\') ? "/" : "\\") + file;

    private static readonly Regex Percent = new(@"^\s*(\d{1,3})\s+percent processed", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    /// <summary>"35 percent processed." (the STATS messages) as a number.</summary>
    public static int? PercentOf(string message) => Percent.Match(message) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var p) && p <= 100 ? p : null;
}

/// <summary>How long a backup or restore will take, and how long is left.</summary>
public static class ZupDbEta
{
    /// <summary>
    /// Before starting: the speed measured on earlier operations of the same kind on this server (bytes per millisecond), else for a restore
    /// how long the backup itself took (a restore usually takes about as long, up to a third longer). No basis means no estimate.
    /// </summary>
    public static (long? Ms, string Basis) Before(string kind, long bytes, IReadOnlyList<(long Bytes, long Ms)> measured, long? backupDurationMs)
    {
        var use = measured.Where(m => m.Bytes > 0 && m.Ms > 0).ToList();
        if (use.Count > 0 && bytes > 0)
            return ((long)(bytes * (use.Sum(m => (double)m.Ms) / use.Sum(m => (double)m.Bytes))), $"measured on {use.Count} earlier {kind.ToLowerInvariant()}(s) on this server");
        if (kind == "Restore" && backupDurationMs is long d)
            return ((long)(Math.Max(d, 5000) * 1.3), "estimated from how long the backup took (first restore on this server)");
        return (null, kind == "Restore" ? "no estimate yet" : "no estimate yet: this first backup is timed");
    }

    /// <summary>While running: from the percentage SQL Server reports; before the first percentage, what is left of the estimate.</summary>
    public static long? Remaining(long elapsedMs, int percent, long? estimateMs)
    {
        if (percent >= 100) return 0;
        if (percent >= 5) return (long)(elapsedMs * (100.0 - percent) / percent);
        return estimateMs is long e ? Math.Max(0, e - elapsedMs) : null;
    }
}

public sealed record ZupBackupBody(string? Ref, string? Database, string? Destination);
public sealed record ZupReadBody(string? Ref, string? Source);
public sealed record ZupRestoreBody(string? Ref, string? Source, string? Target, bool Replace, string? TypedName);

/// <summary>Backup and restore operations of ZnodeUpgrade.</summary>
public sealed class ZupDbOps
{
    private readonly AppDbContext _db; private readonly ZupService _svc; private readonly ConnectionProtector _protector; private readonly IBackgroundJobClient _jobs; private readonly MonitorAuditor _audit;

    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public ZupDbOps(AppDbContext db, ZupService svc, ConnectionProtector protector, IBackgroundJobClient jobs, MonitorAuditor audit, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    { _db = db; _svc = svc; _protector = protector; _jobs = jobs; _audit = audit; _gate = gate; }

    public sealed record ServerInfo(int Edition, int Major, string? DataDir, string? LogDir, string? BackupDir)
    {
        public bool Azure => Edition == 5;
        public bool ManagedInstance => Edition == 8;
        public bool Express => Edition == 4;
    }

    public static async Task<ServerInfo> ServerInfoAsync(SqlConnection c, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("""
            SELECT CAST(SERVERPROPERTY('EngineEdition') AS int), CAST(SERVERPROPERTY('ProductMajorVersion') AS int),
                   CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(400)), CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(400)),
                   CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400))
            """, c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        return new ServerInfo(r.IsDBNull(0) ? 0 : r.GetInt32(0), r.IsDBNull(1) ? 0 : r.GetInt32(1), S(2), S(3), S(4));
    }

    private async Task<string> KeyAsync(SqlConnection master, string database, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT CAST(@@SERVERNAME AS nvarchar(256))", master) { CommandTimeout = 30 };
        return ((await cmd.ExecuteScalarAsync(ct) as string ?? "") + "|" + database).ToLowerInvariant();
    }

    private async Task<List<(long Bytes, long Ms)>> MeasuredAsync(string kind, string serverPrefix, CancellationToken ct) =>
        (await _db.ZupDbOps.AsNoTracking().Where(o => o.Kind == kind && o.Status == "Completed" && o.SizeBytes != null && o.DurationMs != null && o.TargetKey.StartsWith(serverPrefix))
            .OrderByDescending(o => o.Id).Take(10).Select(o => new { o.SizeBytes, o.DurationMs }).ToListAsync(ct)).Select(o => (o.SizeBytes!.Value, o.DurationMs!.Value)).ToList();

    /// <summary>What the panel needs: whether backup/restore is possible here, the server's default backup folder, recent operations, the backup estimate.</summary>
    public async Task<object> StateAsync(string? connRef, string? database, CancellationToken ct)
    {
        await using var c = await _svc.OpenAsync(connRef, "master", ct);
        var si = await ServerInfoAsync(c, ct);
        long? size = null; var history = new List<(long, long)>();
        if (!si.Azure && MonitorTargets.IsValidDatabaseName(database))
        {
            // used space of the database, and full backups this server has already made of it (msdb), for the estimate
            try
            {
                await using var cmd = new SqlCommand("SELECT SUM(CAST(size AS bigint)) * 8192 FROM sys.master_files WHERE database_id = DB_ID(@db) AND type = 0", c) { CommandTimeout = 15 };
                cmd.Parameters.AddWithValue("@db", database!.Trim());
                size = await cmd.ExecuteScalarAsync(ct) is long l ? l : null;
                await using var h = new SqlCommand("SELECT TOP (5) COALESCE(compressed_backup_size, backup_size), DATEDIFF_BIG(MILLISECOND, backup_start_date, backup_finish_date) FROM msdb.dbo.backupset WHERE database_name = @db AND type = 'D' AND backup_finish_date > backup_start_date ORDER BY backup_finish_date DESC", c) { CommandTimeout = 15 };
                h.Parameters.AddWithValue("@db", database!.Trim());
                await using var r = await h.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) if (!r.IsDBNull(0) && !r.IsDBNull(1)) history.Add((Convert.ToInt64(r.GetValue(0)), Convert.ToInt64(r.GetValue(1))));
            }
            catch (SqlException) { }
        }
        var key = MonitorTargets.IsValidDatabaseName(database) ? await KeyAsync(c, database!.Trim(), ct) : "";
        var prefix = key.Split('|')[0] + "|";
        var measured = (await MeasuredAsync("Backup", prefix, ct)).Concat(history).ToList();
        var est = size is long b ? ZupDbEta.Before("Backup", b, measured, null) : (null, "the database size could not be read");
        var ops = await _db.ZupDbOps.AsNoTracking().Where(o => o.TargetKey.StartsWith(prefix)).OrderByDescending(o => o.Id).Take(10).ToListAsync(ct);
        return new
        {
            available = !si.Azure, azure = si.Azure, managedInstance = si.ManagedInstance, defaultBackupDir = si.BackupDir, sizeBytes = size,
            backupEstimateMs = est.Item1, backupEstimateBasis = est.Item2, ops = ops.Select(Dto)
        };
    }

    public object Dto(ZupDbOp o)
    {
        var elapsed = o.StartedUtc is DateTime s ? (long)((o.FinishedUtc ?? DateTime.UtcNow) - s).TotalMilliseconds : 0;
        return new
        {
            o.Id, o.Kind, o.InstanceName, o.DatabaseName, o.Location, o.ReplaceExisting, o.Status, o.Percent, o.EstimateMs, o.EstimateBasis, o.SizeBytes, o.DurationMs, o.Error,
            o.CreatedBy, o.CreatedUtc, o.StartedUtc, o.FinishedUtc, elapsedMs = elapsed,
            remainingMs = o.Status is "Running" ? ZupDbEta.Remaining(elapsed, o.Percent, o.EstimateMs) : o.Status == "Queued" ? o.EstimateMs : null
        };
    }

    public async Task<long> StartBackupAsync(ZupBackupBody b, string? user, CancellationToken ct)
    {
        if (!MonitorTargets.IsValidDatabaseName(b.Database)) throw new ZupException("Choose a database.");
        var db = b.Database!.Trim();
        await using var c = await _svc.OpenAsync(b.Ref, "master", ct);
        var si = await ServerInfoAsync(c, ct);
        if (si.Azure) throw new ZupException("Azure SQL Database keeps automatic backups (point-in-time restore); a native backup is not possible there.");
        var folder = string.IsNullOrWhiteSpace(b.Destination) ? si.BackupDir ?? throw new ZupException("The server's default backup folder is unknown. Enter a folder on the SQL Server or a container URL.") : b.Destination!;
        var loc = BackupLocation.Parse(folder, container: true);
        if (si.ManagedInstance && !loc.IsUrl) throw new ZupException("Managed Instance backs up to Azure Blob Storage only: paste a container URL with a SAS token.");
        var file = loc.Child($"{Regex.Replace(db, @"[^A-Za-z0-9_.-]", "_")}_PreUpgrade_{DateTime.UtcNow:yyyyMMdd_HHmmss}.bak");
        var key = await KeyAsync(c, db, ct);
        var state = (JsonElement)JsonSerializer.SerializeToElement(await StateAsync(b.Ref, db, ct), ZupText.Json);
        var op = new ZupDbOp
        {
            Kind = "Backup", ConnRef = b.Ref!, InstanceName = await _svc.InstanceNameAsync(b.Ref!, ct), DatabaseName = db, TargetKey = key, Location = file.Display,
            SecretProtected = file.IsUrl ? _protector.Protect(JsonSerializer.Serialize(new { file.Target, file.CredentialName, file.Sas })) : null,
            DetailJson = JsonSerializer.Serialize(new { compression = !si.Express, target = file.IsUrl ? null : file.Target }),
            EstimateMs = state.TryGetProperty("backupEstimateMs", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt64() : null,
            EstimateBasis = state.TryGetProperty("backupEstimateBasis", out var eb) ? eb.GetString() : null,
            SizeBytes = state.TryGetProperty("sizeBytes", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : null, CreatedBy = user
        };
        return await QueueAsync(op, $"Backup of {db} to {file.Display}", user, ct);
    }

    /// <summary>Reads the backup file (header and file list) without restoring it, and estimates the restore time.</summary>
    public async Task<object> ReadAsync(ZupReadBody b, CancellationToken ct)
    {
        var loc = BackupLocation.Parse(b.Source);
        await using var c = await _svc.OpenAsync(b.Ref, "master", ct);
        var si = await ServerInfoAsync(c, ct);
        if (si.Azure) throw new ZupException("Azure SQL Database cannot restore native backups. Use point-in-time restore in the Azure portal, or import a .bacpac.");
        if (si.ManagedInstance && !loc.IsUrl) throw new ZupException("Managed Instance restores from Azure Blob Storage URLs only.");
        var info = await WithCredentialAsync(c, loc, () => ReadInfoAsync(c, loc, ct), ct);
        if (info.SoftwareMajor > si.Major && si.Major > 0)
            throw new ZupException($"The backup was made on a newer SQL Server (version {info.SoftwareMajor}) than this server (version {si.Major}); it cannot be restored here.");
        var prefix = (await KeyAsync(c, "", ct)).Split('|')[0] + "|";
        var (ms, basis) = ZupDbEta.Before("Restore", info.CompressedSize ?? info.BackupSize, await MeasuredAsync("Restore", prefix, ct), info.BackupDurationMs);
        return new
        {
            location = loc.Display, info.DatabaseName, info.ServerName, info.Started, info.Finished, info.BackupSize, info.CompressedSize, dataSize = info.DataSize, info.SoftwareMajor,
            info.HasChecksums, files = info.Files, estimateMs = ms, estimateBasis = basis, managedInstance = si.ManagedInstance
        };
    }

    public async Task<long> StartRestoreAsync(ZupRestoreBody b, string? user, CancellationToken ct)
    {
        var loc = BackupLocation.Parse(b.Source);
        if (!MonitorTargets.IsValidDatabaseName(b.Target) || b.Target!.Trim() is "master" or "model" or "msdb" or "tempdb") throw new ZupException("Choose the database to restore into.");
        var target = b.Target!.Trim();
        if (!string.Equals((b.TypedName ?? "").Trim(), target, StringComparison.Ordinal)) throw new ZupException($"Type the database name {target} to confirm the restore.");
        if (_gate is not null)
        {
            var d = await _gate.CheckAsync(new("ZnodeRestore", b.Ref ?? "", target, $"RESTORE DATABASE [{target}]", null, user, Confirmed: true, Summary: b.Replace ? "replace existing" : "new database"), ct);
            if (!d.Allowed) throw new ZupException(d.Message);
        }
        await using var c = await _svc.OpenAsync(b.Ref, "master", ct);
        var si = await ServerInfoAsync(c, ct);
        if (si.Azure) throw new ZupException("Azure SQL Database cannot restore native backups.");
        bool exists;
        await using (var cmd = new SqlCommand("SELECT CASE WHEN DB_ID(@db) IS NULL THEN 0 ELSE 1 END", c) { CommandTimeout = 30 })
        { cmd.Parameters.AddWithValue("@db", target); exists = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1; }
        if (exists && !b.Replace) throw new ZupException($"Database {target} already exists. Choose Replace, or another name.");
        if (!exists && b.Replace) throw new ZupException($"Database {target} does not exist, so there is nothing to replace.");
        if (exists && si.ManagedInstance) throw new ZupException("Managed Instance cannot restore over an existing database: restore under a new name.");
        var key = await KeyAsync(c, target, ct);
        if (await _db.ZupRuns.AnyAsync(r => r.TargetKey == key && r.Status == "Running", ct)) throw new ZupException("An upgrade is running on this database right now. Wait for it or stop it first.");
        var info = await WithCredentialAsync(c, loc, () => ReadInfoAsync(c, loc, ct), ct);
        var prefix = key.Split('|')[0] + "|";
        var (ms, basis) = ZupDbEta.Before("Restore", info.CompressedSize ?? info.BackupSize, await MeasuredAsync("Restore", prefix, ct), info.BackupDurationMs);
        var op = new ZupDbOp
        {
            Kind = "Restore", ConnRef = b.Ref!, InstanceName = await _svc.InstanceNameAsync(b.Ref!, ct), DatabaseName = target, TargetKey = key, Location = loc.Display,
            SecretProtected = _protector.Protect(JsonSerializer.Serialize(new { loc.Target, loc.CredentialName, loc.Sas, loc.IsUrl })), ReplaceExisting = exists,
            DetailJson = JsonSerializer.Serialize(info, ZupText.Json), EstimateMs = ms, EstimateBasis = basis, SizeBytes = info.CompressedSize ?? info.BackupSize, CreatedBy = user
        };
        return await QueueAsync(op, $"Restore of {loc.Display} into {target}{(exists ? " (replacing it)" : "")}", user, ct);
    }

    private async Task<long> QueueAsync(ZupDbOp op, string what, string? user, CancellationToken ct)
    {
        _db.ZupDbOps.Add(op);
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { _db.Entry(op).State = EntityState.Detached; throw new ZupException("A backup or restore of this database is already queued or running."); }
        op.HangfireJobId = _jobs.Enqueue<ZupDbOpJob>(j => j.RunAsync(op.Id, null, CancellationToken.None));
        await _db.SaveChangesAsync(ct);
        await _audit.WriteAsync(user, null, op.DatabaseName, "ZnodeUpgrade" + op.Kind, null, true, 0, $"#{op.Id} queued: {what}");
        return op.Id;
    }

    /// <summary>Runs <paramref name="work"/> with the SAS credential in place; a credential this call created is dropped afterwards.</summary>
    public static async Task<T> WithCredentialAsync<T>(SqlConnection c, BackupLocation loc, Func<Task<T>> work, CancellationToken ct)
    {
        if (!loc.IsUrl) return await work();
        bool existed;
        try { await using var cmd = new SqlCommand(ZupSql.Credential(loc.CredentialName!, loc.Sas!), c) { CommandTimeout = 30 }; existed = Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct)); }
        catch (SqlException ex) { throw new ZupException("The SAS credential could not be created (the login needs ALTER ANY CREDENTIAL): " + ZupText.Sanitize(ex.Message, 300)); }
        try { return await work(); }
        finally
        {
            if (!existed) try { await using var d = new SqlCommand(ZupSql.DropCredential(loc.CredentialName!), c) { CommandTimeout = 30 }; await d.ExecuteNonQueryAsync(CancellationToken.None); } catch (SqlException) { }
        }
    }

    public static async Task<BackupInfo> ReadInfoAsync(SqlConnection c, BackupLocation loc, CancellationToken ct)
    {
        try
        {
            int position = 0; string dbName = ""; string? server = null; DateTime? started = null, finished = null; long size = 0; long? compressed = null; int major = 0; bool checksums = false;
            await using (var cmd = new SqlCommand($"RESTORE HEADERONLY FROM {loc.Clause};", c) { CommandTimeout = 300 })
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                int Col(string n) { try { return r.GetOrdinal(n); } catch (IndexOutOfRangeException) { return -1; } }
                while (await r.ReadAsync(ct))
                {
                    if (Convert.ToInt32(r.GetValue(Col("BackupType"))) != 1) continue;   // the last full database backup in the file
                    object? V(string n) { var i = Col(n); return i < 0 || r.IsDBNull(i) ? null : r.GetValue(i); }
                    position = Convert.ToInt32(V("Position")); dbName = Convert.ToString(V("DatabaseName")) ?? ""; server = Convert.ToString(V("ServerName"));
                    started = V("BackupStartDate") as DateTime?; finished = V("BackupFinishDate") as DateTime?; size = Convert.ToInt64(V("BackupSize") ?? 0L);
                    compressed = V("CompressedBackupSize") is { } cs ? Convert.ToInt64(cs) : null; major = Convert.ToInt32(V("SoftwareVersionMajor") ?? 0);
                    checksums = V("HasBackupChecksums") is { } hc && Convert.ToBoolean(hc);
                }
            }
            if (position == 0) throw new ZupException("The file holds no full database backup.");
            var files = new List<BackupFile>();
            await using (var cmd = new SqlCommand($"RESTORE FILELISTONLY FROM {loc.Clause} WITH FILE = {position};", c) { CommandTimeout = 300 })
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct))
                    files.Add(new BackupFile(r.GetString(r.GetOrdinal("LogicalName")), r.GetString(r.GetOrdinal("PhysicalName")), r.GetString(r.GetOrdinal("Type")), Convert.ToInt64(r.GetValue(r.GetOrdinal("Size")))));
            return new BackupInfo(position, dbName, server, started, finished, size, compressed, major, checksums, files);
        }
        catch (SqlException ex) { throw new ZupException("The backup file could not be read: " + ZupText.Sanitize(ex.Message, 500)); }
    }
}

/// <summary>Runs one backup or restore. Never retried automatically; progress comes from the STATS messages of the server.</summary>
public sealed class ZupDbOpJob
{
    private readonly AppDbContext _db; private readonly ZupService _svc; private readonly ConnectionProtector _protector; private readonly IServiceScopeFactory _scopes;
    private readonly MonitorAuditor _audit; private readonly ILogger<ZupDbOpJob> _log;

    private readonly ReportScheduler.Services.Guardrails.WriteGate? _gate;
    public ZupDbOpJob(AppDbContext db, ZupService svc, ConnectionProtector protector, IServiceScopeFactory scopes, MonitorAuditor audit, ILogger<ZupDbOpJob> log, ReportScheduler.Services.Guardrails.WriteGate? gate = null)
    { _db = db; _svc = svc; _protector = protector; _scopes = scopes; _audit = audit; _log = log; _gate = gate; }

    private sealed record Secret(string Target, string? CredentialName, string? Sas, bool IsUrl = true);

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("Znode backup/restore {0}")]
    public async Task RunAsync(long id, PerformContext? context, CancellationToken ct)
    {
        var claimed = await _db.ZupDbOps.Where(o => o.Id == id && o.Status == "Queued")
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, "Running").SetProperty(o => o.StartedUtc, DateTime.UtcNow).SetProperty(o => o.HeartbeatUtc, DateTime.UtcNow), CancellationToken.None);
        var op = await _db.ZupDbOps.FirstOrDefaultAsync(o => o.Id == id, CancellationToken.None);
        if (op is null) return;
        if (claimed == 0)
        {
            if (op.Status == "Running") await FinishAsync(op, "Failed", "The application restarted during the operation: its outcome is unknown. Check the database before using it.", null);
            return;
        }
        await _db.Entry(op).ReloadAsync(CancellationToken.None);
        if (op.Kind != "Backup" && _gate is not null)
        {
            // checked again when it runs: the lock switch or Allow changes may have changed since it was queued
            var d = await _gate.CheckAsync(new("ZnodeRestore", op.ConnRef, op.DatabaseName, $"RESTORE DATABASE [{op.DatabaseName}]", null, op.CreatedBy, Confirmed: true, Summary: "op " + op.Id), CancellationToken.None);
            if (!d.Allowed) { await FinishAsync(op, "Failed", d.Message, null); return; }
        }
        var percent = 0;
        using var beat = new CancellationTokenSource();
        var reporter = ReportAsync(id, () => percent, beat.Token);
        var sw = Stopwatch.StartNew();
        string? error = null;
        try
        {
            await using var c = await _svc.OpenAsync(op.ConnRef, "master", ct);
            c.InfoMessage += (_, e) => { foreach (SqlError m in e.Errors) if (ZupSql.PercentOf(m.Message) is int p) percent = p; };
            var si = await ZupDbOps.ServerInfoAsync(c, ct);
            var secret = op.SecretProtected is null ? null : JsonSerializer.Deserialize<Secret>(_protector.Unprotect(op.SecretProtected));
            if (op.Kind == "Backup")
            {
                var detail = JsonDocument.Parse(op.DetailJson ?? "{}").RootElement;
                var loc = secret is not null ? new BackupLocation(true, secret.Target, secret.CredentialName, secret.Sas, op.Location ?? "")
                    : new BackupLocation(false, detail.GetProperty("target").GetString()!, null, null, op.Location ?? "");
                var compression = detail.TryGetProperty("compression", out var cp) && cp.GetBoolean();
                await ZupDbOps.WithCredentialAsync(c, loc, async () => { await ExecAsync(c, ZupSql.Backup(op.DatabaseName, loc, compression), ct); return 0; }, ct);
            }
            else
            {
                var loc = new BackupLocation(secret!.IsUrl, secret.Target, secret.CredentialName, secret.Sas, op.Location ?? "");
                var info = JsonSerializer.Deserialize<BackupInfo>(op.DetailJson!, ZupText.Json)!;
                string? dataDir = si.DataDir, logDir = si.LogDir;
                if (op.ReplaceExisting)
                {
                    // keep the replaced database's folders; take it over first (other connections are closed) so the restore is not blocked
                    dataDir = await FolderOfAsync(c, op.DatabaseName, 0, ct) ?? dataDir;
                    logDir = await FolderOfAsync(c, op.DatabaseName, 1, ct) ?? logDir;
                    await ExecAsync(c, $"ALTER DATABASE {ZupText.Quote(op.DatabaseName)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;", ct);
                }
                try { await ZupDbOps.WithCredentialAsync(c, loc, async () => { await ExecAsync(c, ZupSql.Restore(op.DatabaseName, loc, info, op.ReplaceExisting, si.ManagedInstance, dataDir, logDir), ct); return 0; }, ct); }
                finally
                {
                    if (op.ReplaceExisting)
                        try { await ExecAsync(c, $"IF DB_ID({ZupSql.Lit(op.DatabaseName)}) IS NOT NULL AND DATABASEPROPERTYEX({ZupSql.Lit(op.DatabaseName)}, 'UserAccess') = 'SINGLE_USER' ALTER DATABASE {ZupText.Quote(op.DatabaseName)} SET MULTI_USER;", CancellationToken.None); }
                        catch (SqlException ex) { _log.LogWarning(ex, "Could not set {Db} back to MULTI_USER.", op.DatabaseName); }
                }
            }
        }
        catch (Exception ex) when (ex is SqlException or ZupException or InvalidOperationException or IOException or OperationCanceledException)
        {
            error = ex is SqlException s ? string.Join(" ", s.Errors.Cast<SqlError>().Select(e => e.Message)) : ex.Message;
        }
        finally { beat.Cancel(); try { await reporter; } catch (OperationCanceledException) { } }
        _db.ChangeTracker.Clear();
        op = await _db.ZupDbOps.FirstAsync(o => o.Id == id, CancellationToken.None);
        await FinishAsync(op, error is null ? "Completed" : "Failed", error, sw.ElapsedMilliseconds);
    }

    /// <summary>Folder of the first data (type 0) or log (type 1) file of a database, as the server writes paths (Windows or Linux).</summary>
    private static async Task<string?> FolderOfAsync(SqlConnection c, string database, int type, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT TOP (1) physical_name FROM sys.master_files WHERE database_id = DB_ID(@db) AND type = @t ORDER BY file_id", c) { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@db", database); cmd.Parameters.AddWithValue("@t", type);
        if (await cmd.ExecuteScalarAsync(ct) is not string p) return null;
        var cut = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
        return cut > 0 ? p[..cut] : null;
    }

    private static async Task ExecAsync(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 };   // a large database takes as long as it takes; progress shows it is moving
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task FinishAsync(ZupDbOp op, string status, string? error, long? ms)
    {
        ZupService.ForgetDatabaseLists();   // a restored or new database shows in the lists at once
        op.Status = status; op.FinishedUtc = DateTime.UtcNow; op.DurationMs = ms ?? op.DurationMs; op.SecretProtected = null;   // the SAS token is not kept
        if (status == "Completed") op.Percent = 100;
        op.Error = error is null ? null : ZupText.Sanitize(error, 3900);
        await _db.SaveChangesAsync(CancellationToken.None);
        await _audit.WriteAsync(op.CreatedBy, null, op.DatabaseName, "ZnodeUpgrade" + op.Kind, null, status == "Completed", (int)Math.Min(int.MaxValue, ms ?? 0),
            $"#{op.Id} {status.ToLowerInvariant()}: {op.Kind} {(op.Kind == "Backup" ? "to" : "from")} {op.Location}{(error is null ? "" : " — " + ZupText.Sanitize(error, 300))}");
    }

    private async Task ReportAsync(long id, Func<int> percent, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var p = percent();
                await db.ZupDbOps.Where(o => o.Id == id && o.Status == "Running").ExecuteUpdateAsync(u => u.SetProperty(o => o.Percent, p).SetProperty(o => o.HeartbeatUtc, DateTime.UtcNow), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogWarning(ex, "Progress of backup/restore {Id} could not be saved.", id); }
        }
    }
}
