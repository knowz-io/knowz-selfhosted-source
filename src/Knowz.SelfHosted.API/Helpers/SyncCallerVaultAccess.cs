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
    private async Task<Guid?> CurrentMemberAsync(HttpContext context, CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context) ||
            VaultEndpoints.GetUserIdFromContext(context) is not { } actor || actor == Guid.Empty ||
            VaultEndpoints.GetTenantIdFromContext(context) != tenant.TenantId)
            return null;
        return await SyncVaultGrants.ActiveMemberAsync(db, tenant.TenantId, actor, ct) ? actor : null;
    }

    public async Task<bool> CanReadTenantAuditAsync(HttpContext context, Guid actor, CancellationToken ct) =>
        AuthorizationHelpers.IsAdminOrAbove(context) && !await SyncVaultGrants.HasForeignPolicyAsync(db, tenant.TenantId, actor, ct) &&
        await access.HasAllVaultsAccessAsync(actor, ct);

    public async Task<List<Guid>?> ReadableVaultsAsync(HttpContext context, CancellationToken ct)
    {
        if (await CurrentMemberAsync(context, ct) is not { } actor) return null;
        return await SyncVaultGrants.ReadableAsync(db, access, tenant.TenantId, actor, ct);
    }

    private Task<bool> AllowsAsync(Guid actor, Guid vault, bool write, bool manage, CancellationToken ct) =>
        SyncVaultGrants.AllowsAsync(db, access, tenant.TenantId, actor, vault, write, manage, ct);

    public async Task<bool> CanRunAsync(HttpContext context, Guid vault, SyncDirection direction, CancellationToken ct) =>
        Enum.IsDefined(direction) && await CurrentMemberAsync(context, ct) is { } actor &&
        await AllowsAsync(actor, vault, direction != SyncDirection.PushOnly, false, ct);

    public async Task<bool> CanManageAsync(HttpContext context, Guid vault, CancellationToken ct) =>
        await CurrentMemberAsync(context, ct) is { } actor && await AllowsAsync(actor, vault, false, true, ct);

    public async Task<bool> CanRunLinkAsync(HttpContext context, Guid linkId, SyncDirection direction, CancellationToken ct, Guid? itemId = null)
    {
        if (!Enum.IsDefined(direction) || await CurrentMemberAsync(context, ct) is not { } actor) return false;
        var vault = await db.VaultSyncLinks.AsNoTracking().Where(l => l.Id == linkId).Select(l => (Guid?)l.LocalVaultId).SingleOrDefaultAsync(ct);
        if (vault == null || !await AllowsAsync(actor, vault.Value, direction != SyncDirection.PushOnly, false, ct)) return false;
        if (itemId == null) return true;
        var memberships = db.KnowledgeVaults.Where(v => v.TenantId == tenant.TenantId && v.KnowledgeId == itemId);
        if (await memberships.AnyAsync(v => v.VaultId == vault, ct)) return true;
        if (direction == SyncDirection.PushOnly) return false;
        if (!await db.KnowledgeItems.IgnoreQueryFilters().AnyAsync(k => k.TenantId == tenant.TenantId && k.Id == itemId, ct)) return true;
        var owners = await memberships.Select(v => v.VaultId).Distinct().ToListAsync(ct);
        if (owners.Count == 0) return false;
        foreach (var owner in owners)
            if (!await AllowsAsync(actor, owner, true, false, ct)) return false;
        return true;
    }
}
