using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.Core.Models;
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
/// Round 5 Boundary 4 remediation tests for Self-Hosted API &amp; Application:
/// - B4-R5-04: Knowledge relationships RBAC/sandbox/custody, enrichment-status/re-enrich/re-enrich-all,
///   creators scoping, default-vault create fallback, batch-move unvaulted/multi-vault,
///   multi-vault .All write/delete, Inbox IDOR/sandbox/convert fallback, audit-logs admin/sandbox,
///   Comments &amp; Versions .All/unvaulted enforcement.
/// - B4-R5-05: TopicService &amp; EntityService ordinary custody filtering + EntityEndpoints &amp; TagEndpoints
///   sandbox &amp; write/admin RBAC guards.
/// </summary>
public sealed class Round5SelfHostedEndpointsRbacTests : IDisposable
{
    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceKeyHeader = "X-Service-Key";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly IOpenAIService _ai = Substitute.For<IOpenAIService>();
    private readonly ISearchService _search = Substitute.For<ISearchService>();
    private readonly IContentAmendmentService _amendment = Substitute.For<IContentAmendmentService>();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r5_{Guid.NewGuid():N}");

    private readonly string _serviceKey = $"sh_svc_{Guid.NewGuid():N}";
    private readonly string _adminApiKey = $"ksh_admin_{Guid.NewGuid():N}";
    private readonly string _writerVaultAApiKey = $"ksh_writerA_{Guid.NewGuid():N}";
    private readonly string _readOnlyVaultAApiKey = $"ksh_roA_{Guid.NewGuid():N}";
    private readonly string _otherUserApiKey = $"ksh_other_{Guid.NewGuid():N}";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _adminUserId = Guid.NewGuid();
    private readonly Guid _writerVaultAUserId = Guid.NewGuid();
    private readonly Guid _readOnlyVaultAUserId = Guid.NewGuid();
    private readonly Guid _otherUserId = Guid.NewGuid();
    private readonly Guid _secretCreatorUserId = Guid.NewGuid();
    private readonly Guid _protectedCreatorUserId = Guid.NewGuid();

    // Vaults
    private readonly Guid _defaultVaultId = Guid.NewGuid();
    private readonly Guid _vaultAId = Guid.NewGuid();
    private readonly Guid _vaultBId = Guid.NewGuid();
    private readonly Guid _sealedVaultId = Guid.NewGuid();
    private readonly Guid _protectedVaultId = Guid.NewGuid();

    // Knowledge items
    private readonly Guid _itemA1Id = Guid.NewGuid();
    private readonly Guid _itemA2Id = Guid.NewGuid();
    private readonly Guid _itemBId = Guid.NewGuid();
    private readonly Guid _multiVaultABId = Guid.NewGuid();
    private readonly Guid _unvaultedItemId = Guid.NewGuid();
    private readonly Guid _sealedItemInAId = Guid.NewGuid();
    private readonly Guid _recoveringItemInAId = Guid.NewGuid();
    private readonly Guid _encFieldsItemInAId = Guid.NewGuid();
    private readonly Guid _bodyKeyRefItemInAId = Guid.NewGuid();
    private readonly Guid _itemInProtectedVaultId = Guid.NewGuid();

    // Relationships
    private readonly Guid _relA1ToA2Id = Guid.NewGuid();
    private readonly Guid _relA1ToBId = Guid.NewGuid();
    private readonly Guid _relA1ToSealedId = Guid.NewGuid();
    private readonly Guid _relA1ToProtectedVaultId = Guid.NewGuid();

    // Comments & versions
    private readonly Guid _commentOnMultiVaultId = Guid.NewGuid();
    private readonly Guid _commentOnUnvaultedId = Guid.NewGuid();

    // Inbox items
    private readonly Guid _inboxOwnedByWriterAId = Guid.NewGuid();
    private readonly Guid _inboxOwnedByOtherId = Guid.NewGuid();

    // Topics & entities & tags
    private readonly Guid _topicOrdinaryAId = Guid.NewGuid();
    private readonly Guid _topicProtectedOnlyId = Guid.NewGuid();
    private readonly Guid _topicMixedId = Guid.NewGuid();

    private readonly Guid _personOrdinaryAId = Guid.NewGuid();
    private readonly Guid _personSealedOnlyId = Guid.NewGuid();
    private readonly Guid _personProtectedVaultId = Guid.NewGuid();
    private readonly Guid _locationOrdinaryAId = Guid.NewGuid();
    private readonly Guid _locationRecoveringOnlyId = Guid.NewGuid();
    private readonly Guid _eventOrdinaryAId = Guid.NewGuid();
    private readonly Guid _eventEncFieldsOnlyId = Guid.NewGuid();

    private readonly Guid _tagVaultAId = Guid.NewGuid();
    private readonly Guid _tagVaultBOnlyId = Guid.NewGuid();
    private readonly Guid _tagSealedOnlyId = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;

    public Round5SelfHostedEndpointsRbacTests()
    {
        var dbName = $"sh_r5_rbac_{Guid.NewGuid():N}";
        _dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        _ai.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new float[] { 0.1f, 0.2f });
        _amendment.ApplyContentUpdateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("Amended content");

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
            builder.UseSetting("Inbox:VisibilityScope", "PerUser");

