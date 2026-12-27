using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;

namespace Knowz.SelfHosted.Infrastructure.Services;

public interface ILocalSearchService : ISearchService
{
    ISearchService WithScope(LocalSearchScope scope);
}

/// <summary>Per-call restrictions, independent of the lifetime of the registered search service.</summary>
public sealed record LocalSearchScope(Guid[]? VaultIds = null, bool Strict = false, string? Type = null)
{
    public static async Task<IQueryable<Knowledge>> ReadableAsync(SelfHostedDbContext db, CancellationToken ct)
    {
        var query = await PortableProcessingPolicy.AllowedOrdinaryKnowledgeAsync(db, ct);
        if (db.PortableActorId is not Guid actor) return query; // Existing tenant-service API authority.
        var tenant = db.CurrentTenantId;
        return query.Where(k => db.Users.Any(u => u.Id == actor && u.IsActive
                && (db.UserTenantMemberships.Any(m => m.UserId == actor && m.TenantId == tenant && m.IsActive)
                    || u.TenantId == tenant && !db.UserTenantMemberships.Any(m => m.UserId == actor && m.TenantId == tenant)))
            && (!db.UserPermissions.Any(p => p.UserId == actor && p.TenantId == tenant && !p.HasAllVaultsAccess)
                || db.KnowledgeVaults.Any(v => v.KnowledgeId == k.Id && db.UserVaultAccess.Any(a => a.UserId == actor && a.TenantId == tenant && a.VaultId == v.VaultId && a.CanRead))));
    }

    // Query current ordinary attachments directly. Persisted chunks can outlive a detach.
    internal static IQueryable<FileAttachment> TextAttachments(SelfHostedDbContext db) =>
        db.FileAttachments.Where(a => a.TenantId == db.CurrentTenantId && a.KnowledgeId != null &&
            a.CommentId == null && a.FileRecord.TenantId == a.TenantId && a.FileRecord.IsCurrentVersion &&
            a.FileRecord.EncryptedFieldsJson == null && a.FileRecord.ExtractedText != null &&
            !db.ShSealedFiles.Any(s => s.TenantId == a.TenantId && s.Id == a.FileRecordId) &&
            !db.ShPayloadKeyReferences.Any(r => r.TenantId == a.TenantId &&
                r.OwnerKind == "file" && r.OwnerId == a.FileRecordId));

    internal async Task<IQueryable<Knowledge>> CandidatesAsync(SelfHostedDbContext db, Guid? vaultId,
        bool includeDescendants, IEnumerable<string>? tags, bool requireAllTags,
        DateTime? startDate, DateTime? endDate, CancellationToken ct)
    {
        var query = await ReadableAsync(db, ct);
        if (VaultIds is { } allowed)
        {
            query = query.Where(k => db.KnowledgeVaults.Any(kv =>
                kv.KnowledgeId == k.Id && allowed.Contains(kv.VaultId))
                || (!Strict && !db.KnowledgeVaults.Any(kv => kv.KnowledgeId == k.Id)));
        }

        if (vaultId is Guid root)
            query = query.Where(k => db.KnowledgeVaults.Any(kv => kv.KnowledgeId == k.Id &&
                (kv.VaultId == root || includeDescendants && db.VaultAncestors.Any(a =>
                    a.AncestorVaultId == root && a.DescendantVaultId == kv.VaultId))));

        if (!string.IsNullOrWhiteSpace(Type))
        {
            if (!Enum.TryParse<KnowledgeType>(Type, true, out var kind)) return query.Where(_ => false);
            query = query.Where(k => k.Type == kind);
        }
        if (tags?.Distinct().ToArray() is { Length: > 0 } names)
        {
            if (requireAllTags)
            {
                foreach (var name in names)
                    query = query.Where(k => k.Tags.Any(t => t.Name == name));
            }
            else query = query.Where(k => k.Tags.Any(t => names.Contains(t.Name)));
        }
        if (startDate.HasValue) query = query.Where(k => k.CreatedAt >= startDate.Value);
        if (endDate.HasValue) query = query.Where(k => k.CreatedAt <= endDate.Value);
        return query;
    }
}
