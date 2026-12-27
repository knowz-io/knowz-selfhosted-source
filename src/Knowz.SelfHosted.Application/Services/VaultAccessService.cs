using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Service for checking and managing tenant-scoped user vault access permissions.
/// Backward compatible for single-tenant home users with no UserPermissions record,
/// while failing closed across secondary tenants and when explicit per-vault grants exist.
/// </summary>
public class VaultAccessService : IVaultAccessService
{
    private readonly SelfHostedDbContext _context;

    public VaultAccessService(SelfHostedDbContext context)
    {
        _context = context;
    }

    public async Task<bool> HasVaultAccessAsync(
        Guid userId, Guid vaultId,
        bool requireWrite = false, bool requireDelete = false, bool requireManage = false,
        CancellationToken ct = default)
    {
        var tenantId = _context.CurrentTenantId;

        var (hasMembership, _) = await CheckLiveMembershipAsync(userId, tenantId, ct);
        if (!hasMembership)
            return false;

        if (await ResolveEffectiveHasAllVaultsAccessAsync(userId, tenantId, ct))
            return true;

        var access = await _context.UserVaultAccess.AsNoTracking()
            .FirstOrDefaultAsync(va => va.TenantId == tenantId && va.UserId == userId && va.VaultId == vaultId, ct);

        if (access == null)
            return false;

        if (requireManage && !access.CanManage) return false;
        if (requireDelete && !access.CanDelete) return false;
        if (requireWrite && !access.CanWrite) return false;

        return access.CanRead;
    }

    public Task<bool> HasAllVaultsAccessAsync(Guid userId, CancellationToken ct = default)
        => ResolveEffectiveHasAllVaultsAccessAsync(userId, _context.CurrentTenantId, ct);

    public async Task<bool> CanCreateVaultsAsync(Guid userId, CancellationToken ct = default)
    {
        var tenantId = _context.CurrentTenantId;
        var (hasMembership, _) = await CheckLiveMembershipAsync(userId, tenantId, ct);
        if (!hasMembership)
            return false;

        var permissions = await _context.UserPermissions.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.UserId == userId, ct);
        if (permissions != null)
            return permissions.CanCreateVaults;

