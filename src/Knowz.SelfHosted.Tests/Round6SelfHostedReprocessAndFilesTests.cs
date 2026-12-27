using System.Net;
using System.Net.Http.Json;
using System.Text;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Round 6 Boundary 4 remediation tests for Self-Hosted API &amp; Application:
/// - B4-R6-03: POST /api/v1/knowledge/{id}/reprocess full-write RBAC, sandbox &amp; ordinary custody enforcement
/// - B4-R6-04: OrdinaryFileScope multi-vault .All write containment &amp; explicit !IsDeleted filtering
///             across OrdinaryFileScope and FileStorageService after nested IgnoreQueryFilters()
/// - B4-R6-06: POST /api/v1/vaults &amp; VaultService parentVaultId authorization, tenant isolation, and !IsDeleted check
/// </summary>
public sealed class Round6SelfHostedReprocessAndFilesTests : IDisposable
{
    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceKeyHeader = "X-Service-Key";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly IOpenAIService _ai = Substitute.For<IOpenAIService>();
    private readonly ISearchService _search = Substitute.For<ISearchService>();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r6_{Guid.NewGuid():N}");

    private readonly string _serviceKey = $"sh_svc_{Guid.NewGuid():N}";
    private readonly string _adminApiKey = $"ksh_admin_{Guid.NewGuid():N}";
    private readonly string _writerVaultAApiKey = $"ksh_writerA_{Guid.NewGuid():N}";
    private readonly string _readOnlyVaultAApiKey = $"ksh_roA_{Guid.NewGuid():N}";
    private readonly string _vaultCreatorNoAccessKey = $"ksh_creator_no_{Guid.NewGuid():N}";
    private readonly string _vaultCreatorReadOnlyKey = $"ksh_creator_ro_{Guid.NewGuid():N}";
    private readonly string _vaultCreatorWriteOnlyKey = $"ksh_creator_rw_{Guid.NewGuid():N}";
    private readonly string _vaultCreatorManageKey = $"ksh_creator_mgr_{Guid.NewGuid():N}";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();
    private readonly Guid _adminUserId = Guid.NewGuid();
    private readonly Guid _writerVaultAUserId = Guid.NewGuid();
    private readonly Guid _readOnlyVaultAUserId = Guid.NewGuid();
    private readonly Guid _vaultCreatorNoAccessUserId = Guid.NewGuid();
    private readonly Guid _vaultCreatorReadOnlyUserId = Guid.NewGuid();
    private readonly Guid _vaultCreatorWriteOnlyUserId = Guid.NewGuid();
    private readonly Guid _vaultCreatorManageUserId = Guid.NewGuid();

    // Vaults
    private readonly Guid _vaultAId = Guid.NewGuid();
    private readonly Guid _vaultBId = Guid.NewGuid();
    private readonly Guid _sealedVaultId = Guid.NewGuid();
    private readonly Guid _protectedVaultId = Guid.NewGuid();
    private readonly Guid _softDeletedVaultId = Guid.NewGuid();
    private readonly Guid _foreignTenantVaultId = Guid.NewGuid();

    // Knowledge items
    private readonly Guid _itemAId = Guid.NewGuid();
    private readonly Guid _multiVaultABId = Guid.NewGuid();
    private readonly Guid _unvaultedItemId = Guid.NewGuid();
    private readonly Guid _sealedItemId = Guid.NewGuid();
    private readonly Guid _recoveringItemId = Guid.NewGuid();
    private readonly Guid _encFieldsItemId = Guid.NewGuid();
    private readonly Guid _bodyKeyRefItemId = Guid.NewGuid();
    private readonly Guid _inProtectedVaultItemId = Guid.NewGuid();
    private readonly Guid _softDeletedKnowledgeId = Guid.NewGuid();
    private readonly Guid _itemInSoftDeletedVaultId = Guid.NewGuid();

    // Comments
    private readonly Guid _softDeletedCommentId = Guid.NewGuid();

    // Files
    private readonly Guid _liveFileAId = Guid.NewGuid();
    private readonly Guid _stagedWriterFileId = Guid.NewGuid();
    private readonly Guid _stagedAdminFileId = Guid.NewGuid();
    private readonly Guid _softDeletedFileId = Guid.NewGuid();
    private readonly Guid _fileOnDeletedKnowledgeId = Guid.NewGuid();
    private readonly Guid _fileOnDeletedCommentId = Guid.NewGuid();
    private readonly Guid _fileInDeletedVaultId = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;

