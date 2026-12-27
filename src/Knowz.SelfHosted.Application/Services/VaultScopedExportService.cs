namespace Knowz.SelfHosted.Application.Services;

using System.Text.Json;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.Core.Portability;
using Knowz.Core.Schema;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Exports a single vault's entities as a delta package for sync.
/// Supports incremental export (entities changed since a cursor) and tombstone collection.
/// </summary>
public class VaultScopedExportService
{
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<VaultScopedExportService> _logger;

    public VaultScopedExportService(
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        ILogger<VaultScopedExportService> logger)
    {
        _db = db;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    /// <summary>
    /// Export a single knowledge item from the given local vault as a portable package
    /// (NodeID PlatformSyncItemOps). Throws <see cref="InvalidOperationException"/> when
    /// the knowledge item is not in the given vault. Excludes credential entities (V-SEC).
    /// </summary>
    public async Task<PortableExportPackage> ExportSingleItemAsync(
        Guid localVaultId, Guid localKnowledgeId, CancellationToken ct = default)
    {
        var tenantId = _tenantProvider.TenantId;
        var protectedVaultIds = await GetProtectedVaultIdsAsync(tenantId, ct);
        if (protectedVaultIds.Contains(localVaultId))
            throw new ArchiveOperationException(409, SelfHostedInlineSyncPolicy.Message);
        var serverTimestamp = DateTime.UtcNow;

        var isInVault = await _db.KnowledgeVaults
            .IgnoreQueryFilters()
            .AnyAsync(kv => kv.VaultId == localVaultId && kv.KnowledgeId == localKnowledgeId, ct);

        if (!isInVault)
            throw new InvalidOperationException(
                $"Knowledge {localKnowledgeId} is not a member of vault {localVaultId}");

        var knowledge = await _db.KnowledgeItems
            .IgnoreQueryFilters()
            .Where(k => k.TenantId == tenantId && k.Id == localKnowledgeId && !k.IsDeleted)
            .Include(k => k.KnowledgePersons)
            .Include(k => k.KnowledgeLocations)
            .Include(k => k.KnowledgeEvents)
            .Include(k => k.Tags)
            .AsNoTracking()
            .FirstOrDefaultAsync(ct);

        if (knowledge == null)
            throw new InvalidOperationException($"Knowledge {localKnowledgeId} not found or deleted");

        // B4-R9-H5: Reject single-item inline export for field-encrypted, recovering, sealed, key-referenced,
        // or co-located protected-vault knowledge items.
        var protectedKnowledgeIds = await GetProtectedKnowledgeIdsAsync(
            tenantId, [knowledge.Id], protectedVaultIds, ct);
        if (knowledge.EncryptedFieldsJson != null
            || knowledge.PortableRecoveryState != null
            || protectedKnowledgeIds.Contains(knowledge.Id))
        {
            throw new ArchiveOperationException(409, SelfHostedInlineSyncPolicy.Message);
        }

        var topics = knowledge.TopicId.HasValue
            ? await _db.Topics.IgnoreQueryFilters()
                .Where(t => t.TenantId == tenantId && !t.IsDeleted && t.Id == knowledge.TopicId)
                .AsNoTracking().ToListAsync(ct)
            : new List<Topic>();

        var tagIds = knowledge.Tags.Select(t => t.Id).ToHashSet();
        var tags = tagIds.Count > 0
            ? await _db.Tags.IgnoreQueryFilters()
                .Where(t => t.TenantId == tenantId && !t.IsDeleted && tagIds.Contains(t.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Tag>();

        var personIds = knowledge.KnowledgePersons.Select(kp => kp.PersonId).ToHashSet();
        var persons = personIds.Count > 0
            ? await _db.Persons.IgnoreQueryFilters()
                .Where(p => p.TenantId == tenantId && !p.IsDeleted && personIds.Contains(p.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Person>();

        var locationIds = knowledge.KnowledgeLocations.Select(kl => kl.LocationId).ToHashSet();
        var locations = locationIds.Count > 0
            ? await _db.Locations.IgnoreQueryFilters()
                .Where(l => l.TenantId == tenantId && !l.IsDeleted && locationIds.Contains(l.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Location>();

        var eventIds = knowledge.KnowledgeEvents.Select(ke => ke.EventId).ToHashSet();
        var events = eventIds.Count > 0
            ? await _db.Events.IgnoreQueryFilters()
                .Where(e => e.TenantId == tenantId && !e.IsDeleted && eventIds.Contains(e.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Event>();

        var comments = await LoadOrdinaryCommentsAsync(tenantId, [localKnowledgeId], ct);

        // NODE-5: commit-history-scoped relationships for this single item.
        var singleRelationshipLookup = await BuildCommitRelationshipLookupAsync(
            tenantId, localVaultId, protectedVaultIds, new[] { knowledge }, ct);

        var package = new PortableExportPackage
        {
            SchemaVersion = CoreSchema.Version,
            SourceEdition = "selfhosted",
            SourceTenantId = tenantId,
            ExportedAt = serverTimestamp,
            IsIncrementalSync = false,
            SyncCursor = serverTimestamp,
            Tombstones = null,
            Metadata = new PortableExportMetadata
            {
                TotalVaults = 0,
                TotalKnowledgeItems = 1,
                TotalTopics = topics.Count,
                TotalTags = tags.Count,
                TotalPersons = persons.Count,
                TotalLocations = locations.Count,
                TotalEvents = events.Count,
                TotalComments = comments.Count,
                TotalFileRecords = 0,
            },
            Data = new PortableExportData
            {
                Vaults = new(),
                KnowledgeItems = new List<PortableKnowledge> { MapKnowledge(knowledge, localVaultId, singleRelationshipLookup) },
                Topics = topics.Select(MapTopic).ToList(),
                Tags = tags.Select(MapTag).ToList(),
                Persons = persons.Select(MapPerson).ToList(),
                Locations = locations.Select(MapLocation).ToList(),
                Events = events.Select(MapEvent).ToList(),
                Comments = comments.Select(MapComment).ToList(),
                FileRecords = new(),
            },
        };

        _logger.LogInformation(
            "Single-item export for knowledge {KnowledgeId} in vault {VaultId}",
            localKnowledgeId, localVaultId);

        return package;
    }

    /// <summary>
    /// Export a vault-scoped delta package for push to platform.
    /// </summary>
    public async Task<PortableExportPackage> ExportDeltaAsync(
        Guid localVaultId, DateTime? since, VaultSyncLink? syncLink = null,
        CancellationToken ct = default)
    {
        var tenantId = _tenantProvider.TenantId;
        var protectedVaultIds = await GetProtectedVaultIdsAsync(tenantId, ct);
        if (protectedVaultIds.Contains(localVaultId))
            throw new ArchiveOperationException(409, SelfHostedInlineSyncPolicy.Message);
        var serverTimestamp = DateTime.UtcNow;
        var isIncremental = since.HasValue;

        // Step 1: Knowledge IDs in this vault (including soft-deleted for tombstones)
        var knowledgeIdsInVault = await _db.KnowledgeVaults
            .IgnoreQueryFilters()
            .Where(kv => kv.VaultId == localVaultId)
            .Select(kv => kv.KnowledgeId)
            .ToListAsync(ct);

        // Step 2: Knowledge items (including soft-deleted), excluding field-encrypted and recovering items
        var knowledgeQuery = _db.KnowledgeItems
            .IgnoreQueryFilters()
            .Where(k => k.TenantId == tenantId
                && knowledgeIdsInVault.Contains(k.Id)
                && k.EncryptedFieldsJson == null
                && k.PortableRecoveryState == null);

        if (isIncremental)
            knowledgeQuery = knowledgeQuery.Where(k => k.UpdatedAt > since!.Value);

        var candidateKnowledgeItems = await knowledgeQuery
            .Include(k => k.KnowledgePersons)
            .Include(k => k.KnowledgeLocations)
            .Include(k => k.KnowledgeEvents)
            .Include(k => k.Tags)
            .OrderBy(k => k.UpdatedAt).ThenBy(k => k.Id)
            .AsNoTracking()
            .ToListAsync(ct);

        // B4-R9-H5: Exclude any item with sealed custody, payload key references, or co-location in ANY protected vault.
        var protectedKnowledgeIds = await GetProtectedKnowledgeIdsAsync(
            tenantId, candidateKnowledgeItems.Select(k => k.Id).ToList(), protectedVaultIds, ct);
        var knowledgeItems = candidateKnowledgeItems
            .Where(k => !protectedKnowledgeIds.Contains(k.Id))
            .ToList();

        var activeKnowledgeIds = knowledgeItems.Where(k => !k.IsDeleted).Select(k => k.Id).ToHashSet();

        // Step 3: Collect referenced entities
        var topicIds = knowledgeItems.Where(k => !k.IsDeleted && k.TopicId.HasValue)
            .Select(k => k.TopicId!.Value).Distinct().ToHashSet();
        var topics = topicIds.Count > 0
            ? await _db.Topics.IgnoreQueryFilters()
                .Where(t => t.TenantId == tenantId && !t.IsDeleted && topicIds.Contains(t.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Topic>();

        var tagIds = knowledgeItems.Where(k => !k.IsDeleted)
            .SelectMany(k => k.Tags).Select(t => t.Id).Distinct().ToHashSet();
        var tags = tagIds.Count > 0
            ? await _db.Tags.IgnoreQueryFilters()
                .Where(t => t.TenantId == tenantId && !t.IsDeleted && tagIds.Contains(t.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Tag>();

        var personIds = knowledgeItems.Where(k => !k.IsDeleted)
            .SelectMany(k => k.KnowledgePersons).Select(kp => kp.PersonId).Distinct().ToHashSet();
        var persons = personIds.Count > 0
            ? await _db.Persons.IgnoreQueryFilters()
                .Where(p => p.TenantId == tenantId && !p.IsDeleted && personIds.Contains(p.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Person>();

        var locationIds = knowledgeItems.Where(k => !k.IsDeleted)
            .SelectMany(k => k.KnowledgeLocations).Select(kl => kl.LocationId).Distinct().ToHashSet();
        var locations = locationIds.Count > 0
            ? await _db.Locations.IgnoreQueryFilters()
                .Where(l => l.TenantId == tenantId && !l.IsDeleted && locationIds.Contains(l.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Location>();

        var eventIds = knowledgeItems.Where(k => !k.IsDeleted)
            .SelectMany(k => k.KnowledgeEvents).Select(ke => ke.EventId).Distinct().ToHashSet();
        var events = eventIds.Count > 0
            ? await _db.Events.IgnoreQueryFilters()
                .Where(e => e.TenantId == tenantId && !e.IsDeleted && eventIds.Contains(e.Id))
                .AsNoTracking().ToListAsync(ct)
            : new List<Event>();

        // Comments (live, visible under OrdinaryCommentVisibility, non-sealed, non-key-referenced)
        var comments = await LoadOrdinaryCommentsAsync(tenantId, activeKnowledgeIds, ct);
        var visibleCommentIds = comments.Select(c => c.Id).ToHashSet();

        // File records (live, non-field-encrypted, non-sealed, non-key-referenced, non-sealed-attachment)
        var fileRecords = await LoadOrdinaryFileRecordsAsync(tenantId, activeKnowledgeIds, ct);

        // Vault metadata
        var vault = await _db.Vaults.IgnoreQueryFilters()
            .Where(v => v.TenantId == tenantId && !v.IsDeleted && v.Id == localVaultId)
            .Include(v => v.VaultPersons)
            .AsNoTracking().FirstOrDefaultAsync(ct);

        // NODE-5: Commit-history-scoped relationships. See helper for routing rules.
        var relationshipLookup = await BuildCommitRelationshipLookupAsync(
            tenantId, localVaultId, protectedVaultIds, knowledgeItems.Where(k => !k.IsDeleted), ct);

        // Build tombstones from soft-deleted knowledge
        var tombstones = knowledgeItems
            .Where(k => k.IsDeleted)
            .Select(k => new SyncTombstoneDto
            {
                EntityType = "Knowledge",
                EntityId = k.Id,
                DeletedAt = k.UpdatedAt, // ISelfHostedEntity has no DeletedAt; UpdatedAt is set on soft-delete
            }).ToList();

        // Also collect unpropagated SyncTombstone records if we have a sync link
        if (syncLink != null)
        {
            var pendingTombstones = await _db.SyncTombstones
                .Where(st => st.VaultSyncLinkId == syncLink.Id && !st.Propagated)
                .AsNoTracking().ToListAsync(ct);

            foreach (var st in pendingTombstones)
            {
                if (!tombstones.Any(t => t.EntityId == st.LocalEntityId && t.EntityType == st.EntityType))
                {
                    tombstones.Add(new SyncTombstoneDto
                    {
                        EntityType = st.EntityType,
                        EntityId = st.LocalEntityId,
                        DeletedAt = st.DeletedAt,
                    });
                }
            }
        }

        // Map to portable DTOs
        var package = new PortableExportPackage
        {
            SchemaVersion = CoreSchema.Version,
            SourceEdition = "selfhosted",
            SourceTenantId = tenantId,
            ExportedAt = serverTimestamp,
            IsIncrementalSync = isIncremental,
            SyncCursor = serverTimestamp,
            Tombstones = tombstones.Count > 0 ? tombstones : null,
            Metadata = new PortableExportMetadata
            {
                TotalVaults = vault != null ? 1 : 0,
                TotalKnowledgeItems = knowledgeItems.Count(k => !k.IsDeleted),
                TotalTopics = topics.Count,
                TotalTags = tags.Count,
                TotalPersons = persons.Count,
                TotalLocations = locations.Count,
                TotalEvents = events.Count,
                TotalComments = comments.Count,
                TotalFileRecords = fileRecords.Count,
            },
            Data = new PortableExportData
            {
                Vaults = vault != null ? new List<PortableVault>
                {
                    MapVault(vault)
                } : new(),
                KnowledgeItems = knowledgeItems.Where(k => !k.IsDeleted).Select(k => MapKnowledge(k, localVaultId, relationshipLookup)).ToList(),
                Topics = topics.Select(MapTopic).ToList(),
                Tags = tags.Select(MapTag).ToList(),
                Persons = persons.Select(MapPerson).ToList(),
                Locations = locations.Select(MapLocation).ToList(),
                Events = events.Select(MapEvent).ToList(),
                Comments = comments.Select(MapComment).ToList(),
                FileRecords = fileRecords.Select(f => MapFileRecord(f, activeKnowledgeIds, visibleCommentIds)).ToList(),
            }
        };

        _logger.LogInformation(
            "Vault-scoped export for vault {VaultId}: {KnowledgeCount} knowledge, {TombstoneCount} tombstones, incremental={IsIncremental}",
            localVaultId, package.Metadata.TotalKnowledgeItems, tombstones.Count, isIncremental);

        return package;
    }

    private static PortableVault MapVault(Vault v)
    {
        var dto = new PortableVault
        {
            Id = v.Id, Name = v.Name, Description = v.Description,
            VaultType = v.VaultType, IsDefault = v.IsDefault,
            ParentVaultId = v.ParentVaultId,
            CreatedAt = v.CreatedAt, UpdatedAt = v.UpdatedAt,
            PersonIds = v.VaultPersons.Select(vp => vp.PersonId).ToList(),
        };
        MergePlatformData(v.PlatformData, d => dto.ExtensionData = d);
        return dto;
    }

    internal static PortableKnowledge MapKnowledge(
        Knowledge k,
        Guid vaultId,
        IReadOnlyDictionary<Guid, List<PortableKnowledgeRelationship>>? relationshipLookup = null)
    {
        var dto = new PortableKnowledge
        {
            Id = k.Id, Title = k.Title, Content = k.Content,
            Summary = k.Summary, BriefSummary = k.BriefSummary, Source = k.Source,
            Type = k.Type,
            FilePath = k.FilePath,
            IsIndexed = k.IsIndexed, IndexedAt = k.IndexedAt,
            CreatedAt = k.CreatedAt, UpdatedAt = k.UpdatedAt,
            TopicId = k.TopicId,
            VaultIds = new List<Guid> { vaultId },
            PrimaryVaultId = vaultId,
            TagIds = k.Tags.Select(t => t.Id).ToList(),
            PersonIds = k.KnowledgePersons.Select(kp => kp.PersonId).ToList(),
            LocationIds = k.KnowledgeLocations.Select(kl => kl.LocationId).ToList(),
            EventIds = k.KnowledgeEvents.Select(ke => ke.EventId).ToList(),
            PersonLinks = k.KnowledgePersons.Select(kp => new PortableEntityLink
            {
                EntityId = kp.PersonId,
                RelationshipContext = kp.RelationshipContext,
                Role = kp.Role,
                Mentions = kp.Mentions,
                ConfidenceScore = kp.ConfidenceScore,
            }).ToList(),
        };
        if (relationshipLookup != null
            && relationshipLookup.TryGetValue(k.Id, out var relList)
            && relList.Count > 0)
        {
            dto.Relationships = relList;
        }
        MergePlatformData(k.PlatformData, fields => dto.ExtensionData = fields);
        PortableKnowledgeLinks.Project(k, dto, dto.LocationIds.ToHashSet(), dto.EventIds.ToHashSet());
        return dto;
    }

    private static PortableTopic MapTopic(Topic t)
    {
        var dto = new PortableTopic { Id = t.Id, Name = t.Name, Description = t.Description, CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt };
        MergePlatformData(t.PlatformData, d => dto.ExtensionData = d);
        return dto;
    }

    private static PortableTag MapTag(Tag t)
    {
        var dto = new PortableTag { Id = t.Id, Name = t.Name, CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt };
        MergePlatformData(t.PlatformData, d => dto.ExtensionData = d);
        return dto;
    }

    private static PortablePerson MapPerson(Person p)
    {
        var dto = new PortablePerson { Id = p.Id, Name = p.Name, CreatedAt = p.CreatedAt, UpdatedAt = p.UpdatedAt };
        MergePlatformData(p.PlatformData, d => dto.ExtensionData = d);
        return dto;
    }

    private static PortableLocation MapLocation(Location l)
    {
        var dto = new PortableLocation { Id = l.Id, Name = l.Name, CreatedAt = l.CreatedAt, UpdatedAt = l.UpdatedAt };
        MergePlatformData(l.PlatformData, d => dto.ExtensionData = d);
        return dto;
    }

    private static PortableEvent MapEvent(Event e)
    {
        var dto = new PortableEvent { Id = e.Id, Name = e.Name, CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt };
        MergePlatformData(e.PlatformData, d => dto.ExtensionData = d);
        return dto;
    }

    internal static PortableKnowledgeComment MapComment(KnowledgeComment c)
    {
        var dto = new PortableKnowledgeComment
        {
            Id = c.Id, KnowledgeId = c.KnowledgeId,
            ParentCommentId = c.ParentCommentId,
            AuthorName = c.AuthorName, Body = c.Body,
            IsAnswer = c.IsAnswer, Sentiment = c.Sentiment,
            CreatedAt = c.CreatedAt, UpdatedAt = c.UpdatedAt,
        };
        MergePlatformData(c.PlatformData, d => dto.ExtensionData = d);
        return dto;
    }

    private static PortableFileRecord MapFileRecord(
        FileRecord f,
        HashSet<Guid> allowedKnowledgeIds,
        HashSet<Guid> allowedCommentIds)
    {
        var dto = new PortableFileRecord
        {
            Id = f.Id, FileName = f.FileName, ContentType = f.ContentType,
            SizeBytes = f.SizeBytes, BlobUri = f.BlobUri,
            TranscriptionText = f.TranscriptionText,
            ExtractedText = f.ExtractedText,
            VisionDescription = f.VisionDescription,
            CreatedAt = f.CreatedAt, UpdatedAt = f.UpdatedAt,
            Attachments = f.Attachments?
                .Where(a => (a.KnowledgeId.HasValue && allowedKnowledgeIds.Contains(a.KnowledgeId.Value))
                    || (a.CommentId.HasValue && allowedCommentIds.Contains(a.CommentId.Value)))
                .Select(a => new PortableFileAttachmentLink
                {
                    KnowledgeId = a.KnowledgeId,
                    CommentId = a.CommentId,
                }).ToList() ?? new(),
        };
        MergePlatformData(f.PlatformData, d => dto.ExtensionData = d);
        return dto;
    }

    private async Task<HashSet<Guid>> GetProtectedVaultIdsAsync(Guid tenantId, CancellationToken ct) =>
        (await PortableProcessingPolicy.ProtectedVaultIds(_db, tenantId)
            .Distinct()
            .ToListAsync(ct))
        .ToHashSet();

    private async Task<HashSet<Guid>> GetProtectedKnowledgeIdsAsync(
        Guid tenantId,
        IReadOnlyCollection<Guid> candidateIds,
        HashSet<Guid> protectedVaultIds,
        CancellationToken ct)
    {
        var excluded = new HashSet<Guid>();
        if (candidateIds.Count == 0)
            return excluded;

        var sealedIds = await _db.ShSealedKnowledge.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && candidateIds.Contains(s.KnowledgeId))
            .Select(s => s.KnowledgeId)
            .ToListAsync(ct);
        foreach (var id in sealedIds) excluded.Add(id);

        var keyRefIds = await _db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && candidateIds.Contains(r.OwnerId))
            .Select(r => r.OwnerId)
            .ToListAsync(ct);
        foreach (var id in keyRefIds) excluded.Add(id);

        if (protectedVaultIds.Count > 0)
        {
            var inProtectedVaultIds = await _db.KnowledgeVaults.IgnoreQueryFilters().AsNoTracking()
                .Where(kv => candidateIds.Contains(kv.KnowledgeId) && protectedVaultIds.Contains(kv.VaultId))
                .Select(kv => kv.KnowledgeId)
                .ToListAsync(ct);
            foreach (var id in inProtectedVaultIds) excluded.Add(id);
        }

        return excluded;
    }

    private async Task<List<KnowledgeComment>> LoadOrdinaryCommentsAsync(
        Guid tenantId,
        IReadOnlyCollection<Guid> knowledgeIds,
        CancellationToken ct)
    {
        if (knowledgeIds.Count == 0)
            return new List<KnowledgeComment>();

        var candidates = await _db.Comments.IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId
                && !c.IsDeleted
                && knowledgeIds.Contains(c.KnowledgeId))
            .AsNoTracking()
            .ToListAsync(ct);

        if (candidates.Count == 0)
            return candidates;

        var candidateIds = candidates.Select(c => c.Id).ToList();
        var sealedCommentIds = (await _db.ShSealedComments.IgnoreQueryFilters().AsNoTracking()
            .Where(sc => sc.TenantId == tenantId && candidateIds.Contains(sc.Id))
            .Select(sc => sc.Id)
            .ToListAsync(ct)).ToHashSet();

        var keyRefCommentIds = (await _db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "comment" && candidateIds.Contains(r.OwnerId))
            .Select(r => r.OwnerId)
            .ToListAsync(ct)).ToHashSet();

        return candidates
            .Where(c => !sealedCommentIds.Contains(c.Id)
                && !keyRefCommentIds.Contains(c.Id)
                && OrdinaryCommentVisibility.IsVisible(c.PlatformData)
                && !HasEncryptedFieldMetadata(c.PlatformData))
            .ToList();
    }

    private static bool HasEncryptedFieldMetadata(string? platformData)
    {
        if (string.IsNullOrWhiteSpace(platformData))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(platformData);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().Any(p =>
                    p.Name.Equals("encryptedFieldsJson", StringComparison.OrdinalIgnoreCase)
                    && p.Value.ValueKind != JsonValueKind.Null);
        }
        catch (JsonException)
        {
            return true; // fail-closed
        }
    }

    private async Task<List<FileRecord>> LoadOrdinaryFileRecordsAsync(
        Guid tenantId,
        HashSet<Guid> activeKnowledgeIds,
        CancellationToken ct)
    {
        if (activeKnowledgeIds.Count == 0)
            return new List<FileRecord>();

        var fileAttachments = await _db.FileAttachments.IgnoreQueryFilters()
            .Where(fa => fa.KnowledgeId.HasValue && activeKnowledgeIds.Contains(fa.KnowledgeId.Value))
            .AsNoTracking()
            .ToListAsync(ct);

        var fileRecordIds = fileAttachments.Select(fa => fa.FileRecordId).Distinct().ToHashSet();
        if (fileRecordIds.Count == 0)
            return new List<FileRecord>();

        var candidates = await _db.FileRecords.IgnoreQueryFilters()
            .Where(f => f.TenantId == tenantId
                && !f.IsDeleted
                && f.EncryptedFieldsJson == null
                && fileRecordIds.Contains(f.Id))
            .Include(f => f.Attachments)
            .AsNoTracking()
            .ToListAsync(ct);

        if (candidates.Count == 0)
            return candidates;

        var candidateIds = candidates.Select(f => f.Id).ToList();
        var rootIds = candidates.Select(f => f.RootFileRecordId ?? f.Id).Distinct().ToList();

        var sealedFileIds = (await _db.ShSealedFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(sf => sf.TenantId == tenantId
                && (candidateIds.Contains(sf.Id)
                    || (sf.RootFileRecordId.HasValue && rootIds.Contains(sf.RootFileRecordId.Value))))
            .Select(sf => new { sf.Id, sf.RootFileRecordId })
            .ToListAsync(ct))
            .SelectMany(sf => sf.RootFileRecordId.HasValue ? new[] { sf.Id, sf.RootFileRecordId.Value } : new[] { sf.Id })
            .ToHashSet();

        var keyRefFileIds = (await _db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "file" && candidateIds.Contains(r.OwnerId))
            .Select(r => r.OwnerId)
            .ToListAsync(ct)).ToHashSet();

        var sealedAttachmentFileIds = (await _db.ShSealedAttachments.IgnoreQueryFilters().AsNoTracking()
            .Where(sa => sa.TenantId == tenantId && candidateIds.Contains(sa.FileRecordId))
            .Select(sa => sa.FileRecordId)
            .ToListAsync(ct)).ToHashSet();

        return candidates
            .Where(f => !sealedFileIds.Contains(f.Id)
                && !(f.RootFileRecordId.HasValue && sealedFileIds.Contains(f.RootFileRecordId.Value))
                && !keyRefFileIds.Contains(f.Id)
                && !sealedAttachmentFileIds.Contains(f.Id))
            .ToList();
    }

    private static void MergePlatformData(string? platformData, Action<Dictionary<string, JsonElement>?> setter)
    {
        if (string.IsNullOrEmpty(platformData)) return;
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(platformData);
        if (dict is { Count: > 0 }) setter(dict);
    }

    /// <summary>
    /// NODE-5: Build a lookup from source commit/commit-history Knowledge Id → list of
    /// <see cref="PortableKnowledgeRelationship"/> payload entries. Only relationships
    /// originating from <c>Commit</c>/<c>CommitHistory</c> items with type
    /// <c>PartOf</c> or <c>References</c> are included. See
    /// <c>docs/specs/SVC_PlatformSyncRelationshipPayload.md</c>.
    /// </summary>
    private async Task<Dictionary<Guid, List<PortableKnowledgeRelationship>>>
        BuildCommitRelationshipLookupAsync(
            Guid tenantId,
            Guid localVaultId,
            HashSet<Guid> protectedVaultIds,
            IEnumerable<Knowledge> knowledgeItems,
            CancellationToken ct)
    {
        var result = new Dictionary<Guid, List<PortableKnowledgeRelationship>>();

        var commitScoped = knowledgeItems
            .Where(k => k.Type == KnowledgeType.Commit || k.Type == KnowledgeType.CommitHistory)
            .ToDictionary(k => k.Id, k => k);

        if (commitScoped.Count == 0) return result;

        var scopedIds = commitScoped.Keys.ToHashSet();
        var rels = await _db.KnowledgeRelationships
            .IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId
                && !r.IsDeleted
                && scopedIds.Contains(r.SourceKnowledgeId)
                && (r.RelationshipType == KnowledgeRelationshipType.PartOf
                    || r.RelationshipType == KnowledgeRelationshipType.References))
            .AsNoTracking()
            .ToListAsync(ct);

        if (rels.Count == 0) return result;

        // B4-R9-H5: Target items must be live, same-tenant, members of localVaultId, and ordinary custody.
        var targetIds = rels.Select(r => r.TargetKnowledgeId).Distinct().ToHashSet();
        var targetIdsInVault = (await _db.KnowledgeVaults
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(kv => kv.VaultId == localVaultId && targetIds.Contains(kv.KnowledgeId))
            .Select(kv => kv.KnowledgeId)
            .Distinct()
            .ToListAsync(ct)).ToHashSet();

        if (targetIdsInVault.Count == 0) return result;

        var targetCandidates = await _db.KnowledgeItems
            .IgnoreQueryFilters()
            .Where(k => k.TenantId == tenantId
                && !k.IsDeleted
                && k.EncryptedFieldsJson == null
                && k.PortableRecoveryState == null
                && targetIdsInVault.Contains(k.Id))
            .Select(k => new { k.Id, k.FilePath, k.Source })
            .AsNoTracking()
            .ToListAsync(ct);

        var protectedTargets = await GetProtectedKnowledgeIdsAsync(
            tenantId, targetCandidates.Select(t => t.Id).ToList(), protectedVaultIds, ct);
        var targetById = targetCandidates
            .Where(t => !protectedTargets.Contains(t.Id))
            .ToDictionary(t => t.Id);

        foreach (var rel in rels)
        {
            if (!commitScoped.TryGetValue(rel.SourceKnowledgeId, out var src))
            {
                continue;
            }
            if (!targetById.TryGetValue(rel.TargetKnowledgeId, out var tgt))
            {
                continue;
            }

            var sha = ExtractCommitSha(src.Source);
            var targetFilePath = tgt.FilePath;

            var payload = new PortableKnowledgeRelationship
            {
                SourceCommitSha = sha,
                SourceFilePath = null,
                TargetFilePath = targetFilePath,
                RelationshipType = rel.RelationshipType,
                Metadata = ParseRelationshipMetadata(rel.Metadata)
            };

            if (!result.TryGetValue(rel.SourceKnowledgeId, out var list))
            {
                list = new List<PortableKnowledgeRelationship>();
                result[rel.SourceKnowledgeId] = list;
            }
            list.Add(payload);
        }

        return result;
    }

    /// <summary>
    /// Extract the commit SHA from a commit Knowledge's Source string.
    /// Expected format: "{repoUrl}:{branch}:commit:{sha}" or
    /// "{repoUrl}:{branch}:commit-history" for parents (no SHA).
    /// </summary>
    internal static string? ExtractCommitSha(string? source)
    {
        if (string.IsNullOrEmpty(source)) return null;
        const string marker = ":commit:";
        var idx = source.LastIndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return null;
        var sha = source[(idx + marker.Length)..];
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    /// <summary>
    /// Parse the optional JSON metadata on a <see cref="KnowledgeRelationship"/>
    /// into the passthrough dictionary carried by the sync payload.
    /// </summary>
    internal static Dictionary<string, JsonElement>? ParseRelationshipMetadata(string? metadataJson)
    {
        if (string.IsNullOrEmpty(metadataJson)) return null;
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(metadataJson);
            return dict is { Count: > 0 } ? dict : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
