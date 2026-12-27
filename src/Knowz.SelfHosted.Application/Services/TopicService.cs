using Knowz.Core.Entities;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.Specifications;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Service for topic listing and details.
/// Uses ISelfHostedRepository for spec-based queries and DbContext for projection queries.
/// </summary>
public class TopicService
{
    private readonly ISelfHostedRepository<Topic> _topicRepo;
    private readonly SelfHostedDbContext _db;
    private readonly ILogger<TopicService> _logger;

    public TopicService(
        ISelfHostedRepository<Topic> topicRepo,
        SelfHostedDbContext db,
        ILogger<TopicService> logger)
    {
        _topicRepo = topicRepo;
        _db = db;
        _logger = logger;
    }

    public async Task<TopicListResponse> ListTopicsAsync(
        int limit,
        CancellationToken ct,
        Guid? vaultId = null,
        List<Guid>? accessibleVaultIds = null)
    {
        var tenantId = _db.CurrentTenantId;
        var protectedSet = await SelfHostedInlineSyncPolicy.GetProtectedVaultIdsAsync(_db, tenantId, ct);
        var ordinaryKnowledge = KnowledgeService.OrdinaryKnowledge(_db, protectedSet);

        var scopedVaultIds = ResolveScopedVaultIds(vaultId, accessibleVaultIds);
        if (scopedVaultIds is null)
        {
            var topics = await _db.Topics
                .Where(t => t.TenantId == tenantId
                    && !t.IsDeleted
                    && (ordinaryKnowledge.Any(k => k.TopicId == t.Id)
                        || !_db.KnowledgeItems.Any(k => k.TenantId == tenantId && !k.IsDeleted && k.TopicId == t.Id)))
                .OrderBy(t => t.Name)
                .Take(limit)
                .Select(t => new TopicListItem(
                    t.Id, t.Name, t.Description,
                    ordinaryKnowledge.Count(k => k.TopicId == t.Id)))
                .ToListAsync(ct);

            return new TopicListResponse(topics, topics.Count);
        }

        if (scopedVaultIds.Count == 0)
            return new TopicListResponse(new List<TopicListItem>(), 0);

        var ordinaryScopedVaultIds = scopedVaultIds.Where(v => !protectedSet.Contains(v)).ToList();
        if (ordinaryScopedVaultIds.Count == 0)
            return new TopicListResponse(new List<TopicListItem>(), 0);

        var scopedKnowledgeIds = await _db.KnowledgeVaults
            .Where(kv => kv.TenantId == tenantId && ordinaryScopedVaultIds.Contains(kv.VaultId))
            .Join(ordinaryKnowledge, kv => kv.KnowledgeId, k => k.Id, (kv, k) => k.Id)
            .Distinct()
            .ToListAsync(ct);

        if (scopedKnowledgeIds.Count == 0)
            return new TopicListResponse(new List<TopicListItem>(), 0);

        var topicCounts = await ordinaryKnowledge
            .Where(k => k.TopicId.HasValue && scopedKnowledgeIds.Contains(k.Id))
            .GroupBy(k => k.TopicId!.Value)
            .Select(g => new { TopicId = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        if (topicCounts.Count == 0)
            return new TopicListResponse(new List<TopicListItem>(), 0);

        var countMap = topicCounts.ToDictionary(x => x.TopicId, x => x.Count);
        var matchingTopicIds = countMap.Keys.ToList();

        var scopedTopics = await _db.Topics
            .Where(t => t.TenantId == tenantId && !t.IsDeleted && matchingTopicIds.Contains(t.Id))
            .OrderBy(t => t.Name)
            .Take(limit)
            .Select(t => new { t.Id, t.Name, t.Description })
            .ToListAsync(ct);

        var items = scopedTopics
            .Select(t => new TopicListItem(t.Id, t.Name, t.Description, countMap[t.Id]))
            .ToList();

        return new TopicListResponse(items, items.Count);
    }

    public async Task<TopicDetailResponse?> GetTopicDetailsAsync(
        Guid id,
        CancellationToken ct,
        Guid? vaultId = null,
        List<Guid>? accessibleVaultIds = null)
    {
        var scopedVaultIds = ResolveScopedVaultIds(vaultId, accessibleVaultIds);
        if (scopedVaultIds is not null && scopedVaultIds.Count == 0)
            return null;

        var topic = await _topicRepo.FirstOrDefaultAsync(new TopicByIdWithKnowledgeSpec(id), ct);

        if (topic == null)
            return null;

        var tenantId = _db.CurrentTenantId;
        var protectedSet = await SelfHostedInlineSyncPolicy.GetProtectedVaultIdsAsync(_db, tenantId, ct);

        List<Guid>? ordinaryScopedVaultIds = scopedVaultIds?.Where(v => !protectedSet.Contains(v)).ToList();
        if (ordinaryScopedVaultIds is not null && ordinaryScopedVaultIds.Count == 0)
            return null;

        var itemIds = topic.KnowledgeItems.Select(k => k.Id).ToList();
        var ordinaryItemIds = itemIds.Count == 0
            ? new HashSet<Guid>()
            : (await KnowledgeService.OrdinaryKnowledge(_db, protectedSet)
                .Where(k => itemIds.Contains(k.Id))
                .Select(k => k.Id)
                .ToListAsync(ct))
                .ToHashSet();

        var vaultLinkQuery = _db.KnowledgeVaults
            .Where(kv => kv.TenantId == tenantId && ordinaryItemIds.Contains(kv.KnowledgeId));
        if (protectedSet.Count > 0)
            vaultLinkQuery = vaultLinkQuery.Where(kv => !protectedSet.Contains(kv.VaultId));

        if (ordinaryScopedVaultIds is not null)
            vaultLinkQuery = vaultLinkQuery.Where(kv => ordinaryScopedVaultIds.Contains(kv.VaultId));

        var vaultLinks = ordinaryItemIds.Count == 0
            ? new Dictionary<Guid, (Guid VaultId, string VaultName)>()
            : (await vaultLinkQuery
                .Join(_db.Vaults, kv => kv.VaultId, v => v.Id, (kv, v) => new { kv.KnowledgeId, kv.VaultId, VaultName = v.Name, kv.IsPrimary })
                .ToListAsync(ct))
                .GroupBy(x => x.KnowledgeId)
                .ToDictionary(
                    g => g.Key,
                    g =>
                    {
                        var primary = g.OrderByDescending(x => x.IsPrimary).First();
                        return (primary.VaultId, primary.VaultName);
                    });

        IEnumerable<Knowledge> visibleItems = topic.KnowledgeItems
            .Where(k => ordinaryItemIds.Contains(k.Id));
        if (ordinaryScopedVaultIds is not null)
        {
            visibleItems = visibleItems.Where(k => vaultLinks.ContainsKey(k.Id));
        }

        var visibleList = visibleItems.ToList();
        if ((ordinaryScopedVaultIds is not null && visibleList.Count == 0)
            || (topic.KnowledgeItems.Count > 0 && visibleList.Count == 0))
        {
            return null;
        }

        var knowledgeItems = visibleList
            .OrderByDescending(k => k.UpdatedAt)
            .Take(50)
            .Select(k =>
            {
                var hasVault = vaultLinks.TryGetValue(k.Id, out var vaultInfo);
                return new KnowledgeListItem(
                    k.Id, k.Title,
                    SearchFacade.Truncate(k.Summary ?? k.Content, 200) ?? string.Empty,
                    k.Type.ToString(),
                    k.FilePath,
                    hasVault ? vaultInfo.VaultId : null,
                    hasVault ? vaultInfo.VaultName : null,
                    k.CreatedByUserId, null,
                    k.CreatedAt, k.UpdatedAt,
                    k.IsIndexed);
            })
            .ToList();

        return new TopicDetailResponse(topic.Id, topic.Name, topic.Description, knowledgeItems);
    }

    private static List<Guid>? ResolveScopedVaultIds(Guid? vaultId, List<Guid>? accessibleVaultIds)
    {
        if (vaultId.HasValue)
        {
            if (accessibleVaultIds is not null && !accessibleVaultIds.Contains(vaultId.Value))
                return new List<Guid>();
            return new List<Guid> { vaultId.Value };
        }

        return accessibleVaultIds;
    }
}
