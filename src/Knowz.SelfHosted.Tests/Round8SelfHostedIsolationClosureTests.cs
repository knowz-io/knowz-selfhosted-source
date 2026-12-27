using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.Core.Models;
using Knowz.Core.Portability;
using Knowz.Core.Schema;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Application.Services.GitCommitHistory;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Round 8 isolation hardening closure tests covering all 8 Self-Hosted findings:
/// - B1-R8-H1: Cross-tenant GitSync GET/history/DELETE authorization &amp; service tenant filter
/// - B1-R8-H2: SyncEndpoints legacy VaultSyncLinks fallback tenant scoping &amp; PlatformConnectionMigrationService column clearing
/// - B4-R7-03: CommitRelinkService &amp; GitCommitHistoryService.LoadOrCreateParentAsync vault/custody isolation
/// - B4-R8-01: POST /api/v1/sync/vaults/{vaultId}/import &amp; VaultSyncOrchestrator cross-vault/sealed overwrite, tombstones, comments, commit links
/// - B4-R8-02: GET /api/v1/vaults/{vaultId}/knowledge/{knowledgeId}/commit-history custody, active tenant, sandbox, and vault-scoped filtering
/// - B4-R8-03: SearchFacade, LocalTextSearchService, DatabaseSearchService, LocalVectorSearchService ProtectedVaultIds exclusion
/// - B4-R8-04: POST /api/admin/files/reprocess active tenant, sandbox/vault scope, custody filtering, and enrichment eligibility
/// - B4-R8-05: CloudShareEndpoints shortCode ownership binding, active tenant, sandbox, protected-vault/key-ref rejection, .All multi-vault &amp; unvaulted write ACL
/// </summary>
public sealed class Round8SelfHostedIsolationClosureTests : IDisposable
{
    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceKeyHeader = "X-Service-Key";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r8_{Guid.NewGuid():N}");
    private readonly string _serviceMarker = $"sh_svc_{Guid.NewGuid():N}";
    private readonly string _tenantAAdminCred = $"ksh_r8_ta_adm_{Guid.NewGuid():N}";
    private readonly string _tenantARestrictedAdminCred = $"ksh_r8_ta_radm_{Guid.NewGuid():N}";
    private readonly string _tenantARestrictedWriterCred = $"ksh_r8_ta_rw_{Guid.NewGuid():N}";
    private readonly string _tenantARestrictedNoDeleteCred = $"ksh_r8_ta_nd_{Guid.NewGuid():N}";
    private readonly string _tenantBAdminCred = $"ksh_r8_tb_adm_{Guid.NewGuid():N}";
    private readonly string _inactiveAdminCred = $"ksh_r8_in_adm_{Guid.NewGuid():N}";

    private readonly Guid _tenantAId = Guid.NewGuid();
    private readonly Guid _tenantBId = Guid.NewGuid();
    private readonly Guid _inactiveTenantId = Guid.NewGuid();

    private readonly Guid _tenantAAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantARestrictedAdminUserId = Guid.NewGuid();
    private readonly Guid _tenantARestrictedWriterUserId = Guid.NewGuid();
    private readonly Guid _tenantARestrictedNoDeleteUserId = Guid.NewGuid();
    private readonly Guid _tenantBAdminUserId = Guid.NewGuid();
    private readonly Guid _inactiveAdminUserId = Guid.NewGuid();

    private readonly Guid _vaultAId = Guid.NewGuid();
    private readonly Guid _vaultBId = Guid.NewGuid();
    private readonly Guid _protectedVaultId = Guid.NewGuid();
    private readonly Guid _tenantBVaultId = Guid.NewGuid();
    private readonly Guid _inactiveVaultId = Guid.NewGuid();

    private readonly Guid _tenantBRepoId = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly IPlatformSyncClient _mockPlatformSyncClient = Substitute.For<IPlatformSyncClient>();
    private readonly IFileContentExtractor _mockExtractor = Substitute.For<IFileContentExtractor>();
    private readonly IEnrichmentOutboxWriter _mockEnrichmentWriter = Substitute.For<IEnrichmentOutboxWriter>();
    private readonly RecordingRelayHandler _relayHandler = new();

