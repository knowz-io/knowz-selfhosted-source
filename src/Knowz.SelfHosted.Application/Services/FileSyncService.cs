namespace Knowz.SelfHosted.Application.Services;

using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Knowz.Core.Entities;
using Knowz.Core.Portability;
using Knowz.Core.Schema;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Manifest-based file blob sync between selfhosted and platform.
/// After entity sync, compares file manifests and transfers only changed files.
/// </summary>
public class FileSyncService : IFileSyncService
{
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly IFileStorageProvider _storageProvider;
    private readonly PlatformSyncCredentialResolver _credentials;
    private readonly ILogger<FileSyncService> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private const long MaxFileSizeBytes = 500L * 1024 * 1024;

    // Per-instance timeout for file bytes. The shared "KnowzPlatformSync" registration stays at 30s
    // for browse/schema/entity calls; only the file lane overrides it.
    private static readonly TimeSpan FileTransferTimeout = TimeSpan.FromMinutes(10);

    public FileSyncService(
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        IFileStorageProvider storageProvider,
        PlatformSyncCredentialResolver credentials,
        ILogger<FileSyncService> logger)
    {
        _db = db;
        _tenantProvider = tenantProvider;
        _storageProvider = storageProvider;
        _credentials = credentials;
        _logger = logger;
    }

