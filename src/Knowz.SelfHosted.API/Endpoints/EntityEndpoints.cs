using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;

namespace Knowz.SelfHosted.API.Endpoints;

public static class EntityEndpoints
{
    public static void MapEntityEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/entities").WithTags("Entities");

        group.MapGet("/", async (
            EntityService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            string? type,
            string? q = null,
            int limit = 50,
            Guid? vaultId = null,
            CancellationToken ct = default) =>
        {
            var db = context.RequestServices.GetService<SelfHostedDbContext>();
            if (db is not null && !await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, db.CurrentTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            limit = Math.Clamp(limit, 1, 100);
            if (string.IsNullOrWhiteSpace(type))
                return Results.BadRequest(new { error = "type parameter is required (person, location, or event)" });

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

            try
            {
                var result = await svc.FindEntitiesAsync(type, q, limit, ct, vaultId, accessibleVaultIds);
                return Results.Ok(result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).Produces<EntitySearchResponse>().Produces(400);

        group.MapPost("/", async (
            EntityService svc, IVaultAccessService vaultAccessService, HttpContext context, CreateEntityRequest req, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Creating unscoped entities is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await KnowledgeEndpoints.CanMutateGlobalCatalogAsync(context, vaultAccessService, requireAllVaultsOrAdmin: false, ct))
                return Results.Json(new { error = "Access denied. Write permission required to create entities." }, statusCode: 403);

            if (string.IsNullOrWhiteSpace(req.Type))
                return Results.BadRequest(new { error = "type is required (person, location, or event)" });
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "name is required" });

            try
            {
                var result = await svc.CreateEntityAsync(req.Type, req.Name.Trim(), ct);
                return Results.Created($"/api/v1/entities/{result.Id}", result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).Produces<EntityItem>(201).Produces(400);

        group.MapPut("/{id:guid}", async (
            EntityService svc, IVaultAccessService vaultAccessService, HttpContext context, Guid id, UpdateEntityRequest req, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Updating unscoped entities is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await KnowledgeEndpoints.CanMutateGlobalCatalogAsync(context, vaultAccessService, requireAllVaultsOrAdmin: true, ct))
                return Results.Json(new { error = "Access denied. Admin or all-vaults write permission required to update global entities." }, statusCode: 403);

            if (string.IsNullOrWhiteSpace(req.Type))
                return Results.BadRequest(new { error = "type is required (person, location, or event)" });
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "name is required" });

            try
            {
                var result = await svc.UpdateEntityAsync(req.Type, id, req.Name.Trim(), ct);
                return result is null
                    ? Results.NotFound(new { error = "Entity not found" })
                    : Results.Ok(result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).Produces<EntityItem>().Produces(400).Produces(404);

        group.MapDelete("/{id:guid}", async (
            EntityService svc, IVaultAccessService vaultAccessService, HttpContext context, Guid id, string? type, CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return Results.Json(new { error = "Deleting unscoped entities is not permitted in a sandboxed vault session." }, statusCode: 403);

            if (!await KnowledgeEndpoints.CanMutateGlobalCatalogAsync(context, vaultAccessService, requireAllVaultsOrAdmin: true, ct))
                return Results.Json(new { error = "Access denied. Admin or all-vaults write permission required to delete global entities." }, statusCode: 403);

            if (string.IsNullOrWhiteSpace(type))
                return Results.BadRequest(new { error = "type query parameter is required (person, location, or event)" });

            try
            {
                var deleted = await svc.DeleteEntityAsync(type, id, ct);
                return deleted
                    ? Results.Ok(new { id, deleted = true })
                    : Results.NotFound(new { error = "Entity not found" });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).Produces(200).Produces(400).Produces(404);
    }
}

public record CreateEntityRequest(string Type, string Name);

public record UpdateEntityRequest(string Type, string Name);
