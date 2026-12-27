using System.Linq.Expressions;
using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Service for file storage operations coordinating IFileStorageProvider + DB.
/// Pattern: Repository for CRUD, DbContext for complex queries (LIKE, includes).
/// </summary>
public class FileStorageService
{
    private readonly IFileStorageProvider _storageProvider;
    private readonly ISelfHostedRepository<FileRecord> _fileRepo;
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<FileStorageService> _logger;
    private readonly IFileContentExtractor? _contentExtractor;
    private readonly IEnrichmentOutboxWriter? _enrichmentWriter;
    private readonly IFileCleanupPolicyResolver? _cleanupPolicyResolver;

    public FileStorageService(
        IFileStorageProvider storageProvider,
        ISelfHostedRepository<FileRecord> fileRepo,
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        ILogger<FileStorageService> logger,
        IFileContentExtractor? contentExtractor = null,
        IEnrichmentOutboxWriter? enrichmentWriter = null,
        IFileCleanupPolicyResolver? cleanupPolicyResolver = null)
    {
        _storageProvider = storageProvider;
        _fileRepo = fileRepo;
        _db = db;
        _tenantProvider = tenantProvider;
        _logger = logger;
        _contentExtractor = contentExtractor;
        _enrichmentWriter = enrichmentWriter;
        _cleanupPolicyResolver = cleanupPolicyResolver;
    }

