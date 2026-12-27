using System.Linq.Expressions;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.API.Endpoints;

public static class AttachmentAIAdminEndpoints
{
    public static void MapAttachmentAIAdminEndpoints(this WebApplication app)
    {
        // POST /api/admin/files/reprocess
        app.MapPost("/api/admin/files/reprocess", async (
            HttpContext context,
            SelfHostedDbContext db,
            IFileStorageProvider storageProvider,
            ILogger<Marker> logger,
            ReprocessRequest? req,
            IFileContentExtractor? contentExtractor = null,
            IEnrichmentOutboxWriter? enrichmentWriter = null,
            CancellationToken ct = default) =>
        {
            if (!AuthorizationHelpers.IsAdminOrAbove(context))
                return AuthorizationHelpers.Forbidden();

            var tenantId = db.CurrentTenantId;
            if (await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct))
                return AuthorizationHelpers.Forbidden("Tenant is suspended or inactive.");

            if (contentExtractor == null)
                return Results.BadRequest(new { error = "Content extraction is not configured." });

            // B4-R8-04: Enforce sandboxVaultId and vault-restricted Admin scope.
            var vaultAccessService = context.RequestServices.GetService<IVaultAccessService>();
            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var userId = VaultEndpoints.GetUserIdFromContext(context);
            var restrictToWritableVaults = false;
            var allowUnattachedStagedByActor = false;
            HashSet<Guid>? allowedWritableVaults = null;

            if (userId.HasValue)
            {
                var access = vaultAccessService ?? new VaultAccessService(db);
                var hasAllVaults = await access.HasAllVaultsAccessAsync(userId.Value, ct);
                if (sandboxVaultId.HasValue)
                {
                    if (!hasAllVaults && !await access.HasVaultAccessAsync(userId.Value, sandboxVaultId.Value, requireWrite: true, ct: ct))
                        return AuthorizationHelpers.Forbidden("Access denied to this vault.");

                    restrictToWritableVaults = true;
                    allowUnattachedStagedByActor = false;
                    allowedWritableVaults = [sandboxVaultId.Value];
                }
                else if (!hasAllVaults)
                {
                    var liveVaultIds = await db.Vaults.AsNoTracking()
                        .Where(v => v.TenantId == tenantId && !v.IsDeleted)
                        .Select(v => v.Id)
                        .ToListAsync(ct);
                    var writable = await db.UserVaultAccess.AsNoTracking()
                        .Where(a => a.TenantId == tenantId
                            && a.UserId == userId.Value
                            && a.CanRead
                            && a.CanWrite
                            && liveVaultIds.Contains(a.VaultId))
                        .Select(a => a.VaultId)
                        .Distinct()
                        .ToListAsync(ct);

                    restrictToWritableVaults = true;
                    allowUnattachedStagedByActor = true;
                    allowedWritableVaults = writable.ToHashSet();
                }
            }
            else if (sandboxVaultId.HasValue)
            {
                restrictToWritableVaults = true;
                allowUnattachedStagedByActor = false;
                allowedWritableVaults = [sandboxVaultId.Value];
            }

            var contentTypeFilter = req?.ContentTypeFilter;
            var onlyMissing = req?.OnlyMissing ?? false;
            var maxCount = Math.Clamp(req?.MaxCount ?? 100, 1, 1000);
            // FileIds filter (optional, overrides content-type + onlyMissing when present).
            var fileIds = req?.FileIds?.Where(id => id != Guid.Empty).Distinct().ToArray();

            // B4-R8-04: Pre-materialize custody exclusion sets so EF Core 10 never propagates
            // IgnoreQueryFilters() onto FileRecords or attachment queries.
            var protectedVaultSet = (await SelfHostedInlineSyncPolicy.ProtectedVaultIds(db, tenantId)
                .Distinct()
                .ToListAsync(ct)).ToHashSet();

            var sealedFileRows = await FileStorageService.SealedFileHistory(db, tenantId)
                .AsNoTracking()
                .Select(s => new { s.Id, s.RootFileRecordId, s.BlobStorageId })
                .ToListAsync(ct);
            var sealedFileIds = sealedFileRows.Select(s => s.Id).ToHashSet();
            var sealedRootIds = sealedFileRows.Select(s => s.RootFileRecordId ?? s.Id).ToHashSet();
            var sealedStageBlobIds = await db.ShSealedFileStages.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.TenantId == tenantId && s.BlobStorageId.HasValue)
                .Select(s => s.BlobStorageId!.Value)
                .ToListAsync(ct);
            var sealedStorageIds = sealedFileRows
                .Where(s => s.BlobStorageId.HasValue)
                .Select(s => s.BlobStorageId!.Value)
                .Concat(sealedStageBlobIds)
                .ToHashSet();
            var keyRefFileIds = (await db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "file")
                .Select(r => r.OwnerId)
                .ToListAsync(ct)).ToHashSet();
            var sealedAttachmentFileIds = (await db.ShSealedAttachments.IgnoreQueryFilters().AsNoTracking()
                .Where(a => a.TenantId == tenantId)
                .Select(a => a.FileRecordId)
                .ToListAsync(ct)).ToHashSet();
            var sealedPointerFileIds = sealedStorageIds.Count == 0
                ? new HashSet<Guid>()
                : (await db.ShFileObjectReferences.IgnoreQueryFilters().AsNoTracking()
                    .Where(p => p.TenantId == tenantId && sealedStorageIds.Contains(p.BlobStorageId))
                    .Select(p => p.FileRecordId)
                    .ToListAsync(ct)).ToHashSet();

