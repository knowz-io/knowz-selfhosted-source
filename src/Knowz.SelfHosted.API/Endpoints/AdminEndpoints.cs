using Knowz.Core.Enums;
using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Models;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.API.Endpoints;

public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/admin").WithTags("Administration");

        // --- Tenant endpoints (SuperAdmin only, never allowed under MCP sandbox) ---

        group.MapGet("/tenants", async (HttpContext context, ITenantManagementService svc, SelfHostedDbContext db) =>
        {
            var error = await AuthorizeSuperAdminCallerAsync(context, db);
            if (error is not null)
                return error;
            return Results.Ok(await svc.ListTenantsAsync());
        }).Produces<List<TenantDto>>().Produces(403);

        group.MapGet("/tenants/{id:guid}", async (HttpContext context, ITenantManagementService svc, SelfHostedDbContext db, Guid id) =>
        {
            var error = await AuthorizeSuperAdminCallerAsync(context, db);
            if (error is not null)
                return error;
            var result = await svc.GetTenantAsync(id);
            return result is null
                ? Results.NotFound(new { error = "Tenant not found." })
                : Results.Ok(result);
        }).Produces<TenantDto>().Produces(403).Produces(404);

        group.MapPost("/tenants", async (HttpContext context, ITenantManagementService svc, SelfHostedDbContext db, CreateTenantRequest request) =>
        {
            var error = await AuthorizeSuperAdminCallerAsync(context, db);
            if (error is not null)
                return error;

            if (string.IsNullOrWhiteSpace(request.Name))
                return Results.BadRequest(new { error = "Name is required." });
            if (string.IsNullOrWhiteSpace(request.Slug))
                return Results.BadRequest(new { error = "Slug is required." });

            try
            {
                var result = await svc.CreateTenantAsync(request);
                return Results.Created($"/api/v1/admin/tenants/{result.Id}", result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).Produces<TenantDto>(201).Produces(400).Produces(403).Produces(409);

        group.MapPut("/tenants/{id:guid}", async (HttpContext context, ITenantManagementService svc, SelfHostedDbContext db, Guid id, UpdateTenantRequest request) =>
        {
            var error = await AuthorizeSuperAdminCallerAsync(context, db);
            if (error is not null)
                return error;

            try
            {
                var result = await svc.UpdateTenantAsync(id, request);
                return Results.Ok(result);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "Tenant not found." });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).Produces<TenantDto>().Produces(403).Produces(404).Produces(409);

        group.MapDelete("/tenants/{id:guid}", async (HttpContext context, ITenantManagementService svc, SelfHostedDbContext db, Guid id) =>
        {
            var error = await AuthorizeSuperAdminCallerAsync(context, db);
            if (error is not null)
                return error;

            try
            {
                await svc.DeleteTenantAsync(id);
                return Results.Ok(new { message = "Tenant deleted successfully." });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "Tenant not found." });
            }
        }).Produces(200).Produces(403).Produces(404);

        // --- User endpoints (Admin or above, with tenant scoping) ---

        group.MapGet("/users", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid? tenantId) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: false);
            if (error is not null)
                return error;

            // Admin: force-scope to own active tenant, ignore query param, and hide SuperAdmins
            if (!isSuperAdmin)
            {
                tenantId = callerTenantId;
            }

            var users = await svc.ListUsersAsync(tenantId);
            if (!isSuperAdmin)
            {
                var superAdminMemberIds = await db.UserTenantMemberships.AsNoTracking()
                    .Where(m => m.Role == UserRole.SuperAdmin)
                    .Select(m => m.UserId)
                    .ToHashSetAsync();

                users = users
                    .Where(u => u.Role != UserRole.SuperAdmin && !superAdminMemberIds.Contains(u.Id))
                    .ToList();
            }

            return Results.Ok(users);
        }).Produces<List<UserDto>>().Produces(403);

        group.MapGet("/users/{id:guid}", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid id) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: false);
            if (error is not null)
                return error;

            var result = await svc.GetUserAsync(id);
            if (result is null)
                return Results.NotFound(new { error = "User not found." });

            // Admin: validate same tenant and hide SuperAdmin accounts
            if (!isSuperAdmin)
            {
                if (result.TenantId != callerTenantId ||
                    result.Role == UserRole.SuperAdmin ||
                    await HasSuperAdminMembershipAsync(db, id))
                {
                    return Results.NotFound(new { error = "User not found." });
                }
            }

            return Results.Ok(result);
        }).Produces<UserDto>().Produces(403).Produces(404);

        group.MapPost("/users", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, CreateUserRequest request) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: true);
            if (error is not null)
                return error;

            // Admin: force tenant to own tenant
            if (!isSuperAdmin)
            {
                request.TenantId = callerTenantId!.Value;
            }

            // Role-cap validation
            if (!AuthorizationHelpers.CanAssignRole(context, request.Role))
                return AuthorizationHelpers.Forbidden(
                    $"Cannot assign role '{request.Role}'. Insufficient privileges.");

            if (string.IsNullOrWhiteSpace(request.Username))
                return Results.BadRequest(new { error = "Username is required." });
            if (string.IsNullOrWhiteSpace(request.Password))
                return Results.BadRequest(new { error = "Password is required." });
            if (request.Password.Length < 6)
                return Results.BadRequest(new { error = "Password must be at least 6 characters." });

            try
            {
                var result = await svc.CreateUserAsync(request);
                return Results.Created($"/api/v1/admin/users/{result.Id}", result);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).Produces<UserDto>(201).Produces(400).Produces(403).Produces(404).Produces(409);

        group.MapPut("/users/{id:guid}", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid id, UpdateUserRequest request) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: true);
            if (error is not null)
                return error;

            // Admin: validate target user is strictly single-tenant in own tenant and not privileged
            if (!isSuperAdmin)
            {
                var targetError = await ValidateTenantAdminCanMutateGlobalUserAsync(
                    context, db, id, callerTenantId!.Value, "modify");
                if (targetError is not null)
                    return targetError;
            }

            // Role-cap validation
            if (request.Role.HasValue && !AuthorizationHelpers.CanAssignRole(context, request.Role.Value))
                return AuthorizationHelpers.Forbidden(
                    $"Cannot assign role '{request.Role.Value}'. Insufficient privileges.");

            try
            {
                var result = await svc.UpdateUserAsync(id, request);
                return Results.Ok(result);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "User not found." });
            }
        }).Produces<UserDto>().Produces(403).Produces(404);

        group.MapDelete("/users/{id:guid}", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid id) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: true);
            if (error is not null)
                return error;

            // Admin: validate target user is strictly single-tenant in own tenant and not privileged
            if (!isSuperAdmin)
            {
                var targetError = await ValidateTenantAdminCanMutateGlobalUserAsync(
                    context, db, id, callerTenantId!.Value, "delete");
                if (targetError is not null)
                    return targetError;
            }

            try
            {
                await svc.DeleteUserAsync(id);
                return Results.Ok(new { message = "User deleted successfully." });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "User not found." });
            }
        }).Produces(200).Produces(403).Produces(404);

        group.MapPost("/users/{id:guid}/generate-api-key", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid id) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: true);
            if (error is not null)
                return error;

            // Admin: validate target user is strictly single-tenant in own tenant and not privileged
            if (!isSuperAdmin)
            {
                var targetError = await ValidateTenantAdminCanMutateGlobalUserAsync(
                    context, db, id, callerTenantId!.Value, "generate API key for");
                if (targetError is not null)
                    return targetError;
            }

            try
            {
                var apiKey = await svc.GenerateApiKeyAsync(id);
                return Results.Ok(new { apiKey });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "User not found." });
            }
        }).Produces(200).Produces(403).Produces(404);

        group.MapPost("/users/{id:guid}/reset-password", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid id, ResetPasswordRequest request) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: true);
            if (error is not null)
                return error;

            // Admin: validate target user is strictly single-tenant in own tenant and not privileged
            if (!isSuperAdmin)
            {
                var targetError = await ValidateTenantAdminCanMutateGlobalUserAsync(
                    context, db, id, callerTenantId!.Value, "reset password for");
                if (targetError is not null)
                    return targetError;
            }

            if (string.IsNullOrWhiteSpace(request.NewPassword))
                return Results.BadRequest(new { error = "New password is required." });
            if (request.NewPassword.Length < 6)
                return Results.BadRequest(new { error = "Password must be at least 6 characters." });

            try
            {
                var message = await svc.ResetPasswordAsync(id, request.NewPassword);
                return Results.Ok(new { message });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "User not found." });
            }
        }).Produces(200).Produces(400).Produces(403).Produces(404);

        // --- User Tenant Memberships ---

        group.MapGet("/users/{userId:guid}/tenants", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid userId) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: false);
            if (error is not null)
                return error;

            if (!isSuperAdmin)
            {
                var targetUser = await db.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == userId);
                if (targetUser is null ||
                    targetUser.Role == UserRole.SuperAdmin ||
                    await HasSuperAdminMembershipAsync(db, userId))
                {
                    return Results.NotFound(new { error = "User not found." });
                }

                var hasLocalMembership = targetUser.TenantId == callerTenantId!.Value ||
                    await db.UserTenantMemberships.AsNoTracking()
                        .AnyAsync(m => m.UserId == userId && m.TenantId == callerTenantId.Value);
                if (!hasLocalMembership)
                    return Results.NotFound(new { error = "User not found." });

                // Never enumerate foreign tenants for non-SuperAdmin Tenant Admins
                var localMemberships = (await svc.GetUserTenantsAsync(userId))
                    .Where(m => m.TenantId == callerTenantId.Value)
                    .ToList();
                return Results.Ok(localMemberships);
            }

            var memberships = await svc.GetUserTenantsAsync(userId);
            return Results.Ok(memberships);
        }).Produces<List<TenantMembershipDto>>().Produces(403).Produces(404);

        group.MapPost("/users/{userId:guid}/tenants", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid userId, AddUserToTenantRequest request) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: true);
            if (error is not null)
                return error;

            // Admin can only add home-tenant non-privileged users to their own tenant
            if (!isSuperAdmin)
            {
                if (request.TenantId != callerTenantId!.Value)
                    return AuthorizationHelpers.Forbidden("Can only add users to your own tenant.");

                var targetUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
                if (targetUser is null || targetUser.TenantId != callerTenantId.Value)
                    return Results.NotFound(new { error = "User not found." });

                if (AuthorizationHelpers.IsPrivilegedRole(targetUser.Role) ||
                    await HasSuperAdminMembershipAsync(db, userId))
                {
                    return AuthorizationHelpers.Forbidden("Cannot manage memberships for a user with Admin or higher role.");
                }
            }

            // Role-cap validation
            if (!AuthorizationHelpers.CanAssignRole(context, request.Role))
                return AuthorizationHelpers.Forbidden($"Cannot assign role '{request.Role}'.");

            try
            {
                var result = await svc.AddUserToTenantAsync(userId, request.TenantId, request.Role);
                return Results.Created($"/api/v1/admin/users/{userId}/tenants", result);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).Produces<TenantMembershipDto>(201).Produces(400).Produces(403).Produces(409);

        group.MapPut("/users/{userId:guid}/tenants/{tenantId:guid}", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid userId, Guid tenantId, UpdateUserTenantRoleRequest request) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: true);
            if (error is not null)
                return error;

            // Admin: can only manage non-privileged memberships in own tenant
            if (!isSuperAdmin)
            {
                var targetError = await ValidateTenantAdminCanMutateMembershipAsync(
                    context, db, userId, tenantId, callerTenantId!.Value, "modify");
                if (targetError is not null)
                    return targetError;
            }

            if (!AuthorizationHelpers.CanAssignRole(context, request.Role))
                return AuthorizationHelpers.Forbidden($"Cannot assign role '{request.Role}'.");

            try
            {
                var result = await svc.UpdateUserTenantRoleAsync(userId, tenantId, request.Role);
                return Results.Ok(result);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "Membership not found." });
            }
        }).Produces<TenantMembershipDto>().Produces(403).Produces(404);

        group.MapDelete("/users/{userId:guid}/tenants/{tenantId:guid}", async (HttpContext context, IUserManagementService svc, SelfHostedDbContext db, IVaultAccessService vaultAccess, Guid userId, Guid tenantId) =>
        {
            var (error, isSuperAdmin, callerTenantId) = await AuthorizeAdminCallerAsync(
                context, db, vaultAccess, requireUnrestrictedAdmin: true);
            if (error is not null)
                return error;

            // Admin: can only remove non-privileged memberships from own tenant
            if (!isSuperAdmin)
            {
                var targetError = await ValidateTenantAdminCanMutateMembershipAsync(
                    context, db, userId, tenantId, callerTenantId!.Value, "remove");
                if (targetError is not null)
                    return targetError;
            }

            try
            {
                await svc.RemoveUserFromTenantAsync(userId, tenantId);
                return Results.Ok(new { message = "User removed from tenant." });
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = "Membership not found." });
            }
        }).Produces(200).Produces(403).Produces(404);
    }

    private static async Task<IResult?> AuthorizeSuperAdminCallerAsync(
        HttpContext context,
        SelfHostedDbContext db)
    {
        if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
            return AuthorizationHelpers.Forbidden("Admin operations are not permitted within a vault-sandboxed MCP session.");

        if (!AuthorizationHelpers.IsSuperAdmin(context))
            return AuthorizationHelpers.Forbidden();

        var callerId = AuthorizationHelpers.GetCallerId(context);
        var callerTenantId = AuthorizationHelpers.GetCallerTenantId(context);
        if (!callerId.HasValue || !callerTenantId.HasValue)
            return AuthorizationHelpers.Forbidden("Authenticated SuperAdmin context required.");

        var callerUser = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == callerId.Value);
        if (callerUser is null || !callerUser.IsActive)
            return AuthorizationHelpers.Forbidden("Caller account is inactive.");

        var (resolved, _) = await TenantMembershipResolver.ResolveForSpecificTenantAsync(db, callerUser, callerTenantId.Value);
        if (resolved is null || resolved.Role != UserRole.SuperAdmin)
            return AuthorizationHelpers.Forbidden("Active SuperAdmin membership in an active tenant is required.");

        return null;
    }

    private static async Task<(IResult? Error, bool IsSuperAdmin, Guid? CallerTenantId)> AuthorizeAdminCallerAsync(
        HttpContext context,
        SelfHostedDbContext db,
        IVaultAccessService vaultAccess,
        bool requireUnrestrictedAdmin)
    {
        if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
            return (AuthorizationHelpers.Forbidden("Admin operations are not permitted within a vault-sandboxed MCP session."), false, null);

        if (!AuthorizationHelpers.IsAdminOrAbove(context))
            return (AuthorizationHelpers.Forbidden(), false, null);

        var callerId = AuthorizationHelpers.GetCallerId(context);
        var callerTenantId = AuthorizationHelpers.GetCallerTenantId(context);
        if (!callerId.HasValue || !callerTenantId.HasValue)
            return (AuthorizationHelpers.Forbidden("Authenticated tenant context required."), false, null);

        var callerUser = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == callerId.Value);
        if (callerUser is null || !callerUser.IsActive)
            return (AuthorizationHelpers.Forbidden("Caller account is inactive."), false, null);

        var (resolved, failure) = await TenantMembershipResolver.ResolveForSpecificTenantAsync(db, callerUser, callerTenantId.Value);
        if (resolved is null)
        {
            return (AuthorizationHelpers.Forbidden(failure == TenantResolutionFailure.TenantInactive
                ? "Tenant is inactive."
                : "Tenant membership is inactive or has been revoked."), false, null);
        }

        if (resolved.Role is not (UserRole.Admin or UserRole.SuperAdmin))
            return (AuthorizationHelpers.Forbidden("Admin access required."), false, null);

        var liveIsSuperAdmin = resolved.Role == UserRole.SuperAdmin;
        if (AuthorizationHelpers.IsSuperAdmin(context) && !liveIsSuperAdmin)
            return (AuthorizationHelpers.Forbidden("Session role is no longer valid."), false, null);

        if (liveIsSuperAdmin)
            return (null, true, callerTenantId);

        if (requireUnrestrictedAdmin && !await vaultAccess.HasAllVaultsAccessAsync(callerId.Value))
            return (AuthorizationHelpers.Forbidden("Vault-restricted administrators cannot perform user management mutations."), false, null);

        return (null, false, callerTenantId);
    }

    private static Task<bool> HasSuperAdminMembershipAsync(SelfHostedDbContext db, Guid userId) =>
        db.UserTenantMemberships.AsNoTracking()
            .AnyAsync(m => m.UserId == userId && m.Role == UserRole.SuperAdmin);

    private static async Task<IResult?> ValidateTenantAdminCanMutateGlobalUserAsync(
        HttpContext context,
        SelfHostedDbContext db,
        Guid targetUserId,
        Guid callerTenantId,
        string action)
    {
        var targetUser = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == targetUserId);
        if (targetUser is null || targetUser.TenantId != callerTenantId)
            return Results.NotFound(new { error = "User not found." });

        if (AuthorizationHelpers.GetCallerId(context) == targetUserId)
            return AuthorizationHelpers.Forbidden($"Cannot {action} your own account via admin endpoints.");

        if (AuthorizationHelpers.IsPrivilegedRole(targetUser.Role))
            return AuthorizationHelpers.Forbidden($"Cannot {action} a user with Admin or higher role.");

        var memberships = await db.UserTenantMemberships.AsNoTracking()
            .Where(m => m.UserId == targetUserId)
            .ToListAsync();

        if (memberships.Any(m => AuthorizationHelpers.IsPrivilegedRole(m.Role)))
            return AuthorizationHelpers.Forbidden($"Cannot {action} a user with Admin or higher role.");

        if (memberships.Any(m => m.IsActive && m.TenantId != callerTenantId))
            return AuthorizationHelpers.Forbidden($"Cannot {action} a multi-tenant user who belongs to another tenant.");

        return null;
    }

    private static async Task<IResult?> ValidateTenantAdminCanMutateMembershipAsync(
        HttpContext context,
        SelfHostedDbContext db,
        Guid targetUserId,
        Guid targetTenantId,
        Guid callerTenantId,
        string action)
    {
        if (targetTenantId != callerTenantId)
            return AuthorizationHelpers.Forbidden("Can only manage memberships in your own tenant.");

        if (AuthorizationHelpers.GetCallerId(context) == targetUserId)
            return AuthorizationHelpers.Forbidden($"Cannot {action} your own tenant membership.");

        var targetUser = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == targetUserId);
        if (targetUser is null)
            return Results.NotFound(new { error = "Membership not found." });

        if (targetUser.Role == UserRole.SuperAdmin || await HasSuperAdminMembershipAsync(db, targetUserId))
            return AuthorizationHelpers.Forbidden($"Cannot {action} membership for a SuperAdmin user.");

        if (targetUser.TenantId == callerTenantId && AuthorizationHelpers.IsPrivilegedRole(targetUser.Role))
            return AuthorizationHelpers.Forbidden($"Cannot {action} membership for a user with Admin or higher role.");

        var targetMembership = await db.UserTenantMemberships.AsNoTracking()
            .FirstOrDefaultAsync(m => m.UserId == targetUserId && m.TenantId == targetTenantId);
        if (targetMembership is null)
            return Results.NotFound(new { error = "Membership not found." });

        if (AuthorizationHelpers.IsPrivilegedRole(targetMembership.Role))
            return AuthorizationHelpers.Forbidden($"Cannot {action} membership for a user with Admin or higher role.");

        return null;
    }
}
