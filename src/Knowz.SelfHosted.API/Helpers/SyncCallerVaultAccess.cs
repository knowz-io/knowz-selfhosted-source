namespace Knowz.SelfHosted.API.Helpers;

using Knowz.Core.Interfaces;
using Knowz.SelfHosted.API.Endpoints;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed class SyncCallerVaultAccess(SelfHostedDbContext db, ITenantProvider tenant, IVaultAccessService access)
{
    private static Guid? GetSandboxVaultId(HttpContext context) =>
        context.RequestServices is not null ? VaultEndpoints.GetSandboxVaultId(context) : null;

    private async Task<Guid?> CurrentMemberAsync(HttpContext context, CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context) ||
            VaultEndpoints.GetUserIdFromContext(context) is not { } actor || actor == Guid.Empty ||
            VaultEndpoints.GetTenantIdFromContext(context) != tenant.TenantId)
            return null;
        if (!await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenant.TenantId && t.IsActive, ct))
            return null;
        return await SyncVaultGrants.ActiveMemberAsync(db, tenant.TenantId, actor, ct) ? actor : null;
    }

    public async Task<bool> CanReadTenantAuditAsync(HttpContext context, Guid actor, CancellationToken ct) =>
        !GetSandboxVaultId(context).HasValue &&
        AuthorizationHelpers.IsAdminOrAbove(context) &&
        await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenant.TenantId && t.IsActive, ct) &&
        !await SyncVaultGrants.HasForeignPolicyAsync(db, tenant.TenantId, actor, ct) &&
        await access.HasAllVaultsAccessAsync(actor, ct);

    public async Task<List<Guid>?> ReadableVaultsAsync(HttpContext context, CancellationToken ct)
    {
        if (await CurrentMemberAsync(context, ct) is not { } actor) return null;
        var readable = await SyncVaultGrants.ReadableAsync(db, access, tenant.TenantId, actor, ct);
        if (GetSandboxVaultId(context) is { } sandboxVaultId)
            return readable.Contains(sandboxVaultId) ? [sandboxVaultId] : [];
        return readable;
    }

    private Task<bool> AllowsAsync(HttpContext context, Guid actor, Guid vault, bool write, bool manage, CancellationToken ct)
    {
        if (GetSandboxVaultId(context) is { } sandboxVaultId && vault != sandboxVaultId)
            return Task.FromResult(false);
        return SyncVaultGrants.AllowsAsync(db, access, tenant.TenantId, actor, vault, write, manage, ct);
    }

    public async Task<bool> CanRunAsync(HttpContext context, Guid vault, SyncDirection direction, CancellationToken ct) =>
        Enum.IsDefined(direction) && await CurrentMemberAsync(context, ct) is { } actor &&
        await AllowsAsync(context, actor, vault, direction != SyncDirection.PushOnly, false, ct);

    public async Task<bool> CanManageAsync(HttpContext context, Guid vault, CancellationToken ct) =>
        await CurrentMemberAsync(context, ct) is { } actor && await AllowsAsync(context, actor, vault, false, true, ct);

    public async Task<bool> CanRunLinkAsync(HttpContext context, Guid linkId, SyncDirection direction, CancellationToken ct, Guid? itemId = null)
    {
        if (!Enum.IsDefined(direction) || await CurrentMemberAsync(context, ct) is not { } actor) return false;
        var vault = await db.VaultSyncLinks.AsNoTracking().Where(l => l.Id == linkId).Select(l => (Guid?)l.LocalVaultId).SingleOrDefaultAsync(ct);
        if (vault == null || !await AllowsAsync(context, actor, vault.Value, direction != SyncDirection.PushOnly, false, ct)) return false;
        if (itemId == null) return true;
        var memberships = db.KnowledgeVaults.Where(v => v.TenantId == tenant.TenantId && v.KnowledgeId == itemId);
        if (await memberships.AnyAsync(v => v.VaultId == vault, ct))
        {
            if (direction == SyncDirection.PushOnly) return true;
            var coOwners = await memberships.Select(v => v.VaultId).Distinct().ToListAsync(ct);
            foreach (var owner in coOwners)
                if (!await AllowsAsync(context, actor, owner, true, false, ct)) return false;
            return true;
        }
        if (direction == SyncDirection.PushOnly) return false;
        if (!await db.KnowledgeItems.IgnoreQueryFilters().AnyAsync(k => k.TenantId == tenant.TenantId && k.Id == itemId, ct)) return true;
        var owners = await memberships.Select(v => v.VaultId).Distinct().ToListAsync(ct);
        if (owners.Count == 0) return false;
        foreach (var owner in owners)
            if (!await AllowsAsync(context, actor, owner, true, false, ct)) return false;
        return true;
    }
}
