using System.Runtime.CompilerServices;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using Microsoft.Extensions.Options;
using ReportScheduler.Data;

namespace ReportScheduler.Services.AzureStorage;

/// <summary>Settings of the Azure Storage Command Center (section <c>AzureStorage</c>).</summary>
public sealed class AzureStorageOptions
{
    /// <summary>Allow http:// endpoints other than this machine (only for a storage emulator on another host).</summary>
    public bool AllowHttpEndpoints { get; set; }
    /// <summary>A scan (preview, cleanup, inventory) stops after this many blobs; a stopped cleanup scan deletes nothing.</summary>
    public int MaxScanBlobs { get; set; } = 500_000;
    /// <summary>Kept files stored per run (deleted, failed, protected and eligible files are always stored).</summary>
    public int MaxStoredKeptItems { get; set; } = 2_000;
    public int MaxUploadMb { get; set; } = 5_120;
    public int SasMaxHours { get; set; } = 168;
    public int SearchScanLimit { get; set; } = 200_000;
    public int Retries { get; set; } = 5;
    /// <summary>Hours a preview stays valid for "delete these files".</summary>
    public int PreviewValidHours { get; set; } = 24;
    /// <summary>How many blob deletes of one run are sent to Azure at the same time (each is still ETag-checked and audited).</summary>
    public int DeleteParallelism { get; set; } = 32;
    /// <summary>Protected (leased, held, immutable) files listed per inventory scan for Blob insights; all are counted.</summary>
    public int MaxInsightItems { get; set; } = 20_000;
}

public sealed record AzsAccountInfo(string? SkuName, string? AccountKind, bool? Hns, bool? SoftDelete, int? SoftDeleteDays, int Containers, List<string> Notes);
public sealed record AzsContainerInfo(string Name, DateTime? LastModifiedUtc, string? PublicAccess, bool? HasLegalHold, bool? HasImmutability, IDictionary<string, string>? Metadata);
public sealed record AzsPage<T>(List<T> Items, string? Next);

public sealed record AzsItem(string Container, string Name, long Size, string? ContentType, string? BlobType, DateTime? LastModifiedUtc, DateTime? CreatedUtc,
    string? ETag, string? Tier, string? LeaseState, bool LegalHold, DateTime? ImmutableUntilUtc, string? ImmutabilityMode, string? VersionId, bool? IsCurrentVersion,
    string? ArchiveStatus, IDictionary<string, string>? Metadata, IDictionary<string, string>? Tags, int? TagCount, string? ContentMd5 = null)
{
    /// <summary>Why Azure would refuse a delete (lease, legal hold, time-based immutability), or null. These are never bypassed.</summary>
    public string? Protection(DateTime nowUtc) =>
        LegalHold ? "legal hold (Azure)" :
        ImmutableUntilUtc is { } u && u > nowUtc ? $"immutable until {u:yyyy-MM-dd HH:mm} UTC ({ImmutabilityMode ?? "policy"}, Azure)" :
        string.Equals(LeaseState, "leased", StringComparison.OrdinalIgnoreCase) ? "leased (an Azure lease is held on it)" : null;

    public AzsFile ToFile(DateTime nowUtc) => new(Container, Name, Size, LastModifiedUtc, CreatedUtc, ETag, Protection(nowUtc), Metadata?.ToDictionary(k => k.Key, k => k.Value));
}

public sealed record AzsListing(List<string> Folders, List<AzsItem> Items, string? Next);
public sealed record AzsContainerProtection(bool LegalHold, bool RetentionPolicy, bool VersionLevelWorm);
public sealed record AzsDownload(Stream Content, string ContentType, long Length, string? ETag);
/// <summary>Result: Deleted | Gone (already deleted) | Changed (ETag differs) | Protected (Azure refused) | Failed.</summary>
public sealed record AzsDeleteResult(string Result, string? Note);