    /// <summary>
    /// Sync file blobs between selfhosted and platform after entity sync.
    /// Downloads new/changed remote files; uploads new local files.
    /// </summary>
    public async Task<FileSyncResult> SyncFilesAsync(VaultSyncLink link, CancellationToken ct = default, SyncDirection direction = SyncDirection.Full)
    {
        var result = new FileSyncResult();
        var tenantId = _tenantProvider.TenantId;

        try
        {
            // Step 1: Get remote file manifest
            await SyncVaultGrants.RequireCallerAsync(_db, tenantId, link.LocalVaultId, direction != SyncDirection.PushOnly, ct);
            var remoteManifest = await GetRemoteManifestAsync(link, ct);

            var knowledgeIds = TenantVaultMemberships(tenantId).Where(v => v.VaultId == link.LocalVaultId).Select(v => v.KnowledgeId);
            var commentIds = _db.Comments.Where(c => c.TenantId == tenantId && knowledgeIds.Contains(c.KnowledgeId)).Select(c => c.Id);
            var associations = await _db.FileAttachments.AsNoTracking().Where(a => a.TenantId == tenantId &&
                (a.KnowledgeId.HasValue && knowledgeIds.Contains(a.KnowledgeId.Value) ||
                 a.CommentId.HasValue && commentIds.Contains(a.CommentId.Value))).ToListAsync(ct);
            var ids = associations.Select(a => a.FileRecordId).Distinct().ToList();
            var localFiles = await _db.FileRecords.AsNoTracking().Where(f => f.TenantId == tenantId && ids.Contains(f.Id)).ToDictionaryAsync(f => f.Id, ct);
            var remoteFiles = remoteManifest.ToDictionary(f => f.FileRecordId);
            var owners = associations.ToLookup(a => a.FileRecordId);
            var memberMap = await _db.VaultSyncItemStates.AsNoTracking().Where(i => i.VaultSyncLinkId == link.Id).ToListAsync(ct);
            var remoteToLocal = memberMap.ToDictionary(i => i.RemoteId, i => i.LocalId);
            var localToRemote = memberMap.ToDictionary(i => i.LocalId, i => i.RemoteId);
            foreach (var id in ids.Union(remoteFiles.Keys))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    localFiles.TryGetValue(id, out var local);
                    remoteFiles.TryGetValue(id, out var remote);
                    if (local == null && ids.Contains(id))
                        throw new InvalidDataException("Local attachment record is missing.");
                    if (local == null && direction == SyncDirection.PushOnly || remote == null && direction == SyncDirection.PullOnly) continue;
                    if (local?.SizeBytes > MaxFileSizeBytes || remote?.SizeBytes > MaxFileSizeBytes)
                    {
                        throw new InvalidDataException($"File exceeds the {MaxFileSizeBytes}-byte sync limit.");
                    }
                    var outgoing = LocalOwners(local, owners[id], localToRemote);
                    if (local != null && remote != null)
                    {
                        var localHash = await LocalDigestAsync(local, tenantId, ct);
                        var remoteHash = remote.ContentHash ?? await ReadRemoteDigestAsync(link, remote, ct);
                        if (localHash == null || remoteHash == null)
                        {
                            if (localHash != null && direction != SyncDirection.PullOnly)
                            {
                                await UploadFileToPlatformAsync(link, local, tenantId, outgoing, ct);
                                result.Uploaded++;
                                result.BytesTransferred += local.SizeBytes;
                            }
                            else if (remoteHash != null && direction != SyncDirection.PushOnly)
                            {
                                await DownloadFileFromPlatformAsync(link, remote, tenantId, remoteToLocal, includeBytes: true, ct);
                                result.Downloaded++;
                                result.BytesTransferred += remote.SizeBytes;
                            }
                            else throw new InvalidDataException("File content is missing at the source of this transfer.");
                            continue;
                        }
                        if (local.SizeBytes != remote.SizeBytes || !string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Identical file IDs contain different bytes. Both originals were preserved.");
                        if (outgoing.Any(a => remote.Attachments.Any(b => a.KnowledgeId == b.KnowledgeId &&
                            a.CommentId == b.CommentId && (a.Title != b.Title || a.Description != b.Description))))
                            throw new InvalidDataException("The two copies have different labels for the same attachment owner.");
                        if (direction != SyncDirection.PushOnly && remote.Attachments.Any(owner => !ContainsOwner(outgoing, owner)))
                            await DownloadFileFromPlatformAsync(link, remote, tenantId, remoteToLocal, includeBytes: false, ct);
                        if (direction != SyncDirection.PullOnly && outgoing.Any(owner => !ContainsOwner(remote.Attachments, owner)))
                        {
                            await UploadFileToPlatformAsync(link, local, tenantId, outgoing, ct);
                            result.Uploaded++;
                            result.BytesTransferred += local.SizeBytes;
                        }
                    }
                    else if (remote != null)
                    {
                        await DownloadFileFromPlatformAsync(link, remote, tenantId, remoteToLocal, includeBytes: true, ct);
                        result.Downloaded++;
                        result.BytesTransferred += remote.SizeBytes;
                    }
                    else if (local != null)
                    {
                        await UploadFileToPlatformAsync(link, local, tenantId, outgoing, ct);
                        result.Uploaded++;
                        result.BytesTransferred += local.SizeBytes;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not synchronize file {FileId}", id);
                    result.Skipped++;
                    result.Errors.Add($"File {id} - {DescribeFileError(ex)}");
                }
            }

            result.Success = result.Errors.Count == 0;
            _logger.LogInformation(
                "File sync complete: {Downloaded} downloaded, {Uploaded} uploaded, {Skipped} skipped",
                result.Downloaded, result.Uploaded, result.Skipped);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "File sync failed");
            result.Success = false;
            result.Errors.Add(DescribeFileError(ex));
        }

