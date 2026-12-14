using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>An ordinary native write and every change to the custody facts it reads share a tenant fence.</summary>
internal static class OrdinaryWriteCustody
{
    internal static async Task RequireAsync(SelfHostedDbContext db, IReadOnlyCollection<Guid> ownerIds,
        Guid? destination, CancellationToken ct, Guid? fileId = null, Guid? commentId = null)
    {
        var tenant = db.CurrentTenantId;
        if (await db.Tenants.AnyAsync(t => t.Id == tenant && !t.IsActive, ct))
            throw SealedItemLockedException.OrdinaryWriteUnavailable();
        var owners = ownerIds.Distinct().ToList();
        if (commentId is Guid comment)
        {
            var parent = await db.Comments.AsNoTracking().Where(c => c.Id == comment && owners.Contains(c.KnowledgeId))
                .Select(c => new { c.KnowledgeId, c.PlatformData }).SingleOrDefaultAsync(ct);
            if (parent == null || !OrdinaryCommentVisibility.IsVisible(parent.PlatformData) ||
                await db.ShSealedComments.AnyAsync(s => s.Id == comment ||
                    s.OriginalCommentId == comment && s.KnowledgeId == parent.KnowledgeId && s.LineageScope == "", ct))
                throw SealedItemLockedException.OrdinaryWriteUnavailable();
        }
        Guid? legacyNameOnlyFile = null;
        if (fileId is Guid file)
        {
            var record = await db.FileRecords.Where(f => f.Id == file)
                .Select(f => new { f.EncryptedFieldsJson }).SingleOrDefaultAsync(ct);
            if (record == null || await FileStorageService.HasSealedFileAsync(db, tenant, file, ct)
                || await db.ShSealedAttachments.AnyAsync(a => a.FileRecordId == file, ct)
                || await db.ShPayloadKeyReferences.AnyAsync(r => r.OwnerKind == "file" && r.OwnerId == file, ct))
                throw SealedItemLockedException.OrdinaryWriteUnavailable();
            if (record.EncryptedFieldsJson != null)
            {
                if (!ProtectedFileMetadata.ProtectsOnlyFileName(record.EncryptedFieldsJson))
                    throw SealedItemLockedException.OrdinaryWriteUnavailable();
                legacyNameOnlyFile = file;
            }

            // Reusing a file can expose every existing owner through the new attachment.
            var links = await db.FileAttachments.Where(a => a.TenantId == tenant && a.FileRecordId == file)
                .Select(a => new { a.KnowledgeId, a.CommentId }).ToListAsync(ct);
            var comments = links.Where(a => a.CommentId.HasValue).Select(a => a.CommentId!.Value).Distinct().ToArray();
            var parents = await db.Comments.Where(c => comments.Contains(c.Id))
                .Select(c => new { c.KnowledgeId, c.PlatformData }).ToListAsync(ct);
            if (parents.Count != comments.Length || parents.Any(c => !OrdinaryCommentVisibility.IsVisible(c.PlatformData)) ||
                await db.ShSealedComments.AnyAsync(c => comments.Contains(c.Id) ||
                    c.LineageScope == "" && comments.Contains(c.OriginalCommentId), ct))
                throw SealedItemLockedException.OrdinaryWriteUnavailable();
            var linkedOwners = links.Where(a => a.KnowledgeId.HasValue).Select(a => a.KnowledgeId!.Value)
                .Concat(parents.Select(c => c.KnowledgeId)).Distinct().ToList();
            if (legacyNameOnlyFile.HasValue && linkedOwners.Except(owners).Any())
                throw SealedItemLockedException.OrdinaryWriteUnavailable();
            owners = owners.Union(linkedOwners).ToList();
        }

        var vaults = new HashSet<Guid>();
        if (destination.HasValue) vaults.Add(destination.Value);
        if (owners.Count > 0)
        {
            if (await PortableProcessingPolicy.AllowedKnowledge(db)
                    .CountAsync(k => owners.Contains(k.Id) && k.EncryptedFieldsJson == null, ct) != owners.Count ||
                (await KnowledgeService.ProtectedFileOwnersAsync(db, owners, ct, legacyNameOnlyFile)).Count != 0 ||
                await db.ShPayloadKeyReferences.AnyAsync(r => r.OwnerKind == "knowledge" && r.Role == "body" && owners.Contains(r.OwnerId), ct))
                throw SealedItemLockedException.OrdinaryWriteUnavailable();
            vaults.UnionWith(await db.KnowledgeVaults.AsNoTracking().Where(p => p.TenantId == tenant && owners.Contains(p.KnowledgeId))
                .Select(p => p.VaultId).Distinct().ToListAsync(ct));
        }
        foreach (var vault in vaults)
            if (!await db.Vaults.AnyAsync(v => v.Id == vault, ct) ||
                await SelfHostedInlineSyncPolicy.IsProtectedVaultAsync(db, tenant, vault, ct))
                throw SealedItemLockedException.OrdinaryWriteUnavailable();
    }

    internal static async Task SaveAsync(SelfHostedDbContext db, IReadOnlyCollection<Guid> owners, Guid? destination,
        CancellationToken ct, Guid? fileId = null, Guid? commentId = null)
    {
        async Task SaveUnderLockAsync(bool accept)
        {
            if (db.Database.IsNpgsql())
            {
                // Protect active status only while an ordinary writer commits. Typed restorations
                // retain their own live revocation checks and do not block tenant deactivation.
                var active = await db.Database.SqlQuery<int>($"""
                    SELECT 1 AS "Value" FROM "Tenants" WHERE "Id" = {db.CurrentTenantId} AND "IsActive" FOR SHARE
                    """).ToListAsync(ct);
                if (active.Count != 1) throw SealedItemLockedException.OrdinaryWriteUnavailable();
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT knowz_sh_lock_ordinary_custody({db.CurrentTenantId})", ct);
            }
            await RequireAsync(db, owners, destination, ct, fileId, commentId);
            await db.SaveChangesAsync(accept, ct);
        }

        try
        {
            if (db.Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory" || db.Database.IsNpgsql() && db.Database.CurrentTransaction != null)
            {
                await SaveUnderLockAsync(true);
                return;
            }
            if (!db.Database.IsNpgsql())
                throw new InvalidOperationException("The configured provider does not support ordinary custody transactions.");
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await SaveUnderLockAsync(false);
                try
                {
                    await transaction.CommitAsync(ct);
                }
                catch (Exception ex)
                {
                    // Lost commit acknowledgments must not cause duplicate creates or attachments.
                    throw new InvalidOperationException("Ordinary write commit could not be confirmed.", ex);
                }
                db.ChangeTracker.AcceptAllChanges();
            });
        }
        catch
        {
            // Enrichment and batch callers can reuse this context after a rejected write.
            // Prevent a later unguarded SaveChanges from accidentally flushing the rejected body.
            db.ChangeTracker.Clear();
            throw;
        }
    }
}
