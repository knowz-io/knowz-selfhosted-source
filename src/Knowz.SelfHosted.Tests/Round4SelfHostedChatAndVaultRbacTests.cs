using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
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
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Round 4 Boundary 4 remediation tests for Self-Hosted API/Application:
/// - B4-R4-04: POST /api/v1/chat & POST /api/v1/chat/stream knowledgeId RBAC + SearchFacade defense-in-depth custody/ACL
/// - B4-R4-05: GET /api/v1/vaults/{id}/contents descendant vault ACL intersection + PortableProcessingPolicy / protected vault custody
/// </summary>
public sealed class Round4SelfHostedChatAndVaultRbacTests : IDisposable
{
    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceKeyHeader = "X-Service-Key";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly IOpenAIService _ai = Substitute.For<IOpenAIService>();
    private readonly IStreamingOpenAIService _streamingAi = Substitute.For<IStreamingOpenAIService>();
    private readonly ISearchService _search = Substitute.For<ISearchService>();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r4_{Guid.NewGuid():N}");

    private readonly string _serviceKey = $"sh_svc_{Guid.NewGuid():N}";
    private readonly string _adminApiKey = $"ksh_admin_{Guid.NewGuid():N}";
    private readonly string _restrictedApiKey = $"ksh_restricted_{Guid.NewGuid():N}";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _adminUserId = Guid.NewGuid();
    private readonly Guid _restrictedUserId = Guid.NewGuid();

    // Vault hierarchy
    private readonly Guid _parentVaultId = Guid.NewGuid();
    private readonly Guid _allowedChildVaultId = Guid.NewGuid();
    private readonly Guid _deniedChildVaultId = Guid.NewGuid();
    private readonly Guid _protectedChildVaultId = Guid.NewGuid();
    private readonly Guid _sealedChildVaultId = Guid.NewGuid();
    private readonly Guid _recoveringChildVaultId = Guid.NewGuid();
    private readonly Guid _otherSecretVaultId = Guid.NewGuid();
    private readonly Guid _protectedParentVaultId = Guid.NewGuid();
    private readonly Guid _ordinaryChildOfProtectedParentId = Guid.NewGuid();

    // Knowledge items
    private readonly Guid _ordinaryParentItemId = Guid.NewGuid();
    private readonly Guid _ordinaryAllowedChildItemId = Guid.NewGuid();
    private readonly Guid _deniedChildItemId = Guid.NewGuid();
    private readonly Guid _otherSecretVaultItemId = Guid.NewGuid();
    private readonly Guid _unvaultedItemId = Guid.NewGuid();
    private readonly Guid _multiVaultItemId = Guid.NewGuid();

    // Protected custody items
    private readonly Guid _sealedItemInChildId = Guid.NewGuid();
    private readonly Guid _recoveringItemInChildId = Guid.NewGuid();
    private readonly Guid _encryptedFieldsItemInParentId = Guid.NewGuid();
    private readonly Guid _payloadKeyRefItemInParentId = Guid.NewGuid();
    private readonly Guid _itemInProtectedChildVaultId = Guid.NewGuid();
    private readonly Guid _multiVaultProtectedItemId = Guid.NewGuid();
    private readonly Guid _itemInOrdinaryChildOfProtectedParentId = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;
    private List<SearchResultItem>? _lastNonStreamContext;
    private List<SearchResultItem>? _lastStreamContext;

