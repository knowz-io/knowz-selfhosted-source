using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Knowz.SelfHosted.Infrastructure.Services;
using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Application.Services;

public class CommentService : ICommentService
{
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<CommentService> _logger;
    private readonly IFileStorageProvider _storage;
    private readonly IEnrichmentOutboxWriter? _enrichmentWriter;

    public CommentService(
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        ILogger<CommentService> logger,
        IFileStorageProvider storage,
        IEnrichmentOutboxWriter? enrichmentWriter = null)
    {
        _db = db;
        _tenantProvider = tenantProvider;
        _logger = logger;
        _storage = storage;
        _enrichmentWriter = enrichmentWriter;
    }

    public async Task<CommentResponse?> AddCommentAsync(
        Guid knowledgeId, string body, string authorName,
        Guid? parentCommentId, string? sentiment, CancellationToken ct)
    {
        var knowledge = await _db.KnowledgeItems
            .FirstOrDefaultAsync(k => k.Id == knowledgeId, ct);
        if (knowledge == null)
            return null;

        await SelfHostedInactiveShelf.RequireMutableAsync(_db, knowledgeId, ct);
        var isSealed = await _db.ShSealedKnowledge
            .AnyAsync(s => s.KnowledgeId == knowledgeId, ct);
        if (isSealed)
            throw new SealedItemLockedException();

        if (parentCommentId.HasValue)
        {
            var parent = await _db.Comments
                .FirstOrDefaultAsync(c => c.Id == parentCommentId.Value && c.KnowledgeId == knowledgeId, ct);
            if (parent == null || !OrdinaryCommentVisibility.IsVisible(parent.PlatformData))
                return null;
        }

        var tenantId = _tenantProvider.TenantId;
        var comment = new KnowledgeComment
        {
            TenantId = tenantId,
            KnowledgeId = knowledgeId,
            ParentCommentId = parentCommentId,
            PlatformData = CommentModeration.NativeApproval,
            AuthorName = authorName,
            Body = body,
            Sentiment = sentiment
        };

        _db.Comments.Add(comment);
        await OrdinaryWriteCustody.SaveAsync(_db, [knowledgeId], null, ct, commentId: parentCommentId);

        await TriggerEnrichmentAsync(knowledgeId, tenantId, ct);

        return MapToResponse(comment, new List<CommentResponse>(), 0);
    }