            builder.ConfigureServices(services =>
            {
                var background = services.SingleOrDefault(d => d.ImplementationType == typeof(EnrichmentBackgroundService));
                if (background != null) services.Remove(background);

                services.RemoveAll<IOpenAIService>();
                services.AddSingleton(_ai);
                services.RemoveAll<ISearchService>();
                services.AddSingleton(_search);
                services.RemoveAll<IContentAmendmentService>();
                services.AddSingleton(_amendment);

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

        db.Tenants.Add(new Tenant { Id = _tenantId, Name = "R5 Tenant", Slug = "r5-tenant", IsActive = true });

        db.Users.AddRange(
            new User { Id = _adminUserId, TenantId = _tenantId, Username = "admin-r5", DisplayName = "Admin R5", ApiKey = _adminApiKey, PasswordHash = "unused", Role = UserRole.Admin, IsActive = true },
            new User { Id = _writerVaultAUserId, TenantId = _tenantId, Username = "writerA-r5", DisplayName = "Writer Vault A", ApiKey = _writerVaultAApiKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _readOnlyVaultAUserId, TenantId = _tenantId, Username = "roA-r5", DisplayName = "ReadOnly Vault A", ApiKey = _readOnlyVaultAApiKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _otherUserId, TenantId = _tenantId, Username = "other-r5", DisplayName = "Other User", ApiKey = _otherUserApiKey, PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _secretCreatorUserId, TenantId = _tenantId, Username = "secret-creator", DisplayName = "LEAK_SECRET_CREATOR_B", PasswordHash = "unused", Role = UserRole.User, IsActive = true },
            new User { Id = _protectedCreatorUserId, TenantId = _tenantId, Username = "protected-creator", DisplayName = "LEAK_PROTECTED_CREATOR", PasswordHash = "unused", Role = UserRole.User, IsActive = true });

        db.UserPermissions.AddRange(
            new UserPermissions { UserId = _adminUserId, TenantId = _tenantId, HasAllVaultsAccess = true, CanCreateVaults = true },
            new UserPermissions { UserId = _writerVaultAUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _readOnlyVaultAUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = false },
            new UserPermissions { UserId = _otherUserId, TenantId = _tenantId, HasAllVaultsAccess = false, CanCreateVaults = false });

        // WriterVaultA: RW+D on VaultA ONLY; NO access to DefaultVault or VaultB.
        // ReadOnlyVaultA: Read-only on VaultA AND DefaultVault; NO write anywhere.
        // OtherUser: RW on VaultB ONLY.
        db.UserVaultAccess.AddRange(
            new UserVaultAccess { TenantId = _tenantId, UserId = _writerVaultAUserId, VaultId = _vaultAId, CanRead = true, CanWrite = true, CanDelete = true },
            new UserVaultAccess { TenantId = _tenantId, UserId = _readOnlyVaultAUserId, VaultId = _vaultAId, CanRead = true, CanWrite = false, CanDelete = false },
            new UserVaultAccess { TenantId = _tenantId, UserId = _readOnlyVaultAUserId, VaultId = _defaultVaultId, CanRead = true, CanWrite = false, CanDelete = false },
            new UserVaultAccess { TenantId = _tenantId, UserId = _otherUserId, VaultId = _vaultBId, CanRead = true, CanWrite = true, CanDelete = true });

        db.Vaults.AddRange(
            new Vault { Id = _defaultVaultId, TenantId = _tenantId, Name = "Default Restricted Vault", IsDefault = true },
            new Vault { Id = _vaultAId, TenantId = _tenantId, Name = "Vault A" },
            new Vault { Id = _vaultBId, TenantId = _tenantId, Name = "Vault B Secret" },
            new Vault { Id = _sealedVaultId, TenantId = _tenantId, Name = "Sealed Items Vault" },
            new Vault { Id = _protectedVaultId, TenantId = _tenantId, Name = "Protected Crypto Vault" });

        // Mark _protectedVaultId via ShVaultCryptoContextLinks
        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            DestinationVaultId = _protectedVaultId,
            PortableCryptoContextId = Guid.NewGuid(),
            IsPrimaryWriteContext = true
        });

        // Topics
        db.Topics.AddRange(
            new Topic { Id = _topicOrdinaryAId, TenantId = _tenantId, Name = "Ordinary Topic A" },
            new Topic { Id = _topicProtectedOnlyId, TenantId = _tenantId, Name = "LEAK_PROTECTED_ONLY_TOPIC" },
            new Topic { Id = _topicMixedId, TenantId = _tenantId, Name = "Mixed Custody Topic" });

        // Tags
        var tagA = new Tag { Id = _tagVaultAId, TenantId = _tenantId, Name = "ordinary-tag-a" };
        var tagB = new Tag { Id = _tagVaultBOnlyId, TenantId = _tenantId, Name = "LEAK_VAULT_B_ONLY_TAG" };
        var tagSealed = new Tag { Id = _tagSealedOnlyId, TenantId = _tenantId, Name = "LEAK_SEALED_ONLY_TAG" };
        db.Tags.AddRange(tagA, tagB, tagSealed);

