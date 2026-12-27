using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;

namespace Knowz.SelfHosted.API.Endpoints;

public static class VersionEndpoints
{
    public static void MapVersionEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/knowledge/{knowledgeId:guid}/versions")
            .WithTags("Versioning");

        group.MapGet("/", async (
            Guid knowledgeId,
            VersioningService versioningService,
            KnowledgeService knowledgeService,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            CancellationToken ct) =>
        {
            var db = context.RequestServices.GetService<SelfHostedDbContext>();
            if (db is not null && !await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            // Check the knowledge item exists
            var item = await knowledgeService.GetKnowledgeItemAsync(knowledgeId, ct);
            if (item == null)
                return Results.NotFound(new { error = "Knowledge item not found" });

            // Check vault read access
            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var vaultIds = await knowledgeService.GetKnowledgeVaultIdsAsync(knowledgeId, ct);
            if (vaultIds.Count == 0 && sandboxVaultId.HasValue)
                return Results.Json(new { error = "Access denied to this knowledge item." }, statusCode: 403);
            if (vaultIds.Count > 0)
            {
                var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
                if (accessibleVaultIds != null && !vaultIds.Any(v => accessibleVaultIds.Contains(v)))
                    return Results.Json(new { error = "Access denied to this knowledge item." }, statusCode: 403);
            }

            var versions = await versioningService.GetVersionsAsync(knowledgeId, ct);
            var response = versions.Select(v => new VersionResponse(
                v.Id, v.KnowledgeId, v.VersionNumber, v.Title, v.Content, v.ContentType,
                v.CreatedAt, v.CreatedByUserId, v.ChangeDescription));

            return Results.Ok(response);
        }).Produces<IEnumerable<VersionResponse>>().Produces(404);

        group.MapGet("/{versionNumber:int}", async (
            Guid knowledgeId,
            int versionNumber,
            VersioningService versioningService,
            KnowledgeService knowledgeService,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            CancellationToken ct) =>
        {
            var db = context.RequestServices.GetService<SelfHostedDbContext>();
            if (db is not null && !await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            // Check the knowledge item exists
            var item = await knowledgeService.GetKnowledgeItemAsync(knowledgeId, ct);
            if (item == null)
                return Results.NotFound(new { error = "Knowledge item not found" });

            // Check vault read access
            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var vaultIds = await knowledgeService.GetKnowledgeVaultIdsAsync(knowledgeId, ct);
            if (vaultIds.Count == 0 && sandboxVaultId.HasValue)
                return Results.Json(new { error = "Access denied to this knowledge item." }, statusCode: 403);
            if (vaultIds.Count > 0)
            {
                var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
                if (accessibleVaultIds != null && !vaultIds.Any(v => accessibleVaultIds.Contains(v)))
                    return Results.Json(new { error = "Access denied to this knowledge item." }, statusCode: 403);
            }

            var version = await versioningService.GetVersionAsync(knowledgeId, versionNumber, ct);
            if (version == null)
                return Results.NotFound(new { error = "Version not found" });

            var response = new VersionDetailResponse(
                version.Id, version.KnowledgeId, version.VersionNumber,
                version.Title, version.Content, version.ContentType,
                version.CreatedAt, version.CreatedByUserId, version.ChangeDescription);

            return Results.Ok(response);
        }).Produces<VersionDetailResponse>().Produces(404);

        group.MapPost("/{versionNumber:int}/restore", async (
            Guid knowledgeId,
            int versionNumber,
            VersioningService versioningService,
            KnowledgeService knowledgeService,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            CancellationToken ct) =>
        {
            var db = context.RequestServices.GetService<SelfHostedDbContext>();
            if (db is not null && !await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            // Check the knowledge item exists
            var item = await knowledgeService.GetKnowledgeItemAsync(knowledgeId, ct);
            if (item == null)
                return Results.NotFound(new { error = "Knowledge item not found" });

            // Check vault write access across ALL containing vaults (and deny unvaulted for restricted/sandboxed callers)
            var vaultIds = await knowledgeService.GetKnowledgeVaultIdsAsync(knowledgeId, ct);
            if (!await KnowledgeEndpoints.HasFullKnowledgeAccessAsync(context, vaultAccessService, vaultIds, requireWrite: true, ct: ct))
                return Results.Json(new { error = "Access denied. Write permission required." }, statusCode: 403);

            var userId = VaultEndpoints.GetUserIdFromContext(context);
            bool restored;
            try { restored = await versioningService.RestoreVersionAsync(knowledgeId, versionNumber, userId, ct); }
            catch (InvalidOperationException ex) when (ex.Message == VersioningService.ProtectedHistoryRestoreMessage)
            { return Results.Json(new { error = ex.Message }, statusCode: 409); }

            if (!restored)
                return Results.NotFound(new { error = "Version not found" });

            return Results.Ok(new { status = "restored", knowledgeId, versionNumber });
        }).Produces<object>().Produces(404);
    }
}

// DTOs for version endpoints
public record VersionResponse(
    Guid Id, Guid KnowledgeId, int VersionNumber, string Title,
    string Content,
    string? ContentType, DateTime CreatedAt, Guid? CreatedByUserId,
    string? ChangeDescription);

public record VersionDetailResponse(
    Guid Id, Guid KnowledgeId, int VersionNumber, string Title,
    string Content, string? ContentType, DateTime CreatedAt,
    Guid? CreatedByUserId, string? ChangeDescription);
