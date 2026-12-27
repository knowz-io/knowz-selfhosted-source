using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.API.Models;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.API.Endpoints;

public static class KnowledgeEndpoints
{
    public static void MapKnowledgeEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/knowledge").WithTags("Knowledge");

        group.MapGet("/", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            int page = 1,
            int pageSize = 20,
            string sort = "created",
            string sortDir = "desc",
            string? type = null,
            string? title = null,
            string? fileName = null,
            string? startDate = null,
            string? endDate = null,
            string? vaultId = null,
            string? createdByUserId = null,
            string? tag = null,
            CancellationToken ct = default) =>
        {
            pageSize = Math.Clamp(pageSize, 1, 100);
            page = Math.Max(page, 1);

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);

            Guid? filterVaultId = null;
            if (!string.IsNullOrWhiteSpace(vaultId))
            {
                if (Guid.TryParse(vaultId, out var vid))
                    filterVaultId = vid;
                else if (sandboxVaultId.HasValue)
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
            }

            if (sandboxVaultId.HasValue)
            {
                if (filterVaultId.HasValue && filterVaultId.Value != sandboxVaultId.Value)
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
                filterVaultId = sandboxVaultId.Value;
            }

            Guid? filterCreatedByUserId = !string.IsNullOrEmpty(createdByUserId) && Guid.TryParse(createdByUserId, out var cid) ? cid : null;