            var query = db.FileRecords.AsNoTracking()
                .Where(f => f.TenantId == tenantId && !f.IsDeleted && f.EncryptedFieldsJson == null);

            if (fileIds != null && fileIds.Length > 0)
            {
                query = query.Where(f => fileIds.Contains(f.Id));
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(contentTypeFilter))
                    query = query.Where(f => f.ContentType != null && f.ContentType.StartsWith(contentTypeFilter));

                if (onlyMissing)
                    query = query.Where(BuildOnlyMissingPredicate(contentTypeFilter));
            }

            var rawCandidates = await query
                .OrderBy(f => f.CreatedAt)
                .Select(f => new { f.Id, f.RootFileRecordId, f.StagedByUserId })
                .ToListAsync(ct);

            var custodyCandidates = rawCandidates
                .Where(f => !sealedFileIds.Contains(f.Id)
                    && !sealedRootIds.Contains(f.RootFileRecordId ?? f.Id)
                    && !(f.RootFileRecordId.HasValue && sealedFileIds.Contains(f.RootFileRecordId.Value))
                    && !sealedStorageIds.Contains(f.Id)
                    && !keyRefFileIds.Contains(f.Id)
                    && !sealedAttachmentFileIds.Contains(f.Id)
                    && !sealedPointerFileIds.Contains(f.Id))
                .ToList();

            var candidateIds = custodyCandidates.Select(f => f.Id).ToList();
            var foreignAttachmentFileIds = candidateIds.Count == 0
                ? new HashSet<Guid>()
                : (await db.FileAttachments.IgnoreQueryFilters().AsNoTracking()
                    .Where(a => candidateIds.Contains(a.FileRecordId) && a.TenantId != tenantId)
                    .Select(a => a.FileRecordId)
                    .Distinct()
                    .ToListAsync(ct)).ToHashSet();

            var attachments = candidateIds.Count == 0
                ? []
                : await db.FileAttachments.AsNoTracking()
                    .Where(a => a.TenantId == tenantId && candidateIds.Contains(a.FileRecordId))
                    .Select(a => new { a.FileRecordId, a.KnowledgeId, a.CommentId })
                    .ToListAsync(ct);

            var attachedCommentIds = attachments
                .Where(a => a.CommentId.HasValue)
                .Select(a => a.CommentId!.Value)
                .Distinct()
                .ToList();

            var commentMap = attachedCommentIds.Count == 0
                ? new Dictionary<Guid, (Guid KnowledgeId, string? PlatformData)>()
                : (await db.Comments.AsNoTracking()
                    .Where(c => c.TenantId == tenantId && !c.IsDeleted && attachedCommentIds.Contains(c.Id))
                    .Select(c => new { c.Id, c.KnowledgeId, c.PlatformData })
                    .ToListAsync(ct))
                    .ToDictionary(c => c.Id, c => (c.KnowledgeId, c.PlatformData));

            var sealedCommentIds = attachedCommentIds.Count == 0
                ? new HashSet<Guid>()
                : (await db.ShSealedComments.IgnoreQueryFilters().AsNoTracking()
                    .Where(s => s.TenantId == tenantId
                        && (attachedCommentIds.Contains(s.Id)
                            || (s.LineageScope == "" && attachedCommentIds.Contains(s.OriginalCommentId))))
                    .Select(s => new { s.Id, s.OriginalCommentId })
                    .ToListAsync(ct))
                    .SelectMany(s => new[] { s.Id, s.OriginalCommentId })
                    .ToHashSet();

            var visibleCommentKnowledgeMap = new Dictionary<Guid, Guid>();
            foreach (var kvp in commentMap)
            {
                if (!sealedCommentIds.Contains(kvp.Key) && OrdinaryCommentVisibility.IsVisible(kvp.Value.PlatformData))
                {
                    visibleCommentKnowledgeMap[kvp.Key] = kvp.Value.KnowledgeId;
                }
            }

            var referencedKnowledgeIds = attachments
                .Where(a => a.KnowledgeId.HasValue)
                .Select(a => a.KnowledgeId!.Value)
                .Concat(visibleCommentKnowledgeMap.Values)
                .Distinct()
                .ToList();

            var eligibleKnowledgeIds = new HashSet<Guid>();
            if (referencedKnowledgeIds.Count > 0)
            {
                var ordinaryQuery = await PortableProcessingPolicy.AllowedOrdinaryKnowledgeAsync(db, ct);
                var ordinaryIds = (await ordinaryQuery.AsNoTracking()
                    .Where(k => referencedKnowledgeIds.Contains(k.Id))
                    .Select(k => k.Id)
                    .ToListAsync(ct)).ToHashSet();

                if (ordinaryIds.Count > 0)
                {
                    var liveVaultSet = (await db.Vaults.AsNoTracking()
                        .Where(v => v.TenantId == tenantId && !v.IsDeleted)
                        .Select(v => v.Id)
                        .ToListAsync(ct)).ToHashSet();

                    var placementsByKnowledge = (await db.KnowledgeVaults.AsNoTracking()
                        .Where(kv => ordinaryIds.Contains(kv.KnowledgeId))
                        .Select(kv => new { kv.KnowledgeId, kv.VaultId })
                        .ToListAsync(ct))
                        .GroupBy(kv => kv.KnowledgeId)
                        .ToDictionary(g => g.Key, g => g.Select(x => x.VaultId).Distinct().ToList());

                    foreach (var kid in ordinaryIds)
                    {
                        placementsByKnowledge.TryGetValue(kid, out var vaults);
                        vaults ??= [];

                        if (vaults.Any(v => protectedVaultSet.Contains(v) || !liveVaultSet.Contains(v)))
                            continue;

                        if (restrictToWritableVaults)
                        {
                            if (vaults.Count == 0 || allowedWritableVaults == null || vaults.Any(v => !allowedWritableVaults.Contains(v)))
                                continue;
                        }

                        eligibleKnowledgeIds.Add(kid);
                    }
                }
            }

            var attachmentsByFile = attachments.ToLookup(a => a.FileRecordId);
            var eligibleFileIds = new List<Guid>(Math.Min(maxCount, custodyCandidates.Count));

            foreach (var candidate in custodyCandidates)
            {
                if (eligibleFileIds.Count >= maxCount)
                    break;

                if (foreignAttachmentFileIds.Contains(candidate.Id))
                    continue;

                var fileLinks = attachmentsByFile[candidate.Id].ToList();
                if (fileLinks.Count == 0)
                {
                    if (restrictToWritableVaults && (!allowUnattachedStagedByActor || !userId.HasValue || candidate.StagedByUserId != userId.Value))
                        continue;

                    eligibleFileIds.Add(candidate.Id);
                    continue;
                }

                var allLinksEligible = true;
                foreach (var link in fileLinks)
                {
                    if (link.KnowledgeId.HasValue == link.CommentId.HasValue)
                    {
                        allLinksEligible = false;
                        break;
                    }

                    if (link.KnowledgeId.HasValue)
                    {
                        if (!eligibleKnowledgeIds.Contains(link.KnowledgeId.Value))
                        {
                            allLinksEligible = false;
                            break;
                        }
                    }
                    else if (!visibleCommentKnowledgeMap.TryGetValue(link.CommentId!.Value, out var commentOwnerId)
                        || !eligibleKnowledgeIds.Contains(commentOwnerId))
                    {
                        allLinksEligible = false;
                        break;
                    }
                }

                if (allLinksEligible)
                {
                    eligibleFileIds.Add(candidate.Id);
                }
            }

            int queued = 0, skipped = 0, errors = 0;
            var errorDetails = new List<object>();

            foreach (var eligibleFileId in eligibleFileIds)
            {
                var file = await db.FileRecords
                    .FirstOrDefaultAsync(f => f.Id == eligibleFileId && f.TenantId == tenantId && !f.IsDeleted && f.EncryptedFieldsJson == null, ct);
                if (file == null)
                {
                    skipped++;
                    continue;
                }

                if (!contentExtractor.CanExtract(file.ContentType))
                {
                    skipped++;
                    continue;
                }

                var safeFileName = PortableProcessingPolicy.PublicFileName(file.FileName, file.EncryptedFieldsJson);

                try
                {
                    var download = await storageProvider.DownloadAsync(file.TenantId, await SelfHostedFileObjects.ResolveStorageIdAsync(db, file.TenantId, file.Id, ct), ct);
                    using var stream = download.stream;

                    var extraction = await contentExtractor.ExtractAsync(file, stream, ct);
                    if (extraction.Success)
                    {
                        var knowledgeIds = await db.FileAttachments
                            .Where(fa => fa.TenantId == tenantId && fa.FileRecordId == file.Id && fa.KnowledgeId != null)
                            .Select(fa => fa.KnowledgeId!.Value)
                            .ToListAsync(ct);

                        var commentScopedKnowledgeIds = await db.FileAttachments
                            .Where(fa => fa.TenantId == tenantId && fa.FileRecordId == file.Id && fa.CommentId != null)
                            .Join(db.Comments.Where(c => c.TenantId == tenantId && !c.IsDeleted), fa => fa.CommentId, c => c.Id, (fa, c) => c.KnowledgeId)
                            .ToListAsync(ct);

                        var allOwnerIds = knowledgeIds.Concat(commentScopedKnowledgeIds).Distinct().ToList();

                        if (file.ExtractedText == null && extraction.ExtractedText != null)
                            file.ExtractedText = extraction.ExtractedText;
                        file.UpdatedAt = DateTime.UtcNow;

                        // B4-R8-04: Persist through OrdinaryWriteCustody.SaveAsync (never raw SaveChangesAsync).
                        await KnowledgeService.SaveOrdinaryWriteCustodyAsync(db, allOwnerIds, destination: null, ct, fileId: file.Id);

                        // Resolve both knowledge-direct and comment-scoped parents so
                        // re-enrichment fires only for items eligible under PortableProcessingPolicy.
                        if (enrichmentWriter != null)
                        {
                            foreach (var kid in allOwnerIds)
                            {
                                if (await PortableProcessingPolicy.CanProcessAsync(db, kid, file.TenantId, ct))
                                    await enrichmentWriter.EnqueueAsync(kid, file.TenantId, ct);
                            }
                        }

                        queued++;
                    }
                    else
                    {
                        errors++;
                        errorDetails.Add(new { fileId = file.Id, fileName = safeFileName, error = extraction.ErrorMessage });
                        logger.LogWarning(
                            "Reprocess extraction returned non-success for FileRecord {FileId} ({FileName}): {Reason}",
                            file.Id, safeFileName, extraction.ErrorMessage);
                    }
                }
                catch (SealedItemLockedException)
                {
                    skipped++;
                }
                catch (Exception ex)
                {
                    errors++;
                    errorDetails.Add(new { fileId = file.Id, fileName = safeFileName, error = ex.GetType().Name + ": " + ex.Message });
                    logger.LogWarning(ex,
                        "Reprocess failed for FileRecord {FileId} ({FileName})",
                        file.Id, safeFileName);
                }
            }

            return Results.Ok(new { queued, skipped, errors, errorDetails });
        })
        .WithTags("Administration")
        .Produces<object>()
        .Produces(403);

        // GET /api/admin/attachment-ai/status
        app.MapGet("/api/admin/attachment-ai/status", async (
            HttpContext context,
            SelfHostedDbContext db,
            IConfiguration configuration,
            IAttachmentAIProvider? aiProvider = null,
            CancellationToken ct = default) =>
        {
            if (!AuthorizationHelpers.IsAdminOrAbove(context))
                return AuthorizationHelpers.Forbidden();

            var providerName = aiProvider?.ProviderName ?? "None";
            var visionConfigured =
                !string.IsNullOrWhiteSpace(configuration["AzureAIVision:Endpoint"]) &&
                !string.IsNullOrWhiteSpace(configuration["AzureAIVision:ApiKey"]);
            var documentConfigured =
                !string.IsNullOrWhiteSpace(configuration["AzureDocumentIntelligence:Endpoint"]) &&
                !string.IsNullOrWhiteSpace(configuration["AzureDocumentIntelligence:ApiKey"]);
            var synthesisConfigured =
                !string.IsNullOrWhiteSpace(configuration["AzureOpenAI:Endpoint"]) &&
                !string.IsNullOrWhiteSpace(configuration["AzureOpenAI:ApiKey"]) &&
                !string.IsNullOrWhiteSpace(configuration["AzureOpenAI:DeploymentName"]);
            var warnings = new List<string>();

            if (!visionConfigured)
                warnings.Add("Azure AI Vision is not configured. Structured image OCR, tags, and object detection are unavailable.");
            if (!documentConfigured)
                warnings.Add("Azure Document Intelligence is not configured. Direct Azure document extraction will fall back to native extractors where available.");
            if (!synthesisConfigured)
                warnings.Add("Azure OpenAI / Foundry synthesis is not configured. Diagram-aware semantic descriptions will be limited.");

            var total = await db.FileRecords.CountAsync(f => !f.IsDeleted, ct);
            var withVisionData = await db.FileRecords.CountAsync(f => !f.IsDeleted && f.VisionAnalyzedAt != null, ct);
            var withExtractedText = await db.FileRecords.CountAsync(f => !f.IsDeleted && f.TextExtractionStatus == (int)TextExtractionStatus.Completed, ct);
            var extractionNotStarted = await db.FileRecords.CountAsync(f => !f.IsDeleted && f.TextExtractionStatus == (int)TextExtractionStatus.NotStarted, ct);
            var extractionFailed = await db.FileRecords.CountAsync(f => !f.IsDeleted && f.TextExtractionStatus == (int)TextExtractionStatus.Failed, ct);
            var imageFiles = await db.FileRecords.CountAsync(f => !f.IsDeleted && f.ContentType != null && f.ContentType.StartsWith("image/"), ct);
            var documentFiles = await db.FileRecords.CountAsync(BuildDocumentFilePredicate(includeNotDeleted: true), ct);

            return Results.Ok(new
            {
                provider = providerName,
                capabilities = new
                {
                    visionConfigured,
                    documentIntelligenceConfigured = documentConfigured,
                    modelSynthesisConfigured = synthesisConfigured,
                    operatingMode = providerName == "NoOp" ? "Degraded" : "DirectAzure"
                },
                warnings,
                fileStats = new
                {
                    total,
                    imageFiles,
                    documentFiles,
                    withVisionData,
                    withExtractedText,
                    extractionNotStarted,
                    extractionFailed
                }
            });
        })
        .WithTags("Administration")
        .Produces<object>()
        .Produces(403);
    }

    public static Expression<Func<FileRecord, bool>> BuildOnlyMissingPredicate(string? contentTypeFilter)
    {
        var completed = (int)TextExtractionStatus.Completed;

        if (!string.IsNullOrWhiteSpace(contentTypeFilter) &&
            contentTypeFilter.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return f => f.VisionAnalyzedAt == null;
        }

        if (!string.IsNullOrWhiteSpace(contentTypeFilter))
        {
            return f => f.TextExtractedAt == null || f.TextExtractionStatus != completed;
        }

        return f =>
            (f.ContentType != null &&
             f.ContentType.StartsWith("image/") &&
             f.VisionAnalyzedAt == null) ||
            ((f.ContentType == "application/pdf" ||
              f.ContentType == "application/vnd.openxmlformats-officedocument.wordprocessingml.document" ||
              f.ContentType == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" ||
              f.ContentType == "application/vnd.openxmlformats-officedocument.presentationml.presentation") &&
             (f.TextExtractedAt == null || f.TextExtractionStatus != completed));
    }

    private static Expression<Func<FileRecord, bool>> BuildDocumentFilePredicate(bool includeNotDeleted)
    {
        return f =>
            (!includeNotDeleted || !f.IsDeleted) &&
            (f.ContentType == "application/pdf" ||
             f.ContentType == "application/vnd.openxmlformats-officedocument.wordprocessingml.document" ||
             f.ContentType == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" ||
             f.ContentType == "application/vnd.openxmlformats-officedocument.presentationml.presentation");
    }
}

public record ReprocessRequest(
    string? ContentTypeFilter = null,
    bool OnlyMissing = false,
    int MaxCount = 100,
    Guid[]? FileIds = null);

// Marker class for ILogger<> category (kept internal — logger category reads as
// "Knowz.SelfHosted.API.Endpoints.AttachmentAIAdminEndpoints+Marker").
internal sealed class Marker { }
