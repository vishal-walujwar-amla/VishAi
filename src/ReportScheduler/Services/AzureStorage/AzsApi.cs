using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Azure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using ReportScheduler.Data;
using ReportScheduler.Services.Monitoring;
using ReportScheduler.Services.Users;

namespace ReportScheduler.Services.AzureStorage;

public sealed record AzsFilesBody(int AccountId, string? Container, List<AzsNameTag>? Files, string? Confirm);
public sealed record AzsNameTag(string Name, string? ETag);
public sealed record AzsCopyBody(int AccountId, string? Container, string? Name, int? ToAccountId, string? ToContainer, string? ToName, bool Overwrite, string? ETag);
public sealed record AzsTierBody(int AccountId, string? Container, List<string>? Names, string? Tier);
public sealed record AzsDictBody(int AccountId, string? Container, string? Name, Dictionary<string, string>? Values, string? ETag);
public sealed record AzsSasBody(int AccountId, string? Container, string? Name, int Hours);
public sealed record AzsContainerBody(int AccountId, string? Name, string? Confirm);
public sealed record AzsEnabledBody(bool Enabled);

/// <summary>/api/azure-storage: the Azure Storage Command Center. Rights per request from <see cref="AzsRights"/>; account scope inside each handler; secrets never leave the server.</summary>
public static class AzsApi
{
    private static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase) { "txt", "log", "csv", "json", "xml", "sql", "md", "yml", "yaml", "ini", "config", "ps1", "sh", "html", "htm", "css", "js", "tsv" };
    private static readonly Dictionary<string, string> ImageExt = new(StringComparer.OrdinalIgnoreCase) { ["png"] = "image/png", ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["gif"] = "image/gif", ["webp"] = "image/webp", ["bmp"] = "image/bmp" };
    private static readonly string[] Tiers = { "Hot", "Cool", "Cold", "Archive" };

    public static void MapAzureStorageApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/azure-storage").RequireAuthorization();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var req = ctx.HttpContext.Request;
            var need = AzsRights.Required(req.Method, req.Path.Value ?? "");
            if (!AzsRights.Has(ctx.HttpContext.User, need))
                return Results.Json(new { error = need switch
                {
                    AzsRights.Admin => "Only administrators can do this (connect accounts, approve deleting jobs, delete the files of a preview, delete containers, queue reset and history cleanup).",
                    AzsRights.Manage => "Your role may not change storage (permission \"Azure Storage: manage\").",
                    AzsRights.DeleteFiles or AzsRights.Delete or AzsRights.Preview => "Your role may not delete files (permission \"Azure Storage: delete backups and files\" or \"Azure Storage: manage\").",
                    AzsRights.Files => "Your role may not download or upload files (permission \"Azure Storage: files\").",
                    _ => "Your role may not open the Azure Storage Command Center."
                } }, statusCode: 403);
            if (!HttpMethods.IsGet(req.Method) && !req.Headers.ContainsKey(MonitorApi.CsrfHeader)) return Results.BadRequest(new { error = "Missing request header." });
            try { return await next(ctx); }
            catch (AzsException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (RequestFailedException ex) { return Results.BadRequest(new { error = AzsService.Friendly(ex) }); }
            catch (Azure.Identity.AuthenticationFailedException ex) { return Results.BadRequest(new { error = AzsService.Friendly(ex) }); }
        });

        // ---------------------------------------------------------------- overview
        api.MapGet("/overview", async (AzsService svc, AzsJobService jobs, AzsMaintenance maint, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            await jobs.SweepAsync(ct);
            var accounts = await svc.AccountsAsync(user, ct);
            var ids = accounts.Select(a => a.Id).ToList();
            var inv = await db.AzsRuns.AsNoTracking().Where(r => ids.Contains(r.AccountId) && r.Kind == "Inventory" && r.Status == "Succeeded")
                .GroupBy(r => r.AccountId).Select(g => g.OrderByDescending(r => r.Id).First()).ToListAsync(ct);
            var since = await maint.CountWindowStartAsync(DateTime.UtcNow, ct);
            var recent = await db.AzsRuns.AsNoTracking().Where(r => ids.Contains(r.AccountId) && r.CreatedUtc >= since).OrderByDescending(r => r.Id).Take(200).ToListAsync(ct);
            var jobList = await db.AzsJobs.AsNoTracking().Where(j => !j.IsArchived && ids.Contains(j.AccountId)).ToListAsync(ct);
            var stamp = await jobs.StampAsync(ct);
            return Results.Ok(new
            {
                accounts = accounts.Select(a =>
                {
                    var r = inv.FirstOrDefault(x => x.AccountId == a.Id);
                    return new { account = AzsService.Dto(a), inventory = r is null ? null : new { r.Id, r.FinishedUtc, r.Truncated, summary = r.SummaryJson is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.SummaryJson) } };
                }),
                runs7 = new
                {
                    total = recent.Count, failed = recent.Count(r => r.Status is "Failed" or "CompletedWithErrors"), active = recent.Count(r => r.Active),
                    deleted = recent.Sum(r => r.Deleted), reclaimed = recent.Sum(r => r.BytesReclaimed), skipped = recent.Count(r => r.Status == "Skipped"),
                    sinceUtc = since, resetUtc = await maint.CountersSinceAsync(ct)
                },
                jobs = new
                {
                    total = jobList.Count, scheduled = jobList.Count(j => j.Enabled && !string.IsNullOrWhiteSpace(j.Cron)),
                    waitingApproval = jobList.Count(j => j.Kind == "Cleanup" && j.Mode == "Delete" && j.ApprovedHash != AzsLogic.Hash(j, stamp)),
                    deleting = jobList.Count(j => j.Mode == "Delete")
                },
                recent = recent.Take(15).Select(RunDto)
            });
        });
        api.MapGet("/overview/trend", async (int account, AzsService svc, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            await svc.AccountAsync(account, user, ct, allowDisabled: true);
            var runs = await db.AzsRuns.AsNoTracking().Where(r => r.AccountId == account && r.Kind == "Inventory" && r.Status == "Succeeded").OrderByDescending(r => r.Id).Take(90)
                .Select(r => new { r.FinishedUtc, r.Scanned, r.BytesScanned, r.Truncated, r.SummaryJson }).ToListAsync(ct);
            return Results.Ok(runs.OrderBy(r => r.FinishedUtc).Select(r =>
            {
                long backup = 0;
                if (r.SummaryJson is not null) try { backup = JsonDocument.Parse(r.SummaryJson).RootElement.GetProperty("backupBytes").GetInt64(); } catch { }
                return new { at = r.FinishedUtc, blobs = r.Scanned, bytes = r.BytesScanned, backupBytes = backup, r.Truncated };
            }));
        });

        // ---------------------------------------------------------------- accounts (listing: view; changing: administrators)
        api.MapGet("/accounts", async (AzsService svc, ClaimsPrincipal user, CancellationToken ct) => Results.Ok((await svc.AccountsAsync(user, ct)).Select(AzsService.Dto)));
        api.MapGet("/roles", async (AppDbContext db, CancellationToken ct) => Results.Ok(await db.AppRoles.AsNoTracking().OrderBy(r => r.Name).Select(r => r.Name).ToListAsync(ct)));
        api.MapPost("/accounts", async (AzsAccountBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (a, e) = await svc.SaveAccountAsync(null, b, user, ct);
            return a is null ? Results.BadRequest(new { error = string.Join(" ", e), errors = e }) : Results.Ok(AzsService.Dto(a));
        });
        api.MapPost("/accounts/{id:int}", async (int id, AzsAccountBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (a, e) = await svc.SaveAccountAsync(id, b, user, ct);
            return a is null ? Results.BadRequest(new { error = string.Join(" ", e), errors = e }) : Results.Ok(AzsService.Dto(a));
        });
        api.MapPost("/accounts/test", async (AzsAccountBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(await svc.TestAsync(null, b, user, ct)));
        api.MapPost("/accounts/{id:int}/test", async (int id, AzsService svc, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(await svc.TestAsync(id, null, user, ct)));
        api.MapPost("/accounts/{id:int}/enabled", async (int id, AzsEnabledBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) => { await svc.SetEnabledAsync(id, b.Enabled, user, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/accounts/{id:int}/remove", async (int id, AzsConfirmBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) => { await svc.RemoveAccountAsync(id, b.Confirm, user, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/accounts/import-backup-destinations", async (AzsService svc, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(new { imported = await svc.ImportBackupDestinationsAsync(user, ct) }));

        // ---------------------------------------------------------------- explorer
        api.MapGet("/containers", async (int account, string? prefix, string? next, AzsService svc, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(await svc.ContainersAsync(account, prefix, next, user, ct)));
        api.MapGet("/list", async (int account, string container, string? prefix, bool? flat, string? next, int? size, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
            Results.Ok(await svc.ListAsync(account, container, prefix, flat == true, next, size ?? 200, user, ct)));
        api.MapGet("/files/props", async (int account, string container, string name, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
            await svc.PropertiesAsync(account, container, name, user, ct) is { } p ? Results.Ok(p) : Results.NotFound(new { error = "That file does not exist (any more)." }));
        api.MapGet("/search", async (int account, string? container, string? q, string? ext, long? minSize, long? maxSize, DateTime? after, DateTime? before, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
            Results.Ok(await svc.SearchAsync(account, container, q, ext, minSize, maxSize, after, before, user, ct)));

        api.MapGet("/files/download", async (int account, string container, string name, bool? inline, AzsService svc, HttpContext http, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(account, user, ct); AzsService.Container(container);
            var ext = AzsLogic.Extension(name);
            var asImage = inline == true && ImageExt.TryGetValue(ext, out _);
            AzsDownload d;
            try { d = await svc.Store(a).OpenReadAsync(container, name, ct); }
            catch (Exception ex) { await svc.AuditAsync(user, a, container, name, "BlobDownload", false, error: AzsService.Friendly(ex)); throw; }
            await svc.AuditAsync(user, a, container, name, asImage ? "BlobPreview" : "BlobDownload", true, AzsLogic.Size(d.Length));
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            http.Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'; img-src 'self'";
            http.Response.Headers.CacheControl = "no-store";
            if (asImage) return Results.Stream(d.Content, ImageExt[ext]);
            return Results.Stream(d.Content, "application/octet-stream", AzsLogic.FileName(name));
        });
        api.MapGet("/files/preview", async (int account, string container, string name, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(account, user, ct); AzsService.Container(container);
            var ext = AzsLogic.Extension(name);
            if (ImageExt.ContainsKey(ext)) return Results.Ok(new { kind = "image" });
            if (!TextExt.Contains(ext)) return Results.Ok(new { kind = "none", note = "No preview for this file type. Download it instead." });
            var d = await svc.Store(a).OpenReadAsync(container, name, ct);
            await using var s = d.Content;
            var buf = new byte[256 * 1024]; int read = 0, n;
            while (read < buf.Length && (n = await s.ReadAsync(buf.AsMemory(read), ct)) > 0) read += n;
            await svc.AuditAsync(user, a, container, name, "BlobPreview", true, $"first {AzsLogic.Size(read)}");
            return Results.Ok(new { kind = "text", text = Encoding.UTF8.GetString(buf, 0, read), cut = d.Length > read, size = d.Length });
        });

        // Upload: the file is the raw request body, streamed to Azure (no buffering, no form binding). Overwriting needs "manage".
        api.MapPost("/files/upload", async (int account, string container, string name, bool? overwrite, AzsService svc, HttpContext http, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(account, user, ct); AzsService.Container(container);
            if (AzsLogic.CheckBlobName(name) is { } bad) return Results.BadRequest(new { error = bad });
            if (overwrite == true && !AzsRights.Has(user, AzsRights.Manage)) return Results.Json(new { error = "Replacing an existing file needs the permission \"Azure Storage: manage\"." }, statusCode: 403);
            var max = (long)svc.Options.MaxUploadMb * 1024 * 1024;
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f) f.MaxRequestBodySize = max;
            if (http.Request.ContentLength > max) return Results.BadRequest(new { error = $"The file is larger than the upload limit of {svc.Options.MaxUploadMb} MB." });
            try
            {
                var item = await svc.Store(a).UploadAsync(container, name, http.Request.Body, http.Request.ContentType, overwrite == true, ct);
                await svc.AuditAsync(user, a, container, name, overwrite == true ? "BlobUploadReplace" : "BlobUpload", true, AzsLogic.Size(item.Size));
                return Results.Ok(new { ok = true, item.Name, item.Size, item.ETag });
            }
            catch (RequestFailedException ex) when (ex.Status is 409 or 412)
            {
                await svc.AuditAsync(user, a, container, name, "BlobUpload", false, error: "exists");
                return Results.Conflict(new { error = "A file with that name already exists. Choose another name" + (AzsRights.Has(user, AzsRights.Manage) ? " or tick \"replace\"." : ".") });
            }
            catch (Exception ex) when (ex is not AzsException)
            {
                await svc.AuditAsync(user, a, container, name, "BlobUpload", false, error: AzsService.Friendly(ex));
                return Results.BadRequest(new { error = AzsService.Friendly(ex) });
            }
        });

        // Zip of selected files or of a folder: streamed, at most 500 files and the configured size.
        api.MapGet("/files/zip", async (int account, string container, string? prefix, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "name")] string[]? names, AzsService svc, HttpContext http, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(account, user, ct); AzsService.Container(container);
            var store = svc.Store(a);
            var list = new List<AzsItem>();
            if (names is { Length: > 0 }) { foreach (var n in names.Distinct().Take(501)) if (await store.PropertiesAsync(container, n, ct) is { } p) list.Add(p); }
            else if (!string.IsNullOrEmpty(prefix)) { await foreach (var i in store.ScanAsync(container, prefix, ct)) { list.Add(i); if (list.Count > 500) break; } }
            if (list.Count == 0) return Results.BadRequest(new { error = "Nothing to download." });
            if (list.Count > 500) return Results.BadRequest(new { error = "At most 500 files fit in one zip. Choose fewer files or a smaller folder." });
            var total = list.Sum(i => i.Size); var max = (long)svc.Options.MaxUploadMb * 1024 * 1024;
            if (total > max) return Results.BadRequest(new { error = $"The files total {AzsLogic.Size(total)}, more than the {svc.Options.MaxUploadMb} MB zip limit. Download them one by one." });
            await svc.AuditAsync(user, a, container, prefix, "BlobZipDownload", true, $"{list.Count} file(s), {AzsLogic.Size(total)}");
            http.Response.ContentType = "application/zip";
            var zipName = (prefix?.Trim('/').Replace('/', '_') is { Length: > 0 } p2 ? p2 : container) + ".zip";
            http.Response.Headers.ContentDisposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
                { FileName = new string(zipName.Select(ch => ch < 32 || ch > 126 || ch == '"' || ch == '\\' ? '_' : ch).ToArray()), FileNameStar = zipName }.ToString();
            http.Response.Headers.CacheControl = "no-store";
            await using var body = http.Response.BodyWriter.AsStream();
            using (var zip = new ZipArchive(body, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var i in list)
                {
                    var rel = !string.IsNullOrEmpty(prefix) && i.Name.StartsWith(prefix) ? i.Name[prefix.Length..].TrimStart('/') : AzsLogic.FileName(i.Name);
                    var entry = zip.CreateEntry(AzsLogic.SafeZipPath(rel.Length > 0 ? rel : AzsLogic.FileName(i.Name)), CompressionLevel.Fastest);
                    await using var es = entry.Open();
                    var d = await store.OpenReadAsync(container, i.Name, ct);
                    await using (d.Content) await d.Content.CopyToAsync(es, ct);
                }
            return Results.Empty;
        });

        api.MapPost("/files/copy", (AzsCopyBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) => CopyOrMove(b, false, svc, user, ct));
        api.MapPost("/files/move", (AzsCopyBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) => CopyOrMove(b, true, svc, user, ct));

        // Delete selected files: each only if its ETag still matches what the person saw. Two or more need the container name typed.
        api.MapPost("/files/delete", async (AzsFilesBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(b.AccountId, user, ct); AzsService.Container(b.Container);
            var files = (b.Files ?? new()).Where(f => !string.IsNullOrEmpty(f.Name)).DistinctBy(f => f.Name).ToList();
            if (files.Count == 0) return Results.BadRequest(new { error = "Choose the files to delete." });
            if (files.Count > 500) return Results.BadRequest(new { error = "At most 500 files at once. For more, use a retention preview in the Backup center." });
            if (files.Count > 1 && !string.Equals(b.Confirm?.Trim(), b.Container, StringComparison.Ordinal)) return Results.BadRequest(new { error = "Type the container name to delete several files." });
            var store = svc.Store(a); var results = new List<object>();
            foreach (var f in files)
            {
                var p = await store.PropertiesAsync(b.Container!, f.Name, ct);
                AzsDeleteResult r = p is null ? new("Gone", "already deleted")
                    : p.Protection(DateTime.UtcNow) is { } prot ? new("Protected", prot)
                    : await store.DeleteAsync(b.Container!, f.Name, f.ETag ?? p.ETag, ct);
                await svc.AuditAsync(user, a, b.Container, f.Name, "BlobDelete", r.Result == "Deleted", $"{r.Result}{(p is null ? "" : ", " + AzsLogic.Size(p.Size))}", r.Result is "Failed" or "Changed" or "Protected" ? r.Note : null);
                results.Add(new { f.Name, r.Result, r.Note });
            }
            return Results.Ok(new { results, softDelete = a.SoftDeleteEnabled, softDeleteDays = a.SoftDeleteDays });
        });

        api.MapPost("/files/tier", async (AzsTierBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(b.AccountId, user, ct); AzsService.Container(b.Container);
            if (!Tiers.Contains(b.Tier)) return Results.BadRequest(new { error = "Choose Hot, Cool, Cold or Archive." });
            var names = (b.Names ?? new()).Distinct().Take(501).ToList();
            if (names.Count is 0 or > 500) return Results.BadRequest(new { error = "Choose 1 to 500 files." });
            var store = svc.Store(a); var results = new List<object>();
            foreach (var n in names)
            {
                try { await store.SetTierAsync(b.Container!, n, b.Tier!, ct); results.Add(new { name = n, ok = true }); await svc.AuditAsync(user, a, b.Container, n, "BlobSetTier", true, b.Tier); }
                catch (Exception ex) when (ex is RequestFailedException or AzsException) { var m = AzsService.Friendly(ex); results.Add(new { name = n, ok = false, error = m }); await svc.AuditAsync(user, a, b.Container, n, "BlobSetTier", false, b.Tier, m); }
            }
            return Results.Ok(new { results, note = b.Tier == "Archive" ? "Archived files cannot be read until they are rehydrated (hours), and early deletion is charged." : null });
        });
        api.MapPost("/files/metadata", async (AzsDictBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(b.AccountId, user, ct); AzsService.Container(b.Container);
            var v = b.Values ?? new();
            if (v.Count > 50 || v.Keys.Any(k => !System.Text.RegularExpressions.Regex.IsMatch(k, "^[A-Za-z_][A-Za-z0-9_]{0,63}$"))) return Results.BadRequest(new { error = "Metadata names are letters, digits and _ (a C# identifier), at most 50 entries." });
            if (v.Values.Any(x => x.Any(c => c > 127 || char.IsControl(c)))) return Results.BadRequest(new { error = "Metadata values must be plain ASCII." });
            await svc.Store(a).SetMetadataAsync(b.Container!, b.Name!, v, b.ETag, ct);
            await svc.AuditAsync(user, a, b.Container, b.Name, "BlobSetMetadata", true, string.Join(", ", v.Keys));
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/files/tags", async (AzsDictBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(b.AccountId, user, ct); AzsService.Container(b.Container);
            var v = b.Values ?? new();
            if (v.Count > 10 || v.Any(k => k.Key.Length is 0 or > 128 || k.Value.Length > 256)) return Results.BadRequest(new { error = "At most 10 tags; names 1-128 characters, values up to 256." });
            await svc.Store(a).SetTagsAsync(b.Container!, b.Name!, v, ct);
            await svc.AuditAsync(user, a, b.Container, b.Name, "BlobSetTags", true, string.Join(", ", v.Keys));
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/files/sas", async (AzsSasBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(b.AccountId, user, ct); AzsService.Container(b.Container);
            var hours = Math.Clamp(b.Hours, 1, svc.Options.SasMaxHours);
            var exp = DateTimeOffset.UtcNow.AddHours(hours);
            var uri = await svc.Store(a).SasAsync(b.Container!, b.Name!, false, exp, ct);
            await svc.AuditAsync(user, a, b.Container, b.Name, "BlobLink", true, $"read-only link valid {hours} h (until {exp:yyyy-MM-dd HH:mm} UTC)");
            return Results.Ok(new { url = uri.ToString(), expires = exp });
        });

        api.MapPost("/containers", async (AzsContainerBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(b.AccountId, user, ct);
            if (!AzsLogic.IsContainerName(b.Name) || b.Name!.StartsWith('$')) return Results.BadRequest(new { error = "A container name is 3-63 lower-case letters, digits and single hyphens." });
            await svc.Store(a).CreateContainerAsync(b.Name, ct);
            await svc.AuditAsync(user, a, b.Name, null, "ContainerCreate", true, "private (no anonymous access)");
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/containers/delete", async (AzsContainerBody b, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var a = await svc.AccountAsync(b.AccountId, user, ct); AzsService.Container(b.Name);
            if (!string.Equals(b.Confirm?.Trim(), b.Name, StringComparison.Ordinal)) return Results.BadRequest(new { error = "Type the container name to delete it." });
            var store = svc.Store(a); var count = 0; var protectedCount = 0; var now = DateTime.UtcNow;
            await foreach (var i in store.ScanAsync(b.Name!, null, ct)) { count++; if (i.Protection(now) is not null) protectedCount++; if (count >= 100_000) break; }
            if (count >= 100_000) { await svc.AuditAsync(user, a, b.Name, null, "ContainerDelete", false, error: "too many files to check"); return Results.BadRequest(new { error = "The container holds more than 100,000 files, too many for VishAi to check for leases, holds and immutability. Delete it in the Azure portal or empty it with a cleanup first." }); }
            if (protectedCount > 0) { await svc.AuditAsync(user, a, b.Name, null, "ContainerDelete", false, error: $"{protectedCount} protected file(s)"); return Results.BadRequest(new { error = $"{protectedCount} file(s) in this container are leased, on legal hold or immutable. Azure protections are never bypassed." }); }
            await store.DeleteContainerAsync(b.Name!, ct);
            await svc.AuditAsync(user, a, b.Name, null, "ContainerDelete", true, $"{count:N0}{(count >= 100_000 ? "+" : "")} file(s) in it");
            return Results.Ok(new { ok = true, files = count });
        });

        // ---------------------------------------------------------------- backup center
        api.MapGet("/backups", async (int account, string container, string? prefix, AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
            Results.Ok(await svc.BackupInventoryAsync(account, container, prefix, user, ct)));
        api.MapGet("/policies", async (AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        { var ids = await svc.UsableAccountIdsAsync(user, ct); return Results.Ok((await svc.PoliciesAsync(ct)).Where(p => p.AccountId is null || ids.Contains(p.AccountId.Value))); });
        api.MapPost("/policies", async (AzsPolicy b, AzsService svc, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        { var e = await svc.SavePolicyAsync(b, user, ct); if (e.Count == 0) await jobs.ResyncAsync(ct); return e.Count > 0 ? Results.BadRequest(new { error = string.Join(" ", e) }) : Results.Ok(new { ok = true }); });
        api.MapPost("/policies/{id:int}/delete", async (int id, AzsService svc, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => { await svc.DeletePolicyAsync(id, user, ct); await jobs.ResyncAsync(ct); return Results.Ok(new { ok = true }); });
        api.MapGet("/rules", async (AzsService svc, ClaimsPrincipal user, CancellationToken ct) =>
        { var ids = await svc.UsableAccountIdsAsync(user, ct); return Results.Ok((await svc.RulesAsync(ct)).Where(r => r.AccountId is null || ids.Contains(r.AccountId.Value))); });
        api.MapPost("/rules", async (AzsClassRule b, AzsService svc, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        { var e = await svc.SaveRuleAsync(b, user, ct); if (e.Count == 0) await jobs.ResyncAsync(ct); return e.Count > 0 ? Results.BadRequest(new { error = string.Join(" ", e) }) : Results.Ok(new { ok = true }); });
        api.MapPost("/rules/{id:int}/delete", async (int id, AzsService svc, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => { await svc.DeleteRuleAsync(id, user, ct); await jobs.ResyncAsync(ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/preview", async (AzsPreviewBody b, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(RunDto(await jobs.PreviewAsync(b, user, ct))));
        // ---------------------------------------------------------------- bulk cleanup: many containers, one dry run, one confirmation
        api.MapPost("/preview/bulk", async (AzsBulkPreviewBody b, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(new { batch = await jobs.PreviewBulkAsync(b, user, ct) }));
        api.MapGet("/batches", async (int? take, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(await jobs.BatchesAsync(user, take ?? 20, ct)));
        api.MapGet("/batches/{batch}", async (string batch, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(BatchDto(await jobs.BatchAsync(batch, user, ct))));
        api.MapPost("/batches/{batch}/execute", async (string batch, AzsConfirmBody b, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (started, refused) = await jobs.ExecuteBulkAsync(batch, b.Confirm, user, ct);
            return Results.Ok(new { started = started.Count, refused = refused.Select(x => new { x.Preview.AccountName, x.Preview.Container, why = x.Why }) });
        });
        api.MapGet("/batches/{batch}/protected", async (string batch, int? take, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(await jobs.ProtectedAsync(batch, user, take ?? 500, ct)));
        api.MapGet("/batches/{batch}/protected.csv", async (string batch, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var rows = await jobs.ProtectedAsync(batch, user, 50_000, ct);
            static string C(object? o) { var s = Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture) ?? ""; if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s; return "\"" + s.Replace("\"", "\"\"") + "\""; }
            var sb = new StringBuilder("Account,Storage account,Container,File,Size (bytes),Last modified (UTC),Protection,Why,How to release in the Azure portal,Azure CLI\r\n");
            foreach (var r in rows.Select(x => System.Text.Json.JsonSerializer.SerializeToElement(x, AzsLogic.Json)))
                sb.Append(string.Join(",", new[] { "account", "storageAccount", "container", "blob", "size", "lastModifiedUtc", "kind", "reason", "portal", "cli" }.Select(k => C(r.TryGetProperty(k, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "")))).Append("\r\n");
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv", $"protected-files-{batch}.csv");
        });
        api.MapPost("/batches/{batch}/stop", async (string batch, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(new { stopped = await jobs.StopBulkAsync(batch, user, ct) }));
        api.MapPost("/inventory", async (AzsPreviewBody b, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(RunDto(await jobs.InventoryAsync(b.AccountId, user, ct))));

        // ---------------------------------------------------------------- blob insights (leased / held / immutable, largest, oldest; from the latest inventory)
        api.MapGet("/insights", async (string? kind, int? account, string? q, string? protection, bool? backups, string? sort, int? page, int? size, AzsInsights ins, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        {
            await jobs.SweepAsync(ct);
            return Results.Ok(await ins.QueryAsync(new AzsInsightQuery(kind, account, q, protection, backups ?? false, sort, page ?? 1, size ?? 50), user, ct));
        });
        api.MapGet("/insights.csv", async (string? kind, int? account, string? q, string? protection, bool? backups, string? sort, AzsInsights ins, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var res = JsonSerializer.SerializeToElement(await ins.QueryAsync(new AzsInsightQuery(kind, account, q, protection, backups ?? false, sort, 1, 50_000), user, ct, 50_000), AzsLogic.Json);
            static string C(string? s) { s ??= ""; if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s; return "\"" + s.Replace("\"", "\"\"") + "\""; }
            var sb = new StringBuilder("Account,Storage account,Container,File,Size (bytes),Last modified (UTC),Backup type,Backup set,Protection,Why,How to release in the Azure portal,Azure CLI,Azure portal link\r\n");
            foreach (var r in res.GetProperty("rows").EnumerateArray())
                sb.Append(string.Join(",", new[] { "account", "storageAccount", "container", "blob", "size", "lastModifiedUtc", "category", "set", "kind", "reason", "portal", "cli", "portalBlob" }
                    .Select(k => C(r.TryGetProperty(k, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null)))).Append("\r\n");
            var name = AzsInsights.Decision(kind).ToLowerInvariant();
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv", $"blob-insights-{name}-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
        });
        api.MapPost("/insights/scan", async (AzsInsights ins, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (started, skipped) = await ins.ScanAllAsync(user, ct);
            return Results.Ok(new { started = started.Select(r => new { r.Id, r.AccountId, r.AccountName }), skipped = skipped.Select(s => new { account = s.Account, why = s.Why }) });
        });

        // ---------------------------------------------------------------- maintenance (administrators)
        api.MapGet("/maintenance", async (AzsMaintenance m, AzsJobService jobs, CancellationToken ct) => { await jobs.SweepAsync(ct); return Results.Ok(await m.StatusAsync(ct)); });
        api.MapPost("/maintenance/queue/reset", async (AzsQueueResetBody b, AzsMaintenance m, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (stopped, stopping) = await m.ResetQueueAsync(b, user, ct);
            return Results.Ok(new { stopped, stopping });
        });
        api.MapPost("/maintenance/counters/reset", async (AzsMaintenance m, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(new { sinceUtc = await m.ResetCountersAsync(user, ct) }));
        api.MapPost("/maintenance/history/clear", async (AzsHistoryClearBody b, AzsMaintenance m, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (runs, items) = await m.ClearHistoryAsync(b, user, ct);
            return Results.Ok(new { runs, items });
        });

        // ---------------------------------------------------------------- runs
        api.MapGet("/runs", async (int? job, int? account, string? kind, int? take, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
            Results.Ok((await jobs.RunsAsync(user, job, account, kind, take ?? 50, ct)).Select(RunDto)));
        api.MapGet("/runs/{id:long}", async (long id, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var r = await jobs.RunAsync(id, user, ct);
            var executed = await jobs.RunsAsync(user, null, r.AccountId, "Execute", 50, ct);
            return Results.Ok(new { run = RunDto(r), summary = r.SummaryJson is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(r.SummaryJson), executedBy = executed.FirstOrDefault(x => x.SourceRunId == id)?.Id });
        });
        api.MapGet("/runs/{id:long}/items", async (long id, string? decision, int? skip, int? take, bool? newest, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        {
            await jobs.RunAsync(id, user, ct);
            var q = jobs.Items(id, decision);
            // newest first while a delete runs, so the files just processed are on the first page
            var ordered = newest == true ? q.OrderByDescending(i => i.Id) : q.OrderBy(i => i.Id);
            return Results.Ok(new { total = await q.CountAsync(ct), items = await ordered.Skip(Math.Max(0, skip ?? 0)).Take(Math.Clamp(take ?? 200, 1, 1000)).ToListAsync(ct) });
        });
        api.MapGet("/runs/{id:long}/report.csv", async (long id, AzsJobService jobs, ClaimsPrincipal user, HttpContext http, CancellationToken ct) =>
        {
            var r = await jobs.RunAsync(id, user, ct);
            http.Response.ContentType = "text/csv; charset=utf-8";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"storage-run-{id}.csv\"";
            await using var w = new StreamWriter(http.Response.Body, new UTF8Encoding(true));
            await w.WriteLineAsync("Container,File,Size,LastModifiedUtc,Category,Set,Decision,Reason,Result,Note");
            await foreach (var i in jobs.Items(id, null).OrderBy(i => i.Id).AsAsyncEnumerable().WithCancellation(ct))
                await w.WriteLineAsync(string.Join(",", new[] { i.Container, i.BlobName, i.Size.ToString(), i.LastModifiedUtc?.ToString("u"), i.Category, i.SetKey, i.Decision, i.Reason, i.Result, i.ResultNote }.Select(Csv)));
            return Results.Empty;
        });
        api.MapPost("/runs/{id:long}/execute", async (long id, AzsConfirmBody b, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(RunDto(await jobs.ExecuteAsync(id, b.Confirm, user, ct))));
        api.MapPost("/runs/{id:long}/stop", async (long id, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => { await jobs.StopAsync(id, user, ct); return Results.Ok(new { ok = true }); });

        // ---------------------------------------------------------------- jobs
        api.MapGet("/jobs", async (AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(await jobs.JobsAsync(user, ct)));
        api.MapGet("/jobs/{id:int}", async (int id, AzsJobService jobs, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var j = await jobs.JobAsync(id, user, ct);
            var a = await db.AzsAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == j.AccountId, ct);
            var last = await db.AzsRuns.AsNoTracking().Where(r => r.JobId == id).OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct);
            return Results.Ok(jobs.JobDto(j, a, last, await jobs.StampAsync(ct)));
        });
        api.MapPost("/jobs", async (AzsJobBody b, AzsJobService jobs, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (j, e) = await jobs.SaveJobAsync(null, b, user, ct);
            return j is null ? Results.BadRequest(new { error = string.Join(" ", e), errors = e }) : Results.Ok(new { j.Id });
        });
        api.MapPost("/jobs/{id:int}", async (int id, AzsJobBody b, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (j, e) = await jobs.SaveJobAsync(id, b, user, ct);
            return j is null ? Results.BadRequest(new { error = string.Join(" ", e), errors = e }) : Results.Ok(new { j.Id });
        });
        api.MapPost("/jobs/{id:int}/approve", async (int id, AzsConfirmBody b, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => { await jobs.ApproveAsync(id, b.Confirm, b.Hash, user, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/jobs/{id:int}/enabled", async (int id, AzsEnabledBody b, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => { await jobs.SetEnabledAsync(id, b.Enabled, user, ct); return Results.Ok(new { ok = true }); });
        api.MapPost("/jobs/{id:int}/run", async (int id, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => Results.Ok(RunDto(await jobs.RunJobNowAsync(id, user, ct))));
        api.MapPost("/jobs/{id:int}/remove", async (int id, AzsJobService jobs, ClaimsPrincipal user, CancellationToken ct) => { await jobs.ArchiveAsync(id, user, ct); return Results.Ok(new { ok = true }); });

        // ---------------------------------------------------------------- audit
        api.MapGet("/audit", async (string? q, string? user, string? op, int? account, DateTime? from, DateTime? to, int? skip, int? take, AppDbContext db, ClaimsPrincipal me, AzsService svc, CancellationToken ct) =>
        {
            var query = await AuditQuery(q, user, op, account, from, to, db, me, svc, ct);
            return Results.Ok(new { total = await query.CountAsync(ct), items = await query.OrderByDescending(e => e.Id).Skip(Math.Max(0, skip ?? 0)).Take(Math.Clamp(take ?? 100, 1, 500)).ToListAsync(ct) });
        });
        api.MapGet("/audit.csv", async (string? q, string? user, string? op, int? account, DateTime? from, DateTime? to, AppDbContext db, ClaimsPrincipal me, AzsService svc, HttpContext http, CancellationToken ct) =>
        {
            var query = await AuditQuery(q, user, op, account, from, to, db, me, svc, ct);
            http.Response.ContentType = "text/csv; charset=utf-8";
            http.Response.Headers.ContentDisposition = "attachment; filename=\"storage-audit.csv\"";
            await using var w = new StreamWriter(http.Response.Body, new UTF8Encoding(true));
            await w.WriteLineAsync("WhenUtc,User,Role,Account,Container,File,Operation,JobId,RunId,Success,Detail,Error");
            await foreach (var e in query.OrderByDescending(e => e.Id).Take(100_000).AsAsyncEnumerable().WithCancellation(ct))
                await w.WriteLineAsync(string.Join(",", new[] { e.WhenUtc.ToString("u"), e.UserName, e.Role, e.AccountName, e.Container, e.BlobName, e.Operation, e.JobId?.ToString(), e.RunId?.ToString(), e.Success ? "yes" : "no", e.Detail, e.Error }.Select(Csv)));
            return Results.Empty;
        });
    }

    private static async Task<IQueryable<AzsAuditEntry>> AuditQuery(string? q, string? user, string? op, int? account, DateTime? from, DateTime? to, AppDbContext db, ClaimsPrincipal me, AzsService svc, CancellationToken ct)
    {
        var query = db.AzsAudit.AsNoTracking();
        if (!me.IsInRole(Roles.Admin))
        {
            // People see the audit of the accounts they may use (plus entries without an account, such as policy changes).
            var ids = (await svc.AccountsAsync(me, ct)).Select(a => (int?)a.Id).ToList();
            query = query.Where(e => e.AccountId == null || ids.Contains(e.AccountId));
        }
        if (!string.IsNullOrWhiteSpace(q)) query = query.Where(e => (e.BlobName ?? "").Contains(q) || (e.Container ?? "").Contains(q) || (e.Detail ?? "").Contains(q));
        if (!string.IsNullOrWhiteSpace(user)) query = query.Where(e => e.UserName == user);
        if (!string.IsNullOrWhiteSpace(op)) query = query.Where(e => e.Operation == op);
        if (account is { } a) query = query.Where(e => e.AccountId == a);
        if (from is { } f) { var fu = f.ToUniversalTime(); query = query.Where(e => e.WhenUtc >= fu); }
        if (to is { } t) { var tu = t.ToUniversalTime(); query = query.Where(e => e.WhenUtc <= tu); }
        return query;
    }

    private static async Task<IResult> CopyOrMove(AzsCopyBody b, bool move, AzsService svc, ClaimsPrincipal user, CancellationToken ct)
    {
        var a = await svc.AccountAsync(b.AccountId, user, ct); AzsService.Container(b.Container);
        var ta = b.ToAccountId is { } tid && tid != a.Id ? await svc.AccountAsync(tid, user, ct) : a;
        var tc = string.IsNullOrWhiteSpace(b.ToContainer) ? b.Container! : b.ToContainer.Trim(); AzsService.Container(tc);
        var tn = (b.ToName ?? "").Trim();
        if (AzsLogic.CheckBlobName(b.Name) is { } e1) return Results.BadRequest(new { error = e1 });
        if (AzsLogic.CheckBlobName(tn) is { } e2) return Results.BadRequest(new { error = "New name: " + e2 });
        if (ta.Id == a.Id && tc == b.Container && tn == b.Name) return Results.BadRequest(new { error = "The new name is the same as the old one." });
        if ((b.Overwrite || move) && !AzsRights.Has(user, AzsRights.Manage)) return Results.Json(new { error = "Moving, renaming or replacing needs the permission \"Azure Storage: manage\"." }, statusCode: 403);
        var store = svc.Store(a);
        var src = await store.PropertiesAsync(b.Container!, b.Name!, ct);
        if (src is null) return Results.NotFound(new { error = "The file does not exist (any more)." });
        if (move && !string.IsNullOrEmpty(b.ETag) && b.ETag != src.ETag) return Results.Conflict(new { error = "The file changed after you opened it. Reload and try again." });
        if (move && src.Protection(DateTime.UtcNow) is { } prot) return Results.BadRequest(new { error = $"The file cannot be moved: {prot}. Copy it instead." });
        var op = move ? (ta.Id == a.Id && tc == b.Container ? "BlobRename" : "BlobMove") : "BlobCopy";
        try
        {
            await store.CopyAsync(b.Container!, b.Name!, ta.Id == a.Id ? store : svc.Store(ta), tc, tn, b.Overwrite, ct);
            string? warning = null;
            if (move)
            {
                // Rename/move = copy, then delete the original only if it is unchanged since the copy started.
                var r = await store.DeleteAsync(b.Container!, b.Name!, src.ETag, ct);
                if (r.Result != "Deleted") warning = $"Copied, but the original was not removed ({r.Note}).";
            }
            await svc.AuditAsync(user, a, b.Container, b.Name, op, warning is null, $"→ {ta.Name}/{tc}/{tn} ({AzsLogic.Size(src.Size)})", warning);
            return Results.Ok(new { ok = true, warning });
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            await svc.AuditAsync(user, a, b.Container, b.Name, op, false, $"→ {tc}/{tn}", "target exists");
            return Results.Conflict(new { error = "A file with the new name already exists." });
        }
        catch (Exception ex) when (ex is not AzsException)
        {
            await svc.AuditAsync(user, a, b.Container, b.Name, op, false, $"→ {tc}/{tn}", AzsService.Friendly(ex));
            return Results.BadRequest(new { error = AzsService.Friendly(ex) });
        }
    }

    /// <summary>A bulk cleanup for the page: one row per container (dry run, delete run, ready or why not), totals, and the number to type.</summary>
    public static object BatchDto(AzsBatch b)
    {
        var rows = b.Previews.Select(p => new
        {
            preview = RunDto(p), ready = b.Why[p.Id] is null, why = b.Why[p.Id],
            exec = b.Executes.TryGetValue(p.Id, out var x) ? RunDto(x) : null
        }).ToList();
        var ex = b.Executes.Values.ToList();
        return new
        {
            batch = b.Id, createdUtc = b.Previews.Min(p => p.CreatedUtc), createdBy = b.Previews[0].CreatedBy,
            criteria = AzsCriteria.Parse(b.Previews[0].CriteriaJson), prefix = b.Previews[0].Prefix,
            totals = new
            {
                containers = b.Previews.Count, running = b.Previews.Count(p => p.Active), failed = b.Previews.Count(p => !p.Active && p.Status != "Succeeded"),
                scanned = b.Previews.Sum(p => p.Scanned), bytesScanned = b.Previews.Sum(p => p.BytesScanned), @protected = b.Previews.Sum(p => p.Protected),
                eligible = b.Previews.Sum(p => p.Eligible), bytesEligible = b.Previews.Sum(p => p.BytesEligible),
                ready = b.Previews.Count(p => b.Why[p.Id] is null), readyFiles = b.Previews.Where(p => b.Why[p.Id] is null).Sum(p => p.Eligible),
                readyBytes = b.Previews.Where(p => b.Why[p.Id] is null).Sum(p => p.BytesEligible),
                deleting = ex.Count(r => r.Active), deleted = ex.Sum(r => r.Deleted), skipped = ex.Sum(r => r.Skipped), deleteFailed = ex.Sum(r => r.FailedCount), reclaimed = ex.Sum(r => r.BytesReclaimed)
            },
            confirm = AzsJobService.BulkConfirmText(b),
            rows
        };
    }

    public static object RunDto(AzsRun r) => new
    {
        r.Id, r.JobId, r.Kind, r.Mode, r.AccountId, r.AccountName, r.Container, r.Prefix, criteria = r.CriteriaJson is null ? null : AzsCriteria.Parse(r.CriteriaJson), r.SourceRunId, r.Status, r.Trigger, r.Active,
        r.StopRequested, r.Scanned, r.Matched, r.Eligible, r.Protected, r.Deleted, r.Skipped, failed = r.FailedCount, r.BytesScanned, r.BytesEligible, r.BytesReclaimed, r.Truncated, r.Error, r.CreatedBy,
        r.CreatedUtc, r.StartedUtc, r.FinishedUtc
    };

    private static string Csv(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s[0] is '=' or '+' or '-' or '@' or '\t' or '\r') s = "'" + s;   // spreadsheet formula injection
        return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