        // Knowledge items
        var itemA1 = new Knowledge { Id = _itemA1Id, TenantId = _tenantId, Title = "Ordinary A1", Content = "Ordinary A1 body", CreatedByUserId = _writerVaultAUserId, TopicId = _topicOrdinaryAId };
        itemA1.Tags.Add(tagA);
        var itemA2 = new Knowledge { Id = _itemA2Id, TenantId = _tenantId, Title = "Ordinary A2", Content = "Ordinary A2 body", CreatedByUserId = _writerVaultAUserId, TopicId = _topicMixedId };
        var itemB = new Knowledge { Id = _itemBId, TenantId = _tenantId, Title = "LEAK_VAULT_B_TITLE", Content = "Vault B secret", CreatedByUserId = _secretCreatorUserId };
        itemB.Tags.Add(tagB);
        var multiVault = new Knowledge { Id = _multiVaultABId, TenantId = _tenantId, Title = "MultiVault AB", Content = "MultiVault AB body", CreatedByUserId = _adminUserId };
        var unvaulted = new Knowledge { Id = _unvaultedItemId, TenantId = _tenantId, Title = "Unvaulted Item", Content = "Unvaulted body", CreatedByUserId = _adminUserId };
        var sealedInA = new Knowledge { Id = _sealedItemInAId, TenantId = _tenantId, Title = "LEAK_SEALED_TITLE", Content = "Sealed placeholder", CreatedByUserId = _protectedCreatorUserId, TopicId = _topicProtectedOnlyId };
        sealedInA.Tags.Add(tagSealed);
        var recoveringInA = new Knowledge { Id = _recoveringItemInAId, TenantId = _tenantId, Title = "LEAK_RECOVERING_TITLE", Content = "Recovering placeholder", PortableRecoveryState = "source-provider-required", TopicId = _topicMixedId };
        var encFieldsInA = new Knowledge { Id = _encFieldsItemInAId, TenantId = _tenantId, Title = "LEAK_ENCFIELDS_TITLE", Content = "EncFields body", EncryptedFieldsJson = "{\"fields\":{\"content\":\"cipher\"}}", TopicId = _topicProtectedOnlyId };
        var bodyKeyRefInA = new Knowledge { Id = _bodyKeyRefItemInAId, TenantId = _tenantId, Title = "LEAK_BODYKEYREF_TITLE", Content = "KeyRef body", TopicId = _topicProtectedOnlyId };
        var inProtectedVault = new Knowledge { Id = _itemInProtectedVaultId, TenantId = _tenantId, Title = "LEAK_PROTECTED_VAULT_TITLE", Content = "Protected vault body", TopicId = _topicProtectedOnlyId };

