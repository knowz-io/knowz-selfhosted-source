using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.Services.GitCommitHistory;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using LibGit2Sharp;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Application.Services;

public class GitSyncService : IGitSyncService
{
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly IDataProtector _dataProtector;
    private readonly Channel<GitSyncWorkItem> _gitSyncChannel;
    private readonly IEnrichmentOutboxWriter _enrichmentWriter;
    private readonly IGitCommitHistoryService _commitHistoryService;
    private readonly ILogger<GitSyncService> _logger;

    /// <summary>
    /// Internal test-only flag allowing local temp git repositories in unit tests.
    /// ALWAYS false in production; HTTP endpoints always enforce strict remote HTTP(S) SSRF validation.
    /// </summary>
    internal bool AllowLocalRepositoryUrlsForTests { get; set; }

    private static readonly string[] DefaultFilePatterns = new[]
    {
        "**/*.md", "**/*.txt", "**/*.json", "**/*.rst", "**/*.yaml", "**/*.yml"
    };

    public GitSyncService(
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        IDataProtectionProvider dataProtectionProvider,
        Channel<GitSyncWorkItem> gitSyncChannel,
        IEnrichmentOutboxWriter enrichmentWriter,
        IGitCommitHistoryService commitHistoryService,
        ILogger<GitSyncService> logger)
    {
        _db = db;
        _tenantProvider = tenantProvider;
        _dataProtector = dataProtectionProvider.CreateProtector("Knowz.SelfHosted.GitSync");
        _gitSyncChannel = gitSyncChannel;
        _enrichmentWriter = enrichmentWriter;
        _commitHistoryService = commitHistoryService;
        _logger = logger;
    }

    /// <summary>
    /// Configure a git repository for a vault. Creates or updates the configuration.
    /// </summary>
    public async Task<GitRepository> ConfigureAsync(
        Guid vaultId, string repoUrl, string branch, string? pat, string? filePatterns,
        bool? trackCommitHistory = null, int? commitHistoryDepth = null,
        CancellationToken ct = default)
    {
        var tenantId = _tenantProvider.TenantId;

        // Defense-in-depth: enforce the platform ceiling at the service boundary as well.
        if (commitHistoryDepth.HasValue && (commitHistoryDepth.Value < 1 || commitHistoryDepth.Value > 2000))
        {
            throw new InvalidOperationException(
                $"CommitHistoryDepth must be between 1 and 2000 (got {commitHistoryDepth.Value}).");
        }

        // B4-R7-03: Enforce active tenant and ordinary (non-protected) target vault before configuring git sync.
        if (await _db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct))
            throw SealedItemLockedException.OrdinaryWriteUnavailable();

        // Verify vault exists in caller's tenant and is live
        var vault = await _db.Vaults.FirstOrDefaultAsync(v => v.Id == vaultId && v.TenantId == tenantId && !v.IsDeleted, ct);
        if (vault == null)
            throw new InvalidOperationException($"Vault {vaultId} not found.");

        if (await SelfHostedInlineSyncPolicy.IsProtectedVaultAsync(_db, tenantId, vaultId, ct))
            throw SealedItemLockedException.OrdinaryWriteUnavailable();

        // B4-R9-C2: Defense-in-depth repository URL validation (forbids local paths, file://, ssh://, SSRF targets).
        var (urlValid, urlError) = ValidateRepositoryUrl(repoUrl, AllowLocalRepositoryUrlsForTests);
        if (!urlValid)
            throw new InvalidOperationException(urlError ?? "Invalid repository URL.");

