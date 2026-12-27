using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.API.Endpoints;

public static class TagEndpoints
{
    public static void MapTagEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/tags").WithTags("Tags");

        group.MapGet("/", async (
            SelfHostedDbContext db,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            string? q = null,
            int limit = 50,
            CancellationToken ct = default) =>
        {
            if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            limit = Math.Clamp(limit, 1, 100);
            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);

            var tenantId = db.CurrentTenantId;
            var visibleKnowledge = await KnowledgeService.OrdinaryKnowledgeAsync(db, ct);
            if (accessibleVaultIds != null)
            {
                if (accessibleVaultIds.Count == 0)
                    return Results.Ok(new List<TagListItem>());

                visibleKnowledge = sandboxVaultId.HasValue
                    ? visibleKnowledge.Where(k =>
                        db.KnowledgeVaults.Any(kv => kv.TenantId == tenantId && kv.KnowledgeId == k.Id && accessibleVaultIds.Contains(kv.VaultId)))
                    : visibleKnowledge.Where(k =>
                        db.KnowledgeVaults.Any(kv => kv.TenantId == tenantId && kv.KnowledgeId == k.Id && accessibleVaultIds.Contains(kv.VaultId))
                        || !db.KnowledgeVaults.Any(kv => kv.TenantId == tenantId && kv.KnowledgeId == k.Id));
            }

            var tagQuery = db.Tags.Where(t => t.TenantId == tenantId && !t.IsDeleted);
            if (!string.IsNullOrWhiteSpace(q))
                tagQuery = tagQuery.Where(t => t.Name.Contains(q));

            if (accessibleVaultIds != null)
            {
                tagQuery = tagQuery.Where(t => visibleKnowledge.Any(k => k.Tags.Any(kt => kt.Id == t.Id)));
            }
            else
            {
                tagQuery = tagQuery.Where(t =>
                    visibleKnowledge.Any(k => k.Tags.Any(kt => kt.Id == t.Id))
                    || !t.KnowledgeItems.Any(k => k.TenantId == tenantId && !k.IsDeleted));
            }

            var result = await tagQuery
                .OrderBy(t => t.Name)
                .Take(limit)
                .Select(t => new TagListItem(
                    t.Id,
                    t.Name,
                    visibleKnowledge.Count(k => k.Tags.Any(kt => kt.Id == t.Id)),
                    t.CreatedAt))
                .ToListAsync(ct);

            return Results.Ok(result);
        }).Produces<List<TagListItem>>();

        group.MapPost("/", async (
            TagService svc, IVaultAccessService vaultAccessService, HttpContext context, CreateTagRequest req, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Creating global tags is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await KnowledgeEndpoints.CanMutateGlobalCatalogAsync(context, vaultAccessService, requireAllVaultsOrAdmin: false, ct))
                return Results.Json(new { error = "Access denied. Write permission required to create tags." }, statusCode: 403);

            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "name is required" });

            try
            {
                var result = await svc.CreateTagAsync(req.Name.Trim(), ct);
                return Results.Created($"/api/v1/tags/{result.Id}", result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).Produces<TagListItem>(201).Produces(400).Produces(409);

        group.MapPut("/{id:guid}", async (
            TagService svc, IVaultAccessService vaultAccessService, HttpContext context, Guid id, UpdateTagRequest req, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Updating global tags is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await KnowledgeEndpoints.CanMutateGlobalCatalogAsync(context, vaultAccessService, requireAllVaultsOrAdmin: true, ct))
                return Results.Json(new { error = "Access denied. Admin or all-vaults write permission required to update global tags." }, statusCode: 403);

            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "name is required" });

            try
            {
                var result = await svc.UpdateTagAsync(id, req.Name.Trim(), ct);
                return result is null
                    ? Results.NotFound(new { error = "Tag not found" })
                    : Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        }).Produces<TagListItem>().Produces(400).Produces(404).Produces(409);

        group.MapDelete("/{id:guid}", async (
            TagService svc, IVaultAccessService vaultAccessService, HttpContext context, Guid id, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Deleting global tags is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await KnowledgeEndpoints.CanMutateGlobalCatalogAsync(context, vaultAccessService, requireAllVaultsOrAdmin: true, ct))
                return Results.Json(new { error = "Access denied. Admin or all-vaults write permission required to delete global tags." }, statusCode: 403);

            var result = await svc.DeleteTagAsync(id, ct);
            return result is null
                ? Results.NotFound(new { error = "Tag not found" })
                : Results.Ok(result);
        }).Produces<DeleteResult>().Produces(404);
    }
}

public record CreateTagRequest(string Name);

public record UpdateTagRequest(string Name);
