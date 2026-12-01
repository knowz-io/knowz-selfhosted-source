namespace Knowz.SelfHosted.Application.Services;

using System.Security.Cryptography;
using System.Text.Json;
using Knowz.Core.Portability;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;

public partial class VaultSyncOrchestrator
{
    private static string ItemDigest(string? title, string? content, string? summary, string? source) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { title, content, summary, source })));

    private static string ItemDigest(PortableKnowledge item) =>
        ItemDigest(item.Title, item.Content, item.Summary, item.Source);

    private sealed record ItemRevision(string Body, string Graph);

    private static ItemRevision Revision(PortableKnowledge item, IEnumerable<PortableKnowledgeComment> comments)
    {
        var body = ItemDigest(item);
        var graph = JsonSerializer.SerializeToUtf8Bytes(new
        {
            body, item.BriefSummary, item.FilePath, item.Type, item.TopicId,
            tags = item.TagIds.Order(), persons = item.PersonIds.Order(), locations = item.LocationIds.Order(), events = item.EventIds.Order(),
            peopleLinks = item.PersonLinks?.OrderBy(p => p.EntityId), locationLinks = item.LocationLinks?.OrderBy(p => p.EntityId),
            eventLinks = item.EventLinks?.OrderBy(p => p.EntityId), fields = item.ExtensionData?.OrderBy(f => f.Key),
            comments = comments.OrderBy(c => c.Id).Select(c => new { c.Id, c.AuthorName, c.Body, c.ParentCommentId, c.IsAnswer, c.Sentiment, fields = c.ExtensionData?.OrderBy(f => f.Key) })
        });
        return new(body, Convert.ToHexStringLower(SHA256.HashData(graph)));
    }

    private static Dictionary<Guid, ItemRevision> PackageRevisions(PortableExportPackage package)
    {
        var comments = package.Data.Comments.ToLookup(c => c.KnowledgeId);
        return package.Data.KnowledgeItems.ToDictionary(i => i.Id, i => Revision(i, comments[i.Id]));
    }

    private async Task<Dictionary<Guid, ItemRevision>> ReadLocalDigestsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var keys = ids.Distinct().ToArray();
        var rows = await _db.KnowledgeItems.AsNoTracking().AsSplitQuery().Where(k => k.TenantId == _tenantProvider.TenantId && keys.Contains(k.Id))
            .Include(k => k.Tags).Include(k => k.KnowledgePersons).Include(k => k.KnowledgeLocations).Include(k => k.KnowledgeEvents).ToListAsync(ct);
        var comments = (await _db.Comments.AsNoTracking().Where(c => c.TenantId == _tenantProvider.TenantId && keys.Contains(c.KnowledgeId))
            .ToListAsync(ct)).Select(VaultScopedExportService.MapComment).ToLookup(c => c.KnowledgeId);
        return rows.ToDictionary(k => k.Id, k => Revision(VaultScopedExportService.MapKnowledge(k, Guid.Empty), comments[k.Id]));
    }

    private async Task<bool> CanAddMembershipAsync(VaultSyncLink? link, Guid existingItem, Guid vaultId, CancellationToken ct)
    {
        if (link?.PlatformConnectionId == null || !link.SyncEnabled) return false;
        var tenant = _tenantProvider.TenantId;
        var actor = await _db.PlatformConnections.AsNoTracking().Where(c => c.TenantId == tenant && c.Id == link.PlatformConnectionId)
            .Select(c => (Guid?)c.CreatedByUserId).SingleOrDefaultAsync(ct);
        if (!actor.HasValue || !await _db.Users.AnyAsync(u => u.Id == actor && u.IsActive, ct)
            || !await _db.UserTenantMemberships.AnyAsync(m => m.TenantId == tenant && m.UserId == actor && m.IsActive, ct)) return false;
        var vaults = await _db.KnowledgeVaults.Where(v => v.KnowledgeId == existingItem)
            .Select(v => v.VaultId).ToListAsync(ct);
        if (vaults.Count == 0) return false;
        vaults.Add(vaultId);
        var access = new VaultAccessService(_db);
        foreach (var vault in vaults.Distinct())
        {
            if (!await _db.Vaults.AnyAsync(v => v.Id == vault && v.TenantId == tenant, ct)
                || !await SyncVaultGrants.AllowsAsync(_db, access, tenant, actor.Value, vault, true, false, ct)
                || _db.PortableActorId is { } caller && !await SyncVaultGrants.AllowsAsync(_db, access, tenant, caller, vault, true, false, ct)
                || await SelfHostedInlineSyncPolicy.IsProtectedVaultAsync(_db, tenant, vault, ct)) return false;
        }
        return true;
    }

    private static void SelectItems(PortableExportPackage package, List<PortableKnowledge> items)
    {
        var ids = items.Select(i => i.Id).ToHashSet();
        var comments = package.Data.Comments.Where(c => ids.Contains(c.KnowledgeId)).ToList();
        var commentIds = comments.Select(c => c.Id).ToHashSet();
        foreach (var file in package.Data.FileRecords)
            file.Attachments.RemoveAll(a => !(a.KnowledgeId.HasValue && ids.Contains(a.KnowledgeId.Value)
                || a.CommentId.HasValue && commentIds.Contains(a.CommentId.Value)));
        package.Data.FileRecords.RemoveAll(f => f.Attachments.Count == 0);
        package.Data.KnowledgeItems = items;
        package.Data.Comments = comments;
        package.Metadata.TotalKnowledgeItems = items.Count;
        package.Metadata.TotalComments = comments.Count;
        package.Metadata.TotalFileRecords = package.Data.FileRecords.Count;
    }

    private void RememberItem(Dictionary<Guid, VaultSyncItemState> known, VaultSyncLink link,
        Guid remoteId, Guid localId, string remoteDigest, string localDigest)
    {
        if (!known.TryGetValue(remoteId, out var state))
        {
            state = new VaultSyncItemState { VaultSyncLinkId = link.Id, RemoteId = remoteId, LocalId = localId };
            known.Add(remoteId, state);
            _db.VaultSyncItemStates.Add(state);
        }
        state.RemoteDigest = remoteDigest;
        state.LocalDigest = localDigest;
    }

    private static bool IsLastPage(PortableExportPackage package, HashSet<Guid> seen)
    {
        var ids = package.Data.KnowledgeItems.Select(k => k.Id).Concat(
            (package.Tombstones ?? []).Where(t => t.EntityType == "Knowledge").Select(t => t.EntityId)).ToList();
        if (ids.Any(id => !seen.Add(id))) throw new InvalidDataException("The peer repeated an item while paging. Retry the transfer.");
        return ids.Count < 500;
    }

    private async Task<Dictionary<Guid, ItemRevision>> ReadRemoteDigestsAsync(VaultSyncLink link, CancellationToken ct)
    {
        var result = new Dictionary<Guid, ItemRevision>();
        var previousPage = new HashSet<Guid>();
        for (var page = 1; ; page++)
        {
            var data = await _platformClient.ExportDeltaAsync(link, null, page, 500, ct);
            foreach (var (id, revision) in PackageRevisions(data))
                result[id] = revision;
            if (IsLastPage(data, previousPage)) return result;
        }
    }
}
