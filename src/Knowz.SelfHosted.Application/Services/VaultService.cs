using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.Specifications;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Service for vault CRUD and content listing.
/// Uses ISelfHostedRepository for simple vault ops and DbContext for VaultAncestor closure table joins.
/// </summary>
public class VaultService
{
    private readonly ISelfHostedRepository<Vault> _vaultRepo;
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<VaultService> _logger;

    public VaultService(
        ISelfHostedRepository<Vault> vaultRepo,
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        ILogger<VaultService> logger)
    {
        _vaultRepo = vaultRepo;
        _db = db;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    public async Task<bool> VaultExistsAsync(Guid vaultId, CancellationToken ct)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return false;

        return await _db.Vaults.AsNoTracking()
            .AnyAsync(v => v.TenantId == _tenantProvider.TenantId && !v.IsDeleted && v.Id == vaultId, ct);
    }

    public async Task<CreateVaultResult> CreateVaultAsync(
        string name, string? description, string? parentVaultIdStr, string? vaultTypeStr, CancellationToken ct)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            throw new UnauthorizedAccessException("Tenant is inactive.");

        Guid? parentVaultId = null;
        if (!string.IsNullOrWhiteSpace(parentVaultIdStr))
        {
            if (!Guid.TryParse(parentVaultIdStr, out var pvid) || pvid == Guid.Empty)
                throw new ArgumentException("parentVaultId must be a valid GUID.", nameof(parentVaultIdStr));

            if (!await VaultExistsAsync(pvid, ct))
                throw new KeyNotFoundException("Parent vault not found.");

            parentVaultId = pvid;
        }

        var vault = new Vault
        {
            TenantId = _tenantProvider.TenantId,
            Name = name,
            Description = description ?? $"Vault for {name}",
            ParentVaultId = parentVaultId,
            VaultType = Enum.TryParse<VaultType>(vaultTypeStr, true, out var vt) ? vt : null
        };

        _db.Vaults.Add(vault);

        if (vault.ParentVaultId.HasValue)
        {
            var parentAncestors = await _db.VaultAncestors
                .Where(va => va.DescendantVaultId == vault.ParentVaultId.Value)
                .ToListAsync(ct);

            foreach (var ancestor in parentAncestors)
            {
                _db.VaultAncestors.Add(new VaultAncestor
                {
                    AncestorVaultId = ancestor.AncestorVaultId,
                    DescendantVaultId = vault.Id,
                    Depth = ancestor.Depth + 1
                });
            }

            _db.VaultAncestors.Add(new VaultAncestor
            {
                AncestorVaultId = vault.ParentVaultId.Value,
                DescendantVaultId = vault.Id,
                Depth = 1
            });
        }

        await _db.SaveChangesAsync(ct);