    public Round8SelfHostedIsolationClosureTests()
    {
        Directory.CreateDirectory(_directory);
        var dbName = $"sh_r8_iso_{Guid.NewGuid():N}";
        _dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var legacyCred = $"legacy_sh_{Guid.NewGuid():N}";
        var jwtMarker = $"synthetic-jwt-marker-{Guid.NewGuid():N}";

        _mockExtractor.CanExtract(Arg.Any<string?>()).Returns(true);
        _mockExtractor.ExtractAsync(Arg.Any<FileRecord>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(new FileExtractionResult(true, "extracted-ordinary-text"));

        _mockPlatformSyncClient.ListPlatformVaultsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformVaultListDto([new PlatformVaultDto(Guid.NewGuid(), "Leaked Platform Vault", null, 1, DateTime.UtcNow)], 1));
        _mockPlatformSyncClient.ListPlatformKnowledgeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformKnowledgeListDto([], 1, 50, 0));
        _mockPlatformSyncClient.GetPlatformKnowledgeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new PlatformKnowledgeDetailDto(Guid.NewGuid(), "Leaked Item", "Leaked", null, null, DateTime.UtcNow, null));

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
                var bgMigration = services.SingleOrDefault(d => d.ImplementationType == typeof(PlatformConnectionMigrationService));
                if (bgMigration != null) services.Remove(bgMigration);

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

                services.RemoveAll<IPlatformSyncClient>();
                services.AddSingleton(_mockPlatformSyncClient);

                services.RemoveAll<IFileContentExtractor>();
                services.AddSingleton(_mockExtractor);

                services.RemoveAll<IEnrichmentOutboxWriter>();
                services.AddSingleton(_mockEnrichmentWriter);

                services.Configure<HttpClientFactoryOptions>("KnowzPlatformSync", options =>
                {
                    options.HttpMessageHandlerBuilderActions.Clear();
                    options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _relayHandler);
                });
            });
        });

        SeedBaseFixture();
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_directory))
        {
            try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
        }
    }

    private SelfHostedDbContext CreateDb(Guid tenantId, Guid? actorId = null)
    {
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);
        return new SelfHostedDbContext(_dbOptions, tp, actorId.HasValue ? new TestActor(actorId.Value) : null);
    }

    private void SeedBaseFixture()
    {
        using var db = CreateDb(_tenantAId, _tenantAAdminUserId);

        db.Tenants.AddRange(
            new Tenant { Id = _tenantAId, Name = "Tenant A", Slug = "r8-tenant-a", IsActive = true },
            new Tenant { Id = _tenantBId, Name = "Tenant B", Slug = "r8-tenant-b", IsActive = true },
            new Tenant { Id = _inactiveTenantId, Name = "Inactive Tenant", Slug = "r8-inactive", IsActive = false });

        db.Users.AddRange(
            new User { Id = _tenantAAdminUserId, TenantId = _tenantAId, Username = "ta-admin", ApiKey = _tenantAAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _tenantARestrictedAdminUserId, TenantId = _tenantAId, Username = "ta-radmin", ApiKey = _tenantARestrictedAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _tenantARestrictedWriterUserId, TenantId = _tenantAId, Username = "ta-writer", ApiKey = _tenantARestrictedWriterCred, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _tenantARestrictedNoDeleteUserId, TenantId = _tenantAId, Username = "ta-nodelete", ApiKey = _tenantARestrictedNoDeleteCred, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _tenantBAdminUserId, TenantId = _tenantBId, Username = "tb-admin", ApiKey = _tenantBAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _inactiveAdminUserId, TenantId = _inactiveTenantId, Username = "in-admin", ApiKey = _inactiveAdminCred, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true });

        db.UserTenantMemberships.AddRange(
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantAAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantARestrictedAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantARestrictedWriterUserId, Role = UserRole.User, IsActive = true },
            new UserTenantMembership { TenantId = _tenantAId, UserId = _tenantARestrictedNoDeleteUserId, Role = UserRole.User, IsActive = true },
            new UserTenantMembership { TenantId = _tenantBId, UserId = _tenantBAdminUserId, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { TenantId = _inactiveTenantId, UserId = _inactiveAdminUserId, Role = UserRole.Admin, IsActive = true });

        db.UserPermissions.AddRange(
            new UserPermissions { UserId = _tenantAAdminUserId, TenantId = _tenantAId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { UserId = _tenantARestrictedAdminUserId, TenantId = _tenantAId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _tenantARestrictedWriterUserId, TenantId = _tenantAId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _tenantARestrictedNoDeleteUserId, TenantId = _tenantAId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _tenantBAdminUserId, TenantId = _tenantBId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { UserId = _inactiveAdminUserId, TenantId = _inactiveTenantId, HasAllVaultsAccess = true, CanCreateVaults = true });

        db.UserVaultAccess.AddRange(
            new UserVaultAccess { TenantId = _tenantAId, UserId = _tenantARestrictedAdminUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanDelete = true },
            new UserVaultAccess { TenantId = _tenantAId, UserId = _tenantARestrictedWriterUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanDelete = true },
            new UserVaultAccess { TenantId = _tenantAId, UserId = _tenantARestrictedNoDeleteUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanDelete = false });

        db.Vaults.AddRange(
            new Vault { Id = _vaultAId, TenantId = _tenantAId, Name = "Vault A", IsDefault = true },
            new Vault { Id = _vaultBId, TenantId = _tenantAId, Name = "Vault B" },
            new Vault { Id = _protectedVaultId, TenantId = _tenantAId, Name = "Protected Vault" },
            new Vault { Id = _tenantBVaultId, TenantId = _tenantBId, Name = "Tenant B Vault", IsDefault = true },
            new Vault { Id = _inactiveVaultId, TenantId = _inactiveTenantId, Name = "Inactive Vault", IsDefault = true });

        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantAId,
            DestinationVaultId = _protectedVaultId,
            PortableCryptoContextId = Guid.NewGuid(),
            IsPrimaryWriteContext = true
        });

        db.GitRepositories.Add(new GitRepository
        {
            Id = _tenantBRepoId,
            TenantId = _tenantBId,
            VaultId = _tenantBVaultId,
            RepositoryUrl = "https://git.tenant-b.example/private/repo.git",
            Branch = "main",
            Status = "Synced",
            TrackCommitHistory = true
        });

        db.SaveChanges();
    }

    private HttpClient CreateClient(string cred, Guid? sandboxVaultId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", cred);
        if (sandboxVaultId.HasValue)
        {
            client.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceMarker);
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
        }
        return client;
    }

    // =========================================================================
    // Finding 1 (B1-R8-H1): Cross-Tenant GitSync Endpoints & Service Isolation
    // =========================================================================

    [Fact]
    public async Task B1_R8_H1_GitSync_CrossTenant_GetStatus_History_And_Delete_Blocked_AtHttpAndServiceLayers()
    {
        using var adminA = CreateClient(_tenantAAdminCred);

        // Tenant A unrestricted Admin targeting Tenant B's vaultId MUST NOT read or delete Tenant B's GitRepository.
        var getResp = await adminA.GetAsync($"/api/v1/vaults/{_tenantBVaultId}/git-sync");
        Assert.True(getResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
            $"Expected 404/403 for cross-tenant GET git-sync, got {getResp.StatusCode}");

        var histResp = await adminA.GetAsync($"/api/v1/vaults/{_tenantBVaultId}/git-sync/history");
        Assert.True(histResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
            $"Expected 404/403 for cross-tenant GET git-sync/history, got {histResp.StatusCode}");

        var delResp = await adminA.DeleteAsync($"/api/v1/vaults/{_tenantBVaultId}/git-sync");
        Assert.True(delResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
            $"Expected 404/403 for cross-tenant DELETE git-sync, got {delResp.StatusCode}");

        // Direct service-layer defense-in-depth (Tenant A ITenantProvider passing Tenant B's vaultId)
        using (var dbA = CreateDb(_tenantAId, _tenantAAdminUserId))
        {
            var tpA = Substitute.For<ITenantProvider>();
            tpA.TenantId.Returns(_tenantAId);
            var svc = new GitSyncService(
                dbA,
                tpA,
                new EphemeralDataProtectionProvider(),
                Channel.CreateUnbounded<GitSyncWorkItem>(),
                Substitute.For<IEnrichmentOutboxWriter>(),
                Substitute.For<IGitCommitHistoryService>(),
                NullLogger<GitSyncService>.Instance);

            Assert.Null(await svc.GetStatusAsync(_tenantBVaultId, CancellationToken.None));
            Assert.Empty(await svc.GetHistoryAsync(_tenantBVaultId, CancellationToken.None));
            Assert.False(await svc.RemoveAsync(_tenantBVaultId, CancellationToken.None));
        }

        // Tenant B's GitRepository must still exist and remain live.
        using (var verify = CreateDb(_tenantBId))
        {
            var repoB = await verify.GitRepositories.IgnoreQueryFilters().SingleAsync(g => g.Id == _tenantBRepoId);
            Assert.False(repoB.IsDeleted);
        }
    }

    // =========================================================================
    // Finding 3 (B4-R7-03 REOPENED): CommitRelinkService & LoadOrCreateParentAsync
    // =========================================================================

    [Fact]
    public async Task B4_R7_03_CommitRelink_And_LoadOrCreateParent_IsolateCrossVaultAndProtectedCommits()
    {
        var tenantId = Guid.NewGuid();
        var inactiveTenantId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"r8_relink_{Guid.NewGuid():N}")
            .Options;
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        var vaultOrd = Guid.NewGuid();
        var vaultOther = Guid.NewGuid();
        var vaultProt = Guid.NewGuid();
        var vaultInactive = Guid.NewGuid();
        const string sharedRepoUrl = "https://git.example.com/shared/monorepo.git";
        const string sharedBranch = "main";

        var repoOrd = new GitRepository { Id = Guid.NewGuid(), TenantId = tenantId, VaultId = vaultOrd, RepositoryUrl = sharedRepoUrl, Branch = sharedBranch, Status = "Synced", TrackCommitHistory = true };
        var repoProt = new GitRepository { Id = Guid.NewGuid(), TenantId = tenantId, VaultId = vaultProt, RepositoryUrl = sharedRepoUrl, Branch = sharedBranch, Status = "Synced", TrackCommitHistory = true };
        var repoInactive = new GitRepository { Id = Guid.NewGuid(), TenantId = inactiveTenantId, VaultId = vaultInactive, RepositoryUrl = sharedRepoUrl, Branch = sharedBranch, Status = "Synced", TrackCommitHistory = true };

        var fileOrd = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "a.cs", Content = "code", FilePath = "src/a.cs", Source = "git-sync", Type = KnowledgeType.Code };
        var parentInOther = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Other Parent", Content = "KEEP_V_OTHER_PARENT", Source = $"{sharedRepoUrl}:{sharedBranch}:commit-history", Type = KnowledgeType.CommitHistory, PlatformData = "{}" };

        string MakePd(string sha) => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["commitSha"] = sha,
            ["unlinkedFiles"] = new[] { "src/a.cs" },
            ["changedFilePaths"] = new[] { "src/a.cs" }
        });

        var commitOrd = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Ord", Content = "ord", Source = $"{sharedRepoUrl}:{sharedBranch}:commit:1111111", Type = KnowledgeType.Commit, PlatformData = MakePd("1111111") };
        var commitOtherVault = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Other", Content = "other", Source = $"{sharedRepoUrl}:{sharedBranch}:commit:2222222", Type = KnowledgeType.Commit, PlatformData = MakePd("2222222") };
        var commitSealed = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Sealed", Content = "sealed", Source = $"{sharedRepoUrl}:{sharedBranch}:commit:3333333", Type = KnowledgeType.Commit, PlatformData = MakePd("3333333") };
        var commitRecovering = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Rec", Content = "rec", Source = $"{sharedRepoUrl}:{sharedBranch}:commit:4444444", Type = KnowledgeType.Commit, PortableRecoveryState = "suspended-release", PlatformData = MakePd("4444444") };
        var commitEncFields = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "Enc", Content = "enc", Source = $"{sharedRepoUrl}:{sharedBranch}:commit:5555555", Type = KnowledgeType.Commit, EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}", PlatformData = MakePd("5555555") };
        var commitKeyRef = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "KeyRef", Content = "kr", Source = $"{sharedRepoUrl}:{sharedBranch}:commit:6666666", Type = KnowledgeType.Commit, PlatformData = MakePd("6666666") };
        var commitMultiProt = new Knowledge { Id = Guid.NewGuid(), TenantId = tenantId, Title = "MultiProt", Content = "mp", Source = $"{sharedRepoUrl}:{sharedBranch}:commit:7777777", Type = KnowledgeType.Commit, PlatformData = MakePd("7777777") };

        await using var db = new SelfHostedDbContext(options, tp, new TestActor(Guid.NewGuid()));
        db.Tenants.AddRange(
            new Tenant { Id = tenantId, Name = "Active", Slug = "r8-relink-act", IsActive = true },
            new Tenant { Id = inactiveTenantId, Name = "Inactive", Slug = "r8-relink-inact", IsActive = false });
        db.Vaults.AddRange(
            new Vault { Id = vaultOrd, TenantId = tenantId, Name = "Ord" },
            new Vault { Id = vaultOther, TenantId = tenantId, Name = "Other" },
            new Vault { Id = vaultProt, TenantId = tenantId, Name = "Prot" },
            new Vault { Id = vaultInactive, TenantId = inactiveTenantId, Name = "Inact" });
        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink { Id = Guid.NewGuid(), TenantId = tenantId, DestinationVaultId = vaultProt, PortableCryptoContextId = Guid.NewGuid(), IsPrimaryWriteContext = true });
        db.GitRepositories.AddRange(repoOrd, repoProt, repoInactive);

        using (db.BeginInactiveRecoveryImport())
        {
            db.KnowledgeItems.AddRange(fileOrd, parentInOther, commitOrd, commitOtherVault, commitSealed, commitRecovering, commitEncFields, commitKeyRef, commitMultiProt);
            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = fileOrd.Id, VaultId = vaultOrd, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = parentInOther.Id, VaultId = vaultOther, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitOrd.Id, VaultId = vaultOrd, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitOtherVault.Id, VaultId = vaultOther, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitSealed.Id, VaultId = vaultProt, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitRecovering.Id, VaultId = vaultProt, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitEncFields.Id, VaultId = vaultOrd, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitKeyRef.Id, VaultId = vaultOrd, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitMultiProt.Id, VaultId = vaultOrd, IsPrimary = true },
                new KnowledgeVault { TenantId = tenantId, KnowledgeId = commitMultiProt.Id, VaultId = vaultProt, IsPrimary = false });
            db.ShSealedKnowledge.Add(new ShSealedKnowledge { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = commitSealed.Id, OriginalItemId = commitSealed.Id, Ciphertext = "cipher" });
            db.ShPayloadKeyReferences.Add(new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = tenantId, OwnerKind = "knowledge", OwnerId = commitKeyRef.Id, Role = "body", ContextId = Guid.NewGuid() });
            await db.SaveChangesAsync();
        }

        var llm = Substitute.For<ICommitElaborationLlmClient>();
        llm.IsAvailable.Returns(false);
        var historySvc = new GitCommitHistoryService(db, tp, new CommitSecretScanner(),
            new CommitElaborationPromptBuilder(new CommitSecretScanner(), NullLogger<CommitElaborationPromptBuilder>.Instance),
            llm, NullLogger<GitCommitHistoryService>.Instance);
        var relinkSvc = new CommitRelinkService(db, tp, historySvc, NullLogger<CommitRelinkService>.Instance);

        // 1. Relinking repoOrd MUST process ONLY commitOrd (not other-vault, not sealed/recovering/enc/keyref/protected-vault commits)
        var origOtherPd = commitOtherVault.PlatformData;
        var origSealedPd = commitSealed.PlatformData;
        var result = await relinkSvc.RelinkRepositoryAsync(repoOrd.Id, CancellationToken.None);

        Assert.Equal(1, result.Processed);
        Assert.Equal(1, result.Linked);

        var edges = await db.KnowledgeRelationships.IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId && r.RelationshipType == KnowledgeRelationshipType.References)
            .ToListAsync();
        var onlyEdge = Assert.Single(edges);
        Assert.Equal(commitOrd.Id, onlyEdge.SourceKnowledgeId);
        Assert.Equal(fileOrd.Id, onlyEdge.TargetKnowledgeId);
        Assert.Equal(origOtherPd, (await db.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == commitOtherVault.Id)).PlatformData);
        Assert.Equal(origSealedPd, (await db.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == commitSealed.Id)).PlatformData);

        // 2. Relinking a protected vault repo MUST throw SealedItemLockedException
        await Assert.ThrowsAsync<SealedItemLockedException>(() => relinkSvc.RelinkRepositoryAsync(repoProt.Id, CancellationToken.None));

        // 3. Relinking an inactive tenant repo MUST throw SealedItemLockedException
        var tpInactive = Substitute.For<ITenantProvider>();
        tpInactive.TenantId.Returns(inactiveTenantId);
        await using (var dbInact = new SelfHostedDbContext(options, tpInactive, new TestActor(Guid.NewGuid())))
        {
            var histInact = new GitCommitHistoryService(dbInact, tpInactive, new CommitSecretScanner(),
                new CommitElaborationPromptBuilder(new CommitSecretScanner(), NullLogger<CommitElaborationPromptBuilder>.Instance),
                llm, NullLogger<GitCommitHistoryService>.Instance);
            var relinkInact = new CommitRelinkService(dbInact, tpInactive, histInact, NullLogger<CommitRelinkService>.Instance);
            await Assert.ThrowsAsync<SealedItemLockedException>(() => relinkInact.RelinkRepositoryAsync(repoInactive.Id, CancellationToken.None));
        }

        // 4. GitCommitHistoryService.LoadOrCreateParentAsync MUST NOT hijack V_other's CommitHistory parent!
        var desc = new CommitDescriptor("9999999", [], "Dev", "dev@example.com", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "feat: isolated",
            [new CommitChangedFile("src/a.cs", 1, 0, GitCommitChangeType.Modified)]);
        await historySvc.ProcessCommitsAsync(repoOrd.Id, [desc], vaultOrd, CancellationToken.None);

        var reloadedOtherParent = await db.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == parentInOther.Id);
        Assert.Equal("KEEP_V_OTHER_PARENT", reloadedOtherParent.Content);

        var ordParents = await (
            from k in db.KnowledgeItems.IgnoreQueryFilters().AsNoTracking()
            join kv in db.KnowledgeVaults.IgnoreQueryFilters().AsNoTracking() on k.Id equals kv.KnowledgeId
            where k.TenantId == tenantId && k.Type == KnowledgeType.CommitHistory && kv.VaultId == vaultOrd
            select k).ToListAsync();
        var newOrdParent = Assert.Single(ordParents);
        Assert.NotEqual(parentInOther.Id, newOrdParent.Id);
    }

    // =========================================================================
    // Finding 2 (B1-R8-H2): SyncEndpoints Legacy Fallback & Migration Cleanup
    // =========================================================================

    [Fact]
    public async Task B1_R8_H2_SyncEndpoints_LegacyFallback_DoesNotLeakCrossTenantCredentials_AndMigrationClearsColumns()
    {
        var tenantALegacyCred = $"ukz_r8_ta_legacy_{Guid.NewGuid():N}";
        using (var db = CreateDb(_tenantAId))
        {
#pragma warning disable CS0618
            db.VaultSyncLinks.Add(new VaultSyncLink
            {
                Id = Guid.NewGuid(),
                LocalVaultId = _vaultAId,
                RemoteVaultId = Guid.NewGuid(),
                PlatformConnectionId = null,
                PlatformApiUrl = "https://tenant-a-peer.example",
                ApiKeyEncrypted = tenantALegacyCred,
                UpdatedAt = DateTime.UtcNow
            });
#pragma warning restore CS0618
            await db.SaveChangesAsync();
        }

        _mockPlatformSyncClient.ClearReceivedCalls();

        // Tenant B has NO PlatformConnection and NO VaultSyncLink -> MUST get 412, NEVER Tenant A's credentials!
        using var clientB = CreateClient(_tenantBAdminCred);
        var respVaults = await clientB.GetAsync("/api/v1/sync/platform/vaults");
        Assert.Equal(HttpStatusCode.PreconditionFailed, respVaults.StatusCode);

        var respKnowledge = await clientB.GetAsync($"/api/v1/sync/platform/vaults/{Guid.NewGuid()}/knowledge");
        Assert.Equal(HttpStatusCode.PreconditionFailed, respKnowledge.StatusCode);

        var respDetail = await clientB.GetAsync($"/api/v1/sync/platform/knowledge/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.PreconditionFailed, respDetail.StatusCode);

        Assert.Empty(_mockPlatformSyncClient.ReceivedCalls());

        // PlatformConnectionMigrationService MUST clear legacy ApiKeyEncrypted & PlatformApiUrl once migrated
        var migServices = new ServiceCollection();
        migServices.AddLogging();
        migServices.AddDataProtection();
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(_tenantAId);
        migServices.AddSingleton(tp);
        migServices.AddSingleton(_dbOptions);
        migServices.AddScoped(sp => new SelfHostedDbContext(sp.GetRequiredService<DbContextOptions<SelfHostedDbContext>>(), sp.GetRequiredService<ITenantProvider>()));
        await using var spMig = migServices.BuildServiceProvider();

        var migrationService = new PlatformConnectionMigrationService(
            spMig.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PlatformConnectionMigrationService>.Instance);
        await migrationService.MigrateAsync(CancellationToken.None);

        using (var verify = CreateDb(_tenantAId))
        {
            var migratedLink = await verify.VaultSyncLinks.AsNoTracking().SingleAsync(l => l.LocalVaultId == _vaultAId);
            Assert.NotNull(migratedLink.PlatformConnectionId);
#pragma warning disable CS0618
            Assert.True(string.IsNullOrEmpty(migratedLink.ApiKeyEncrypted), "Legacy ApiKeyEncrypted must be cleared after migration.");
            Assert.True(string.IsNullOrEmpty(migratedLink.PlatformApiUrl), "Legacy PlatformApiUrl must be cleared after migration.");
#pragma warning restore CS0618
        }
    }

    // =========================================================================
    // Finding 4 (B4-R8-01 CRITICAL): SyncReceiveEndpoints & VaultSyncOrchestrator
    // =========================================================================

    [Fact]
    public async Task B4_R8_01_SyncReceiveImport_BlocksCrossVaultOverwrite_ProtectedItems_Tombstones_Comments_AndCommitLinkHijack()
    {
        var itemInVaultBId = Guid.NewGuid();
        var multiVaultABId = Guid.NewGuid();
        var sealedItemAId = Guid.NewGuid();
        var encFieldsItemAId = Guid.NewGuid();
        var keyRefItemAId = Guid.NewGuid();
        var recoveringItemAId = Guid.NewGuid();
        var ordinaryItemAId = Guid.NewGuid();
        var commentInVaultBId = Guid.NewGuid();
        var topicId = Guid.NewGuid();
        var commitInVaultBId = Guid.NewGuid();
        var parentInVaultBId = Guid.NewGuid();
        var protectedFileInVaultAId = Guid.NewGuid();
        var baseTime = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        const string repoPrefix = "https://git.example.com/r8/sync-repo.git:main";

        using (var db = CreateDb(_tenantAId, _tenantAAdminUserId))
        using (db.BeginInactiveRecoveryImport())
        {
            db.Topics.Add(new Topic { Id = topicId, TenantId = _tenantAId, Name = "TenantWideTopic", CreatedAt = baseTime, UpdatedAt = baseTime });
            db.KnowledgeItems.AddRange(
                new Knowledge { Id = itemInVaultBId, TenantId = _tenantAId, Title = "VaultB Secret", Content = "KEEP_VAULT_B", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = multiVaultABId, TenantId = _tenantAId, Title = "MultiVault AB", Content = "KEEP_MULTI_AB", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = sealedItemAId, TenantId = _tenantAId, Title = "Sealed A", Content = "KEEP_SEALED_A", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = encFieldsItemAId, TenantId = _tenantAId, Title = "Enc A", Content = "KEEP_ENC_A", EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = keyRefItemAId, TenantId = _tenantAId, Title = "KeyRef A", Content = "KEEP_KEYREF_A", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = recoveringItemAId, TenantId = _tenantAId, Title = "Rec A", Content = "KEEP_REC_A", PortableRecoveryState = "suspended-release", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = ordinaryItemAId, TenantId = _tenantAId, Title = "Ord A", Content = "ORIGINAL_ORD_A", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = parentInVaultBId, TenantId = _tenantAId, Title = "Parent B", Content = "PARENT_B", Type = KnowledgeType.CommitHistory, Source = $"{repoPrefix}:commit-history", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = commitInVaultBId, TenantId = _tenantAId, Title = "Commit B", Content = "COMMIT_B", Type = KnowledgeType.Commit, Source = $"{repoPrefix}:commit:dead001", PlatformData = "{\"commitSha\":\"dead001\"}", CreatedAt = baseTime, UpdatedAt = baseTime },
                new Knowledge { Id = protectedFileInVaultAId, TenantId = _tenantAId, Title = "SealedFileA", Content = "SEALED_FILE", FilePath = "src/secret.cs", CreatedAt = baseTime, UpdatedAt = baseTime });

            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = itemInVaultBId, VaultId = _vaultBId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = multiVaultABId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = multiVaultABId, VaultId = _vaultBId, IsPrimary = false },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = sealedItemAId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = encFieldsItemAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = keyRefItemAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = recoveringItemAId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = ordinaryItemAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = parentInVaultBId, VaultId = _vaultBId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitInVaultBId, VaultId = _vaultBId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = protectedFileInVaultAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = protectedFileInVaultAId, VaultId = _protectedVaultId, IsPrimary = false });

            db.ShSealedKnowledge.Add(
                new ShSealedKnowledge { Id = Guid.NewGuid(), TenantId = _tenantAId, KnowledgeId = sealedItemAId, OriginalItemId = sealedItemAId, Ciphertext = "cipher" });
            db.ShPayloadKeyReferences.AddRange(
                new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = _tenantAId, OwnerKind = "knowledge", OwnerId = keyRefItemAId, Role = "body", ContextId = Guid.NewGuid() },
                new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = _tenantAId, OwnerKind = "knowledge", OwnerId = protectedFileInVaultAId, Role = "body", ContextId = Guid.NewGuid() });
            db.Comments.Add(new KnowledgeComment { Id = commentInVaultBId, TenantId = _tenantAId, KnowledgeId = itemInVaultBId, AuthorName = "Bob", Body = "KEEP_COMMENT_B", CreatedAt = baseTime, UpdatedAt = baseTime });
            await db.SaveChangesAsync();
        }

        var newer = baseTime.AddHours(2);
        static PortableExportPackage Pkg(Action<PortableExportPackage> configure)
        {
            var p = new PortableExportPackage
            {
                SchemaVersion = CoreSchema.Version,
                SourceEdition = "selfhosted",
                SourceTenantId = Guid.NewGuid(),
                ExportedAt = DateTime.UtcNow,
                IsIncrementalSync = true,
                Metadata = new PortableExportMetadata(),
                Data = new PortableExportData()
            };
            configure(p);
            return p;
        }

        // 1. Inactive tenant -> 403
        using (var inactClient = CreateClient(_inactiveAdminCred))
        {
            var resp = await inactClient.PostAsJsonAsync($"/api/v1/sync/vaults/{_inactiveVaultId}/import", Pkg(_ => { }));
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 2. Sandbox escape -> 403
        using (var sbClient = CreateClient(_tenantAAdminCred, sandboxVaultId: _vaultAId))
        {
            var resp = await sbClient.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultBId}/import", Pkg(_ => { }));
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 3. Cross-vault overwrite (VaultB item pushed into VaultA) -> MUST NOT overwrite VaultB item!
        using var writerA = CreateClient(_tenantARestrictedWriterCred);
        var crossVaultResp = await writerA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
            p.Data.KnowledgeItems.Add(new PortableKnowledge { Id = itemInVaultBId, Title = "HACKED", Content = "OVERWRITTEN_B", CreatedAt = baseTime, UpdatedAt = newer })));
        Assert.False(crossVaultResp.IsSuccessStatusCode, $"Cross-vault overwrite must be rejected, got {crossVaultResp.StatusCode}");

        // 4. Multi-vault overwrite (VaultA+VaultB item pushed by VaultA-only writer) -> MUST NOT overwrite!
        var multiVaultResp = await writerA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
            p.Data.KnowledgeItems.Add(new PortableKnowledge { Id = multiVaultABId, Title = "HACKED", Content = "OVERWRITTEN_AB", CreatedAt = baseTime, UpdatedAt = newer })));
        Assert.False(multiVaultResp.IsSuccessStatusCode, $"Multi-vault overwrite without full vault write access must be rejected, got {multiVaultResp.StatusCode}");

        // 5. Protected/sealed/encrypted/key-ref/recovering items in VaultA -> MUST NOT overwrite even as full Admin!
        using var adminA = CreateClient(_tenantAAdminCred);
        foreach (var protectedId in new[] { sealedItemAId, encFieldsItemAId, keyRefItemAId, recoveringItemAId })
        {
            var protResp = await adminA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
                p.Data.KnowledgeItems.Add(new PortableKnowledge { Id = protectedId, Title = "HACKED", Content = "OVERWRITTEN_PROT", CreatedAt = baseTime, UpdatedAt = newer })));
            Assert.False(protResp.IsSuccessStatusCode, $"Protected item {protectedId} overwrite must be rejected, got {protResp.StatusCode}");
        }

        // 6. Cross-vault Knowledge tombstone + no-delete writer Knowledge tombstone + restricted-user Topic tombstone
        var crossTombResp = await writerA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
            p.Tombstones = [new SyncTombstoneDto { EntityType = "Knowledge", EntityId = itemInVaultBId, DeletedAt = newer }]));
        using (var noDelWriterA = CreateClient(_tenantARestrictedNoDeleteCred))
        {
            await noDelWriterA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
                p.Tombstones = [new SyncTombstoneDto { EntityType = "Knowledge", EntityId = ordinaryItemAId, DeletedAt = newer }]));
        }
        await writerA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
            p.Tombstones = [new SyncTombstoneDto { EntityType = "Topic", EntityId = topicId, DeletedAt = newer }]));
        await adminA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
            p.Tombstones = [new SyncTombstoneDto { EntityType = "Knowledge", EntityId = sealedItemAId, DeletedAt = newer }]));

        // 7. Cross-vault comment injection + cross-vault comment overwrite + comment on sealed item
        var injCommentId = Guid.NewGuid();
        var crossCommentResp = await writerA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
        {
            p.Data.Comments.Add(new PortableKnowledgeComment { Id = injCommentId, KnowledgeId = itemInVaultBId, AuthorName = "Attacker", Body = "INJECTED_B", CreatedAt = newer, UpdatedAt = newer });
            p.Data.Comments.Add(new PortableKnowledgeComment { Id = commentInVaultBId, KnowledgeId = itemInVaultBId, AuthorName = "Attacker", Body = "OVERWRITTEN_COMMENT_B", CreatedAt = baseTime, UpdatedAt = newer });
        }));
        Assert.False(crossCommentResp.IsSuccessStatusCode, $"Cross-vault comment mutation must be rejected, got {crossCommentResp.StatusCode}");

        var sealedCommentId = Guid.NewGuid();
        var sealedCommentResp = await adminA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
            p.Data.Comments.Add(new PortableKnowledgeComment { Id = sealedCommentId, KnowledgeId = sealedItemAId, AuthorName = "Admin", Body = "INJECTED_SEALED", CreatedAt = newer, UpdatedAt = newer })));
        Assert.False(sealedCommentResp.IsSuccessStatusCode, $"Comment on sealed item must be rejected, got {sealedCommentResp.StatusCode}");

        // 8. Commit relationship hijack: VaultA push with VaultB commit's Source + PartOf (to VaultB parent) + References (to sealed file in VaultA)
        await writerA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
        {
            p.Data.KnowledgeItems.Add(new PortableKnowledge
            {
                Id = Guid.NewGuid(),
                Title = "Commit A",
                Content = "commit",
                Type = KnowledgeType.Commit,
                Source = $"{repoPrefix}:commit:dead001",
                CreatedAt = newer,
                UpdatedAt = newer,
                Relationships =
                [
                    new PortableKnowledgeRelationship { SourceCommitSha = "dead001", RelationshipType = KnowledgeRelationshipType.PartOf },
                    new PortableKnowledgeRelationship { SourceCommitSha = "dead001", TargetFilePath = "src/secret.cs", RelationshipType = KnowledgeRelationshipType.References },
                    new PortableKnowledgeRelationship { SourceCommitSha = "dead001", TargetFilePath = "src/nonexistent.cs", RelationshipType = KnowledgeRelationshipType.References }
                ]
            });
        }));

        // Verify ALL protected / cross-vault targets remained completely untouched!
        using (var verify = CreateDb(_tenantAId, _tenantAAdminUserId))
        {
            var kb = await verify.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == itemInVaultBId);
            Assert.Equal("KEEP_VAULT_B", kb.Content);
            Assert.False(kb.IsDeleted);

            var kab = await verify.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == multiVaultABId);
            Assert.Equal("KEEP_MULTI_AB", kab.Content);

            var ks = await verify.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == sealedItemAId);
            Assert.Equal("KEEP_SEALED_A", ks.Content);
            Assert.False(ks.IsDeleted);

            Assert.Equal("KEEP_ENC_A", (await verify.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == encFieldsItemAId)).Content);
            Assert.Equal("KEEP_KEYREF_A", (await verify.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == keyRefItemAId)).Content);
            Assert.Equal("KEEP_REC_A", (await verify.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == recoveringItemAId)).Content);

            var kOrd = await verify.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == ordinaryItemAId);
            Assert.False(kOrd.IsDeleted);

            var topic = await verify.Topics.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.Id == topicId);
            Assert.False(topic.IsDeleted);

            var commB = await verify.Comments.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == commentInVaultBId);
            Assert.Equal("KEEP_COMMENT_B", commB.Body);
            Assert.False(await verify.Comments.IgnoreQueryFilters().AnyAsync(c => c.Id == injCommentId || c.Id == sealedCommentId));

            var commitB = await verify.KnowledgeItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(k => k.Id == commitInVaultBId);
            Assert.Equal("{\"commitSha\":\"dead001\"}", commitB.PlatformData);
            Assert.False(await verify.KnowledgeRelationships.IgnoreQueryFilters().AnyAsync(r =>
                r.SourceKnowledgeId == commitInVaultBId || r.TargetKnowledgeId == parentInVaultBId || r.TargetKnowledgeId == protectedFileInVaultAId));
        }

        // 9. Positive control: authorized VaultA writer updating ordinary VaultA item succeeds
        var okResp = await writerA.PostAsJsonAsync($"/api/v1/sync/vaults/{_vaultAId}/import", Pkg(p =>
            p.Data.KnowledgeItems.Add(new PortableKnowledge { Id = ordinaryItemAId, Title = "Ord A Updated", Content = "UPDATED_ORD_A", CreatedAt = baseTime, UpdatedAt = newer })));
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        using (var verifyOk = CreateDb(_tenantAId))
        {
            Assert.Equal("UPDATED_ORD_A", (await verifyOk.KnowledgeItems.AsNoTracking().SingleAsync(k => k.Id == ordinaryItemAId)).Content);
        }
    }

    // =========================================================================
    // Finding 5 (B4-R8-02): GET /vaults/{vaultId}/knowledge/{id}/commit-history
    // =========================================================================

    [Fact]
    public async Task B4_R8_02_CommitHistoryEndpoint_EnforcesActiveTenant_Sandbox_ProtectedVault_AndFiltersCommits()
    {
        var fileAId = Guid.NewGuid();
        var fileProtectedId = Guid.NewGuid();
        var fileInactiveId = Guid.NewGuid();
        var commitOrdAId = Guid.NewGuid();
        var commitCrossVaultBId = Guid.NewGuid();
        var commitSealedAId = Guid.NewGuid();
        var commitEncAId = Guid.NewGuid();
        var commitRecAId = Guid.NewGuid();
        var commitKeyRefAId = Guid.NewGuid();
        var commitInProtVaultId = Guid.NewGuid();

        using (var db = CreateDb(_tenantAId, _tenantAAdminUserId))
        using (db.BeginInactiveRecoveryImport())
        {
            db.KnowledgeItems.AddRange(
                new Knowledge { Id = fileAId, TenantId = _tenantAId, Title = "fileA.cs", Content = "code", Type = KnowledgeType.Code },
                new Knowledge { Id = fileProtectedId, TenantId = _tenantAId, Title = "prot.cs", Content = "secret", Type = KnowledgeType.Code },
                new Knowledge { Id = fileInactiveId, TenantId = _inactiveTenantId, Title = "inact.cs", Content = "code", Type = KnowledgeType.Code },
                new Knowledge { Id = commitOrdAId, TenantId = _tenantAId, Title = "Ordinary Commit", Content = "ORD_COMMIT", Type = KnowledgeType.Commit, PlatformData = "{\"commitSha\":\"aaa1111\"}" },
                new Knowledge { Id = commitCrossVaultBId, TenantId = _tenantAId, Title = "VaultB Commit", Content = "CROSS_VAULT_SECRET", Type = KnowledgeType.Commit, PlatformData = "{\"commitSha\":\"bbb2222\"}" },
                new Knowledge { Id = commitSealedAId, TenantId = _tenantAId, Title = "Sealed Commit", Content = "SEALED_SECRET", Type = KnowledgeType.Commit, PlatformData = "{\"commitSha\":\"ccc3333\"}" },
                new Knowledge { Id = commitEncAId, TenantId = _tenantAId, Title = "Enc Commit", Content = "ENC_SECRET", Type = KnowledgeType.Commit, EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}", PlatformData = "{\"commitSha\":\"ddd4444\"}" },
                new Knowledge { Id = commitRecAId, TenantId = _tenantAId, Title = "Rec Commit", Content = "REC_SECRET", Type = KnowledgeType.Commit, PortableRecoveryState = "suspended-release", PlatformData = "{\"commitSha\":\"eee5555\"}" },
                new Knowledge { Id = commitKeyRefAId, TenantId = _tenantAId, Title = "KeyRef Commit", Content = "KEYREF_SECRET", Type = KnowledgeType.Commit, PlatformData = "{\"commitSha\":\"fff6666\"}" },
                new Knowledge { Id = commitInProtVaultId, TenantId = _tenantAId, Title = "ProtVault Commit", Content = "PROTVAULT_SECRET", Type = KnowledgeType.Commit, PlatformData = "{\"commitSha\":\"ggg7777\"}" });

            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = fileAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = fileProtectedId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _inactiveTenantId, KnowledgeId = fileInactiveId, VaultId = _inactiveVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitOrdAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitCrossVaultBId, VaultId = _vaultBId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitSealedAId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitEncAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitRecAId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitKeyRefAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitInProtVaultId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = commitInProtVaultId, VaultId = _protectedVaultId, IsPrimary = false });

            db.ShSealedKnowledge.Add(new ShSealedKnowledge { Id = Guid.NewGuid(), TenantId = _tenantAId, KnowledgeId = commitSealedAId, OriginalItemId = commitSealedAId, Ciphertext = "cipher" });
            db.ShPayloadKeyReferences.Add(new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = _tenantAId, OwnerKind = "knowledge", OwnerId = commitKeyRefAId, Role = "body", ContextId = Guid.NewGuid() });

            foreach (var cid in new[] { commitOrdAId, commitCrossVaultBId, commitSealedAId, commitEncAId, commitRecAId, commitKeyRefAId, commitInProtVaultId })
            {
                db.KnowledgeRelationships.Add(new KnowledgeRelationship
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantAId,
                    SourceKnowledgeId = cid,
                    TargetKnowledgeId = fileAId,
                    RelationshipType = KnowledgeRelationshipType.References
                });
            }
            await db.SaveChangesAsync();
        }

        // 1. Inactive tenant -> 403
        using (var inactClient = CreateClient(_inactiveAdminCred))
        {
            var r = await inactClient.GetAsync($"/api/v1/vaults/{_inactiveVaultId}/knowledge/{fileInactiveId}/commit-history");
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        // 2. Sandboxed user pinned to VaultB targeting VaultA -> 403
        using (var sbClient = CreateClient(_tenantAAdminCred, sandboxVaultId: _vaultBId))
        {
            var r = await sbClient.GetAsync($"/api/v1/vaults/{_vaultAId}/knowledge/{fileAId}/commit-history");
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }

        // 3. Protected vault -> 409 Conflict
        using (var adminA = CreateClient(_tenantAAdminCred))
        {
            var r = await adminA.GetAsync($"/api/v1/vaults/{_protectedVaultId}/knowledge/{fileProtectedId}/commit-history");
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);

            // 4. Ordinary file in VaultA -> returns ONLY commitOrdAId (all cross-vault & protected commits excluded!)
            var ok = await adminA.GetAsync($"/api/v1/vaults/{_vaultAId}/knowledge/{fileAId}/commit-history");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var body = await ok.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, body.GetProperty("total").GetInt32());
            var items = body.GetProperty("items").EnumerateArray().ToList();
            var only = Assert.Single(items);
            Assert.Equal(commitOrdAId, only.GetProperty("knowledgeId").GetGuid());
        }
    }

    // =========================================================================
    // Finding 6 (B4-R8-03): Search, Ask, Chat & Local Search Exclude ProtectedVaultIds
    // =========================================================================

    [Fact]
    public async Task B4_R8_03_Search_Ask_Chat_AndLocalSearchServices_ExcludeProtectedVaultIds()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"r8_search_{Guid.NewGuid():N}")
            .Options;
        var tp = Substitute.For<ITenantProvider>();
        tp.TenantId.Returns(tenantId);

        var ordVaultId = Guid.NewGuid();
        var cryptoVaultId = Guid.NewGuid();
        var sealedSiblingVaultId = Guid.NewGuid();
        var sealedFileVaultId = Guid.NewGuid();

        const string queryToken = "R8SEARCHTOKEN";
        var ordItemId = Guid.NewGuid();
        var cryptoItemId = Guid.NewGuid();
        var siblingPlainItemId = Guid.NewGuid();
        var sealedSiblingId = Guid.NewGuid();
        var sealedFileVaultItemId = Guid.NewGuid();
        var deletedItemId = Guid.NewGuid();
        var foreignItemId = Guid.NewGuid();

        await using var db = new SelfHostedDbContext(options, tp, new TestActor(actorId));
        db.Tenants.AddRange(
            new Tenant { Id = tenantId, Name = "Search T", Slug = "r8-search-t", IsActive = true },
            new Tenant { Id = otherTenantId, Name = "Foreign T", Slug = "r8-search-f", IsActive = true });
        db.Users.Add(new User { Id = actorId, TenantId = tenantId, Username = "searcher", IsActive = true });
        db.UserTenantMemberships.Add(new UserTenantMembership { TenantId = tenantId, UserId = actorId, IsActive = true });
        db.Vaults.AddRange(
            new Vault { Id = ordVaultId, TenantId = tenantId, Name = "Ord" },
            new Vault { Id = cryptoVaultId, TenantId = tenantId, Name = "Crypto" },
            new Vault { Id = sealedSiblingVaultId, TenantId = tenantId, Name = "SealedSibling" },
            new Vault { Id = sealedFileVaultId, TenantId = tenantId, Name = "SealedFile" });
        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink { Id = Guid.NewGuid(), TenantId = tenantId, DestinationVaultId = cryptoVaultId, PortableCryptoContextId = Guid.NewGuid(), IsPrimaryWriteContext = true });
        db.ShSealedFiles.Add(new ShSealedFile { Id = Guid.NewGuid(), TenantId = tenantId, VaultId = sealedFileVaultId, OriginalFileId = Guid.NewGuid(), CryptoBindingId = sealedFileVaultId });

        db.KnowledgeItems.AddRange(
            new Knowledge { Id = ordItemId, TenantId = tenantId, Title = $"{queryToken} Ordinary", Content = $"{queryToken} plain body", FilePath = $"docs/{queryToken}_ord.md" },
            new Knowledge { Id = cryptoItemId, TenantId = tenantId, Title = $"{queryToken} Crypto", Content = $"{queryToken} crypto secret", FilePath = $"docs/{queryToken}_crypto.md" },
            new Knowledge { Id = siblingPlainItemId, TenantId = tenantId, Title = $"{queryToken} Sibling", Content = $"{queryToken} sibling secret", FilePath = $"docs/{queryToken}_sib.md" },
            new Knowledge { Id = sealedSiblingId, TenantId = tenantId, Title = "Sealed", Content = "cipher" },
            new Knowledge { Id = sealedFileVaultItemId, TenantId = tenantId, Title = $"{queryToken} SealedFile", Content = $"{queryToken} sf secret", FilePath = $"docs/{queryToken}_sf.md" },
            new Knowledge { Id = deletedItemId, TenantId = tenantId, Title = $"{queryToken} Deleted", Content = $"{queryToken} deleted", IsDeleted = true },
            new Knowledge { Id = foreignItemId, TenantId = otherTenantId, Title = $"{queryToken} Foreign", Content = $"{queryToken} foreign" });

        db.KnowledgeVaults.AddRange(
            new KnowledgeVault { TenantId = tenantId, KnowledgeId = ordItemId, VaultId = ordVaultId, IsPrimary = true },
            new KnowledgeVault { TenantId = tenantId, KnowledgeId = cryptoItemId, VaultId = cryptoVaultId, IsPrimary = true },
            new KnowledgeVault { TenantId = tenantId, KnowledgeId = siblingPlainItemId, VaultId = sealedSiblingVaultId, IsPrimary = true },
            new KnowledgeVault { TenantId = tenantId, KnowledgeId = sealedSiblingId, VaultId = sealedSiblingVaultId, IsPrimary = true },
            new KnowledgeVault { TenantId = tenantId, KnowledgeId = sealedFileVaultItemId, VaultId = sealedFileVaultId, IsPrimary = true },
            new KnowledgeVault { TenantId = tenantId, KnowledgeId = deletedItemId, VaultId = ordVaultId, IsPrimary = true });

        db.ShSealedKnowledge.Add(new ShSealedKnowledge { Id = Guid.NewGuid(), TenantId = tenantId, KnowledgeId = sealedSiblingId, OriginalItemId = sealedSiblingId, Ciphertext = "cipher" });
        foreach (var id in new[] { ordItemId, cryptoItemId, siblingPlainItemId, sealedFileVaultItemId })
        {
            db.ContentChunks.Add(new ContentChunk { TenantId = tenantId, KnowledgeId = id, Content = queryToken, ContentHash = id.ToString("N"), EmbeddingVectorJson = "[1,0,0]" });
        }
        await db.SaveChangesAsync();

        // 1. LocalTextSearchService
        var textSvc = new LocalTextSearchService(db, tp, NullLogger<LocalTextSearchService>.Instance);
        var textHits = await textSvc.HybridSearchAsync(queryToken, maxResults: 20, cancellationToken: CancellationToken.None);
        Assert.Equal([ordItemId], textHits.Select(r => r.KnowledgeId).ToArray());

        // 2. DatabaseSearchService
        var dbSvc = new DatabaseSearchService(db, NullLogger<DatabaseSearchService>.Instance);
        var dbHits = await dbSvc.HybridSearchAsync(queryToken, maxResults: 20, cancellationToken: CancellationToken.None);
        Assert.Equal([ordItemId], dbHits.Select(r => r.KnowledgeId).ToArray());

        // 3. LocalVectorSearchService
        var vecSvc = new LocalVectorSearchService(db, tp, NullLogger<LocalVectorSearchService>.Instance);
        var vecHits = await vecSvc.HybridSearchAsync(queryToken, queryEmbedding: [1f, 0f, 0f], maxResults: 20, cancellationToken: CancellationToken.None);
        Assert.Equal([ordItemId], vecHits.Select(r => r.KnowledgeId).ToArray());

        // 4. SearchFacade: Search, Ask, Chat, FilePattern, TitlePattern (even if stale ISearchService returns protected-vault IDs!)
        var staleSearch = Substitute.For<ISearchService>();
        staleSearch.HybridSearchAsync(Arg.Any<string>(), Arg.Any<float[]?>(), Arg.Any<Guid?>(), Arg.Any<bool>(),
                Arg.Any<IEnumerable<string>?>(), Arg.Any<bool>(), Arg.Any<DateTime?>(), Arg.Any<DateTime?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SearchResultItem { KnowledgeId = ordItemId, Title = "Ord", Content = "plain", Score = 0.9 },
                new SearchResultItem { KnowledgeId = cryptoItemId, Title = "Crypto", Content = "LEAK_CRYPTO", Score = 0.99 },
                new SearchResultItem { KnowledgeId = siblingPlainItemId, Title = "Sibling", Content = "LEAK_SIBLING", Score = 0.98 },
                new SearchResultItem { KnowledgeId = sealedFileVaultItemId, Title = "SF", Content = "LEAK_SF", Score = 0.97 }
            ]);

        List<SearchResultItem>? askReceived = null;
        List<SearchResultItem>? chatReceived = null;
        var ai = Substitute.For<IOpenAIService>();
        ai.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([1f, 0f, 0f]);
        ai.AnswerQuestionAsync(Arg.Any<string>(), Arg.Any<List<SearchResultItem>>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.ArgAt<List<SearchResultItem>>(1);
                if (askReceived == null) askReceived = ctx;
                else chatReceived = ctx;
                return new AnswerResponse { Answer = "ok", SourceKnowledgeIds = ctx.Select(c => c.KnowledgeId).ToList() };
            });

        var facade = new SearchFacade(db, staleSearch, ai, Substitute.For<IStreamingOpenAIService>(), NullLogger<SearchFacade>.Instance);

        var searchRes = await facade.SearchKnowledgeAsync(queryToken, 10, null, true, new List<string>(), false, null, null, null, CancellationToken.None);
        Assert.Equal([ordItemId], searchRes.Items.Select(i => i.KnowledgeId).ToArray());

        await facade.AskQuestionAsync(queryToken, null, false, CancellationToken.None);
        Assert.NotNull(askReceived);
        Assert.Equal([ordItemId], askReceived!.Select(r => r.KnowledgeId).ToArray());

        await facade.ChatWithHistoryAsync(queryToken, null, null, false, 5, CancellationToken.None);
        Assert.NotNull(chatReceived);
        Assert.Equal([ordItemId], chatReceived!.Select(r => r.KnowledgeId).ToArray());

        var fpRes = await facade.SearchByFilePatternAsync($"*{queryToken}*", false, 20, CancellationToken.None);
        Assert.Equal([ordItemId], fpRes.Items!.Select(i => i.Id).ToArray());

        var tpRes = await facade.SearchByTitlePatternAsync($"*{queryToken}*", false, 20, CancellationToken.None);
        Assert.Equal([ordItemId], tpRes.Items!.Select(i => i.Id).ToArray());
    }

    // =========================================================================
    // Finding 7 (B4-R8-04): POST /api/admin/files/reprocess Custody & Scope
    // =========================================================================

    [Fact]
    public async Task B4_R8_04_AdminFilesReprocess_EnforcesActiveTenant_Scope_Custody_AndNoProtectedFilenameLeak()
    {
        var ordItemAId = Guid.NewGuid();
        var ordItemBId = Guid.NewGuid();
        var multiABItemId = Guid.NewGuid();
        var protVaultItemId = Guid.NewGuid();
        var sealedItemId = Guid.NewGuid();
        var recoveringItemId = Guid.NewGuid();
        var encItemId = Guid.NewGuid();

        var ordFileAId = Guid.NewGuid();
        var ordFileBId = Guid.NewGuid();
        var multiABFileId = Guid.NewGuid();
        var encFieldsFileId = Guid.NewGuid();
        var sealedFileId = Guid.NewGuid();
        var keyRefFileId = Guid.NewGuid();
        var sealedAttachFileId = Guid.NewGuid();
        var protVaultFileId = Guid.NewGuid();
        var sealedItemFileId = Guid.NewGuid();
        var recoveringItemFileId = Guid.NewGuid();
        var encItemFileId = Guid.NewGuid();

        var allFileIds = new[]
        {
            ordFileAId, ordFileBId, multiABFileId, encFieldsFileId, sealedFileId,
            keyRefFileId, sealedAttachFileId, protVaultFileId, sealedItemFileId, recoveringItemFileId, encItemFileId
        };
        using (var storageScope = _factory.Services.CreateScope())
        {
            var storage = storageScope.ServiceProvider.GetRequiredService<IFileStorageProvider>();
            foreach (var fid in allFileIds)
            {
                await storage.UploadAsync(_tenantAId, fid, new MemoryStream(Encoding.UTF8.GetBytes("sample")), "text/plain");
            }
        }

        using (var db = CreateDb(_tenantAId, _tenantAAdminUserId))
        using (db.BeginInactiveRecoveryImport())
        {
            db.KnowledgeItems.AddRange(
                new Knowledge { Id = ordItemAId, TenantId = _tenantAId, Title = "OrdA", Content = "a" },
                new Knowledge { Id = ordItemBId, TenantId = _tenantAId, Title = "OrdB", Content = "b" },
                new Knowledge { Id = multiABItemId, TenantId = _tenantAId, Title = "MultiAB", Content = "ab" },
                new Knowledge { Id = protVaultItemId, TenantId = _tenantAId, Title = "ProtV", Content = "pv" },
                new Knowledge { Id = sealedItemId, TenantId = _tenantAId, Title = "Sealed", Content = "s" },
                new Knowledge { Id = recoveringItemId, TenantId = _tenantAId, Title = "Rec", Content = "r", PortableRecoveryState = "suspended-release" },
                new Knowledge { Id = encItemId, TenantId = _tenantAId, Title = "Enc", Content = "e", EncryptedFieldsJson = "{\"fields\":{\"content\":\"c\"}}" });

            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = ordItemAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = ordItemBId, VaultId = _vaultBId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = multiABItemId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = multiABItemId, VaultId = _vaultBId, IsPrimary = false },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = protVaultItemId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = sealedItemId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = recoveringItemId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = encItemId, VaultId = _vaultAId, IsPrimary = true });

            db.ShSealedKnowledge.Add(new ShSealedKnowledge { Id = Guid.NewGuid(), TenantId = _tenantAId, KnowledgeId = sealedItemId, OriginalItemId = sealedItemId, Ciphertext = "cipher" });

            db.FileRecords.AddRange(
                new FileRecord { Id = ordFileAId, TenantId = _tenantAId, FileName = "ord-a.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = ordFileBId, TenantId = _tenantAId, FileName = "ord-b.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = multiABFileId, TenantId = _tenantAId, FileName = "multi-ab.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = encFieldsFileId, TenantId = _tenantAId, FileName = "TOP_SECRET_ENC_FILE.txt", ContentType = "text/plain", SizeBytes = 6, EncryptedFieldsJson = "{\"fields\":{\"fileName\":\"cipher\"}}" },
                new FileRecord { Id = sealedFileId, TenantId = _tenantAId, FileName = "sealed-file.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = keyRefFileId, TenantId = _tenantAId, FileName = "keyref-file.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = sealedAttachFileId, TenantId = _tenantAId, FileName = "sealed-att.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = protVaultFileId, TenantId = _tenantAId, FileName = "prot-vault.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = sealedItemFileId, TenantId = _tenantAId, FileName = "sealed-owner.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = recoveringItemFileId, TenantId = _tenantAId, FileName = "rec-owner.txt", ContentType = "text/plain", SizeBytes = 6 },
                new FileRecord { Id = encItemFileId, TenantId = _tenantAId, FileName = "enc-owner.txt", ContentType = "text/plain", SizeBytes = 6 });

            db.FileAttachments.AddRange(
                new FileAttachment { TenantId = _tenantAId, FileRecordId = ordFileAId, KnowledgeId = ordItemAId },
                new FileAttachment { TenantId = _tenantAId, FileRecordId = ordFileBId, KnowledgeId = ordItemBId },
                new FileAttachment { TenantId = _tenantAId, FileRecordId = multiABFileId, KnowledgeId = multiABItemId },
                new FileAttachment { TenantId = _tenantAId, FileRecordId = encFieldsFileId, KnowledgeId = ordItemAId },
                new FileAttachment { TenantId = _tenantAId, FileRecordId = protVaultFileId, KnowledgeId = protVaultItemId },
                new FileAttachment { TenantId = _tenantAId, FileRecordId = sealedItemFileId, KnowledgeId = sealedItemId },
                new FileAttachment { TenantId = _tenantAId, FileRecordId = recoveringItemFileId, KnowledgeId = recoveringItemId },
                new FileAttachment { TenantId = _tenantAId, FileRecordId = encItemFileId, KnowledgeId = encItemId });

            db.ShSealedFiles.Add(new ShSealedFile { Id = sealedFileId, TenantId = _tenantAId, OriginalFileId = sealedFileId, CryptoBindingId = Guid.NewGuid() });
            db.ShPayloadKeyReferences.Add(new ShPayloadKeyReference { Id = Guid.NewGuid(), TenantId = _tenantAId, OwnerKind = "file", OwnerId = keyRefFileId, Role = "content", ContextId = Guid.NewGuid() });
            db.ShSealedAttachments.Add(new ShSealedAttachment { Id = Guid.NewGuid(), TenantId = _tenantAId, FileRecordId = sealedAttachFileId, KnowledgeId = ordItemAId });
            await db.SaveChangesAsync();
        }

        // 1. Inactive tenant Admin -> 403 Forbidden
        using (var inactClient = CreateClient(_inactiveAdminCred))
        {
            var resp = await inactClient.PostAsJsonAsync("/api/admin/files/reprocess", new { maxCount = 100 });
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 2. Restricted Admin (writable ONLY on Vault A) -> extracts ONLY ordFileAId (never VaultB, never multiAB, never protected!)
        var extractedByRestricted = new List<Guid>();
        _mockExtractor.ExtractAsync(Arg.Any<FileRecord>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                extractedByRestricted.Add(ci.ArgAt<FileRecord>(0).Id);
                return new FileExtractionResult(true, "extracted-ordinary-text");
            });
        _mockEnrichmentWriter.ClearReceivedCalls();

        using (var rAdmin = CreateClient(_tenantARestrictedAdminCred))
        {
            var resp = await rAdmin.PostAsJsonAsync("/api/admin/files/reprocess", new { fileIds = allFileIds });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var rawBody = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("TOP_SECRET_ENC_FILE", rawBody);
        }
        Assert.Equal([ordFileAId], extractedByRestricted.ToArray());

        // 3. Sandboxed unrestricted Admin (pinned to Vault A) -> extracts ONLY ordFileAId!
        var extractedBySandbox = new List<Guid>();
        _mockExtractor.ExtractAsync(Arg.Any<FileRecord>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                extractedBySandbox.Add(ci.ArgAt<FileRecord>(0).Id);
                return new FileExtractionResult(true, "extracted-ordinary-text");
            });

        using (var sbAdmin = CreateClient(_tenantAAdminCred, sandboxVaultId: _vaultAId))
        {
            var resp = await sbAdmin.PostAsJsonAsync("/api/admin/files/reprocess", new { fileIds = allFileIds });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.Equal([ordFileAId], extractedBySandbox.ToArray());

        // 4. Unrestricted Admin -> extracts ONLY the 3 ordinary files (NEVER any of the 8 protected files!)
        var extractedByAdmin = new List<Guid>();
        _mockExtractor.ExtractAsync(Arg.Any<FileRecord>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                extractedByAdmin.Add(ci.ArgAt<FileRecord>(0).Id);
                return new FileExtractionResult(true, "extracted-ordinary-text");
            });
        _mockEnrichmentWriter.ClearReceivedCalls();

        using (var adminA = CreateClient(_tenantAAdminCred))
        {
            var resp = await adminA.PostAsJsonAsync("/api/admin/files/reprocess", new { fileIds = allFileIds });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var rawBody = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("TOP_SECRET_ENC_FILE", rawBody);
        }
        Assert.Equal(
            new[] { ordFileAId, ordFileBId, multiABFileId }.OrderBy(x => x).ToArray(),
            extractedByAdmin.OrderBy(x => x).ToArray());

        // Verify none of the protected items were enqueued for enrichment and none of the protected files had ExtractedText mutated
        await _mockEnrichmentWriter.DidNotReceive().EnqueueAsync(protVaultItemId, Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _mockEnrichmentWriter.DidNotReceive().EnqueueAsync(sealedItemId, Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _mockEnrichmentWriter.DidNotReceive().EnqueueAsync(recoveringItemId, Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _mockEnrichmentWriter.DidNotReceive().EnqueueAsync(encItemId, Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        using (var verify = CreateDb(_tenantAId))
        {
            foreach (var pfid in new[] { encFieldsFileId, sealedFileId, keyRefFileId, sealedAttachFileId, protVaultFileId, sealedItemFileId, recoveringItemFileId, encItemFileId })
            {
                var f = await verify.FileRecords.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == pfid);
                Assert.Null(f.ExtractedText);
            }
        }
    }

    // =========================================================================
    // Finding 8 (B4-R8-05): CloudShareEndpoints Ownership, Custody & Multi-Vault ACL
    // =========================================================================

    [Fact]
    public async Task B4_R8_05_CloudShareEndpoints_EnforcesShortCodeOwnership_ActiveTenant_Sandbox_Custody_AndMultiVaultWrite()
    {
        var dp = _factory.Services.GetRequiredService<IDataProtectionProvider>();
        var cloudCredMarker = $"ukz_r8_cloud_{Guid.NewGuid():N}";

        var itemAId = Guid.NewGuid();
        var itemBId = Guid.NewGuid();
        var multiABId = Guid.NewGuid();
        var unvaultedId = Guid.NewGuid();
        var inProtVaultId = Guid.NewGuid();
        var keyRefId = Guid.NewGuid();
        var inactiveItemId = Guid.NewGuid();

        using (var db = CreateDb(_tenantAId, _tenantAAdminUserId))
        {
            foreach (var tid in new[] { _tenantAId, _inactiveTenantId })
            {
                var protector = dp.CreateProtector("Knowz.SelfHosted.PlatformSync")
                    .CreateProtector($"Knowz.SelfHosted.PlatformSync.{tid}");
                db.PlatformConnections.Add(new PlatformConnection
                {
                    TenantId = tid,
                    PlatformApiUrl = "https://api.knowz.io",
                    ApiKeyProtected = protector.Protect(cloudCredMarker),
                    ApiKeyLast4 = "1234",
                    DisplayName = "Knowz Cloud",
                    CreatedByUserId = _tenantAAdminUserId,
                    LastTestStatus = PlatformConnectionTestStatus.Ok
                });
            }

            db.KnowledgeItems.AddRange(
                new Knowledge { Id = itemAId, TenantId = _tenantAId, Title = "Item A", Content = "plain A", PlatformData = CloudShareMetadata.AddShortCode(null, "ownCodeA1") },
                new Knowledge { Id = itemBId, TenantId = _tenantAId, Title = "Item B", Content = "plain B", PlatformData = CloudShareMetadata.AddShortCode(null, "victimCodeB2") },
                new Knowledge { Id = multiABId, TenantId = _tenantAId, Title = "Multi AB", Content = "plain AB", PlatformData = CloudShareMetadata.AddShortCode(null, "multiCodeAB3") },
                new Knowledge { Id = unvaultedId, TenantId = _tenantAId, Title = "Unvaulted", Content = "plain unvaulted" },
                new Knowledge { Id = inProtVaultId, TenantId = _tenantAId, Title = "InProt", Content = "plain in prot vault" },
                new Knowledge { Id = keyRefId, TenantId = _tenantAId, Title = "KeyRef", Content = "plain with key ref" },
                new Knowledge { Id = inactiveItemId, TenantId = _inactiveTenantId, Title = "Inactive", Content = "inactive", PlatformData = CloudShareMetadata.AddShortCode(null, "inactCode9") });

            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = itemAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = itemBId, VaultId = _vaultBId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = multiABId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = multiABId, VaultId = _vaultBId, IsPrimary = false },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = inProtVaultId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantAId, KnowledgeId = keyRefId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _inactiveTenantId, KnowledgeId = inactiveItemId, VaultId = _inactiveVaultId, IsPrimary = true });

            db.ShPayloadKeyReferences.Add(new ShPayloadKeyReference
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantAId,
                OwnerKind = "knowledge",
                OwnerId = keyRefId,
                Role = "body",
                ContextId = Guid.NewGuid()
            });

            await db.SaveChangesAsync();
        }

        _relayHandler.Requests.Clear();
        _relayHandler.Responder = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/v1/cloud-relay/shares")
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            shortCode = "createdA99",
                            shareUrl = "https://knowz.io/s/createdA99",
                            title = "Item A",
                            accessLevel = "Public",
                            pageLayout = "auto",
                            pagePalette = "auto",
                            isActive = true,
                            createdAt = DateTime.UtcNow,
                            pendingContributionCount = 0
                        }
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/contributions"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"success":true,"data":[{"id":"c1","shortCode":"ownCodeA1","kind":"comment","authorName":"Visitor","content":"Hello","createdAt":"2026-12-03T19:00:00Z","status":"Approved"}]}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/contributions/ack"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"success":true,"data":{"acked":1}}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        };

        // 1. ShortCode ownership mismatch: VaultA writer passing itemAId with victimCodeB2 (or wrong case) -> MUST reject without calling relay!
        using (var writerA = CreateClient(_tenantARestrictedWriterCred))
        {
            var spoofDel = await writerA.DeleteAsync($"/api/v1/cloud-shares/victimCodeB2?knowledgeId={itemAId}");
            Assert.True(spoofDel.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
                $"Spoofed DeleteShare must return 404/403, got {spoofDel.StatusCode}");

            var spoofPull = await writerA.PostAsJsonAsync("/api/v1/cloud-shares/victimCodeB2/pull-contributions",
                new PullCloudShareContributionsRequest(itemAId));
            Assert.True(spoofPull.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
                $"Spoofed PullContributions must return 404/403, got {spoofPull.StatusCode}");

            var caseMismatchPull = await writerA.PostAsJsonAsync("/api/v1/cloud-shares/OWNCODEA1/pull-contributions",
                new PullCloudShareContributionsRequest(itemAId));
            Assert.True(caseMismatchPull.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
                $"Case-mismatched PullContributions must return 404/403, got {caseMismatchPull.StatusCode}");

            // 2. Multi-vault .All write enforcement & unvaulted fail-closed
            var multiCreate = await writerA.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(multiABId));
            Assert.Equal(HttpStatusCode.Forbidden, multiCreate.StatusCode);

            var multiDel = await writerA.DeleteAsync($"/api/v1/cloud-shares/multiCodeAB3?knowledgeId={multiABId}");
            Assert.Equal(HttpStatusCode.Forbidden, multiDel.StatusCode);

            var multiPull = await writerA.PostAsJsonAsync("/api/v1/cloud-shares/multiCodeAB3/pull-contributions",
                new PullCloudShareContributionsRequest(multiABId));
            Assert.Equal(HttpStatusCode.Forbidden, multiPull.StatusCode);

            var unvaultedCreate = await writerA.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(unvaultedId));
            Assert.Equal(HttpStatusCode.Forbidden, unvaultedCreate.StatusCode);
        }

        // 3. Protected vault & ShPayloadKeyReferences rejected on CreateShare (even for unrestricted Admin!)
        using (var adminA = CreateClient(_tenantAAdminCred))
        {
            var protVaultCreate = await adminA.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(inProtVaultId));
            Assert.True(protVaultCreate.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict,
                $"Protected-vault CreateShare must return 400/409, got {protVaultCreate.StatusCode}");

            var keyRefCreate = await adminA.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(keyRefId));
            Assert.True(keyRefCreate.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict,
                $"KeyRef CreateShare must return 400/409, got {keyRefCreate.StatusCode}");
        }

        // 4. Sandboxed unrestricted Admin pinned to Vault A targeting Vault B / multi-vault / unvaulted -> 403
        using (var sbAdmin = CreateClient(_tenantAAdminCred, sandboxVaultId: _vaultAId))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(itemBId))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(multiABId))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(unvaultedId))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.DeleteAsync($"/api/v1/cloud-shares/victimCodeB2?knowledgeId={itemBId}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await sbAdmin.PostAsJsonAsync("/api/v1/cloud-shares/victimCodeB2/pull-contributions", new PullCloudShareContributionsRequest(itemBId))).StatusCode);
        }

        // 5. Inactive tenant -> 403 on Create, Delete, Pull
        using (var inactClient = CreateClient(_inactiveAdminCred))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await inactClient.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(inactiveItemId))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await inactClient.DeleteAsync($"/api/v1/cloud-shares/inactCode9?knowledgeId={inactiveItemId}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await inactClient.PostAsJsonAsync("/api/v1/cloud-shares/inactCode9/pull-contributions", new PullCloudShareContributionsRequest(inactiveItemId))).StatusCode);
        }

        // Zero outbound relay calls should have occurred for any of the denied/spoofed requests above!
        Assert.Empty(_relayHandler.Requests);

        // 6. Positive control: VaultA writer creates share, pulls ownCodeA1, and deletes ownCodeA1 on itemAId
        using (var writerA = CreateClient(_tenantARestrictedWriterCred))
        {
            var createOk = await writerA.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(itemAId));
            Assert.Equal(HttpStatusCode.Created, createOk.StatusCode);

            var pullOk = await writerA.PostAsJsonAsync("/api/v1/cloud-shares/ownCodeA1/pull-contributions",
                new PullCloudShareContributionsRequest(itemAId));
            Assert.Equal(HttpStatusCode.OK, pullOk.StatusCode);

            var delOk = await writerA.DeleteAsync($"/api/v1/cloud-shares/ownCodeA1?knowledgeId={itemAId}");
            Assert.Equal(HttpStatusCode.NoContent, delOk.StatusCode);
        }
    }

    // =========================================================================
    // Test helpers
    // =========================================================================

    private sealed class TestActor(Guid id) : IPortableActorProvider
    {
        public Guid? ActorId => id;
    }

    private sealed class ContextFactory(DbContextOptions<SelfHostedDbContext> options, ITenantProvider tenantProvider)
        : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenantProvider);
    }

    private sealed class RecordingRelayHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public Func<HttpRequestMessage, string?, HttpResponseMessage>? Responder { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            Requests.Add(request);
            return Responder != null
                ? Responder(request, body)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"success":true,"data":[]}""", Encoding.UTF8, "application/json")
                };
        }
    }
}