    public async Task<FileUploadResult> UploadAsync(
        Stream stream, string fileName, string contentType, CancellationToken ct = default, Guid? stageForUser = null)
    {
        if (stream == null)
            throw new ArgumentException("Stream cannot be null");

        if (!stream.CanRead)
            throw new ArgumentException("Stream must be readable");

        if (stream.CanSeek && stream.Length == 0)
            throw new ArgumentException("Stream cannot be empty");

        // Non-seekable streams (e.g. HTTP upload streams) need to be buffered
        // so we can seek back for both blob upload and content extraction.
        // IMPORTANT: Do NOT buffer into MemoryStream — for 500 MB uploads this
        // blows memory (500 MB × N concurrent uploads). Use a temp file on
        // disk with FileOptions.DeleteOnClose so it auto-cleans when disposed.
        Stream workingStream = stream;
        FileStream? tempFileStream = null;
        string? tempFilePath = null;
        if (!stream.CanSeek)
        {
            tempFilePath = Path.Combine(Path.GetTempPath(), $"knowz-upload-{Guid.NewGuid():N}.tmp");
            tempFileStream = new FileStream(
                tempFilePath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            await stream.CopyToAsync(tempFileStream, ct).ConfigureAwait(false);
            tempFileStream.Position = 0;
            workingStream = tempFileStream;
        }

        try
        {
            var fileRecordId = Guid.NewGuid();
            var tenantId = _tenantProvider.TenantId;

            var blobUri = await _storageProvider.UploadAsync(tenantId, fileRecordId, workingStream, contentType, ct)
                .ConfigureAwait(false);

            var sizeBytes = workingStream.CanSeek ? workingStream.Length : 0;

            var fileRecord = new FileRecord
            {
                Id = fileRecordId,
                TenantId = tenantId,
                StagedByUserId = stageForUser,
                FileName = fileName,
                ContentType = contentType,
                SizeBytes = sizeBytes,
                BlobUri = blobUri,
                BlobMigrationPending = false,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            // Proactive text extraction (best-effort, with timeout to avoid blocking uploads).
            // Skip for files > 50 MB — extraction is prohibitively expensive, and the
            // enrichment pipeline handles large files asynchronously in the background.
            const long ProactiveExtractionMaxBytes = 50L * 1024 * 1024;
            var extractionEligible = _contentExtractor != null
                && _contentExtractor.CanExtract(contentType)
                && workingStream.CanSeek
                && sizeBytes > 0
                && sizeBytes <= ProactiveExtractionMaxBytes;

            if (extractionEligible)
            {
                try
                {
                    workingStream.Position = 0;
                    // 30-second timeout — image vision analysis can take 15-25s.
                    // Text/PDF/Office extraction is fast (<1s) so this only affects images.
                    using var extractionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    extractionCts.CancelAfter(TimeSpan.FromSeconds(30));
                    var extraction = await ExtractPlainFileAsync(fileRecord, workingStream, extractionCts.Token);
                    if (extraction.Success)
                    {
                        fileRecord.ExtractedText = extraction.ExtractedText;
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.LogInformation("Proactive extraction timed out for {FileRecordId} ({ContentType}) — will be handled by enrichment",
                        fileRecordId, contentType);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Proactive text extraction failed for {FileRecordId}", fileRecordId);
                }
            }
            else if (_contentExtractor != null && _contentExtractor.CanExtract(contentType) && sizeBytes > ProactiveExtractionMaxBytes)
            {
                _logger.LogInformation("Skipping proactive extraction for {FileRecordId}: {SizeBytes} bytes exceeds {Limit} byte threshold — will be handled by enrichment",
                    fileRecordId, sizeBytes, ProactiveExtractionMaxBytes);
            }

            await _fileRepo.AddAsync(fileRecord, ct).ConfigureAwait(false);
            await _fileRepo.SaveChangesAsync(ct).ConfigureAwait(false);

            _logger.LogInformation("File uploaded: {FileRecordId}, {FileName}, {SizeBytes} bytes",
                fileRecordId, fileName, sizeBytes);

            return new FileUploadResult(fileRecordId, fileName, contentType, sizeBytes, blobUri, true);
        }
        finally
        {
            // FileOptions.DeleteOnClose handles temp file cleanup on dispose.
            if (tempFileStream != null)
                await tempFileStream.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<(Stream stream, string contentType, string fileName)?> DownloadAsync(
        Guid fileRecordId, CancellationToken ct = default)
    {
        var fileRecord = await _fileRepo.GetByIdAsync(fileRecordId, ct).ConfigureAwait(false);
        if (fileRecord == null)
            return null;

        try
        {
            var result = await _storageProvider.DownloadAsync(fileRecord.TenantId, await StorageIdAsync(fileRecordId, ct), ct)
                .ConfigureAwait(false);
            return (result.stream, fileRecord.ContentType ?? result.contentType, ProtectedFileMetadata.FileName(fileRecord));
        }
        catch (FileNotFoundException)
        {
            _logger.LogWarning("Storage file not found for FileRecord {FileRecordId}", fileRecordId);
            return null;
        }
    }

    public async Task<DeleteResult?> DeleteAsync(Guid fileRecordId, CancellationToken ct = default)
    {
        var fileRecord = await _fileRepo.GetByIdAsync(fileRecordId, ct).ConfigureAwait(false);
        if (fileRecord == null)
            return null;

        // Resolve while the authorized logical record is still live. A corrupt pointer must
        // not soft-delete the record or cause deletion of unrelated legacy bytes.
        var storageId = await StorageIdAsync(fileRecordId, ct);
        await _fileRepo.SoftDeleteAsync(fileRecord, ct).ConfigureAwait(false);
        await _fileRepo.SaveChangesAsync(ct).ConfigureAwait(false);

        try
        {
            await _storageProvider.DeleteAsync(fileRecord.TenantId, storageId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete storage file for FileRecord {FileRecordId}", fileRecordId);
        }

        return new DeleteResult(fileRecordId, true);
    }

    private static Expression<Func<FileRecord, FileMetadataDto>> MetadataProjection(IQueryable<Guid> readableVaults) =>
        f => new FileMetadataDto(
            f.Id, ProtectedFileMetadata.FileName(f), f.ContentType, f.SizeBytes, f.BlobUri,
            f.TranscriptionText, f.ExtractedText, f.VisionDescription,
            f.BlobMigrationPending, f.CreatedAt, f.UpdatedAt,
            f.Attachments.Where(a => a.TenantId == f.TenantId && a.KnowledgeId != null && a.Knowledge != null && a.Knowledge.TenantId == f.TenantId && !a.Knowledge.IsDeleted).Select(a => a.KnowledgeId).FirstOrDefault(),
            f.Attachments.Where(a => a.TenantId == f.TenantId && a.KnowledgeId != null && a.Knowledge != null && a.Knowledge.TenantId == f.TenantId && !a.Knowledge.IsDeleted)
                .Select(a => a.Knowledge!.Title).FirstOrDefault(),
            f.Attachments.Where(a => a.TenantId == f.TenantId && a.KnowledgeId != null && a.Knowledge != null && a.Knowledge.TenantId == f.TenantId && !a.Knowledge.IsDeleted)
                .SelectMany(a => a.Knowledge!.KnowledgeVaults)
                .Where(kv => kv.TenantId == f.TenantId && readableVaults.Contains(kv.VaultId) && !kv.Vault.IsDeleted)
                .OrderByDescending(kv => kv.IsPrimary).ThenBy(kv => kv.VaultId)
                .Select(kv => (Guid?)kv.VaultId).FirstOrDefault(),
            f.Attachments.Where(a => a.TenantId == f.TenantId && a.KnowledgeId != null && a.Knowledge != null && a.Knowledge.TenantId == f.TenantId && !a.Knowledge.IsDeleted)
                .SelectMany(a => a.Knowledge!.KnowledgeVaults)
                .Where(kv => kv.TenantId == f.TenantId && readableVaults.Contains(kv.VaultId) && !kv.Vault.IsDeleted)
                .OrderByDescending(kv => kv.IsPrimary).ThenBy(kv => kv.VaultId)
                .Select(kv => kv.Vault.Name).FirstOrDefault(),
            f.VisionTagsJson, f.VisionObjectsJson, f.VisionExtractedText,
            f.VisionAnalyzedAt, f.LayoutDataJson, f.TextExtractionStatus,
            f.TextExtractedAt, f.AttachmentAIProvider
        );

    public async Task<FileMetadataDto?> GetMetadataAsync(Guid fileRecordId, CancellationToken ct = default,
        IQueryable<Guid>? visibleIds = null, IQueryable<Guid>? readableVaults = null)
    {
        var tenantId = _tenantProvider.TenantId;
        var files = _db.FileRecords.Where(f => f.TenantId == tenantId && !f.IsDeleted && f.Id == fileRecordId);
        if (visibleIds != null) files = files.Where(f => visibleIds.Contains(f.Id));
        return await files
            .Select(MetadataProjection(readableVaults ?? _db.Vaults.Where(v => v.TenantId == tenantId && !v.IsDeleted).Select(v => v.Id)))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<FileListResponse> ListAsync(
        int page = 1, int pageSize = 20, string? search = null, string? contentTypeFilter = null,
        CancellationToken ct = default, IQueryable<Guid>? visibleIds = null, IQueryable<Guid>? readableVaults = null)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 20;
        if (pageSize > 100) pageSize = 100;

        var tenantId = _tenantProvider.TenantId;
        var query = _db.FileRecords.Where(f => f.TenantId == tenantId && !f.IsDeleted);
        if (visibleIds != null) query = query.Where(f => visibleIds.Contains(f.Id));

        if (!string.IsNullOrWhiteSpace(search))
        {
            var searchLower = search.ToLowerInvariant();
            query = query.Where(f => f.EncryptedFieldsJson == null ? f.FileName.ToLower().Contains(searchLower) : "encrypted-file".Contains(searchLower));
        }

        if (!string.IsNullOrWhiteSpace(contentTypeFilter))
        {
            query = query.Where(f => f.ContentType == contentTypeFilter);
        }

        query = query.OrderByDescending(f => f.CreatedAt);

        var total = await query.CountAsync(ct).ConfigureAwait(false);
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(MetadataProjection(readableVaults ?? _db.Vaults.Where(v => v.TenantId == tenantId && !v.IsDeleted).Select(v => v.Id)))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var totalPages = pageSize > 0 ? (int)Math.Ceiling((double)total / pageSize) : 0;
        return new FileListResponse(items, page, pageSize, total, totalPages);
    }

    public async Task<string> GenerateDownloadUrlAsync(
        Guid fileRecordId, TimeSpan? expiry = null, CancellationToken ct = default)
    {
        var fileRecord = await _fileRepo.GetByIdAsync(fileRecordId, ct).ConfigureAwait(false);
        if (fileRecord == null)
            throw new FileNotFoundException($"FileRecord {fileRecordId} not found");

        return await _storageProvider.GenerateDownloadUrlAsync(
            fileRecord.TenantId, await StorageIdAsync(fileRecordId, ct), ProtectedFileMetadata.FileName(fileRecord), expiry, ct)
            .ConfigureAwait(false);
    }

    private Task<Guid> StorageIdAsync(Guid fileRecordId, CancellationToken ct)
        => SelfHostedFileObjects.ResolveStorageIdAsync(_db, _tenantProvider.TenantId, fileRecordId, ct);

    // --- Attachment Operations ---

    public async Task<FileAttachmentDto> AttachToKnowledgeAsync(
        Guid fileRecordId, Guid knowledgeId, CancellationToken ct = default, bool processingAlreadyQueued = false)
    {
        var fileRecord = await _fileRepo.GetByIdAsync(fileRecordId, ct).ConfigureAwait(false);
        if (fileRecord == null)
            throw new InvalidOperationException($"FileRecord {fileRecordId} does not exist");

        await RequireOrdinaryFileAsync(fileRecord, ct);

        if (!await _db.KnowledgeItems.AnyAsync(k => k.Id == knowledgeId, ct).ConfigureAwait(false))
            throw new InvalidOperationException($"Knowledge {knowledgeId} does not exist");

        if (await _db.ShSealedKnowledge.AnyAsync(s => s.KnowledgeId == knowledgeId, ct).ConfigureAwait(false))
            throw new SealedItemLockedException();
        if (!await PortableProcessingPolicy.CanProcessAsync(_db, knowledgeId, _tenantProvider.TenantId, ct)) throw new SealedItemLockedException();

        var existing = await _db.FileAttachments
            .FirstOrDefaultAsync(fa => fa.FileRecordId == fileRecordId && fa.KnowledgeId == knowledgeId, ct)
            .ConfigureAwait(false);

        if (existing != null)
        {
            await OrdinaryWriteCustody.RequireAsync(_db, [knowledgeId], null, ct, fileRecordId);
            return new FileAttachmentDto(existing.Id, existing.FileRecordId, existing.KnowledgeId, existing.CommentId, existing.CreatedAt);
        }

        var attachment = new FileAttachment
        {
            Id = Guid.NewGuid(),
            FileRecordId = fileRecordId,
            KnowledgeId = knowledgeId,
            CommentId = null,
            TenantId = _tenantProvider.TenantId,
            CreatedAt = DateTime.UtcNow
        };

        fileRecord.StagedByUserId = null;
        _db.FileAttachments.Add(attachment);
        await OrdinaryWriteCustody.SaveAsync(_db, [knowledgeId], null, ct, fileRecordId).ConfigureAwait(false);

        if (processingAlreadyQueued)
            return new FileAttachmentDto(attachment.Id, attachment.FileRecordId, attachment.KnowledgeId, attachment.CommentId, attachment.CreatedAt);

        // Extract content if not already done (idempotent)
        if (string.IsNullOrEmpty(fileRecord.ExtractedText) && _contentExtractor != null
            && _contentExtractor.CanExtract(fileRecord.ContentType))
        {
            try
            {
                var downloadResult = await _storageProvider.DownloadAsync(fileRecord.TenantId, await StorageIdAsync(fileRecordId, ct), ct);
                using var stream = downloadResult.stream;
                var extraction = await ExtractPlainFileAsync(fileRecord, stream, ct);
                if (extraction.Success)
                {
                    fileRecord.ExtractedText = extraction.ExtractedText;
                    fileRecord.UpdatedAt = DateTime.UtcNow;
                    await OrdinaryWriteCustody.SaveAsync(_db, [knowledgeId], null, ct, fileRecordId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Content extraction failed for FileRecord {Id}", fileRecordId);
            }
        }

        // Trigger re-enrichment of parent knowledge (AFTER save)
        if (_enrichmentWriter != null)
        {
            try
            {
                await _enrichmentWriter.EnqueueAsync(knowledgeId, _tenantProvider.TenantId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enqueue re-enrichment after attachment for Knowledge {Id}", knowledgeId);
            }
        }

        return new FileAttachmentDto(attachment.Id, attachment.FileRecordId, attachment.KnowledgeId, attachment.CommentId, attachment.CreatedAt);
    }

    public async Task<FileAttachmentDto> AttachToCommentAsync(
        Guid fileRecordId, Guid commentId, CancellationToken ct = default)
    {
        var fileRecord = await _fileRepo.GetByIdAsync(fileRecordId, ct).ConfigureAwait(false);
        if (fileRecord == null)
            throw new InvalidOperationException($"FileRecord {fileRecordId} does not exist");

        await RequireOrdinaryFileAsync(fileRecord, ct);

        var comment = await _db.Comments.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == commentId, ct)
            .ConfigureAwait(false);
        if (comment == null || !OrdinaryCommentVisibility.IsVisible(comment.PlatformData))
            throw new InvalidOperationException($"Comment {commentId} does not exist");
        if (await _db.ShSealedKnowledge.AnyAsync(s => s.KnowledgeId == comment.KnowledgeId, ct).ConfigureAwait(false))
            throw new SealedItemLockedException();
        if (!await PortableProcessingPolicy.CanProcessAsync(_db, comment.KnowledgeId, _tenantProvider.TenantId, ct)
            || await _db.ShSealedComments.AnyAsync(s => s.Id == commentId || s.LineageScope == "" && s.OriginalCommentId == commentId && s.KnowledgeId == comment.KnowledgeId, ct)) throw new SealedItemLockedException();

        var existing = await _db.FileAttachments
            .FirstOrDefaultAsync(fa => fa.FileRecordId == fileRecordId && fa.CommentId == commentId, ct)
            .ConfigureAwait(false);

        if (existing != null)
        {
            await OrdinaryWriteCustody.RequireAsync(_db, [comment.KnowledgeId], null, ct, fileRecordId, commentId);
            return new FileAttachmentDto(existing.Id, existing.FileRecordId, existing.KnowledgeId, existing.CommentId, existing.CreatedAt);
        }

        var attachment = new FileAttachment
        {
            Id = Guid.NewGuid(),
            FileRecordId = fileRecordId,
            KnowledgeId = null,
            CommentId = commentId,
            TenantId = _tenantProvider.TenantId,
            CreatedAt = DateTime.UtcNow
        };

        fileRecord.StagedByUserId = null;
        _db.FileAttachments.Add(attachment);
        await OrdinaryWriteCustody.SaveAsync(_db, [comment.KnowledgeId], null, ct, fileRecordId, commentId).ConfigureAwait(false);

        // Extract content if not already done
        if (string.IsNullOrEmpty(fileRecord.ExtractedText) && _contentExtractor != null
            && _contentExtractor.CanExtract(fileRecord.ContentType))
        {
            try
            {
                var downloadResult = await _storageProvider.DownloadAsync(fileRecord.TenantId, await StorageIdAsync(fileRecordId, ct), ct);
                using var stream = downloadResult.stream;
                var extraction = await ExtractPlainFileAsync(fileRecord, stream, ct);
                if (extraction.Success)
                {
                    fileRecord.ExtractedText = extraction.ExtractedText;
                    fileRecord.UpdatedAt = DateTime.UtcNow;
                    await OrdinaryWriteCustody.SaveAsync(_db, [comment.KnowledgeId], null, ct, fileRecordId, commentId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Content extraction failed for FileRecord {Id}", fileRecordId);
            }
        }

        if (_enrichmentWriter != null)
        {
            try
            {
                await _enrichmentWriter.EnqueueAsync(comment.KnowledgeId, _tenantProvider.TenantId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enqueue re-enrichment after comment attachment for Knowledge {Id}", comment.KnowledgeId);
            }
        }

        return new FileAttachmentDto(attachment.Id, attachment.FileRecordId, attachment.KnowledgeId, attachment.CommentId, attachment.CreatedAt);
    }

    /// <summary>
    /// Detach a file from a knowledge item. Honors the configured <see cref="FileCleanupMode"/>
    /// and an optional per-request <paramref name="deleteFiles"/> override (fail-safe resolution).
    /// </summary>
    /// <param name="deleteFiles">
    /// null (default) = not supplied. Effective destructive flag is resolved fail-safe:
    /// AutoCleanup → true; PreserveAlways → false; PromptUser + true → true; PromptUser + false/absent → false.
    /// When the effective flag is true AND no other entity references the file, the FileRecord is
    /// soft-deleted and the blob is IMMEDIATELY deleted (self-hosted has NO grace period).
    /// Files referenced elsewhere are always preserved (last-link guard).
    /// </param>
    /// <returns>A <see cref="DetachResult"/>, or null if the attachment did not exist.</returns>
    public async Task<DetachResult?> DetachFromKnowledgeAsync(
        Guid fileRecordId, Guid knowledgeId, bool? deleteFiles, CancellationToken ct = default, Guid? preserveForUser = null)
    {
        var attachment = await _db.FileAttachments
            .FirstOrDefaultAsync(fa => fa.FileRecordId == fileRecordId && fa.KnowledgeId == knowledgeId, ct)
            .ConfigureAwait(false);

        if (attachment == null)
            return null;

        // Resolve effective destructive flag (R2 table). Null resolver defaults to PromptUser (fail-safe).
        var mode = _cleanupPolicyResolver?.ResolveMode() ?? FileCleanupMode.PromptUser;
        var effectiveDeleteFiles = ResolveEffectiveDeleteFiles(mode, deleteFiles);

        var result = new DetachResult { Detached = true };

        // Cleanup decision MUST run while the junction row still exists so the last-link guard
        // counts it as one of the rows being removed (mirrors platform "Attachment"-type lookup).
        var fileRecord = await FileHistory(_db, _tenantProvider.TenantId)
            .FirstOrDefaultAsync(f => f.Id == fileRecordId, ct)
            .ConfigureAwait(false);
        var fileName = fileRecord == null ? fileRecordId.ToString() : ProtectedFileMetadata.FileName(fileRecord);

        if (!effectiveDeleteFiles)
        {
            // Preserve path. This is also the fix for the pre-existing self-hosted orphan bug:
            // the previous code removed the junction row and left FileRecord/blob dangling forever.
            // Now the FileRecord is explicitly preserved and queryable.
            result = result with
            {
                FilesPreserved = result.FilesPreserved + 1,
                PreservedFileNames = new List<string>(result.PreservedFileNames) { fileName }
            };
        }
        else
        {
            // Last-link cross-reference guard (R3 — mirrors CommentService.DeleteCommentAsync):
            // count references from ALL FileAttachment rows for this FileRecord, EXCLUDING the row
            // being detached in THIS operation. Only delete when nothing else references it.
            var otherReferenceCount = await _db.FileAttachments
                .Where(fa => fa.FileRecordId == fileRecordId && fa.Id != attachment.Id)
                .CountAsync(ct)
                .ConfigureAwait(false);

            if (otherReferenceCount > 0)
            {
                _logger.LogInformation(
                    "Preserving FileRecord {FileRecordId} ({FileName}) — still referenced by {Count} other attachment(s)",
                    fileRecordId, fileName, otherReferenceCount);
                result = result with
                {
                    FilesPreserved = result.FilesPreserved + 1,
                    PreservedFileNames = new List<string>(result.PreservedFileNames) { fileName }
                };
            }
            else if (fileRecord != null && !fileRecord.IsDeleted)
            {
                // No other references: attempt the (synchronous, immediate) blob delete FIRST.
                // Only persist FileRecord.IsDeleted if the blob delete succeeds — if it throws,
                // we bail without saving so the FileRecord stays referenceable (R5).
                try
                {
                    await _storageProvider.DeleteAsync(_tenantProvider.TenantId, await StorageIdAsync(fileRecordId, ct), ct)
                        .ConfigureAwait(false);
                    fileRecord.IsDeleted = true;
                    fileRecord.UpdatedAt = DateTime.UtcNow;
                    result = result with
                    {
                        FilesDeleted = result.FilesDeleted + 1,
                        DeletedFileNames = new List<string>(result.DeletedFileNames) { fileName }
                    };
                    _logger.LogInformation(
                        "Deleted FileRecord {FileRecordId} ({FileName}) and blob on detach from Knowledge {KnowledgeId}",
                        fileRecordId, fileName, knowledgeId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Failed to delete blob for FileRecord {FileRecordId} ({FileName}); FileRecord will remain active",
                        fileRecordId, fileName);
                    throw;
                }
            }
        }

        // Remove the junction row (existing behavior preserved) and persist.
        if (preserveForUser.HasValue && fileRecord != null && !fileRecord.IsDeleted &&
            !await _db.FileAttachments.AnyAsync(a => a.FileRecordId == fileRecordId && a.Id != attachment.Id, ct))
            fileRecord.StagedByUserId = preserveForUser;
        _db.FileAttachments.Remove(attachment);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        // Trigger re-enrichment after detach (R6 — preserved, runs after the cleanup decision)
        if (_enrichmentWriter != null)
        {
            try
            {
                await _enrichmentWriter.EnqueueAsync(knowledgeId, _tenantProvider.TenantId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enqueue re-enrichment after detach for Knowledge {Id}", knowledgeId);
            }
        }

        return result;
    }

    /// <summary>
    /// Resolves the effective destructive flag from the configured mode + the optional per-request
    /// override, fail-safe. See R2 of FEAT_SelfHostedFileCleanupPolicy.
    /// </summary>
    public static bool ResolveEffectiveDeleteFiles(FileCleanupMode mode, bool? deleteFiles) => mode switch
    {
        FileCleanupMode.AutoCleanup => true,
        FileCleanupMode.PreserveAlways => false,
        // PromptUser: honor explicit param; absent (null) => preserve (FAIL-SAFE).
        FileCleanupMode.PromptUser => deleteFiles ?? false,
        _ => false
    };

    public async Task<bool> DetachFromCommentAsync(
        Guid fileRecordId, Guid commentId, CancellationToken ct = default, Guid? preserveForUser = null)
    {
        if (!await IsCommentVisibleAsync(commentId, ct)) return false;
        var attachment = await _db.FileAttachments
            .FirstOrDefaultAsync(fa => fa.FileRecordId == fileRecordId && fa.CommentId == commentId, ct)
            .ConfigureAwait(false);

        if (attachment == null)
            return false;

        if (preserveForUser.HasValue && !await _db.FileAttachments.AnyAsync(a => a.FileRecordId == fileRecordId && a.Id != attachment.Id, ct))
        {
            var file = await _db.FileRecords.SingleOrDefaultAsync(f => f.Id == fileRecordId, ct);
            if (file != null) file.StagedByUserId = preserveForUser;
        }
        _db.FileAttachments.Remove(attachment);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        // Resolve parent Knowledge for re-enrichment
        var comment = await _db.Comments.FindAsync(new object[] { commentId }, ct);
        if (comment != null && _enrichmentWriter != null)
        {
            try
            {
                await _enrichmentWriter.EnqueueAsync(comment.KnowledgeId, _tenantProvider.TenantId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enqueue re-enrichment after comment detach for Knowledge {Id}", comment.KnowledgeId);
            }
        }

        return true;
    }

    public async Task<List<FileMetadataDto>> GetAttachmentsForKnowledgeAsync(
        Guid knowledgeId, CancellationToken ct = default, IQueryable<Guid>? visibleIds = null)
    {
        var tenantId = _tenantProvider.TenantId;
        var attachments = _db.FileAttachments
            .Where(fa => fa.TenantId == tenantId && fa.KnowledgeId == knowledgeId);
        if (visibleIds != null) attachments = attachments.Where(a => visibleIds.Contains(a.FileRecordId));
        var fileRecords = await attachments
            .Select(fa => fa.FileRecord)
            .Where(f => f.TenantId == tenantId && !f.IsDeleted)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return fileRecords.Select(MapToDto).ToList();
    }

    public async Task<List<FileMetadataDto>> GetAttachmentsForCommentAsync(
        Guid commentId, CancellationToken ct = default, IQueryable<Guid>? visibleIds = null)
    {
        if (!await IsCommentVisibleAsync(commentId, ct)) return [];
        var tenantId = _tenantProvider.TenantId;
        var attachments = _db.FileAttachments
            .Where(fa => fa.TenantId == tenantId && fa.CommentId == commentId);
        if (visibleIds != null) attachments = attachments.Where(a => visibleIds.Contains(a.FileRecordId));
        var fileRecords = await attachments
            .Select(fa => fa.FileRecord)
            .Where(f => f.TenantId == tenantId && !f.IsDeleted)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return fileRecords.Select(MapToDto).ToList();
    }

    private async Task<bool> IsCommentVisibleAsync(Guid commentId, CancellationToken ct)
    {
        var data = await _db.Comments.AsNoTracking().Where(c => c.Id == commentId).Select(c => new { c.PlatformData }).SingleOrDefaultAsync(ct);
        return data != null && OrdinaryCommentVisibility.IsVisible(data.PlatformData);
    }

    // A logical deletion does not change stored ciphertext into ordinary bytes.
    public static IQueryable<FileRecord> FileHistory(SelfHostedDbContext db, Guid tenant) =>
        db.FileRecords.IgnoreQueryFilters().Where(f => f.TenantId == tenant);

    public static IQueryable<ShSealedFile> SealedFileHistory(SelfHostedDbContext db, Guid tenant) =>
        db.ShSealedFiles.IgnoreQueryFilters().Where(f => f.TenantId == tenant);

    internal static Task<bool> HasSealedFileAsync(SelfHostedDbContext db, Guid tenant, Guid file, CancellationToken ct) =>
        SealedFileHistory(db, tenant).AnyAsync(f => f.Id == file, ct);

    private async Task RequireOrdinaryFileAsync(FileRecord file, CancellationToken ct)
    {
        if (file.TenantId != _tenantProvider.TenantId || file.TenantId != _db.CurrentTenantId) throw new UnauthorizedAccessException("File processing tenant mismatch.");
        if (await HasSealedFileAsync(_db, file.TenantId, file.Id, ct)) throw new SealedItemLockedException();
    }

    private async Task<FileExtractionResult> ExtractPlainFileAsync(FileRecord file, Stream stream, CancellationToken ct)
    {
        await RequireOrdinaryFileAsync(file, ct);
        // Extractors need ordinary bytes and public routing metadata, never the protected sidecar,
        // original private filename, persisted context bags or object credentials.
        var projection = new FileRecord { Id = file.Id, TenantId = file.TenantId, ContentType = file.ContentType,
            SizeBytes = file.SizeBytes, FileName = PortableProcessingPolicy.PublicFileName(file.FileName, file.EncryptedFieldsJson) };
        var result = await _contentExtractor!.ExtractAsync(projection, stream, ct);
        await RequireOrdinaryFileAsync(file, ct);
        if (!result.Success) return result;
        file.VisionDescription = projection.VisionDescription ?? result.VisionDescription;
        file.VisionTagsJson = projection.VisionTagsJson ?? result.VisionTagsJson;
        file.VisionObjectsJson = projection.VisionObjectsJson ?? result.VisionObjectsJson;
        file.VisionExtractedText = projection.VisionExtractedText ?? result.VisionExtractedText;
        file.VisionAnalyzedAt = projection.VisionAnalyzedAt; file.AttachmentAIProvider = projection.AttachmentAIProvider;
        file.LayoutDataJson = projection.LayoutDataJson; file.TextExtractedAt = projection.TextExtractedAt;
        file.TextExtractionStatus = projection.TextExtractionStatus; file.TextExtractionError = projection.TextExtractionError;
        return result;
    }

    private static FileMetadataDto MapToDto(FileRecord f) => new(
        f.Id, ProtectedFileMetadata.FileName(f), f.ContentType, f.SizeBytes, f.BlobUri,
        f.TranscriptionText, f.ExtractedText, f.VisionDescription,
        f.BlobMigrationPending, f.CreatedAt, f.UpdatedAt,
        VisionTagsJson: f.VisionTagsJson, VisionObjectsJson: f.VisionObjectsJson,
        VisionExtractedText: f.VisionExtractedText, VisionAnalyzedAt: f.VisionAnalyzedAt,
        LayoutDataJson: f.LayoutDataJson, TextExtractionStatus: f.TextExtractionStatus,
        TextExtractedAt: f.TextExtractedAt, AttachmentAIProvider: f.AttachmentAIProvider);
}