        return new CreateVaultResult(vault.Id, vault.Name, true);
    }

    public async Task<VaultResponse?> GetVaultAsync(Guid id, CancellationToken ct)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return null;

        var vault = await _db.Vaults
            .Where(v => v.Id == id)
            .Select(v => new VaultResponse(
                v.Id, v.Name, v.Description,
                v.VaultType != null ? v.VaultType.ToString() : null,
                v.IsDefault,
                v.ParentVaultId,
                v.KnowledgeVaults.Count,
                v.CreatedAt))
            .FirstOrDefaultAsync(ct);

        return vault;
    }

    public async Task<UpdateVaultResult?> UpdateVaultAsync(
        Guid id, string? name, string? description, CancellationToken ct)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return null;

        var vault = await _db.Vaults.FirstOrDefaultAsync(v => v.Id == id, ct);
        if (vault is null)
            return null;

        if (name is not null) vault.Name = name;
        if (description is not null) vault.Description = description;
        vault.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return new UpdateVaultResult(vault.Id, vault.Name, true);
    }

    public async Task<DeleteVaultResult?> DeleteVaultAsync(Guid id, CancellationToken ct)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return null;

        var vault = await _db.Vaults.FirstOrDefaultAsync(v => v.Id == id, ct);
        if (vault is null)
            return null;

        vault.IsDeleted = true;
        vault.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return new DeleteVaultResult(id, true);
    }

    public async Task<VaultListResponse> ListVaultsAsync(bool includeStats, CancellationToken ct)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return new VaultListResponse([]);

        if (includeStats)
        {
            var vaults = await _db.Vaults
                .OrderBy(v => v.Name)
                .Select(v => new VaultResponse(
                    v.Id, v.Name, v.Description,
                    v.VaultType != null ? v.VaultType.ToString() : null,
                    v.IsDefault,
                    v.ParentVaultId,
                    v.KnowledgeVaults.Count,
                    v.CreatedAt))
                .ToListAsync(ct);
            return new VaultListResponse(vaults);
        }
        else
        {
            var vaults = await _db.Vaults
                .OrderBy(v => v.Name)
                .Select(v => new VaultResponse(
                    v.Id, v.Name, v.Description,
                    v.VaultType != null ? v.VaultType.ToString() : null,
                    v.IsDefault,
                    v.ParentVaultId,
                    null,
                    v.CreatedAt))
                .ToListAsync(ct);
            return new VaultListResponse(vaults);
        }
    }

    public async Task<VaultContentsResponse> ListVaultContentsAsync(
        Guid vaultId, bool includeChildVaults, int limit, CancellationToken ct, List<Guid>? accessibleVaultIds = null)
    {
        var tenantId = _tenantProvider.TenantId;
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, tenantId, ct))
            return new VaultContentsResponse(vaultId, new List<KnowledgeListItem>(), 0);
        var vaultIds = new List<Guid> { vaultId };
        if (includeChildVaults)
        {
            var descendants = await _db.VaultAncestors
                .Where(va => va.AncestorVaultId == vaultId)
                .Select(va => va.DescendantVaultId)
                .ToListAsync(ct);
            vaultIds.AddRange(descendants);
        }

        if (accessibleVaultIds != null)
        {
            vaultIds = vaultIds
                .Where(accessibleVaultIds.Contains)
                .Distinct()
                .ToList();
        }
        else
        {
            vaultIds = vaultIds.Distinct().ToList();
        }

        if (!vaultIds.Contains(vaultId))
            return new VaultContentsResponse(vaultId, new List<KnowledgeListItem>(), 0);

        var protectedVaultIds = await SelfHostedInlineSyncPolicy.ProtectedVaultIds(_db, tenantId)
            .Distinct()
            .ToListAsync(ct);
        var protectedVaultSet = protectedVaultIds.ToHashSet();

        if (protectedVaultSet.Contains(vaultId))
            return new VaultContentsResponse(vaultId, new List<KnowledgeListItem>(), 0);

        var nonProtectedVaultIds = vaultIds.Where(v => !protectedVaultSet.Contains(v)).ToList();
        var allowedVaultIds = await _db.Vaults
            .AsNoTracking()
            .Where(v => nonProtectedVaultIds.Contains(v.Id))
            .Select(v => v.Id)
            .ToListAsync(ct);

        if (!allowedVaultIds.Contains(vaultId))
            return new VaultContentsResponse(vaultId, new List<KnowledgeListItem>(), 0);

        var allowedKnowledgeQuery = PortableProcessingPolicy.AllowedKnowledge(_db)
            .AsNoTracking()
            .Where(k => k.TenantId == tenantId
                && k.EncryptedFieldsJson == null
                && !_db.ShPayloadKeyReferences.Any(r =>
                    r.TenantId == tenantId && r.OwnerKind == "knowledge" && r.Role == "body" && r.OwnerId == k.Id)
                && _db.KnowledgeVaults.Any(kv =>
                    kv.TenantId == tenantId && kv.KnowledgeId == k.Id && allowedVaultIds.Contains(kv.VaultId)));

        if (protectedVaultIds.Count > 0)
        {
            allowedKnowledgeQuery = allowedKnowledgeQuery.Where(k =>
                !_db.KnowledgeVaults.Any(kv =>
                    kv.TenantId == tenantId && kv.KnowledgeId == k.Id && protectedVaultIds.Contains(kv.VaultId)));
        }

        var totalItems = await allowedKnowledgeQuery.CountAsync(ct);

        var items = await allowedKnowledgeQuery
            .OrderByDescending(k => k.UpdatedAt)
            .Take(limit)
            .Select(k => new KnowledgeListItem(
                k.Id, k.Title,
                k.Summary ?? (k.Content.Length > 200 ? k.Content.Substring(0, 200) : k.Content),
                k.Type.ToString(),
                k.FilePath, null, null, k.CreatedByUserId, null,
                k.CreatedAt, k.UpdatedAt,
                k.IsIndexed))
            .ToListAsync(ct);

        return new VaultContentsResponse(vaultId, items, totalItems);
    }
}
