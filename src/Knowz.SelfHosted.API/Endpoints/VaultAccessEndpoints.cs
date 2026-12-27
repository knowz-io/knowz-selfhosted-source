using Knowz.Core.Enums;
using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.API.Endpoints;

public static class VaultAccessEndpoints
{
    public static WebApplication MapVaultAccessEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/admin/users/{userId:guid}/vault-access")
            .WithTags("Vault Access");

        // Get user permissions (HasAllVaultsAccess, CanCreateVaults)
        group.MapGet("/permissions", async (
            Guid userId,
            HttpContext context,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext dbContext) =>
        {
            var (error, _) = await AuthorizeVaultAccessAsync(
                context, dbContext, vaultAccessService, userId, isMutation: false);
            if (error is not null)
                return error;

            var permissions = await vaultAccessService.GetUserPermissionsAsync(userId);
            if (permissions == null)
            {
                var effectiveAllVaults = await vaultAccessService.HasAllVaultsAccessAsync(userId);
                var effectiveCanCreate = await vaultAccessService.CanCreateVaultsAsync(userId);
                return Results.Ok(new UserPermissionsDto(userId, effectiveAllVaults, effectiveCanCreate));
            }
            return Results.Ok(permissions);
        });

        // Set user permissions
        group.MapPut("/permissions", async (
            Guid userId,
            SetPermissionsRequest request,
            HttpContext context,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext dbContext) =>
        {
            var (error, tenantId) = await AuthorizeVaultAccessAsync(
                context, dbContext, vaultAccessService, userId, isMutation: true);
            if (error is not null)
                return error;

            var result = await vaultAccessService.SetUserPermissionsAsync(
                userId, tenantId, request.HasAllVaultsAccess, request.CanCreateVaults);
            return Results.Ok(result);
        });

        // List vault access records for a user
        group.MapGet("/", async (
            Guid userId,
            HttpContext context,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext dbContext) =>
        {
            var (error, tenantId) = await AuthorizeVaultAccessAsync(
                context, dbContext, vaultAccessService, userId, isMutation: false);
            if (error is not null)
                return error;

            var accessList = await vaultAccessService.GetUserVaultAccessAsync(userId, tenantId);
            return Results.Ok(accessList);
        });

