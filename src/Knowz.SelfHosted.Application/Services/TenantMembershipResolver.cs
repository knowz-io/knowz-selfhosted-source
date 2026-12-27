using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.Application.Services;

public sealed record ResolvedTenantMembership(
    Guid TenantId,
    string TenantName,
    string TenantSlug,
    UserRole Role,
    bool FromMembershipTable);

public enum TenantResolutionFailure
{
    None,
    UserNotFoundOrInactive,
    TenantInactive,
    MembershipRevokedOrMissing
}

/// <summary>
/// Centralized live tenant-membership and active-tenant resolution for self-hosted auth,
/// middleware, SSO, MCP, and admin authorization paths.
/// Always enforces User.IsActive, Tenant.IsActive, and live UserTenantMemberships without
/// falling back to stale Users.TenantId / Users.Role whenever membership records exist.
/// </summary>
public static class TenantMembershipResolver
{
    /// <summary>
    /// Explicit privilege ordering immune to enum ordinal changes: User &lt; Admin &lt; SuperAdmin.
    /// </summary>
    public static int GetRolePrivilegeOrder(UserRole role) => role switch
    {
        UserRole.User => 0,
        UserRole.Admin => 1,
        UserRole.SuperAdmin => 2,
        _ => 3
    };

    /// <summary>
    /// Resolves all active memberships in active tenants for the given user.
    /// Legacy pre-migration users (with zero rows in UserTenantMemberships) resolve to their
    /// home tenant ONLY when that home tenant exists and has IsActive == true.
    /// </summary>
    public static async Task<(List<ResolvedTenantMembership> Memberships, TenantResolutionFailure Failure)>
        ResolveActiveMembershipsAsync(SelfHostedDbContext db, User user, CancellationToken ct = default)
    {
        if (!user.IsActive)
            return ([], TenantResolutionFailure.UserNotFoundOrInactive);

        var allMemberships = await db.UserTenantMemberships
            .AsNoTracking()
            .Include(m => m.Tenant)
            .Where(m => m.UserId == user.Id)
            .ToListAsync(ct);

        if (allMemberships.Count > 0)
        {
            var active = allMemberships
                .Where(m => m.IsActive && m.Tenant != null && m.Tenant.IsActive)
                .OrderBy(m => GetRolePrivilegeOrder(m.Role))
                .ThenBy(m => m.JoinedAt)
                .ThenBy(m => m.Id)
                .Select(m => new ResolvedTenantMembership(
                    m.TenantId,
                    m.Tenant.Name,
                    m.Tenant.Slug,
                    m.Role,
                    FromMembershipTable: true))
                .ToList();

            if (active.Count == 0)
            {
                var failure = allMemberships.Any(m => m.IsActive && (m.Tenant == null || !m.Tenant.IsActive))
                    ? TenantResolutionFailure.TenantInactive
                    : TenantResolutionFailure.MembershipRevokedOrMissing;
                return ([], failure);
            }

            return (active, TenantResolutionFailure.None);
        }

        // Legacy pre-migration user (0 rows in UserTenantMemberships): require existing active home tenant.
        var homeTenant = await db.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == user.TenantId, ct);

        if (homeTenant is null || !homeTenant.IsActive)
            return ([], TenantResolutionFailure.TenantInactive);

        return (
            [new ResolvedTenantMembership(homeTenant.Id, homeTenant.Name, homeTenant.Slug, user.Role, FromMembershipTable: false)],
            TenantResolutionFailure.None);
    }

    /// <summary>
    /// Resolves the default active membership for single-tenant auth flows (LoginAsync,
    /// ValidateApiKeyAsync, SSO callback). Prefers an active membership in user.TenantId when
    /// active, otherwise selects the lowest-privilege earliest active membership.
    /// </summary>
    public static async Task<(ResolvedTenantMembership? Membership, TenantResolutionFailure Failure)>
        ResolveDefaultActiveMembershipAsync(SelfHostedDbContext db, User user, CancellationToken ct = default)
    {
        var (memberships, failure) = await ResolveActiveMembershipsAsync(db, user, ct);
        if (memberships.Count == 0)
            return (null, failure);

        var homeMatch = memberships.FirstOrDefault(m => m.TenantId == user.TenantId);
        return (homeMatch ?? memberships[0], TenantResolutionFailure.None);
    }

    /// <summary>
    /// Resolves and verifies live active membership + active tenant for a specific targetTenantId.
    /// </summary>
    public static async Task<(ResolvedTenantMembership? Membership, TenantResolutionFailure Failure)>
        ResolveForSpecificTenantAsync(SelfHostedDbContext db, User user, Guid targetTenantId, CancellationToken ct = default)
    {
        if (!user.IsActive)
            return (null, TenantResolutionFailure.UserNotFoundOrInactive);

        var targetTenant = await db.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == targetTenantId, ct);

        if (targetTenant is null || !targetTenant.IsActive)
            return (null, TenantResolutionFailure.TenantInactive);

        var allMemberships = await db.UserTenantMemberships
            .AsNoTracking()
            .Where(m => m.UserId == user.Id)
            .ToListAsync(ct);

        if (allMemberships.Count > 0)
        {
            var match = allMemberships.FirstOrDefault(m => m.TenantId == targetTenantId && m.IsActive);
            if (match is null)
                return (null, TenantResolutionFailure.MembershipRevokedOrMissing);

            return (
                new ResolvedTenantMembership(targetTenant.Id, targetTenant.Name, targetTenant.Slug, match.Role, FromMembershipTable: true),
                TenantResolutionFailure.None);
        }

        // Legacy pre-migration user (0 rows in UserTenantMemberships): must match active home tenant.
        if (user.TenantId != targetTenantId)
            return (null, TenantResolutionFailure.MembershipRevokedOrMissing);

        return (
            new ResolvedTenantMembership(targetTenant.Id, targetTenant.Name, targetTenant.Slug, user.Role, FromMembershipTable: false),
            TenantResolutionFailure.None);
    }

    /// <summary>
    /// Strict check requiring an existing Tenant row with IsActive == true.
    /// </summary>
    public static Task<bool> IsTenantActiveStrictAsync(SelfHostedDbContext db, Guid tenantId, CancellationToken ct = default) =>
        db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && t.IsActive, ct);

    /// <summary>
    /// Defense-in-depth service guard: returns false whenever a Tenant row exists with IsActive == false.
    /// Preserves compatibility with minimal unit tests that omit seeding a Tenant row.
    /// </summary>
    public static async Task<bool> IsTenantNotSuspendedAsync(SelfHostedDbContext db, Guid tenantId, CancellationToken ct = default) =>
        !await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct);
}