        using (db.BeginInactiveRecoveryImport())
        {
            db.KnowledgeItems.AddRange(itemA1, itemA2, itemB, multiVault, unvaulted, sealedInA, recoveringInA, encFieldsInA, bodyKeyRefInA, inProtectedVault);
            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _itemA1Id, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _itemA2Id, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _itemBId, VaultId = _vaultBId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _multiVaultABId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _multiVaultABId, VaultId = _vaultBId, IsPrimary = false },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _sealedItemInAId, VaultId = _sealedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _recoveringItemInAId, VaultId = _sealedVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _encFieldsItemInAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _bodyKeyRefItemInAId, VaultId = _vaultAId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _itemInProtectedVaultId, VaultId = _protectedVaultId, IsPrimary = true });

            db.ShSealedKnowledge.Add(new ShSealedKnowledge
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                KnowledgeId = _sealedItemInAId,
                OriginalItemId = _sealedItemInAId,
                Ciphertext = "ciphertext"
            });

            db.ShPayloadKeyReferences.Add(new ShPayloadKeyReference
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                OwnerKind = "knowledge",
                OwnerId = _bodyKeyRefItemInAId,
                Role = "body",
                ContextId = Guid.NewGuid()
            });

            // Relationships
            db.KnowledgeRelationships.AddRange(
                new KnowledgeRelationship { Id = _relA1ToA2Id, TenantId = _tenantId, SourceKnowledgeId = _itemA1Id, TargetKnowledgeId = _itemA2Id, RelationshipType = KnowledgeRelationshipType.RelatedTo, Metadata = "safe-edge" },
                new KnowledgeRelationship { Id = _relA1ToBId, TenantId = _tenantId, SourceKnowledgeId = _itemA1Id, TargetKnowledgeId = _itemBId, RelationshipType = KnowledgeRelationshipType.References, Metadata = "LEAK_REL_META_B" },
                new KnowledgeRelationship { Id = _relA1ToSealedId, TenantId = _tenantId, SourceKnowledgeId = _itemA1Id, TargetKnowledgeId = _sealedItemInAId, RelationshipType = KnowledgeRelationshipType.References, Metadata = "LEAK_REL_META_SEALED" },
                new KnowledgeRelationship { Id = _relA1ToProtectedVaultId, TenantId = _tenantId, SourceKnowledgeId = _itemA1Id, TargetKnowledgeId = _itemInProtectedVaultId, RelationshipType = KnowledgeRelationshipType.References, Metadata = "LEAK_REL_META_PROTVAULT" });

            // Comments & Versions
            db.Comments.AddRange(
                new KnowledgeComment { Id = _commentOnMultiVaultId, TenantId = _tenantId, KnowledgeId = _multiVaultABId, Body = "MultiVault comment", AuthorName = "Admin" },
                new KnowledgeComment { Id = _commentOnUnvaultedId, TenantId = _tenantId, KnowledgeId = _unvaultedItemId, Body = "Unvaulted comment", AuthorName = "Admin" });

            db.KnowledgeVersions.AddRange(
                new KnowledgeVersion { Id = Guid.NewGuid(), TenantId = _tenantId, KnowledgeId = _multiVaultABId, VersionNumber = 1, Title = "MultiVault AB v1", Content = "Old v1" },
                new KnowledgeVersion { Id = Guid.NewGuid(), TenantId = _tenantId, KnowledgeId = _unvaultedItemId, VersionNumber = 1, Title = "Unvaulted v1", Content = "Old v1" });

            // Inbox items
            db.InboxItems.AddRange(
                new InboxItem { Id = _inboxOwnedByWriterAId, TenantId = _tenantId, Body = "Writer A private note", CreatedByUserId = _writerVaultAUserId },
                new InboxItem { Id = _inboxOwnedByOtherId, TenantId = _tenantId, Body = "LEAK_OTHER_USER_INBOX", CreatedByUserId = _otherUserId });

            // Audit log entry
            db.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EntityType = "Knowledge",
                EntityId = _itemBId,
                Action = "Updated",
                UserId = _adminUserId,
                UserEmail = "admin@secret.local",
                Details = "LEAK_AUDIT_DETAILS"
            });

            // Entities (Persons, Locations, Events)
            db.Persons.AddRange(
                new Person { Id = _personOrdinaryAId, TenantId = _tenantId, Name = "Alice Ordinary" },
                new Person { Id = _personSealedOnlyId, TenantId = _tenantId, Name = "LEAK_PERSON_SEALED" },
                new Person { Id = _personProtectedVaultId, TenantId = _tenantId, Name = "LEAK_PERSON_PROTVAULT" });
            db.KnowledgePersons.AddRange(
                new KnowledgePerson { KnowledgeId = _itemA1Id, PersonId = _personOrdinaryAId },
                new KnowledgePerson { KnowledgeId = _sealedItemInAId, PersonId = _personSealedOnlyId });
            db.VaultPersons.Add(new VaultPerson { VaultId = _protectedVaultId, PersonId = _personProtectedVaultId });

            db.Locations.AddRange(
                new Location { Id = _locationOrdinaryAId, TenantId = _tenantId, Name = "Austin Ordinary" },
                new Location { Id = _locationRecoveringOnlyId, TenantId = _tenantId, Name = "LEAK_LOCATION_RECOVERING" });
            db.KnowledgeLocations.AddRange(
                new KnowledgeLocation { KnowledgeId = _itemA1Id, LocationId = _locationOrdinaryAId },
                new KnowledgeLocation { KnowledgeId = _recoveringItemInAId, LocationId = _locationRecoveringOnlyId });

            db.Events.AddRange(
                new Event { Id = _eventOrdinaryAId, TenantId = _tenantId, Name = "Ordinary Launch" },
                new Event { Id = _eventEncFieldsOnlyId, TenantId = _tenantId, Name = "LEAK_EVENT_ENCFIELDS" });
            db.KnowledgeEvents.AddRange(
                new KnowledgeEvent { KnowledgeId = _itemA1Id, EventId = _eventOrdinaryAId },
                new KnowledgeEvent { KnowledgeId = _encFieldsItemInAId, EventId = _eventEncFieldsOnlyId });

            db.SaveChanges();
        }
    }

    private HttpClient CreateClient(string apiKey, Guid? sandboxVaultId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        if (sandboxVaultId.HasValue)
        {
            client.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceKey);
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
        }
        return client;
    }

    // ==================== B4-R5-04: Relationships ====================

    [Fact]
    public async Task B4_R5_04_GetRelationships_EnforcesRbacSandboxAndCustody_AndFiltersUnauthorizedTargets()
    {
        // 1. Restricted user cannot read relationships of inaccessible Vault B item -> 403
        using var writerA = CreateClient(_writerVaultAApiKey);
        var deniedResp = await writerA.GetAsync($"/api/v1/knowledge/{_itemBId}/relationships");
        Assert.Equal(HttpStatusCode.Forbidden, deniedResp.StatusCode);

        // 2. Sandboxed admin cannot read relationships of out-of-sandbox Vault B or unvaulted item -> 403
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.GetAsync($"/api/v1/knowledge/{_itemBId}/relationships")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.GetAsync($"/api/v1/knowledge/{_unvaultedItemId}/relationships")).StatusCode);

        // 3. Authorized user requesting relationships of a protected item -> 409 (no leak)
        using var admin = CreateClient(_adminApiKey);
        var sealedRelResp = await admin.GetAsync($"/api/v1/knowledge/{_sealedItemInAId}/relationships");
        Assert.Equal(HttpStatusCode.Conflict, sealedRelResp.StatusCode);

        // 4. Ordinary item A1: writerA sees ONLY A1->A2; Vault B, Sealed, and ProtectedVault edges/titles/metadata MUST NOT leak!
        var okResp = await writerA.GetAsync($"/api/v1/knowledge/{_itemA1Id}/relationships");
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        var body = await okResp.Content.ReadAsStringAsync();
        Assert.Contains("Ordinary A2", body);
        Assert.DoesNotContain("LEAK_", body);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt32());

        // 5. Even unrestricted Admin does NOT see relationships to Sealed or ProtectedVault targets
        var adminBody = await (await admin.GetAsync($"/api/v1/knowledge/{_itemA1Id}/relationships")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("LEAK_SEALED_TITLE", adminBody);
        Assert.DoesNotContain("LEAK_PROTECTED_VAULT_TITLE", adminBody);
        Assert.DoesNotContain("LEAK_REL_META_SEALED", adminBody);
        Assert.DoesNotContain("LEAK_REL_META_PROTVAULT", adminBody);
    }

    [Fact]
    public async Task B4_R5_04_PostAndDeleteRelationships_EnforceWriteRbacAllVaultsSandboxAndCustody()
    {
        using var roA = CreateClient(_readOnlyVaultAApiKey);
        using var writerA = CreateClient(_writerVaultAApiKey);
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);
        using var admin = CreateClient(_adminApiKey);

        // POST: read-only user denied -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.PostAsJsonAsync($"/api/v1/knowledge/{_itemA1Id}/relationships", new { targetKnowledgeId = _itemA2Id })).StatusCode);

        // POST: writerA cannot link to Vault B, MultiVault [A,B], or unvaulted -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync($"/api/v1/knowledge/{_itemA1Id}/relationships", new { targetKnowledgeId = _itemBId })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync($"/api/v1/knowledge/{_itemA1Id}/relationships", new { targetKnowledgeId = _multiVaultABId })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync($"/api/v1/knowledge/{_itemA1Id}/relationships", new { targetKnowledgeId = _unvaultedItemId })).StatusCode);

        // POST: sandboxed admin cannot link to Vault B or MultiVault [A,B] -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync($"/api/v1/knowledge/{_itemA1Id}/relationships", new { targetKnowledgeId = _itemBId })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync($"/api/v1/knowledge/{_itemA1Id}/relationships", new { targetKnowledgeId = _multiVaultABId })).StatusCode);

        // POST: linking protected item (sealed / protected vault) -> 409
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/v1/knowledge/{_itemA1Id}/relationships", new { targetKnowledgeId = _encFieldsItemInAId })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/v1/knowledge/{_sealedItemInAId}/relationships", new { targetKnowledgeId = _itemA2Id })).StatusCode);

        // DELETE: read-only user cannot delete A1->A2 -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.DeleteAsync($"/api/v1/knowledge/relationships/{_relA1ToA2Id}")).StatusCode);

        // DELETE: writerA cannot delete A1->B (lacks write on B) -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.DeleteAsync($"/api/v1/knowledge/relationships/{_relA1ToBId}")).StatusCode);

        // DELETE: sandboxed admin cannot delete A1->B -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.DeleteAsync($"/api/v1/knowledge/relationships/{_relA1ToBId}")).StatusCode);

        // DELETE: admin cannot delete relationship touching sealed item via ordinary endpoint -> 409
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/v1/knowledge/relationships/{_relA1ToSealedId}")).StatusCode);
    }

    // ==================== B4-R5-04: Enrichment & Creators ====================

    [Fact]
    public async Task B4_R5_04_EnrichmentEndpoints_EnforceRbacSandboxCustodyAndAdminGate()
    {
        using var writerA = CreateClient(_writerVaultAApiKey);
        using var roA = CreateClient(_readOnlyVaultAApiKey);
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);
        using var admin = CreateClient(_adminApiKey);

        // GET enrichment-status: inaccessible Vault B -> 403; sandboxed out-of-scope -> 403; protected -> 409
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.GetAsync($"/api/v1/knowledge/{_itemBId}/enrichment-status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.GetAsync($"/api/v1/knowledge/{_itemBId}/enrichment-status")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.GetAsync($"/api/v1/knowledge/{_sealedItemInAId}/enrichment-status")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await roA.GetAsync($"/api/v1/knowledge/{_itemA1Id}/enrichment-status")).StatusCode);

        // POST re-enrich: read-only -> 403; partial multi-vault -> 403; unvaulted restricted -> 403; sandboxed out-of-scope -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.PostAsync($"/api/v1/knowledge/{_itemA1Id}/re-enrich", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsync($"/api/v1/knowledge/{_multiVaultABId}/re-enrich", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsync($"/api/v1/knowledge/{_unvaultedItemId}/re-enrich", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsync($"/api/v1/knowledge/{_itemBId}/re-enrich", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/knowledge/{_encFieldsItemInAId}/re-enrich", null)).StatusCode);

        // POST re-enrich-all: non-admin -> 403; sandboxed admin -> 403; non-sandboxed admin -> 200
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsync("/api/v1/knowledge/re-enrich-all", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsync("/api/v1/knowledge/re-enrich-all", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/v1/knowledge/re-enrich-all", null)).StatusCode);
    }

    [Fact]
    public async Task B4_R5_04_GetCreators_ScopesToAccessibleOrdinaryVaultsAndSandbox()
    {
        using var writerA = CreateClient(_writerVaultAApiKey);
        var writerBody = await (await writerA.GetAsync("/api/v1/knowledge/creators")).Content.ReadAsStringAsync();
        Assert.Contains("Writer Vault A", writerBody);
        Assert.DoesNotContain("LEAK_SECRET_CREATOR_B", writerBody);
        Assert.DoesNotContain("LEAK_PROTECTED_CREATOR", writerBody);

        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);
        var sandboxBody = await (await sandboxAdmin.GetAsync("/api/v1/knowledge/creators")).Content.ReadAsStringAsync();
        Assert.Contains("Writer Vault A", sandboxBody);
        Assert.DoesNotContain("LEAK_SECRET_CREATOR_B", sandboxBody);
        Assert.DoesNotContain("LEAK_PROTECTED_CREATOR", sandboxBody);
    }

    // ==================== B4-R5-04: Default-Vault Fallback, Batch-Move & Multi-Vault .All ====================

    [Fact]
    public async Task B4_R5_04_DefaultVaultCreateFallback_RejectsWhenCallerLacksWriteOnResolvedDefaultVault()
    {
        // _defaultVaultId is IsDefault=true; writerVaultA has NO access to _defaultVaultId, readOnlyVaultA has read-only on _defaultVaultId
        using var writerA = CreateClient(_writerVaultAApiKey);
        using var roA = CreateClient(_readOnlyVaultAApiKey);

        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync("/api/v1/knowledge", new { content = "Sneak into default vault" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync("/api/v1/knowledge/quick", new { content = "Sneak quick into default vault" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.PostAsJsonAsync("/api/v1/knowledge", new { content = "RO into default vault" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.PostAsJsonAsync("/api/v1/knowledge/quick", new { content = "RO quick into default vault" })).StatusCode);

        // Explicit writable vault succeeds
        var okResp = await writerA.PostAsJsonAsync("/api/v1/knowledge", new { content = "Valid in Vault A", vaultId = _vaultAId.ToString("D") });
        Assert.Equal(HttpStatusCode.Created, okResp.StatusCode);
    }

    [Fact]
    public async Task B4_R5_04_BatchMove_DeniesUnvaultedAndPartialMultiVaultItems()
    {
        using var writerA = CreateClient(_writerVaultAApiKey);
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);

        // Restricted user moving unvaulted item into Vault A -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync("/api/v1/knowledge/batch-move", new
        {
            knowledgeIds = new[] { _unvaultedItemId },
            targetVaultId = _vaultAId
        })).StatusCode);

        // Sandboxed admin moving unvaulted item into sandbox Vault A -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync("/api/v1/knowledge/batch-move", new
        {
            knowledgeIds = new[] { _unvaultedItemId },
            targetVaultId = _vaultAId
        })).StatusCode);

        // Restricted user moving multi-vault [A, B] item into Vault A -> 403 (no write on B)
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync("/api/v1/knowledge/batch-move", new
        {
            knowledgeIds = new[] { _multiVaultABId },
            targetVaultId = _vaultAId
        })).StatusCode);
    }

    [Fact]
    public async Task B4_R5_04_MultiVaultAndUnvaulted_PutAmendDelete_RequireAllVaultsOrAllVaultsAccess()
    {
        using var writerA = CreateClient(_writerVaultAApiKey);
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);

        // Multi-vault [A, B]: writerA has write+delete on A only (NOT B) -> MUST be 403 on PUT (incl. VaultId move), amend, DELETE
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PutAsJsonAsync($"/api/v1/knowledge/{_multiVaultABId}", new { title = "Hijacked", vaultId = _vaultAId.ToString("D") })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync($"/api/v1/knowledge/{_multiVaultABId}/amend", new { instruction = "Rewrite" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.DeleteAsync($"/api/v1/knowledge/{_multiVaultABId}")).StatusCode);

        // Unvaulted item: writerA lacks HasAllVaultsAccess -> MUST be 403 on PUT, amend, DELETE
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PutAsJsonAsync($"/api/v1/knowledge/{_unvaultedItemId}", new { title = "Hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync($"/api/v1/knowledge/{_unvaultedItemId}/amend", new { instruction = "Rewrite" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.DeleteAsync($"/api/v1/knowledge/{_unvaultedItemId}")).StatusCode);

        // Sandboxed admin pinned to Vault A cannot mutate/delete multi-vault [A, B]
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PutAsJsonAsync($"/api/v1/knowledge/{_multiVaultABId}", new { title = "Sandbox Hijack" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync($"/api/v1/knowledge/{_multiVaultABId}/amend", new { instruction = "Rewrite" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.DeleteAsync($"/api/v1/knowledge/{_multiVaultABId}")).StatusCode);
    }

    // ==================== B4-R5-04: Inbox IDOR, Sandbox & Convert Fallback ====================

    [Fact]
    public async Task B4_R5_04_Inbox_EnforcesSandbox_PerUserOwnership_AndConvertDefaultVaultFallback()
    {
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.GetAsync($"/api/v1/inbox/{_inboxOwnedByWriterAId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PutAsJsonAsync($"/api/v1/inbox/{_inboxOwnedByWriterAId}", new { body = "Hijacked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.DeleteAsync($"/api/v1/inbox/{_inboxOwnedByWriterAId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync($"/api/v1/inbox/{_inboxOwnedByWriterAId}/convert", new { vaultId = _vaultAId.ToString("D") })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync("/api/v1/inbox/batch-convert", new { ids = new[] { _inboxOwnedByWriterAId }, vaultId = _vaultAId.ToString("D") })).StatusCode);

        // PerUser IDOR: writerA CANNOT GET, PUT, DELETE, convert, or batch-convert otherUser's inbox item
        using var writerA = CreateClient(_writerVaultAApiKey);
        Assert.Equal(HttpStatusCode.NotFound, (await writerA.GetAsync($"/api/v1/inbox/{_inboxOwnedByOtherId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writerA.PutAsJsonAsync($"/api/v1/inbox/{_inboxOwnedByOtherId}", new { body = "Tampered" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writerA.DeleteAsync($"/api/v1/inbox/{_inboxOwnedByOtherId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writerA.PostAsJsonAsync($"/api/v1/inbox/{_inboxOwnedByOtherId}/convert", new { vaultId = _vaultAId.ToString("D") })).StatusCode);

        var batchIdorResp = await writerA.PostAsJsonAsync("/api/v1/inbox/batch-convert", new { ids = new[] { _inboxOwnedByOtherId }, vaultId = _vaultAId.ToString("D") });
        Assert.Equal(HttpStatusCode.OK, batchIdorResp.StatusCode);
        var batchIdor = await batchIdorResp.Content.ReadFromJsonAsync<BatchConvertResult>();
        Assert.NotNull(batchIdor);
        Assert.Equal(0, batchIdor!.Converted);
        Assert.Equal(1, batchIdor.Failed);

        // Default-vault convert fallback: writerA lacks write on _defaultVaultId -> convert / batch-convert with null vaultId -> 403!
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync($"/api/v1/inbox/{_inboxOwnedByWriterAId}/convert", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync("/api/v1/inbox/batch-convert", new { ids = new[] { _inboxOwnedByWriterAId } })).StatusCode);

        // Owner can still read their own inbox item (was not converted/deleted)
        Assert.Equal(HttpStatusCode.OK, (await writerA.GetAsync($"/api/v1/inbox/{_inboxOwnedByWriterAId}")).StatusCode);
    }

    // ==================== B4-R5-04: Audit Logs, Comments & Versions ====================

    [Fact]
    public async Task B4_R5_04_AuditLogs_RequiresAdminAndRejectsSandbox()
    {
        using var writerA = CreateClient(_writerVaultAApiKey);
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);
        using var admin = CreateClient(_adminApiKey);

        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.GetAsync("/api/v1/audit-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.GetAsync("/api/v1/audit-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/audit-logs")).StatusCode);
    }

    [Fact]
    public async Task B4_R5_04_CommentsAndVersions_RequireAllVaultsWriteAndDenyUnvaultedForRestricted()
    {
        using var writerA = CreateClient(_writerVaultAApiKey);
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);

        // Comments on multi-vault [A, B] & unvaulted: writerA lacks Vault B / all-vaults -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync($"/api/v1/knowledge/{_multiVaultABId}/comments", new { body = "Hack" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsJsonAsync($"/api/v1/knowledge/{_unvaultedItemId}/comments", new { body = "Hack" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PutAsJsonAsync($"/api/v1/comments/{_commentOnMultiVaultId}", new { body = "Hack" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PutAsJsonAsync($"/api/v1/comments/{_commentOnUnvaultedId}", new { body = "Hack" })).StatusCode);
        // B4-R6-04: OrdinaryFileScope.GrantedKnowledgeIds(FileGrant.Write) now enforces .All vault containment
        // before CommentEndpoints.DeleteComment loads the row, returning opaque 404 for both multi-vault & unvaulted.
        Assert.Equal(HttpStatusCode.NotFound, (await writerA.DeleteAsync($"/api/v1/comments/{_commentOnMultiVaultId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writerA.DeleteAsync($"/api/v1/comments/{_commentOnUnvaultedId}")).StatusCode);

        // Version restore on multi-vault [A, B] & unvaulted -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsync($"/api/v1/knowledge/{_multiVaultABId}/versions/1/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PostAsync($"/api/v1/knowledge/{_unvaultedItemId}/versions/1/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsync($"/api/v1/knowledge/{_multiVaultABId}/versions/1/restore", null)).StatusCode);
    }

    // ==================== B4-R5-05: TopicService, EntityService, EntityEndpoints, TagEndpoints ====================

    [Fact]
    public async Task B4_R5_05_TopicsAndEntities_ExcludeProtectedItemsAndProtectedVaults()
    {
        using var admin = CreateClient(_adminApiKey);
        using var writerA = CreateClient(_writerVaultAApiKey);

        // Topics list & details (both Admin and restricted user)
        foreach (var client in new[] { admin, writerA })
        {
            var topicsBody = await (await client.GetAsync("/api/v1/topics")).Content.ReadAsStringAsync();
            Assert.Contains("Ordinary Topic A", topicsBody);
            Assert.Contains("Mixed Custody Topic", topicsBody);
            Assert.DoesNotContain("LEAK_PROTECTED_ONLY_TOPIC", topicsBody);

            // Mixed topic count must be 1 (only Ordinary A2, NOT recoveringInA)
            var mixedTopicResp = await client.GetAsync($"/api/v1/topics/{_topicMixedId}");
            Assert.Equal(HttpStatusCode.OK, mixedTopicResp.StatusCode);
            var mixedBody = await mixedTopicResp.Content.ReadAsStringAsync();
            Assert.Contains("Ordinary A2", mixedBody);
            Assert.DoesNotContain("LEAK_RECOVERING_TITLE", mixedBody);

            // Protected-only topic details must return 404
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/topics/{_topicProtectedOnlyId}")).StatusCode);

            // Entities (person, location, event) must NEVER expose entities linked only to protected items/vaults
            var personsBody = await (await client.GetAsync("/api/v1/entities?type=person")).Content.ReadAsStringAsync();
            Assert.Contains("Alice Ordinary", personsBody);
            Assert.DoesNotContain("LEAK_PERSON_SEALED", personsBody);
            Assert.DoesNotContain("LEAK_PERSON_PROTVAULT", personsBody);

            var locationsBody = await (await client.GetAsync("/api/v1/entities?type=location")).Content.ReadAsStringAsync();
            Assert.Contains("Austin Ordinary", locationsBody);
            Assert.DoesNotContain("LEAK_LOCATION_RECOVERING", locationsBody);

            var eventsBody = await (await client.GetAsync("/api/v1/entities?type=event")).Content.ReadAsStringAsync();
            Assert.Contains("Ordinary Launch", eventsBody);
            Assert.DoesNotContain("LEAK_EVENT_ENCFIELDS", eventsBody);
        }
    }

    [Fact]
    public async Task B4_R5_05_EntityAndTagEndpoints_EnforceSandboxAndWriteAdminRbac()
    {
        using var roA = CreateClient(_readOnlyVaultAApiKey);
        using var writerA = CreateClient(_writerVaultAApiKey);
        using var sandboxAdmin = CreateClient(_adminApiKey, sandboxVaultId: _vaultAId);
        using var admin = CreateClient(_adminApiKey);

        // GET /api/v1/tags filters out Vault B & Sealed-only tags
        var writerTagsBody = await (await writerA.GetAsync("/api/v1/tags")).Content.ReadAsStringAsync();
        Assert.Contains("ordinary-tag-a", writerTagsBody);
        Assert.DoesNotContain("LEAK_VAULT_B_ONLY_TAG", writerTagsBody);
        Assert.DoesNotContain("LEAK_SEALED_ONLY_TAG", writerTagsBody);

        var sandboxTagsBody = await (await sandboxAdmin.GetAsync("/api/v1/tags")).Content.ReadAsStringAsync();
        Assert.Contains("ordinary-tag-a", sandboxTagsBody);
        Assert.DoesNotContain("LEAK_VAULT_B_ONLY_TAG", sandboxTagsBody);
        Assert.DoesNotContain("LEAK_SEALED_ONLY_TAG", sandboxTagsBody);

        var adminTagsBody = await (await admin.GetAsync("/api/v1/tags")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("LEAK_SEALED_ONLY_TAG", adminTagsBody);

        // Read-only user blocked from mutating entities & tags -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.PostAsJsonAsync("/api/v1/entities", new { type = "person", name = "Blocked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.PutAsJsonAsync($"/api/v1/entities/{_personOrdinaryAId}", new { type = "person", name = "Renamed" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.DeleteAsync($"/api/v1/entities/{_personOrdinaryAId}?type=person")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.PostAsJsonAsync("/api/v1/tags", new { name = "blocked-tag" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.PutAsJsonAsync($"/api/v1/tags/{_tagVaultAId}", new { name = "renamed-tag" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await roA.DeleteAsync($"/api/v1/tags/{_tagVaultAId}")).StatusCode);

        // Sandboxed admin blocked from mutating global entities & tags -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync("/api/v1/entities", new { type = "person", name = "SandboxBlocked" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PostAsJsonAsync("/api/v1/tags", new { name = "sandbox-blocked-tag" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.PutAsJsonAsync($"/api/v1/tags/{_tagVaultAId}", new { name = "sandbox-renamed" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sandboxAdmin.DeleteAsync($"/api/v1/tags/{_tagVaultAId}")).StatusCode);

        // Restricted single-vault writer blocked from global PUT/DELETE on entities & tags -> 403
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PutAsJsonAsync($"/api/v1/entities/{_personOrdinaryAId}", new { type = "person", name = "CrossVaultTamper" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.DeleteAsync($"/api/v1/entities/{_personOrdinaryAId}?type=person")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.PutAsJsonAsync($"/api/v1/tags/{_tagVaultBOnlyId}", new { name = "cross-vault-tamper" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writerA.DeleteAsync($"/api/v1/tags/{_tagVaultBOnlyId}")).StatusCode);

        // Non-sandboxed admin succeeds
        var createdTag = await admin.PostAsJsonAsync("/api/v1/tags", new { name = "admin-created-tag" });
        Assert.Equal(HttpStatusCode.Created, createdTag.StatusCode);
        var createdEntity = await admin.PostAsJsonAsync("/api/v1/entities", new { type = "person", name = "Admin Created Person" });
        Assert.Equal(HttpStatusCode.Created, createdEntity.StatusCode);
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); } catch { }
    }

    private sealed class SeedActor(Guid id) : IPortableActorProvider
    {
        public Guid? ActorId => id;
    }

    private sealed class ContextFactory(
        DbContextOptions<SelfHostedDbContext> options,
        ITenantProvider tenantProvider,
        IPortableActorProvider? actorProvider = null) : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenantProvider, actorProvider);
    }
}