        // Grant vault access
        group.MapPost("/", async (
            Guid userId,
            GrantVaultAccessRequest request,
            HttpContext context,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext dbContext) =>
        {
            var (error, tenantId) = await AuthorizeVaultAccessAsync(
                context, dbContext, vaultAccessService, userId, isMutation: true);
            if (error is not null)
                return error;

            var grantedBy = VaultEndpoints.GetUserIdFromContext(context);

            try
            {
                var result = await vaultAccessService.GrantVaultAccessAsync(
                    userId, tenantId, request.VaultId,
                    request.CanRead, request.CanWrite, request.CanDelete, request.CanManage,
                    grantedBy);
                return Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Revoke vault access
        group.MapDelete("/{vaultId:guid}", async (
            Guid userId,
            Guid vaultId,
            HttpContext context,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext dbContext) =>
        {
            var (error, tenantId) = await AuthorizeVaultAccessAsync(
                context, dbContext, vaultAccessService, userId, isMutation: true);
            if (error is not null)
                return error;

            var removed = await vaultAccessService.RevokeVaultAccessAsync(userId, tenantId, vaultId);
            return removed
                ? Results.Ok(new { message = "Access revoked." })
                : Results.NotFound(new { error = "Access record not found." });
        });

        // Batch set vault access (replace all)
        group.MapPost("/batch", async (
            Guid userId,
            BatchVaultAccessRequest request,
            HttpContext context,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext dbContext) =>
        {
            var (error, tenantId) = await AuthorizeVaultAccessAsync(
                context, dbContext, vaultAccessService, userId, isMutation: true);
            if (error is not null)
                return error;

            var grantedBy = VaultEndpoints.GetUserIdFromContext(context);

            try
            {
                await vaultAccessService.BatchSetVaultAccessAsync(
                    userId, tenantId, request.Grants, grantedBy);

                var accessList = await vaultAccessService.GetUserVaultAccessAsync(userId, tenantId);
                return Results.Ok(accessList);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        return app;
    }

    private static async Task<(IResult? Error, Guid TenantId)> AuthorizeVaultAccessAsync(
        HttpContext context,
        SelfHostedDbContext dbContext,
        IVaultAccessService vaultAccessService,
        Guid targetUserId,
        bool isMutation)
    {
        if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
            return (AuthorizationHelpers.Forbidden("Vault access management is not permitted within a vault-sandboxed MCP session."), Guid.Empty);

        if (!AuthorizationHelpers.IsAdminOrAbove(context))
            return (AuthorizationHelpers.Forbidden(), Guid.Empty);

        var isSuperAdmin = AuthorizationHelpers.IsSuperAdmin(context);
        var callerId = AuthorizationHelpers.GetCallerId(context);

        Guid tenantId;
        if (isSuperAdmin)
        {
            tenantId = dbContext.CurrentTenantId;
            if (tenantId == Guid.Empty)
                return (Results.Json(new { error = "Tenant context required." }, statusCode: 400), Guid.Empty);
        }
        else
        {
            var callerTenantId = VaultEndpoints.GetTenantIdFromContext(context);
            if (callerTenantId == null)
                return (Results.Json(new { error = "Tenant context required." }, statusCode: 400), Guid.Empty);
            if (callerTenantId.Value != dbContext.CurrentTenantId)
                return (AuthorizationHelpers.Forbidden("Tenant context mismatch."), Guid.Empty);
            tenantId = callerTenantId.Value;
        }

        // Enforce active tenant
        var tenantActive = await dbContext.Tenants.AsNoTracking()
            .AnyAsync(t => t.Id == tenantId && t.IsActive);
        if (!tenantActive)
            return (AuthorizationHelpers.Forbidden("Tenant is inactive."), Guid.Empty);

        // Non-SuperAdmin callers must have unrestricted all-vaults access in this tenant
        // (prevents vault-restricted Admins from self-escalating or granting vaults they do not control)
        if (!isSuperAdmin)
        {
            if (!callerId.HasValue || !await vaultAccessService.HasAllVaultsAccessAsync(callerId.Value))
                return (AuthorizationHelpers.Forbidden("Vault-restricted administrators cannot manage vault permissions."), Guid.Empty);
        }

        // Validate target user belongs to this tenant via active membership or home tenant
        var targetUser = await dbContext.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == targetUserId);
        if (targetUser is null)
            return (Results.NotFound(new { error = "User not found in this tenant." }), Guid.Empty);

        var targetMembership = await dbContext.UserTenantMemberships.AsNoTracking()
            .FirstOrDefaultAsync(m => m.UserId == targetUserId && m.TenantId == tenantId);

        var userBelongsToTenant = (targetMembership != null && targetMembership.IsActive)
            || (targetMembership == null && targetUser.TenantId == tenantId);
        if (!userBelongsToTenant)
            return (Results.NotFound(new { error = "User not found in this tenant." }), Guid.Empty);

        if (!isSuperAdmin)
        {
            var targetIsSuperAdmin = targetUser.Role == UserRole.SuperAdmin
                || (targetMembership?.Role == UserRole.SuperAdmin)
                || await dbContext.UserTenantMemberships.AsNoTracking()
                    .AnyAsync(m => m.UserId == targetUserId && m.Role == UserRole.SuperAdmin);

            if (targetIsSuperAdmin)
            {
                return isMutation
                    ? (AuthorizationHelpers.Forbidden("Cannot modify vault permissions for a SuperAdmin user."), Guid.Empty)
                    : (Results.NotFound(new { error = "User not found in this tenant." }), Guid.Empty);
            }

            if (isMutation)
            {
                // Block self-escalation / self-mutation for non-SuperAdmin Admins
                if (callerId.HasValue && targetUserId == callerId.Value)
                    return (AuthorizationHelpers.Forbidden("Cannot modify your own vault permissions."), Guid.Empty);

                // Block mutating peer Admin permissions in this tenant
                var targetIsTenantAdmin = (targetMembership != null && AuthorizationHelpers.IsPrivilegedRole(targetMembership.Role))
                    || (targetMembership == null && targetUser.TenantId == tenantId && AuthorizationHelpers.IsPrivilegedRole(targetUser.Role));
                if (targetIsTenantAdmin)
                    return (AuthorizationHelpers.Forbidden("Cannot modify vault permissions for a user with Admin or higher role."), Guid.Empty);
            }
        }

        return (null, tenantId);
    }
}

// Request DTOs
public record SetPermissionsRequest(bool HasAllVaultsAccess, bool CanCreateVaults);
public record GrantVaultAccessRequest(Guid VaultId, bool CanRead = true, bool CanWrite = true, bool CanDelete = false, bool CanManage = false);
public record BatchVaultAccessRequest(List<VaultAccessGrant> Grants);