    public Round6SelfHostedReprocessAndFilesTests()
    {
        var dbName = $"sh_r6_reprocess_files_{Guid.NewGuid():N}";
        _dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        _ai.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new float[] { 0.1f, 0.2f });

        var legacyKey = $"legacy_sh_{Guid.NewGuid():N}";
        var jwtSecret = $"synthetic-jwt-secret-{Guid.NewGuid():N}";

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fixture;");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("SelfHosted:ApiKey", legacyKey);
            builder.UseSetting("SelfHosted:JwtSecret", jwtSecret);
            builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
            builder.UseSetting("Storage:Local:RootPath", _directory);
            builder.UseSetting("MCP:ServiceKey", _serviceKey);

            builder.ConfigureServices(services =>
            {
                var background = services.SingleOrDefault(d => d.ImplementationType == typeof(EnrichmentBackgroundService));
                if (background != null) services.Remove(background);

                services.RemoveAll<IOpenAIService>();
                services.AddSingleton(_ai);
                services.RemoveAll<ISearchService>();
                services.AddSingleton(_search);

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

        SeedFixture();
    }

    private void SeedFixture()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.TenantId.Returns(_tenantId);
        using var db = new SelfHostedDbContext(_dbOptions, tenantProvider, new SeedActor(_adminUserId));

        db.Tenants.AddRange(
            new Tenant { Id = _tenantId, Name = "R6 Tenant", Slug = "r6-tenant", IsActive = true },
            new Tenant { Id = _otherTenantId, Name = "Foreign Tenant", Slug = "r6-foreign", IsActive = true });

        db.Users.AddRange(
            new User { Id = _adminUserId, TenantId = _tenantId, Username = "admin-r6", DisplayName = "Admin R6", ApiKey = _adminApiKey, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _writerVaultAUserId, TenantId = _tenantId, Username = "writerA-r6", DisplayName = "Writer A", ApiKey = _writerVaultAApiKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _readOnlyVaultAUserId, TenantId = _tenantId, Username = "roA-r6", DisplayName = "ReadOnly A", ApiKey = _readOnlyVaultAApiKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _vaultCreatorNoAccessUserId, TenantId = _tenantId, Username = "creator-no", ApiKey = _vaultCreatorNoAccessKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _vaultCreatorReadOnlyUserId, TenantId = _tenantId, Username = "creator-ro", ApiKey = _vaultCreatorReadOnlyKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _vaultCreatorWriteOnlyUserId, TenantId = _tenantId, Username = "creator-rw", ApiKey = _vaultCreatorWriteOnlyKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _vaultCreatorManageUserId, TenantId = _tenantId, Username = "creator-mgr", ApiKey = _vaultCreatorManageKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true });

        db.UserPermissions.AddRange(
            new UserPermissions { UserId = _adminUserId, TenantId = _tenantId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { UserId = _writerVaultAUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _readOnlyVaultAUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _vaultCreatorNoAccessUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = true },
            new UserPermissions { UserId = _vaultCreatorReadOnlyUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = true },
            new UserPermissions { UserId = _vaultCreatorWriteOnlyUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = true },
            new UserPermissions { UserId = _vaultCreatorManageUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = true });

        db.UserVaultAccess.AddRange(
            new UserVaultAccess { TenantId = _tenantId, UserId = _writerVaultAUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanDelete = true },
            new UserVaultAccess { TenantId = _tenantId, UserId = _writerVaultAUserId, VaultId = _softDeletedVaultId, CanRead = true, CanWrite = true, CanDelete = true },
            new UserVaultAccess { TenantId = _tenantId, UserId = _readOnlyVaultAUserId, VaultId = _vaultAId, CanRead = true, CanWrite = false, CanDelete = false },
            new UserVaultAccess { TenantId = _tenantId, UserId = _vaultCreatorReadOnlyUserId, VaultId = _vaultAId, CanRead = true, CanWrite = false, CanManage = false },
            new UserVaultAccess { TenantId = _tenantId, UserId = _vaultCreatorWriteOnlyUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanManage = false },
            new UserVaultAccess { TenantId = _tenantId, UserId = _vaultCreatorManageUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanManage = true });

        db.Vaults.AddRange(
            new Vault { Id = _vaultAId, TenantId = _tenantId, Name = "Vault A", IsDefault = true },
            new Vault { Id = _vaultBId, TenantId = _tenantId, Name = "Vault B" },
            new Vault { Id = _sealedVaultId, TenantId = _tenantId, Name = "Sealed Vault" },
            new Vault { Id = _protectedVaultId, TenantId = _tenantId, Name = "Protected Vault" },
            new Vault { Id = _softDeletedVaultId, TenantId = _tenantId, Name = "SoftDeleted Vault", IsDeleted = true },
            new Vault { Id = _foreignTenantVaultId, TenantId = _otherTenantId, Name = "Foreign Tenant Vault" });

        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            DestinationVaultId = _protectedVaultId,
            PortableCryptoContextId = Guid.NewGuid(),
            IsPrimaryWriteContext = true
        });