    public async Task<CloudContributionImportResult?> ImportCloudContributionAsync(
        Guid knowledgeId,
        string contributionId,
        string shortCode,
        string body,
        string authorName,
        string? authorContact,
        DateTime? createdAt,
        CancellationToken ct,
        CloudContributionFile? file = null,
        string? relayStatus = null)
    {
        var knowledge = await _db.KnowledgeItems
            .FirstOrDefaultAsync(k => k.Id == knowledgeId, ct);
        if (knowledge == null)
            return null;

        await SelfHostedInactiveShelf.RequireMutableAsync(_db, knowledgeId, ct);
        var isSealed = await _db.ShSealedKnowledge
            .AnyAsync(s => s.KnowledgeId == knowledgeId, ct);
        if (isSealed)
            throw new SealedItemLockedException();

        var normalizedId = contributionId.Trim();
        if (await IsCloudContributionImportedAsync(knowledgeId, normalizedId, ct))
            return new CloudContributionImportResult(Imported: false, AlreadyExists: true, Comment: null);

        var cleanAuthor = string.IsNullOrWhiteSpace(authorName) ? "Visitor" : authorName.Trim();
        if (cleanAuthor.Length > 120)
            cleanAuthor = cleanAuthor[..120];
        var attributedAuthor = cleanAuthor.Contains("Knowz Cloud", StringComparison.OrdinalIgnoreCase)
            ? cleanAuthor
            : $"{cleanAuthor} (via Knowz Cloud)";

        var cleanBody = body.Trim();
        if (cleanBody.Length > 50_000)
            cleanBody = cleanBody[..50_000];

        var metadata = new Dictionary<string, object?>
        {
            ["moderationStatus"] = "Approved",
            ["source"] = "knowz-cloud-share",
            ["cloudShareContributionId"] = normalizedId,
            ["cloudShareShortCode"] = shortCode.Trim()
        };
        // There is no approval step here: whoever may edit the item pulls the reply in. Keep what the relay said about it.
        if (!string.IsNullOrWhiteSpace(relayStatus))
            metadata["cloudShareStatus"] = relayStatus.Trim();
        if (!string.IsNullOrWhiteSpace(authorContact))
        {
            var trimmedContact = authorContact.Trim();
            metadata["authorContact"] = trimmedContact.Length > 200 ? trimmedContact[..200] : trimmedContact;
        }

        var timestamp = createdAt.HasValue
            ? (createdAt.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(createdAt.Value, DateTimeKind.Utc)
                : createdAt.Value.ToUniversalTime())
            : DateTime.UtcNow;

        var tenantId = _tenantProvider.TenantId;
        var comment = new KnowledgeComment
        {
            // Two pulls at once make the same id, so the database lets only one of them in.
            Id = CloudContributionRowId(tenantId, knowledgeId, normalizedId, "comment"),
            TenantId = tenantId,
            KnowledgeId = knowledgeId,
            ParentCommentId = null,
            PlatformData = JsonSerializer.Serialize(metadata),
            AuthorName = attributedAuthor,
            Body = cleanBody,
            CreatedAt = timestamp,
            UpdatedAt = timestamp
        };

        _db.Comments.Add(comment);
        try
        {
            if (file is not null)
                await AddCloudContributionFileAsync(comment, normalizedId, file, ct);
            await OrdinaryWriteCustody.SaveAsync(_db, [knowledgeId], null, ct);
        }
        catch (Exception ex)
        {
            // The caller goes on with the next contribution on this context.
            _db.ChangeTracker.Clear();
            if (ex is DbUpdateException && await IsCloudContributionImportedAsync(knowledgeId, normalizedId, ct))
                return new CloudContributionImportResult(Imported: false, AlreadyExists: true, Comment: null);
            throw;
        }

        await TriggerEnrichmentAsync(knowledgeId, tenantId, ct);

        return new CloudContributionImportResult(
            Imported: true,
            AlreadyExists: false,
            Comment: MapToResponse(comment, new List<CommentResponse>(), file is null ? 0 : 1));
    }

    public async Task<bool> IsCloudContributionImportedAsync(Guid knowledgeId, string contributionId, CancellationToken ct)
    {
        var tenantId = _tenantProvider.TenantId;
        var normalizedId = contributionId.Trim();
        var commentId = CloudContributionRowId(tenantId, knowledgeId, normalizedId, "comment");
        // Deleted comments count too: the owner does not want them back.
        if (await _db.Comments.IgnoreQueryFilters().AnyAsync(c => c.Id == commentId && c.TenantId == tenantId, ct))
            return true;

        // Earlier versions gave imported comments a random id.
        var existingMetadata = await _db.Comments
            .AsNoTracking()
            .Where(c => c.KnowledgeId == knowledgeId && c.PlatformData != null)
            .Select(c => c.PlatformData)
            .ToListAsync(ct);
        return existingMetadata.Any(raw => MatchesContributionId(raw, normalizedId));
    }

    /// <summary>
    /// Stores the bytes before the rows that point at them. If the rows then fail, the next pull writes the same object again.
    /// </summary>
    private async Task AddCloudContributionFileAsync(
        KnowledgeComment comment, string contributionId, CloudContributionFile file, CancellationToken ct)
    {
        var fileId = CloudContributionRowId(comment.TenantId, comment.KnowledgeId, contributionId, "file");
        var contentType = file.ContentType?.Trim().ToLowerInvariant();
        // Files are served with their stored type, so take only the types that a share accepts. Anything else is a plain download.
        if (contentType is null || !CloudShareUploadTypes.Contains(contentType)) contentType = "application/octet-stream";

        var size = file.Content.Length;
        var blobUri = await _storage.UploadAsync(comment.TenantId, fileId, file.Content, contentType, ct);
        _db.FileRecords.Add(new FileRecord
        {
            Id = fileId,
            TenantId = comment.TenantId,
            FileName = CloudContributionFileName(file.FileName),
            ContentType = contentType,
            SizeBytes = size,
            BlobUri = blobUri
        });
        _db.FileAttachments.Add(new FileAttachment
        {
            Id = CloudContributionRowId(comment.TenantId, comment.KnowledgeId, contributionId, "attachment"),
            FileRecordId = fileId,
            CommentId = comment.Id,
            TenantId = comment.TenantId
        });
    }