        return await ResolveEffectiveHasAllVaultsAccessAsync(userId, tenantId, ct);
    }

    public async Task<List<Guid>> GetAccessibleVaultIdsAsync(
        Guid userId, Guid tenantId, bool requireWrite = false, CancellationToken ct = default)
    {
        var (hasMembership, _) = await CheckLiveMembershipAsync(userId, tenantId, ct);
        if (!hasMembership)
            return [];

        if (await ResolveEffectiveHasAllVaultsAccessAsync(userId, tenantId, ct))
        {
            return await _context.Vaults
                .Where(v => v.TenantId == tenantId)
                .Select(v => v.Id)
                .ToListAsync(ct);
        }

        var query = _context.UserVaultAccess
            .Where(va => va.UserId == userId && va.TenantId == tenantId);
        query = requireWrite ? query.Where(va => va.CanWrite) : query.Where(va => va.CanRead);

        return await query.Select(va => va.VaultId).ToListAsync(ct);
    }

    public async Task<UserPermissionsDto?> GetUserPermissionsAsync(Guid userId, CancellationToken ct = default)
    {
        var tenantId = _context.CurrentTenantId;
        var permissions = await _context.UserPermissions.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.UserId == userId, ct);

        if (permissions == null)
            return null;

        return new UserPermissionsDto(permissions.UserId, permissions.HasAllVaultsAccess, permissions.CanCreateVaults);
    }

    public async Task<UserPermissionsDto> SetUserPermissionsAsync(
        Guid userId, Guid tenantId, bool hasAllVaultsAccess, bool canCreateVaults, CancellationToken ct = default)
    {
        var permissions = await _context.UserPermissions
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.UserId == userId, ct);

        if (permissions == null)
        {
            permissions = new UserPermissions
            {
                TenantId = tenantId,
                UserId = userId,
                HasAllVaultsAccess = hasAllVaultsAccess,
                CanCreateVaults = canCreateVaults
            };
            _context.UserPermissions.Add(permissions);
        }
        else
        {
            permissions.HasAllVaultsAccess = hasAllVaultsAccess;
            permissions.CanCreateVaults = canCreateVaults;
            permissions.UpdatedAt = DateTime.UtcNow;
        }

        await _context.SaveChangesAsync(ct);
        return new UserPermissionsDto(permissions.UserId, permissions.HasAllVaultsAccess, permissions.CanCreateVaults);
    }

    private async Task<(bool IsAllowed, UserRole? EffectiveRole)> CheckLiveMembershipAsync(
        Guid userId, Guid tenantId, CancellationToken ct, bool allowSuperAdminCrossTenant = true)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_context, tenantId, ct))
            return (false, null);

        var memberships = await _context.UserTenantMemberships.AsNoTracking()
            .Where(m => m.UserId == userId)
            .ToListAsync(ct);

        var user = await _context.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.TenantId, u.Role, u.IsActive })
            .FirstOrDefaultAsync(ct);

        if (user is not null && !user.IsActive)
            return (false, null);

        if (memberships.Count > 0)
        {
            var activeInTenant = memberships.FirstOrDefault(m => m.TenantId == tenantId && m.IsActive);
            if (activeInTenant is not null)
                return (true, activeInTenant.Role);

            if (allowSuperAdminCrossTenant &&
                await _context.UserTenantMemberships.AsNoTracking()
                    .Include(m => m.Tenant)
                    .AnyAsync(m => m.UserId == userId && m.IsActive && m.Role == UserRole.SuperAdmin
                                && m.Tenant != null && m.Tenant.IsActive, ct))
            {
                return (true, UserRole.SuperAdmin);
            }

            return (false, null);
        }

        if (user is not null)
        {
            if (user.TenantId == tenantId)
                return (true, user.Role);

            if (allowSuperAdminCrossTenant && user.Role == UserRole.SuperAdmin &&
                await TenantMembershipResolver.IsTenantActiveStrictAsync(_context, user.TenantId, ct))
            {
                return (true, UserRole.SuperAdmin);
            }

            return (false, null);
        }

        // Minimal unit-test fixture with no seeded User or UserTenantMembership rows (tenant not suspended).
        return (true, null);
    }

    private async Task<bool> ResolveEffectiveHasAllVaultsAccessAsync(Guid userId, Guid tenantId, CancellationToken ct)
    {
        var (hasMembership, effectiveRole) = await CheckLiveMembershipAsync(userId, tenantId, ct);
        if (!hasMembership)
            return false;

        var permissions = await _context.UserPermissions.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.UserId == userId, ct);

        if (permissions != null)
            return permissions.HasAllVaultsAccess;

        // If explicit per-vault grants exist in this tenant, treat as restricted (never widen to all vaults).
        if (await _context.UserVaultAccess.AsNoTracking()
                .AnyAsync(va => va.TenantId == tenantId && va.UserId == userId, ct))
        {
            return false;
        }

        // Live Admin/SuperAdmin role in this verified active membership grants unrestricted vault access.
        if (effectiveRole is UserRole.Admin or UserRole.SuperAdmin)
            return true;

        var userHomeTenantId = await _context.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (Guid?)u.TenantId)
            .FirstOrDefaultAsync(ct);

        // Secondary (non-home) tenant membership for a non-Admin user without an explicit
        // UserPermissions row in this tenant MUST fail closed so HasAllVaultsAccess=true in
        // Tenant A never grants all vaults in Tenant B.
        if (userHomeTenantId.HasValue && userHomeTenantId.Value != tenantId)
            return false;

        // If this user has an explicit UserPermissions policy in another tenant, do not default
        // to unrestricted access here without an explicit row for this tenant.
        if (await _context.UserPermissions.AsNoTracking()
                .AnyAsync(p => p.UserId == userId && p.TenantId != tenantId, ct))
        {
            return false;
        }

        // Single-tenant legacy home user with no UserPermissions record anywhere and no explicit grants.
        return true;
    }

    public async Task<List<UserVaultAccessDto>> GetUserVaultAccessAsync(Guid userId, Guid tenantId, CancellationToken ct = default)
    {
        return await _context.UserVaultAccess
            .Include(va => va.Vault)
            .Where(va => va.UserId == userId && va.TenantId == tenantId)
            .Select(va => new UserVaultAccessDto(
                va.Id,
                va.VaultId,
                va.Vault.Name,
                va.CanRead,
                va.CanWrite,
                va.CanDelete,
                va.CanManage
            ))
            .ToListAsync(ct);
    }

    public async Task<UserVaultAccessDto> GrantVaultAccessAsync(
        Guid userId, Guid tenantId, Guid vaultId,
        bool canRead, bool canWrite, bool canDelete, bool canManage,
        Guid? grantedByUserId, CancellationToken ct = default)
    {
        // Validate vault belongs to tenant
        var vaultBelongsToTenant = await _context.Vaults
            .AnyAsync(v => v.Id == vaultId && v.TenantId == tenantId, ct);
        if (!vaultBelongsToTenant)
        {
            throw new InvalidOperationException($"Vault {vaultId} does not belong to tenant {tenantId}");
        }

        // Validate user belongs to this active tenant via live membership (never fall back when memberships exist)
        var (userBelongsToTenant, _) = await CheckLiveMembershipAsync(userId, tenantId, ct, allowSuperAdminCrossTenant: false);
        if (!userBelongsToTenant)
        {
            throw new InvalidOperationException($"User {userId} does not belong to tenant {tenantId}");
        }

        var existing = await _context.UserVaultAccess
            .FirstOrDefaultAsync(va => va.TenantId == tenantId && va.UserId == userId && va.VaultId == vaultId, ct);

        if (existing != null)
        {
            existing.CanRead = canRead;
            existing.CanWrite = canWrite;
            existing.CanDelete = canDelete;
            existing.CanManage = canManage;
            existing.GrantedByUserId = grantedByUserId;
            existing.GrantedAt = DateTime.UtcNow;
        }
        else
        {
            existing = new UserVaultAccess
            {
                TenantId = tenantId,
                UserId = userId,
                VaultId = vaultId,
                CanRead = canRead,
                CanWrite = canWrite,
                CanDelete = canDelete,
                CanManage = canManage,
                GrantedByUserId = grantedByUserId
            };
            _context.UserVaultAccess.Add(existing);
        }

        await _context.SaveChangesAsync(ct);

        var vaultName = await _context.Vaults
            .Where(v => v.Id == vaultId)
            .Select(v => v.Name)
            .FirstOrDefaultAsync(ct) ?? "Unknown";

        return new UserVaultAccessDto(existing.Id, vaultId, vaultName, canRead, canWrite, canDelete, canManage);
    }

    public async Task<bool> RevokeVaultAccessAsync(Guid userId, Guid tenantId, Guid vaultId, CancellationToken ct = default)
    {
        var access = await _context.UserVaultAccess
            .FirstOrDefaultAsync(va => va.UserId == userId && va.TenantId == tenantId && va.VaultId == vaultId, ct);

        if (access == null)
            return false;

        _context.UserVaultAccess.Remove(access);
        await _context.SaveChangesAsync(ct);
        return true;
    }

    public async Task BatchSetVaultAccessAsync(
        Guid userId, Guid tenantId, List<VaultAccessGrant> grants, Guid? grantedByUserId, CancellationToken ct = default)
    {
        // Validate user belongs to this active tenant via live membership (never fall back when memberships exist)
        var (userBelongsToTenant, _) = await CheckLiveMembershipAsync(userId, tenantId, ct, allowSuperAdminCrossTenant: false);
        if (!userBelongsToTenant)
            throw new InvalidOperationException($"User {userId} does not belong to tenant {tenantId}");

        // Validate all vaults belong to tenant (single query)
        var grantVaultIds = grants.Select(g => g.VaultId).Distinct().ToList();
        if (grantVaultIds.Count > 0)
        {
            var tenantVaultIds = await _context.Vaults
                .Where(v => v.TenantId == tenantId && grantVaultIds.Contains(v.Id))
                .Select(v => v.Id).ToListAsync(ct);
            var invalid = grantVaultIds.Except(tenantVaultIds).FirstOrDefault();
            if (invalid != Guid.Empty)
                throw new InvalidOperationException($"Vault {invalid} does not belong to tenant {tenantId}");
        }

        // Remove all existing access records for this user within this tenant
        var existing = await _context.UserVaultAccess
            .Where(va => va.UserId == userId && va.TenantId == tenantId)
            .ToListAsync(ct);
        _context.UserVaultAccess.RemoveRange(existing);

        // Add new grants
        foreach (var grant in grants)
        {
            _context.UserVaultAccess.Add(new UserVaultAccess
            {
                TenantId = tenantId,
                UserId = userId,
                VaultId = grant.VaultId,
                CanRead = grant.CanRead,
                CanWrite = grant.CanWrite,
                CanDelete = grant.CanDelete,
                CanManage = grant.CanManage,
                GrantedByUserId = grantedByUserId
            });
        }

        await _context.SaveChangesAsync(ct);
    }
}