/// <summary>One storage account, reduced to what the Command Center does. The tests use an in-memory fake.</summary>
public interface IAzsStore
{
    string AccountName { get; }
    bool CanMintSas { get; }
    Task<AzsAccountInfo> InfoAsync(CancellationToken ct);
    Task<AzsPage<AzsContainerInfo>> ContainersAsync(string? prefix, string? next, int size, CancellationToken ct);
    Task<AzsListing> ListAsync(string container, string? prefix, bool flat, string? next, int size, CancellationToken ct);
    /// <summary>Container-level protection: a legal hold blocks every delete in it; a time-based retention policy blocks deletes of blobs younger than its period.</summary>
    Task<AzsContainerProtection> ContainerProtectionAsync(string container, CancellationToken ct) => Task.FromResult(new AzsContainerProtection(false, false, false));
    IAsyncEnumerable<AzsItem> ScanAsync(string container, string? prefix, CancellationToken ct);
    Task<AzsItem?> PropertiesAsync(string container, string name, CancellationToken ct);
    Task<AzsDownload> OpenReadAsync(string container, string name, CancellationToken ct);
    Task<AzsItem> UploadAsync(string container, string name, Stream content, string? contentType, bool overwrite, CancellationToken ct);
    Task<AzsDeleteResult> DeleteAsync(string container, string name, string? etag, CancellationToken ct);
    Task CopyAsync(string container, string name, IAzsStore target, string targetContainer, string targetName, bool overwrite, CancellationToken ct);
    Task SetTierAsync(string container, string name, string tier, CancellationToken ct);
    Task SetMetadataAsync(string container, string name, IDictionary<string, string> metadata, string? etag, CancellationToken ct);
    Task SetTagsAsync(string container, string name, IDictionary<string, string> tags, CancellationToken ct);
    Task<Uri> SasAsync(string container, string name, bool write, DateTimeOffset expires, CancellationToken ct);
    Task CreateContainerAsync(string name, CancellationToken ct);
    Task DeleteContainerAsync(string name, CancellationToken ct);
}

public interface IAzsStoreFactory
{
    IAzsStore Create(AzsAccount account);
    /// <summary>A store for an account that is not saved yet (the connection wizard's test).</summary>
    IAzsStore Create(AzsAccount account, string? plainSecret);
}

/// <summary>Builds stores over the official Azure SDK. The secret is decrypted only here and never logged.</summary>
public sealed class AzsStoreFactory : IAzsStoreFactory
{
    private readonly ConnectionProtector _protector;
    private readonly AzureStorageOptions _opt;
    public AzsStoreFactory(ConnectionProtector protector, IOptions<AzureStorageOptions> opt) { _protector = protector; _opt = opt.Value; }

    public IAzsStore Create(AzsAccount a) => Create(a, a.SecretProtected is { Length: > 0 } s ? _protector.Unprotect(s) : null);

    public IAzsStore Create(AzsAccount a, string? secret)
    {
        var options = new BlobClientOptions();
        options.Retry.Mode = RetryMode.Exponential; options.Retry.MaxRetries = Math.Clamp(_opt.Retries, 0, 10);
        options.Retry.Delay = TimeSpan.FromSeconds(1); options.Retry.MaxDelay = TimeSpan.FromSeconds(30);
        options.Diagnostics.IsLoggingContentEnabled = false; options.Diagnostics.ApplicationId = "VishAi-Storage";
        Uri Ep() { var (u, err) = AzsLogic.Endpoint(a.AccountName, a.Endpoint, _opt.AllowHttpEndpoints); return u ?? throw new AzsException(err!); }
        string Need() => string.IsNullOrWhiteSpace(secret) ? throw new AzsException("No secret is stored for this account.") : secret.Trim();
        BlobServiceClient svc; TokenCredential? token = null;
        switch (a.AuthKind)
        {
            case "ConnectionString": svc = new BlobServiceClient(Need(), options); break;
            case "AccountKey": svc = new BlobServiceClient(Ep(), new StorageSharedKeyCredential(a.AccountName ?? Ep().Host.Split('.')[0], Need()), options); break;
            case "Sas": svc = new BlobServiceClient(Ep(), new AzureSasCredential(Need().TrimStart('?')), options); break;
            case "ServicePrincipal":
                if (string.IsNullOrWhiteSpace(a.TenantId) || string.IsNullOrWhiteSpace(a.ClientId)) throw new AzsException("Tenant id and client id are required.");
                token = new ClientSecretCredential(a.TenantId.Trim(), a.ClientId.Trim(), Need()); svc = new BlobServiceClient(Ep(), token, options); break;
            case "ManagedIdentity":
                token = new ManagedIdentityCredential(string.IsNullOrWhiteSpace(a.ClientId) ? ManagedIdentityId.SystemAssigned : ManagedIdentityId.FromUserAssignedClientId(a.ClientId.Trim()));
                svc = new BlobServiceClient(Ep(), token, options); break;
            default: throw new AzsException($"Unknown authentication kind \"{a.AuthKind}\".");
        }
        return new AzsBlobStore(svc, token != null, _opt);
    }
}

