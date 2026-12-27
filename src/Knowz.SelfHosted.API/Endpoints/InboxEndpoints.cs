using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.API.Models;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;

namespace Knowz.SelfHosted.API.Endpoints;

public static class InboxEndpoints
{
    public static void MapInboxEndpoints(this WebApplication app)
    {
        // POST /api/inbox -- create (existing)
        app.MapPost("/api/v1/inbox", async (
            InboxService svc, SelfHostedDbContext db, HttpContext context, CreateInboxItemRequest req, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Inbox access is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            if (string.IsNullOrWhiteSpace(req.Body))
                return Results.BadRequest(new { error = "body is required" });

            var userId = AuthorizationHelpers.GetCallerId(context);
            var result = await svc.CreateInboxItemAsync(req.Body, userId, ct);
            return Results.Created($"/api/v1/inbox/{result.Id}", result);
        }).WithTags("Inbox").Produces<InboxItemResult>(201).Produces(400);

        // GET /api/inbox -- list (paginated, searchable, filterable)
        app.MapGet("/api/v1/inbox", async (
            InboxService svc,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext db,
            HttpContext context,
            int page, int pageSize,
            string? search, string? type,
            string? userFilter,
            CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Inbox access is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 20;
            if (pageSize > 100) pageSize = 100;

            var callerUserId = AuthorizationHelpers.GetCallerId(context);
            var (isCallerAdmin, isCallerSuperAdmin) = await ResolveInboxCallerPrivilegeAsync(context, vaultAccessService, ct);

            // If admin requests "mine", treat as non-admin for filtering purposes
            if (string.Equals(userFilter, "mine", StringComparison.OrdinalIgnoreCase))
            {
                isCallerAdmin = false;
                isCallerSuperAdmin = false;
            }

            var result = await svc.ListInboxItemsAsync(page, pageSize, search, type, callerUserId, isCallerAdmin, ct, isCallerSuperAdmin);
            return Results.Ok(result);
        }).WithTags("Inbox").Produces<InboxListResponse>();

        // GET /api/inbox/{id} -- get by ID
        app.MapGet("/api/v1/inbox/{id:guid}", async (
            InboxService svc, IVaultAccessService vaultAccessService, SelfHostedDbContext db, HttpContext context, Guid id, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Inbox access is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            var callerUserId = AuthorizationHelpers.GetCallerId(context);
            var (isCallerAdmin, isCallerSuperAdmin) = await ResolveInboxCallerPrivilegeAsync(context, vaultAccessService, ct);
            var result = await svc.GetInboxItemAsync(id, ct, callerUserId, isCallerAdmin, isCallerSuperAdmin);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).WithTags("Inbox").Produces<InboxItemDto>().Produces(404);

        // PUT /api/inbox/{id} -- update
        app.MapPut("/api/v1/inbox/{id:guid}", async (
            InboxService svc, IVaultAccessService vaultAccessService, SelfHostedDbContext db, HttpContext context, Guid id, UpdateInboxItemRequest req, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Inbox access is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            if (string.IsNullOrWhiteSpace(req.Body))
                return Results.BadRequest(new { error = "body is required" });

            var callerUserId = AuthorizationHelpers.GetCallerId(context);
            var (isCallerAdmin, isCallerSuperAdmin) = await ResolveInboxCallerPrivilegeAsync(context, vaultAccessService, ct);
            var result = await svc.UpdateInboxItemAsync(id, req.Body, ct, callerUserId, isCallerAdmin, isCallerSuperAdmin);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).WithTags("Inbox").Produces<InboxItemDto>().Produces(400).Produces(404);

        // DELETE /api/inbox/{id} -- soft delete
        app.MapDelete("/api/v1/inbox/{id:guid}", async (
            InboxService svc, IVaultAccessService vaultAccessService, SelfHostedDbContext db, HttpContext context, Guid id, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Inbox access is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            var callerUserId = AuthorizationHelpers.GetCallerId(context);
            var (isCallerAdmin, isCallerSuperAdmin) = await ResolveInboxCallerPrivilegeAsync(context, vaultAccessService, ct);
            var result = await svc.DeleteInboxItemAsync(id, ct, callerUserId, isCallerAdmin, isCallerSuperAdmin);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).WithTags("Inbox").Produces<DeleteResult>().Produces(404);

        // POST /api/inbox/{id}/convert -- convert to knowledge
        app.MapPost("/api/v1/inbox/{id:guid}/convert", async (
            InboxService svc, KnowledgeService knowledgeService, IVaultAccessService vaultAccessService, SelfHostedDbContext db, HttpContext context,
            Guid id, ConvertInboxItemRequest req, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Inbox access is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            if (!string.IsNullOrWhiteSpace(req.VaultId) && !Guid.TryParse(req.VaultId, out _))
                return Results.BadRequest(new { error = "vaultId must be a valid GUID" });

            // Resolve default / sole-vault fallback BEFORE checking write permission on the target vault
            var resolvedTargetVaultId = await knowledgeService.ResolveCreateTargetVaultIdAsync(req.VaultId, ct);
            if (resolvedTargetVaultId.HasValue)
            {
                var hasAccess = await VaultEndpoints.HasVaultAccessAsync(
                    context, vaultAccessService, resolvedTargetVaultId.Value, requireWrite: true, ct: ct);
                if (!hasAccess)
                    return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);
            }
            else if (!await KnowledgeEndpoints.HasAllVaultsAccessForContextAsync(context, vaultAccessService, ct))
            {
                return Results.Json(new { error = "Access denied: a writable vaultId is required." }, statusCode: 403);
            }

            var callerUserId = AuthorizationHelpers.GetCallerId(context);
            var (isCallerAdmin, isCallerSuperAdmin) = await ResolveInboxCallerPrivilegeAsync(context, vaultAccessService, ct);
            var result = await svc.ConvertToKnowledgeAsync(
                id, resolvedTargetVaultId?.ToString("D"), req.Tags, ct, callerUserId, isCallerAdmin, isCallerSuperAdmin);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).WithTags("Inbox").Produces<ConvertToKnowledgeResult>().Produces(404);

        // POST /api/inbox/batch-convert -- batch convert to knowledge
        app.MapPost("/api/v1/inbox/batch-convert", async (
            InboxService svc, KnowledgeService knowledgeService, IVaultAccessService vaultAccessService, SelfHostedDbContext db, HttpContext context,
            BatchConvertRequest req, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Inbox access is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            if (req.Ids.Count > 50)
                return Results.BadRequest(new { error = "Batch convert is limited to 50 items at a time." });

            if (req.Ids.Count == 0)
                return Results.BadRequest(new { error = "At least one ID is required." });

            if (!string.IsNullOrWhiteSpace(req.VaultId) && !Guid.TryParse(req.VaultId, out _))
                return Results.BadRequest(new { error = "vaultId must be a valid GUID" });

            // Resolve default / sole-vault fallback BEFORE checking write permission on the target vault
            var resolvedTargetVaultId = await knowledgeService.ResolveCreateTargetVaultIdAsync(req.VaultId, ct);
            if (resolvedTargetVaultId.HasValue)
            {
                var hasAccess = await VaultEndpoints.HasVaultAccessAsync(
                    context, vaultAccessService, resolvedTargetVaultId.Value, requireWrite: true, ct: ct);
                if (!hasAccess)
                    return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);
            }
            else if (!await KnowledgeEndpoints.HasAllVaultsAccessForContextAsync(context, vaultAccessService, ct))
            {
                return Results.Json(new { error = "Access denied: a writable vaultId is required." }, statusCode: 403);
            }

            var callerUserId = AuthorizationHelpers.GetCallerId(context);
            var (isCallerAdmin, isCallerSuperAdmin) = await ResolveInboxCallerPrivilegeAsync(context, vaultAccessService, ct);
            var result = await svc.BatchConvertToKnowledgeAsync(
                req.Ids, resolvedTargetVaultId?.ToString("D"), req.Tags, ct, callerUserId, isCallerAdmin, isCallerSuperAdmin);
            return Results.Ok(result);
        }).WithTags("Inbox").Produces<BatchConvertResult>().Produces(400);
    }

    private static async Task<(bool IsCrossUserAdmin, bool IsCallerSuperAdmin)> ResolveInboxCallerPrivilegeAsync(
        HttpContext context,
        IVaultAccessService vaultAccessService,
        CancellationToken ct)
    {
        if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
            return (false, false);

        if (AuthorizationHelpers.IsSuperAdmin(context))
            return (true, true);

        if (!AuthorizationHelpers.IsAdminOrAbove(context))
            return (false, false);

        var callerId = AuthorizationHelpers.GetCallerId(context);
        if (!callerId.HasValue)
            return (false, false);

        var hasAllVaults = await vaultAccessService.HasAllVaultsAccessAsync(callerId.Value, ct);
        return (hasAllVaults, false);
    }
}