            var result = await svc.ListKnowledgeItemsAsync(
                page, pageSize, sort, sortDir, type, title, fileName, startDate, endDate, ct,
                accessibleVaultIds, filterVaultId, filterCreatedByUserId, tag,
                strictVaultScope: sandboxVaultId.HasValue);
            return Results.Ok(result);
        }).Produces<KnowledgeListResponse>();

        group.MapGet("/creators", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            CancellationToken ct) =>
        {
            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            var creators = await svc.GetKnowledgeCreatorsAsync(ct, accessibleVaultIds, strictVaultScope: sandboxVaultId.HasValue);
            return Results.Ok(creators);
        }).Produces<List<CreatorRef>>();

        group.MapGet("/{id:guid}", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            CancellationToken ct) =>
        {
            // Check if user has access to this knowledge item's vaults
            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            if (accessibleVaultIds != null)
            {
                var vaultIds = await svc.GetKnowledgeVaultIdsAsync(id, ct);
                if ((vaultIds.Count == 0 && sandboxVaultId.HasValue)
                    || (vaultIds.Count > 0 && !vaultIds.Any(v => accessibleVaultIds.Contains(v))))
                    return Results.Json(new { error = "Access denied to this knowledge item." }, statusCode: 403);
            }

            var result = await svc.GetKnowledgeItemAsync(id, ct);
            if (result is null)
                return Results.NotFound(new { error = "Knowledge item not found" });

            if (accessibleVaultIds != null)
                result = result with { Vaults = result.Vaults.Where(v => accessibleVaultIds.Contains(v.Id)).ToList() };

            return Results.Ok(result);
        }).Produces<KnowledgeItemResponse>().Produces(404);

        group.MapPost("/", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            FileStorageService fileSvc,
            HttpContext context,
            CreateKnowledgeRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Content))
                return Results.BadRequest(new { error = "content is required" });

            if (req.Content.Length > 1_048_576)
                return Results.BadRequest(new { error = "Content exceeds maximum allowed size of 1MB" });

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var effectiveVaultId = req.VaultId;
            if (!string.IsNullOrWhiteSpace(effectiveVaultId) && !Guid.TryParse(effectiveVaultId, out _))
            {
                return sandboxVaultId.HasValue
                    ? Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403)
                    : Results.BadRequest(new { error = "vaultId must be a valid GUID" });
            }

            if (sandboxVaultId.HasValue)
            {
                if (string.IsNullOrWhiteSpace(effectiveVaultId))
                {
                    effectiveVaultId = sandboxVaultId.Value.ToString("D");
                }
                else if (!Guid.TryParse(effectiveVaultId, out var parsedSandboxTarget) || parsedSandboxTarget != sandboxVaultId.Value)
                {
                    return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);
                }
            }

            // Resolve the final target vault (including IsDefault / sole-vault fallback) BEFORE checking write access
            var resolvedTargetVaultId = await svc.ResolveCreateTargetVaultIdAsync(effectiveVaultId, ct);
            if (resolvedTargetVaultId.HasValue)
            {
                if (sandboxVaultId.HasValue && resolvedTargetVaultId.Value != sandboxVaultId.Value)
                    return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);

                var hasAccess = await VaultEndpoints.HasVaultAccessAsync(
                    context, vaultAccessService, resolvedTargetVaultId.Value, requireWrite: true, ct: ct);
                if (!hasAccess)
                    return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);

                effectiveVaultId = resolvedTargetVaultId.Value.ToString("D");
            }
            else if (sandboxVaultId.HasValue || !await HasAllVaultsAccessForContextAsync(context, vaultAccessService, ct))
            {
                return Results.Json(new { error = "Access denied: a writable vaultId is required." }, statusCode: 403);
            }

            var userId = VaultEndpoints.GetUserIdFromContext(context);

            var attachmentIds = req.AttachmentFileRecordIds?.Distinct().ToArray() ?? [];
            Task<CreateKnowledgeResult> CreateAsync(string? destination, bool queueProcessingAfterCommit = false) => svc.CreateKnowledgeAsync(
                req.Content,
                // Leave as placeholder when caller didn't supply one — EnrichmentBackgroundService
                // regenerates via GenerateTitleAsync from combined content + attachments.
                req.Title ?? "Untitled",
                req.Type ?? "Note",
                destination,
                req.Tags ?? new List<string>(),
                req.Source,
                ct,
                userId, queueProcessingAfterCommit);

            if (attachmentIds.Length == 0)
            {
                var result = await CreateAsync(effectiveVaultId);
                return Results.Created($"/api/v1/knowledge/{result.Id}", result);
            }

            return await OrdinaryFileScope.RunAsync(context, async custody =>
            {
                var vault = await custody.AttachmentDestinationAsync(effectiveVaultId, ct);
                if (!vault.HasValue) return Results.NotFound();
                var writable = await custody.FileIdsAsync(FileGrant.Write, ct, attachmentIds);
                if (await writable.CountAsync(ct) != attachmentIds.Length) return Results.NotFound();
                var result = await CreateAsync(vault.Value.ToString(), queueProcessingAfterCommit: true);
                foreach (var fileRecordId in attachmentIds)
                    await fileSvc.AttachToKnowledgeAsync(fileRecordId, result.Id, ct, processingAlreadyQueued: true);
                return Results.Created($"/api/v1/knowledge/{result.Id}", result);
            }, ct, effectful: true);
        }).Produces<CreateKnowledgeResult>(201).Produces(400);

        group.MapPut("/{id:guid}", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            UpdateKnowledgeRequest req,
            CancellationToken ct) =>
        {
            if (req.Content is not null && req.Content.Length > 1_048_576)
                return Results.BadRequest(new { error = "Content exceeds maximum allowed size of 1MB" });

            // Check write access across ALL of this knowledge item's vaults (and deny unvaulted for restricted/sandboxed callers)
            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var vaultIds = await svc.GetKnowledgeVaultIdsAsync(id, ct);
            if (!await HasFullKnowledgeAccessAsync(context, vaultAccessService, vaultIds, requireWrite: true, ct: ct))
                return Results.Json(new { error = "Access denied. Write permission required." }, statusCode: 403);

            // Check write access to destination vault if moving to a different vault
            if (!string.IsNullOrWhiteSpace(req.VaultId))
            {
                if (Guid.TryParse(req.VaultId, out var destVaultId))
                {
                    var hasDestAccess = await VaultEndpoints.HasVaultAccessAsync(context, vaultAccessService, destVaultId, requireWrite: true, ct: ct);
                    if (!hasDestAccess)
                        return Results.Json(new { error = "Access denied: no write permission to destination vault" }, statusCode: StatusCodes.Status403Forbidden);
                }
                else
                {
                    return sandboxVaultId.HasValue
                        ? Results.Json(new { error = "Access denied: no write permission to destination vault" }, statusCode: StatusCodes.Status403Forbidden)
                        : Results.BadRequest(new { error = "vaultId must be a valid GUID" });
                }
            }

            try
            {
                var result = await svc.UpdateKnowledgeAsync(
                    id, req.Title, req.Content, req.Source, req.Tags, req.VaultId, ct,
                    summaryRefinementGuidance: req.SummaryRefinementGuidance);
                return result is null
                    ? Results.NotFound(new { error = "Knowledge item not found" })
                    : Results.Ok(result);
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        }).Produces<UpdateKnowledgeResult>().Produces(404).Produces(400).Produces(409);

        group.MapPost("/{id:guid}/amend", async (
            KnowledgeService svc,
            IContentAmendmentService amendmentService,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            AmendKnowledgeRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Instruction))
                return Results.BadRequest(new { error = "instruction is required" });

            // Check write access across ALL of this knowledge item's vaults (and deny unvaulted for restricted/sandboxed callers)
            var vaultIds = await svc.GetKnowledgeVaultIdsAsync(id, ct);
            if (!await HasFullKnowledgeAccessAsync(context, vaultAccessService, vaultIds, requireWrite: true, ct: ct))
                return Results.Json(new { error = "Access denied. Write permission required." }, statusCode: 403);

            // Get the existing knowledge item
            var item = await svc.GetKnowledgeItemAsync(id, ct);
            if (item is null)
                return Results.NotFound(new { error = "Knowledge item not found" });

            try
            {
                await svc.RequireOrdinaryMutationAsync(id, ct);
                if (string.IsNullOrWhiteSpace(item.Content))
                    return Results.BadRequest(new { error = "Knowledge item has no content to amend" });

                var amendedContent = await amendmentService.ApplyContentUpdateAsync(item.Content, req.Instruction, ct);
                var result = await svc.UpdateKnowledgeAsync(id, null, amendedContent, null, null, null, ct);
                return result is null
                    ? Results.NotFound(new { error = "Knowledge item not found" })
                    : Results.Ok(new { status = "amended", id = result.Id, title = result.Title });
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("AMEND_", StringComparison.Ordinal))
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("not configured"))
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).Produces<object>().Produces(400).Produces(404).Produces(409).Produces(422);

        group.MapDelete("/{id:guid}", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            CancellationToken ct) =>
        {
            // Check delete access across ALL of this knowledge item's vaults (and deny unvaulted for restricted/sandboxed callers)
            var vaultIds = await svc.GetKnowledgeVaultIdsAsync(id, ct);
            if (!await HasFullKnowledgeAccessAsync(context, vaultAccessService, vaultIds, requireDelete: true, ct: ct))
                return Results.Json(new { error = "Access denied. Delete permission required." }, statusCode: 403);

            try
            {
                var result = await svc.DeleteKnowledgeAsync(id, ct);
                return result is null
                    ? Results.NotFound(new { error = "Knowledge item not found" })
                    : Results.Ok(result);
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        }).Produces<DeleteResult>().Produces(404).Produces(409);

        // Fix F: Re-add batch-move endpoint with vault access enforcement
        group.MapPost("/batch-move", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            BatchMoveKnowledgeRequest req,
            CancellationToken ct) =>
        {
            if (req.KnowledgeIds == null || req.KnowledgeIds.Count == 0)
                return Results.BadRequest(new { error = "knowledgeIds is required and must not be empty" });

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var hasAllVaultsAccess = await HasAllVaultsAccessForContextAsync(context, vaultAccessService, ct);

            // Require write access to the target vault
            var hasAccess = await VaultEndpoints.HasVaultAccessAsync(
                context, vaultAccessService, req.TargetVaultId, requireWrite: true, ct: ct);
            if (!hasAccess)
                return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);

            // Require write access to ALL source vaults containing the knowledge items,
            // and deny unvaulted items whenever sandboxed or lacking all-vaults access.
            var sourceVaultIds = new HashSet<Guid>();
            foreach (var knowledgeId in req.KnowledgeIds)
            {
                var knowledgeVaultIds = await svc.GetKnowledgeVaultIdsAsync(knowledgeId, ct);
                if (knowledgeVaultIds.Count == 0)
                {
                    if (sandboxVaultId.HasValue || !hasAllVaultsAccess)
                    {
                        return Results.Json(
                            new { error = "Access denied to one or more source knowledge items." },
                            statusCode: 403);
                    }
                }
                else
                {
                    foreach (var vaultId in knowledgeVaultIds)
                    {
                        sourceVaultIds.Add(vaultId);
                    }
                }
            }

            foreach (var vaultId in sourceVaultIds)
            {
                var hasSourceAccess = await VaultEndpoints.HasVaultAccessAsync(
                    context, vaultAccessService, vaultId, requireWrite: true, ct: ct);
                if (!hasSourceAccess)
                {
                    return Results.Json(
                        new { error = "Access denied to one or more source vaults." },
                        statusCode: 403);
                }
            }

            try
            {
                var result = await svc.BatchMoveToVaultAsync(req.KnowledgeIds, req.TargetVaultId, ct);
                return Results.Ok(result);
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        }).Produces<BatchMoveResult>().Produces(400).Produces(409);

        group.MapPost("/{id:guid}/reprocess", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            CancellationToken ct) =>
        {
            // B4-R6-03: Check write access across ALL of this knowledge item's vaults
            // (blocking read-only, multi-vault .Any, unvaulted, and sandbox bypasses).
            var vaultIds = await svc.GetKnowledgeVaultIdsAsync(id, ct);
            if (!await HasFullKnowledgeAccessAsync(context, vaultAccessService, vaultIds, requireWrite: true, ct: ct))
                return Results.Json(new { error = "Access denied. Write permission required." }, statusCode: 403);

            try
            {
                var result = await svc.ReprocessKnowledgeAsync(id, ct);
                return result is null
                    ? Results.NotFound(new { error = "Knowledge item not found" })
                    : Results.Ok(result);
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        }).Produces<ReprocessResult>().Produces(404).Produces(409);

        group.MapGet("/stats", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid? vaultId = null,
            CancellationToken ct = default) =>
        {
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
            return Results.Ok(await svc.GetStatisticsAsync(ct, accessibleVaultIds, vaultId, strictVaultScope: sandboxVaultId.HasValue));
        }).Produces<KnowledgeStatsResponse>();

        // CLI-compatible statistics endpoint: returns shape expected by KnowzApiClient
        group.MapGet("/statistics", async (
            KnowledgeService svc,
            VaultService vaultSvc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid? vaultId = null,
            CancellationToken ct = default) =>
        {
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
            var stats = await svc.GetStatisticsAsync(ct, accessibleVaultIds, vaultId, strictVaultScope: sandboxVaultId.HasValue);
            var vaults = await vaultSvc.ListVaultsAsync(false, ct);

            // Return in the shape the CLI's KnowzApiClient expects (wrapped in ApiResponse)
            var totalVaults = vaultId.HasValue
                ? vaults.Vaults.Count(v => v.Id == vaultId.Value && (accessibleVaultIds == null || accessibleVaultIds.Contains(v.Id)))
                : accessibleVaultIds != null
                    ? vaults.Vaults.Count(v => accessibleVaultIds.Contains(v.Id))
                    : vaults.Vaults.Count;

            var typeCounts = stats.ByType.ToDictionary(t => t.Type, t => t.Count);

            return Results.Ok(new
            {
                success = true,
                data = new
                {
                    totalKnowledge = stats.TotalKnowledgeItems,
                    totalVaults = totalVaults,
                    totalPersons = 0,
                    totalLocations = 0,
                    totalEvents = 0,
                    storageUsed = (long?)null,
                    typeCounts = typeCounts
                }
            });
        });

        // Quick knowledge creation: simplified endpoint for CLI
        group.MapPost("/quick", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            CreateKnowledgeRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Content))
                return Results.BadRequest(new { error = "content is required" });

            if (req.Content.Length > 1_048_576)
                return Results.BadRequest(new { error = "Content exceeds maximum allowed size of 1MB" });

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var effectiveVaultId = req.VaultId;
            if (!string.IsNullOrWhiteSpace(effectiveVaultId) && !Guid.TryParse(effectiveVaultId, out _))
            {
                return sandboxVaultId.HasValue
                    ? Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403)
                    : Results.BadRequest(new { error = "vaultId must be a valid GUID" });
            }

            if (sandboxVaultId.HasValue)
            {
                if (string.IsNullOrWhiteSpace(effectiveVaultId))
                    effectiveVaultId = sandboxVaultId.Value.ToString("D");
                else if (!Guid.TryParse(effectiveVaultId, out var parsedSandboxTarget) || parsedSandboxTarget != sandboxVaultId.Value)
                    return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);
            }

            // Resolve the final target vault (including IsDefault / sole-vault fallback) BEFORE checking write access
            var resolvedTargetVaultId = await svc.ResolveCreateTargetVaultIdAsync(effectiveVaultId, ct);
            if (resolvedTargetVaultId.HasValue)
            {
                if (sandboxVaultId.HasValue && resolvedTargetVaultId.Value != sandboxVaultId.Value)
                    return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);

                var hasAccess = await VaultEndpoints.HasVaultAccessAsync(
                    context, vaultAccessService, resolvedTargetVaultId.Value, requireWrite: true, ct: ct);
                if (!hasAccess)
                    return Results.Json(new { error = "Access denied to the target vault." }, statusCode: 403);

                effectiveVaultId = resolvedTargetVaultId.Value.ToString("D");
            }
            else if (sandboxVaultId.HasValue || !await HasAllVaultsAccessForContextAsync(context, vaultAccessService, ct))
            {
                return Results.Json(new { error = "Access denied: a writable vaultId is required." }, statusCode: 403);
            }

            var userId = VaultEndpoints.GetUserIdFromContext(context);

            // Use placeholder when caller didn't supply a title — EnrichmentBackgroundService
            // regenerates via GenerateTitleAsync from combined content + attachments.
            var title = req.Title ?? "Untitled";

            var result = await svc.CreateKnowledgeAsync(
                req.Content,
                title,
                req.Type ?? "Note",
                effectiveVaultId,
                req.Tags ?? new List<string>(),
                req.Source,
                ct,
                userId);

            // Return in ApiResponse<KnowledgeDto> shape for CLI compatibility
            return Results.Ok(new
            {
                success = true,
                data = new
                {
                    id = result.Id,
                    title = title,
                    content = req.Content,
                    type = req.Type ?? "Note",
                    vaultId = req.VaultId,
                    tags = string.Join(", ", req.Tags ?? new List<string>()),
                    createdAt = DateTime.UtcNow,
                    summary = (string?)null
                }
            });
        }).Produces<object>(200).Produces(400);

        group.MapGet("/{id:guid}/enrichment-status", async (
            SelfHostedDbContext db,
            ITenantProvider tenantProvider,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            CancellationToken ct) =>
        {
            var callerTenantId = tenantProvider.TenantId;

            // Check knowledge item exists (query filter already scopes by tenant)
            var knowledge = await db.KnowledgeItems
                .AsNoTracking()
                .Where(k => k.Id == id)
                .Select(k => new { k.IsIndexed, k.IndexedAt, k.UpdatedAt })
                .FirstOrDefaultAsync(ct);

            if (knowledge == null)
                return Results.NotFound(new { error = "Knowledge item not found" });

            var vaultIds = await db.KnowledgeVaults
                .AsNoTracking()
                .Where(kv => kv.KnowledgeId == id)
                .Select(kv => kv.VaultId)
                .ToListAsync(ct);

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            if (accessibleVaultIds != null)
            {
                if ((vaultIds.Count == 0 && sandboxVaultId.HasValue)
                    || (vaultIds.Count > 0 && !vaultIds.Any(v => accessibleVaultIds.Contains(v))))
                    return Results.Json(new { error = "Access denied to this knowledge item." }, statusCode: 403);
            }

            if (!await (await KnowledgeService.OrdinaryKnowledgeAsync(db, ct)).AnyAsync(k => k.Id == id, ct))
                return Results.Json(new { error = PortableProcessingPolicy.BlockedMessage }, statusCode: StatusCodes.Status409Conflict);

            // Check enrichment outbox for the latest status (no query filter — scope by tenant explicitly)
            var outboxItem = await db.EnrichmentOutbox
                .AsNoTracking()
                .Where(e => e.KnowledgeId == id && e.TenantId == callerTenantId)
                .OrderByDescending(e => e.CreatedAt)
                .FirstOrDefaultAsync(ct);

            string status;
            if (outboxItem != null)
            {
                status = outboxItem.Status switch
                {
                    EnrichmentStatus.Pending => "pending",
                    EnrichmentStatus.Processing => "processing",
                    EnrichmentStatus.Completed => "completed",
                    EnrichmentStatus.Failed => "failed",
                    _ => "pending"
                };
            }
            else
            {
                // No outbox entry: infer from knowledge item state
                status = knowledge.IsIndexed ? "completed" : "pending";
            }

            return Results.Ok(new
            {
                status,
                aiUnavailable = context.RequestServices.GetService<IOpenAIService>() is null or NoOpOpenAIService,
                isIndexed = knowledge.IsIndexed,
                updatedAt = knowledge.UpdatedAt != default ? knowledge.UpdatedAt.ToString("o") : knowledge.IndexedAt?.ToString("o")
            });
        }).Produces<object>().Produces(404);

        // Re-enrich a single knowledge item (triggers re-summarization, re-indexing, BriefSummary generation)
        group.MapPost("/{id:guid}/re-enrich", async (
            SelfHostedDbContext db,
            ITenantProvider tenantProvider,
            IEnrichmentOutboxWriter enrichmentWriter,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            CancellationToken ct) =>
        {
            var knowledge = await db.KnowledgeItems
                .Where(k => k.Id == id)
                .Select(k => new { k.Id, k.TenantId })
                .FirstOrDefaultAsync(ct);

            if (knowledge == null)
                return Results.NotFound(new { error = "Knowledge item not found" });

            var vaultIds = await db.KnowledgeVaults
                .AsNoTracking()
                .Where(kv => kv.KnowledgeId == id)
                .Select(kv => kv.VaultId)
                .ToListAsync(ct);

            if (!await HasFullKnowledgeAccessAsync(context, vaultAccessService, vaultIds, requireWrite: true, ct: ct))
                return Results.Json(new { error = "Access denied. Write permission required." }, statusCode: 403);

            if (await PortableProcessingPolicy.IsProtectedAsync(db, id, ct)
                || !await (await KnowledgeService.OrdinaryKnowledgeAsync(db, ct)).AnyAsync(k => k.Id == id, ct))
                return Results.Json(new { error = PortableProcessingPolicy.BlockedMessage }, statusCode: StatusCodes.Status409Conflict);

            await enrichmentWriter.EnqueueAsync(knowledge.Id, knowledge.TenantId, ct);
            return Results.Accepted(value: new { message = "Re-enrichment queued", knowledgeId = id });
        }).Produces<object>(202).Produces(404).Produces(409);

        // Bulk re-enrich all items missing BriefSummary or that haven't been indexed
        group.MapPost("/re-enrich-all", async (
            SelfHostedDbContext db,
            ITenantProvider tenantProvider,
            IEnrichmentOutboxWriter enrichmentWriter,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            CancellationToken ct) =>
        {
            if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
                return AuthorizationHelpers.Forbidden("Bulk re-enrichment is not permitted in a sandboxed vault session.");

            if (!AuthorizationHelpers.IsAdminOrAbove(context))
                return AuthorizationHelpers.Forbidden("Admin access required.");

            var callerTenantId = AuthorizationHelpers.GetCallerTenantId(context) ?? db.CurrentTenantId;
            if (!await TenantMembershipResolver.IsTenantActiveStrictAsync(db, callerTenantId, ct))
                return AuthorizationHelpers.Forbidden("Tenant is inactive.");

            if (!AuthorizationHelpers.IsSuperAdmin(context))
            {
                var callerId = AuthorizationHelpers.GetCallerId(context);
                if (!callerId.HasValue || !await vaultAccessService.HasAllVaultsAccessAsync(callerId.Value, ct))
                    return AuthorizationHelpers.Forbidden("Vault-restricted administrators cannot trigger tenant-wide bulk re-enrichment.");
            }

            // Report only eligible work; inactive recovery records and protected rows stay locked.
            var itemsToReEnrich = await (await KnowledgeService.OrdinaryKnowledgeAsync(db, ct))
                .Where(k => k.BriefSummary == null || !k.IsIndexed)
                .Select(k => new { k.Id, k.TenantId })
                .Take(200) // Safety cap
                .ToListAsync(ct);

            var enqueued = 0;
            foreach (var item in itemsToReEnrich)
            {
                await enrichmentWriter.EnqueueAsync(item.Id, item.TenantId, ct);
                enqueued++;
            }

            return Results.Ok(new
            {
                message = $"Re-enrichment queued for {enqueued} items",
                totalFound = itemsToReEnrich.Count,
                enqueued
            });
        }).Produces<object>(200);

        // --- Relationship endpoints ---

        group.MapGet("/{id:guid}/relationships", async (
            SelfHostedDbContext db,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            CancellationToken ct) =>
        {
            // Verify the knowledge item exists (query filter scopes by tenant)
            var exists = await db.KnowledgeItems.AnyAsync(k => k.Id == id, ct);
            if (!exists)
                return Results.NotFound(new { error = "Knowledge item not found" });

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            var vaultIds = await db.KnowledgeVaults
                .AsNoTracking()
                .Where(kv => kv.KnowledgeId == id)
                .Select(kv => kv.VaultId)
                .ToListAsync(ct);

            if (accessibleVaultIds != null)
            {
                if ((vaultIds.Count == 0 && sandboxVaultId.HasValue)
                    || (vaultIds.Count > 0 && !vaultIds.Any(v => accessibleVaultIds.Contains(v))))
                    return Results.Json(new { error = "Access denied to this knowledge item." }, statusCode: 403);
            }

            var tenantId = db.CurrentTenantId;
            var protectedVaultIds = await SelfHostedInlineSyncPolicy.GetProtectedVaultIdsAsync(db, tenantId, ct);
            if (!await KnowledgeService.OrdinaryKnowledge(db, protectedVaultIds).AnyAsync(k => k.Id == id, ct))
                return Results.Json(new { error = PortableProcessingPolicy.BlockedMessage }, statusCode: StatusCodes.Status409Conflict);

            var allowedRelatedQuery = KnowledgeService.OrdinaryKnowledge(db, protectedVaultIds);
            if (accessibleVaultIds != null)
            {
                allowedRelatedQuery = sandboxVaultId.HasValue
                    ? allowedRelatedQuery.Where(k =>
                        db.KnowledgeVaults.Any(kv => kv.TenantId == tenantId && kv.KnowledgeId == k.Id && accessibleVaultIds.Contains(kv.VaultId)))
                    : allowedRelatedQuery.Where(k =>
                        db.KnowledgeVaults.Any(kv => kv.TenantId == tenantId && kv.KnowledgeId == k.Id && accessibleVaultIds.Contains(kv.VaultId))
                        || !db.KnowledgeVaults.Any(kv => kv.TenantId == tenantId && kv.KnowledgeId == k.Id));
            }
            var allowedRelatedIds = allowedRelatedQuery.Select(k => k.Id);

            var relationships = await db.KnowledgeRelationships
                .AsNoTracking()
                .Where(r => r.TenantId == tenantId
                    && !r.IsDeleted
                    && (r.SourceKnowledgeId == id || r.TargetKnowledgeId == id)
                    && allowedRelatedIds.Contains(r.SourceKnowledgeId)
                    && allowedRelatedIds.Contains(r.TargetKnowledgeId))
                .Select(r => new
                {
                    r.Id,
                    r.SourceKnowledgeId,
                    r.TargetKnowledgeId,
                    RelationshipType = r.RelationshipType.ToString(),
                    r.Confidence,
                    r.Weight,
                    r.IsBidirectional,
                    r.IsAutoDetected,
                    r.Metadata,
                    r.CreatedAt,
                    r.UpdatedAt,
                    SourceTitle = r.SourceKnowledge != null ? r.SourceKnowledge.Title : null,
                    TargetTitle = r.TargetKnowledge != null ? r.TargetKnowledge.Title : null
                })
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync(ct);

            return Results.Ok(new { data = relationships, total = relationships.Count });
        }).Produces<object>().Produces(404);

        group.MapPost("/{id:guid}/relationships", async (
            SelfHostedDbContext db,
            ITenantProvider tenantProvider,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid id,
            CreateRelationshipRequest req,
            CancellationToken ct) =>
        {
            // Verify source knowledge exists
            var sourceExists = await db.KnowledgeItems.AnyAsync(k => k.Id == id, ct);
            if (!sourceExists)
                return Results.NotFound(new { error = "Source knowledge item not found" });

            // Verify target knowledge exists
            var targetExists = await db.KnowledgeItems.AnyAsync(k => k.Id == req.TargetKnowledgeId, ct);
            if (!targetExists)
                return Results.NotFound(new { error = "Target knowledge item not found" });

            if (id == req.TargetKnowledgeId)
                return Results.BadRequest(new { error = "Cannot create a relationship to itself" });

            // Enforce write RBAC across ALL containing vaults + sandbox on BOTH source and target
            var sourceVaultIds = await db.KnowledgeVaults
                .AsNoTracking()
                .Where(kv => kv.KnowledgeId == id)
                .Select(kv => kv.VaultId)
                .ToListAsync(ct);
            var targetVaultIds = await db.KnowledgeVaults
                .AsNoTracking()
                .Where(kv => kv.KnowledgeId == req.TargetKnowledgeId)
                .Select(kv => kv.VaultId)
                .ToListAsync(ct);

            if (!await HasFullKnowledgeAccessAsync(context, vaultAccessService, sourceVaultIds, requireWrite: true, ct: ct)
                || !await HasFullKnowledgeAccessAsync(context, vaultAccessService, targetVaultIds, requireWrite: true, ct: ct))
            {
                return Results.Json(new { error = "Access denied. Write permission required on both source and target items." }, statusCode: 403);
            }

            // Enforce ordinary custody on BOTH source and target
            var ordinaryCount = await (await KnowledgeService.OrdinaryKnowledgeAsync(db, ct))
                .CountAsync(k => k.Id == id || k.Id == req.TargetKnowledgeId, ct);
            if (ordinaryCount != 2)
                return Results.Json(new { error = PortableProcessingPolicy.BlockedMessage }, statusCode: StatusCodes.Status409Conflict);

            // Parse relationship type
            var relType = KnowledgeRelationshipType.RelatedTo;
            if (!string.IsNullOrWhiteSpace(req.RelationshipType) &&
                !Enum.TryParse<KnowledgeRelationshipType>(req.RelationshipType, ignoreCase: true, out relType))
            {
                return Results.BadRequest(new { error = $"Invalid relationship type: {req.RelationshipType}" });
            }

            // Symmetric normalization: always store smaller GUID as source for bidirectional
            var isBidirectional = req.IsBidirectional ?? true;
            var sourceId = id;
            var targetId = req.TargetKnowledgeId;
            if (isBidirectional && sourceId.CompareTo(targetId) > 0)
            {
                (sourceId, targetId) = (targetId, sourceId);
            }

            // Idempotent upsert: check if relationship already exists
            var existing = await db.KnowledgeRelationships
                .FirstOrDefaultAsync(r => r.SourceKnowledgeId == sourceId && r.TargetKnowledgeId == targetId, ct);

            if (existing != null)
            {
                // Update existing relationship
                existing.RelationshipType = relType;
                existing.Confidence = req.Confidence ?? existing.Confidence;
                existing.Weight = req.Weight ?? existing.Weight;
                existing.IsBidirectional = isBidirectional;
                existing.Metadata = req.Metadata ?? existing.Metadata;
                existing.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                return Results.Ok(new
                {
                    id = existing.Id,
                    sourceKnowledgeId = existing.SourceKnowledgeId,
                    targetKnowledgeId = existing.TargetKnowledgeId,
                    relationshipType = existing.RelationshipType.ToString(),
                    existing.Confidence,
                    existing.Weight,
                    existing.IsBidirectional,
                    existing.IsAutoDetected,
                    existing.Metadata,
                    existing.CreatedAt,
                    existing.UpdatedAt
                });
            }

            var relationship = new KnowledgeRelationship
            {
                TenantId = tenantProvider.TenantId,
                SourceKnowledgeId = sourceId,
                TargetKnowledgeId = targetId,
                RelationshipType = relType,
                Confidence = req.Confidence ?? 1.0,
                Weight = req.Weight ?? 1.0,
                IsBidirectional = isBidirectional,
                Metadata = req.Metadata
            };

            db.KnowledgeRelationships.Add(relationship);
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/v1/knowledge/{id}/relationships", new
            {
                relationship.Id,
                relationship.SourceKnowledgeId,
                relationship.TargetKnowledgeId,
                RelationshipType = relationship.RelationshipType.ToString(),
                relationship.Confidence,
                relationship.Weight,
                relationship.IsBidirectional,
                relationship.IsAutoDetected,
                relationship.Metadata,
                relationship.CreatedAt,
                relationship.UpdatedAt
            });
        }).Produces<object>(201).Produces(400).Produces(404);

        group.MapDelete("/relationships/{relationshipId:guid}", async (
            SelfHostedDbContext db,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            Guid relationshipId,
            CancellationToken ct) =>
        {
            var relationship = await db.KnowledgeRelationships
                .FirstOrDefaultAsync(r => r.Id == relationshipId, ct);

            if (relationship is null)
                return Results.NotFound(new { error = "Relationship not found" });

            var sourceVaultIds = await db.KnowledgeVaults
                .AsNoTracking()
                .Where(kv => kv.KnowledgeId == relationship.SourceKnowledgeId)
                .Select(kv => kv.VaultId)
                .ToListAsync(ct);
            var targetVaultIds = await db.KnowledgeVaults
                .AsNoTracking()
                .Where(kv => kv.KnowledgeId == relationship.TargetKnowledgeId)
                .Select(kv => kv.VaultId)
                .ToListAsync(ct);

            if (!await HasFullKnowledgeAccessAsync(context, vaultAccessService, sourceVaultIds, requireWrite: true, ct: ct)
                || !await HasFullKnowledgeAccessAsync(context, vaultAccessService, targetVaultIds, requireWrite: true, ct: ct))
            {
                return Results.Json(new { error = "Access denied. Write permission required on both source and target items." }, statusCode: 403);
            }

            var expectedEndpoints = relationship.SourceKnowledgeId == relationship.TargetKnowledgeId ? 1 : 2;
            var ordinaryCount = await (await KnowledgeService.OrdinaryKnowledgeAsync(db, ct))
                .CountAsync(k => k.Id == relationship.SourceKnowledgeId || k.Id == relationship.TargetKnowledgeId, ct);
            if (ordinaryCount != expectedEndpoints)
                return Results.Json(new { error = PortableProcessingPolicy.BlockedMessage }, statusCode: StatusCodes.Status409Conflict);

            relationship.IsDeleted = true;
            relationship.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            return Results.Ok(new { deleted = true, id = relationshipId });
        }).Produces<object>().Produces(404);
    }

    /// <summary>
    /// Maps the knowledge-item-types endpoint at the root API group level.
    /// Call this from Program.cs: app.MapKnowledgeItemTypesEndpoints();
    /// </summary>
    public static void MapKnowledgeItemTypesEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1").WithTags("Knowledge");

        group.MapGet("/knowledge-item-types", () =>
        {
            var types = Enum.GetValues<KnowledgeType>()
                .Select(t => new { name = t.ToString(), value = (int)t })
                .ToList();

            return Results.Ok(new { success = true, data = types });
        });
    }

    /// <summary>
    /// Maps the per-item commit-history query endpoint under the vault-scoped
    /// URL space. Call this from Program.cs: app.MapVaultKnowledgeCommitHistoryEndpoints().
    ///
    /// Route: GET /api/v1/vaults/{vaultId:guid}/knowledge/{knowledgeId:guid}/commit-history
    ///
    /// </summary>
    public static void MapVaultKnowledgeCommitHistoryEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/vaults").WithTags("Knowledge");

        group.MapGet("/{vaultId:guid}/knowledge/{knowledgeId:guid}/commit-history", async (
            KnowledgeService svc,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext db,
            HttpContext context,
            Guid vaultId,
            Guid knowledgeId,
            int page = 1,
            int pageSize = 20,
            CancellationToken ct = default) =>
        {
            page = Math.Max(page, 1);
            pageSize = Math.Clamp(pageSize, 1, 100);

            var tenantId = db.CurrentTenantId;
            if (await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct))
            {
                return AuthorizationHelpers.Forbidden("Tenant is suspended or inactive.");
            }

            // Auth step 1: enforce sandbox containment and caller access to the vault in the URL path.
            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            if (sandboxVaultId.HasValue && vaultId != sandboxVaultId.Value)
            {
                return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
            }

            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            if (accessibleVaultIds != null && !accessibleVaultIds.Contains(vaultId))
            {
                return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
            }

            if (!await db.Vaults.AsNoTracking().AnyAsync(v => v.Id == vaultId && v.TenantId == tenantId && !v.IsDeleted, ct))
            {
                return Results.NotFound(new { error = "Vault not found." });
            }

            // Auth step 2: knowledge item must belong to the vault in the URL path.
            var vaultIds = await svc.GetKnowledgeVaultIdsAsync(knowledgeId, ct);
            if (!vaultIds.Contains(vaultId))
            {
                return Results.NotFound(new { error = "Knowledge item not found in this vault." });
            }

            // B4-R8-02: Reject protected vaults and non-ordinary target items with 409 Conflict.
            var protectedVaultIds = await SelfHostedInlineSyncPolicy.GetProtectedVaultIdsAsync(db, tenantId, ct);
            if (protectedVaultIds.Contains(vaultId)
                || !await KnowledgeService.OrdinaryKnowledge(db, protectedVaultIds).AnyAsync(k => k.Id == knowledgeId, ct))
            {
                return Results.Json(new { error = PortableProcessingPolicy.BlockedMessage }, statusCode: StatusCodes.Status409Conflict);
            }

            var (items, total) = await svc.GetCommitHistoryForItemAsync(
                knowledgeId, page, pageSize, ct, vaultId: vaultId, accessibleVaultIds: accessibleVaultIds);
            return Results.Ok(new CommitHistoryResponse(items, total, page, pageSize));
        }).Produces<CommitHistoryResponse>().Produces(403).Produces(404).Produces(409);
    }

    /// <summary>
    /// Returns true only when the caller is NOT sandboxed and either has no user ID (legacy API key)
    /// or has unrestricted all-vaults access.
    /// </summary>
    internal static async Task<bool> HasAllVaultsAccessForContextAsync(
        HttpContext context,
        IVaultAccessService vaultAccessService,
        CancellationToken ct = default)
    {
        if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
            return false;

        var userId = VaultEndpoints.GetUserIdFromContext(context);
        if (!userId.HasValue)
            return true;

        return await vaultAccessService.HasAllVaultsAccessAsync(userId.Value, ct);
    }

    /// <summary>
    /// Enforces B4-R5-04 multi-vault .All(CanRead &amp;&amp; CanWrite/CanDelete) and unvaulted-item denial
    /// across self-hosted mutation/delete endpoints:
    /// - Unvaulted items (vaultIds.Count == 0): denied whenever sandboxed or lacking HasAllVaultsAccess.
    /// - Vaulted items: EVERY containing vault must satisfy HasVaultAccessAsync (including sandbox match).
    /// </summary>
    internal static async Task<bool> HasFullKnowledgeAccessAsync(
        HttpContext context,
        IVaultAccessService vaultAccessService,
        IReadOnlyCollection<Guid> vaultIds,
        bool requireWrite = false,
        bool requireDelete = false,
        CancellationToken ct = default)
    {
        var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
        if (vaultIds.Count == 0)
        {
            if (sandboxVaultId.HasValue)
                return false;

            if (requireWrite || requireDelete)
                return await HasAllVaultsAccessForContextAsync(context, vaultAccessService, ct);

            return true;
        }

        foreach (var vaultId in vaultIds.Distinct())
        {
            if (!await VaultEndpoints.HasVaultAccessAsync(
                context, vaultAccessService, vaultId,
                requireWrite: requireWrite, requireDelete: requireDelete, ct: ct))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Enforces B4-R5-05 write/admin RBAC and sandbox gate for tenant-global entity/tag mutations.
    /// </summary>
    internal static async Task<bool> CanMutateGlobalCatalogAsync(
        HttpContext context,
        IVaultAccessService vaultAccessService,
        bool requireAllVaultsOrAdmin,
        CancellationToken ct = default)
    {
        if (VaultEndpoints.GetSandboxVaultId(context).HasValue)
            return false;

        if (context.User.IsInRole("Viewer"))
            return false;

        var db = context.RequestServices?.GetService<SelfHostedDbContext>();
        if (db is not null)
        {
            var tenantIdForCheck = VaultEndpoints.GetTenantIdFromContext(context) ?? db.CurrentTenantId;
            if (tenantIdForCheck != Guid.Empty &&
                !await TenantMembershipResolver.IsTenantNotSuspendedAsync(db, tenantIdForCheck, ct))
            {
                return false;
            }
        }

        if (AuthorizationHelpers.IsSuperAdmin(context))
            return true;

        var userId = VaultEndpoints.GetUserIdFromContext(context);
        if (!userId.HasValue)
            return true; // Legacy API key (non-sandboxed, non-suspended tenant)

        if (await vaultAccessService.HasAllVaultsAccessAsync(userId.Value, ct))
            return true;

        if (requireAllVaultsOrAdmin)
            return false;

        var tenantId = VaultEndpoints.GetTenantIdFromContext(context);
        if (!tenantId.HasValue)
            return false;

        var grants = await vaultAccessService.GetUserVaultAccessAsync(userId.Value, tenantId.Value, ct);
        return grants.Any(g => g.CanRead && g.CanWrite);
    }
}
