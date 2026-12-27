using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.Core.Portability;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.Infrastructure.Services;

/// <summary>Live typed protection state overrides queued work, stale chunks and external indexes.</summary>
public static class PortableProcessingPolicy
{
    public const string BlockedMessage = "Knowledge is protected or unavailable for server AI and search in the current scope.";
    public static IQueryable<Knowledge> AllowedKnowledge(SelfHostedDbContext db) => db.KnowledgeItems
        .Where(k => k.PortableRecoveryState == null
            && k.EncryptedFieldsJson == null
            && !db.ShSealedKnowledge.Any(s => s.TenantId == k.TenantId && s.KnowledgeId == k.Id)
            && !db.ShPayloadKeyReferences.Any(r =>
                r.TenantId == k.TenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && r.Role == "body" && r.OwnerId == k.Id)
            && !db.Tenants.Any(t => t.Id == k.TenantId && !t.IsActive));

    /// <summary>
    /// Vaults with active or historical cryptographic custody in <paramref name="tenantId"/>.
    /// Mirrors <c>SelfHostedInlineSyncPolicy.ProtectedVaultIds</c> within the Infrastructure layer
    /// and explicitly binds <c>TenantId</c> on every set after <c>IgnoreQueryFilters()</c>.
    /// </summary>
    public static IQueryable<Guid> ProtectedVaultIds(SelfHostedDbContext db, Guid tenantId)
    {
        var placements = db.KnowledgeVaults.IgnoreQueryFilters().Where(p => p.TenantId == tenantId);
        var sealedOwners = db.ShSealedKnowledge.IgnoreQueryFilters().Where(k => k.TenantId == tenantId).Select(k => k.KnowledgeId);
        var recovering = db.KnowledgeItems.IgnoreQueryFilters().Where(k => k.TenantId == tenantId && k.PortableRecoveryState != null).Select(k => k.Id);
        var files = db.ShSealedFiles.IgnoreQueryFilters().Where(f => f.TenantId == tenantId);
        var contexts = db.ShVaultCryptoContextLinks.IgnoreQueryFilters().Where(l => l.TenantId == tenantId).Select(l => l.DestinationVaultId);
        return contexts.Concat(files.Where(f => f.VaultId.HasValue).Select(f => f.VaultId!.Value))
            .Concat(placements.Where(p => sealedOwners.Contains(p.KnowledgeId) || recovering.Contains(p.KnowledgeId) ||
                files.Any(f => f.KnowledgeId == p.KnowledgeId)).Select(p => p.VaultId));
    }

    /// <summary>
    /// Returns <see cref="AllowedKnowledge"/> further narrowed to exclude any item linked to a vault
    /// in <see cref="ProtectedVaultIds"/>. Pre-materializes protected vault IDs in a separate query so
    /// EF Core 10 never propagates nested <c>IgnoreQueryFilters()</c> onto the outer query tree.
    /// </summary>
    public static async Task<IQueryable<Knowledge>> AllowedOrdinaryKnowledgeAsync(SelfHostedDbContext db, CancellationToken ct)
    {
        var tenantId = db.CurrentTenantId;
        var protectedVaultIds = await ProtectedVaultIds(db, tenantId)
            .Distinct()
            .ToListAsync(ct);

        var query = AllowedKnowledge(db);
        if (protectedVaultIds.Count > 0)
        {
            query = query.Where(k => !db.KnowledgeVaults.Any(kv =>
                kv.KnowledgeId == k.Id && protectedVaultIds.Contains(kv.VaultId)));
        }

        return query;
    }

    public static async Task<bool> CanProcessAsync(SelfHostedDbContext db, Guid id, Guid tenantId, CancellationToken ct)
    {
        var allowed = await AllowedKnowledge(db)
            .AsNoTracking()
            .AnyAsync(k => k.Id == id && k.TenantId == tenantId && !k.IsDeleted, ct);
        if (!allowed) return false;

        var protectedVaults = await ProtectedVaultIds(db, tenantId)
            .Distinct()
            .ToListAsync(ct);
        if (protectedVaults.Count == 0) return true;

        var inProtectedVault = await db.KnowledgeVaults
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(kv => kv.TenantId == tenantId && kv.KnowledgeId == id && protectedVaults.Contains(kv.VaultId), ct);
        return !inProtectedVault;
    }

    public static async Task<bool> IsProtectedAsync(SelfHostedDbContext db, Guid id, CancellationToken ct)
    {
        var tenantId = db.CurrentTenantId;
        var directlyProtected = await db.KnowledgeItems.IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(k => k.TenantId == tenantId && k.Id == id && !k.IsDeleted
                && (k.PortableRecoveryState != null
                    || k.EncryptedFieldsJson != null
                    || db.ShSealedKnowledge.IgnoreQueryFilters().Any(s => s.TenantId == tenantId && s.KnowledgeId == k.Id)
                    || db.ShPayloadKeyReferences.IgnoreQueryFilters().Any(r =>
                        r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && r.Role == "body" && r.OwnerId == k.Id)), ct);
        if (directlyProtected) return true;

        var protectedVaults = await ProtectedVaultIds(db, tenantId)
            .Distinct()
            .ToListAsync(ct);
        if (protectedVaults.Count == 0) return false;

        return await db.KnowledgeVaults.IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(kv => kv.TenantId == tenantId && kv.KnowledgeId == id && protectedVaults.Contains(kv.VaultId), ct);
    }

    public static string PublicFileName(string name, string? encryptedFields)
    {
        if (encryptedFields == null) return name;
        try
        {
            using var json = StrictJson.Parse(encryptedFields, 1024 * 1024);
            return json.RootElement.TryGetProperty("fields", out var fields) && fields.ValueKind == System.Text.Json.JsonValueKind.Object
                && !fields.TryGetProperty("fileName", out _) ? name : "encrypted-file";
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or ArgumentException)
        { return "encrypted-file"; }
    }

    public static async Task DiscardStaleIndexAsync(SelfHostedDbContext db, Guid id, ISearchService search, CancellationToken ct)
    {
        var chunks = await db.ContentChunks.IgnoreQueryFilters().Where(c => c.TenantId == db.CurrentTenantId && c.KnowledgeId == id).ToListAsync(ct);
        db.ContentChunks.RemoveRange(chunks); await db.SaveChangesAsync(ct);
        // Delete IDs/chunk positions only; no protected content is sent to the external provider.
        await search.DeleteDocumentWithChunksAsync(id, chunks.Select(c => c.Position), ct);
    }
}

internal sealed class ProtectedKnowledgeProcessingException() : InvalidOperationException(PortableProcessingPolicy.BlockedMessage);
