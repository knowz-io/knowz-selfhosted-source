namespace Knowz.SelfHosted.Application.Services;

using System.Diagnostics;
using Knowz.Core.Interfaces;
using Knowz.Core.Portability;
using Knowz.Core.Schema;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Orchestrates bidirectional vault sync between selfhosted and platform.
/// Flow: Pull (remote → local) → Push (local → remote) → Update cursors.
/// Selfhosted always initiates; platform is passive.
/// </summary>
public partial class VaultSyncOrchestrator : IVaultSyncOrchestrator
{
    /// <summary>
    /// Hard cap on the number of knowledge items a single SyncAsync run will process (V-SEC-09).
    /// When exceeded, the run completes with <see cref="VaultSyncResult.Partial"/>=true and
    /// the user must re-run to continue from the cursor.
    /// </summary>
    public const int BulkItemCap = 100;

    /// <summary>
    /// Detail line emitted when a Full / PushOnly run never reached the push lane because the
    /// pull lane consumed the whole <see cref="BulkItemCap"/> budget (SPEC_VaultSyncPartialRunHonesty).
    /// </summary>
    public static readonly string PushSkippedDetail =
        $"Push skipped — {BulkItemCap}-item limit reached during pull. Re-run to continue.";

    /// <summary>
    /// Detail line emitted when a Full run skipped the file lane because the run was Partial.
    /// Files sync only once a Full run completes the pull and push lanes under the cap
    /// (SPEC_VaultSyncPartialRunHonesty).
    /// </summary>
    public static readonly string FilesSkippedPartialDetail =
        $"Files skipped — run stopped at the {BulkItemCap}-item limit before the file lane. " +
        "Re-run until the run is no longer partial; files sync after pull and push complete.";

    /// <summary>
    /// Detail line emitted on PullOnly / PushOnly runs: the file lane runs only on Full,
    /// so an operator choosing a one-way run is told files did not move.
    /// </summary>
    public const string FilesNotSyncedDirectionDetail =
        "Files not synced — files move only on a Full run.";

    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly IPlatformSyncClient _platformClient;
    private readonly VaultScopedExportService _exportService;
    private readonly IFileSyncService _fileSyncService;
    private readonly IPlatformAuditLog? _auditLog;
    private readonly IPortableImportService? _importService;
    private readonly IPlatformSyncRateLimiter? _rateLimiter;
    private readonly IPlatformConnectionService? _connectionService;
    private readonly ILogger<VaultSyncOrchestrator> _logger;

    public VaultSyncOrchestrator(
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        IPlatformSyncClient platformClient,
        VaultScopedExportService exportService,
        IFileSyncService fileSyncService,
        ILogger<VaultSyncOrchestrator> logger,
        IPlatformAuditLog? auditLog = null,
        IPortableImportService? importService = null,
        IPlatformSyncRateLimiter? rateLimiter = null,
        IPlatformConnectionService? connectionService = null)
    {
        _db = db;
        _tenantProvider = tenantProvider;
        _platformClient = platformClient;
        _exportService = exportService;
        _fileSyncService = fileSyncService;
        _auditLog = auditLog;
        _importService = importService;
        _rateLimiter = rateLimiter;
        _connectionService = connectionService;
        _logger = logger;
    }

