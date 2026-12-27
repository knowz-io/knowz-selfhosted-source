using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;

namespace Knowz.SelfHosted.API.Endpoints;

public static class TopicEndpoints
{
    public static void MapTopicEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/topics").WithTags("Topics");

        group.MapGet("/", async (
            TopicService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            int limit = 50,
            Guid? vaultId = null,
            CancellationToken ct = default) =>
        {
            var db = context.RequestServices.GetService<SelfHostedDbContext>();
            if (db is not null && !await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            limit = Math.Clamp(limit, 1, 100);

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            if (sandboxVaultId.HasValue)
            {
                if (vaultId.HasValue && vaultId.Value != sandboxVaultId.Value)
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
                vaultId = sandboxVaultId.Value;
            }
            else if (vaultId.HasValue)
            {
                if (!await VaultEndpoints.HasVaultAccessAsync(context, vaultAccessService, vaultId.Value, ct: ct))
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
            }

            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            var result = await svc.ListTopicsAsync(limit, ct, vaultId, accessibleVaultIds);
            return Results.Ok(result);
        }).Produces<TopicListResponse>();

        group.MapGet("/{id:guid}", async (
            TopicService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            Guid? vaultId = null,
            CancellationToken ct = default) =>
        {
            var db = context.RequestServices.GetService<SelfHostedDbContext>();
            if (db is not null && !await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            if (sandboxVaultId.HasValue)
            {
                if (vaultId.HasValue && vaultId.Value != sandboxVaultId.Value)
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
                vaultId = sandboxVaultId.Value;
            }
            else if (vaultId.HasValue)
            {
                if (!await VaultEndpoints.HasVaultAccessAsync(context, vaultAccessService, vaultId.Value, ct: ct))
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
            }

            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            var result = await svc.GetTopicDetailsAsync(id, ct, vaultId, accessibleVaultIds);
            return result is null
                ? Results.NotFound(new { error = "Topic not found" })
                : Results.Ok(result);
        }).Produces<TopicDetailResponse>().Produces(404);
    }
}
