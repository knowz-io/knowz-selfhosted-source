namespace Knowz.SelfHosted.Application.Services;

using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

/// <summary>Resolve grants for the actual linked tenant, including secondary memberships.</summary>
public static class SyncVaultGrants
{
    public static Task<bool> ActiveMemberAsync(SelfHostedDbContext db, Guid tenant, Guid actor, CancellationToken ct) =>
        db.UserTenantMemberships.AsNoTracking().AnyAsync(m => m.TenantId == tenant && m.UserId == actor &&
            m.IsActive && db.Users.Any(u => u.Id == actor && u.IsActive) && db.Tenants.Any(t => t.Id == tenant && t.IsActive), ct);

    public static async Task RequireCallerAsync(SelfHostedDbContext db, Guid tenant, Guid vault, bool write, CancellationToken ct)
    {
        // Non-HTTP maintenance has its own authority. HTTP sync always binds an authenticated subject.
        if (db.PortableActorId is { } actor && (!await ActiveMemberAsync(db, tenant, actor, ct) ||
            !await AllowsAsync(db, new VaultAccessService(db), tenant, actor, vault, write, false, ct)))
            throw new UnauthorizedAccessException("Access to the linked vault is no longer available.");
    }

    public static Task<bool> HasForeignPolicyAsync(SelfHostedDbContext db, Guid tenant, Guid actor, CancellationToken ct) =>
        db.UserPermissions.AsNoTracking().AnyAsync(p => p.UserId == actor && p.TenantId != tenant, ct);

    public static async Task<bool> AllowsAsync(SelfHostedDbContext db, IVaultAccessService access, Guid tenant, Guid actor,
        Guid vault, bool write, bool manage, CancellationToken ct)
    {
        if (!await db.Vaults.AsNoTracking().AnyAsync(v => v.Id == vault && v.TenantId == tenant, ct)) return false;
        if (await HasForeignPolicyAsync(db, tenant, actor, ct))
            return await db.UserVaultAccess.AsNoTracking().AnyAsync(a => a.TenantId == tenant && a.UserId == actor && a.VaultId == vault &&
                a.CanRead && (!write || a.CanWrite) && (!manage || a.CanManage), ct);
        return await access.HasVaultAccessAsync(actor, vault, requireWrite: write, requireManage: manage, ct: ct);
    }

    public static async Task<List<Guid>> ReadableAsync(SelfHostedDbContext db, IVaultAccessService access, Guid tenant, Guid actor, CancellationToken ct)
    {
        var ids = await HasForeignPolicyAsync(db, tenant, actor, ct)
            ? await db.UserVaultAccess.AsNoTracking().Where(a => a.TenantId == tenant && a.UserId == actor && a.CanRead).Select(a => a.VaultId).ToListAsync(ct)
            : await access.GetAccessibleVaultIdsAsync(actor, tenant, ct: ct);
        return await db.Vaults.AsNoTracking().Where(v => v.TenantId == tenant && ids.Contains(v.Id)).Select(v => v.Id).ToListAsync(ct);
    }
}