        var existing = await _db.GitRepositories
            .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.VaultId == vaultId && !g.IsDeleted, ct);

        if (existing != null)
        {
            // Update existing config
            existing.RepositoryUrl = repoUrl;
            existing.Branch = branch;
            existing.FilePatterns = filePatterns;
            existing.UpdatedAt = DateTime.UtcNow;

            if (trackCommitHistory.HasValue)
            {
                existing.TrackCommitHistory = trackCommitHistory.Value;
            }
            if (commitHistoryDepth.HasValue)
            {
                existing.CommitHistoryDepth = commitHistoryDepth.Value;
            }

            if (!string.IsNullOrWhiteSpace(pat))
            {
                existing.PlatformData = _dataProtector.Protect(pat);
            }

            await OrdinaryWriteCustody.SaveAsync(_db, [], vaultId, ct);
            _logger.LogInformation("Updated git sync config for VaultId {VaultId}", vaultId);
            return existing;
        }

        var gitRepo = new GitRepository
        {
            TenantId = tenantId,
            VaultId = vaultId,
            RepositoryUrl = repoUrl,
            Branch = branch,
            FilePatterns = filePatterns,
            Status = "NotSynced",
            PlatformData = !string.IsNullOrWhiteSpace(pat) ? _dataProtector.Protect(pat) : null,
            TrackCommitHistory = trackCommitHistory ?? false,
            CommitHistoryDepth = commitHistoryDepth
        };

        _db.GitRepositories.Add(gitRepo);
        await OrdinaryWriteCustody.SaveAsync(_db, [], vaultId, ct);
        _logger.LogInformation("Created git sync config for VaultId {VaultId}", vaultId);
        return gitRepo;
    }

    /// <summary>
    /// Queue a sync request for background processing.
    /// </summary>
    public async Task TriggerSyncAsync(Guid vaultId, CancellationToken ct = default)
    {
        var tenantId = _tenantProvider.TenantId;

        // B4-R7-03: Enforce active tenant and ordinary (non-protected) vault custody before queuing sync.
        if (await _db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct))
            throw SealedItemLockedException.OrdinaryWriteUnavailable();

        var vaultExists = await _db.Vaults.AsNoTracking()
            .AnyAsync(v => v.Id == vaultId && v.TenantId == tenantId && !v.IsDeleted, ct);
        if (!vaultExists)
            throw new InvalidOperationException($"Vault {vaultId} not found.");

        if (await SelfHostedInlineSyncPolicy.IsProtectedVaultAsync(_db, tenantId, vaultId, ct))
            throw SealedItemLockedException.OrdinaryWriteUnavailable();

        await OrdinaryWriteCustody.RequireAsync(_db, [], vaultId, ct);

        var gitRepo = await _db.GitRepositories
            .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.VaultId == vaultId && !g.IsDeleted, ct);

        if (gitRepo == null)
            throw new InvalidOperationException($"No git sync configuration found for vault {vaultId}.");

        var (urlValid, urlError) = ValidateRepositoryUrl(gitRepo.RepositoryUrl, AllowLocalRepositoryUrlsForTests);
        if (!urlValid)
            throw new InvalidOperationException(urlError ?? "Invalid repository URL.");

        if (gitRepo.Status == "Syncing")
            throw new InvalidOperationException("A sync is already in progress for this vault.");

        await _gitSyncChannel.Writer.WriteAsync(new GitSyncWorkItem(vaultId, tenantId), ct);
        _logger.LogInformation("Queued git sync for VaultId {VaultId}", vaultId);
    }

    /// <summary>
    /// Get the current git sync configuration and status for a vault.
    /// </summary>
    public async Task<GitSyncStatusDto?> GetStatusAsync(Guid vaultId, CancellationToken ct = default)
    {
        var tenantId = _tenantProvider.TenantId;
        var gitRepo = await _db.GitRepositories
            .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.VaultId == vaultId && !g.IsDeleted, ct);

        if (gitRepo == null)
            return null;

        return new GitSyncStatusDto
        {
            Id = gitRepo.Id,
            VaultId = gitRepo.VaultId,
            RepositoryUrl = gitRepo.RepositoryUrl,
            Branch = gitRepo.Branch,
            LastSyncCommitSha = gitRepo.LastSyncCommitSha,
            LastSyncAt = gitRepo.LastSyncAt,
            Status = gitRepo.Status,
            FilePatterns = gitRepo.FilePatterns,
            ErrorMessage = gitRepo.ErrorMessage,
            CreatedAt = gitRepo.CreatedAt,
            TrackCommitHistory = gitRepo.TrackCommitHistory,
            CommitHistoryDepth = gitRepo.CommitHistoryDepth
        };
    }

    /// <summary>
    /// Get sync history from audit logs.
    /// </summary>
    public async Task<List<GitSyncHistoryDto>> GetHistoryAsync(Guid vaultId, CancellationToken ct = default)
    {
        var tenantId = _tenantProvider.TenantId;
        var gitRepo = await _db.GitRepositories
            .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.VaultId == vaultId && !g.IsDeleted, ct);

        if (gitRepo == null)
            return new List<GitSyncHistoryDto>();

        var auditLogs = await _db.AuditLogs
            .Where(a => a.EntityType == "GitRepository" && a.EntityId == gitRepo.Id)
            .OrderByDescending(a => a.Timestamp)
            .Take(50)
            .ToListAsync(ct);

        return auditLogs.Select(a => new GitSyncHistoryDto
        {
            Timestamp = a.Timestamp,
            Action = a.Action,
            Details = a.Details
        }).ToList();
    }

    /// <summary>
    /// Soft-delete the git sync configuration for a vault.
    /// </summary>
    public async Task<bool> RemoveAsync(Guid vaultId, CancellationToken ct = default)
    {
        var tenantId = _tenantProvider.TenantId;
        var gitRepo = await _db.GitRepositories
            .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.VaultId == vaultId && !g.IsDeleted, ct);

        if (gitRepo == null)
            return false;

        gitRepo.IsDeleted = true;
        gitRepo.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Removed git sync config for VaultId {VaultId}", vaultId);
        return true;
    }

    /// <summary>
    /// Execute the actual sync operation. Called by GitSyncBackgroundService.
    /// </summary>
    public async Task ExecuteSyncAsync(Guid vaultId, CancellationToken ct)
    {
        var ambientTenantId = _tenantProvider.TenantId;
        var gitRepo = await _db.GitRepositories
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(g => g.VaultId == vaultId && !g.IsDeleted
                && (ambientTenantId == Guid.Empty || g.TenantId == ambientTenantId), ct);

        if (gitRepo == null)
        {
            _logger.LogWarning("Git sync config not found for VaultId {VaultId}", vaultId);
            return;
        }

        var tenantId = gitRepo.TenantId;

        // B4-R7-03: Refuse syncing for inactive tenants, deleted/missing vaults, or protected vaults.
        if (await _db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct))
        {
            _logger.LogWarning("Git sync skipped for VaultId {VaultId}: tenant {TenantId} is inactive.", vaultId, tenantId);
            return;
        }

        var vaultLive = await _db.Vaults
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(v => v.Id == vaultId && v.TenantId == tenantId && !v.IsDeleted, ct);
        if (!vaultLive)
        {
            _logger.LogWarning("Git sync skipped for VaultId {VaultId}: vault not found or deleted.", vaultId);
            return;
        }

        if (await SelfHostedInlineSyncPolicy.IsProtectedVaultAsync(_db, tenantId, vaultId, ct))
        {
            _logger.LogWarning("Git sync refused for VaultId {VaultId}: target vault has protected custody.", vaultId);
            gitRepo.Status = "Failed";
            gitRepo.ErrorMessage = SelfHostedInlineSyncPolicy.Message;
            gitRepo.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return;
        }

        try
        {
            // B4-R9-C2: Re-validate repository URL before touching filesystem or network (defense-in-depth).
            var (urlValid, urlError) = ValidateRepositoryUrl(gitRepo.RepositoryUrl, AllowLocalRepositoryUrlsForTests);
            if (!urlValid)
                throw new InvalidOperationException(urlError ?? "Invalid repository URL.");

            // Set status to Syncing
            gitRepo.Status = "Syncing";
            gitRepo.ErrorMessage = null;
            gitRepo.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            // Decrypt PAT if available
            string? pat = null;
            if (!string.IsNullOrWhiteSpace(gitRepo.PlatformData))
            {
                try
                {
                    pat = _dataProtector.Unprotect(gitRepo.PlatformData);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to decrypt PAT for VaultId {VaultId}", vaultId);
                }
            }

            // Determine clone path
            var repoDir = Path.Combine(Path.GetTempPath(), "knowz-git-sync", gitRepo.Id.ToString());
            Directory.CreateDirectory(Path.GetDirectoryName(repoDir)!);

            // Clone or pull
            string commitSha;
            if (Directory.Exists(Path.Combine(repoDir, ".git")))
            {
                commitSha = PullRepository(repoDir, pat, gitRepo.Branch, AllowLocalRepositoryUrlsForTests);
            }
            else
            {
                commitSha = CloneRepository(gitRepo.RepositoryUrl, repoDir, pat, gitRepo.Branch);
            }

            // B4-R9-C2: Collect git tree symlink entries so they are never ingested (even when core.symlinks=false).
            var gitSymlinkPaths = CollectGitSymlinkPaths(repoDir);

            // Parse file patterns
            var patterns = ParseFilePatterns(gitRepo.FilePatterns);

            // Walk files matching patterns (skipping OS symlinks, reparse points, and git symlink entries)
            var matchedFiles = WalkFiles(repoDir, patterns, gitSymlinkPaths);
            _logger.LogInformation("Git sync for VaultId {VaultId}: found {Count} matching files", vaultId, matchedFiles.Count);

            // Get existing knowledge items synced from this repo (explicitly restating TenantId on both sets)
            var existingItems = await _db.KnowledgeItems
                .IgnoreQueryFilters()
                .Where(k => k.TenantId == tenantId && k.Source == "git-sync" && !k.IsDeleted)
                .Join(
                    _db.KnowledgeVaults.IgnoreQueryFilters().Where(kv => kv.TenantId == tenantId && kv.VaultId == vaultId),
                    k => k.Id,
                    kv => kv.KnowledgeId,
                    (k, kv) => k)
                .ToListAsync(ct);

            // B4-R7-03: Partition out sealed, recovery-state, field-encrypted, key-ref, protected-file, and
            // protected-vault items so git sync can NEVER overwrite, duplicate, soft-delete, or enrich them.
            var existingIds = existingItems.Select(k => k.Id).ToList();
            var sealedIds = existingIds.Count == 0
                ? new HashSet<Guid>()
                : (await _db.ShSealedKnowledge.IgnoreQueryFilters().AsNoTracking()
                    .Where(s => s.TenantId == tenantId && existingIds.Contains(s.KnowledgeId))
                    .Select(s => s.KnowledgeId)
                    .ToListAsync(ct)).ToHashSet();
            var bodyKeyRefIds = existingIds.Count == 0
                ? new HashSet<Guid>()
                : (await _db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking()
                    .Where(r => r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && r.Role == "body" && existingIds.Contains(r.OwnerId))
                    .Select(r => r.OwnerId)
                    .ToListAsync(ct)).ToHashSet();
            var protectedVaultIds = SelfHostedInlineSyncPolicy.ProtectedVaultIds(_db, tenantId);
            var inProtectedVaultIds = existingIds.Count == 0
                ? new HashSet<Guid>()
                : (await _db.KnowledgeVaults.IgnoreQueryFilters().AsNoTracking()
                    .Where(kv => kv.TenantId == tenantId && existingIds.Contains(kv.KnowledgeId) && protectedVaultIds.Contains(kv.VaultId))
                    .Select(kv => kv.KnowledgeId)
                    .ToListAsync(ct)).ToHashSet();
            var protectedFileOwnerIds = existingIds.Count == 0
                ? new HashSet<Guid>()
                : await KnowledgeService.ProtectedFileOwnersAsync(_db, existingIds, ct);

            var protectedPaths = new HashSet<string>(StringComparer.Ordinal);
            var existingByPath = new Dictionary<string, Knowledge>(StringComparer.Ordinal);
            foreach (var item in existingItems)
            {
                var pathKey = item.FilePath ?? string.Empty;
                var isProtected = item.PortableRecoveryState != null
                    || item.EncryptedFieldsJson != null
                    || sealedIds.Contains(item.Id)
                    || bodyKeyRefIds.Contains(item.Id)
                    || inProtectedVaultIds.Contains(item.Id)
                    || protectedFileOwnerIds.Contains(item.Id);
                if (isProtected)
                {
                    protectedPaths.Add(pathKey);
                }
                else
                {
                    existingByPath[pathKey] = item;
                }
            }

            var processedPaths = new HashSet<string>(StringComparer.Ordinal);
            var changedIds = new List<Guid>();
            var updatedExistingIds = new List<Guid>();

            foreach (var (relativePath, fullPath) in matchedFiles)
            {
                ct.ThrowIfCancellationRequested();

                // B4-R9-C2: Read-time symlink & canonical containment gate before reading a single byte.
                if (IsExcludedByGitSymlink(relativePath, gitSymlinkPaths) || !IsSafeContainedRegularFile(repoDir, fullPath))
                {
                    _logger.LogWarning("Skipping unsafe or symlinked git-sync path {Path} in VaultId {VaultId}", relativePath, vaultId);
                    continue;
                }

                processedPaths.Add(relativePath);

                // Never overwrite or create a plaintext shadow for a protected/sealed/recovery path.
                if (protectedPaths.Contains(relativePath))
                {
                    _logger.LogWarning("Skipping protected git-synced item at path {Path} in VaultId {VaultId}", relativePath, vaultId);
                    continue;
                }

                var fileContent = await File.ReadAllTextAsync(fullPath, ct);
                var contentHash = ComputeSha256(fileContent);

                if (existingByPath.TryGetValue(relativePath, out var existing))
                {
                    // Check if content changed by comparing hash
                    var existingHash = ComputeSha256(existing.Content);
                    if (existingHash != contentHash)
                    {
                        existing.Content = fileContent;
                        existing.Title = DeriveTitleFromPath(relativePath);
                        existing.UpdatedAt = DateTime.UtcNow;
                        changedIds.Add(existing.Id);
                        updatedExistingIds.Add(existing.Id);
                        _logger.LogDebug("Updated git-synced item: {Path}", relativePath);
                    }
                }
                else
                {
                    // Create new knowledge item
                    var newItem = new Knowledge
                    {
                        TenantId = tenantId,
                        Title = DeriveTitleFromPath(relativePath),
                        Content = fileContent,
                        Type = KnowledgeType.Note,
                        Source = "git-sync",
                        FilePath = relativePath,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    };

                    _db.KnowledgeItems.Add(newItem);

                    // Link to vault
                    _db.KnowledgeVaults.Add(new KnowledgeVault
                    {
                        TenantId = tenantId,
                        KnowledgeId = newItem.Id,
                        VaultId = vaultId,
                        IsPrimary = true
                    });

                    changedIds.Add(newItem.Id);
                    _logger.LogDebug("Created git-synced item: {Path}", relativePath);
                }
            }

            // Collect ordinary items whose files were removed from the repo
            var itemsToSoftDelete = new List<Knowledge>();
            foreach (var kvp in existingByPath)
            {
                if (!processedPaths.Contains(kvp.Key))
                {
                    itemsToSoftDelete.Add(kvp.Value);
                }
            }

            // Enforce OrdinaryWriteCustody BEFORE mutating/soft-deleting (including active tenant & non-protected vault)
            var allMutatedExistingIds = updatedExistingIds
                .Concat(itemsToSoftDelete.Select(x => x.Id))
                .Distinct()
                .ToList();
            await OrdinaryWriteCustody.RequireAsync(_db, allMutatedExistingIds, vaultId, ct);

            foreach (var removed in itemsToSoftDelete)
            {
                removed.IsDeleted = true;
                removed.UpdatedAt = DateTime.UtcNow;
                _logger.LogDebug("Soft-deleted git-synced item (file removed): {Path}", removed.FilePath);
            }

            await OrdinaryWriteCustody.SaveAsync(_db, allMutatedExistingIds, vaultId, ct);

            // ─── NODE-4: Commit-history ingestion ────────────────────────────
            // Gated on TrackCommitHistory flag (default OFF). Walks commits via LibGit2Sharp,
            // hands them to IGitCommitHistoryService which creates parent + per-commit
            // children, elaborates them in-process, and writes KnowledgeRelationship edges.
            // Errors are logged but do not fail the file-sync checkpoint — commit-history
            // is strictly additive.
            if (gitRepo.TrackCommitHistory)
            {
                try
                {
                    var descriptors = EnumerateCommitDescriptors(
                        repoDir,
                        sinceSha: gitRepo.LastCommitHistorySyncSha,
                        maxCommits: Math.Min(
                            gitRepo.CommitHistoryDepth ?? GitCommitHistoryService.DefaultCommitHistoryDepth,
                            GitCommitHistoryService.MaxCommitHistoryDepth));

                    var newestSha = await _commitHistoryService.ProcessCommitsAsync(
                        gitRepo.Id, descriptors, vaultId, ct);

                    if (!string.IsNullOrEmpty(newestSha))
                    {
                        gitRepo.LastCommitHistorySyncSha = newestSha;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Commit-history ingestion failed for VaultId {VaultId} — file sync continues",
                        vaultId);
                }
            }

            // Update sync status
            gitRepo.LastSyncCommitSha = commitSha;
            gitRepo.LastSyncAt = DateTime.UtcNow;
            gitRepo.Status = "Synced";
            gitRepo.ErrorMessage = null;
            gitRepo.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            // Queue changed items for enrichment only if still eligible under PortableProcessingPolicy
            foreach (var knowledgeId in changedIds)
            {
                try
                {
                    if (!await PortableProcessingPolicy.CanProcessAsync(_db, knowledgeId, tenantId, ct))
                    {
                        _logger.LogInformation("Skipped enrichment enqueue for protected git-synced knowledge {Id}", knowledgeId);
                        continue;
                    }

                    await _enrichmentWriter.EnqueueAsync(knowledgeId, tenantId, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to enqueue enrichment for knowledge {Id}", knowledgeId);
                }
            }

            // Write audit log entry
            _db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                EntityType = "GitRepository",
                EntityId = gitRepo.Id,
                Action = "Sync",
                Timestamp = DateTime.UtcNow,
                Details = JsonSerializer.Serialize(new
                {
                    CommitSha = commitSha,
                    FilesProcessed = matchedFiles.Count,
                    FilesChanged = changedIds.Count,
                    FilesRemoved = itemsToSoftDelete.Count
                })
            });
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Git sync completed for VaultId {VaultId}: {Changed} changed, {Total} total files",
                vaultId, changedIds.Count, matchedFiles.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Git sync failed for VaultId {VaultId}", vaultId);
            gitRepo.Status = "Failed";
            gitRepo.ErrorMessage = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message;
            gitRepo.UpdatedAt = DateTime.UtcNow;

            // Write failure audit log
            _db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                EntityType = "GitRepository",
                EntityId = gitRepo.Id,
                Action = "SyncFailed",
                Timestamp = DateTime.UtcNow,
                Details = ex.Message.Length > 4000 ? ex.Message[..4000] : ex.Message
            });

            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Walk commits from HEAD backwards (newest-first), stopping at <paramref name="sinceSha"/>
    /// (exclusive) or after <paramref name="maxCommits"/> commits. Produces
    /// <see cref="CommitDescriptor"/> records with path + line-count stats only — NO diff body
    /// (CRIT-2 enforcement at the producer layer).
    ///
    /// NODE-4: selfhosted commit walker. Mirrors platform's
    /// <c>LibGit2SharpWrapper.EnumerateCommitsAsync</c> shape, inlined here because the
    /// selfhosted edition does not have a parallel IGitOperations abstraction.
    /// </summary>
    internal static List<CommitDescriptor> EnumerateCommitDescriptors(
        string repoDir,
        string? sinceSha,
        int maxCommits)
    {
        var result = new List<CommitDescriptor>();
        using var repo = new Repository(repoDir);

        var filter = new CommitFilter
        {
            SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Time,
            IncludeReachableFrom = repo.Head.Tip
        };

        foreach (var commit in repo.Commits.QueryBy(filter))
        {
            if (!string.IsNullOrEmpty(sinceSha) &&
                string.Equals(commit.Sha, sinceSha, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (result.Count >= maxCommits)
            {
                break;
            }

            var changedFiles = new List<CommitChangedFile>();
            if (commit.Parents.Any())
            {
                var parentTree = commit.Parents.First().Tree;
                var patch = repo.Diff.Compare<Patch>(parentTree, commit.Tree);
                foreach (var fileChange in patch)
                {
                    var type = fileChange.Status switch
                    {
                        ChangeKind.Added => GitCommitChangeType.Added,
                        ChangeKind.Deleted => GitCommitChangeType.Deleted,
                        ChangeKind.Renamed => GitCommitChangeType.Renamed,
                        _ => GitCommitChangeType.Modified
                    };
                    changedFiles.Add(new CommitChangedFile(
                        fileChange.Path,
                        fileChange.LinesAdded,
                        fileChange.LinesDeleted,
                        type));
                }
            }

            result.Add(new CommitDescriptor(
                Sha: commit.Sha,
                ParentShas: commit.Parents.Select(p => p.Sha).ToList(),
                AuthorName: commit.Author?.Name ?? string.Empty,
                AuthorEmail: commit.Author?.Email ?? string.Empty,
                AuthoredAt: commit.Author?.When ?? DateTimeOffset.MinValue,
                CommittedAt: commit.Committer?.When ?? DateTimeOffset.MinValue,
                Message: commit.Message ?? string.Empty,
                ChangedFiles: changedFiles));
        }

        return result;
    }

    private static string CloneRepository(string url, string path, string? pat, string branch)
    {
        var cloneOptions = new CloneOptions
        {
            BranchName = branch,
            RecurseSubmodules = false,
            Checkout = false
        };

        if (!string.IsNullOrWhiteSpace(pat))
        {
            cloneOptions.FetchOptions.CredentialsProvider = (_, _, _) =>
                new UsernamePasswordCredentials
                {
                    Username = pat,
                    Password = string.Empty
                };
        }

        var repoPath = Repository.Clone(url, path, cloneOptions);

        using var repo = new Repository(repoPath);
        // B4-R9-C2: Never materialize OS symlinks during git checkout.
        repo.Config.Set("core.symlinks", false);
        var tip = repo.Head.Tip
            ?? repo.Branches[branch]?.Tip
            ?? repo.Branches[$"origin/{branch}"]?.Tip
            ?? throw new InvalidOperationException($"Branch '{branch}' could not be resolved after clone.");
        repo.Reset(ResetMode.Hard, tip);
        return tip.Sha;
    }

    private static string PullRepository(string path, string? pat, string branch, bool allowLocalForTests = false)
    {
        using var repo = new Repository(path);
        repo.Config.Set("core.symlinks", false);

        var fetchOptions = new FetchOptions();
        if (!string.IsNullOrWhiteSpace(pat))
        {
            fetchOptions.CredentialsProvider = (_, _, _) =>
                new UsernamePasswordCredentials
                {
                    Username = pat,
                    Password = string.Empty
                };
        }

        // Fetch from origin (re-validate remote URL as defense-in-depth)
        var remote = repo.Network.Remotes["origin"];
        var (remoteValid, remoteError) = ValidateRepositoryUrl(remote.Url, allowLocalForTests);
        if (!remoteValid)
            throw new InvalidOperationException(remoteError ?? "Invalid remote repository URL.");

        var refSpecs = remote.FetchRefSpecs.Select(rs => rs.Specification);
        Commands.Fetch(repo, remote.Name, refSpecs, fetchOptions, "git-sync fetch");

        // Checkout and reset to the remote branch tip
        var remoteBranch = repo.Branches[$"origin/{branch}"];
        if (remoteBranch != null)
        {
            repo.Reset(ResetMode.Hard, remoteBranch.Tip);
        }

        return repo.Head.Tip.Sha;
    }

    /// <summary>
    /// Validates a GitSync repository URL against local-path, disallowed-scheme, and SSRF attacks (B4-R9-C2).
    /// Only remote <c>https://</c> and <c>http://</c> URIs resolving to public routable addresses are permitted.
    /// </summary>
    public static (bool IsValid, string? Error) ValidateRepositoryUrl(string? repoUrl, bool allowLocalForTests = false)
    {
        if (string.IsNullOrWhiteSpace(repoUrl))
            return (false, "Repository URL is required.");

        var trimmed = repoUrl.Trim();
        if (allowLocalForTests)
            return (true, null);

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return (false, "Repository URL must be a valid absolute https:// or http:// URL.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Repository URL must use https:// or http://.");
        }

        var host = uri.DnsSafeHost?.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host))
            return (false, "Repository URL must specify a valid host.");

        if (IsBlockedHostname(host))
            return (false, "Repository URL host is not permitted.");

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
                return (false, "Repository URL cannot target loopback, private, link-local, or metadata IP addresses.");
            return (true, null);
        }

        try
        {
            var resolved = Dns.GetHostAddresses(host);
            foreach (var addr in resolved)
            {
                if (IsBlockedIpAddress(addr))
                    return (false, "Repository URL resolved to a disallowed loopback, private, link-local, or metadata IP address.");
            }
        }
        catch (SocketException)
        {
            // Defer unresolvable hostnames to the outbound clone/fetch step (matches PlatformUrlValidator).
        }

        return (true, null);
    }

    private static bool IsBlockedHostname(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("localhost.localdomain", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("ip6-localhost", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("ip6-loopback", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("metadata", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("metadata.goog", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("instance-data", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("instance-data.ec2.internal", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("gateway.docker.internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsBlockedIpAddress(IPAddress addr)
    {
        if (addr.IsIPv4MappedToIPv6)
            addr = addr.MapToIPv4();

        if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any))
            return true;

        var b = addr.GetAddressBytes();
        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            // 0.0.0.0/8 (unspecified / local network)
            if (b[0] == 0) return true;
            // 10.0.0.0/8 (RFC1918)
            if (b[0] == 10) return true;
            // 100.64.0.0/10 (RFC6598 CGNAT + Alibaba IMDS 100.100.100.200)
            if (b[0] == 100 && (b[1] & 0xC0) == 64) return true;
            // 127.0.0.0/8 (loopback)
            if (b[0] == 127) return true;
            // 169.254.0.0/16 (link-local + AWS/Azure/GCP IMDS)
            if (b[0] == 169 && b[1] == 254) return true;
            // 172.16.0.0/12 (RFC1918)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            // 192.0.0.0/24 (IETF protocol assignments)
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;
            // 192.168.0.0/16 (RFC1918)
            if (b[0] == 192 && b[1] == 168) return true;
            // 224.0.0.0/4 multicast, 240.0.0.0/4 reserved, 255.255.255.255 broadcast
            if (b[0] >= 224) return true;
            return false;
        }

        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (b.All(x => x == 0)) return true;
            // Unique local fc00::/7 (includes AWS IPv6 IMDS fd00:ec2::254)
            if ((b[0] & 0xFE) == 0xFC) return true;
            // Link-local fe80::/10
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;
            // Multicast ff00::/8
            if (b[0] == 0xFF) return true;
            // NAT64 well-known prefix 64:ff9b::/96 -> inspect embedded IPv4
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B &&
                b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0 && b[8] == 0 && b[9] == 0 && b[10] == 0 && b[11] == 0)
            {
                return IsBlockedIpAddress(new IPAddress(b[12..16]));
            }
            // 6to4 prefix 2002::/16 -> inspect embedded IPv4
            if (b[0] == 0x20 && b[1] == 0x02)
            {
                return IsBlockedIpAddress(new IPAddress(b[2..6]));
            }
            return false;
        }

        return true;
    }

    private static HashSet<string> CollectGitSymlinkPaths(string repoDir)
    {
        var symlinks = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(Path.Combine(repoDir, ".git")))
            return symlinks;

        using var repo = new Repository(repoDir);
        var tip = repo.Head.Tip;
        if (tip?.Tree == null)
            return symlinks;

        void WalkTree(Tree tree)
        {
            foreach (var entry in tree)
            {
                var normalized = entry.Path.Replace('\\', '/');
                if (entry.Mode == Mode.SymbolicLink)
                {
                    symlinks.Add(normalized);
                }
                else if (entry.TargetType == TreeEntryTargetType.Tree && entry.Target is Tree subTree)
                {
                    WalkTree(subTree);
                }
            }
        }

        WalkTree(tip.Tree);
        return symlinks;
    }

    private static bool IsExcludedByGitSymlink(string relativePath, HashSet<string>? gitSymlinkPaths)
    {
        if (gitSymlinkPaths == null || gitSymlinkPaths.Count == 0)
            return false;
        if (gitSymlinkPaths.Contains(relativePath))
            return true;
        foreach (var sym in gitSymlinkPaths)
        {
            if (relativePath.StartsWith(sym + "/", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string[] ParseFilePatterns(string? filePatterns)
    {
        if (string.IsNullOrWhiteSpace(filePatterns))
            return DefaultFilePatterns;

        try
        {
            var parsed = JsonSerializer.Deserialize<string[]>(filePatterns);
            return parsed is { Length: > 0 } ? parsed : DefaultFilePatterns;
        }
        catch (JsonException)
        {
            // Try comma-separated fallback
            return filePatterns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }

    internal static List<(string RelativePath, string FullPath)> WalkFiles(
        string repoDir, string[] patterns, HashSet<string>? gitSymlinkPaths = null)
    {
        var results = new List<(string, string)>();
        var repoRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoDir));
        if (!Directory.Exists(repoRootFull))
            return results;

        var pendingDirs = new Queue<string>();
        pendingDirs.Enqueue(repoRootFull);

        while (pendingDirs.Count > 0)
        {
            var currentDir = pendingDirs.Dequeue();

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(currentDir); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var subDir in subDirs)
            {
                var dirName = Path.GetFileName(subDir);
                if (string.Equals(dirName, ".git", StringComparison.Ordinal))
                    continue;

                var relDir = Path.GetRelativePath(repoRootFull, subDir).Replace('\\', '/');
                if (IsExcludedByGitSymlink(relDir, gitSymlinkPaths))
                    continue;

                if (IsSymlinkOrReparsePoint(subDir, isDirectory: true))
                    continue;

                pendingDirs.Enqueue(subDir);
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(currentDir); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var fullPath in files)
            {
                var relativePath = Path.GetRelativePath(repoRootFull, fullPath).Replace('\\', '/');
                if (relativePath.StartsWith(".git/", StringComparison.Ordinal) || relativePath == ".git")
                    continue;

                if (IsExcludedByGitSymlink(relativePath, gitSymlinkPaths))
                    continue;

                if (!IsSafeContainedRegularFile(repoRootFull, fullPath))
                    continue;

                if (MatchesAnyPattern(relativePath, patterns))
                {
                    results.Add((relativePath, fullPath));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// B4-R9-C2: Verifies that <paramref name="fullPath"/> is a regular file strictly contained inside
    /// <paramref name="repoDir"/> with zero symlink/reparse-point components along its relative path
    /// and a canonical resolved real path strictly beneath the canonical repository root.
    /// </summary>
    internal static bool IsSafeContainedRegularFile(string repoDir, string fullPath)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var repoRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoDir));
            var candidateFull = Path.GetFullPath(fullPath);
            var rootPrefix = repoRootFull + Path.DirectorySeparatorChar;

            if (!candidateFull.StartsWith(rootPrefix, comparison))
                return false;

            var relative = Path.GetRelativePath(repoRootFull, candidateFull);
            var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
            if (segments.Length == 0)
                return false;

            var current = repoRootFull;
            for (var i = 0; i < segments.Length; i++)
            {
                var seg = segments[i];
                if (string.IsNullOrEmpty(seg) || seg == "." || seg == ".." || seg == ".git")
                    return false;

                current = Path.Combine(current, seg);
                var isFinal = i == segments.Length - 1;
                if (isFinal)
                {
                    if (!File.Exists(current) || IsSymlinkOrReparsePoint(current, isDirectory: false))
                        return false;
                }
                else
                {
                    if (!Directory.Exists(current) || IsSymlinkOrReparsePoint(current, isDirectory: true))
                        return false;
                }
            }

            // Canonical real-path containment verification
            var canonicalRoot = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(repoRootFull));
            var canonicalCandidate = ResolveCanonicalPath(candidateFull);
            var canonicalPrefix = canonicalRoot + Path.DirectorySeparatorChar;
            return canonicalCandidate.StartsWith(canonicalPrefix, comparison);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSymlinkOrReparsePoint(string path, bool isDirectory)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
                return true;

            if (isDirectory)
            {
                if (new DirectoryInfo(path).LinkTarget != null)
                    return true;
                if (Directory.ResolveLinkTarget(path, returnFinalTarget: true) != null)
                    return true;
            }
            else
            {
                if (new FileInfo(path).LinkTarget != null)
                    return true;
                if (File.ResolveLinkTarget(path, returnFinalTarget: true) != null)
                    return true;
            }

            return false;
        }
        catch (IOException)
        {
            return true; // fail-closed
        }
        catch (UnauthorizedAccessException)
        {
            return true; // fail-closed
        }
    }

    private static string ResolveCanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? string.Empty;
        var rest = full[root.Length..];
        var parts = rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var isLast = i == parts.Length - 1;
            var target = isLast && File.Exists(current)
                ? File.ResolveLinkTarget(current, returnFinalTarget: true)
                : Directory.ResolveLinkTarget(current, returnFinalTarget: true);
            if (target != null)
            {
                current = Path.GetFullPath(target.FullName);
            }
        }

        return Path.GetFullPath(current);
    }

    internal static bool MatchesAnyPattern(string relativePath, string[] patterns)
    {
        foreach (var pattern in patterns)
        {
            if (MatchGlob(relativePath, pattern))
                return true;
        }
        return false;
    }

    internal static bool MatchGlob(string path, string pattern)
    {
        // Handle ** prefix (match any directory depth)
        if (pattern.StartsWith("**/"))
        {
            var suffix = pattern[3..]; // e.g. "*.md"
            var fileName = Path.GetFileName(path);
            return MatchSimpleGlob(fileName, suffix) || MatchSimpleGlob(path, pattern);
        }

        return MatchSimpleGlob(path, pattern);
    }

    private static bool MatchSimpleGlob(string input, string pattern)
    {
        // Simple glob: only supports * and **/ prefix
        // For **/*.ext patterns, match against filename
        if (pattern.StartsWith("**/"))
        {
            var ext = pattern[3..]; // e.g. "*.md"
            return MatchSimpleGlob(input, ext);
        }

        if (pattern.StartsWith("*."))
        {
            var extension = pattern[1..]; // e.g. ".md"
            return input.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(input, pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeSha256(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string DeriveTitleFromPath(string relativePath)
    {
        var fileName = Path.GetFileNameWithoutExtension(relativePath);
        // Convert kebab-case/snake_case to readable title
        return fileName
            .Replace('-', ' ')
            .Replace('_', ' ')
            .Trim();
    }
}

// DTOs for git sync endpoints

public class GitSyncStatusDto
{
    public Guid Id { get; set; }
    public Guid VaultId { get; set; }
    public string RepositoryUrl { get; set; } = string.Empty;
    public string Branch { get; set; } = "main";
    public string? LastSyncCommitSha { get; set; }
    public DateTime? LastSyncAt { get; set; }
    public string Status { get; set; } = "NotSynced";
    public string? FilePatterns { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool TrackCommitHistory { get; set; }
    public int? CommitHistoryDepth { get; set; }
}

public class GitSyncHistoryDto
{
    public DateTime Timestamp { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? Details { get; set; }
}

public class ConfigureGitSyncRequest
{
    public string Url { get; set; } = string.Empty;
    public string Branch { get; set; } = "main";
    public string? Pat { get; set; }
    public string? FilePatterns { get; set; }

    /// <summary>
    /// When true, initial sync backfills commit history into AI-elaborated knowledge items.
    /// Nullable on the wire for backwards compatibility.
    /// </summary>
    public bool? TrackCommitHistory { get; set; }

    /// <summary>
    /// Number of historical commits to backfill on first enable. Range [1, 2000].
    /// Nullable: when null, the service uses its own default.
    /// </summary>
    public int? CommitHistoryDepth { get; set; }
}