public sealed class AzsException : Exception { public AzsException(string m) : base(m) { } }

/// <summary>Azure SDK implementation. Listing is paged and streamed: nothing loads a whole container into memory.</summary>
public sealed class AzsBlobStore : IAzsStore
{
    private readonly BlobServiceClient _svc;
    private readonly bool _entra;
    private readonly AzureStorageOptions _opt;
    public AzsBlobStore(BlobServiceClient svc, bool entra, AzureStorageOptions opt) { _svc = svc; _entra = entra; _opt = opt; }

    public string AccountName => _svc.AccountName;
    public bool CanMintSas => _svc.CanGenerateAccountSasUri || _entra;

    private BlobContainerClient C(string container) => _svc.GetBlobContainerClient(container);
    private BlobClient B(string container, string name) => C(container).GetBlobClient(name);
    private static DateTime? U(DateTimeOffset? d) => d?.UtcDateTime;
    /// <summary>Listings return ETags without quotes, property reads with them: one form everywhere so comparisons and If-Match agree.</summary>
    public static string? Q(string? e) => string.IsNullOrEmpty(e) ? null : e.StartsWith('"') ? e : "\"" + e + "\"";

    private static AzsItem Map(string container, BlobItem b) => new(container, b.Name, b.Properties.ContentLength ?? 0, b.Properties.ContentType, b.Properties.BlobType?.ToString(),
        U(b.Properties.LastModified), U(b.Properties.CreatedOn), Q(b.Properties.ETag?.ToString()), b.Properties.AccessTier?.ToString(), b.Properties.LeaseState?.ToString(),
        b.Properties.HasLegalHold, U(b.Properties.ImmutabilityPolicy?.ExpiresOn), b.Properties.ImmutabilityPolicy?.PolicyMode?.ToString(), b.VersionId, b.IsLatestVersion,
        b.Properties.ArchiveStatus?.ToString(), b.Metadata, b.Tags, (int?)b.Properties.TagCount);

    public async Task<AzsAccountInfo> InfoAsync(CancellationToken ct)
    {
        var notes = new List<string>(); string? sku = null, kind = null; bool? hns = null, soft = null; int? days = null; var containers = 0;
        try { var info = (await _svc.GetAccountInfoAsync(ct)).Value; sku = info.SkuName.ToString(); kind = info.AccountKind.ToString(); hns = info.IsHierarchicalNamespaceEnabled; }
        catch (RequestFailedException ex) { notes.Add($"Account details not readable with this credential ({ex.Status})."); }
        try { var p = (await _svc.GetPropertiesAsync(ct)).Value; soft = p.DeleteRetentionPolicy?.Enabled; days = p.DeleteRetentionPolicy?.Days; }
        catch (RequestFailedException ex) { notes.Add($"Soft-delete setting not readable with this credential ({ex.Status})."); }
        await foreach (var page in _svc.GetBlobContainersAsync(cancellationToken: ct).AsPages(pageSizeHint: 100))
        { containers += page.Values.Count; if (containers >= 5000) { notes.Add("More than 5000 containers; counted the first 5000."); break; } }
        return new(sku, kind, hns, soft, days, containers, notes);
    }

    public async Task<AzsPage<AzsContainerInfo>> ContainersAsync(string? prefix, string? next, int size, CancellationToken ct)
    {
        await foreach (var page in _svc.GetBlobContainersAsync(BlobContainerTraits.Metadata, prefix: string.IsNullOrEmpty(prefix) ? null : prefix, cancellationToken: ct).AsPages(next, size))
            return new(page.Values.Select(c => new AzsContainerInfo(c.Name, U(c.Properties.LastModified), c.Properties.PublicAccess?.ToString(), c.Properties.HasLegalHold,
                c.Properties.HasImmutabilityPolicy, c.Properties.Metadata)).ToList(), string.IsNullOrEmpty(page.ContinuationToken) ? null : page.ContinuationToken);
        return new(new(), null);
    }

