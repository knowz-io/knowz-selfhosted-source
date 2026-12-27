using System.Security.Cryptography;
using System.Text.Json;
using Knowz.Core.Portability;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.Application.Services;

public sealed record SealedCatalogResponse(List<ExportedCryptoContext> Contexts, List<ExportedCryptoKeyIdentity> Keys,
    List<ExportedVaultCryptoContextLink> Links, string Revision)
{
    public bool HasInitialWriterSlot { get; init; }
    public List<ShAcceptedCustodyKey> AcceptedCustodyKeys { get; init; } = [];
    public bool IsEligible(ExportedCryptoKeyIdentity key) => key.SourceLifecycle is "active" or "Active"
        && (key.Custody == "customer-held-public-only" || AcceptedCustodyKeys.Any(a => a.ContextId == key.ContextId && a.Generation == key.Generation && a.Fingerprint == key.Fingerprint));
}
public sealed record ShAcceptedCustodyKey(Guid ContextId, int Generation, string Fingerprint);

public partial class SelfHostedSealedStore
{
    private static T Copy<T>(object value) => PortablePublicProjection.Project<T>(value) is T projected ? projected : JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Camel), Camel)!;
    private static string Digest(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Camel))).ToLowerInvariant();
    private static string ItemRevision(ShSealedKnowledge row) => Digest(new { row.KnowledgeId, envelope = ToItem(row), row.UpdatedAt });

    public async Task<SealedCatalogResponse?> GetCatalogAsync(Guid vaultId, CancellationToken ct)
    {
        if (!await _db.Vaults.AnyAsync(v => v.Id == vaultId, ct)) return null;
        var links = await _db.ShVaultCryptoContextLinks.Where(l => l.DestinationVaultId == vaultId).AsNoTracking().OrderBy(l => l.Id).ToListAsync(ct);
        var ids = links.Select(l => l.PortableCryptoContextId).ToList();
        var contexts = (await _db.ShPortableCryptoContexts.Where(c => ids.Contains(c.Id)).AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct))
            .Select(c => { var dto = Copy<ExportedCryptoContext>(c); dto.ContextId = c.Id; return dto; }).ToList();
        var storedContexts = await _db.ShPortableCryptoContexts.Where(c => ids.Contains(c.Id)).AsNoTracking().ToListAsync(ct);
        var storedKeys = await _db.ShCryptoKeyIdentities.Where(k => ids.Contains(k.PortableCryptoContextId)).AsNoTracking().OrderBy(k => k.Id).ToListAsync(ct);
        var keys = storedKeys
            .Select(k => { var dto = Copy<ExportedCryptoKeyIdentity>(k); dto.ContextId = k.PortableCryptoContextId; return dto; }).ToList();
        var exportedLinks = links.Select(l => new ExportedVaultCryptoContextLink { VaultId = vaultId, ContextId = l.PortableCryptoContextId, IsPrimaryWriteContext = l.IsPrimaryWriteContext, PrimaryWriteFingerprint = l.PrimaryWriteFingerprint, PrimaryWriteGeneration = l.PrimaryWriteGeneration }).ToList();
        var accepted = new List<ShAcceptedCustodyKey>();
        foreach (var key in storedKeys)
        {
            var context = storedContexts.SingleOrDefault(c => c.Id == key.PortableCryptoContextId);
            if (context != null && await SelfHostedRecoveredCustodyService.IsAcceptedAsync(_db, _tenant.TenantId, context, key, ct)) accepted.Add(new(context.Id, key.Generation, key.Fingerprint));
        }
        // Old versions discarded the primary fingerprint when a selected key retired. A retained
        // retired generation on an unmarked link is therefore ambiguous. New imports carry provenance.
        var initial = links.Count > 0 && links.All(l => !l.IsPrimaryWriteContext && l.PrimaryWriteFingerprint == null &&
            l.PrimaryWriteGeneration == null && (l.VerifiedUnselectedImport || !storedKeys.Any(k =>
                k.PortableCryptoContextId == l.PortableCryptoContextId && k.SourceLifecycle is not ("active" or "Active"))));
        return new(contexts, keys, exportedLinks, Digest(new { contexts, keys, links = exportedLinks, accepted, initial }))
            { AcceptedCustodyKeys = accepted, HasInitialWriterSlot = initial };
    }

    public async Task<bool> CanManageWriterAsync(Guid actor, Guid vault, CancellationToken ct)
    {
        var tenant = _tenant.TenantId;
        if (actor == Guid.Empty || !await _db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenant && t.IsActive, ct) ||
            !await _db.Vaults.AsNoTracking().AnyAsync(v => v.Id == vault && v.TenantId == tenant && !v.IsDeleted, ct)) return false;
        var user = await _db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == actor && u.IsActive, ct);
        var membership = await _db.UserTenantMemberships.AsNoTracking().SingleOrDefaultAsync(m => m.UserId == actor && m.TenantId == tenant, ct);
        if (user == null || (membership == null ? user.TenantId != tenant : !membership.IsActive)) return false;
        var role = membership?.Role ?? user.Role;
        if (role is Knowz.Core.Enums.UserRole.Admin or Knowz.Core.Enums.UserRole.SuperAdmin &&
            !await _db.UserPermissions.AsNoTracking().AnyAsync(p => p.UserId == actor && (p.TenantId != tenant || !p.HasAllVaultsAccess), ct))
            return true;
        return await _db.UserVaultAccess.AsNoTracking().AnyAsync(a =>
            a.UserId == actor && a.TenantId == tenant && a.VaultId == vault && a.CanRead && a.CanManage, ct);
    }

    public Task<SealedStoreResult> SelectPrimaryForActorAsync(Guid actor, Guid vaultId, Guid contextId, string fingerprint,
        string expectedRevision, CancellationToken ct, int? generation = null) =>
        SelectPrimaryAsync(vaultId, contextId, fingerprint, expectedRevision, ct, generation, actor);

    // Low-level lifecycle entry point for persistence tests. HTTP callers supply an authenticated actor.
    internal async Task<SealedStoreResult> SelectPrimaryAsync(Guid vaultId, Guid contextId, string fingerprint,
        string expectedRevision, CancellationToken ct, int? generation = null, Guid? actor = null)
    {
        if (!_db.Database.IsNpgsql())
        {
            if (_db.Database.ProviderName != "Microsoft.EntityFrameworkCore.InMemory")
                return SealedStoreResult.Fail(409, "Writer selection requires PostgreSQL transaction support.");
            return await SelectCurrentAsync();
        }
        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var tenant = _tenant.TenantId;
            await _db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Vaults" WHERE "Id"={vaultId} AND "TenantId"={tenant} FOR UPDATE""").ToListAsync(ct);
            if (actor.HasValue)
            {
                var id = actor.Value;
                await _db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Tenants" WHERE "Id"={tenant} FOR SHARE""").ToListAsync(ct);
                await _db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Users" WHERE "Id"={id} FOR UPDATE""").ToListAsync(ct);
                await _db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "UserPermissions" WHERE "UserId"={id} FOR SHARE""").ToListAsync(ct);
                await _db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "UserTenantMemberships" WHERE "UserId"={id} AND "TenantId"={tenant} FOR SHARE""").ToListAsync(ct);
                await _db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "UserVaultAccess" WHERE "UserId"={id} AND "TenantId"={tenant} AND "VaultId"={vaultId} FOR SHARE""").ToListAsync(ct);
            }
            await _db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "ShCryptoKeyIdentities" WHERE "TenantId"={tenant} AND "PortableCryptoContextId"={contextId} AND "Fingerprint"={fingerprint} FOR UPDATE""").ToListAsync(ct);
            var result = await SelectCurrentAsync();
            if (result.Ok) await transaction.CommitAsync(ct);
            return result;
        });

        async Task<SealedStoreResult> SelectCurrentAsync()
        {
            if (actor.HasValue && !await CanManageWriterAsync(actor.Value, vaultId, ct))
                return SealedStoreResult.Fail(403, "Current destination management authority is required.");
            var catalog = await GetCatalogAsync(vaultId, ct);
            if (catalog == null) return SealedStoreResult.Fail(404, "Vault unavailable.");
            if (catalog.Revision != expectedRevision.Trim('"')) return SealedStoreResult.Fail(409, "Key catalog changed; reload before selecting a key.");
            var candidates = catalog.Keys.Where(k => k.ContextId == contextId && k.Fingerprint == fingerprint &&
                (!generation.HasValue || k.Generation == generation)).ToList();
            if (candidates.Count != 1 || !catalog.IsEligible(candidates[0]) ||
                !catalog.Contexts.Any(c => c.ContextId == contextId && c.BindingKind == "vault" && c.AlgorithmProfile == "x25519-vault"))
                return SealedStoreResult.Fail(400, "Select an eligible exact original key generation.");
            var chosen = candidates[0];
            if (!catalog.HasInitialWriterSlot)
            {
                var recorded = catalog.Links.Where(l => l.IsPrimaryWriteContext || l.PrimaryWriteFingerprint != null || l.PrimaryWriteGeneration != null).ToList();
                var exact = recorded.Count == 1 && recorded[0].IsPrimaryWriteContext && recorded[0].ContextId == contextId &&
                    recorded[0].PrimaryWriteFingerprint == fingerprint && (recorded[0].PrimaryWriteGeneration == chosen.Generation ||
                        recorded[0].PrimaryWriteGeneration == null && catalog.Keys.Count(k => k.ContextId == contextId && k.Fingerprint == fingerprint) == 1);
                return exact
                    ? SealedStoreResult.Success(contextId, 200, 0)
                    : SealedStoreResult.Fail(409, "An established or ambiguous writer requires verified rotation.");
            }
            var selection = _db.ShVaultCryptoContextLinks.Where(l => l.TenantId == _tenant.TenantId && l.DestinationVaultId == vaultId &&
                l.PortableCryptoContextId == contextId && !l.IsPrimaryWriteContext && l.PrimaryWriteFingerprint == null && l.PrimaryWriteGeneration == null);
            var identity = _db.ShCryptoKeyIdentities.Where(k => k.TenantId == _tenant.TenantId && k.PortableCryptoContextId == contextId &&
                k.Fingerprint == fingerprint && k.Generation == chosen.Generation);
            if (_db.Database.IsRelational())
            {
                // Fresh statements also keep execution-strategy retries independent of tracked rows from a rolled-back attempt.
                var changed = await selection.ExecuteUpdateAsync(set => set.SetProperty(l => l.IsPrimaryWriteContext, true)
                    .SetProperty(l => l.PrimaryWriteFingerprint, fingerprint).SetProperty(l => l.PrimaryWriteGeneration, chosen.Generation)
                    .SetProperty(l => l.VerifiedUnselectedImport, false), ct);
                if (changed != 1) return SealedStoreResult.Fail(409, "Writer selection changed.");
                await identity.ExecuteUpdateAsync(set => set.SetProperty(k => k.Lifecycle, "active"), ct);
            }
            else
            {
                var link = await selection.SingleAsync(ct);
                link.IsPrimaryWriteContext = true;
                link.PrimaryWriteFingerprint = fingerprint;
                link.PrimaryWriteGeneration = chosen.Generation;
                link.VerifiedUnselectedImport = false;
                (await identity.SingleAsync(ct)).Lifecycle = "active";
                await _db.SaveChangesAsync(ct);
            }
            return SealedStoreResult.Success(contextId, 200, 1);
        }
    }

    public async Task<List<object>> GetVersionsAsync(Guid knowledgeId, CancellationToken ct)
    {
        if (!await _db.KnowledgeItems.AnyAsync(k => k.Id == knowledgeId, ct)) return [];
        var sealedVersions = (await _db.ShSealedVersions.AsNoTracking().Where(v => v.KnowledgeId == knowledgeId).OrderByDescending(v => v.VersionNumber).ToListAsync(ct)).Select(Copy<SealedKnowledgeVersionRecord>);
        var plainRows = await _db.KnowledgeVersions.AsNoTracking().Where(v => v.KnowledgeId == knowledgeId).OrderByDescending(v => v.VersionNumber).ToListAsync(ct);
        var plainIds = plainRows.Select(v => v.Id).ToList();
        if (await _db.ShPayloadKeyReferences.AnyAsync(r => r.OwnerKind == "version" && plainIds.Contains(r.OwnerId) && r.Role == "body", ct))
            throw new InvalidDataException("Encrypted body history cannot be read as ordinary history.");
        var plainVersions = plainRows.Select(ToPlainVersion);
        return sealedVersions.Cast<object>().Concat(plainVersions).ToList();
    }

    public async Task<SealedStoreResult> RestoreVersionAsync(Guid knowledgeId, Guid versionId, string expectedRevision, CancellationToken ct)
    {
        if (await SelfHostedInactiveShelf.IsInactiveAsync(_db, knowledgeId, ct)) return SealedStoreResult.Fail(409, SelfHostedInactiveShelf.ReadOnlyMessage);
        var row = await _db.ShSealedKnowledge.SingleOrDefaultAsync(k => k.KnowledgeId == knowledgeId, ct);
        if (row == null) return await RestorePlainVersionAsync(knowledgeId, versionId, expectedRevision, ct);
        var version = await _db.ShSealedVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == versionId && v.KnowledgeId == knowledgeId, ct);
        if (row == null || version == null) return SealedStoreResult.Fail(404, "Encrypted item version unavailable.");
        if (ItemRevision(row) != expectedRevision.Trim('"')) return SealedStoreResult.Fail(409, "Encrypted item changed; reload before restoring history.");
        SealedKnowledgeItem restored;
        try { restored = JsonSerializer.Deserialize<SealedKnowledgeItem>(version.EnvelopeMetadata, Camel)!; }
        catch (JsonException) { return SealedStoreResult.Fail(400, "Historical envelope is not recoverable."); }
        restored.Id = row.KnowledgeId; restored.OriginalItemId = row.OriginalItemId; restored.Ciphertext = version.Ciphertext;
        var error = ValidateItem(restored);
        if (error != null) return SealedStoreResult.Fail(400, error);
        var references = (await _db.ShPayloadKeyReferences.Where(r => r.OwnerKind == "version" && r.OwnerId == versionId).AsNoTracking().ToListAsync(ct))
            .Select(r => { var dto = Copy<PortablePayloadKeyReference>(r); dto.OwnerKind = "knowledge"; dto.OwnerId = knowledgeId; dto.VersionId = null; return dto; }).ToList();
        if (row.LineageScope.Length > 0 && references.Count == 0) return SealedStoreResult.Fail(400, "Historical key references are missing.");
        await SnapshotAsync(row, ct);
        ApplyEnvelope(row, restored);
        await ReplaceReferencesAsync("knowledge", knowledgeId, references, ct);
        await _db.SaveChangesAsync(ct);
        return SealedStoreResult.Success(knowledgeId, 200, 1);
    }

    private async Task<string?> ValidateWriteReferencesAsync(ShSealedKnowledge row, SealedItemWrite write, CancellationToken ct)
    {
        var vaults = await _db.KnowledgeVaults.Where(v => v.KnowledgeId == row.KnowledgeId).Select(v => v.VaultId).ToListAsync(ct);
        // Primary selection uses ExecuteUpdateAsync. A link from import can still
        // have the old writer in this context even after selection committed.
        var links = await _db.ShVaultCryptoContextLinks.AsNoTracking().Where(l => vaults.Contains(l.DestinationVaultId)).ToListAsync(ct);
        var contextIds = links.Select(l => l.PortableCryptoContextId).ToList();
        var refs = write.PayloadKeyReferences ?? (await _db.ShPayloadKeyReferences.Where(r => r.OwnerKind == "knowledge" && r.OwnerId == row.KnowledgeId).AsNoTracking().ToListAsync(ct)).Select(Copy<PortablePayloadKeyReference>).ToList();
        var body = refs.SingleOrDefault(r => r.OwnerKind == "knowledge" && r.OwnerId == row.KnowledgeId && r.Role == "body");
        if (body == null || !links.Any(l => l.IsPrimaryWriteContext && l.PortableCryptoContextId == body.ContextId && l.PrimaryWriteFingerprint == body.Fingerprint && (!body.Generation.HasValue || l.PrimaryWriteGeneration == body.Generation))) return "Explicitly select the original active context before encrypted editing.";
        var contexts = (await _db.ShPortableCryptoContexts.Where(c => contextIds.Contains(c.Id)).AsNoTracking().ToListAsync(ct)).Select(c => { var dto = Copy<ExportedCryptoContext>(c); dto.ContextId = c.Id; return dto; }).ToList();
        var keys = (await _db.ShCryptoKeyIdentities.Where(k => contextIds.Contains(k.PortableCryptoContextId)).AsNoTracking().ToListAsync(ct)).Select(k => { var dto = Copy<ExportedCryptoKeyIdentity>(k); dto.ContextId = k.PortableCryptoContextId; return dto; }).ToList();
        // The HTTP mutation has already authorized the live owner. This helper validates only an
        // existing record's crypto edit; ApplyEnvelope never changes its catalog relationships.
        return EncryptedGraphProfile.Validate(new PortableExportPackage { SchemaVersion = EncryptedGraphProfile.SchemaVersion, RequiredCapabilities = [EncryptedGraphProfile.Capability], CryptoContexts = contexts, CryptoKeyCatalog = keys, SealedItems = [write.Item], PayloadKeyReferences = refs }, allowDetachedReferences: true);
    }

    private async Task ReplaceReferencesAsync(string kind, Guid owner, List<PortablePayloadKeyReference> refs, CancellationToken ct)
    {
        var old = await _db.ShPayloadKeyReferences.Where(r => r.OwnerKind == kind && r.OwnerId == owner).ToListAsync(ct);
        _db.ShPayloadKeyReferences.RemoveRange(old);
        foreach (var reference in refs)
        {
            var row = Copy<ShPayloadKeyReference>(reference); row.Id = Guid.NewGuid(); row.TenantId = _tenant.TenantId; row.OwnerKind = kind; row.OwnerId = owner;
            _db.ShPayloadKeyReferences.Add(row);
        }
    }
}
