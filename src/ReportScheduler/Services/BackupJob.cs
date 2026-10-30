using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using Hangfire;
using Hangfire.Server;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;

namespace ReportScheduler.Services;

/// <summary>
/// The Hangfire job for database backups: back up to Azure Blob Storage, then email a time-limited download link.
/// Azure SQL Database cannot create a .bak file, so it is exported as a .bacpac through the Azure Resource Manager API;
/// Azure SQL Managed Instance / SQL Server can write a real COPY_ONLY .bak straight to Blob Storage.
/// </summary>
public sealed class BackupJob
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };

    private readonly AppDbContext _db;
    private readonly ConnectionProtector _protector;
    private readonly EmailSender _email;
    private readonly ILogger<BackupJob> _log;
    private readonly BackupOptions _opt;
    private readonly ISqlBackupRunner _sql;
    private BackupRun? _run;     // the run this (scoped, single-use) instance is executing

    /// <summary>Publishes what the run is doing so the console can show a live status. Never fails the backup.</summary>
    private async Task PhaseAsync(string phase)
    {
        if (_run is null) return;
        try { _run.Phase = phase; await _db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) { _log.LogDebug(ex, "Could not publish phase '{Phase}'.", phase); }
    }

    public BackupJob(AppDbContext db, ConnectionProtector protector, EmailSender email, ISqlBackupRunner sql,
        Microsoft.Extensions.Options.IOptions<BackupOptions> opt, ILogger<BackupJob> log)
    {
        _db = db; _protector = protector; _email = email; _sql = sql; _opt = opt.Value; _log = log;
    }

    /// <summary>Kept so jobs already queued by an earlier version (and tests) still run; new jobs use the overload with a PerformContext.</summary>
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("Backup #{0} ({1})")]
    public Task RunAsync(int jobId, string triggeredBy, CancellationToken ct) => RunAsync(jobId, triggeredBy, null, ct);

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [JobDisplayName("Backup #{0} ({1})")]
    public async Task RunAsync(int jobId, string triggeredBy, PerformContext? context, CancellationToken ct)
    {
        var job = await _db.BackupJobs.Include(j => j.TargetDatabase).Include(j => j.StorageAccount)
            .FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) { _log.LogWarning("Backup job {Id} no longer exists; skipping.", jobId); return; }
        if (triggeredBy == "schedule" && !job.IsEnabled) return;

        // The run row exists from the start so the console can show it as "Running" with a time estimate.
        var run = new BackupRun { JobId = job.Id, StartedUtc = DateTime.UtcNow, TriggeredBy = triggeredBy, Status = "Running", DatabaseName = job.DatabaseName };
        var staleBefore = DateTime.UtcNow.AddMinutes(-(Math.Clamp(job.TimeoutMinutes, 5, 1440) + 15));
        foreach (var orphan in await _db.BackupRuns.Where(r => r.JobId == job.Id && r.Status == "Running" && r.StartedUtc < staleBefore).ToListAsync(ct))
        {
            orphan.Status = "Interrupted";
            orphan.Phase = "The app stopped while this backup was running";
        }

        run.Phase = "Starting";
        run.HangfireJobId = context?.BackgroundJob?.Id;
        _db.BackupRuns.Add(run);
        await _db.SaveChangesAsync(CancellationToken.None);
        _run = run;

        var sw = Stopwatch.StartNew();
        try
        {
            var target = job.TargetDatabase!;
            if (!target.IsActive) throw new InvalidOperationException($"Target database '{target.Name}' is inactive.");

            var targetConn = new SqlConnectionStringBuilder(_protector.Unprotect(target.ConnectionStringProtected));
            var database = string.IsNullOrWhiteSpace(job.DatabaseName) ? targetConn.InitialCatalog : job.DatabaseName.Trim();
            run.DatabaseName = database;

            // Size + estimate first, so the console shows "est. N min" the moment the run starts.
            await PhaseAsync("Reading database size");
            await RecordEstimateAsync(run, job.Mode, targetConn, database, ct);

            var account = job.StorageAccount
                ?? await _db.BackupStorageAccounts.AsNoTracking().OrderBy(a => a.Id).FirstOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("No backup storage account is configured. Open Backups → Storage & access and add one.");

            await PhaseAsync("Checking blob storage");
            var storageConn = _protector.Unprotect(account.ConnectionProtected);
            var container = new BlobContainerClient(storageConn, account.Container);
            await container.CreateIfNotExistsAsync(cancellationToken: ct);

            var ext = BackupModes.IsBak(job.Mode) ? "bak" : "bacpac";
            var blobName = BuildBlobName(job.BlobFolder, database, DateTime.UtcNow, ext);
            var blob = container.GetBlobClient(blobName);
            var timeout = TimeSpan.FromMinutes(Math.Clamp(job.TimeoutMinutes, 5, 1440));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            try
            {
                if (job.Mode == BackupModes.CopyOnlyBak)
                    await BackupToUrlAsync(targetConn, database, container, blob, timeout, cts.Token);
                else if (job.Mode == BackupModes.BacpacDirect)
                    await BacpacDirectAsync(targetConn, database, blob, timeout, cts.Token);
                else if (job.Mode == BackupModes.BakViaStaging)
                    await BackupViaStagingAsync(storageConn, container, targetConn, database, blob, timeout, cts.Token);
                else
                {
                    var arm = await _db.BackupSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, ct);
                    await ExportBacpacAsync(arm, storageConn, targetConn, database, blob, timeout, cts.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && cts.IsCancellationRequested)
            {
                throw new InvalidOperationException($"The backup did not finish within the {timeout.TotalMinutes:0}-minute timeout. Raise the timeout on the job, or check the export in the Azure portal.");
            }

            await PhaseAsync("Verifying the file in blob storage");
            BlobProperties props;
            try { props = (await blob.GetPropertiesAsync(cancellationToken: ct)).Value; }
            catch (Azure.RequestFailedException ex) when (ex.Status == 404)
            {
                throw new InvalidOperationException($"The backup reported success but '{blobName}' was not found in container '{account.Container}'.");
            }

            run.BlobName = blobName;
            run.SizeBytes = props.ContentLength;

            if (!blob.CanGenerateSasUri)
                throw new InvalidOperationException("The storage connection string has no account key, so a download link cannot be created. Use a connection string that includes AccountKey.");
            var expires = DateTimeOffset.UtcNow.AddHours(Math.Clamp(account.LinkExpiryHours, 1, 24 * 30));
            var link = blob.GenerateSasUri(BlobSasPermissions.Read, expires);

            await PhaseAsync("Sending the download link by email");
            var tz = SafeZone(job.TimeZoneId);
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
            var subject = ApplyTokens(job.Subject, job.Name, database, local);
            var html = BuildSuccessHtml(job, database, account.Container, blobName, props.ContentLength, link, expires, local, tz.StandardName);
            await _email.SendAsync(EmailListHelper.Split(job.Recipients), EmailListHelper.Split(job.Cc),
                subject, html, Array.Empty<EmailAttachment>(), ct);

            run.Status = "Success";
            run.Phase = "Completed";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host shutdown / deployment: not a failure. Rethrow so Hangfire puts the job back in the queue and restarts it automatically.
            run.Status = "Interrupted";
            run.Phase = "Interrupted by an app restart or shutdown. The backup restarts automatically.";
            _log.LogWarning("Backup {Name} (#{Id}) interrupted by shutdown; Hangfire will restart it.", job.Name, job.Id);
            throw;
        }
        catch (Exception ex)
        {
            run.Status = "Failed";
            run.Phase = $"Failed during: {run.Phase}";
            var err = $"{ex.GetType().Name}: {ex.GetBaseException().Message}\n\n{ex}";
            run.Error = err.Length > 8000 ? err[..8000] : err;
            _log.LogError(ex, "Backup {Name} (#{Id}) failed.", job.Name, job.Id);
            await NotifyFailureAsync(job, ex);
            throw;
        }
        finally
        {
            sw.Stop();
            run.DurationMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);
            job.LastRunUtc = run.StartedUtc;
            job.LastStatus = run.Status;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>Reads the source size and stores a time estimate on the run (best effort; never fails the backup).</summary>
    private async Task RecordEstimateAsync(BackupRun run, string mode, SqlConnectionStringBuilder target, string database, CancellationToken ct)
    {
        if (!_opt.ProbeDatabaseSize) return;
        try
        {
            run.DatabaseSizeBytes = await BackupEstimator.TryGetDatabaseSizeAsync(target, database, ct);
            if (run.DatabaseSizeBytes is not long size) return;
            var history = await _db.BackupRuns.AsNoTracking()
                .Where(r => r.Status == "Success" && r.DatabaseSizeBytes != null && r.Id != run.Id)
                .OrderByDescending(r => r.StartedUtc).Take(10)
                .Select(r => new BackupSample(r.Job!.Mode, r.DatabaseSizeBytes!.Value, r.DurationMs))
                .ToListAsync(ct);
            run.EstimatedMs = (long)BackupEstimator.Estimate(mode, size, history).Typical.TotalMilliseconds;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Could not compute a time estimate for backup run {Id}.", run.Id);
        }
    }

    // ---------- Managed Instance / SQL Server: real .bak ----------

    private async Task BackupToUrlAsync(SqlConnectionStringBuilder server, string database, BlobContainerClient container, BlobClient blob,
        TimeSpan timeout, CancellationToken ct)
    {
        if (!container.CanGenerateSasUri)
            throw new InvalidOperationException("The storage connection string has no account key; a SAS credential for BACKUP TO URL cannot be created.");

        // BACKUP TO URL authenticates with a SAS credential named after the container URL (refreshed on every run).
        var sas = container.GenerateSasUri(
            BlobContainerSasPermissions.Read | BlobContainerSasPermissions.Write | BlobContainerSasPermissions.Create |
            BlobContainerSasPermissions.Add | BlobContainerSasPermissions.List,
            DateTimeOffset.UtcNow + TimeSpan.FromHours(Math.Clamp(Math.Ceiling(timeout.TotalHours) + 2, 3, 24)));   // only as long as this backup can run, not days
        await PhaseAsync("Writing the .bak to blob storage (BACKUP TO URL)");
        await _sql.BackupToUrlAsync(server, database, container.Uri.AbsoluteUri.TrimEnd('/'), sas.Query.TrimStart('?'),
            blob.Uri.AbsoluteUri, timeout, ct);
    }

    /// <summary>
    /// Runs a long step that reports progress from another thread, publishing the latest message as the run's phase.
    /// (The DbContext is not thread-safe, so only this method's own flow ever writes to it.)
    /// </summary>
    private async Task WithProgressAsync(string prefix, Func<Action<string>, Task> work)
    {
        string? latest = null, published = null;
        var task = work(m => latest = m);
        await PhaseAsync(prefix);
        while (!task.IsCompleted)
        {
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(Math.Max(0.05, _opt.PollSeconds / 2))));
            var now = latest;
            if (!task.IsCompleted && !string.IsNullOrWhiteSpace(now) && now != published)
            {
                published = now;
                var text = $"{prefix}: {now.Trim()}";
                await PhaseAsync(text.Length > 150 ? text[..150] : text);
            }
        }
        await task;
    }

    // ---------- Azure SQL Database: BACPAC exported directly by this app (no Azure tenant needed) ----------

    private async Task BacpacDirectAsync(SqlConnectionStringBuilder source, string database, BlobClient blob, TimeSpan timeout, CancellationToken ct)
    {
        var file = TempFile();
        try
        {
            await WithProgressAsync("Exporting the BACPAC from the database", p => _sql.ExportBacpacAsync(source, database, file, timeout, ct, p));
            await PhaseAsync("Uploading the BACPAC to blob storage");
            await blob.UploadAsync(file, overwrite: true, cancellationToken: ct);
        }
        finally
        {
            try { if (File.Exists(file)) File.Delete(file); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not delete temporary file {File}.", file); }
        }
    }

    /// <summary>A unique temporary .bacpac path inside the configured temp folder (created if needed).</summary>
    private string TempFile()
    {
        var dir = string.IsNullOrWhiteSpace(_opt.TempPath) ? Path.GetTempPath() : _opt.TempPath!;
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"vishai-{Guid.NewGuid():N}.bacpac");
    }

    public static bool IsArmConfigured(BackupSettings? s) =>
        s is not null && !string.IsNullOrWhiteSpace(s.TenantId) && !string.IsNullOrWhiteSpace(s.ClientId) &&
        !string.IsNullOrEmpty(s.ClientSecretProtected) && !string.IsNullOrWhiteSpace(s.SubscriptionId) && !string.IsNullOrWhiteSpace(s.ResourceGroup);

    // ---------- Azure SQL Database → real .bak through a staging SQL Server ----------

    /// <summary>
    /// Azure SQL Database cannot back up to .bak, so: export a BACPAC to Blob Storage → download it → import it as a temporary database on a staging
    /// SQL Server → native COPY_ONLY backup straight to the final .bak blob → drop the temporary database and delete the temporary files.
    /// </summary>
    private async Task BackupViaStagingAsync(string storageConn, BlobContainerClient container, SqlConnectionStringBuilder source, string database,
        BlobClient finalBlob, TimeSpan timeout, CancellationToken ct)
    {
        var settings = await _db.BackupSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, ct);
        if (string.IsNullOrWhiteSpace(settings?.StagingConnectionProtected))
            throw new InvalidOperationException("No staging SQL Server is configured. Add one under Backups → Storage & access → Staging SQL Server.");
        var staging = new SqlConnectionStringBuilder(_protector.Unprotect(settings.StagingConnectionProtected));

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        var tempBlob = container.GetBlobClient($".staging/{Regex.Replace(database, @"[^\w\-]+", "_")}_{stamp}.bacpac");
        var tempDb = ("vishai_stage_" + Guid.NewGuid().ToString("N")[..12]);
        var tempFile = TempFile();
        var imported = false;
        try
        {
            if (IsArmConfigured(settings))
            {
                await ExportBacpacAsync(settings, storageConn, source, database, tempBlob, timeout, ct);
                await PhaseAsync("Downloading the BACPAC to the app host");
                await tempBlob.DownloadToAsync(tempFile, ct);
            }
            else   // no Azure tenant / service principal: export straight from the database to a local file
            {
                await WithProgressAsync("Exporting the BACPAC from the database", p => _sql.ExportBacpacAsync(source, database, tempFile, timeout, ct, p));
            }

            imported = true;     // from here on a half-created database may exist, so always try to drop it
            await WithProgressAsync("Importing the BACPAC on the staging SQL Server", p => _sql.ImportBacpacAsync(staging, tempFile, tempDb, timeout, ct, p));
            await BackupToUrlAsync(staging, tempDb, container, finalBlob, timeout, ct);
        }
        finally
        {
            if (imported)
                try { await _sql.DropDatabaseAsync(staging, tempDb, CancellationToken.None); }
                catch (Exception ex) { _log.LogWarning(ex, "Could not drop temporary database {Db} on the staging server; drop it manually.", tempDb); }
            try { if (File.Exists(tempFile)) File.Delete(tempFile); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not delete temporary file {File}.", tempFile); }
            try { await tempBlob.DeleteIfExistsAsync(cancellationToken: CancellationToken.None); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not delete temporary blob {Blob}.", tempBlob.Name); }
        }
    }

    /// <summary>The T-SQL batch for a COPY_ONLY backup to Blob Storage (credential refresh + backup).</summary>
    public static string BuildBackupSql(string credentialName, string sasSecret, string database, string blobUrl) => $"""
        IF EXISTS (SELECT 1 FROM sys.credentials WHERE name = N'{Lit(credentialName)}') DROP CREDENTIAL [{Br(credentialName)}];
        CREATE CREDENTIAL [{Br(credentialName)}] WITH IDENTITY = 'SHARED ACCESS SIGNATURE', SECRET = '{Lit(sasSecret)}';
        BACKUP DATABASE [{Br(database)}] TO URL = N'{Lit(blobUrl)}' WITH COPY_ONLY, COMPRESSION, CHECKSUM, STATS = 10;
        """;

    // ---------- Azure SQL Database: BACPAC via Azure Resource Manager ----------

    private async Task ExportBacpacAsync(BackupSettings? s, string storageConn, SqlConnectionStringBuilder target, string database,
        BlobClient blob, TimeSpan timeout, CancellationToken ct)
    {
        if (s is null || string.IsNullOrWhiteSpace(s.TenantId) || string.IsNullOrWhiteSpace(s.ClientId) || string.IsNullOrEmpty(s.ClientSecretProtected) ||
            string.IsNullOrWhiteSpace(s.SubscriptionId) || string.IsNullOrWhiteSpace(s.ResourceGroup))
            throw new InvalidOperationException("BACPAC export needs the Azure tenant, client id/secret, subscription and resource group. Fill them in under Backups → Storage & access.");
        if (string.IsNullOrEmpty(target.UserID) || string.IsNullOrEmpty(target.Password))
            throw new InvalidOperationException("BACPAC export needs a SQL login (User ID + Password) in the target database's connection string.");

        var accountKey = StorageKey(storageConn)
            ?? throw new InvalidOperationException("The storage connection string must include AccountKey for BACPAC export.");
        var server = ServerName(target.DataSource);
        var clientSecret = _protector.Unprotect(s.ClientSecretProtected);
        var tokens = new TokenCache(_opt.LoginEndpoint.TrimEnd('/'), s.TenantId!, s.ClientId!, clientSecret);

        await PhaseAsync("Azure is exporting the BACPAC (this is the long step)");
        var url = $"{_opt.ArmEndpoint.TrimEnd('/')}/subscriptions/{s.SubscriptionId}/resourceGroups/{s.ResourceGroup}" +
                  $"/providers/Microsoft.Sql/servers/{server}/databases/{Uri.EscapeDataString(database)}/export?api-version=2021-11-01";
        var body = JsonSerializer.Serialize(new
        {
            storageKeyType = "StorageAccessKey",
            storageKey = accountKey,
            storageUri = blob.Uri.AbsoluteUri,
            administratorLogin = target.UserID,
            administratorLoginPassword = target.Password,
            authenticationType = "SQL"
        });

        using var start = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        start.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(ct));
        using var resp = await Http.SendAsync(start, ct);
        if (resp.StatusCode != HttpStatusCode.Accepted && resp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"Azure export request was rejected: {(int)resp.StatusCode} {resp.ReasonPhrase}: {await resp.Content.ReadAsStringAsync(ct)}");

        var poll = resp.Headers.TryGetValues("Azure-AsyncOperation", out var a) ? a.First()
                 : resp.Headers.Location?.AbsoluteUri;
        if (poll is null) return;   // completed synchronously

        var viaLocation = !resp.Headers.Contains("Azure-AsyncOperation");
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.05, _opt.PollSeconds)), ct);
            using var req = new HttpRequestMessage(HttpMethod.Get, poll);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(ct));
            using var r = await Http.SendAsync(req, ct);
            var text = await r.Content.ReadAsStringAsync(ct);

            if (viaLocation)
            {
                if (r.StatusCode == HttpStatusCode.Accepted) continue;
                if (r.IsSuccessStatusCode) return;
                throw new InvalidOperationException($"Azure export failed: {(int)r.StatusCode}: {text}");
            }

            if (!r.IsSuccessStatusCode)
                throw new InvalidOperationException($"Polling the export failed: {(int)r.StatusCode}: {text}");
            using var doc = JsonDocument.Parse(text);
            var status = doc.RootElement.TryGetProperty("status", out var st) ? st.GetString() : null;
            if (string.Equals(status, "Succeeded", StringComparison.OrdinalIgnoreCase)) return;
            if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "Canceled", StringComparison.OrdinalIgnoreCase))
            {
                var msg = doc.RootElement.TryGetProperty("error", out var er) ? er.ToString() : text;
                throw new InvalidOperationException($"Azure export {status}: {msg}");
            }
        }
    }

    private sealed class TokenCache
    {
        private readonly string _login, _tenant, _client, _secret;
        private string? _token; private DateTime _expires;
        public TokenCache(string login, string tenant, string client, string secret) { _login = login; _tenant = tenant; _client = client; _secret = secret; }

        public async Task<string> GetAsync(CancellationToken ct)
        {
            if (_token is not null && DateTime.UtcNow < _expires) return _token;
            using var resp = await Http.PostAsync($"{_login}/{_tenant}/oauth2/v2.0/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = _client, ["client_secret"] = _secret,
                    ["scope"] = "https://management.azure.com/.default", ["grant_type"] = "client_credentials"
                }), ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Could not get an Azure access token ({(int)resp.StatusCode}): {text}");
            using var doc = JsonDocument.Parse(text);
            _token = doc.RootElement.GetProperty("access_token").GetString()!;
            _expires = DateTime.UtcNow.AddSeconds(Math.Max(60, doc.RootElement.GetProperty("expires_in").GetInt32() - 300));
            return _token;
        }
    }

    // ---------- Helpers ----------

    /// <summary>Checks the storage connection string and container; returns a short success message.</summary>
    public static async Task<string> TestStorageAsync(string connectionString, string container, CancellationToken ct)
    {
        var options = new BlobClientOptions();
        options.Retry.MaxRetries = 1; options.Retry.Delay = TimeSpan.FromSeconds(1); options.Retry.NetworkTimeout = TimeSpan.FromSeconds(15);
        var client = new BlobContainerClient(connectionString, container, options);
        await client.CreateIfNotExistsAsync(cancellationToken: ct);
        var count = 0;
        await foreach (var _ in client.GetBlobsAsync(cancellationToken: ct)) { if (++count >= 1) break; }
        var link = client.CanGenerateSasUri ? "download links: OK" : "WARNING: no account key, download links cannot be created";
        return $"Connected to container '{container}' on {client.AccountName} ({link}).";
    }

    public static string BuildBlobName(string? folder, string database, DateTime utc, string ext)
    {
        var prefix = string.IsNullOrWhiteSpace(folder) ? "" : folder.Trim().Trim('/') + "/";
        var safeDb = Regex.Replace(database, @"[^\w\-]+", "_").Trim('_');
        return $"{prefix}{(safeDb.Length == 0 ? "database" : safeDb)}_{utc:yyyyMMdd_HHmmss}.{ext}";
    }

    public static string? StorageKey(string connectionString)
    {
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = part.IndexOf('=');
            if (i > 0 && part[..i].Trim().Equals("AccountKey", StringComparison.OrdinalIgnoreCase))
                return part[(i + 1)..].Trim();
        }
        return null;
    }

    /// <summary>"tcp:myserver.database.windows.net,1433" → "myserver".</summary>
    public static string ServerName(string dataSource)
    {
        var host = dataSource.Trim();
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        var comma = host.IndexOf(',');
        if (comma >= 0) host = host[..comma];
        var dot = host.IndexOf('.');
        return dot >= 0 ? host[..dot] : host;
    }

    private static string Lit(string s) => s.Replace("'", "''");
    private static string Br(string s) => s.Replace("]", "]]");

    private async Task NotifyFailureAsync(BackupJobDefinition job, Exception ex)
    {
        try
        {
            var alertTo = await _email.GetFailureNotificationEmailAsync(CancellationToken.None);
            if (string.IsNullOrWhiteSpace(alertTo)) return;
            var html = $"<div style=\"font-family:Segoe UI,Arial,sans-serif\"><h3 style=\"color:#b91c1c\">Backup failed</h3>" +
                       $"<p><b>{WebUtility.HtmlEncode(job.Name)}</b> ({WebUtility.HtmlEncode(job.TargetDatabase?.Name ?? "?")}) failed at {DateTime.UtcNow:dd MMM yyyy HH:mm} UTC.</p>" +
                       $"<pre style=\"background:#f3f4f6;padding:10px;white-space:pre-wrap\">{WebUtility.HtmlEncode(ex.GetBaseException().Message)}</pre></div>";
            await _email.SendAsync(EmailListHelper.Split(alertTo), Array.Empty<string>(),
                $"[BACKUP FAILED] {job.Name}", html, Array.Empty<EmailAttachment>(), CancellationToken.None);
        }
        catch (Exception notifyEx)
        {
            _log.LogWarning(notifyEx, "Could not send backup failure notification for job {Id}.", job.Id);
        }
    }

    private TimeZoneInfo SafeZone(string id)
    {
        try { return TimeZoneHelper.Find(id); } catch { return TimeZoneInfo.Utc; }
    }

    public static string ApplyTokens(string template, string jobName, string dbName, DateTime local) =>
        template.Replace("{JobName}", jobName, StringComparison.OrdinalIgnoreCase)
                .Replace("{Database}", dbName, StringComparison.OrdinalIgnoreCase)
                .Replace("{DateTime}", local.ToString("dd MMM yyyy HH:mm"), StringComparison.OrdinalIgnoreCase)
                .Replace("{Date}", local.ToString("dd MMM yyyy"), StringComparison.OrdinalIgnoreCase);

    public static string FormatSize(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; var i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return $"{v:0.##} {u[i]}";
    }

    private static string BuildSuccessHtml(BackupJobDefinition job, string database, string container, string blobName,
        long size, Uri link, DateTimeOffset expires, DateTime local, string tzName)
    {
        string E(string s) => WebUtility.HtmlEncode(s);
        var kind = job.Mode switch
        {
            BackupModes.CopyOnlyBak => "COPY_ONLY .bak backup",
            BackupModes.BakViaStaging => "COPY_ONLY .bak backup (restored on a staging server from a BACPAC export)",
            BackupModes.BacpacDirect => "BACPAC export (.bacpac), exported directly from the database",
            _ => "BACPAC export (.bacpac)"
        };
        return $"""
            <div style="font-family:Segoe UI,Arial,sans-serif;max-width:640px">
              <div style="background:linear-gradient(135deg,#4f46e5,#06b6d4);color:#fff;padding:16px 20px;border-radius:10px 10px 0 0">
                <div style="font-size:12px;letter-spacing:.12em;text-transform:uppercase;opacity:.85">VishAi · Database Backup</div>
                <div style="font-size:20px;font-weight:700">Backup completed</div>
              </div>
              <div style="border:1px solid #e5e7eb;border-top:0;padding:18px 20px;border-radius:0 0 10px 10px">
                <table style="border-collapse:collapse;font-size:14px">
                  <tr><td style="padding:4px 16px 4px 0;color:#6b7280">Job</td><td><b>{E(job.Name)}</b></td></tr>
                  <tr><td style="padding:4px 16px 4px 0;color:#6b7280">Database</td><td>{E(database)}</td></tr>
                  <tr><td style="padding:4px 16px 4px 0;color:#6b7280">Type</td><td>{kind}</td></tr>
                  <tr><td style="padding:4px 16px 4px 0;color:#6b7280">File</td><td>{E(container)}/{E(blobName)}</td></tr>
                  <tr><td style="padding:4px 16px 4px 0;color:#6b7280">Size</td><td>{FormatSize(size)}</td></tr>
                  <tr><td style="padding:4px 16px 4px 0;color:#6b7280">Finished</td><td>{local:dd MMM yyyy HH:mm} {E(tzName)}</td></tr>
                </table>
                <p style="margin:18px 0 6px"><a href="{E(link.AbsoluteUri)}" style="background:#4f46e5;color:#fff;text-decoration:none;padding:10px 18px;border-radius:8px;font-weight:600">Download backup</a></p>
                <p style="font-size:12px;color:#6b7280">This link is read-only and expires {expires.UtcDateTime:dd MMM yyyy HH:mm} UTC. The file stays in your storage container after the link expires.</p>
              </div>
            </div>
            """;
    }
}