    public Round4SelfHostedChatAndVaultRbacTests()
    {
        var dbName = $"sh_r4_rbac_{Guid.NewGuid():N}";
        _dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        _ai.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new float[] { 0.1f, 0.2f });
        _ai.AnswerQuestionAsync(
                Arg.Any<string>(),
                Arg.Any<List<SearchResultItem>>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var results = call.ArgAt<List<SearchResultItem>>(1);
                _lastNonStreamContext = results.ToList();
                return new AnswerResponse
                {
                    Answer = results.Count > 0
                        ? $"CONTEXT:{string.Join("|", results.Select(r => $"{r.Title}:{r.Content}"))}"
                        : "NO_CONTEXT",
                    SourceKnowledgeIds = results.Select(r => r.KnowledgeId).ToList(),
                    Confidence = results.Count > 0 ? 0.9 : 0.0
                };
            });

        _streamingAi.AnswerQuestionStreamingAsync(
                Arg.Any<string>(),
                Arg.Any<List<SearchResultItem>>(),
                Arg.Any<string?>(),
                Arg.Any<bool>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var results = call.ArgAt<List<SearchResultItem>>(1);
                _lastStreamContext = results.ToList();
                var text = results.Count > 0
                    ? $"STREAM_CONTEXT:{string.Join("|", results.Select(r => $"{r.Title}:{r.Content}"))}"
                    : "NO_STREAM_CONTEXT";
                return SingleTokenStream(text);
            });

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
                services.RemoveAll<IStreamingOpenAIService>();
                services.AddSingleton(_streamingAi);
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

    private static async IAsyncEnumerable<string> SingleTokenStream(
        string text,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return text;
    }

    private void SeedFixture()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.TenantId.Returns(_tenantId);
        using var db = new SelfHostedDbContext(_dbOptions, tenantProvider, new SeedActor(_adminUserId));

        db.Tenants.Add(new Tenant { Id = _tenantId, Name = "R4 Tenant", Slug = "r4-tenant", IsActive = true });

        db.Users.AddRange(
            new User
            {
                Id = _adminUserId,
                TenantId = _tenantId,
                Username = "admin-r4",
                ApiKey = _adminApiKey,
                PasswordHash = "unused",
                Role = UserRole.Admin,
                IsActive = true
            },
            new User
            {
                Id = _restrictedUserId,
                TenantId = _tenantId,
                Username = "restricted-r4",
                ApiKey = _restrictedApiKey,
                PasswordHash = "unused",
                Role = UserRole.User,
                IsActive = true
            });

        db.UserPermissions.AddRange(
            new UserPermissions
            {
                UserId = _adminUserId,
                TenantId = _tenantId,
                HasAllVaultsAccess = true,
                CanCreateVaults = true
            },
            new UserPermissions
            {
                UserId = _restrictedUserId,
                TenantId = _tenantId,
                HasAllVaultsAccess = false,
                CanCreateVaults = false
            });

        // Restricted user ONLY has read access to _parentVaultId and _allowedChildVaultId.
        // Crucially, restricted user does NOT have access to _deniedChildVaultId or _otherSecretVaultId.
        db.UserVaultAccess.AddRange(
            new UserVaultAccess { TenantId = _tenantId, UserId = _restrictedUserId, VaultId = _parentVaultId, CanRead = true, CanWrite = false },
            new UserVaultAccess { TenantId = _tenantId, UserId = _restrictedUserId, VaultId = _allowedChildVaultId, CanRead = true, CanWrite = false });

        db.Vaults.AddRange(
            new Vault { Id = _parentVaultId, TenantId = _tenantId, Name = "Parent Vault" },
            new Vault { Id = _allowedChildVaultId, TenantId = _tenantId, Name = "Allowed Child Vault", ParentVaultId = _parentVaultId },
            new Vault { Id = _deniedChildVaultId, TenantId = _tenantId, Name = "Denied Child Vault", ParentVaultId = _parentVaultId },
            new Vault { Id = _protectedChildVaultId, TenantId = _tenantId, Name = "Protected Child Vault", ParentVaultId = _parentVaultId },
            new Vault { Id = _sealedChildVaultId, TenantId = _tenantId, Name = "Sealed Child Vault", ParentVaultId = _parentVaultId },
            new Vault { Id = _recoveringChildVaultId, TenantId = _tenantId, Name = "Recovering Child Vault", ParentVaultId = _parentVaultId },
            new Vault { Id = _otherSecretVaultId, TenantId = _tenantId, Name = "Other Secret Vault" },
            new Vault { Id = _protectedParentVaultId, TenantId = _tenantId, Name = "Protected Parent Vault" },
            new Vault { Id = _ordinaryChildOfProtectedParentId, TenantId = _tenantId, Name = "Ordinary Child Of Protected Parent", ParentVaultId = _protectedParentVaultId });

        db.VaultAncestors.AddRange(
            new VaultAncestor { AncestorVaultId = _parentVaultId, DescendantVaultId = _allowedChildVaultId, Depth = 1 },
            new VaultAncestor { AncestorVaultId = _parentVaultId, DescendantVaultId = _deniedChildVaultId, Depth = 1 },
            new VaultAncestor { AncestorVaultId = _parentVaultId, DescendantVaultId = _protectedChildVaultId, Depth = 1 },
            new VaultAncestor { AncestorVaultId = _parentVaultId, DescendantVaultId = _sealedChildVaultId, Depth = 1 },
            new VaultAncestor { AncestorVaultId = _parentVaultId, DescendantVaultId = _recoveringChildVaultId, Depth = 1 },
            new VaultAncestor { AncestorVaultId = _protectedParentVaultId, DescendantVaultId = _ordinaryChildOfProtectedParentId, Depth = 1 });

        // Mark _protectedChildVaultId and _protectedParentVaultId as protected vaults via ShVaultCryptoContextLinks.
        db.ShVaultCryptoContextLinks.AddRange(
            new ShVaultCryptoContextLink
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                DestinationVaultId = _protectedChildVaultId,
                PortableCryptoContextId = Guid.NewGuid(),
                IsPrimaryWriteContext = true
            },
            new ShVaultCryptoContextLink
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                DestinationVaultId = _protectedParentVaultId,
                PortableCryptoContextId = Guid.NewGuid(),
                IsPrimaryWriteContext = true
            });

        using (db.BeginInactiveRecoveryImport())
        {
            db.KnowledgeItems.AddRange(
                new Knowledge { Id = _ordinaryParentItemId, TenantId = _tenantId, Title = "Ordinary Parent Item", Content = "PARENT_ORDINARY_BODY" },
                new Knowledge { Id = _ordinaryAllowedChildItemId, TenantId = _tenantId, Title = "Ordinary Allowed Child Item", Content = "ALLOWED_CHILD_BODY" },
                new Knowledge { Id = _deniedChildItemId, TenantId = _tenantId, Title = "Denied Child Secret", Content = "DENIED_CHILD_SECRET_CANARY" },
                new Knowledge { Id = _otherSecretVaultItemId, TenantId = _tenantId, Title = "Other Vault Secret", Content = "OTHER_VAULT_SECRET_CANARY" },
                new Knowledge { Id = _unvaultedItemId, TenantId = _tenantId, Title = "Unvaulted Orphan Item", Content = "UNVAULTED_ORPHAN_CANARY" },
                new Knowledge { Id = _multiVaultItemId, TenantId = _tenantId, Title = "Multi Vault Item", Content = "MULTI_VAULT_BODY" },
                new Knowledge { Id = _sealedItemInChildId, TenantId = _tenantId, Title = "Sealed Item In Child", Content = "SEALED_CHILD_CANARY" },
                new Knowledge { Id = _recoveringItemInChildId, TenantId = _tenantId, CreatedByUserId = _adminUserId, Title = "Recovering Item In Child", Content = "RECOVERING_CHILD_CANARY", PortableRecoveryState = "suspended-release" },
                new Knowledge { Id = _encryptedFieldsItemInParentId, TenantId = _tenantId, Title = "EncFields Item In Parent", Content = "ENC_FIELDS_PARENT_CANARY", EncryptedFieldsJson = """{"v":1,"fields":{"title":"ct"}}""" },
                new Knowledge { Id = _payloadKeyRefItemInParentId, TenantId = _tenantId, Title = "PayloadKeyRef Item In Parent", Content = "PAYLOAD_KEY_REF_CANARY" },
                new Knowledge { Id = _itemInProtectedChildVaultId, TenantId = _tenantId, Title = "Protected Child Vault Item", Content = "PROTECTED_CHILD_CANARY" },
                new Knowledge { Id = _multiVaultProtectedItemId, TenantId = _tenantId, Title = "Multi Vault Protected Item", Content = "MULTI_PROTECTED_CANARY" },
                new Knowledge { Id = _itemInOrdinaryChildOfProtectedParentId, TenantId = _tenantId, Title = "Child Of Protected Parent Item", Content = "CHILD_OF_PROTECTED_PARENT_CANARY" });

            db.ShSealedKnowledge.Add(new ShSealedKnowledge
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                KnowledgeId = _sealedItemInChildId,
                OriginalItemId = _sealedItemInChildId,
                Ciphertext = "sealed-ciphertext"
            });

            db.ShPayloadKeyReferences.Add(new ShPayloadKeyReference
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                OwnerKind = "knowledge",
                OwnerId = _payloadKeyRefItemInParentId,
                Role = "body",
                ContextId = Guid.NewGuid()
            });

            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _ordinaryParentItemId, VaultId = _parentVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _ordinaryAllowedChildItemId, VaultId = _allowedChildVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _deniedChildItemId, VaultId = _deniedChildVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _otherSecretVaultItemId, VaultId = _otherSecretVaultId, IsPrimary = true },
                // Multi-vault item has Other Secret Vault as primary and Parent Vault as secondary
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _multiVaultItemId, VaultId = _otherSecretVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _multiVaultItemId, VaultId = _parentVaultId, IsPrimary = false },
                // Protected custody items
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _sealedItemInChildId, VaultId = _sealedChildVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _recoveringItemInChildId, VaultId = _recoveringChildVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _encryptedFieldsItemInParentId, VaultId = _parentVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _payloadKeyRefItemInParentId, VaultId = _parentVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _itemInProtectedChildVaultId, VaultId = _protectedChildVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _multiVaultProtectedItemId, VaultId = _parentVaultId, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _multiVaultProtectedItemId, VaultId = _protectedChildVaultId, IsPrimary = false },
                new KnowledgeVault { TenantId = _tenantId, KnowledgeId = _itemInOrdinaryChildOfProtectedParentId, VaultId = _ordinaryChildOfProtectedParentId, IsPrimary = true });

            db.SaveChanges();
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

    // ==================== B4-R4-04: Self-Hosted Chat knowledgeId RBAC + Custody ====================

    [Fact]
    public async Task B4_R4_04_RestrictedUser_Chat_WithInaccessibleOrUnvaultedKnowledgeId_Returns403AndLeaksNothing()
    {
        using var client = CreateClient(_restrictedApiKey);

        foreach (var forbiddenKnowledgeId in new[] { _otherSecretVaultItemId, _deniedChildItemId, _unvaultedItemId })
        {
            _lastNonStreamContext = null;
            var resp = await client.PostAsJsonAsync("/api/v1/chat", new
            {
                question = "Summarize this document",
                knowledgeId = forbiddenKnowledgeId.ToString("D")
            });

            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.Null(_lastNonStreamContext);

            var body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("OTHER_VAULT_SECRET_CANARY", body);
            Assert.DoesNotContain("DENIED_CHILD_SECRET_CANARY", body);
            Assert.DoesNotContain("UNVAULTED_ORPHAN_CANARY", body);
        }
    }

    [Fact]
    public async Task B4_R4_04_RestrictedUser_ChatStream_WithInaccessibleOrUnvaultedKnowledgeId_Returns403AndLeaksNothing()
    {
        using var client = CreateClient(_restrictedApiKey);

        foreach (var forbiddenKnowledgeId in new[] { _otherSecretVaultItemId, _deniedChildItemId, _unvaultedItemId })
        {
            _lastStreamContext = null;
            var resp = await client.PostAsJsonAsync("/api/v1/chat/stream", new
            {
                question = "Summarize this document",
                knowledgeId = forbiddenKnowledgeId.ToString("D")
            });

            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.Null(_lastStreamContext);

            var body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("OTHER_VAULT_SECRET_CANARY", body);
            Assert.DoesNotContain("DENIED_CHILD_SECRET_CANARY", body);
            Assert.DoesNotContain("UNVAULTED_ORPHAN_CANARY", body);
        }
    }

    [Fact]
    public async Task B4_R4_04_RestrictedUser_ChatAndStream_WithAccessibleOrdinaryKnowledgeId_Succeeds()
    {
        using var client = CreateClient(_restrictedApiKey);

        var chatResp = await client.PostAsJsonAsync("/api/v1/chat", new
        {
            question = "What is in this item?",
            knowledgeId = _ordinaryParentItemId.ToString("D")
        });
        Assert.Equal(HttpStatusCode.OK, chatResp.StatusCode);
        var chatBody = await chatResp.Content.ReadAsStringAsync();
        Assert.Contains("PARENT_ORDINARY_BODY", chatBody);

        var streamResp = await client.PostAsJsonAsync("/api/v1/chat/stream", new
        {
            question = "What is in this item?",
            knowledgeId = _ordinaryParentItemId.ToString("D")
        });
        Assert.Equal(HttpStatusCode.OK, streamResp.StatusCode);
        var streamBody = await streamResp.Content.ReadAsStringAsync();
        Assert.Contains("PARENT_ORDINARY_BODY", streamBody);
    }

    [Fact]
    public async Task B4_R4_04_SearchFacade_DefenseInDepth_EnforcesAccessibleVaultIdsAndCustody_ForChatAndStream()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.TenantId.Returns(_tenantId);
        await using var db = new SelfHostedDbContext(_dbOptions, tenantProvider);
        var facade = new SearchFacade(db, _search, _ai, _streamingAi, NullLogger<SearchFacade>.Instance);

        var restrictedScope = new List<Guid> { _parentVaultId };

        // 1. Direct ChatWithHistoryAsync with inaccessible or unvaulted knowledgeId under restrictedScope
        foreach (var forbiddenId in new[] { _otherSecretVaultItemId, _deniedChildItemId, _unvaultedItemId })
        {
            _lastNonStreamContext = null;
            var chat = await facade.ChatWithHistoryAsync(
                "Leak me", null, null, false, 5, CancellationToken.None,
                accessibleVaultIds: restrictedScope, knowledgeId: forbiddenId);

            Assert.Empty(chat.Sources);
            Assert.NotNull(_lastNonStreamContext);
            Assert.Empty(_lastNonStreamContext!);

            _lastStreamContext = null;
            var stream = await facade.ChatWithHistoryStreamingAsync(
                "Leak me", null, null, false, 5, CancellationToken.None,
                accessibleVaultIds: restrictedScope, knowledgeId: forbiddenId);

            Assert.Empty(stream.Sources);
            Assert.NotNull(_lastStreamContext);
            Assert.Empty(_lastStreamContext!);
        }

        // 2. Direct ChatWithHistoryAsync on protected custody items even with unrestricted caller (accessibleVaultIds: null)
        foreach (var protectedId in new[]
        {
            _sealedItemInChildId,
            _recoveringItemInChildId,
            _encryptedFieldsItemInParentId,
            _payloadKeyRefItemInParentId,
            _itemInProtectedChildVaultId,
            _multiVaultProtectedItemId
        })
        {
            _lastNonStreamContext = null;
            var chat = await facade.ChatWithHistoryAsync(
                "Leak protected", null, null, false, 5, CancellationToken.None,
                accessibleVaultIds: null, knowledgeId: protectedId);

            Assert.Empty(chat.Sources);
            Assert.NotNull(_lastNonStreamContext);
            Assert.Empty(_lastNonStreamContext!);
        }

        // 3. Multi-vault ordinary item under restrictedScope must NOT leak inaccessible primary vault name
        _lastNonStreamContext = null;
        var multiChat = await facade.ChatWithHistoryAsync(
            "Tell me about multi", null, null, false, 5, CancellationToken.None,
            accessibleVaultIds: restrictedScope, knowledgeId: _multiVaultItemId);
        Assert.Single(multiChat.Sources);
        Assert.NotNull(_lastNonStreamContext);
        Assert.Single(_lastNonStreamContext!);
        Assert.Equal("Parent Vault", _lastNonStreamContext![0].VaultName);
        Assert.NotEqual("Other Secret Vault", _lastNonStreamContext![0].VaultName);
    }

    // ==================== B4-R4-05: Self-Hosted Vault Contents Descendant RBAC + Custody ====================

    [Fact]
    public async Task B4_R4_05_RestrictedUser_VaultContentsWithChildren_ExcludesInaccessibleChildVaults()
    {
        using var client = CreateClient(_restrictedApiKey);

        var resp = await client.GetAsync($"/api/v1/vaults/{_parentVaultId:D}/contents?includeChildren=true");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var contents = await resp.Content.ReadFromJsonAsync<VaultContentsResponse>();
        Assert.NotNull(contents);

        var returnedIds = contents!.Items.Select(i => i.Id).ToHashSet();
        Assert.Contains(_ordinaryParentItemId, returnedIds);
        Assert.Contains(_ordinaryAllowedChildItemId, returnedIds);
        Assert.Contains(_multiVaultItemId, returnedIds);

        // Must NEVER include inaccessible child vault items or protected items
        Assert.DoesNotContain(_deniedChildItemId, returnedIds);
        Assert.DoesNotContain(_itemInProtectedChildVaultId, returnedIds);
        Assert.DoesNotContain(_sealedItemInChildId, returnedIds);
        Assert.DoesNotContain(_recoveringItemInChildId, returnedIds);
        Assert.DoesNotContain(_encryptedFieldsItemInParentId, returnedIds);
        Assert.DoesNotContain(_payloadKeyRefItemInParentId, returnedIds);
        Assert.DoesNotContain(_multiVaultProtectedItemId, returnedIds);
        Assert.Equal(returnedIds.Count, contents.TotalItems);
    }

    [Fact]
    public async Task B4_R4_05_AdminUser_VaultContentsWithChildren_ExcludesProtectedItemsAndProtectedVaults()
    {
        using var client = CreateClient(_adminApiKey);

        var resp = await client.GetAsync($"/api/v1/vaults/{_parentVaultId:D}/contents?includeChildren=true");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var contents = await resp.Content.ReadFromJsonAsync<VaultContentsResponse>();
        Assert.NotNull(contents);

        var returnedIds = contents!.Items.Select(i => i.Id).ToHashSet();
        // Admin sees ordinary items across parent + ordinary children (including _deniedChildVaultId)
        Assert.Contains(_ordinaryParentItemId, returnedIds);
        Assert.Contains(_ordinaryAllowedChildItemId, returnedIds);
        Assert.Contains(_deniedChildItemId, returnedIds);
        Assert.Contains(_multiVaultItemId, returnedIds);

        // Even admin MUST NOT see sealed, recovering, field-encrypted, payload-key-ref, or protected-vault items
        Assert.DoesNotContain(_sealedItemInChildId, returnedIds);
        Assert.DoesNotContain(_recoveringItemInChildId, returnedIds);
        Assert.DoesNotContain(_encryptedFieldsItemInParentId, returnedIds);
        Assert.DoesNotContain(_payloadKeyRefItemInParentId, returnedIds);
        Assert.DoesNotContain(_itemInProtectedChildVaultId, returnedIds);
        Assert.DoesNotContain(_multiVaultProtectedItemId, returnedIds);
        Assert.Equal(returnedIds.Count, contents.TotalItems);
    }

    [Fact]
    public async Task B4_R4_04_SandboxedAdmin_ChatAndStream_WithOutOfSandboxOrUnvaultedKnowledgeId_Returns403()
    {
        // Admin has HasAllVaultsAccess = true, but MCP sandbox narrows them strictly to _parentVaultId.
        using var client = CreateClient(_adminApiKey, sandboxVaultId: _parentVaultId);

        foreach (var forbiddenId in new[] { _otherSecretVaultItemId, _ordinaryAllowedChildItemId, _unvaultedItemId })
        {
            var chatResp = await client.PostAsJsonAsync("/api/v1/chat", new
            {
                question = "Summarize",
                knowledgeId = forbiddenId.ToString("D")
            });
            Assert.Equal(HttpStatusCode.Forbidden, chatResp.StatusCode);

            var streamResp = await client.PostAsJsonAsync("/api/v1/chat/stream", new
            {
                question = "Summarize",
                knowledgeId = forbiddenId.ToString("D")
            });
            Assert.Equal(HttpStatusCode.Forbidden, streamResp.StatusCode);
        }

        // In-sandbox ordinary item succeeds
        var allowedResp = await client.PostAsJsonAsync("/api/v1/chat", new
        {
            question = "Summarize",
            knowledgeId = _ordinaryParentItemId.ToString("D")
        });
        Assert.Equal(HttpStatusCode.OK, allowedResp.StatusCode);
    }

    [Fact]
    public async Task B4_R4_05_ProtectedParentVault_ContentsWithChildren_ReturnsEmptyEvenWithOrdinaryChild()
    {
        using var client = CreateClient(_adminApiKey);

        var resp = await client.GetAsync($"/api/v1/vaults/{_protectedParentVaultId:D}/contents?includeChildren=true");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var contents = await resp.Content.ReadFromJsonAsync<VaultContentsResponse>();
        Assert.NotNull(contents);
        Assert.Empty(contents!.Items);
        Assert.Equal(0, contents.TotalItems);
    }

    private sealed class SeedActor(Guid id) : IPortableActorProvider { public Guid? ActorId => id; }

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
