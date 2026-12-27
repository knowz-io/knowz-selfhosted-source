using Knowz.Core.Entities;
using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.API.Endpoints;

internal enum FileGrant { Read, Write, Delete }

/// <summary>Ordinary file custody is derived from the live owners in the authenticated installation.</summary>
internal sealed class OrdinaryFileScope(SelfHostedDbContext db, Guid actor, Guid tenant, bool allVaults, Guid? sandboxVaultId = null)
{
    public Guid ActorId => actor;
    public IQueryable<Guid> ReadableVaultIds => VaultIds(FileGrant.Read);

    internal static async Task<OrdinaryFileScope?> ResolveAsync(HttpContext context, CancellationToken ct)
    {
        var db = context.RequestServices.GetRequiredService<SelfHostedDbContext>();
        var user = await ArchivePortabilityEndpoints.ActorAsync(context, db, ct);
        if (user is null || user.Value.TenantId != db.CurrentTenantId ||
            !await db.Tenants.AnyAsync(t => t.Id == user.Value.TenantId && t.IsActive, ct))
            return null;
        var allVaults = await context.RequestServices.GetRequiredService<IVaultAccessService>().HasAllVaultsAccessAsync(user.Value.Id, ct);
        var sandboxVaultId = context.RequestServices.GetService<IMcpSandboxContext>()?.SandboxVaultId;
        return new OrdinaryFileScope(db, user.Value.Id, user.Value.TenantId, allVaults, sandboxVaultId);
    }

    public static async ValueTask<object?> RequireActor(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        return await RunAsync(http, async scope =>
        {
            http.Features.Set(scope);
            return (IResult)(await next(invocation))!;
        }, http.RequestAborted, effectful: !HttpMethods.IsGet(http.Request.Method) && !http.Request.Path.Equals("/api/v1/files/upload"));
    }

