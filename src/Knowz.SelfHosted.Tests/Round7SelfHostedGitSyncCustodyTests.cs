using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Application.Services.GitCommitHistory;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using LibGit2Sharp;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Round 7 Boundary 4 remediation tests for Self-Hosted GitSync, GitCommitHistory, and PortableProcessingPolicy:
/// - B4-R7-03: PortableProcessingPolicy.CanProcessAsync checks ProtectedVaultIds
/// - B4-R7-03: GitSyncEndpoints enforces tenant IsActive, sandboxVaultId, vault write access, and protected-vault 409 Conflict
/// - B4-R7-03: GitSyncService &amp; GitCommitHistoryService enforce tenant IsActive, IsProtectedVaultAsync,
///             OrdinaryWriteCustody, and ShSealedKnowledge / PortableRecoveryState / encrypted exclusions
/// </summary>
public sealed class Round7SelfHostedGitSyncCustodyTests : IDisposable
{
    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceKeyHeader = "X-Service-Key";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r7_gitsync_{Guid.NewGuid():N}");
    private readonly string _serviceMarker = $"sh_svc_{Guid.NewGuid():N}";
    private readonly string _adminCred = $"ksh_admin_{Guid.NewGuid():N}";
    private readonly string _restrictedReadOnlyAdminCred = $"ksh_ro_admin_{Guid.NewGuid():N}";
    private readonly string _inactiveTenantAdminCred = $"ksh_inactive_{Guid.NewGuid():N}";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _inactiveTenantId = Guid.NewGuid();
    private readonly Guid _adminUserId = Guid.NewGuid();
    private readonly Guid _restrictedReadOnlyAdminUserId = Guid.NewGuid();
    private readonly Guid _inactiveTenantAdminUserId = Guid.NewGuid();

    private readonly Guid _vaultAId = Guid.NewGuid();
    private readonly Guid _vaultBId = Guid.NewGuid();
    private readonly Guid _protectedVaultId = Guid.NewGuid();
    private readonly Guid _protectedRepoId = Guid.NewGuid();
    private readonly Guid _ordinaryRepoBId = Guid.NewGuid();
    private readonly Guid _inactiveTenantVaultId = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;
    private readonly WebApplicationFactory<Program> _factory;