        using (db.BeginInactiveRecoveryImport())
        {
            db.KnowledgeItems.AddRange(
                new Knowledge { Id = _itemAId, TenantId = _tenantId, Title = "Ordinary A", Content = "Ordinary A body" },
                new Knowledge { Id = _multiVaultABId, TenantId = _tenantId, Title = "MultiVault AB", Content = "MultiVault AB body" },
                new Knowledge { Id = _unvaultedItemId, TenantId = _tenantId, Title = "Unvaulted", Content = "Unvaulted body" },
                new Knowledge { Id = _sealedItemId, TenantId = _tenantId, Title = "Sealed", Content = "Sealed body" },
                new Knowledge { Id = _recoveringItemId, TenantId = _tenantId, Title = "Recovering", Content = "Recovering body", PortableRecoveryState = "source-provider-required" },
                new Knowledge { Id = _encFieldsItemId, TenantId = _tenantId, Title = "EncFields", Content = "LEAK_ENCFIELDS_BODY", EncryptedFieldsJson = "{\"fields\":{\"content\":\"cipher\"}}" },
                new Knowledge { Id = _bodyKeyRefItemId, TenantId = _tenantId, Title = "BodyKeyRef", Content = "LEAK_BODYKEYREF_BODY" },
                new Knowledge { Id = _inProtectedVaultItemId, TenantId = _tenantId, Title = "InProtectedVault", Content = "LEAK_PROTECTED_VAULT_BODY" },
                new Knowledge { Id = _softDeletedKnowledgeId, TenantId = _tenantId, Title = "SoftDeleted Knowledge", Content = "Deleted body", IsDeleted = true },
                new Knowledge { Id = _itemInSoftDeletedVaultId, TenantId = _tenantId, Title = "In Deleted Vault", Content = "Deleted vault item" });

            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _itemAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _multiVaultABId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _multiVaultABId, VaultId = _vaultBId, IsPrimary = false },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _sealedItemId, VaultId = _sealedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _recoveringItemId, VaultId = _sealedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _encFieldsItemId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _bodyKeyRefItemId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _inProtectedVaultItemId, VaultId = _protectedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _softDeletedKnowledgeId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _itemInSoftDeletedVaultId, VaultId = _softDeletedVaultId, IsPrimary = true });

            db.ShSealedKnowledge.Add(new ShSealedKnowledge
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                KnowledgeId = _sealedItemId,
                OriginalItemId = _sealedItemId,
                Ciphertext = "ciphertext"
            });

            db.ShPayloadKeyReferences.Add(new ShPayloadKeyReference
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                OwnerKind = "knowledge",
                OwnerId = _bodyKeyRefItemId,
                Role = "body",
                ContextId = Guid.NewGuid()
            });

            db.Comments.Add(new KnowledgeComment
            {
                Id = _softDeletedCommentId,
                TenantId = _tenantId,
                KnowledgeId = _itemAId,
                Body = "Soft-deleted comment",
                IsDeleted = true
            });

            db.FileRecords.AddRange(
                new FileRecord { Id = _liveFileAId, TenantId = _tenantId, FileName = "live-a.txt", ContentType = "text/plain", SizeBytes = 4 },
                new FileRecord { Id = _stagedWriterFileId, TenantId = _tenantId, FileName = "staged-writer.txt", ContentType = "text/plain", SizeBytes = 4, StagedByUserId = _writerVaultAUserId },
                new FileRecord { Id = _stagedAdminFileId, TenantId = _tenantId, FileName = "staged-admin.txt", ContentType = "text/plain", SizeBytes = 4, StagedByUserId = _adminUserId },
                new FileRecord { Id = _softDeletedFileId, TenantId = _tenantId, FileName = "LEAK_SOFTDEL_FILE.txt", ContentType = "text/plain", SizeBytes = 4, IsDeleted = true, StagedByUserId = _adminUserId },
                new FileRecord { Id = _fileOnDeletedKnowledgeId, TenantId = _tenantId, FileName = "LEAK_DEL_KNOWLEDGE_FILE.txt", ContentType = "text/plain", SizeBytes = 4 },
                new FileRecord { Id = _fileOnDeletedCommentId, TenantId = _tenantId, FileName = "LEAK_DEL_COMMENT_FILE.txt", ContentType = "text/plain", SizeBytes = 4 },
                new FileRecord { Id = _fileInDeletedVaultId, TenantId = _tenantId, FileName = "LEAK_DEL_VAULT_FILE.txt", ContentType = "text/plain", SizeBytes = 4 });

            db.FileAttachments.AddRange(
                new FileAttachment { TenantId = _tenantId, FileRecordId = _liveFileAId, KnowledgeId = _itemAId },
                new FileAttachment { TenantId = _tenantId, FileRecordId = _softDeletedFileId, KnowledgeId = _itemAId },
                new FileAttachment { TenantId = _tenantId, FileRecordId = _fileOnDeletedKnowledgeId, KnowledgeId = _softDeletedKnowledgeId },
                new FileAttachment { TenantId = _tenantId, FileRecordId = _fileOnDeletedCommentId, CommentId = _softDeletedCommentId },
                new FileAttachment { TenantId = _tenantId, FileRecordId = _fileInDeletedVaultId, KnowledgeId = _itemInSoftDeletedVaultId });

            db.SaveChanges();
        }

        // Write backing bytes on disk for download tests
        var tenantDir = Path.Combine(_directory, _tenantId.ToString());
        Directory.CreateDirectory(tenantDir);
        foreach (var fid in new[] { _liveFileAId, _softDeletedFileId, _fileOnDeletedKnowledgeId, _fileOnDeletedCommentId, _fileInDeletedVaultId })
        {
            File.WriteAllText(Path.Combine(tenantDir, fid.ToString()), $"bytes-{fid}");
        }
    }

    private HttpClient CreateClient(string apiKey, Guid? sandboxVaultId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        if (sandboxVaultId.HasValue)
        {
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
            client.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceKey);
        }
        return client;
    }

    // ==================== B4-R6-03: POST /api/v1/knowledge/{id}/reprocess ====================

    [Fact]
    public async Task B4_R6_03_ReprocessEndpoint_EnforcesWriteRbacMultiVaultAllUnvaultedAndSandbox()
    {
        _ai.ClearReceivedCalls();
        _search.ClearReceivedCalls();

        // 1. Read-only user on Vault A cannot reprocess Vault A item
        using (var roClient = CreateClient(_readOnlyVaultAApiKey))
        {
            var resp = await roClient.PostAsync($"/api/v1/knowledge/{_itemAId}/reprocess", null);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 2. Writer on Vault A (no access to Vault B) cannot reprocess multi-vault [Vault A, Vault B] item
        using (var writerClient = CreateClient(_writerVaultAApiKey))
        {
            var multiResp = await writerClient.PostAsync($"/api/v1/knowledge/{_multiVaultABId}/reprocess", null);
            Assert.Equal(HttpStatusCode.Forbidden, multiResp.StatusCode);

            // 3. Restricted user cannot reprocess unvaulted item
            var unvaultedResp = await writerClient.PostAsync($"/api/v1/knowledge/{_unvaultedItemId}/reprocess", null);
            Assert.Equal(HttpStatusCode.Forbidden, unvaultedResp.StatusCode);
        }

        // 4. Sandboxed Admin pinned to Vault A cannot reprocess [Vault A, Vault B] or unvaulted item
        using (var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId))
        {
            var multiResp = await sandboxAdmin.PostAsync($"/api/v1/knowledge/{_multiVaultABId}/reprocess", null);
            Assert.Equal(HttpStatusCode.Forbidden, multiResp.StatusCode);

            var unvaultedResp = await sandboxAdmin.PostAsync($"/api/v1/knowledge/{_unvaultedItemId}/reprocess", null);
            Assert.Equal(HttpStatusCode.Forbidden, unvaultedResp.StatusCode);
        }

        Assert.Empty(_ai.ReceivedCalls());
        Assert.Empty(_search.ReceivedCalls());

        // Positive control: Writer on Vault A can reprocess ordinary Vault A item
        using (var writerClient = CreateClient(_writerVaultAApiKey))
        {
            var okResp = await writerClient.PostAsync($"/api/v1/knowledge/{_itemAId}/reprocess", null);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        }
    }

    [Fact]
    public async Task B4_R6_03_Reprocess_BlocksAllProtectedCustodyStates_BeforeDeleteEmbedIndexOrEnqueue()
    {
        _ai.ClearReceivedCalls();
        _search.ClearReceivedCalls();

        using var adminClient = CreateClient(_adminApiKey);
        var protectedIds = new[]
        {
            _sealedItemId,
            _recoveringItemId,
            _encFieldsItemId,
            _bodyKeyRefItemId,
            _inProtectedVaultItemId
        };

        foreach (var id in protectedIds)
        {
            var resp = await adminClient.PostAsync($"/api/v1/knowledge/{id}/reprocess", null);
            Assert.True(
                resp.StatusCode == HttpStatusCode.Conflict || resp.StatusCode == HttpStatusCode.NotFound,
                $"Protected item {id} must be rejected with 409 (or 404 for inactive recovery), got {(int)resp.StatusCode}");
        }

        // ZERO external embedding calls, ZERO search delete/index calls, ZERO enrichment outbox entries!
        Assert.Empty(_ai.ReceivedCalls());
        Assert.Empty(_search.ReceivedCalls());

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.TenantId.Returns(_tenantId);
        using var db = new SelfHostedDbContext(_dbOptions, tenantProvider);
        var enqueuedProtected = await db.EnrichmentOutbox
            .Where(e => protectedIds.Contains(e.KnowledgeId))
            .ToListAsync();
        Assert.Empty(enqueuedProtected);
    }

    // ==================== B4-R6-04: OrdinaryFileScope & FileStorageService ====================

    [Fact]
    public async Task B4_R6_04_OrdinaryFileScope_EnforcesAllVaultContainmentOnWriteAndSandboxAttach()
    {
        // 1. Writer on Vault A (no access to Vault B) trying to attach staged file to [Vault A, Vault B] MUST fail
        using (var writerClient = CreateClient(_writerVaultAApiKey))
        {
            var multiAttach = await writerClient.PostAsJsonAsync(
                $"/api/v1/knowledge/{_multiVaultABId}/attachments/",
                new { fileRecordId = _stagedWriterFileId });
            Assert.Equal(HttpStatusCode.NotFound, multiAttach.StatusCode);

            // Positive control: single-vault Vault A item succeeds
            var singleAttach = await writerClient.PostAsJsonAsync(
                $"/api/v1/knowledge/{_itemAId}/attachments/",
                new { fileRecordId = _stagedWriterFileId });
            Assert.Equal(HttpStatusCode.Created, singleAttach.StatusCode);
        }

        // 2. Sandboxed Admin pinned to Vault A trying to attach staged file to [Vault A, Vault B] MUST fail
        using (var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId))
        {
            var sandboxMultiAttach = await sandboxAdmin.PostAsJsonAsync(
                $"/api/v1/knowledge/{_multiVaultABId}/attachments/",
                new { fileRecordId = _stagedAdminFileId });
            Assert.Equal(HttpStatusCode.NotFound, sandboxMultiAttach.StatusCode);
        }
    }

    [Fact]
    public async Task B4_R6_04_OrdinaryFileScopeAndFileStorageService_ExcludeSoftDeletedFilesKnowledgeCommentsAndVaults()
    {
        using var adminClient = CreateClient(_adminApiKey);

        var list = await adminClient.GetFromJsonAsync<FileListResponse>("/api/v1/files/?pageSize=50");
        Assert.NotNull(list);
        var listedIds = list!.Items.Select(i => i.Id).ToHashSet();

        Assert.Contains(_liveFileAId, listedIds);
        Assert.DoesNotContain(_softDeletedFileId, listedIds);
        Assert.DoesNotContain(_fileOnDeletedKnowledgeId, listedIds);
        Assert.DoesNotContain(_fileOnDeletedCommentId, listedIds);
        Assert.DoesNotContain(_fileInDeletedVaultId, listedIds);

        foreach (var forbiddenFileId in new[]
                 {
                     _softDeletedFileId,
                     _fileOnDeletedKnowledgeId,
                     _fileOnDeletedCommentId,
                     _fileInDeletedVaultId
                 })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await adminClient.GetAsync($"/api/v1/files/{forbiddenFileId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await adminClient.GetAsync($"/api/v1/files/{forbiddenFileId}/download-url")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await adminClient.GetAsync($"/api/v1/files/{forbiddenFileId}/download")).StatusCode);
        }
    }

    // ==================== B4-R6-06: POST /api/v1/vaults Parent Vault Authorization & Tenant Verification ====================

    [Fact]
    public async Task B4_R6_06_CreateVault_EnforcesParentVaultAuthorizationTenantIsolationAndNotDeleted()
    {
        // 1. Restricted user with CanCreateVaults=true and NO access to Vault A -> 403
        using (var noAccessClient = CreateClient(_vaultCreatorNoAccessKey))
        {
            var resp = await noAccessClient.PostAsJsonAsync("/api/v1/vaults", new
            {
                name = "Unauthorized Child 1",
                parentVaultId = _vaultAId.ToString()
            });
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 2. Restricted user with CanCreateVaults=true and Read-Only access to Vault A -> 403
        using (var roClient = CreateClient(_vaultCreatorReadOnlyKey))
        {
            var resp = await roClient.PostAsJsonAsync("/api/v1/vaults", new
            {
                name = "Unauthorized Child 2",
                parentVaultId = _vaultAId.ToString()
            });
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 3. Restricted user with CanCreateVaults=true and Write (but NOT Manage) on Vault A -> 403
        using (var rwClient = CreateClient(_vaultCreatorWriteOnlyKey))
        {
            var resp = await rwClient.PostAsJsonAsync("/api/v1/vaults", new
            {
                name = "Unauthorized Child 3",
                parentVaultId = _vaultAId.ToString()
            });
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // 4. Restricted user with CanCreateVaults=true AND CanManage=true on Vault A -> 201 Created
        using (var mgrClient = CreateClient(_vaultCreatorManageKey))
        {
            var resp = await mgrClient.PostAsJsonAsync("/api/v1/vaults", new
            {
                name = "Authorized Child",
                parentVaultId = _vaultAId.ToString()
            });
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        }

        // 5. Admin passing cross-tenant, soft-deleted, nonexistent, or malformed parentVaultId -> 404 / 400
        using (var adminClient = CreateClient(_adminApiKey))
        {
            var foreignResp = await adminClient.PostAsJsonAsync("/api/v1/vaults", new
            {
                name = "Cross-Tenant Child",
                parentVaultId = _foreignTenantVaultId.ToString()
            });
            Assert.Equal(HttpStatusCode.NotFound, foreignResp.StatusCode);

            var deletedResp = await adminClient.PostAsJsonAsync("/api/v1/vaults", new
            {
                name = "Soft-Deleted Parent Child",
                parentVaultId = _softDeletedVaultId.ToString()
            });
            Assert.Equal(HttpStatusCode.NotFound, deletedResp.StatusCode);

            var missingResp = await adminClient.PostAsJsonAsync("/api/v1/vaults", new
            {
                name = "Missing Parent Child",
                parentVaultId = Guid.NewGuid().ToString()
            });
            Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);

            var malformedResp = await adminClient.PostAsJsonAsync("/api/v1/vaults", new
            {
                name = "Malformed Parent Child",
                parentVaultId = "not-a-guid"
            });
            Assert.Equal(HttpStatusCode.BadRequest, malformedResp.StatusCode);
        }

        // 6. Direct VaultService.CreateVaultAsync defense-in-depth rejects foreign & deleted parentVaultId
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.TenantId.Returns(_tenantId);
        using var db = new SelfHostedDbContext(_dbOptions, tenantProvider);
        var vaultSvc = new VaultService(
            new SelfHostedRepository<Vault>(db),
            db,
            tenantProvider,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<VaultService>.Instance);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            vaultSvc.CreateVaultAsync("Direct Foreign Child", null, _foreignTenantVaultId.ToString(), null, CancellationToken.None));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            vaultSvc.CreateVaultAsync("Direct Deleted Child", null, _softDeletedVaultId.ToString(), null, CancellationToken.None));
    }

    private sealed class SeedActor(Guid actorId) : IPortableActorProvider
    {
        public Guid? ActorId => actorId;
    }

    private sealed class ContextFactory(
        DbContextOptions<SelfHostedDbContext> options,
        ITenantProvider tenantProvider,
        IPortableActorProvider? actorProvider = null) : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenantProvider, actorProvider);
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}