    // The user row's FK key lock serializes new memberships/grants (including the default allow
    // when no UserPermissions row exists). Existing grants can change without an FK check, so
    // lock those rows too. Typed archive writes retain their independent live revocation checks.
    internal static async Task<IResult> RunAsync(HttpContext http, Func<OrdinaryFileScope, Task<IResult>> operation,
        CancellationToken ct, bool effectful)
    {
        var db = http.RequestServices.GetRequiredService<SelfHostedDbContext>();
        var error = Results.StatusCode(StatusCodes.Status403Forbidden);
        var claimedActor = AuthorizationHelpers.GetCallerId(http);
        var claimedTenant = AuthorizationHelpers.GetCallerTenantId(http);
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(http) || !claimedActor.HasValue ||
            !claimedTenant.HasValue || claimedTenant.Value != db.CurrentTenantId) return error;
        if (!db.Database.IsRelational())
        {
            var resolved = await ResolveAsync(http, ct);
            return resolved == null ? error : await operation(resolved);
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(effectful
                ? System.Data.IsolationLevel.ReadCommitted : System.Data.IsolationLevel.RepeatableRead, ct);
            var user = claimedActor.Value;
            var tenantId = claimedTenant.Value;
            if (effectful) await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM "Users" WHERE "Id" = {user} FOR UPDATE;
                SELECT "Id" FROM "UserTenantMemberships" WHERE "UserId" = {user} ORDER BY "Id" FOR SHARE;
                SELECT "Id" FROM "UserPermissions" WHERE "UserId" = {user} ORDER BY "Id" FOR SHARE;
                SELECT "Id" FROM "UserVaultAccess" WHERE "UserId" = {user} ORDER BY "Id" FOR SHARE;
                SELECT "Id" FROM "Tenants" WHERE "Id" = {tenantId} FOR SHARE;
                SELECT knowz_sh_lock_ordinary_custody({tenantId});
                """, ct);
            var resolved = await ResolveAsync(http, ct);
            if (resolved == null) return error;
            try
            {
                var result = await operation(resolved);
                if (result is not IStatusCodeHttpResult { StatusCode: >= 400 })
                    await transaction.CommitAsync(ct);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Application and storage effects may already have run. Do not replay this callback
                // after an ambiguous acknowledgement. Domain refusals retain their wire contract.
                if (ex is SealedItemLockedException) throw;
                throw new InvalidOperationException("Ordinary file operation could not be completed.", ex);
            }
        });
    }

    public static OrdinaryFileScope From(HttpContext http) => http.Features.Get<OrdinaryFileScope>()!;

    private IQueryable<Guid> VaultIds(FileGrant grant) => db.Vaults.Where(v => v.TenantId == tenant && !v.IsDeleted &&
        (!sandboxVaultId.HasValue || v.Id == sandboxVaultId.Value) &&
        (allVaults ||
         db.UserVaultAccess.Any(a => a.TenantId == tenant && a.UserId == actor && a.VaultId == v.Id &&
             a.CanRead && (grant != FileGrant.Write || a.CanWrite) && (grant != FileGrant.Delete || a.CanDelete))))
        .Select(v => v.Id);

    private IQueryable<Guid> GrantedKnowledgeIds(FileGrant grant)
    {
        var vaults = VaultIds(grant);
        var liveVaults = db.Vaults.Where(v => v.TenantId == tenant && !v.IsDeleted).Select(v => v.Id);
        var livePlacements = db.KnowledgeVaults.Where(kv => kv.TenantId == tenant && liveVaults.Contains(kv.VaultId));
        var allPlacements = db.KnowledgeVaults.Where(kv => kv.TenantId == tenant);
        return db.KnowledgeItems.Where(k => k.TenantId == tenant && !k.IsDeleted &&
            livePlacements.Any(p => p.KnowledgeId == k.Id && vaults.Contains(p.VaultId)) &&
            (grant == FileGrant.Read || !allPlacements.Any(p => p.KnowledgeId == k.Id && !vaults.Contains(p.VaultId))))
            .Select(k => k.Id);
    }

    private async Task<IQueryable<Guid>> KnowledgeIdsAsync(FileGrant grant, CancellationToken ct)
    {
        var granted = GrantedKnowledgeIds(grant);
        var protectedVaultIds = await SelfHostedInlineSyncPolicy.GetProtectedVaultIdsAsync(db, tenant, ct);
        var query = PortableProcessingPolicy.AllowedKnowledge(db).Where(k => k.TenantId == tenant && !k.IsDeleted && granted.Contains(k.Id) &&
            k.EncryptedFieldsJson == null &&
            !db.ShPayloadKeyReferences.Any(r => r.TenantId == tenant && !r.IsDeleted && r.OwnerKind == "knowledge" && r.Role == "body" && r.OwnerId == k.Id));
        if (protectedVaultIds.Count > 0)
        {
            query = query.Where(k => !db.KnowledgeVaults.Any(p => p.TenantId == tenant && p.KnowledgeId == k.Id && protectedVaultIds.Contains(p.VaultId)));
        }
        return query.Select(k => k.Id);
    }

    private IQueryable<KnowledgeComment> Comments(IQueryable<Guid> owners) =>
        db.Comments.Where(c => c.TenantId == tenant && !c.IsDeleted && owners.Contains(c.KnowledgeId) &&
            !db.ShSealedComments.Any(s => s.TenantId == tenant && (s.Id == c.Id || s.LineageScope == "" &&
                s.OriginalCommentId == c.Id && s.KnowledgeId == c.KnowledgeId)));

    public async Task<bool> CanUseOwnerAsync(Guid ownerId, bool comment, FileGrant grant, CancellationToken ct)
    {
        var owners = await KnowledgeIdsAsync(grant, ct);
        return comment ? await VisibleCommentAsync(Comments(owners), ownerId, ct) : await owners.ContainsAsync(ownerId, ct);
    }

    public async Task<bool> CanRegisterAtAsync(Guid ownerId, bool comment, CancellationToken ct)
    {
        // Attaching a verified ordinary source to a destination that has transitioned to
        // protected returns the native custody conflict only after the caller proves its grant.
        var owners = GrantedKnowledgeIds(FileGrant.Write);
        var comments = db.Comments.Where(c => c.TenantId == tenant && !c.IsDeleted && owners.Contains(c.KnowledgeId));
        return comment ? await VisibleCommentAsync(comments, ownerId, ct) : await owners.ContainsAsync(ownerId, ct);
    }

    private static async Task<bool> VisibleCommentAsync(IQueryable<KnowledgeComment> comments, Guid id, CancellationToken ct)
    {
        var record = await comments.Where(c => c.Id == id).Select(c => new { c.PlatformData }).SingleOrDefaultAsync(ct);
        return record != null && OrdinaryCommentVisibility.IsVisible(record.PlatformData);
    }

    public async Task<IQueryable<Guid>> FileIdsAsync(FileGrant grant, CancellationToken ct, Guid[]? requestedIds = null)
    {
        var owners = await KnowledgeIdsAsync(grant, ct);
        var links = db.FileAttachments.Where(a => a.TenantId == tenant);
        if (requestedIds != null) links = links.Where(a => requestedIds.Contains(a.FileRecordId));
        var comments = Comments(owners);
        // Imported moderation metadata has historical casing and optional fields. Use the same parser as comment reads.
        var metadata = await comments.Where(c => c.PlatformData != null && links.Any(a => a.CommentId == c.Id))
            .Select(c => new { c.Id, c.PlatformData }).ToListAsync(ct);
        var hidden = metadata.Where(c => !OrdinaryCommentVisibility.IsVisible(c.PlatformData)).Select(c => c.Id).ToArray();
        var commentIds = comments.Where(c => !hidden.Contains(c.Id)).Select(c => c.Id);

        // B1-R11-H1: Pre-materialize all historical custody exclusions in standalone top-level queries
        // so EF Core 10 never propagates nested IgnoreQueryFilters() onto FileRecords or attachment queries.
        var sealedFileRows = await FileStorageService.SealedFileHistory(db, tenant)
            .AsNoTracking()
            .Select(s => new { s.Id, s.RootFileRecordId, s.BlobStorageId })
            .ToListAsync(ct);
        var sealedFileIds = sealedFileRows.Select(s => s.Id).ToHashSet();
        var sealedRootIds = sealedFileRows
            .Where(s => s.RootFileRecordId.HasValue)
            .Select(s => s.RootFileRecordId!.Value)
            .ToHashSet();
        var sealedStageBlobIds = await db.ShSealedFileStages
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => s.TenantId == tenant && s.BlobStorageId.HasValue)
            .Select(s => s.BlobStorageId!.Value)
            .ToListAsync(ct);
        var sealedStorageIds = sealedFileRows
            .Where(s => s.BlobStorageId.HasValue)
            .Select(s => s.BlobStorageId!.Value)
            .Concat(sealedStageBlobIds)
            .ToHashSet();

        var foreignPointerQuery = SelfHostedFileObjects.ForeignPointerIds(db, tenant);
        if (requestedIds != null) foreignPointerQuery = foreignPointerQuery.Where(id => requestedIds.Contains(id));
        var foreignPointerIds = await foreignPointerQuery.Distinct().ToListAsync(ct);

        var collidingHistoryPointerFileIds = await (
            from p in db.ShFileObjectReferences.IgnoreQueryFilters().AsNoTracking()
            join other in FileStorageService.FileHistory(db, tenant).AsNoTracking()
                on p.BlobStorageId equals other.Id
            where p.TenantId == tenant
                && (requestedIds == null || requestedIds.Contains(p.FileRecordId))
                && other.Id != p.FileRecordId
            select p.FileRecordId)
            .Distinct()
            .ToListAsync(ct);

        var sealedAttachmentQuery = db.ShSealedAttachments.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.TenantId == tenant);
        if (requestedIds != null) sealedAttachmentQuery = sealedAttachmentQuery.Where(a => requestedIds.Contains(a.FileRecordId));
        var sealedAttachmentFileIds = await sealedAttachmentQuery
            .Select(a => a.FileRecordId)
            .Distinct()
            .ToListAsync(ct);

        var keyRefFileQuery = db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.TenantId == tenant && r.OwnerKind == "file");
        if (requestedIds != null) keyRefFileQuery = keyRefFileQuery.Where(r => requestedIds.Contains(r.OwnerId));
        var keyRefFileIds = await keyRefFileQuery
            .Select(r => r.OwnerId)
            .Distinct()
            .ToListAsync(ct);

        var excludedFileIds = new HashSet<Guid>(sealedFileIds);
        excludedFileIds.UnionWith(sealedStorageIds);
        excludedFileIds.UnionWith(foreignPointerIds);
        excludedFileIds.UnionWith(collidingHistoryPointerFileIds);
        excludedFileIds.UnionWith(sealedAttachmentFileIds);
        excludedFileIds.UnionWith(keyRefFileIds);

        var pointers = db.ShFileObjectReferences.Where(p => p.TenantId == tenant);
        var files = db.FileRecords.Where(f => f.TenantId == tenant && !f.IsDeleted &&
            !db.FileAttachments.Any(a => a.FileRecordId == f.Id && a.TenantId != tenant) &&
            !pointers.Any(p => p.FileRecordId != f.Id && p.BlobStorageId == f.Id) &&
            !pointers.Any(p => p.FileRecordId == f.Id &&
                (p.BlobStorageId == Guid.Empty ||
                 pointers.Any(other => other.FileRecordId != f.Id && other.BlobStorageId == p.BlobStorageId))));

        if (excludedFileIds.Count > 0)
            files = files.Where(f => !excludedFileIds.Contains(f.Id));
        if (sealedFileIds.Count > 0)
            files = files.Where(f => !f.RootFileRecordId.HasValue || !sealedFileIds.Contains(f.RootFileRecordId.Value));
        if (sealedRootIds.Count > 0)
            files = files.Where(f => !sealedRootIds.Contains(f.RootFileRecordId ?? f.Id));
        if (sealedStorageIds.Count > 0)
            files = files.Where(f => !pointers.Any(p => p.FileRecordId == f.Id && sealedStorageIds.Contains(p.BlobStorageId)));

        if (requestedIds != null) files = files.Where(f => requestedIds.Contains(f.Id));
        files = files.Where(f =>
            (links.Any(a => a.FileRecordId == f.Id) || f.StagedByUserId == actor) &&
            !links.Any(a => a.FileRecordId == f.Id &&
                (a.KnowledgeId.HasValue == a.CommentId.HasValue ||
                 a.KnowledgeId.HasValue && !owners.Contains(a.KnowledgeId.Value) ||
                 a.CommentId.HasValue && !commentIds.Contains(a.CommentId.Value))));
        // Apply user/owner and physical custody before inspecting legacy private filename metadata.
        var privateNames = await files.Where(f => f.EncryptedFieldsJson != null).Select(f => new { f.Id, f.EncryptedFieldsJson }).ToListAsync(ct);
        var filenameOnly = privateNames.Where(f => ProtectedFileMetadata.ProtectsOnlyFileName(f.EncryptedFieldsJson!)).Select(f => f.Id).ToArray();
        return files.Where(f => f.EncryptedFieldsJson == null || filenameOnly.Contains(f.Id)).Select(f => f.Id);
    }

    public async Task<bool> CanUseFileAsync(Guid id, FileGrant grant, CancellationToken ct) =>
        await (await FileIdsAsync(grant, ct, [id])).ContainsAsync(id, ct);

    public async Task<bool> CanDeleteCommentTreeAsync(Guid commentId, bool deleteFiles, CancellationToken ct)
    {
        var commentIds = db.Comments.Where(c => c.TenantId == tenant && !c.IsDeleted && (c.Id == commentId || c.ParentCommentId == commentId))
            .Select(c => c.Id);
        var allowedComments = Comments(await KnowledgeIdsAsync(FileGrant.Write, ct)).Where(c => commentIds.Contains(c.Id));
        var affected = await allowedComments.Select(c => c.PlatformData).ToListAsync(ct);
        if (affected.Count == 0 || affected.Any(data => !OrdinaryCommentVisibility.IsVisible(data)) ||
            affected.Count != await commentIds.CountAsync(ct)) return false;
        var files = await db.FileAttachments.Where(a => a.TenantId == tenant && a.CommentId.HasValue && commentIds.Contains(a.CommentId.Value))
            .Select(a => a.FileRecordId).Distinct().ToArrayAsync(ct);
        if (files.Length == 0) return true;
        if (await (await FileIdsAsync(FileGrant.Write, ct, files)).CountAsync(ct) != files.Length) return false;
        return !deleteFiles || await (await FileIdsAsync(FileGrant.Delete, ct, files)).CountAsync(ct) == files.Length;
    }

    public async Task<Guid?> AttachmentDestinationAsync(string? suppliedVault, CancellationToken ct)
    {
        Guid? selected;
        if (string.IsNullOrWhiteSpace(suppliedVault))
        {
            if (sandboxVaultId.HasValue)
            {
                selected = sandboxVaultId.Value;
            }
            else
            {
                var candidates = await db.Vaults.Where(v => v.TenantId == tenant && !v.IsDeleted).OrderByDescending(v => v.IsDefault)
                    .ThenBy(v => v.Id).Take(2).Select(v => new { v.Id, v.IsDefault }).ToListAsync(ct);
                selected = candidates.Count == 1 || candidates.Count != 0 && candidates[0].IsDefault ? candidates[0].Id : null;
            }
        }
        else selected = Guid.TryParse(suppliedVault, out var parsed) ? parsed : null;
        return selected.HasValue && await VaultIds(FileGrant.Write).ContainsAsync(selected.Value, ct) ? selected : null;
    }
}