    public async Task<VaultSyncResult> SyncAsync(
        Guid localVaultId, SyncDirection direction = SyncDirection.Full,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new VaultSyncResult { Direction = direction };

        await SyncVaultGrants.RequireCallerAsync(_db, _tenantProvider.TenantId, localVaultId, direction != SyncDirection.PushOnly, ct);

        // Find sync link
        var link = await _db.VaultSyncLinks
            .FirstOrDefaultAsync(l => l.LocalVaultId == localVaultId, ct);

        if (link == null)
        {
            result.Success = false;
            result.Error = $"No sync link found for vault {localVaultId}";
            result.Duration = sw.Elapsed;
            return result;
        }

        await using var lease = await VaultSyncLease.TryAcquireAsync(_db, link.Id, ct);
        if (lease == null)
        {
            result.Error = "Sync is already in progress";
            result.Duration = sw.Elapsed;
            return result;
        }
        using var runLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        ct = runLifetime.Token;
        await _db.Entry(link).ReloadAsync(ct);
        if (_db.Entry(link).State == EntityState.Detached || !link.SyncEnabled)
        {
            result.Error = "Sync is disabled for this vault";
            result.Duration = sw.Elapsed;
            return result;
        }

        // Only the new exclusive owner may close an interrupted run's history. Entity
        // checkpoints already committed remain available to the normal next sync.
        var interrupted = await _db.PlatformSyncRuns.Where(r => r.TenantId == _tenantProvider.TenantId &&
            r.VaultSyncLinkId == link.Id && r.Status == PlatformSyncRunStatus.InProgress &&
            (r.Operation == PlatformSyncOperation.PullVault || r.Operation == PlatformSyncOperation.PushVault)).ToListAsync(ct);
        foreach (var previous in interrupted)
        {
            previous.Status = PlatformSyncRunStatus.Failed;
            previous.CompletedAt = DateTime.UtcNow;
            previous.ErrorMessage = "The previous sync ended before reporting completion.";
        }
        if (interrupted.Count > 0) await _db.SaveChangesAsync(ct);

        // V-SEC-09: rate limit check BEFORE any platform HTTP call (cheap fail-fast).
        Guid? rateLimitOpId = null;
        if (_rateLimiter != null)
        {
            var decision = await _rateLimiter.CheckAsync(_tenantProvider.TenantId, itemCount: BulkItemCap, ct);
            if (!decision.Allowed)
            {
                result.Success = false;
                result.Error = decision.Reason switch
                {
                    RateLimitReason.HourlyQuotaExceeded => "Rate limit exceeded (10 runs per hour).",
                    RateLimitReason.ConcurrentRunInProgress => "Another sync is already in progress for this tenant.",
                    RateLimitReason.ItemLimitExceeded => "Run exceeds the 100-item-per-run limit.",
                    _ => "Rate limit exceeded.",
                };
                result.Duration = sw.Elapsed;
                throw new RateLimitExceededException(
                    decision.Reason!.Value, decision.RetryAfter, result.Error);
            }
            rateLimitOpId = await _rateLimiter.RecordOperationAsync(
                _tenantProvider.TenantId, "SyncAsync", ct);
        }

        // V-SEC-07: begin audit row for a real platform sync run. Short-circuits above
        // (no link / disabled / already in-progress) are intentionally not audited —
        // the history tracks committed runs, not request validation failures.
        Guid? auditRunId = null;
        if (_auditLog != null)
        {
            var (auditOp, auditDir) = direction switch
            {
                SyncDirection.PullOnly => (PlatformSyncOperation.PullVault, PlatformSyncDirection.Pull),
                SyncDirection.PushOnly => (PlatformSyncOperation.PushVault, PlatformSyncDirection.Push),
                _ => (PlatformSyncOperation.PullVault, PlatformSyncDirection.Pull),
            };
            try
            {
                auditRunId = await _auditLog.StartAsync(new PlatformSyncRunStart(
                    UserId: _db.PortableActorId ?? Guid.Empty,
                    UserEmail: null,
                    Operation: auditOp,
                    Direction: auditDir,
                    VaultSyncLinkId: link.Id), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PlatformAuditLog.StartAsync failed for vault {VaultId}", localVaultId);
            }
        }

        try
        {
            link.LastSyncStatus = VaultSyncStatus.InProgress;
            link.LastSyncError = null;
            link.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            // Step 0: Schema compatibility check
            var schema = await _platformClient.GetSchemaAsync(link, ct);
            if (!CoreSchema.CanRead(schema.Version))
            {
                throw new InvalidOperationException(
                    $"Platform schema v{schema.Version} is not compatible. Local supports {CoreSchema.GetCompatibilityInfo()}.");
            }

            var itemBudget = BulkItemCap;
            var capped = false;

            // Step 1: Pull (remote → local)
            if (direction is SyncDirection.Full or SyncDirection.PullOnly)
            {
                var pullResult = await PullAsync(link, ct, itemBudget);
                result.PullAccepted = pullResult.Accepted;
                result.PullSkipped = pullResult.Skipped;
                result.TombstonesApplied += pullResult.TombstonesApplied;
                result.Details.AddRange(pullResult.Details);
                itemBudget -= pullResult.ProcessedKnowledge;
                capped = pullResult.HitItemCap;
                result.Partial = capped || pullResult.HasConflicts;
            }

            // Step 2: Push (local → remote). Skip when budget already exhausted.
            if (direction is SyncDirection.Full or SyncDirection.PushOnly && itemBudget > 0)
            {
                var pushResult = await PushAsync(link, ct, itemBudget);
                result.PushAccepted = pushResult.Accepted;
                result.PushSkipped = pushResult.Skipped;
                result.Details.AddRange(pushResult.Details);
                capped |= pushResult.HitItemCap;
                result.Partial |= capped || pushResult.HasConflicts;
            }
            else if (direction is SyncDirection.Full or SyncDirection.PushOnly)
            {
                capped = true;
                result.Partial = true;
                result.Details.Add(PushSkippedDetail);
            }

            // Step 3: File sync (after entity sync). Skipped on partial runs to keep the run
            // bounded — and the skip is always reported, never silent (G7 / #1044).
            result.ReachedItemLimit = capped;
            if (capped)
            {
                result.Details.Add(FilesSkippedPartialDetail);
                result.Details.Add($"Reached {BulkItemCap}-item limit. Run again to continue.");
            }
            else
            {
                var files = await _fileSyncService.SyncFilesAsync(link, ct, direction);
                result.Details.Add($"Files: {files.Downloaded} downloaded, {files.Uploaded} uploaded, {files.Skipped} skipped.");
                result.Details.AddRange(files.Errors);
                result.BytesTransferred = files.BytesTransferred;
                result.Partial |= !files.Success || files.Skipped > 0;
            }

            // Step 4: Finalize
            link.LastSyncStatus = result.Partial ? VaultSyncStatus.Partial : VaultSyncStatus.Succeeded;
            link.LastSyncCompletedAt = DateTime.UtcNow;
            link.LastSyncError = null;
            link.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            result.Success = true;
            _logger.LogInformation(
                "Vault sync completed for {VaultId}: pull={PullAccepted}/{PullSkipped}, push={PushAccepted}/{PushSkipped}",
                localVaultId, result.PullAccepted, result.PullSkipped, result.PushAccepted, result.PushSkipped);

            if (_auditLog != null && auditRunId.HasValue)
            {
                try
                {
                    var total = result.PullAccepted + result.PullSkipped + result.PushAccepted + result.PushSkipped;
                    await _auditLog.CompleteAsync(
                        auditRunId.Value,
                        new PlatformSyncRunResult(
                            ItemCount: total,
                            BytesTransferred: result.BytesTransferred,
                            Status: result.Partial ? PlatformSyncRunStatus.Partial : PlatformSyncRunStatus.Succeeded,
                            Report: new(direction, capped, result.Details)),
                        ct);
                }
                catch (Exception auditEx)
                {
                    _logger.LogWarning(auditEx, "PlatformAuditLog.CompleteAsync failed for run {RunId}", auditRunId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Vault sync failed for {VaultId}", localVaultId);

            // A failed SaveChanges can leave an entire entity batch tracked. Persist only the
            // failure status from a fresh read, with a short cleanup budget independent of HTTP cancellation.
            _db.ChangeTracker.Clear();
            result.Success = false;
            result.Error = ex switch
            {
                HttpRequestException when ex.Message.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) =>
                    "Connection refused. Check the peer and run again.",
                HttpRequestException => "The peer request did not complete. Check the connection and run again.",
                OperationCanceledException => "The transfer was interrupted. Run again to continue.",
                InvalidDataException => "A remote record failed validation",
                UnauthorizedAccessException => "Access to the sync scope changed. Review the linked vault permissions.",
                InvalidOperationException when ex.Message.StartsWith("Platform schema v", StringComparison.Ordinal) =>
                    "The peer schema is not compatible with this workspace.",
                _ => "The sync did not complete. Check the connection and retry."
            };
            using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(lease.Lost);
            cleanup.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var failedLink = await _db.VaultSyncLinks.SingleOrDefaultAsync(l => l.Id == link.Id, cleanup.Token);
                if (failedLink != null)
                {
                    failedLink.LastSyncStatus = VaultSyncStatus.Failed;
                    failedLink.LastSyncError = result.Error;
                    failedLink.LastSyncCompletedAt = failedLink.UpdatedAt = DateTime.UtcNow;
                    await _db.SaveChangesAsync(cleanup.Token);
                }
                if (_auditLog != null && auditRunId.HasValue)
                    await _auditLog.FailAsync(auditRunId.Value, result.Error, cleanup.Token, new(
                        result.PullAccepted + result.PushAccepted + result.PullSkipped + result.PushSkipped,
                        result.BytesTransferred, PlatformSyncRunStatus.Failed, new(direction, result.ReachedItemLimit, result.Details)));
            }
            catch (Exception statusError)
            {
                _logger.LogWarning(statusError, "Could not persist the failed sync for vault {VaultId}; the next owner will recover it.", localVaultId);
            }
        }
        finally
        {
            if (_rateLimiter != null && rateLimitOpId.HasValue)
                await _rateLimiter.CompleteOperationAsync(rateLimitOpId.Value, CancellationToken.None);
        }

        result.Duration = sw.Elapsed;
        return result;
    }

    private async Task<SyncDeltaImportResult> PullAsync(
        VaultSyncLink link, CancellationToken ct, int itemBudget = int.MaxValue)
    {
        var totalResult = new SyncDeltaImportResult { Success = true };
        var known = await _db.VaultSyncItemStates.Where(s => s.VaultSyncLinkId == link.Id).ToDictionaryAsync(s => s.RemoteId, ct);
        DateTime? cursor = null;
        var seen = new HashSet<Guid>();
        for (var page = 1; ; page++)
        {
            // A changed comment or relationship need not touch the note timestamp. Compare whole pages against the saved revisions.
            await SyncVaultGrants.RequireCallerAsync(_db, _tenantProvider.TenantId, link.LocalVaultId, true, ct);
            var package = await _platformClient.ExportDeltaAsync(link, null, page, 500, ct);
            await SyncVaultGrants.RequireCallerAsync(_db, _tenantProvider.TenantId, link.LocalVaultId, true, ct);
            var sourceRevisions = PackageRevisions(package);
            cursor ??= package.SyncCursor;
            var lastPage = IsLastPage(package, seen);
            var deletions = (package.Tombstones ?? []).Where(t => t.EntityType == "Knowledge").ToList();
            var involved = package.Data.KnowledgeItems.Select(i => i.Id).Concat(deletions.Select(t => t.EntityId));
            var local = await ReadLocalDigestsAsync(involved.Select(id => known.TryGetValue(id, out var state) ? state.LocalId : id), ct);
            foreach (var deletion in deletions)
            {
                var remoteId = deletion.EntityId;
                known.TryGetValue(remoteId, out var state);
                var localId = state?.LocalId ?? remoteId;
                if (state != null && local.TryGetValue(localId, out var current) && current.Graph != state.LocalDigest)
                {
                    totalResult.HasConflicts = true;
                    totalResult.Details.Add($"Peer deleted item {remoteId} while its local copy had edits.");
                    package.Tombstones!.Remove(deletion);
                }
                else if (!await _db.KnowledgeVaults.AnyAsync(v => v.KnowledgeId == localId && v.VaultId == link.LocalVaultId, ct))
                    package.Tombstones!.Remove(deletion);
                else deletion.EntityId = localId;
            }
            var selected = new List<global::Knowz.Core.Portability.PortableKnowledge>();
            foreach (var item in package.Data.KnowledgeItems)
            {
                var remoteHash = sourceRevisions[item.Id];
                known.TryGetValue(item.Id, out var state);
                local.TryGetValue(state?.LocalId ?? item.Id, out var localHash);
                var localId = state?.LocalId ?? item.Id;
                var inScope = localHash != null && await _db.KnowledgeVaults.AnyAsync(v =>
                    v.VaultId == link.LocalVaultId && v.KnowledgeId == localId, ct);
                if (localHash != null && !inScope && !await CanAddMembershipAsync(link, localId, link.LocalVaultId, ct))
                {
                    totalResult.HasConflicts = true;
                    totalResult.Details.Add($"Existing item {item.Id} requires permission on its current vaults before linking.");
                    continue;
                }
                if (inScope && state != null && state.RemoteDigest == remoteHash.Graph) continue;
                if (state != null && localHash == null ||
                    localHash != null && (state == null ? localHash.Body != remoteHash.Body : state.LocalDigest != localHash.Graph))
                {
                    totalResult.HasConflicts = true;
                    totalResult.Details.Add($"Conflict on item {item.Id}. Changes on both sides were preserved.");
                    continue;
                }
                if (selected.Count == itemBudget) { totalResult.HitItemCap = true; break; }
                selected.Add(item);
            }
            SelectItems(package, selected);
            if (selected.Count > 0 || package.Tombstones?.Count > 0)
            {
                var imported = await ImportSyncDeltaLocallyAsync(package, link.LocalVaultId, ct, link);
                if (!imported.Success) throw new InvalidOperationException(imported.Error ?? "The destination rejected the pull.");
                totalResult.Accepted += imported.Accepted;
                totalResult.Skipped += imported.Skipped;
                totalResult.TombstonesApplied += imported.TombstonesApplied;
                totalResult.Details.AddRange(imported.Details);
                var stored = await ReadLocalDigestsAsync(imported.KnowledgeMappings.Values, ct);
                foreach (var item in selected)
                {
                    var localId = imported.KnowledgeMappings[item.Id];
                    if (stored[localId].Body != ItemDigest(item))
                    {
                        totalResult.HasConflicts = true;
                        totalResult.Details.Add($"Destination could not verify the content of item {item.Id}.");
                        continue;
                    }
                    RememberItem(known, link, item.Id, localId, sourceRevisions[item.Id].Graph, stored[localId].Graph);
                }
                await _db.SaveChangesAsync(ct);
                totalResult.ProcessedKnowledge += selected.Count;
                itemBudget -= selected.Count;
            }
            if (totalResult.HitItemCap || lastPage) break;
        }
        if (cursor.HasValue && !totalResult.HitItemCap && !totalResult.HasConflicts)
        {
            link.LastPullCursor = AsUtc(cursor.Value);
            await _db.SaveChangesAsync(ct);
        }

        totalResult.Details.Add($"Pull complete: {totalResult.Accepted} accepted, {totalResult.Skipped} skipped");
        return totalResult;
    }

    private async Task<SyncDeltaImportResult> PushAsync(
        VaultSyncLink link, CancellationToken ct, int itemBudget = int.MaxValue)
    {
        var result = new SyncDeltaImportResult { Success = true };

        // Export local delta
        var package = await _exportService.ExportDeltaAsync(link.LocalVaultId, null, link, ct);
        var localRevisions = PackageRevisions(package);

        if (package.Data.KnowledgeItems.Count == 0 &&
            (package.Tombstones == null || package.Tombstones.Count == 0))
        {
            result.Details.Add("Push: nothing to push");
            return result;
        }

        var byRemote = await _db.VaultSyncItemStates.Where(s => s.VaultSyncLinkId == link.Id).ToDictionaryAsync(s => s.RemoteId, ct);
        var byLocal = byRemote.Values.ToDictionary(s => s.LocalId);
        var changed = package.Data.KnowledgeItems.Where(k => !byLocal.TryGetValue(k.Id, out var state) || state.LocalDigest != localRevisions[k.Id].Graph).ToList();
        var selected = new List<global::Knowz.Core.Portability.PortableKnowledge>();
        var deletions = (package.Tombstones ?? []).Where(t => t.EntityType == "Knowledge").ToList();
        var checkRemote = changed.Count > 0 || deletions.Any(t => byLocal.ContainsKey(t.EntityId));
        var remote = checkRemote ? await ReadRemoteDigestsAsync(link, ct) : new Dictionary<Guid, ItemRevision>();
        foreach (var deletion in deletions)
        {
            if (!byLocal.TryGetValue(deletion.EntityId, out var state)) continue;
            if (remote.TryGetValue(state.RemoteId, out var current) && current.Graph != state.RemoteDigest)
            {
                result.HasConflicts = true;
                result.Details.Add($"Local deletion conflicts with peer edits to {state.RemoteId}.");
                package.Tombstones!.Remove(deletion);
            }
            else deletion.EntityId = state.RemoteId;
        }
        var remoteIds = new Dictionary<Guid, Guid>();
        foreach (var item in changed)
        {
            var hash = localRevisions[item.Id];
            byLocal.TryGetValue(item.Id, out var state);
            var remoteId = state?.RemoteId ?? item.Id;
            var exists = remote.TryGetValue(remoteId, out var remoteHash);
            if ((exists && (state == null ? remoteHash!.Body != hash.Body : state.RemoteDigest != remoteHash!.Graph))
                || !exists && state != null)
            {
                result.HasConflicts = true;
                result.Details.Add($"Conflict on item {item.Id}. Review the peer's changes before pushing.");
                continue;
            }
            if (selected.Count == itemBudget) { result.HitItemCap = true; break; }
            remoteIds[item.Id] = remoteId;
            selected.Add(item);
        }
        SelectItems(package, selected);
        foreach (var comment in package.Data.Comments) comment.KnowledgeId = remoteIds[comment.KnowledgeId];
        foreach (var file in package.Data.FileRecords)
            foreach (var owner in file.Attachments)
                if (owner.KnowledgeId.HasValue) owner.KnowledgeId = remoteIds.GetValueOrDefault(owner.KnowledgeId.Value, owner.KnowledgeId.Value);
        var revisions = selected.Select(i => (LocalId: i.Id, RemoteId: remoteIds[i.Id], Digest: localRevisions[i.Id])).ToList();
        foreach (var item in selected) item.Id = remoteIds[item.Id];
        if (selected.Count > 0 || package.Tombstones?.Count > 0)
        {
            await SyncVaultGrants.RequireCallerAsync(_db, _tenantProvider.TenantId, link.LocalVaultId, false, ct);
            var response = await _platformClient.ImportDeltaAsync(link, package, ct);
            if (!response.Success) throw new InvalidDataException("The peer rejected the item transfer.");
            result.Accepted = response.Accepted;
            result.Skipped = response.Skipped;
            var stored = revisions.Count > 0 ? await ReadRemoteDigestsAsync(link, ct) : new Dictionary<Guid, ItemRevision>();
            foreach (var record in revisions)
            {
                if (!stored.TryGetValue(record.RemoteId, out var storedHash) || storedHash.Body != record.Digest.Body)
                {
                    result.HasConflicts = true;
                    result.Details.Add($"Peer could not verify item {record.RemoteId} after transfer.");
                    continue;
                }
                RememberItem(byRemote, link, record.RemoteId, record.LocalId, storedHash.Graph, record.Digest.Graph);
            }
        }

        // Mark tombstones as propagated
        var unpropagated = await _db.SyncTombstones
            .Where(st => st.VaultSyncLinkId == link.Id && !st.Propagated)
            .ToListAsync(ct);

        var sent = (package.Tombstones ?? []).Select(t => (t.EntityType, t.EntityId, t.DeletedAt)).ToHashSet();
        foreach (var st in unpropagated)
        {
            var remoteId = st.RemoteEntityId ?? (byLocal.TryGetValue(st.LocalEntityId, out var prior) ? prior.RemoteId : st.LocalEntityId);
            if (!sent.Contains((st.EntityType, remoteId, st.DeletedAt))) continue;
            st.Propagated = true;
            st.PropagatedAt = DateTime.UtcNow;
        }

        // Update push cursor only when a full pass completed. A partial run keeps the
        // previous cursor so the next invocation re-exports the remaining items.
        if (!result.HitItemCap && !result.HasConflicts)
        {
            link.LastPushCursor = package.SyncCursor ?? package.ExportedAt;
        }

        await _db.SaveChangesAsync(ct);
        result.Details.Add($"Push complete: {result.Accepted} accepted, {result.Skipped} skipped");
        return result;
    }

    /// <summary>
    /// Import a sync delta package using last-write-wins conflict resolution.
    /// </summary>
    private async Task<SyncDeltaImportResult> ImportSyncDeltaLocallyAsync(
        global::Knowz.Core.Portability.PortableExportPackage package,
        Guid localVaultId,
        CancellationToken ct,
        VaultSyncLink? sourceLink = null,
        SyncImportCallerContext? callerContext = null)
    {
        var tenantId = _tenantProvider.TenantId;

        if (await _db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct))
            throw SealedItemLockedException.OrdinaryWriteUnavailable();

        if (callerContext?.SandboxVaultId is Guid sandboxVault && sandboxVault != localVaultId)
            throw new UnauthorizedAccessException("Access denied to this vault.");

        if (!await _db.Vaults.AsNoTracking().AnyAsync(v => v.Id == localVaultId && v.TenantId == tenantId && !v.IsDeleted, ct))
            return new SyncDeltaImportResult { Success = false, Error = $"Vault {localVaultId} not found." };

        var protectedVaultSet = (await SelfHostedInlineSyncPolicy.ProtectedVaultIds(_db, tenantId)
            .Distinct()
            .ToListAsync(ct)).ToHashSet();

        if (SelfHostedInlineSyncPolicy.HasProtectedGraph(package) || protectedVaultSet.Contains(localVaultId))
        {
            if (callerContext != null)
                throw SealedItemLockedException.OrdinaryWriteUnavailable();
            return new SyncDeltaImportResult { Success = false, Error = SelfHostedInlineSyncPolicy.Message };
        }

        var actorId = callerContext?.UserId ?? _db.PortableActorId;
        var accessSvc = actorId.HasValue ? new VaultAccessService(_db) : null;
        var hasAllVaultsForGlobalTombstones = callerContext != null
            ? callerContext.HasAllVaults && !callerContext.SandboxVaultId.HasValue
            : !actorId.HasValue || await accessSvc!.HasAllVaultsAccessAsync(actorId.Value, ct);

        // Npgsql/SQL Server EnableRetryOnFailure forbids user-initiated transactions
        // outside CreateExecutionStrategy (G3 live smoke: Sync delta import failed).
        var result = new SyncDeltaImportResult { Success = true };
        var strategy = _db.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(async () =>
        {
            // Reset counters on retry so a failed attempt does not inflate Accepted.
            result = new SyncDeltaImportResult { Success = true };

            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            try
            {
            // Import reference entities (last-write-wins; restricted/sandboxed callers cannot overwrite existing tenant-wide rows)
            result.Accepted += await SyncEntities(package.Data.Topics, _db.Topics, tenantId,
                (pt, existing) => { existing.Name = pt.Name; existing.Description = pt.Description; existing.PlatformData = ExtensionJson(pt.ExtensionData); },
                hasAllVaultsForGlobalTombstones, ct);
            var tagMap = await ResolveTagsAsync(package.Data.Tags, tenantId, ct);
            result.Accepted += await SyncEntities(package.Data.Persons, _db.Persons, tenantId,
                (pp, existing) => { existing.Name = pp.Name; existing.PlatformData = ExtensionJson(pp.ExtensionData); },
                hasAllVaultsForGlobalTombstones, ct);
            result.Accepted += await SyncEntities(package.Data.Locations, _db.Locations, tenantId,
                (pl, existing) => { existing.Name = pl.Name; existing.PlatformData = ExtensionJson(pl.ExtensionData); },
                hasAllVaultsForGlobalTombstones, ct);
            result.Accepted += await SyncEntities(package.Data.Events, _db.Events, tenantId,
                (pe, existing) => { existing.Name = pe.Name; existing.PlatformData = ExtensionJson(pe.ExtensionData); },
                hasAllVaultsForGlobalTombstones, ct);

            await OrdinaryWriteCustody.SaveAsync(_db, [], localVaultId, ct);

            // Import knowledge items. For Commit / CommitHistory items we dedup by
            // Source string (cross-instance-stable) scoped to localVaultId — NODE-5 / B4-R8-01.
            // Map of pk.Id → receiver's local knowledge Id (used later when processing
            // Relationships to link sender-side source guids to receiver-side guids).
            var importedKnowledgeIdMap = new Dictionary<Guid, Guid>();
            var mutatedExistingKnowledgeIds = new HashSet<Guid>();
            var createdKnowledgeIds = new HashSet<Guid>();

            foreach (var pk in package.Data.KnowledgeItems)
            {
                var isCommitScoped =
                    pk.Type == global::Knowz.Core.Enums.KnowledgeType.Commit
                    || pk.Type == global::Knowz.Core.Enums.KnowledgeType.CommitHistory;

                global::Knowz.Core.Entities.Knowledge? existing = null;
                if (isCommitScoped && !string.IsNullOrEmpty(pk.Source))
                {
                    existing = await (
                        from k in _db.KnowledgeItems.IgnoreQueryFilters()
                        join kv in _db.KnowledgeVaults.IgnoreQueryFilters()
                            on k.Id equals kv.KnowledgeId
                        where k.TenantId == tenantId
                            && k.Source == pk.Source
                            && kv.VaultId == localVaultId
                        select k).FirstOrDefaultAsync(ct);
                }
                existing ??= await _db.KnowledgeItems
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(k => k.TenantId == tenantId && k.Id == pk.Id, ct);

                if (existing != null)
                {
                    await ValidateExistingKnowledgeForMutationAsync(
                        existing, tenantId, localVaultId, protectedVaultSet, sourceLink,
                        callerContext, actorId, accessSvc, requireDelete: false, ct);

                    importedKnowledgeIdMap[pk.Id] = existing.Id;
                    if (sourceLink != null && !await _db.KnowledgeVaults.AnyAsync(v => v.KnowledgeId == existing.Id && v.VaultId == localVaultId, ct))
                    {
                        if (!await CanAddMembershipAsync(sourceLink, existing.Id, localVaultId, ct))
                            throw new UnauthorizedAccessException($"Cannot add vault membership for item {pk.Id}.");
                        _db.KnowledgeVaults.Add(new() { KnowledgeId = existing.Id, VaultId = localVaultId, TenantId = tenantId });
                    }
                    if (!existing.IsDeleted)
                    {
                        mutatedExistingKnowledgeIds.Add(existing.Id);
                    }
                    if (pk.UpdatedAt > existing.UpdatedAt)
                    {
                        existing.Title = pk.Title;
                        existing.Content = pk.Content;
                        existing.Summary = pk.Summary;
                        existing.BriefSummary = pk.BriefSummary;
                        existing.Type = pk.Type;
                        existing.FilePath = pk.FilePath;
                        existing.PlatformData = ExtensionJson(PortableKnowledgeLinks.PublicExtensions(pk.ExtensionData));
                        existing.Source = pk.Source;
                        existing.TopicId = pk.TopicId;
                        existing.UpdatedAt = AsUtc(pk.UpdatedAt);
                        existing.IsDeleted = false;
                        result.Accepted++;
                    }
                    else result.Skipped++;
                }
                else
                {
                    // Commit-scoped items get a fresh receiver-side GUID because
                    // the sender's Guid is not meaningful cross-instance.
                    var localId = isCommitScoped ? Guid.NewGuid() : pk.Id;
                    importedKnowledgeIdMap[pk.Id] = localId;
                    createdKnowledgeIds.Add(localId);

                    var newItem = new global::Knowz.Core.Entities.Knowledge
                    {
                        Id = localId,
                        TenantId = tenantId,
                        Title = pk.Title,
                        Content = pk.Content,
                        Summary = pk.Summary,
                        BriefSummary = pk.BriefSummary,
                        OriginalItemId = pk.OriginalItemId,
                        PlatformData = ExtensionJson(PortableKnowledgeLinks.PublicExtensions(pk.ExtensionData)),
                        Source = pk.Source,
                        Type = pk.Type,
                        FilePath = pk.FilePath,
                        TopicId = pk.TopicId,
                        CreatedAt = AsUtc(pk.CreatedAt),
                        UpdatedAt = AsUtc(pk.UpdatedAt),
                    };
                    _db.KnowledgeItems.Add(newItem);

                    // Create vault junction
                    var junctionExists = await _db.KnowledgeVaults
                        .IgnoreQueryFilters()
                        .AnyAsync(kv => kv.KnowledgeId == localId && kv.VaultId == localVaultId, ct);
                    if (!junctionExists)
                    {
                        _db.KnowledgeVaults.Add(new global::Knowz.Core.Entities.KnowledgeVault
                        {
                            KnowledgeId = localId,
                            TenantId = tenantId,
                            VaultId = localVaultId,
                            IsPrimary = true,
                        });
                    }

                    result.Accepted++;
                }

                var item = existing ?? _db.KnowledgeItems.Local.Single(k => k.Id == importedKnowledgeIdMap[pk.Id]);
                if (existing != null && pk.TagIds.Count > 0)
                    await _db.Entry(item).Collection(k => k.Tags).LoadAsync(ct);
                foreach (var id in pk.TagIds)
                    if (tagMap.TryGetValue(id, out var tag) && !item.Tags.Contains(tag))
                        item.Tags.Add(tag);

                var people = (pk.PersonLinks ?? []).DistinctBy(p => p.EntityId).ToDictionary(p => p.EntityId);
                foreach (var personId in pk.PersonIds.Concat(people.Keys).Distinct())
                {
                    var row = await _db.KnowledgePersons.FindAsync([item.Id, personId], ct);
                    if (row == null)
                    {
                        row = new() { KnowledgeId = item.Id, PersonId = personId };
                        _db.KnowledgePersons.Add(row);
                    }
                    if (people.TryGetValue(personId, out var details))
                    {
                        row.RelationshipContext = details.RelationshipContext;
                        row.Role = details.Role;
                        row.Mentions = details.Mentions;
                        row.ConfidenceScore = details.ConfidenceScore;
                    }
                }
                var locations = pk.LocationIds.Concat((pk.LocationLinks ?? []).Select(l => l.EntityId)).Distinct().ToDictionary(id => id);
                foreach (var id in locations.Keys)
                    if (await _db.KnowledgeLocations.FindAsync([item.Id, id], ct) == null)
                        _db.KnowledgeLocations.Add(new() { KnowledgeId = item.Id, LocationId = id });
                var events = pk.EventIds.Concat((pk.EventLinks ?? []).Select(e => e.EntityId)).Distinct().ToDictionary(id => id);
                foreach (var id in events.Keys)
                    if (await _db.KnowledgeEvents.FindAsync([item.Id, id], ct) == null)
                        _db.KnowledgeEvents.Add(new() { KnowledgeId = item.Id, EventId = id });
                PortableKnowledgeLinks.Store(item, pk, locations, events, merge: false);
            }

            // Persist knowledge items + junctions under OrdinaryWriteCustody so the relationship
            // resolver below can query freshly-created commit children by (VaultId, Source / FilePath).
            await OrdinaryWriteCustody.SaveAsync(_db, mutatedExistingKnowledgeIds.ToList(), localVaultId, ct);

            // NODE-5 / B4-R8-01: Import commit-history-scoped relationships strictly within localVaultId
            // and ordinary custody, persisting via OrdinaryWriteCustody.SaveAsync.
            await ImportCommitRelationshipsAsync(
                package.Data.KnowledgeItems, tenantId, localVaultId, protectedVaultSet,
                callerContext, actorId, accessSvc, ct);

            // Import comments — strictly verify both existing comments and target knowledge belong
            // to localVaultId, are ordinary/unprotected, and all containing vaults are writable.
            var finalCustodyOwners = new HashSet<Guid>();
            var addedCommentsById = new Dictionary<Guid, Guid>();
            foreach (var pc in package.Data.Comments)
            {
                var existing = await _db.Comments
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == pc.Id, ct);

                if (existing != null)
                {
                    if (await _db.ShSealedComments.IgnoreQueryFilters().AsNoTracking().AnyAsync(s =>
                            s.TenantId == tenantId && (s.Id == existing.Id || (s.OriginalCommentId == existing.Id && s.KnowledgeId == existing.KnowledgeId && s.LineageScope == "")), ct)
                        || await _db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking().AnyAsync(r =>
                            r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "comment" && r.OwnerId == existing.Id, ct))
                    {
                        throw SealedItemLockedException.OrdinaryWriteUnavailable();
                    }

                    var existingOwner = await _db.KnowledgeItems
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(k => k.TenantId == tenantId && k.Id == existing.KnowledgeId && !k.IsDeleted, ct)
                        ?? throw new UnauthorizedAccessException($"Comment {existing.Id} target knowledge is unavailable.");

                    await ValidateExistingKnowledgeForMutationAsync(
                        existingOwner, tenantId, localVaultId, protectedVaultSet, sourceLink: null,
                        callerContext, actorId, accessSvc, requireDelete: false, ct);
                    finalCustodyOwners.Add(existingOwner.Id);

                    if (pc.UpdatedAt > existing.UpdatedAt)
                    {
                        existing.Body = pc.Body;
                        existing.AuthorName = pc.AuthorName;
                        existing.IsAnswer = pc.IsAnswer;
                        existing.Sentiment = pc.Sentiment;
                        existing.PlatformData = CommentModeration.PreserveIfUnspecified(existing.PlatformData, ExtensionJson(pc.ExtensionData));
                        existing.UpdatedAt = AsUtc(pc.UpdatedAt);
                        result.Accepted++;
                    }
                    else if (AsUtc(pc.UpdatedAt) == AsUtc(existing.UpdatedAt) && CommentModeration.ApplyStatusAtSameTimestamp(existing, pc.ExtensionData))
                        result.Accepted++;
                    else result.Skipped++;
                }
                else
                {
                    var targetKnowledgeId = importedKnowledgeIdMap.GetValueOrDefault(pc.KnowledgeId, pc.KnowledgeId);
                    if (!createdKnowledgeIds.Contains(targetKnowledgeId))
                    {
                        var targetKnowledge = await _db.KnowledgeItems
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(k => k.TenantId == tenantId && k.Id == targetKnowledgeId && !k.IsDeleted, ct)
                            ?? throw new UnauthorizedAccessException($"Target knowledge item {targetKnowledgeId} not found in vault {localVaultId}.");

                        await ValidateExistingKnowledgeForMutationAsync(
                            targetKnowledge, tenantId, localVaultId, protectedVaultSet, sourceLink: null,
                            callerContext, actorId, accessSvc, requireDelete: false, ct);
                        finalCustodyOwners.Add(targetKnowledge.Id);
                    }

                    if (pc.ParentCommentId is Guid parentCommentId)
                    {
                        var parentValid = (addedCommentsById.TryGetValue(parentCommentId, out var addedParentKid) && addedParentKid == targetKnowledgeId)
                            || await _db.Comments.IgnoreQueryFilters().AsNoTracking()
                                .AnyAsync(c => c.TenantId == tenantId && c.Id == parentCommentId && c.KnowledgeId == targetKnowledgeId && !c.IsDeleted, ct);
                        if (!parentValid)
                            throw new UnauthorizedAccessException($"Parent comment {parentCommentId} does not belong to target knowledge {targetKnowledgeId}.");
                    }

                    _db.Comments.Add(new global::Knowz.Core.Entities.KnowledgeComment
                    {
                        Id = pc.Id,
                        TenantId = tenantId,
                        KnowledgeId = targetKnowledgeId,
                        ParentCommentId = pc.ParentCommentId,
                        AuthorName = pc.AuthorName,
                        IsAnswer = pc.IsAnswer,
                        Sentiment = pc.Sentiment,
                        PlatformData = ExtensionJson(pc.ExtensionData),
                        Body = pc.Body,
                        CreatedAt = AsUtc(pc.CreatedAt),
                        UpdatedAt = AsUtc(pc.UpdatedAt),
                    });
                    addedCommentsById[pc.Id] = targetKnowledgeId;
                    result.Accepted++;
                }
            }

            foreach (var (source, dest) in importedKnowledgeIdMap) result.KnowledgeMappings[source] = dest;

            // Process tombstones with strict vault/custody/delete authorization.
            if (package.Tombstones != null)
            {
                foreach (var tombstone in package.Tombstones)
                {
                    var appliedKnowledgeId = await ApplyTombstoneAsync(
                        tenantId, localVaultId, tombstone, protectedVaultSet,
                        callerContext, actorId, accessSvc, hasAllVaultsForGlobalTombstones, ct);
                    if (appliedKnowledgeId.Applied)
                    {
                        result.TombstonesApplied++;
                        if (appliedKnowledgeId.KnowledgeId.HasValue)
                            finalCustodyOwners.Add(appliedKnowledgeId.KnowledgeId.Value);
                    }
                }
            }

            await OrdinaryWriteCustody.SaveAsync(_db, finalCustodyOwners.ToList(), localVaultId, ct);
            await transaction.CommitAsync(ct);
            }
            catch (UnauthorizedAccessException)
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                throw;
            }
            catch (SealedItemLockedException)
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                throw;
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                _logger.LogError(ex, "Sync delta import failed");
                result.Success = false;
                result.Error = ex.Message;
            }
        });

        return result;
    }

    /// <summary>
    /// ADR_G6 (#1043) receive side: a peer pushed a delta package into one of our vaults.
    /// Same LWW import the pull lane uses; auth / vault access / item cap are enforced by the
    /// SH receive endpoints before this is reached.
    /// </summary>
    public Task<SyncDeltaImportResult> ImportSyncDeltaAsync(
        global::Knowz.Core.Portability.PortableExportPackage package,
        Guid localVaultId,
        CancellationToken ct = default)
        => ImportSyncDeltaLocallyAsync(package, localVaultId, ct);

    public Task<SyncDeltaImportResult> ImportSyncDeltaAsync(
        global::Knowz.Core.Portability.PortableExportPackage package,
        Guid localVaultId,
        SyncImportCallerContext? callerContext,
        CancellationToken ct = default)
        => ImportSyncDeltaLocallyAsync(package, localVaultId, ct, sourceLink: null, callerContext: callerContext);

    /// <summary>
    /// NODE-5: test-only entry point into the vault-import path. Public so tests can
    /// exercise relationship payload resolution without spinning up the full
    /// rate-limiter / schema-check / audit-log pipeline.
    /// </summary>
    public Task<SyncDeltaImportResult> TestOnly_ImportSyncDeltaLocallyAsync(
        global::Knowz.Core.Portability.PortableExportPackage package,
        Guid localVaultId,
        CancellationToken ct = default)
        => ImportSyncDeltaLocallyAsync(package, localVaultId, ct);

    private async Task ValidateExistingKnowledgeForMutationAsync(
        global::Knowz.Core.Entities.Knowledge existing,
        Guid tenantId,
        Guid localVaultId,
        HashSet<Guid> protectedVaultSet,
        VaultSyncLink? sourceLink,
        SyncImportCallerContext? callerContext,
        Guid? actorId,
        VaultAccessService? accessSvc,
        bool requireDelete,
        CancellationToken ct)
    {
        // Custody checks first: never mutate or tombstone sealed, recovery-state, field-encrypted,
        // key-ref, or protected-file-owning items via inline sync.
        if (existing.PortableRecoveryState != null
            || existing.EncryptedFieldsJson != null
            || await _db.ShSealedKnowledge.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(s => s.TenantId == tenantId && s.KnowledgeId == existing.Id, ct)
            || await _db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(r => r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && r.Role == "body" && r.OwnerId == existing.Id, ct)
            || (await KnowledgeService.ProtectedFileOwnersAsync(_db, [existing.Id], ct)).Count != 0)
        {
            throw SealedItemLockedException.OrdinaryWriteUnavailable();
        }

        var itemVaultIds = await _db.KnowledgeVaults
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(kv => kv.KnowledgeId == existing.Id)
            .Select(kv => kv.VaultId)
            .Distinct()
            .ToListAsync(ct);

        if (!itemVaultIds.Contains(localVaultId))
        {
            if (sourceLink != null && !requireDelete)
            {
                if (!await CanAddMembershipAsync(sourceLink, existing.Id, localVaultId, ct))
                    throw new UnauthorizedAccessException($"Cannot add vault membership for item {existing.Id}.");
            }
            else
            {
                throw new UnauthorizedAccessException($"Knowledge item {existing.Id} does not belong to vault {localVaultId}.");
            }
        }

        if (itemVaultIds.Any(v => protectedVaultSet.Contains(v)))
            throw SealedItemLockedException.OrdinaryWriteUnavailable();

        if (itemVaultIds.Count > 0)
        {
            var liveVaultCount = await _db.Vaults
                .IgnoreQueryFilters()
                .AsNoTracking()
                .CountAsync(v => v.TenantId == tenantId && !v.IsDeleted && itemVaultIds.Contains(v.Id), ct);
            if (liveVaultCount != itemVaultIds.Count)
                throw new UnauthorizedAccessException($"Knowledge item {existing.Id} belongs to an unavailable vault.");
        }

        if (callerContext?.SandboxVaultId is Guid sandboxVault && itemVaultIds.Any(v => v != sandboxVault))
            throw new UnauthorizedAccessException($"Knowledge item {existing.Id} spans outside the active sandbox vault.");

        if (requireDelete && callerContext != null && !callerContext.CanDelete)
            throw new UnauthorizedAccessException($"Delete permission required on vault {localVaultId}.");

        if (actorId.HasValue && accessSvc != null)
        {
            foreach (var v in itemVaultIds)
            {
                var allowed = requireDelete
                    ? await accessSvc.HasVaultAccessAsync(actorId.Value, v, requireWrite: true, requireDelete: true, ct: ct)
                    : await accessSvc.HasVaultAccessAsync(actorId.Value, v, requireWrite: true, ct: ct);
                if (!allowed)
                    throw new UnauthorizedAccessException($"Access denied on vault {v} for knowledge item {existing.Id}.");
            }
        }
    }

    /// <summary>
    /// NODE-5: resolve and persist commit-history-scoped <c>KnowledgeRelationship</c>
    /// rows from an incoming sync package. Source commit child is resolved via
    /// <c>Knowledge.Source = "{repoUrl}:{branch}:commit:{sha}"</c>; target file knowledge
    /// is resolved via <c>(VaultId, FilePath)</c>. Orphan target paths are appended to
    /// the commit child's <c>PlatformData.unlinkedFiles</c> JSON array (matching the
    /// local-ingestion orphan convention in <c>GitCommitHistoryService</c>).
    ///
    /// Dedup: skip creation when a row with the same
    /// <c>(TenantId, SourceKnowledgeId, TargetKnowledgeId, RelationshipType)</c> already
    /// exists. This handles the "re-sync same commit" case without relying on a DB
    /// unique-index violation.
    /// See <c>docs/specs/SVC_PlatformSyncRelationshipPayload.md</c>.
    /// </summary>
    private async Task ImportCommitRelationshipsAsync(
        List<global::Knowz.Core.Portability.PortableKnowledge> incomingKnowledge,
        Guid tenantId,
        Guid localVaultId,
        HashSet<Guid> protectedVaultSet,
        SyncImportCallerContext? callerContext,
        Guid? actorId,
        VaultAccessService? accessSvc,
        CancellationToken ct)
    {
        var commitItems = incomingKnowledge
            .Where(pk => pk.Relationships != null && pk.Relationships.Count > 0
                && (pk.Type == global::Knowz.Core.Enums.KnowledgeType.Commit
                    || pk.Type == global::Knowz.Core.Enums.KnowledgeType.CommitHistory))
            .ToList();

        if (commitItems.Count == 0) return;

        var mutatedSourceIds = new HashSet<Guid>();

        foreach (var pk in commitItems)
        {
            // Resolve the source commit child by its Source string scoped to localVaultId
            // (never cross-vault or protected/sealed commits).
            if (string.IsNullOrEmpty(pk.Source))
            {
                _logger.LogDebug(
                    "Skipping commit relationship payload — source knowledge has no Source string");
                continue;
            }

            var sourceChild = await (
                from k in _db.KnowledgeItems.IgnoreQueryFilters()
                join kv in _db.KnowledgeVaults.IgnoreQueryFilters()
                    on k.Id equals kv.KnowledgeId
                where k.TenantId == tenantId
                    && !k.IsDeleted
                    && k.Source == pk.Source
                    && k.PortableRecoveryState == null
                    && k.EncryptedFieldsJson == null
                    && kv.VaultId == localVaultId
                    && !_db.ShSealedKnowledge.IgnoreQueryFilters().Any(s => s.TenantId == tenantId && s.KnowledgeId == k.Id)
                    && !_db.ShPayloadKeyReferences.IgnoreQueryFilters().Any(r =>
                        r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && r.Role == "body" && r.OwnerId == k.Id)
                select k).FirstOrDefaultAsync(ct);

            if (sourceChild == null)
            {
                _logger.LogDebug(
                    "Commit relationship payload — ordinary source commit child not present in vault {VaultId}: {Source}",
                    localVaultId, pk.Source);
                continue;
            }

            await ValidateExistingKnowledgeForMutationAsync(
                sourceChild, tenantId, localVaultId, protectedVaultSet, sourceLink: null,
                callerContext, actorId, accessSvc, requireDelete: false, ct);

            var orphanPaths = new List<string>();
            var touched = false;
            foreach (var rel in pk.Relationships!)
            {
                // PartOf: resolve the parent CommitHistory via its own Source string within localVaultId.
                if (rel.RelationshipType == global::Knowz.Core.Enums.KnowledgeRelationshipType.PartOf)
                {
                    var parentSource = BuildCommitHistoryParentSource(pk.Source);
                    if (parentSource == null) continue;

                    var parent = await (
                        from k in _db.KnowledgeItems.IgnoreQueryFilters()
                        join kv in _db.KnowledgeVaults.IgnoreQueryFilters()
                            on k.Id equals kv.KnowledgeId
                        where k.TenantId == tenantId
                            && !k.IsDeleted
                            && k.Source == parentSource
                            && k.PortableRecoveryState == null
                            && k.EncryptedFieldsJson == null
                            && kv.VaultId == localVaultId
                            && !_db.ShSealedKnowledge.IgnoreQueryFilters().Any(s => s.TenantId == tenantId && s.KnowledgeId == k.Id)
                            && !_db.ShPayloadKeyReferences.IgnoreQueryFilters().Any(r =>
                                r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && r.Role == "body" && r.OwnerId == k.Id)
                        select k).FirstOrDefaultAsync(ct);

                    if (parent != null && protectedVaultSet.Count > 0)
                    {
                        var parentInProtected = await _db.KnowledgeVaults.IgnoreQueryFilters().AsNoTracking()
                            .AnyAsync(kv => kv.KnowledgeId == parent.Id && protectedVaultSet.Contains(kv.VaultId), ct);
                        if (parentInProtected) parent = null;
                    }
                    if (parent == null) continue;

                    await global::Knowz.SelfHosted.Application.Services.Shared.KnowledgeRelationshipHelpers
                        .UpsertRelationshipAsync(
                            _db, tenantId, sourceChild.Id, parent.Id,
                            global::Knowz.Core.Enums.KnowledgeRelationshipType.PartOf, ct);
                    touched = true;
                }
                else if (rel.RelationshipType == global::Knowz.Core.Enums.KnowledgeRelationshipType.References)
                {
                    if (string.IsNullOrEmpty(rel.TargetFilePath))
                    {
                        continue;
                    }

                    // Target file resolution by (VaultId, FilePath): must be an ordinary member
                    // of the receiver's local vault (never sealed/encrypted/recovery/protected-vault).
                    var targetFile = await (
                        from k in _db.KnowledgeItems.IgnoreQueryFilters()
                        join kv in _db.KnowledgeVaults.IgnoreQueryFilters()
                            on k.Id equals kv.KnowledgeId
                        where k.TenantId == tenantId
                            && !k.IsDeleted
                            && k.PortableRecoveryState == null
                            && k.EncryptedFieldsJson == null
                            && k.FilePath == rel.TargetFilePath
                            && kv.VaultId == localVaultId
                            && !_db.ShSealedKnowledge.IgnoreQueryFilters().Any(s => s.TenantId == tenantId && s.KnowledgeId == k.Id)
                            && !_db.ShPayloadKeyReferences.IgnoreQueryFilters().Any(r =>
                                r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && r.Role == "body" && r.OwnerId == k.Id)
                        select k).FirstOrDefaultAsync(ct);

                    if (targetFile != null && protectedVaultSet.Count > 0)
                    {
                        var targetInProtected = await _db.KnowledgeVaults.IgnoreQueryFilters().AsNoTracking()
                            .AnyAsync(kv => kv.KnowledgeId == targetFile.Id && protectedVaultSet.Contains(kv.VaultId), ct);
                        if (targetInProtected) targetFile = null;
                    }

                    if (targetFile == null)
                    {
                        orphanPaths.Add(rel.TargetFilePath);
                        continue;
                    }

                    await global::Knowz.SelfHosted.Application.Services.Shared.KnowledgeRelationshipHelpers
                        .UpsertRelationshipAsync(
                            _db, tenantId, sourceChild.Id, targetFile.Id,
                            global::Knowz.Core.Enums.KnowledgeRelationshipType.References, ct);
                    touched = true;
                }
            }

            if (orphanPaths.Count > 0)
            {
                sourceChild.PlatformData = global::Knowz.SelfHosted.Application.Services.Shared.KnowledgeRelationshipHelpers
                    .MergeUnlinkedFiles(sourceChild.PlatformData, orphanPaths);
                sourceChild.UpdatedAt = DateTime.UtcNow;
                touched = true;
            }

            if (touched)
            {
                mutatedSourceIds.Add(sourceChild.Id);
            }
        }

        if (mutatedSourceIds.Count > 0)
        {
            await OrdinaryWriteCustody.SaveAsync(_db, mutatedSourceIds.ToList(), localVaultId, ct);
        }
    }

    /// <summary>
    /// Derive the parent CommitHistory <c>Source</c> string from a child commit's
    /// <c>Source</c> string. "{repoUrl}:{branch}:commit:{sha}" → "{repoUrl}:{branch}:commit-history".
    /// </summary>
    internal static string? BuildCommitHistoryParentSource(string childSource)
    {
        const string marker = ":commit:";
        var idx = childSource.LastIndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return null;
        return childSource[..idx] + ":commit-history";
    }

    /// <summary>
    /// Generic last-write-wins sync for reference entities (Topic, Tag, Person, Location, Event).
    /// </summary>

    /// <summary>
    /// Portable JSON often omits Z on timestamps; STJ yields Unspecified Kind which
    /// Npgsql rejects for timestamptz columns. Treat Unspecified as UTC.
    /// </summary>
    private static DateTime AsUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    private async Task<Dictionary<Guid, global::Knowz.Core.Entities.Tag>> ResolveTagsAsync(
        List<global::Knowz.Core.Portability.PortableTag> incoming, Guid tenantId, CancellationToken ct)
    {
        var ids = incoming.Select(t => t.Id).ToArray();
        var names = incoming.Select(t => t.Name).Distinct().ToArray();
        var existing = await _db.Tags.Where(t => t.TenantId == tenantId && (ids.Contains(t.Id) || names.Contains(t.Name))).ToListAsync(ct);
        var byId = existing.ToDictionary(t => t.Id);
        var byName = existing.ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var source in incoming)
        {
            if (byId.ContainsKey(source.Id)) continue;
            if (!byName.TryGetValue(source.Name, out var tag))
            {
                tag = new() { Id = source.Id, Name = source.Name, TenantId = tenantId,
                    CreatedAt = AsUtc(source.CreatedAt), UpdatedAt = AsUtc(source.UpdatedAt), PlatformData = ExtensionJson(source.ExtensionData) };
                _db.Tags.Add(tag);
                byName.Add(tag.Name, tag);
            }
            byId[source.Id] = tag;
        }
        return byId;
    }

    private static string? ExtensionJson(Dictionary<string, System.Text.Json.JsonElement>? extensions) =>
        extensions is { Count: > 0 } ? System.Text.Json.JsonSerializer.Serialize(extensions) : null;

    private async Task<int> SyncEntities<TPortable, TEntity>(
        List<TPortable> incoming,
        DbSet<TEntity> dbSet,
        Guid tenantId,
        Action<TPortable, TEntity> updateAction,
        bool allowUpdateExisting,
        CancellationToken ct)
        where TPortable : class
        where TEntity : class, global::Knowz.Core.Interfaces.ISelfHostedEntity
    {
        var count = 0;
        foreach (var item in incoming)
        {
            var id = (Guid)item.GetType().GetProperty("Id")!.GetValue(item)!;
            var updatedAt = AsUtc((DateTime)item.GetType().GetProperty("UpdatedAt")!.GetValue(item)!);

            var existing = await dbSet.IgnoreQueryFilters()
                .FirstOrDefaultAsync(e => e.TenantId == tenantId && e.Id == id, ct);

            if (existing != null)
            {
                if (allowUpdateExisting && updatedAt > existing.UpdatedAt)
                {
                    updateAction(item, existing);
                    existing.UpdatedAt = updatedAt;
                    count++;
                }
            }
            else
            {
                var createdAt = AsUtc((DateTime)item.GetType().GetProperty("CreatedAt")!.GetValue(item)!);
                var newEntity = (TEntity)Activator.CreateInstance(typeof(TEntity))!;
                newEntity.Id = id;
                newEntity.TenantId = tenantId;
                newEntity.CreatedAt = createdAt;
                newEntity.UpdatedAt = updatedAt;
                updateAction(item, newEntity);
                dbSet.Add(newEntity);
                count++;
            }
        }
        return count;
    }

    private async Task<(bool Applied, Guid? KnowledgeId)> ApplyTombstoneAsync(
        Guid tenantId,
        Guid localVaultId,
        global::Knowz.Core.Portability.SyncTombstoneDto tombstone,
        HashSet<Guid> protectedVaultSet,
        SyncImportCallerContext? callerContext,
        Guid? actorId,
        VaultAccessService? accessSvc,
        bool hasAllVaultsForGlobalTombstones,
        CancellationToken ct)
    {
        // ISelfHostedEntity has no DeletedAt — only IsDeleted + UpdatedAt
        switch (tombstone.EntityType)
        {
            case "Knowledge":
                var k = await _db.KnowledgeItems.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == tombstone.EntityId, ct);
                if (k != null && !k.IsDeleted)
                {
                    await ValidateExistingKnowledgeForMutationAsync(
                        k, tenantId, localVaultId, protectedVaultSet, sourceLink: null,
                        callerContext, actorId, accessSvc, requireDelete: true, ct);
                    if (tombstone.DeletedAt > k.UpdatedAt)
                    {
                        k.IsDeleted = true; k.UpdatedAt = AsUtc(tombstone.DeletedAt);
                        return (true, k.Id);
                    }
                }
                break;
            case "Topic":
                if (!hasAllVaultsForGlobalTombstones)
                    throw new UnauthorizedAccessException("Tombstoning tenant-wide Topic entities requires unrestricted tenant access.");
                var t = await _db.Topics.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == tombstone.EntityId, ct);
                if (t != null && !t.IsDeleted && tombstone.DeletedAt > t.UpdatedAt)
                {
                    t.IsDeleted = true; t.UpdatedAt = AsUtc(tombstone.DeletedAt);
                    return (true, null);
                }
                break;
            case "Person":
                if (!hasAllVaultsForGlobalTombstones)
                    throw new UnauthorizedAccessException("Tombstoning tenant-wide Person entities requires unrestricted tenant access.");
                var p = await _db.Persons.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == tombstone.EntityId, ct);
                if (p != null && !p.IsDeleted && tombstone.DeletedAt > p.UpdatedAt)
                {
                    p.IsDeleted = true; p.UpdatedAt = AsUtc(tombstone.DeletedAt);
                    return (true, null);
                }
                break;
            case "Location":
                if (!hasAllVaultsForGlobalTombstones)
                    throw new UnauthorizedAccessException("Tombstoning tenant-wide Location entities requires unrestricted tenant access.");
                var l = await _db.Locations.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == tombstone.EntityId, ct);
                if (l != null && !l.IsDeleted && tombstone.DeletedAt > l.UpdatedAt)
                {
                    l.IsDeleted = true; l.UpdatedAt = AsUtc(tombstone.DeletedAt);
                    return (true, null);
                }
                break;
            case "Event":
                if (!hasAllVaultsForGlobalTombstones)
                    throw new UnauthorizedAccessException("Tombstoning tenant-wide Event entities requires unrestricted tenant access.");
                var e = await _db.Events.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == tombstone.EntityId, ct);
                if (e != null && !e.IsDeleted && tombstone.DeletedAt > e.UpdatedAt)
                {
                    e.IsDeleted = true; e.UpdatedAt = AsUtc(tombstone.DeletedAt);
                    return (true, null);
                }
                break;
        }
        return (false, null);
    }

    public async Task<VaultSyncStatusDto?> GetStatusAsync(Guid localVaultId, CancellationToken ct = default)
    {
        var link = await _db.VaultSyncLinks
            .FirstOrDefaultAsync(l => l.LocalVaultId == localVaultId, ct);

        if (link == null) return null;

        var vault = await _db.Vaults.FindAsync([localVaultId], ct);

        return new VaultSyncStatusDto
        {
            LinkId = link.Id,
            LocalVaultId = link.LocalVaultId,
            LocalVaultName = vault?.Name ?? "Unknown",
            RemoteVaultId = link.RemoteVaultId,
            PlatformApiUrl = link.PlatformApiUrl,
            PlatformConnectionId = link.PlatformConnectionId,
            Status = link.LastSyncStatus.ToString(),
            LastSyncError = link.LastSyncError,
            LastSyncCompletedAt = link.LastSyncCompletedAt,
            LastPullCursor = link.LastPullCursor,
            LastPushCursor = link.LastPushCursor,
            SyncEnabled = link.SyncEnabled,
        };
    }

    public async Task<List<VaultSyncStatusDto>> ListLinksAsync(CancellationToken ct = default, IReadOnlyCollection<Guid>? readableVaults = null)
    {
        var query = _db.VaultSyncLinks.AsNoTracking();
        if (readableVaults != null) query = query.Where(l => readableVaults.Contains(l.LocalVaultId));
        var links = await query.ToListAsync(ct);
        var vaultIds = links.Select(l => l.LocalVaultId).ToList();
        var vaults = await _db.Vaults
            .Where(v => vaultIds.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, ct);

        return links.Select(link => new VaultSyncStatusDto
        {
            LinkId = link.Id,
            LocalVaultId = link.LocalVaultId,
            LocalVaultName = vaults.TryGetValue(link.LocalVaultId, out var v) ? v.Name : "Unknown",
            RemoteVaultId = link.RemoteVaultId,
            PlatformApiUrl = link.PlatformApiUrl,
            PlatformConnectionId = link.PlatformConnectionId,
            Status = link.LastSyncStatus.ToString(),
            LastSyncError = link.LastSyncError,
            LastSyncCompletedAt = link.LastSyncCompletedAt,
            LastPullCursor = link.LastPullCursor,
            LastPushCursor = link.LastPushCursor,
            SyncEnabled = link.SyncEnabled,
        }).ToList();
    }

    public async Task<VaultSyncStatusDto> EstablishLinkAsync(EstablishSyncLinkRequest request, CancellationToken ct = default)
    {
        // Verify vault exists
        var vault = await _db.Vaults.FindAsync([request.LocalVaultId], ct);
        if (vault == null)
            throw new InvalidOperationException($"Local vault {request.LocalVaultId} not found");

        // Check for existing link
        var existing = await _db.VaultSyncLinks
            .FirstOrDefaultAsync(l => l.LocalVaultId == request.LocalVaultId, ct);
        if (existing != null)
            throw new InvalidOperationException($"Vault {request.LocalVaultId} already has a sync link");

        // V-SEC-07: audit the Connect operation.
        Guid? auditRunId = null;
        if (_auditLog != null)
        {
            try
            {
                auditRunId = await _auditLog.StartAsync(new PlatformSyncRunStart(
                    UserId: _db.PortableActorId ?? Guid.Empty,
                    UserEmail: null,
                    Operation: PlatformSyncOperation.Connect,
                    Direction: PlatformSyncDirection.None,
                    VaultSyncLinkId: null), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PlatformAuditLog.StartAsync failed for Connect");
            }
        }

        try
        {
            // Resolve the PlatformConnection this link binds to (ADR_G6, #1043 — connections
            // are one-of-many per tenant, so never pick "whichever row the tenant has"):
            //   1. request.PlatformConnectionId → that row (must belong to this tenant);
            //   2. else an existing connection with the same normalized URL;
            //   3. else create one when an API key was supplied;
            //   4. else legacy per-link columns (bootstrapped scenarios / tests without a service).
            var tenantId = _tenantProvider.TenantId;
            var connection = await ResolveConnectionForLinkAsync(request, tenantId, ct);

            var link = new VaultSyncLink
            {
                LocalVaultId = request.LocalVaultId,
                RemoteVaultId = request.RemoteVaultId,
                PlatformConnectionId = connection?.Id,
#pragma warning disable CS0618 // Legacy columns retained until follow-up drop migration.
                PlatformApiUrl = connection?.PlatformApiUrl ?? request.PlatformApiUrl.TrimEnd('/'),
                ApiKeyEncrypted = connection is null ? request.ApiKey : string.Empty,
#pragma warning restore CS0618
            };

            _db.VaultSyncLinks.Add(link);
            await _db.SaveChangesAsync(ct);

            // Register as sync partner AND capture RemoteTenantId from the test response
            // (replaces the Guid.Empty hack).
            try
            {
                await _platformClient.RegisterPartnerAsync(link, $"selfhosted-{vault.Name}", ct);

                if (_connectionService is not null && connection is not null)
                {
                    // Test THE LINK'S connection, not the tenant's primary one.
                    var testResult = await _connectionService.TestByIdAsync(connection.Id, ct: ct);
                    if (testResult.Status == PlatformConnectionTestStatus.Ok && testResult.RemoteTenantId is Guid rid)
                    {
                        link.RemoteTenantId = rid;
                        await _db.SaveChangesAsync(ct);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to register sync partner on platform (will retry on first sync)");
            }

            if (_auditLog != null && auditRunId.HasValue)
            {
                try
                {
                    await _auditLog.CompleteAsync(
                        auditRunId.Value,
                        new PlatformSyncRunResult(ItemCount: 0, BytesTransferred: 0, Status: PlatformSyncRunStatus.Succeeded),
                        ct);
                }
                catch (Exception auditEx)
                {
                    _logger.LogWarning(auditEx, "PlatformAuditLog.CompleteAsync failed for Connect run {RunId}", auditRunId);
                }
            }

            return new VaultSyncStatusDto
            {
                LinkId = link.Id,
                LocalVaultId = link.LocalVaultId,
                LocalVaultName = vault.Name,
                RemoteVaultId = link.RemoteVaultId,
                PlatformApiUrl = link.PlatformApiUrl,
                PlatformConnectionId = link.PlatformConnectionId,
                Status = link.LastSyncStatus.ToString(),
                SyncEnabled = link.SyncEnabled,
            };
        }
        catch (Exception ex)
        {
            if (_auditLog != null && auditRunId.HasValue)
            {
                try
                {
                    await _auditLog.FailAsync(auditRunId.Value, ex.Message, ct);
                }
                catch (Exception auditEx)
                {
                    _logger.LogWarning(auditEx, "PlatformAuditLog.FailAsync failed for Connect run {RunId}", auditRunId);
                }
            }
            throw;
        }
    }

    /// <summary>
    /// ADR_G6 (#1043): pick the connection a new link binds to. See EstablishLinkAsync for the
    /// precedence. Throws when an explicit id is absent or belongs to another tenant.
    /// </summary>
    private async Task<PlatformConnection?> ResolveConnectionForLinkAsync(
        EstablishSyncLinkRequest request, Guid tenantId, CancellationToken ct)
    {
        if (request.PlatformConnectionId is Guid explicitId)
        {
            return await _db.PlatformConnections
                .FirstOrDefaultAsync(c => c.Id == explicitId && c.TenantId == tenantId, ct)
                ?? throw new InvalidOperationException("Platform connection not found.");
        }

        var normalizedUrl = string.IsNullOrWhiteSpace(request.PlatformApiUrl)
            ? string.Empty
            : request.PlatformApiUrl.Trim().TrimEnd('/');

        if (normalizedUrl.Length > 0)
        {
            var byUrl = await _db.PlatformConnections
                .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.PlatformApiUrl == normalizedUrl, ct);
            if (byUrl is not null) return byUrl;
        }

        if (_connectionService is not null && !string.IsNullOrWhiteSpace(request.ApiKey))
        {
            var created = await _connectionService.CreateAsync(
                new UpsertPlatformConnectionRequest(
                    request.PlatformApiUrl,
                    DisplayName: null,
                    ApiKey: request.ApiKey),
                createdByUserId: _db.PortableActorId ?? Guid.Empty,
                ct);

            return await _db.PlatformConnections
                .FirstOrDefaultAsync(c => c.Id == created.Id, ct);
        }

        // Legacy: no service wired, or no key to create with → fall back to the tenant's
        // primary connection if any, else the per-link columns.
        return await _db.PlatformConnections
            .Where(c => c.TenantId == tenantId)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<bool> RemoveLinkAsync(Guid localVaultId, CancellationToken ct = default)
    {
        var link = await _db.VaultSyncLinks
            .FirstOrDefaultAsync(l => l.LocalVaultId == localVaultId, ct);

        if (link == null) return false;

        // Remove associated tombstones
        var tombstones = await _db.SyncTombstones
            .Where(st => st.VaultSyncLinkId == link.Id)
            .ToListAsync(ct);
        _db.SyncTombstones.RemoveRange(tombstones);

        _db.VaultSyncLinks.Remove(link);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    // ------------------------------------------------------------------------
    // Single-item sync (NodeID PlatformSyncItemOps) — V-SEC-09, V-SEC-11, V-SEC-12
    // ------------------------------------------------------------------------

    public async Task<SyncItemResult> SyncItemAsync(
        Guid vaultSyncLinkId,
        Guid knowledgeId,
        SyncItemDirection direction,
        bool overwriteLocal = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        // V-SEC-12: GUIDs are route-validated; belt-and-braces check at service boundary.
        if (knowledgeId == Guid.Empty)
        {
            return new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.Failed,
                Message = "Invalid knowledge id.",
                Duration = sw.Elapsed,
            };
        }

        var link = await _db.VaultSyncLinks
            .FirstOrDefaultAsync(l => l.Id == vaultSyncLinkId, ct);
        if (link == null)
        {
            return new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.NotFound,
                Message = "Sync link not found.",
                Duration = sw.Elapsed,
            };
        }

        await SyncVaultGrants.RequireCallerAsync(_db, _tenantProvider.TenantId, link.LocalVaultId, direction == SyncItemDirection.Pull, ct);
        if (!link.SyncEnabled)
        {
            return new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.PermissionDenied,
                Message = "Sync is disabled for this link.",
                Duration = sw.Elapsed,
            };
        }

        // V-SEC-09: rate limit check BEFORE any platform HTTP call.
        Guid? rateLimitOpId = null;
        if (_rateLimiter != null)
        {
            var decision = await _rateLimiter.CheckAsync(_tenantProvider.TenantId, itemCount: 1, ct);
            if (!decision.Allowed)
            {
                var message = decision.Reason switch
                {
                    RateLimitReason.HourlyQuotaExceeded => "Rate limit exceeded (10 runs per hour).",
                    RateLimitReason.ConcurrentRunInProgress => "Another sync is already in progress for this tenant.",
                    RateLimitReason.ItemLimitExceeded => "Item limit exceeded.",
                    _ => "Rate limit exceeded.",
                };
                throw new RateLimitExceededException(decision.Reason!.Value, decision.RetryAfter, message);
            }
            rateLimitOpId = await _rateLimiter.RecordOperationAsync(
                _tenantProvider.TenantId, $"SyncItem.{direction}", ct);
        }

        // Begin audit row when Node 4's audit log is wired in.
        Guid? auditRunId = null;
        if (_auditLog != null)
        {
            try
            {
                auditRunId = await _auditLog.StartAsync(new PlatformSyncRunStart(
                    UserId: _db.PortableActorId ?? Guid.Empty,
                    UserEmail: null,
                    Operation: direction == SyncItemDirection.Pull
                        ? PlatformSyncOperation.PullItem
                        : PlatformSyncOperation.PushItem,
                    Direction: direction == SyncItemDirection.Pull
                        ? PlatformSyncDirection.Pull
                        : PlatformSyncDirection.Push,
                    VaultSyncLinkId: link.Id,
                    KnowledgeId: knowledgeId), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PlatformAuditLog.StartAsync failed for SyncItemAsync");
            }
        }

        SyncItemResult result;
        try
        {
            result = direction == SyncItemDirection.Pull
                ? await SyncItemPullAsync(link, knowledgeId, overwriteLocal, sw, ct)
                : await SyncItemPushAsync(link, knowledgeId, sw, ct);
        }
        catch (RateLimitExceededException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Platform unreachable during SyncItemAsync {Direction}", direction);
            result = new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.Failed,
                Message = "Platform is unreachable",
                Duration = sw.Elapsed,
            };
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "SyncItemAsync {Direction} failed", direction);
            result = new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.Failed,
                Message = ex.Message.Contains("invalid data", StringComparison.OrdinalIgnoreCase)
                    ? "Platform returned invalid data"
                    : ex.Message,
                Duration = sw.Elapsed,
            };
        }
        finally
        {
            if (_rateLimiter != null && rateLimitOpId.HasValue)
                await _rateLimiter.CompleteOperationAsync(rateLimitOpId.Value, ct);
        }

        // Close out the audit row.
        if (_auditLog != null && auditRunId.HasValue)
        {
            try
            {
                if (result.Success)
                {
                    await _auditLog.CompleteAsync(
                        auditRunId.Value,
                        new PlatformSyncRunResult(
                            ItemCount: 1,
                            BytesTransferred: 0,
                            Status: PlatformSyncRunStatus.Succeeded),
                        ct);
                }
                else
                {
                    await _auditLog.FailAsync(
                        auditRunId.Value,
                        result.Message ?? "Unknown failure",
                        ct);
                }
            }
            catch (Exception auditEx)
            {
                _logger.LogWarning(auditEx, "PlatformAuditLog finalization failed for SyncItemAsync");
            }
        }

        return result;
    }

    private async Task<SyncItemResult> SyncItemPullAsync(
        VaultSyncLink link, Guid remoteKnowledgeId, bool overwriteLocal, Stopwatch sw, CancellationToken ct)
    {
        var package = await _platformClient.ExportItemAsync(link, remoteKnowledgeId, ct);
        if (package == null)
        {
            return new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.NotFound,
                Message = "Item not found on platform.",
                Duration = sw.Elapsed,
            };
        }

        // V-SEC-12: payload must contain the exact id we asked for.
        if (package.Data.KnowledgeItems.Count != 1 ||
            package.Data.KnowledgeItems[0].Id != remoteKnowledgeId)
        {
            return new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.Failed,
                Message = "Platform returned invalid data",
                Duration = sw.Elapsed,
            };
        }

        var tenantId = _tenantProvider.TenantId;
        var existing = await _db.KnowledgeItems
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(k => k.TenantId == tenantId && k.Id == remoteKnowledgeId, ct);

        // V-SEC-11: Skip-by-default when local exists. Overwrite only when explicit.
        if (existing != null && !overwriteLocal)
        {
            return new SyncItemResult
            {
                Success = true,
                Outcome = SyncItemOutcome.Skipped,
                LocalKnowledgeId = existing.Id,
                Message = "Local copy exists — set overwriteLocal=true to overwrite.",
                Duration = sw.Elapsed,
            };
        }

        // Prefer the strategy-aware PortableImportService. Fall back to the orchestrator's
        // internal last-write-wins import only when DI hasn't wired it (legacy tests).
        var strategy = overwriteLocal ? ImportConflictStrategy.Overwrite : ImportConflictStrategy.Skip;
        if (_importService != null)
        {
            await SyncVaultGrants.RequireCallerAsync(_db, tenantId, link.LocalVaultId, true, ct);
            var importResult = await _importService.ImportAsync(package, strategy, ct);
            if (!importResult.Success)
            {
                return new SyncItemResult
                {
                    Success = false,
                    Outcome = SyncItemOutcome.Failed,
                    Message = importResult.Error ?? "Import failed.",
                    Duration = sw.Elapsed,
                };
            }
        }
        else
        {
            var importResult = await ImportSyncDeltaLocallyAsync(package, link.LocalVaultId, ct);
            if (!importResult.Success)
            {
                return new SyncItemResult
                {
                    Success = false,
                    Outcome = SyncItemOutcome.Failed,
                    Message = importResult.Error ?? "Import failed.",
                    Duration = sw.Elapsed,
                };
            }
        }

        return new SyncItemResult
        {
            Success = true,
            Outcome = existing == null ? SyncItemOutcome.Created : SyncItemOutcome.Updated,
            LocalKnowledgeId = remoteKnowledgeId,
            Duration = sw.Elapsed,
        };
    }

    private async Task<SyncItemResult> SyncItemPushAsync(
        VaultSyncLink link, Guid localKnowledgeId, Stopwatch sw, CancellationToken ct)
    {
        var isInVault = await _db.KnowledgeVaults
            .IgnoreQueryFilters()
            .AnyAsync(kv => kv.VaultId == link.LocalVaultId && kv.KnowledgeId == localKnowledgeId, ct);

        if (!isInVault)
        {
            return new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.NotFound,
                Message = "Knowledge item is not in this vault.",
                Duration = sw.Elapsed,
            };
        }

        PortableExportPackage package;
        try
        {
            package = await _exportService.ExportSingleItemAsync(
                link.LocalVaultId, localKnowledgeId, ct);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return new SyncItemResult
            {
                Success = false,
                Outcome = SyncItemOutcome.NotFound,
                Message = ex.Message,
                Duration = sw.Elapsed,
            };
        }

        await SyncVaultGrants.RequireCallerAsync(_db, _tenantProvider.TenantId, link.LocalVaultId, false, ct);
        var platformResponse = await _platformClient.ImportDeltaAsync(link, package, ct);

        return new SyncItemResult
        {
            Success = true,
            LocalKnowledgeId = localKnowledgeId,
            Outcome = platformResponse.Accepted > 0 ? SyncItemOutcome.Updated : SyncItemOutcome.Unchanged,
            Duration = sw.Elapsed,
        };
    }
}

public sealed record SyncImportCallerContext(
    Guid UserId,
    bool HasAllVaults,
    bool CanDelete,
    Guid? SandboxVaultId);