    /// <summary>
    /// What every listing asks Azure for. Legal hold and immutability are only returned when asked for: without them a held or immutable blob
    /// looked deletable in a dry run and the delete then failed at Azure.
    /// </summary>
    internal const BlobTraits ListTraits = BlobTraits.Metadata | BlobTraits.LegalHold | BlobTraits.ImmutabilityPolicy;

    public async Task<AzsContainerProtection> ContainerProtectionAsync(string container, CancellationToken ct)
    {
        var p = (await C(container).GetPropertiesAsync(cancellationToken: ct)).Value;
        return new(p.HasLegalHold == true, p.HasImmutabilityPolicy == true, p.HasImmutableStorageWithVersioning == true);
    }

    public async Task<AzsListing> ListAsync(string container, string? prefix, bool flat, string? next, int size, CancellationToken ct)
    {
        var traits = ListTraits;
        if (flat)
        {
            await foreach (var page in C(container).GetBlobsAsync(traits, BlobStates.None, prefix, ct).AsPages(next, size))
                return new(new(), page.Values.Select(b => Map(container, b)).ToList(), Nz(page.ContinuationToken));
        }
        else
        {
            await foreach (var page in C(container).GetBlobsByHierarchyAsync(traits, BlobStates.None, "/", prefix, ct).AsPages(next, size))
                return new(page.Values.Where(h => h.IsPrefix).Select(h => h.Prefix).ToList(), page.Values.Where(h => h.IsBlob).Select(h => Map(container, h.Blob)).ToList(), Nz(page.ContinuationToken));
        }
        return new(new(), new(), null);
    }
    private static string? Nz(string? s) => string.IsNullOrEmpty(s) ? null : s;

