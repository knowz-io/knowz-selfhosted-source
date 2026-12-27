using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Application.Services.GitCommitHistory;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.API.Endpoints;

public static class GitSyncEndpoints
{
    public static void MapGitSyncEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/vaults/{vaultId:guid}/git-sync")
            .WithTags("GitSync");

        // POST /api/v1/vaults/{vaultId}/git-sync — Configure git repo for vault
        group.MapPost("/", async (
            HttpContext context,
            Guid vaultId,
            [FromBody] ConfigureGitSyncRequest request,
            GitSyncService gitSyncService,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext db,
            CancellationToken ct) =>
        {
            var gateFailure = await AuthorizeGitSyncVaultAsync(
                context, vaultId, vaultAccessService, db,
                adminDeniedMessage: "Admin access required for git sync configuration.",
                requireWrite: true,
                rejectProtectedVault: true,
                ct);
            if (gateFailure != null)
                return gateFailure;

            // Defense-in-depth: reject out-of-range CommitHistoryDepth with a 400 before
            // hitting the service layer (which also enforces the ceiling).
            if (request.CommitHistoryDepth.HasValue &&
                (request.CommitHistoryDepth.Value < 1 || request.CommitHistoryDepth.Value > 2000))
            {
                return Results.BadRequest(new
                {
                    error = $"CommitHistoryDepth must be between 1 and 2000 (got {request.CommitHistoryDepth.Value})."
                });
            }

            // B4-R9-C2: Reject local filesystem paths, non-HTTP(S) schemes, and loopback/private/metadata SSRF URLs.
            var (urlValid, urlError) = GitSyncService.ValidateRepositoryUrl(request.Url);
            if (!urlValid)
            {
                return Results.BadRequest(new { error = urlError ?? "Invalid repository URL." });
            }

            try
            {
                var result = await gitSyncService.ConfigureAsync(
                    vaultId, request.Url, request.Branch, request.Pat, request.FilePatterns,
                    request.TrackCommitHistory, request.CommitHistoryDepth, ct);
                return Results.Ok(new GitSyncStatusDto
                {
                    Id = result.Id,
                    VaultId = result.VaultId,
                    RepositoryUrl = result.RepositoryUrl,
                    Branch = result.Branch,
                    LastSyncCommitSha = result.LastSyncCommitSha,
                    LastSyncAt = result.LastSyncAt,
                    Status = result.Status,
                    FilePatterns = result.FilePatterns,
                    ErrorMessage = result.ErrorMessage,
                    CreatedAt = result.CreatedAt,
                    TrackCommitHistory = result.TrackCommitHistory,
                    CommitHistoryDepth = result.CommitHistoryDepth
                });
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).Produces<GitSyncStatusDto>();

        // GET /api/v1/vaults/{vaultId}/git-sync — Get config + status
        group.MapGet("/", async (
            HttpContext context,
            Guid vaultId,
            GitSyncService gitSyncService,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext db,
            CancellationToken ct) =>
        {
            var gateFailure = await AuthorizeGitSyncVaultAsync(
                context, vaultId, vaultAccessService, db,
                adminDeniedMessage: "Admin access required for git sync configuration.",
                requireWrite: false,
                rejectProtectedVault: false,
                ct);
            if (gateFailure != null)
                return gateFailure;

            var status = await gitSyncService.GetStatusAsync(vaultId, ct);
            return status != null ? Results.Ok(status) : Results.NotFound();
        }).Produces<GitSyncStatusDto>();

        // POST /api/v1/vaults/{vaultId}/git-sync/trigger — Trigger manual sync
        group.MapPost("/trigger", async (
            HttpContext context,
            Guid vaultId,
            GitSyncService gitSyncService,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext db,
            CancellationToken ct) =>
        {
            var gateFailure = await AuthorizeGitSyncVaultAsync(
                context, vaultId, vaultAccessService, db,
                adminDeniedMessage: "Admin access required for git sync operations.",
                requireWrite: true,
                rejectProtectedVault: true,
                ct);
            if (gateFailure != null)
                return gateFailure;

            try
            {
                await gitSyncService.TriggerSyncAsync(vaultId, ct);
                return Results.Ok(new { message = "Sync queued successfully." });
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // GET /api/v1/vaults/{vaultId}/git-sync/history — Sync history
        group.MapGet("/history", async (
            HttpContext context,
            Guid vaultId,
            GitSyncService gitSyncService,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext db,
            CancellationToken ct) =>
        {
            var gateFailure = await AuthorizeGitSyncVaultAsync(
                context, vaultId, vaultAccessService, db,
                adminDeniedMessage: "Admin access required for git sync operations.",
                requireWrite: false,
                rejectProtectedVault: false,
                ct);
            if (gateFailure != null)
                return gateFailure;

            var history = await gitSyncService.GetHistoryAsync(vaultId, ct);
            return Results.Ok(history);
        }).Produces<List<GitSyncHistoryDto>>();

        // DELETE /api/v1/vaults/{vaultId}/git-sync — Remove config
        group.MapDelete("/", async (
            HttpContext context,
            Guid vaultId,
            GitSyncService gitSyncService,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext db,
            CancellationToken ct) =>
        {
            var gateFailure = await AuthorizeGitSyncVaultAsync(
                context, vaultId, vaultAccessService, db,
                adminDeniedMessage: "Admin access required for git sync configuration.",
                requireWrite: true,
                rejectProtectedVault: false,
                ct);
            if (gateFailure != null)
                return gateFailure;

            try
            {
                var removed = await gitSyncService.RemoveAsync(vaultId, ct);
                return removed ? Results.NoContent() : Results.NotFound();
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        });

        // POST /api/v1/vaults/{vaultId}/git-sync/repositories/{repositoryId}/commits/relink
        // Admin-only backfill endpoint for commit → file References edges.
        // Reads changedFilePaths from each commit row's PlatformData and re-runs the
        // shared file-resolution helper. Pre-NODE-3 rows (missing changedFilePaths) are
        // counted as "skipped" — they need a fresh repo sync to recover.
        //
        group.MapPost("/repositories/{repositoryId:guid}/commits/relink", async (
            HttpContext context,
            Guid vaultId,
            Guid repositoryId,
            CommitRelinkService relinkService,
            IVaultAccessService vaultAccessService,
            SelfHostedDbContext db,
            CancellationToken ct) =>
        {
            // Gates 1-4: admin-only, active tenant, sandbox + vault write access, and protected-vault 409.
            var gateFailure = await AuthorizeGitSyncVaultAsync(
                context, vaultId, vaultAccessService, db,
                adminDeniedMessage: "Admin access required for commit relink.",
                requireWrite: true,
                rejectProtectedVault: true,
                ct);
            if (gateFailure != null)
                return gateFailure;

            // Gate 5: repository must exist in caller's tenant, be live, AND belong to the named vault.
            var tenantId = db.CurrentTenantId;
            var repo = await db.GitRepositories
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(g => g.Id == repositoryId && g.TenantId == tenantId && !g.IsDeleted, ct);
            if (repo == null || repo.VaultId != vaultId)
                return Results.NotFound(new { error = "Repository not found in this vault." });

            try
            {
                var result = await relinkService.RelinkRepositoryAsync(repositoryId, ct);
                return Results.Ok(result);
            }
            catch (SealedItemLockedException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .Produces<CommitBackfillResult>()
        .Produces(403)
        .Produces(404)
        .Produces(409);
    }

    private static async Task<IResult?> AuthorizeGitSyncVaultAsync(
        HttpContext context,
        Guid vaultId,
        IVaultAccessService vaultAccessService,
        SelfHostedDbContext db,
        string adminDeniedMessage,
        bool requireWrite,
        bool rejectProtectedVault,
        CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAdminOrAbove(context))
            return AuthorizationHelpers.Forbidden(adminDeniedMessage);

        var tenantId = db.CurrentTenantId;
        if (await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct))
            return AuthorizationHelpers.Forbidden("Tenant is suspended or inactive.");

        var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
        if (sandboxVaultId.HasValue && vaultId != sandboxVaultId.Value)
            return AuthorizationHelpers.Forbidden("Access denied to this vault.");

        var userId = VaultEndpoints.GetUserIdFromContext(context);
        if (userId.HasValue)
        {
            var hasAll = await vaultAccessService.HasAllVaultsAccessAsync(userId.Value, ct);
            if (!hasAll && !await vaultAccessService.HasVaultAccessAsync(userId.Value, vaultId, requireWrite: requireWrite, ct: ct))
                return AuthorizationHelpers.Forbidden("Access denied to this vault.");
        }

        // B1-R8-H1: Always verify the target vault exists in the caller's tenant and is live,
        // even when the caller has all-vaults access (GitRepositories has no global query filter).
        var vaultExists = await db.Vaults.AsNoTracking()
            .AnyAsync(v => v.Id == vaultId && v.TenantId == tenantId && !v.IsDeleted, ct);
        if (!vaultExists)
            return Results.NotFound(new { error = "Vault not found." });

        if (rejectProtectedVault && await SelfHostedInlineSyncPolicy.IsProtectedVaultAsync(db, tenantId, vaultId, ct))
            return Results.Conflict(new { error = SelfHostedInlineSyncPolicy.Message });

        return null;
    }
}