    private static readonly HashSet<string> CloudShareUploadTypes = new(StringComparer.Ordinal)
    {
        "image/jpeg", "image/png", "image/webp", "video/webm", "video/mp4",
        "audio/webm", "audio/ogg", "audio/mpeg", "audio/mp3", "audio/mp4", "audio/m4a", "audio/x-m4a",
        "audio/wav", "audio/x-wav", "audio/aac", "audio/flac"
    };

    internal static string CloudContributionFileName(string? raw)
    {
        var name = Path.GetFileName((raw ?? string.Empty).Replace('\\', '/'));
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length == 0) return "contribution";
        return name.Length <= 180 ? name : name[..180];
    }

    private static Guid CloudContributionRowId(Guid tenantId, Guid knowledgeId, string contributionId, string row) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"cloud-share-contribution|{tenantId:N}|{knowledgeId:N}|{contributionId}|{row}")).AsSpan(0, 16));

    private static bool MatchesContributionId(string? platformData, string contributionId)
    {
        if (string.IsNullOrWhiteSpace(platformData))
            return false;
        if (!platformData.Contains(contributionId, StringComparison.Ordinal))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(platformData);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (doc.RootElement.TryGetProperty("cloudShareContributionId", out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                return string.Equals(prop.GetString(), contributionId, StringComparison.Ordinal);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed metadata rows.
        }

        return false;
    }

    public async Task<List<CommentResponse>> ListCommentsAsync(
        Guid knowledgeId, CancellationToken ct)
    {
        var comments = await _db.Comments
            .Where(c => c.KnowledgeId == knowledgeId)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(ct);

        comments.RemoveAll(c => !OrdinaryCommentVisibility.IsVisible(c.PlatformData));
        var commentIds = comments.Select(c => c.Id).ToList();
        var attachmentCounts = await _db.FileAttachments
            .Where(fa => fa.CommentId != null && commentIds.Contains(fa.CommentId.Value))
            .GroupBy(fa => fa.CommentId!.Value)
            .Select(g => new { CommentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.CommentId, x => x.Count, ct);

        var topLevel = comments.Where(c => c.ParentCommentId == null).ToList();
        var byParent = comments
            .Where(c => c.ParentCommentId != null)
            .GroupBy(c => c.ParentCommentId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.CreatedAt).ToList());

        return topLevel.Select(c =>
        {
            var replies = byParent.TryGetValue(c.Id, out var children)
                ? children.Select(r => MapToResponse(r, null, attachmentCounts.GetValueOrDefault(r.Id))).ToList()
                : new List<CommentResponse>();
            return MapToResponse(c, replies, attachmentCounts.GetValueOrDefault(c.Id));
        }).ToList();
    }

    public async Task<CommentResponse?> GetCommentAsync(Guid commentId, CancellationToken ct)
    {
        var comment = await _db.Comments
            .FirstOrDefaultAsync(c => c.Id == commentId, ct);
        if (comment == null || !OrdinaryCommentVisibility.IsVisible(comment.PlatformData))
            return null;

        var attachmentCount = await _db.FileAttachments
            .CountAsync(fa => fa.CommentId == commentId, ct);

        return MapToResponse(comment, null, attachmentCount);
    }

    public async Task<CommentResponse?> UpdateCommentAsync(
        Guid commentId, string? body, string? sentiment, CancellationToken ct)
    {
        var comment = await _db.Comments
            .FirstOrDefaultAsync(c => c.Id == commentId, ct);
        if (comment == null || !OrdinaryCommentVisibility.IsVisible(comment.PlatformData))
            return null;

        bool bodyChanged = false;
        if (body != null)
        {
            comment.Body = body;
            bodyChanged = true;
        }
        if (sentiment != null)
        {
            comment.Sentiment = sentiment;
        }

        comment.UpdatedAt = DateTime.UtcNow;
        await OrdinaryWriteCustody.SaveAsync(_db, [comment.KnowledgeId], null, ct, commentId: commentId);

        if (bodyChanged)
        {
            await TriggerEnrichmentAsync(comment.KnowledgeId, comment.TenantId, ct);
        }

        var attachmentCount = await _db.FileAttachments
            .CountAsync(fa => fa.CommentId == commentId, ct);

        return MapToResponse(comment, null, attachmentCount);
    }

    /// <summary>
    /// Delete a comment and cascade to replies. Controls whether attached files are preserved
    /// or permanently deleted via the <paramref name="deleteFiles"/> flag.
    /// </summary>
    /// <param name="deleteFiles">
    /// When false (default, safer): junction rows are hard-deleted but the FileRecord and blob are preserved.
    /// When true: each FileRecord is cross-referenced across ALL FileAttachment rows. If no other entity
    /// references it, the FileRecord is soft-deleted and the blob is IMMEDIATELY deleted via
    /// <see cref="IFileStorageProvider.DeleteAsync"/>. Files referenced elsewhere are preserved automatically.
    /// Self-hosted has NO grace period — blob deletion is synchronous and irreversible.
    /// </param>
    /// <returns>A <see cref="CommentDeleteResult"/> with preserved/deleted file counts, or null if not found.</returns>
    public Task<CommentDeleteResult?> DeleteCommentAsync(Guid commentId, bool deleteFiles, CancellationToken ct) =>
        DeleteCommentAsync(commentId, deleteFiles, ct, null);

    public async Task<CommentDeleteResult?> DeleteCommentAsync(Guid commentId, bool deleteFiles, CancellationToken ct, Guid? preserveForUser)
    {
        var comment = await _db.Comments
            .FirstOrDefaultAsync(c => c.Id == commentId, ct);
        if (comment == null || !OrdinaryCommentVisibility.IsVisible(comment.PlatformData))
            return null;

        // Soft-delete the comment
        comment.IsDeleted = true;
        comment.UpdatedAt = DateTime.UtcNow;

        // Cascade soft-delete to child replies
        var childReplies = await _db.Comments
            .Where(c => c.ParentCommentId == commentId)
            .ToListAsync(ct);
        foreach (var reply in childReplies)
        {
            reply.IsDeleted = true;
            reply.UpdatedAt = DateTime.UtcNow;
        }

        // Gather FileAttachment junction rows for this comment + all cascaded replies
        var commentIds = childReplies.Select(r => r.Id).Append(commentId).ToList();
        var attachments = await _db.FileAttachments
            .Where(fa => fa.CommentId != null && commentIds.Contains(fa.CommentId.Value))
            .ToListAsync(ct);

        var result = new CommentDeleteResult();

        if (attachments.Count > 0)
        {
            var uniqueFileRecordIds = attachments.Select(a => a.FileRecordId).Distinct().ToList();

            // Load the FileRecord rows we might touch. IgnoreQueryFilters so already-soft-deleted
            // records don't surprise us (cross-reference check still needs their metadata).
            var fileRecords = await _db.FileRecords
                .IgnoreQueryFilters()
                .Where(f => f.TenantId == _tenantProvider.TenantId && uniqueFileRecordIds.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, ct);

            // Capture the junction-row IDs we're about to remove so we can exclude them from the
            // cross-reference count below (these are "about to be deleted in this operation").
            var attachmentIdsBeingRemoved = attachments.Select(a => a.Id).ToHashSet();

            foreach (var fileRecordId in uniqueFileRecordIds)
            {
                fileRecords.TryGetValue(fileRecordId, out var fileRecord);
                var fileName = fileRecord == null ? fileRecordId.ToString() : ProtectedFileMetadata.FileName(fileRecord);

                if (!deleteFiles)
                {
                    if (fileRecord != null && preserveForUser.HasValue && !await _db.FileAttachments.AnyAsync(a =>
                        a.FileRecordId == fileRecordId && !attachmentIdsBeingRemoved.Contains(a.Id), ct))
                        fileRecord.StagedByUserId = preserveForUser;
                    // Preserve the physical file while removing the selected junctions below.
                    // This is also the fix for the pre-existing self-hosted orphan bug — the previous
                    // code hard-deleted junction rows and left FileRecord/blob dangling forever.
                    // Now the FileRecord is explicitly preserved and queryable.
                    result = result with
                    {
                        FilesPreserved = result.FilesPreserved + 1,
                        PreservedFileNames = new List<string>(result.PreservedFileNames) { fileName }
                    };
                    continue;
                }

                // deleteFiles == true: cross-reference check (R4 — mirrors platform AttachmentCleanupService).
                // Count references from ALL FileAttachment rows for this FileRecord, EXCLUDING the rows
                // we're deleting in this operation.
                var otherReferenceCount = await _db.FileAttachments
                    .Where(fa => fa.FileRecordId == fileRecordId && !attachmentIdsBeingRemoved.Contains(fa.Id))
                    .CountAsync(ct);

                // Removing one comment attachment does not authorize destroying a retained
                // version chain. A successor may reference these bytes without a direct link.
                var retainedHistory = fileRecord != null &&
                    (!fileRecord.IsCurrentVersion || fileRecord.PreviousFileRecordId.HasValue ||
                     (fileRecord.RootFileRecordId.HasValue && fileRecord.RootFileRecordId != fileRecord.Id) ||
                     await _db.FileRecords.AnyAsync(f => f.Id != fileRecordId &&
                         (f.RootFileRecordId == fileRecordId || f.PreviousFileRecordId == fileRecordId), ct));
                if (otherReferenceCount > 0 || retainedHistory)
                {
                    _logger.LogInformation(
                        "Preserving FileRecord {FileRecordId} ({FileName}) — still referenced by {Count} other attachment(s)",
                        fileRecordId, fileName, otherReferenceCount);
                    result = result with
                    {
                        FilesPreserved = result.FilesPreserved + 1,
                        PreservedFileNames = new List<string>(result.PreservedFileNames) { fileName }
                    };
                    continue;
                }

                if (fileRecord == null || fileRecord.IsDeleted)
                {
                    // Already gone — nothing to do
                    continue;
                }

                // No other references: mark FileRecord soft-deleted IN MEMORY first, then attempt
                // the (synchronous, immediate) blob delete. Only persist if blob delete succeeds.
                // If the blob delete throws, we bail without saving so FileRecord.IsDeleted never
                // reaches the database — the file remains queryable at the next request.
                try
                {
                    var storageId = await SelfHostedFileObjects.ResolveStorageIdAsync(_db, _tenantProvider.TenantId, fileRecordId, ct);
                    await _storage.DeleteAsync(_tenantProvider.TenantId, storageId, ct);
                    fileRecord.IsDeleted = true;
                    fileRecord.UpdatedAt = DateTime.UtcNow;

                    result = result with
                    {
                        FilesDeleted = result.FilesDeleted + 1,
                        DeletedFileNames = new List<string>(result.DeletedFileNames) { fileName }
                    };
                    _logger.LogInformation(
                        "Deleted FileRecord {FileRecordId} ({FileName}) and blob for comment {CommentId}",
                        fileRecordId, fileName, commentId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Failed to delete blob for FileRecord {FileRecordId} ({FileName}); FileRecord will remain active",
                        fileRecordId, fileName);
                    // Re-throw so the caller sees the failure. SaveChangesAsync below won't run.
                    throw;
                }
            }

            // Hard-delete junction rows regardless of deleteFiles (existing behavior preserved).
            _db.FileAttachments.RemoveRange(attachments);
        }

        await _db.SaveChangesAsync(ct);

        await TriggerEnrichmentAsync(comment.KnowledgeId, comment.TenantId, ct);

        return result;
    }

    private async Task TriggerEnrichmentAsync(Guid knowledgeId, Guid tenantId, CancellationToken ct)
    {
        try
        {
            if (_enrichmentWriter != null)
            {
                await _enrichmentWriter.EnqueueAsync(knowledgeId, tenantId, ct);
                _logger.LogDebug("Enqueued knowledge {KnowledgeId} for re-enrichment after comment change", knowledgeId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enqueue knowledge {KnowledgeId} for re-enrichment", knowledgeId);
        }
    }

    private static CommentResponse MapToResponse(
        KnowledgeComment comment, List<CommentResponse>? replies, int attachmentCount)
    {
        return new CommentResponse(
            comment.Id,
            comment.KnowledgeId,
            comment.ParentCommentId,
            comment.AuthorName,
            comment.Body,
            comment.IsAnswer,
            comment.Sentiment,
            comment.CreatedAt,
            comment.UpdatedAt,
            replies,
            attachmentCount);
    }
}