    public async IAsyncEnumerable<AzsItem> ScanAsync(string container, string? prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var b in C(container).GetBlobsAsync(ListTraits, BlobStates.None, string.IsNullOrEmpty(prefix) ? null : prefix, ct))
            yield return Map(container, b);
    }

    public async Task<AzsItem?> PropertiesAsync(string container, string name, CancellationToken ct)
    {
        var b = B(container, name);
        try
        {
            var p = (await b.GetPropertiesAsync(cancellationToken: ct)).Value;
            IDictionary<string, string>? tags = null;
            try { tags = (await b.GetTagsAsync(cancellationToken: ct)).Value.Tags; } catch (RequestFailedException) { }
            return new(container, name, p.ContentLength, p.ContentType, p.BlobType.ToString(), U(p.LastModified), U(p.CreatedOn), Q(p.ETag.ToString()), p.AccessTier,
                p.LeaseState.ToString(), p.HasLegalHold, U(p.ImmutabilityPolicy?.ExpiresOn), p.ImmutabilityPolicy?.PolicyMode?.ToString(), p.VersionId, p.IsLatestVersion,
                p.ArchiveStatus, p.Metadata, tags, (int?)p.TagCount, p.ContentHash is { Length: > 0 } h ? Convert.ToBase64String(h) : null);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { return null; }
    }

    public async Task<AzsDownload> OpenReadAsync(string container, string name, CancellationToken ct)
    {
        var r = (await B(container, name).DownloadStreamingAsync(cancellationToken: ct)).Value;
        return new(r.Content, r.Details.ContentType ?? "application/octet-stream", r.Details.ContentLength, Q(r.Details.ETag.ToString()));
    }

    public async Task<AzsItem> UploadAsync(string container, string name, Stream content, string? contentType, bool overwrite, CancellationToken ct)
    {
        var b = B(container, name);
        var o = new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType },
            Conditions = overwrite ? null : new BlobRequestConditions { IfNoneMatch = ETag.All },
            TransferOptions = new StorageTransferOptions { MaximumConcurrency = 4, MaximumTransferSize = 8 * 1024 * 1024, InitialTransferSize = 8 * 1024 * 1024 }
        };
        await b.UploadAsync(content, o, ct);
        return (await PropertiesAsync(container, name, ct))!;
    }

    public async Task<AzsDeleteResult> DeleteAsync(string container, string name, string? etag, CancellationToken ct)
    {
        try
        {
            var cond = string.IsNullOrEmpty(etag) ? null : new BlobRequestConditions { IfMatch = new ETag(etag) };
            await B(container, name).DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots, cond, ct);
            return new("Deleted", null);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { return new("Gone", "already deleted"); }
        catch (RequestFailedException ex) when (ex.Status == 412 && ex.ErrorCode is "ConditionNotMet") { return new("Changed", "the file changed after it was checked (ETag differs); not deleted"); }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412 or 403 && (ex.ErrorCode ?? "").Contains("Lease", StringComparison.OrdinalIgnoreCase)) { return new("Protected", "Azure lease held; not deleted"); }
        catch (RequestFailedException ex) when (ex.Status == 409 && ((ex.ErrorCode ?? "").Contains("Immutab", StringComparison.OrdinalIgnoreCase) || (ex.ErrorCode ?? "").Contains("LegalHold", StringComparison.OrdinalIgnoreCase)))
        { return new("Protected", "Azure immutability policy or legal hold; not deleted"); }
        catch (RequestFailedException ex) { return new("Failed", $"{ex.Status} {ex.ErrorCode}"); }
    }

    public async Task CopyAsync(string container, string name, IAzsStore target, string targetContainer, string targetName, bool overwrite, CancellationToken ct)
    {
        var cond = overwrite ? null : new BlobRequestConditions { IfNoneMatch = ETag.All };
        if (target is AzsBlobStore t && t.AccountName == AccountName && CanMintSas)
        {
            // Server-side copy inside the account: the data never passes through this application.
            var src = await SasAsync(container, name, false, DateTimeOffset.UtcNow.AddHours(6), ct);
            var op = await t.B(targetContainer, targetName).StartCopyFromUriAsync(src, new BlobCopyFromUriOptions { DestinationConditions = cond }, ct);
            await op.WaitForCompletionAsync(TimeSpan.FromSeconds(2), ct);
            return;
        }
        var d = await OpenReadAsync(container, name, ct);
        await using (d.Content)
        {
            if (target is AzsBlobStore bt)
                await bt.B(targetContainer, targetName).UploadAsync(d.Content, new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = d.ContentType }, Conditions = cond }, ct);
            else await target.UploadAsync(targetContainer, targetName, d.Content, d.ContentType, overwrite, ct);
        }
    }

    public Task SetTierAsync(string container, string name, string tier, CancellationToken ct) => B(container, name).SetAccessTierAsync(new AccessTier(tier), cancellationToken: ct);

    public Task SetMetadataAsync(string container, string name, IDictionary<string, string> metadata, string? etag, CancellationToken ct) =>
        B(container, name).SetMetadataAsync(metadata, string.IsNullOrEmpty(etag) ? null : new BlobRequestConditions { IfMatch = new ETag(etag) }, ct);

    public Task SetTagsAsync(string container, string name, IDictionary<string, string> tags, CancellationToken ct) => B(container, name).SetTagsAsync(tags, cancellationToken: ct);

    public async Task<Uri> SasAsync(string container, string name, bool write, DateTimeOffset expires, CancellationToken ct)
    {
        var b = B(container, name);
        var perms = write ? BlobSasPermissions.Read | BlobSasPermissions.Write | BlobSasPermissions.Create : BlobSasPermissions.Read;
        if (b.CanGenerateSasUri) return b.GenerateSasUri(perms, expires);
        if (_entra)
        {
            var key = (await _svc.GetUserDelegationKeyAsync(DateTimeOffset.UtcNow.AddMinutes(-5), expires, ct)).Value;
            var sb = new BlobSasBuilder { BlobContainerName = container, BlobName = name, Resource = "b", StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5), ExpiresOn = expires, Protocol = SasProtocol.Https };
            sb.SetPermissions(perms);
            return new BlobUriBuilder(b.Uri) { Sas = sb.ToSasQueryParameters(key, _svc.AccountName) }.ToUri();
        }
        throw new AzsException("This account is connected with a SAS token, so VishAi cannot create new links. Connect it with a key or Microsoft Entra ID to create links.");
    }

    public Task CreateContainerAsync(string name, CancellationToken ct) => C(name).CreateAsync(PublicAccessType.None, cancellationToken: ct);
    public Task DeleteContainerAsync(string name, CancellationToken ct) => C(name).DeleteAsync(cancellationToken: ct);
}