        return result;
    }

    // Older local junctions have an empty TenantId. Both referenced records must still
    // belong to this tenant, even when the junction itself has a tenant ID.
    private static string DescribeFileError(Exception error)
    {
        // Storage and peer exceptions may contain paths, credentials or response bodies.
        // Return fixed descriptions; item and file IDs are attached separately within the authorized scope.
        if (error.Message.StartsWith("Platform URL is no longer allowed", StringComparison.Ordinal))
            return "Platform URL is no longer allowed. Review the saved connection.";
        return error switch
        {
            _ when error.Message == PlatformConnectionService.MsgCorruptCiphertext => PlatformConnectionService.MsgCorruptCiphertext,
            _ when error.Message == "Platform connection not found. Please reconfigure." => "Platform connection not found. Please reconfigure.",
            _ when error.Message.Contains("different", StringComparison.OrdinalIgnoreCase) => "The copies have different file content or attachment details. Review both copies.",
            _ when error.Message.Contains("missing", StringComparison.OrdinalIgnoreCase) || error is FileNotFoundException ||
                error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } => "File content or its owner is missing. Restore it and run again.",
            _ when error.Message.Contains("exceeds", StringComparison.OrdinalIgnoreCase) => "The file exceeds the allowed transfer size.",
            _ when error.Message.Contains("archive", StringComparison.OrdinalIgnoreCase) => "Protected files require a complete archive transfer.",
            UnauthorizedAccessException or HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } =>
                "File access is unavailable. Review the linked vault permissions.",
            _ => "The file transfer could not be verified. Check the peer and run again."
        };
    }

    private IQueryable<KnowledgeVault> TenantVaultMemberships(Guid tenant) =>
        _db.KnowledgeVaults.Where(v => (v.TenantId == tenant || v.TenantId == Guid.Empty) &&
            v.Knowledge.TenantId == tenant && v.Knowledge.PortableRecoveryState == null && v.Vault.TenantId == tenant);

    private static bool ContainsOwner(IEnumerable<PortableFileAttachmentLink> owners, PortableFileAttachmentLink candidate) =>
        owners.Any(a => a.KnowledgeId == candidate.KnowledgeId && a.CommentId == candidate.CommentId &&
            a.Title == candidate.Title && a.Description == candidate.Description);

    private static List<PortableFileAttachmentLink> LocalOwners(FileRecord? file, IEnumerable<FileAttachment> associations,
        Dictionary<Guid, Guid> remoteIds)
    {
        var links = associations.Select(a => new PortableFileAttachmentLink { KnowledgeId = a.KnowledgeId, CommentId = a.CommentId }).ToList();
        if (file?.PlatformData != null)
        {
            var metadata = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(file.PlatformData);
            if (metadata?.TryGetValue(PortableImportService.AttachmentMetadataKey, out var value) == true)
                links = PortableExportService.ApplyAttachmentMetadata(links, value);
        }
        foreach (var owner in links)
            if (owner.KnowledgeId is Guid local) owner.KnowledgeId = remoteIds.GetValueOrDefault(local, local);
        return links;
    }

    private async Task<string?> LocalDigestAsync(FileRecord local, Guid tenant, CancellationToken ct)
    {
        var id = await SelfHostedFileObjects.ResolveStorageIdAsync(_db, tenant, local.Id, ct);
        try
        {
            var (stream, _, _) = await _storageProvider.DownloadAsync(tenant, id, ct);
            await using (stream) return await DigestAsync(stream, local.SizeBytes, ct);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private async Task<string?> ReadRemoteDigestAsync(VaultSyncLink link, FileManifestEntry file, CancellationToken ct)
    {
        using var client = CreateClient(link);
        using var response = await client.GetAsync($"/api/v1/sync/vaults/{link.RemoteVaultId}/files/{file.FileRecordId}",
            HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await DigestAsync(stream, file.SizeBytes, ct);
    }

    private static async Task<string> DigestAsync(Stream source, long expected, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long bytes = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            bytes += read;
            if (bytes > expected || bytes > MaxFileSizeBytes) throw new InvalidDataException("File exceeds its declared size.");
            hash.AppendData(buffer, 0, read);
        }
        if (bytes != expected) throw new InvalidDataException("File is shorter than its declared size.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private async Task<List<FileManifestEntry>> GetRemoteManifestAsync(VaultSyncLink link, CancellationToken ct)
    {
        using var client = CreateClient(link);

        var url = $"/api/v1/sync/vaults/{link.RemoteVaultId}/files/manifest";
        // Entity cursors can advance before file bytes commit. Compare the full file manifest.

        using var response = await client.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();

        var envelope = await response.Content.ReadFromJsonAsync<PlatformManifestResponse>(JsonOptions, ct);
        if (envelope is not { Success: true, Data.Files: not null } || envelope.Data.HasMore || !string.IsNullOrEmpty(envelope.Data.NextCursor))
            throw new InvalidDataException("The peer did not return the complete file manifest. Update the destination and retry.");
        foreach (var file in envelope.Data.Files)
        {
            if (file.Attachments == null)
                throw new InvalidDataException($"The peer omitted attachment owners for file {file.FileRecordId}. Update the destination and retry.");
            if (file.FileRecordId == Guid.Empty || file.SizeBytes < 0 || file.ContentHash is { } hash && (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException($"File manifest has an invalid ID, size or SHA-256 for {file.FileRecordId}.");
        }
        return envelope.Data.Files;
    }

    private async Task DownloadFileFromPlatformAsync(
        VaultSyncLink link, FileManifestEntry remoteFile, Guid tenantId, Dictionary<Guid, Guid> remoteToLocal, bool includeBytes, CancellationToken ct)
    {
        var savedLink = await _db.VaultSyncLinks.AsNoTracking().SingleOrDefaultAsync(l => l.Id == link.Id, ct)
            ?? throw new UnauthorizedAccessException("The saved sync link is no longer available.");
        var connection = await _db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(c =>
            c.Id == savedLink.PlatformConnectionId && c.TenantId == tenantId, ct)
            ?? throw new UnauthorizedAccessException("Configure a saved platform connection before importing file bytes.");
        var binding = JsonSerializer.Serialize(new { savedLink.Id, savedLink.SecurityRevision, savedLink.LocalVaultId,
            savedLink.RemoteVaultId, savedLink.RemoteTenantId, connectionId = connection.Id,
            connectionRevision = connection.SecurityRevision, connection.CreatedByUserId });
        var knowledgeOwners = remoteFile.Attachments.Where(a => a.KnowledgeId.HasValue)
            .Select(a => a.KnowledgeId!.Value).Distinct().ToDictionary(id => id, id => remoteToLocal.GetValueOrDefault(id, id));
        var commentOwners = remoteFile.Attachments.Where(a => a.CommentId.HasValue)
            .Select(a => a.CommentId!.Value).Distinct().ToDictionary(id => id);
        async Task RequireAuthority(CancellationToken token)
        {
            var currentLink = await _db.VaultSyncLinks.AsNoTracking().SingleOrDefaultAsync(l => l.Id == savedLink.Id, token);
            var currentConnection = await _db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connection.Id, token);
            if (_tenantProvider.TenantId != tenantId || currentLink == null || !currentLink.SyncEnabled ||
                currentLink.SecurityRevision != savedLink.SecurityRevision || currentLink.PlatformConnectionId != connection.Id ||
                currentConnection == null || currentConnection.TenantId != tenantId || currentConnection.SecurityRevision != connection.SecurityRevision ||
                currentConnection.CreatedByUserId != connection.CreatedByUserId ||
                !await _db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && t.IsActive, token) ||
                !await _db.Users.AsNoTracking().AnyAsync(u => u.Id == connection.CreatedByUserId && u.IsActive, token) ||
                !await _db.UserTenantMemberships.AsNoTracking().AnyAsync(m => m.TenantId == tenantId && m.UserId == connection.CreatedByUserId && m.IsActive, token) ||
                !await _db.Vaults.AsNoTracking().AnyAsync(v => v.Id == savedLink.LocalVaultId && v.TenantId == tenantId, token))
                throw new UnauthorizedAccessException("Sync authority or saved configuration changed.");
            var access = new VaultAccessService(_db);
            async Task<bool> CanWriteAsync(Guid vault) =>
                await SyncVaultGrants.AllowsAsync(_db, access, tenantId, connection.CreatedByUserId, vault, true, false, token) &&
                (_db.PortableActorId is not { } caller || (await SyncVaultGrants.ActiveMemberAsync(_db, tenantId, caller, token) &&
                    await SyncVaultGrants.AllowsAsync(_db, access, tenantId, caller, vault, true, false, token)));
            if (!await CanWriteAsync(savedLink.LocalVaultId))
                throw new UnauthorizedAccessException("Current destination write authority is required.");
            if (knowledgeOwners.Count != 0)
            {
                var ids = knowledgeOwners.Keys.ToArray();
                var liveMap = await _db.VaultSyncItemStates.AsNoTracking().Where(i => i.VaultSyncLinkId == savedLink.Id && ids.Contains(i.RemoteId))
                    .ToDictionaryAsync(i => i.RemoteId, i => i.LocalId, token);
                if (knowledgeOwners.Any(pair => liveMap.GetValueOrDefault(pair.Key, pair.Key) != pair.Value))
                    throw new InvalidDataException("The attachment owner mapping changed during transfer.");
            }
            foreach (var owner in remoteFile.Attachments)
            {
                Guid? linkedItem = owner.KnowledgeId is Guid remoteItem ? knowledgeOwners[remoteItem] : null;
                if (owner.CommentId.HasValue)
                {
                    var commentItem = await _db.Comments.AsNoTracking()
                        .Where(c => c.TenantId == tenantId && c.Id == owner.CommentId.Value)
                        .Select(c => (Guid?)c.KnowledgeId).SingleOrDefaultAsync(token);
                    if (!commentItem.HasValue || linkedItem.HasValue && linkedItem != commentItem)
                        throw new InvalidDataException($"Comment owner {owner.CommentId} is missing or differs on the destination.");
                    linkedItem = commentItem;
                }
                if (!linkedItem.HasValue || !await TenantVaultMemberships(tenantId).AnyAsync(v =>
                    v.KnowledgeId == linkedItem && v.VaultId == savedLink.LocalVaultId, token))
                    throw new UnauthorizedAccessException("An attachment owner is outside the linked vault.");
                var ownerVaults = await TenantVaultMemberships(tenantId).Where(v => v.KnowledgeId == linkedItem)
                    .Select(v => v.VaultId).ToListAsync(token);
                foreach (var vault in ownerVaults)
                    if (!await CanWriteAsync(vault))
                        throw new UnauthorizedAccessException("Current write permission on the attachment owner is required.");
            }
            var file = await _db.FileRecords.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(f => f.Id == remoteFile.FileRecordId, token);
            if (file != null && (file.TenantId != tenantId || file.IsDeleted || !string.IsNullOrEmpty(file.EncryptedFieldsJson)))
                throw new UnauthorizedAccessException("This file requires the complete archive sync protocol.");
            if (await _db.ShSealedFiles.IgnoreQueryFilters().AnyAsync(f => f.Id == remoteFile.FileRecordId, token))
                throw new UnauthorizedAccessException("Encrypted files require the complete archive sync protocol.");
            var owners = await _db.FileAttachments.IgnoreQueryFilters().AsNoTracking().Where(a => a.FileRecordId == remoteFile.FileRecordId)
                .Select(a => new { a.TenantId, a.KnowledgeId, a.CommentId }).ToListAsync(token);
            foreach (var owner in owners)
            {
                if (owner.TenantId != tenantId) throw new UnauthorizedAccessException("File ownership is unavailable.");
                var knowledgeId = owner.KnowledgeId;
                if (owner.CommentId.HasValue)
                    knowledgeId = await _db.Comments.AsNoTracking().Where(c => c.Id == owner.CommentId.Value).Select(c => (Guid?)c.KnowledgeId).SingleOrDefaultAsync(token);
                var knowledge = await _db.KnowledgeItems.AsNoTracking().Where(k => k.Id == knowledgeId && k.PortableRecoveryState == null)
                    .Select(k => new { k.Id, Vaults = k.KnowledgeVaults.Select(v => v.VaultId).ToList() }).SingleOrDefaultAsync(token);
                if (knowledge == null || knowledge.Vaults.Count == 0) throw new UnauthorizedAccessException("File owner is unavailable.");
                foreach (var vault in knowledge.Vaults)
                    if (!await CanWriteAsync(vault))
                        throw new UnauthorizedAccessException("Current file-owner write authority is required.");
            }
        }
        await RequireAuthority(ct);
        using var client = CreateClient(savedLink);
        using var response = includeBytes ? await client.GetAsync(
            $"/api/v1/sync/vaults/{savedLink.RemoteVaultId}/files/{remoteFile.FileRecordId}", HttpCompletionOption.ResponseHeadersRead, ct) : null;
        response?.EnsureSuccessStatusCode();
        await using var stream = response == null ? null : await response.Content.ReadAsStreamAsync(ct);
        var existing = await _db.FileRecords.AsNoTracking().SingleOrDefaultAsync(f => f.Id == remoteFile.FileRecordId, ct);
        if (existing != null && includeBytes && await LocalDigestAsync(existing, tenantId, ct) is string localHash)
        {
            // The same logical ID may already have committed storage outside the linked vault.
            // Adopt identical bytes and refuse to replace another copy through a new association.
            var receivedHash = await DigestAsync(stream!, remoteFile.SizeBytes, ct);
            if (receivedHash != localHash || remoteFile.ContentHash is { } claimed && !receivedHash.Equals(claimed, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Identical file IDs contain different bytes. Both originals were preserved.");
            includeBytes = false;
        }
        var portable = new PortableFileRecord
        {
            Id = remoteFile.FileRecordId, OriginalFileId = existing?.OriginalFileId,
            FileName = remoteFile.FileName ?? existing?.FileName ?? "unknown", ContentType = remoteFile.ContentType ?? existing?.ContentType ?? "application/octet-stream",
            Attachments = remoteFile.Attachments, SizeBytes = remoteFile.SizeBytes, BinarySha256 = remoteFile.ContentHash, BinaryFilePath = includeBytes ? "sync-file" : null,
            CreatedAt = existing?.CreatedAt ?? remoteFile.UpdatedAt ?? DateTime.UtcNow, UpdatedAt = remoteFile.UpdatedAt ?? DateTime.UtcNow,
            FileVersion = existing?.FileVersion ?? 1, RootFileRecordId = existing?.RootFileRecordId,
            PreviousFileRecordId = existing?.PreviousFileRecordId, IsCurrentVersion = existing?.IsCurrentVersion ?? true,
            TranscriptionText = existing?.TranscriptionText, ExtractedText = existing?.ExtractedText, VisionDescription = existing?.VisionDescription,
            ExtensionData = string.IsNullOrEmpty(existing?.PlatformData) ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(existing.PlatformData)
        };
        var package = new PortableExportPackage { SchemaVersion = CoreSchema.Version, SourceEdition = "selfhosted", SourceTenantId = tenantId,
            Data = new() { FileRecords = [portable] } };
        var importer = new PortableImportService(_db, _tenantProvider, _storageProvider, NullLogger<PortableImportService>.Instance);
        var result = await importer.ImportStreamAsync(package, ImportConflictStrategy.Overwrite, _ => stream, RequireAuthority,
            connection.CreatedByUserId, binding, ct, knowledgeOwners, commentOwners);
        if (!result.Success) throw new InvalidOperationException(result.Error ?? "File import did not commit.");

        _logger.LogInformation("Downloaded file {FileId} ({FileName})", remoteFile.FileRecordId, remoteFile.FileName);
    }

    private async Task UploadFileToPlatformAsync(
        VaultSyncLink link, FileRecord localFile, Guid tenantId, List<PortableFileAttachmentLink> owners, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(localFile.EncryptedFieldsJson) ||
            await _db.ShSealedFiles.AnyAsync(f => f.TenantId == tenantId && f.Id == localFile.Id, ct))
            throw new InvalidDataException("Protected files require a complete archive transfer.");
        var physicalId = await SelfHostedFileObjects.ResolveStorageIdAsync(_db, tenantId, localFile.Id, ct);
        var (source, contentType, _) = await _storageProvider.DownloadAsync(tenantId, physicalId, ct);
        await using var ownedSource = source;
        await using var spool = await ProtectedSpoolStream.CreateAsync(source, ct: ct, maxBytes: localFile.SizeBytes);
        var digest = await DigestAsync(spool, localFile.SizeBytes, ct);
        spool.Position = 0;
        using var client = CreateClient(link);
        using var content = new MultipartFormDataContent();
        using var streamContent = new StreamContent(spool);
        streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        content.Add(streamContent, "file", localFile.FileName);
        content.Add(new StringContent(JsonSerializer.Serialize(owners, JsonSerializerOptions.Web)), "attachments");
        content.Add(new StringContent(digest), "sha256");
        content.Add(new StringContent(localFile.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)), "sizeBytes");
        await SyncVaultGrants.RequireCallerAsync(_db, tenantId, link.LocalVaultId, false, ct);
        using var response = await client.PostAsync(
            $"/api/v1/sync/vaults/{link.RemoteVaultId}/files/{localFile.Id}", content, ct);
        response.EnsureSuccessStatusCode();
        var receipt = await response.Content.ReadFromJsonAsync<UploadReceipt>(JsonOptions, ct);
        if (receipt is not { Success: true } || receipt.FileRecordId != localFile.Id ||
            receipt.SizeBytes != localFile.SizeBytes || !string.Equals(receipt.Sha256, digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The destination did not confirm the expected file ID, size and SHA-256.");

        _logger.LogInformation("Uploaded file {FileId} ({FileName})", localFile.Id, localFile.FileName);
    }

    /// <summary>
    /// Authenticated client for the file lane. Credentials, URL re-validation and the registered
    /// "KnowzPlatformSync" client all come from <see cref="PlatformSyncCredentialResolver"/> — the
    /// same path the entity lane uses, so the two cannot drift. Only the instance timeout differs:
    /// the shared 30s default is far too short for a 50 MB transfer, so it is overridden per
    /// instance here (the registration in Program.cs is untouched).
    /// </summary>
    private sealed record UploadReceipt(bool Success, Guid FileRecordId, long SizeBytes, string Sha256);

    private HttpClient CreateClient(VaultSyncLink link) =>
        _credentials.CreatePlatformHttpClient(link, FileTransferTimeout);
}

public class FileSyncResult
{
    public bool Success { get; set; }
    public long BytesTransferred { get; set; }
    public int Downloaded { get; set; }
    public int Uploaded { get; set; }
    public int Skipped { get; set; }
    public List<string> Errors { get; set; } = new();
}

public class FileManifestEntry
{
    public Guid FileRecordId { get; set; }
    public string? FileName { get; set; }
    public string? ContentHash { get; set; }
    public long SizeBytes { get; set; }
    public string? ContentType { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public List<PortableFileAttachmentLink> Attachments { get; set; } = null!; // Required on the wire, validated before use.
}

/// <summary>
/// Wraps the platform's ApiResponse{FileManifestResponse} for deserialization.
/// </summary>
internal class PlatformManifestResponse
{
    public bool Success { get; set; }
    public PlatformManifestData? Data { get; set; }
}

internal class PlatformManifestData
{
    public List<FileManifestEntry>? Files { get; set; }
    public string? NextCursor { get; set; }
    public bool HasMore { get; set; }
    public DateTime ServerTimestamp { get; set; }
}
