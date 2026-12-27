using Knowz.Core.Portability;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.Application.Services;

public static class SelfHostedInlineSyncPolicy
{
    public const string Message = "Protected vault graphs require a registered complete archive transfer (archive-peer-required). Use the saved connection archive-peer registration and transfer actions.";
    public static bool HasProtectedGraph(PortableExportPackage p) => p.SchemaVersion is EncryptedGraphProfile.SchemaVersion or EncryptedPortabilityProfile.SchemaVersion
        || p.CryptoContexts is { Count: > 0 } || p.CryptoKeyCatalog is { Count: > 0 } || p.PayloadKeyReferences is { Count: > 0 }
        || p.SealedItems is { Count: > 0 } || p.SealedComments is { Count: > 0 } || p.SealedFiles is { Count: > 0 } || p.SealedVersions is { Count: > 0 }
        || p.SealedAttachments is { Count: > 0 } || p.DependencyBoundItems is { Count: > 0 } || p.SuspendedReleasePolicies is { Count: > 0 }
        || p.Data.FileRecords.Any(f => f.EncryptedFieldsJson != null);
    public static Task<bool> IsProtectedVaultAsync(SelfHostedDbContext db, Guid tenant, Guid vault, CancellationToken ct) =>
        ProtectedVaultIds(db, tenant).ContainsAsync(vault, ct);

    /// <summary>
    /// Pre-materializes protected vault IDs in a standalone top-level query so EF Core 10
    /// never propagates nested <c>IgnoreQueryFilters()</c> onto composed outer query trees.
    /// </summary>
    public static async Task<HashSet<Guid>> GetProtectedVaultIdsAsync(
        SelfHostedDbContext db, Guid tenant, CancellationToken ct = default)
    {
        var ids = await ProtectedVaultIds(db, tenant)
            .Distinct()
            .ToListAsync(ct);
        return ids.ToHashSet();
    }

    public static IQueryable<Guid> ProtectedVaultIds(SelfHostedDbContext db, Guid tenant)
    {
        // Historical custody remains authoritative after a logical deletion. Every source
        // explicitly requires the current tenant before contributing a vault or document id.
        var placements = db.KnowledgeVaults.IgnoreQueryFilters().Where(p => p.TenantId == tenant);
        var sealedOwners = db.ShSealedKnowledge.IgnoreQueryFilters().Where(k => k.TenantId == tenant).Select(k => k.KnowledgeId);
        var recovering = db.KnowledgeItems.IgnoreQueryFilters().Where(k => k.TenantId == tenant && k.PortableRecoveryState != null).Select(k => k.Id);
        var files = db.ShSealedFiles.IgnoreQueryFilters().Where(f => f.TenantId == tenant);
        var contexts = db.ShVaultCryptoContextLinks.IgnoreQueryFilters().Where(l => l.TenantId == tenant).Select(l => l.DestinationVaultId);
        return contexts.Concat(files.Where(f => f.VaultId.HasValue).Select(f => f.VaultId!.Value))
            .Concat(placements.Where(p => sealedOwners.Contains(p.KnowledgeId) || recovering.Contains(p.KnowledgeId) ||
                files.Any(f => f.KnowledgeId == p.KnowledgeId)).Select(p => p.VaultId));
    }
}