    public Round7SelfHostedGitSyncCustodyTests()
    {
        Directory.CreateDirectory(_directory);
        var dbName = $"sh_r7_gitsync_{Guid.NewGuid():N}";
        _dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        var legacyCred = $"legacy_sh_{Guid.NewGuid():N}";
        var jwtMarker = $"synthetic-jwt-marker-{Guid.NewGuid():N}";

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fixture;");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("SelfHosted:ApiKey", legacyCred);
            builder.UseSetting("SelfHosted:JwtSecret", jwtMarker);
            builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
            builder.UseSetting("Storage:Local:RootPath", _directory);
            builder.UseSetting("MCP:ServiceKey", _serviceMarker);

            builder.ConfigureServices(services =>
            {
                var bgEnrich = services.SingleOrDefault(d => d.ImplementationType == typeof(EnrichmentBackgroundService));
                if (bgEnrich != null) services.Remove(bgEnrich);
                var bgGit = services.SingleOrDefault(d => d.ImplementationType == typeof(GitSyncBackgroundService));
                if (bgGit != null) services.Remove(bgGit);

                services.RemoveAll<DbContextOptions<SelfHostedDbContext>>();
                services.RemoveAll<DbContextOptions>();
                services.RemoveAll<SelfHostedDbContext>();
                services.RemoveAll<IDbContextFactory<SelfHostedDbContext>>();
                services.AddSingleton(_dbOptions);
                services.AddScoped(sp => new SelfHostedDbContext(
                    sp.GetRequiredService<DbContextOptions<SelfHostedDbContext>>(),
                    sp.GetRequiredService<ITenantProvider>(),
                    sp.GetService<IPortableActorProvider>()));
                services.AddScoped<IDbContextFactory<SelfHostedDbContext>, ContextFactory>();
            });
        });

        SeedHttpFixture();
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_directory))
        {
            try { Directory.Delete(_directory, recursive: true); } catch { /* best effort temp cleanup */ }
        }
    }

    private void SeedHttpFixture()
    {
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(_tenantId);
        using var db = new SelfHostedDbContext(_dbOptions, tp, new TestActor(_adminUserId));

        db.Tenants.AddRange(
            new Tenant { Id = _tenantId, Name = "R7 Active", Slug = "r7-active", IsActive = true },
            new Tenant { Id = _inactiveTenantId, Name = "R7 Inactive", Slug = "r7-inactive", IsActive = false });

        db.Users.AddRange(
            new User { Id = _adminUserId, TenantId = _tenantId, Username = "admin-r7", ApiKey = _adminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _restrictedReadOnlyAdminUserId, TenantId = _tenantId, Username = "ro-admin-r7", ApiKey = _restrictedReadOnlyAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _inactiveTenantAdminUserId, TenantId = _inactiveTenantId, Username = "inactive-admin-r7", ApiKey = _inactiveTenantAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true });

        db.UserPermissions.AddRange(
            new UserPermissions { UserId = _adminUserId, TenantId = _tenantId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { UserId = _restrictedReadOnlyAdminUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _inactiveTenantAdminUserId, TenantId = _inactiveTenantId, HasAllVaultsAccess = true, CanCreateVaults = true });

        db.UserVaultAccess.Add(new UserVaultAccess
        {
            TenantId = _tenantId,
            UserId = _restrictedReadOnlyAdminUserId,
            VaultId = _vaultAId,
            CanRead = true,
            CanWrite = false,
            CanDelete = false
        });

        db.Vaults.AddRange(
            new Vault { Id = _vaultAId, TenantId = _tenantId, Name = "Vault A", IsDefault = true },
            new Vault { Id = _vaultBId, TenantId = _tenantId, Name = "Vault B" },
            new Vault { Id = _protectedVaultId, TenantId = _tenantId, Name = "Protected Vault" },
            new Vault { Id = _inactiveTenantVaultId, TenantId = _inactiveTenantId, Name = "Inactive Vault" });

        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            DestinationVaultId = _protectedVaultId,
            PortableCryptoContextId = Guid.NewGuid(),
            IsPrimaryWriteContext = true
        });

        // Pre-existing git-sync configs to test trigger/relink/sandbox/inactive rejection
        db.GitRepositories.AddRange(
            new GitRepository
            {
                Id = _protectedRepoId,
                TenantId = _tenantId,
                VaultId = _protectedVaultId,
                RepositoryUrl = "https://git.example.com/org/protected.git",
                Branch = "main",
                Status = "Synced",
                TrackCommitHistory = true
            },
            new GitRepository
            {
                Id = _ordinaryRepoBId,
                TenantId = _tenantId,
                VaultId = _vaultBId,
                RepositoryUrl = "https://git.example.com/org/vaultb.git",
                Branch = "main",
                Status = "Synced",
                TrackCommitHistory = true
            });

        db.SaveChanges();
    }

    private HttpClient CreateClient(string apiKey, Guid? sandboxVaultId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        if (sandboxVaultId.HasValue)
        {
            client.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceMarker);
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
        }
        return client;
    }

    // ==================== 1. PortableProcessingPolicy.CanProcessAsync ====================

    [Fact]
    public async Task B4_R7_03_PortableProcessingPolicy_CanProcessAsync_ReturnsFalseForProtectedVaultItems()
    {
        var tenantId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"r7_policy_{Guid.NewGuid():N}")
            .Options;
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        var ordinaryVaultId = Guid.NewGuid();
        var cryptoVaultId = Guid.NewGuid();
        var sealedSiblingVaultId = Guid.NewGuid();
        var sealedFileVaultId = Guid.NewGuid();
        var recoveringSiblingVaultId = Guid.NewGuid();

        var ordinaryItemId = Guid.NewGuid();
        var itemInCryptoVaultId = Guid.NewGuid();
        var itemInSealedSiblingVaultId = Guid.NewGuid();
        var sealedSiblingId = Guid.NewGuid();
        var itemInSealedFileVaultId = Guid.NewGuid();
        var itemInRecoveringVaultId = Guid.NewGuid();
        var recoveringSiblingId = Guid.NewGuid();
        var encFieldsItemId = Guid.NewGuid();
        var bodyKeyRefItemId = Guid.NewGuid();

        await using (var db = new SelfHostedDbContext(options, tp, new TestActor(Guid.NewGuid())))
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Policy Tenant", Slug = "policy-t", IsActive = true });
            db.Vaults.AddRange(
                new Vault { Id = ordinaryVaultId, TenantId = tenantId, Name = "Ordinary" },
                new Vault { Id = cryptoVaultId, TenantId = tenantId, Name = "CryptoVault" },
                new Vault { Id = sealedSiblingVaultId, TenantId = tenantId, Name = "SealedSiblingVault" },
                new Vault { Id = sealedFileVaultId, TenantId = tenantId, Name = "SealedFileVault" },
                new Vault { Id = recoveringSiblingVaultId, TenantId = tenantId, Name = "RecoveringVault" });

            db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                DestinationVaultId = cryptoVaultId,
                PortableCryptoContextId = Guid.NewGuid(),
                IsPrimaryWriteContext = true
            });

            db.ShSealedFiles.Add(new ShSealedFile
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                VaultId = sealedFileVaultId,
                OriginalFileId = Guid.NewGuid(),
                CryptoBindingId = sealedFileVaultId
            });

            using (db.BeginInactiveRecoveryImport())
            {
                db.KnowledgeItems.AddRange(
                    new Knowledge { Id = ordinaryItemId, TenantId = tenantId, Title = "Plain", Content = "Plain content" },
                    new Knowledge { Id = itemInCryptoVaultId, TenantId = tenantId, Title = "InCrypto", Content = "Secret" },
                    new Knowledge { Id = itemInSealedSiblingVaultId, TenantId = tenantId, Title = "InSealedVault", Content = "Secret" },
                    new Knowledge { Id = sealedSiblingId, TenantId = tenantId, Title = "SealedSibling", Content = "Cipher" },
                    new Knowledge { Id = itemInSealedFileVaultId, TenantId = tenantId, Title = "InSealedFileVault", Content = "Secret" },
                    new Knowledge { Id = itemInRecoveringVaultId, TenantId = tenantId, Title = "InRecoveringVault", Content = "Secret" },
                    new Knowledge { Id = recoveringSiblingId, TenantId = tenantId, Title = "RecoveringSibling", Content = "Suspended", PortableRecoveryState = "suspended-release" },
                    new Knowledge { Id = encFieldsItemId, TenantId = tenantId, Title = "EncFields", Content = "Cipher", EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}" },
                    new Knowledge { Id = bodyKeyRefItemId, TenantId = tenantId, Title = "BodyKeyRef", Content = "Cipher" });

                db.KnowledgeVaults.AddRange(
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = ordinaryItemId, VaultId = ordinaryVaultId, IsPrimary = true },
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = itemInCryptoVaultId, VaultId = cryptoVaultId, IsPrimary = true },
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = itemInSealedSiblingVaultId, VaultId = sealedSiblingVaultId, IsPrimary = true },
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = sealedSiblingId, VaultId = sealedSiblingVaultId, IsPrimary = true },
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = itemInSealedFileVaultId, VaultId = sealedFileVaultId, IsPrimary = true },
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = itemInRecoveringVaultId, VaultId = recoveringSiblingVaultId, IsPrimary = true },
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = recoveringSiblingId, VaultId = recoveringSiblingVaultId, IsPrimary = true },
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = encFieldsItemId, VaultId = ordinaryVaultId, IsPrimary = true },
                    new KnowledgeVault { TenantId = tenantId, KnowledgeId = bodyKeyRefItemId, VaultId = ordinaryVaultId, IsPrimary = true });

                db.ShSealedKnowledge.Add(new ShSealedKnowledge
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    KnowledgeId = sealedSiblingId,
                    OriginalItemId = sealedSiblingId,
                    Ciphertext = "sealed-cipher"
                });

                db.ShPayloadKeyReferences.Add(new ShPayloadKeyReference
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    OwnerKind = "knowledge",
                    OwnerId = bodyKeyRefItemId,
                    Role = "body",
                    ContextId = Guid.NewGuid()
                });

                await db.SaveChangesAsync();
            }

            Assert.False(await PortableProcessingPolicy.CanProcessAsync(db, itemInCryptoVaultId, tenantId, CancellationToken.None));
            Assert.False(await PortableProcessingPolicy.CanProcessAsync(db, itemInSealedSiblingVaultId, tenantId, CancellationToken.None));
            Assert.False(await PortableProcessingPolicy.CanProcessAsync(db, itemInSealedFileVaultId, tenantId, CancellationToken.None));
            Assert.False(await PortableProcessingPolicy.CanProcessAsync(db, itemInRecoveringVaultId, tenantId, CancellationToken.None));
            Assert.False(await PortableProcessingPolicy.CanProcessAsync(db, encFieldsItemId, tenantId, CancellationToken.None));
            Assert.False(await PortableProcessingPolicy.CanProcessAsync(db, bodyKeyRefItemId, tenantId, CancellationToken.None));

            // Positive control
            Assert.True(await PortableProcessingPolicy.CanProcessAsync(db, ordinaryItemId, tenantId, CancellationToken.None));
        }
    }

    // ==================== 2. GitSyncEndpoints HTTP Security Gates ====================

    [Fact]
    public async Task B4_R7_03_GitSyncEndpoints_RejectProtectedVault409_SandboxEscape403_ReadOnlyAdmin403_AndInactiveTenant403()
    {
        var configureBody = new ConfigureGitSyncRequest
        {
            Url = "https://git.example.com/org/repo.git",
            Branch = "main"
        };

        // 1. Protected vault -> 409 Conflict on configure, trigger, and commit relink
        using (var adminClient = CreateClient(_adminCred))
        {
            var cfgResp = await adminClient.PostAsJsonAsync($"/api/v1/vaults/{_protectedVaultId}/git-sync", configureBody);
            Assert.Equal(HttpStatusCode.Conflict, cfgResp.StatusCode);

            var trigResp = await adminClient.PostAsync($"/api/v1/vaults/{_protectedVaultId}/git-sync/trigger", null);
            Assert.Equal(HttpStatusCode.Conflict, trigResp.StatusCode);

            var relinkResp = await adminClient.PostAsync($"/api/v1/vaults/{_protectedVaultId}/git-sync/repositories/{_protectedRepoId}/commits/relink", null);
            Assert.Equal(HttpStatusCode.Conflict, relinkResp.StatusCode);
        }

        // 2. Sandboxed Admin (pinned to Vault A) targeting Vault B -> 403 Forbidden across all git-sync routes
        using (var sandboxClient = CreateClient(_adminCred, sandboxVaultId: _vaultAId))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxClient.PostAsJsonAsync($"/api/v1/vaults/{_vaultBId}/git-sync", configureBody)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxClient.GetAsync($"/api/v1/vaults/{_vaultBId}/git-sync")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxClient.PostAsync($"/api/v1/vaults/{_vaultBId}/git-sync/trigger", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxClient.GetAsync($"/api/v1/vaults/{_vaultBId}/git-sync/history")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxClient.DeleteAsync($"/api/v1/vaults/{_vaultBId}/git-sync")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sandboxClient.PostAsync($"/api/v1/vaults/{_vaultBId}/git-sync/repositories/{_ordinaryRepoBId}/commits/relink", null)).StatusCode);
        }

        // 3. Restricted Admin with Read-Only on Vault A -> 403 Forbidden on write endpoints
        using (var roAdminClient = CreateClient(_restrictedReadOnlyAdminCred))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await roAdminClient.PostAsJsonAsync($"/api/v1/vaults/{_vaultAId}/git-sync", configureBody)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roAdminClient.PostAsync($"/api/v1/vaults/{_vaultAId}/git-sync/trigger", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await roAdminClient.DeleteAsync($"/api/v1/vaults/{_vaultAId}/git-sync")).StatusCode);
        }

        // 4. Inactive tenant -> 403 Forbidden
        using (var inactiveClient = CreateClient(_inactiveTenantAdminCred))
        {
            var resp = await inactiveClient.PostAsJsonAsync($"/api/v1/vaults/{_inactiveTenantVaultId}/git-sync", configureBody);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 5. Positive control: Active unrestricted Admin can configure & trigger on ordinary Vault A
        using (var okClient = CreateClient(_adminCred))
        {
            var cfgOk = await okClient.PostAsJsonAsync($"/api/v1/vaults/{_vaultAId}/git-sync", configureBody);
            Assert.Equal(HttpStatusCode.OK, cfgOk.StatusCode);

            var trigOk = await okClient.PostAsync($"/api/v1/vaults/{_vaultAId}/git-sync/trigger", null);
            Assert.Equal(HttpStatusCode.OK, trigOk.StatusCode);
        }
    }

    // ==================== 3. GitSyncService Custody, Protected Vault, Sealed & Recovery Exclusions ====================

    [Fact]
    public async Task B4_R7_03_GitSyncService_BlocksProtectedVaultAndInactiveTenant_AndNeverMutatesOrDeletesSealedOrRecoveryItems()
    {
        var tenantId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"r7_gitsync_svc_{Guid.NewGuid():N}")
            .Options;
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        var enrichment = Substitute.For<IEnrichmentOutboxWriter>();
        var commitHistory = Substitute.For<IGitCommitHistoryService>();
        var channel = Channel.CreateUnbounded<GitSyncWorkItem>();
        var dp = new EphemeralDataProtectionProvider();

        // Create a local temporary git repo with one updated file and one new file (and one deleted file absent)
        var repoPath = Path.Combine(_directory, $"repo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(repoPath);
        Repository.Init(repoPath);
        using (var git = new Repository(repoPath))
        {
            var sig = new Signature("Test", "test@example.com", DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(repoPath, "sealed.md"), "OVERWRITE_ATTEMPT_SEALED");
            File.WriteAllText(Path.Combine(repoPath, "recovering.md"), "OVERWRITE_ATTEMPT_RECOVERING");
            File.WriteAllText(Path.Combine(repoPath, "ordinary.md"), "UPDATED_ORDINARY_CONTENT");
            File.WriteAllText(Path.Combine(repoPath, "added.md"), "NEW_ORDINARY_CONTENT");
            Commands.Stage(git, "*");
            var commit = git.Commit("initial", sig, sig);
            if (!string.Equals(git.Head.FriendlyName, "main", StringComparison.Ordinal))
            {
                var mainBranch = git.CreateBranch("main", commit);
                Commands.Checkout(git, mainBranch);
            }
        }

        var ordinaryVaultId = Guid.NewGuid();
        var protectedVaultId = Guid.NewGuid();
        var sealedModifiedId = Guid.NewGuid();
        var recoveringModifiedId = Guid.NewGuid();
        var sealedRemovedId = Guid.NewGuid();
        var recoveringRemovedId = Guid.NewGuid();
        var ordinaryModifiedId = Guid.NewGuid();
        var ordinaryRemovedId = Guid.NewGuid();

        await using var db = new SelfHostedDbContext(options, tp, new TestActor(Guid.NewGuid()));
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Active", Slug = "active-gs", IsActive = true });
        db.Vaults.AddRange(
            new Vault { Id = ordinaryVaultId, TenantId = tenantId, Name = "Ordinary Vault" },
            new Vault { Id = protectedVaultId, TenantId = tenantId, Name = "Protected Vault" });
        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DestinationVaultId = protectedVaultId,
            PortableCryptoContextId = Guid.NewGuid(),
            IsPrimaryWriteContext = true
        });
        await db.SaveChangesAsync();

        var service = new GitSyncService(
            db, tp, dp, channel, enrichment, commitHistory, NullLogger<GitSyncService>.Instance);

        // 1. ConfigureAsync & TriggerSyncAsync reject protected vault
        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            service.ConfigureAsync(protectedVaultId, repoPath, "main", null, null, ct: CancellationToken.None));

        db.GitRepositories.Add(new GitRepository
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            VaultId = protectedVaultId,
            RepositoryUrl = repoPath,
            Branch = "main",
            Status = "NotSynced"
        });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            service.TriggerSyncAsync(protectedVaultId, CancellationToken.None));

        // 2. ExecuteSyncAsync on protected vault refuses to create plaintext items or enqueue enrichment
        await service.ExecuteSyncAsync(protectedVaultId, CancellationToken.None);
        Assert.Empty(await db.KnowledgeItems.IgnoreQueryFilters()
            .Join(db.KnowledgeVaults.IgnoreQueryFilters().Where(kv => kv.VaultId == protectedVaultId), k => k.Id, kv => kv.KnowledgeId, (k, _) => k)
            .ToListAsync());
        await enrichment.DidNotReceive().EnqueueAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        // 3. Seed an ordinary vault containing sealed & recovering git-sync items (both modified and removed in git)
        using (db.BeginInactiveRecoveryImport())
        {
            db.KnowledgeItems.AddRange(
                new Knowledge { Id = sealedModifiedId, TenantId = tenantId, Title = "SealedMod", Content = "ORIGINAL_SEALED", Source = "git-sync", FilePath = "sealed.md" },
                new Knowledge { Id = recoveringModifiedId, TenantId = tenantId, Title = "RecMod", Content = "ORIGINAL_RECOVERING", Source = "git-sync", FilePath = "recovering.md", PortableRecoveryState = "suspended-release" },
                new Knowledge { Id = sealedRemovedId, TenantId = tenantId, Title = "SealedRem", Content = "ORIGINAL_SEALED_REMOVED", Source = "git-sync", FilePath = "removed-sealed.md" },
                new Knowledge { Id = recoveringRemovedId, TenantId = tenantId, Title = "RecRem", Content = "ORIGINAL_REC_REMOVED", Source = "git-sync", FilePath = "removed-recovering.md", PortableRecoveryState = "suspended-release" },
                new Knowledge { Id = ordinaryModifiedId, TenantId = tenantId, Title = "OrdMod", Content = "OLD_ORDINARY", Source = "git-sync", FilePath = "ordinary.md" },
                new Knowledge { Id = ordinaryRemovedId, TenantId = tenantId, Title = "OrdRem", Content = "OLD_REMOVED", Source = "git-sync", FilePath = "removed-ordinary.md" });

            foreach (var kid in new[] { sealedModifiedId, recoveringModifiedId, sealedRemovedId, recoveringRemovedId, ordinaryModifiedId, ordinaryRemovedId })
            {
                db.KnowledgeVaults.Add(new KnowledgeVault { TenantId = tenantId, KnowledgeId = kid, VaultId = ordinaryVaultId, IsPrimary = true });
            }

            db.ShSealedKnowledge.AddRange(
                new ShSealedKnowledge { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = sealedModifiedId, OriginalItemId = sealedModifiedId, Ciphertext = "c1" },
                new ShSealedKnowledge { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = sealedRemovedId, OriginalItemId = sealedRemovedId, Ciphertext = "c2" });

            db.GitRepositories.Add(new GitRepository
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                VaultId = ordinaryVaultId,
                RepositoryUrl = repoPath,
                Branch = "main",
                Status = "NotSynced"
            });

            await db.SaveChangesAsync();
        }

        // Because ordinaryVaultId now contains sealed/recovering items, IsProtectedVaultAsync makes the whole vault protected!
        await service.ExecuteSyncAsync(ordinaryVaultId, CancellationToken.None);

        var sealedModAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == sealedModifiedId);
        var recModAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == recoveringModifiedId);
        var sealedRemAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == sealedRemovedId);
        var recRemAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == recoveringRemovedId);

        Assert.Equal("ORIGINAL_SEALED", sealedModAfter.Content);
        Assert.Equal("ORIGINAL_RECOVERING", recModAfter.Content);
        Assert.False(sealedRemAfter.IsDeleted);
        Assert.False(recRemAfter.IsDeleted);
        await enrichment.DidNotReceive().EnqueueAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        // 4. Test an ordinary vault (no protected items) with inactive tenant -> refused!
        var cleanVaultId = Guid.NewGuid();
        db.Vaults.Add(new Vault { Id = cleanVaultId, TenantId = tenantId, Name = "Clean Vault" });
        db.GitRepositories.Add(new GitRepository { Id = Guid.NewGuid(), TenantId = tenantId, VaultId = cleanVaultId, RepositoryUrl = repoPath, Branch = "main", Status = "NotSynced" });
        (await db.Tenants.SingleAsync(t => t.Id == tenantId)).IsActive = false;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            service.ConfigureAsync(cleanVaultId, repoPath, "main", null, null, ct: CancellationToken.None));
        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            service.TriggerSyncAsync(cleanVaultId, CancellationToken.None));

        await service.ExecuteSyncAsync(cleanVaultId, CancellationToken.None);
        Assert.Empty(await db.KnowledgeItems.IgnoreQueryFilters()
            .Join(db.KnowledgeVaults.IgnoreQueryFilters().Where(kv => kv.VaultId == cleanVaultId), k => k.Id, kv => kv.KnowledgeId, (k, _) => k)
            .ToListAsync());
    }

    // ==================== 4. GitCommitHistoryService Custody Enforcement ====================

    [Fact]
    public async Task B4_R7_03_GitCommitHistoryService_BlocksProtectedVault_InactiveTenant_AndProtectedParentOrTargets()
    {
        var tenantId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"r7_gitcommit_{Guid.NewGuid():N}")
            .Options;
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        var llm = Substitute.For<ICommitElaborationLlmClient>();
        llm.IsAvailable.Returns(true);
        llm.ElaborateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("Elaborated commit summary");

        var protectedVaultId = Guid.NewGuid();
        var ordinaryVaultId = Guid.NewGuid();
        var protectedRepoId = Guid.NewGuid();
        var ordinaryRepoId = Guid.NewGuid();
        var sealedTargetFileId = Guid.NewGuid();

        await using var db = new SelfHostedDbContext(options, tp, new TestActor(Guid.NewGuid()));
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Commit Tenant", Slug = "commit-t", IsActive = true });
        db.Vaults.AddRange(
            new Vault { Id = protectedVaultId, TenantId = tenantId, Name = "Protected" },
            new Vault { Id = ordinaryVaultId, TenantId = tenantId, Name = "Ordinary" });
        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DestinationVaultId = protectedVaultId,
            PortableCryptoContextId = Guid.NewGuid(),
            IsPrimaryWriteContext = true
        });
        db.GitRepositories.AddRange(
            new GitRepository { Id = protectedRepoId, TenantId = tenantId, VaultId = protectedVaultId, RepositoryUrl = "https://git.example.com/p.git", Branch = "main", TrackCommitHistory = true },
            new GitRepository { Id = ordinaryRepoId, TenantId = tenantId, VaultId = ordinaryVaultId, RepositoryUrl = "https://git.example.com/o.git", Branch = "main", TrackCommitHistory = true });

        // Encrypted file item inside ordinary vault (EncryptedFieldsJson != null) to test ResolveAndLinkChangedFilesAsync exclusion
        db.KnowledgeItems.Add(new Knowledge
        {
            Id = sealedTargetFileId,
            TenantId = tenantId,
            Title = "Encrypted File",
            Content = "cipher",
            FilePath = "src/secret.cs",
            Source = "git-sync",
            EncryptedFieldsJson = "{\"fields\":{\"content\":\"cipher\"}}"
        });
        db.KnowledgeVaults.Add(new KnowledgeVault { TenantId = tenantId, KnowledgeId = sealedTargetFileId, VaultId = ordinaryVaultId, IsPrimary = true });
        await db.SaveChangesAsync();

        var svc = new GitCommitHistoryService(
            db, tp,
            new CommitSecretScanner(),
            new CommitElaborationPromptBuilder(new CommitSecretScanner(), NullLogger<CommitElaborationPromptBuilder>.Instance),
            llm,
            NullLogger<GitCommitHistoryService>.Instance);

        var commit = new CommitDescriptor(
            Sha: "a1b2c3d4",
            ParentShas: Array.Empty<string>(),
            AuthorName: "Alice",
            AuthorEmail: "alice@example.com",
            AuthoredAt: DateTimeOffset.UtcNow,
            CommittedAt: DateTimeOffset.UtcNow,
            Message: "feat: touch file",
            ChangedFiles: new List<CommitChangedFile> { new("src/secret.cs", 1, 0, GitCommitChangeType.Modified) });

        // 1. Protected vault -> throws SealedItemLockedException, zero rows created, zero LLM calls
        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            svc.ProcessCommitsAsync(protectedRepoId, [commit], protectedVaultId, CancellationToken.None));
        await llm.DidNotReceive().ElaborateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain(db.KnowledgeItems.IgnoreQueryFilters(), k => k.Type == KnowledgeType.Commit || k.Type == KnowledgeType.CommitHistory);

        // 2. Ordinary vault with encrypted target file -> commits succeed, but encrypted target file is NOT linked
        var commitId = Guid.NewGuid();
        var (linked, orphans) = await svc.ResolveAndLinkChangedFilesAsync(
            commitId, ["src/secret.cs"], ordinaryVaultId, tenantId, CancellationToken.None);
        Assert.Equal(0, linked);
        Assert.Contains("src/secret.cs", orphans);

        // 3. Inactive tenant -> throws SealedItemLockedException, zero LLM calls
        (await db.Tenants.SingleAsync(t => t.Id == tenantId)).IsActive = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            svc.ProcessCommitsAsync(ordinaryRepoId, [commit], ordinaryVaultId, CancellationToken.None));
        await llm.DidNotReceive().ElaborateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task B4_R7_03_GitSyncService_OrdinaryVault_SkipsFieldEncryptedItemsAndSyncsOrdinaryItems()
    {
        var tenantId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"r7_gitsync_mixed_{Guid.NewGuid():N}")
            .Options;
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        var enrichment = Substitute.For<IEnrichmentOutboxWriter>();
        var commitHistory = Substitute.For<IGitCommitHistoryService>();
        var channel = Channel.CreateUnbounded<GitSyncWorkItem>();
        var dp = new EphemeralDataProtectionProvider();

        var repoPath = Path.Combine(_directory, $"repo_mixed_{Guid.NewGuid():N}");
        Directory.CreateDirectory(repoPath);
        Repository.Init(repoPath);
        using (var git = new Repository(repoPath))
        {
            var sig = new Signature("Test", "test@example.com", DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(repoPath, "enc.md"), "OVERWRITE_ENC_ATTEMPT");
            File.WriteAllText(Path.Combine(repoPath, "plain.md"), "UPDATED_PLAIN_BODY");
            File.WriteAllText(Path.Combine(repoPath, "fresh.md"), "FRESH_PLAIN_BODY");
            Commands.Stage(git, "*");
            var c = git.Commit("init", sig, sig);
            if (!string.Equals(git.Head.FriendlyName, "main", StringComparison.Ordinal))
            {
                var mainBranch = git.CreateBranch("main", c);
                Commands.Checkout(git, mainBranch);
            }
        }

        var vaultId = Guid.NewGuid();
        var encModifiedId = Guid.NewGuid();
        var encRemovedId = Guid.NewGuid();
        var plainModifiedId = Guid.NewGuid();
        var plainRemovedId = Guid.NewGuid();

        await using var db = new SelfHostedDbContext(options, tp, new TestActor(Guid.NewGuid()));
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Mixed", Slug = "mixed-gs", IsActive = true });
        db.Vaults.Add(new Vault { Id = vaultId, TenantId = tenantId, Name = "Ordinary Vault" });
        db.GitRepositories.Add(new GitRepository
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            VaultId = vaultId,
            RepositoryUrl = repoPath,
            Branch = "main",
            Status = "NotSynced"
        });
        db.KnowledgeItems.AddRange(
            new Knowledge { Id = encModifiedId, TenantId = tenantId, Title = "EncMod", Content = "KEEP_ENC_MOD", Source = "git-sync", FilePath = "enc.md", EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}" },
            new Knowledge { Id = encRemovedId, TenantId = tenantId, Title = "EncRem", Content = "KEEP_ENC_REM", Source = "git-sync", FilePath = "removed-enc.md", EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}" },
            new Knowledge { Id = plainModifiedId, TenantId = tenantId, Title = "PlainMod", Content = "OLD_PLAIN", Source = "git-sync", FilePath = "plain.md" },
            new Knowledge { Id = plainRemovedId, TenantId = tenantId, Title = "PlainRem", Content = "OLD_REMOVED", Source = "git-sync", FilePath = "removed-plain.md" });
        foreach (var kid in new[] { encModifiedId, encRemovedId, plainModifiedId, plainRemovedId })
        {
            db.KnowledgeVaults.Add(new KnowledgeVault { TenantId = tenantId, KnowledgeId = kid, VaultId = vaultId, IsPrimary = true });
        }
        await db.SaveChangesAsync();

        var service = new GitSyncService(
            db, tp, dp, channel, enrichment, commitHistory, NullLogger<GitSyncService>.Instance)
        {
            AllowLocalRepositoryUrlsForTests = true
        };

        await service.ExecuteSyncAsync(vaultId, CancellationToken.None);

        var encModAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == encModifiedId);
        var encRemAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == encRemovedId);
        var plainModAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == plainModifiedId);
        var plainRemAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == plainRemovedId);
        var freshItems = await db.KnowledgeItems.IgnoreQueryFilters().Where(k => k.TenantId == tenantId && k.FilePath == "fresh.md").ToListAsync();
        var encPathItems = await db.KnowledgeItems.IgnoreQueryFilters().Where(k => k.TenantId == tenantId && k.FilePath == "enc.md").ToListAsync();

        Assert.Equal("KEEP_ENC_MOD", encModAfter.Content);
        Assert.Single(encPathItems); // no duplicate plaintext shadow created
        Assert.False(encRemAfter.IsDeleted);
        Assert.Equal("UPDATED_PLAIN_BODY", plainModAfter.Content);
        Assert.True(plainRemAfter.IsDeleted);
        Assert.Single(freshItems);
        Assert.Equal("FRESH_PLAIN_BODY", freshItems[0].Content);

        await enrichment.DidNotReceive().EnqueueAsync(encModifiedId, tenantId, Arg.Any<CancellationToken>());
        await enrichment.Received(1).EnqueueAsync(plainModifiedId, tenantId, Arg.Any<CancellationToken>());
        await enrichment.Received(1).EnqueueAsync(freshItems[0].Id, tenantId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task B4_R7_03_GitCommitHistoryService_BlocksProtectedCommitHistoryParent()
    {
        var tenantId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"r7_gitcommit_parent_{Guid.NewGuid():N}")
            .Options;
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        var llm = Substitute.For<ICommitElaborationLlmClient>();
        llm.IsAvailable.Returns(true);

        var vaultId = Guid.NewGuid();
        var repoId = Guid.NewGuid();
        var parentId = Guid.NewGuid();

        await using var db = new SelfHostedDbContext(options, tp, new TestActor(Guid.NewGuid()));
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Parent Tenant", Slug = "parent-t", IsActive = true });
        db.Vaults.Add(new Vault { Id = vaultId, TenantId = tenantId, Name = "Ordinary" });
        var repo = new GitRepository { Id = repoId, TenantId = tenantId, VaultId = vaultId, RepositoryUrl = "https://git.example.com/parent.git", Branch = "main", TrackCommitHistory = true };
        db.GitRepositories.Add(repo);
        db.KnowledgeItems.Add(new Knowledge
        {
            Id = parentId,
            TenantId = tenantId,
            Title = "Encrypted Parent",
            Content = "ORIGINAL_PARENT_CONTENT",
            Source = GitCommitHistoryService.BuildParentSource(repo),
            Type = KnowledgeType.CommitHistory,
            EncryptedFieldsJson = "{\"fields\":{\"content\":\"cipher\"}}"
        });
        db.KnowledgeVaults.Add(new KnowledgeVault { TenantId = tenantId, KnowledgeId = parentId, VaultId = vaultId, IsPrimary = true });
        await db.SaveChangesAsync();

        var svc = new GitCommitHistoryService(
            db, tp,
            new CommitSecretScanner(),
            new CommitElaborationPromptBuilder(new CommitSecretScanner(), NullLogger<CommitElaborationPromptBuilder>.Instance),
            llm,
            NullLogger<GitCommitHistoryService>.Instance);

        var commit = new CommitDescriptor(
            Sha: "deadbeef",
            ParentShas: Array.Empty<string>(),
            AuthorName: "Alice",
            AuthorEmail: "alice@example.com",
            AuthoredAt: DateTimeOffset.UtcNow,
            CommittedAt: DateTimeOffset.UtcNow,
            Message: "feat: should not mutate encrypted parent",
            ChangedFiles: new List<CommitChangedFile> { new("src/A.cs", 1, 0, GitCommitChangeType.Modified) });

        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            svc.ProcessCommitsAsync(repoId, [commit], vaultId, CancellationToken.None));
        var parentAfter = await db.KnowledgeItems.IgnoreQueryFilters().SingleAsync(k => k.Id == parentId);
        Assert.Equal("ORIGINAL_PARENT_CONTENT", parentAfter.Content);
        await llm.DidNotReceive().ElaborateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private sealed class TestActor(Guid id) : IPortableActorProvider
    {
        public Guid? ActorId => id;
    }

    private sealed class ContextFactory(
        DbContextOptions<SelfHostedDbContext> options,
        ITenantProvider tenant,
        IPortableActorProvider? actor = null) : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenant, actor);
    }
}
