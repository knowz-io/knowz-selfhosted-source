using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.Core.Models;
using Knowz.SelfHosted.API.Middleware;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Round 2 Boundary 4 (B4-R2-01) security regression tests proving end-to-end
/// enforcement of <c>X-Knowz-Mcp-Sandbox-Vault-Id</c> in <c>Knowz.SelfHosted.API</c>
/// across middleware trust, OrdinaryFileScope / attach_files, topics, entities,
/// statistics / knowledge list projections, and ask_question descendant scoping.
/// </summary>
public sealed class Round2SelfHostedMcpSandboxTests : IDisposable
{
    private const string SandboxHeader = "X-Knowz-Mcp-Sandbox-Vault-Id";
    private const string ServiceKeyHeader = "X-Service-Key";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly IOpenAIService _ai = Substitute.For<IOpenAIService>();
    private readonly ISearchService _search = Substitute.For<ISearchService>();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r2_{Guid.NewGuid():N}");

    private readonly string _serviceKey = $"sh_svc_{Guid.NewGuid():N}";
    private readonly string _adminApiKey = $"ksh_admin_{Guid.NewGuid():N}";
    private readonly string _otherUserApiKey = $"ksh_other_{Guid.NewGuid():N}";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _adminUserId = Guid.NewGuid();
    private readonly Guid _otherUserId = Guid.NewGuid();

    private readonly Guid _vaultA = Guid.NewGuid();
    private readonly Guid _childVaultA1 = Guid.NewGuid();
    private readonly Guid _vaultB = Guid.NewGuid();

    private readonly Guid _itemA = Guid.NewGuid();
    private readonly Guid _itemChildA1 = Guid.NewGuid();
    private readonly Guid _itemB = Guid.NewGuid();
    private readonly Guid _multiVaultItem = Guid.NewGuid();
    private readonly Guid _unassignedItem = Guid.NewGuid();

    private readonly Guid _topicA = Guid.NewGuid();
    private readonly Guid _topicB = Guid.NewGuid();
    private readonly Guid _topicMixed = Guid.NewGuid();
    private readonly Guid _emptyTopicC = Guid.NewGuid();

    private readonly Guid _personVaultA = Guid.NewGuid();
    private readonly Guid _personKnowledgeA = Guid.NewGuid();
    private readonly Guid _personVaultB = Guid.NewGuid();
    private readonly Guid _locationA = Guid.NewGuid();
    private readonly Guid _locationB = Guid.NewGuid();
    private readonly Guid _eventA = Guid.NewGuid();
    private readonly Guid _eventB = Guid.NewGuid();

    private readonly Guid _fileInVaultB = Guid.NewGuid();
    private readonly Guid _unattachedOwnFile = Guid.NewGuid();
    private readonly Guid _unattachedOtherFile = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _dbOptions;

    public Round2SelfHostedMcpSandboxTests()
    {
        var dbName = $"sh_mcp_sandbox_r2_{Guid.NewGuid():N}";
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
                return new AnswerResponse
                {
                    Answer = "Synthesized answer",
                    SourceKnowledgeIds = results.Select(r => r.KnowledgeId).ToList(),
                    Confidence = 0.9
                };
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
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();

        db.Tenants.Add(new Tenant { Id = _tenantId, Name = "Fixture Tenant", Slug = "fixture-r2", IsActive = true });

        // Admin user with HasAllVaultsAccess = true — proves sandbox narrows even all-vault users.
        db.Users.AddRange(
            new User
            {
                Id = _adminUserId,
                TenantId = _tenantId,
                Username = "admin-r2",
                ApiKey = _adminApiKey,
                PasswordHash = "unused",
                Role = UserRole.Admin,
                IsActive = true
            },
            new User
            {
                Id = _otherUserId,
                TenantId = _tenantId,
                Username = "other-r2",
                ApiKey = _otherUserApiKey,
                PasswordHash = "unused",
                Role = UserRole.User,
                IsActive = true
            });

        db.UserPermissions.Add(new UserPermissions
        {
            UserId = _adminUserId,
            TenantId = _tenantId,
            HasAllVaultsAccess = true,
            CanCreateVaults = true
        });

        db.Vaults.AddRange(
            new Vault { Id = _vaultA, TenantId = _tenantId, Name = "Vault A" },
            new Vault { Id = _childVaultA1, TenantId = _tenantId, Name = "Child Vault A1", ParentVaultId = _vaultA },
            new Vault { Id = _vaultB, TenantId = _tenantId, Name = "Vault B Secret" });

        db.VaultAncestors.Add(new VaultAncestor
        {
            AncestorVaultId = _vaultA,
            DescendantVaultId = _childVaultA1,
            Depth = 1
        });

        db.Topics.AddRange(
            new Topic { Id = _topicA, TenantId = _tenantId, Name = "Topic A Only", Description = "A desc" },
            new Topic { Id = _topicB, TenantId = _tenantId, Name = "Topic B Secret", Description = "B secret desc" },
            new Topic { Id = _topicMixed, TenantId = _tenantId, Name = "Topic Mixed", Description = "Mixed desc" },
            new Topic { Id = _emptyTopicC, TenantId = _tenantId, Name = "Empty Foreign Topic", Description = "Empty secret desc" });

        db.KnowledgeItems.AddRange(
            new Knowledge { Id = _itemA, TenantId = _tenantId, Title = "Alpha Note", Content = "Alpha body", TopicId = _topicA },
            new Knowledge { Id = _itemChildA1, TenantId = _tenantId, Title = "Child A1 Secret", Content = "Child body" },
            new Knowledge { Id = _itemB, TenantId = _tenantId, Title = "Beta Secret", Content = "Beta body", TopicId = _topicB },
            new Knowledge { Id = _multiVaultItem, TenantId = _tenantId, Title = "Shared Multi Vault Note", Content = "Multi body", TopicId = _topicMixed },
            new Knowledge { Id = _unassignedItem, TenantId = _tenantId, Title = "Unassigned Orphan Note", Content = "Orphan body" });

        // Also put an ItemB-only item into TopicMixed to test mixed-topic item filtering
        var mixedForeignItem = Guid.NewGuid();
        db.KnowledgeItems.Add(new Knowledge
        {
            Id = mixedForeignItem,
            TenantId = _tenantId,
            Title = "Mixed Foreign B Item",
            Content = "Should not appear in Vault A sandbox",
            TopicId = _topicMixed
        });

        db.KnowledgeVaults.AddRange(
            new KnowledgeVault { KnowledgeId = _itemA, VaultId = _vaultA, TenantId = _tenantId, IsPrimary = true },
            new KnowledgeVault { KnowledgeId = _itemChildA1, VaultId = _childVaultA1, TenantId = _tenantId, IsPrimary = true },
            new KnowledgeVault { KnowledgeId = _itemB, VaultId = _vaultB, TenantId = _tenantId, IsPrimary = true },
            new KnowledgeVault { KnowledgeId = mixedForeignItem, VaultId = _vaultB, TenantId = _tenantId, IsPrimary = true },
            // Multi-vault item has Vault B as PRIMARY and Vault A as SECONDARY to catch primary-vault-name leakage.
            new KnowledgeVault { KnowledgeId = _multiVaultItem, VaultId = _vaultB, TenantId = _tenantId, IsPrimary = true },
            new KnowledgeVault { KnowledgeId = _multiVaultItem, VaultId = _vaultA, TenantId = _tenantId, IsPrimary = false });

        db.Persons.AddRange(
            new Person { Id = _personVaultA, TenantId = _tenantId, Name = "Alice VaultA" },
            new Person { Id = _personKnowledgeA, TenantId = _tenantId, Name = "Aaron KnowledgeA" },
            new Person { Id = _personVaultB, TenantId = _tenantId, Name = "Bob VaultB Secret" });
        db.VaultPersons.AddRange(
            new VaultPerson { VaultId = _vaultA, PersonId = _personVaultA },
            new VaultPerson { VaultId = _vaultB, PersonId = _personVaultB });
        db.KnowledgePersons.Add(new KnowledgePerson { KnowledgeId = _itemA, PersonId = _personKnowledgeA });

        db.Locations.AddRange(
            new Location { Id = _locationA, TenantId = _tenantId, Name = "Austin Office A" },
            new Location { Id = _locationB, TenantId = _tenantId, Name = "Berlin Bunker B" });
        db.KnowledgeLocations.AddRange(
            new KnowledgeLocation { KnowledgeId = _itemA, LocationId = _locationA },
            new KnowledgeLocation { KnowledgeId = _itemB, LocationId = _locationB });

        db.Events.AddRange(
            new Event { Id = _eventA, TenantId = _tenantId, Name = "Summit A" },
            new Event { Id = _eventB, TenantId = _tenantId, Name = "Classified Offsite B" });
        db.KnowledgeEvents.AddRange(
            new KnowledgeEvent { KnowledgeId = _itemA, EventId = _eventA },
            new KnowledgeEvent { KnowledgeId = _itemB, EventId = _eventB });

        db.FileRecords.AddRange(
            new FileRecord { Id = _fileInVaultB, TenantId = _tenantId, FileName = "vaultb-secret.pdf", StagedByUserId = _adminUserId },
            new FileRecord { Id = _unattachedOwnFile, TenantId = _tenantId, FileName = "own-staged.txt", StagedByUserId = _adminUserId },
            new FileRecord { Id = _unattachedOtherFile, TenantId = _tenantId, FileName = "other-staged.txt", StagedByUserId = _otherUserId });

        db.FileAttachments.Add(new FileAttachment
        {
            FileRecordId = _fileInVaultB,
            KnowledgeId = _itemB,
            TenantId = _tenantId
        });

        db.SaveChanges();
    }

    private HttpClient CreateClient(Guid? sandboxVaultId = null, bool includeServiceKey = true, string? overrideServiceKey = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", _adminApiKey);
        if (sandboxVaultId.HasValue)
            client.DefaultRequestHeaders.Add(SandboxHeader, sandboxVaultId.Value.ToString("D"));
        if (includeServiceKey)
            client.DefaultRequestHeaders.Add(ServiceKeyHeader, overrideServiceKey ?? _serviceKey);
        return client;
    }

    [Fact]
    public async Task B4_R2_01_SandboxHeader_WithoutValidServiceKey_FailsClosedWith403()
    {
        using var noKeyClient = CreateClient(_vaultA, includeServiceKey: false);
        var noKeyResponse = await noKeyClient.GetAsync("/api/v1/vaults");
        Assert.Equal(HttpStatusCode.Forbidden, noKeyResponse.StatusCode);

        using var wrongKeyClient = CreateClient(_vaultA, includeServiceKey: true, overrideServiceKey: $"wrong_{Guid.NewGuid():N}");
        var wrongKeyResponse = await wrongKeyClient.GetAsync("/api/v1/vaults");
        Assert.Equal(HttpStatusCode.Forbidden, wrongKeyResponse.StatusCode);
    }

    [Fact]
    public async Task B4_R2_01_SandboxHeader_MalformedEmptyOrConflicting_FailsClosedWith400()
    {
        foreach (var badValue in new[] { "   ", "not-a-guid", Guid.Empty.ToString("D") })
        {
            using var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Api-Key", _adminApiKey);
            client.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceKey);
            client.DefaultRequestHeaders.TryAddWithoutValidation(SandboxHeader, badValue);

            var resp = await client.GetAsync("/api/v1/vaults");
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // Explicitly verify empty header value ("") via direct middleware invocation (HttpClient omits empty values on wire)
        var emptyCtx = new DefaultHttpContext();
        emptyCtx.Request.Headers[SandboxHeader] = "";
        emptyCtx.Request.Headers[ServiceKeyHeader] = _serviceKey;
        var nextCalled = false;
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MCP:ServiceKey"] = _serviceKey })
            .Build();
        var mw = new McpSandboxMiddleware(_ => { nextCalled = true; return Task.CompletedTask; }, cfg, NullLogger<McpSandboxMiddleware>.Instance);
        var sandboxCtx = new McpSandboxContext();
        await mw.InvokeAsync(emptyCtx, sandboxCtx);
        Assert.Equal(StatusCodes.Status400BadRequest, emptyCtx.Response.StatusCode);
        Assert.False(nextCalled);
        Assert.Null(sandboxCtx.SandboxVaultId);

        using var conflictingClient = _factory.CreateClient();
        conflictingClient.DefaultRequestHeaders.Add("X-Api-Key", _adminApiKey);
        conflictingClient.DefaultRequestHeaders.Add(ServiceKeyHeader, _serviceKey);
        conflictingClient.DefaultRequestHeaders.TryAddWithoutValidation(SandboxHeader, new[] { _vaultA.ToString("D"), _vaultB.ToString("D") });

        var conflictResp = await conflictingClient.GetAsync("/api/v1/vaults");
        Assert.Equal(HttpStatusCode.BadRequest, conflictResp.StatusCode);
    }

    [Fact]
    public async Task B4_R2_01_SandboxHeader_NarrowsAdminAndFileCustody_BlocksCrossVaultAttachmentsAndAllowsOwnUnattached()
    {
        using var client = CreateClient(_vaultA);

        // Admin user narrowed strictly to [VaultA]
        var vaults = await client.GetFromJsonAsync<VaultListResponse>("/api/v1/vaults");
        Assert.NotNull(vaults);
        var onlyVault = Assert.Single(vaults!.Vaults);
        Assert.Equal(_vaultA, onlyVault.Id);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/vaults/{_vaultB}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/knowledge/{_itemB}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/knowledge/{_unassignedItem}")).StatusCode);

        // attach_files custody: foreign vault file & other user's unattached file MUST be rejected!
        var foreignFileAttach = await client.PostAsJsonAsync(
            $"/api/v1/knowledge/{_itemA}/attachments/",
            new { fileRecordId = _fileInVaultB });
        Assert.Equal(HttpStatusCode.NotFound, foreignFileAttach.StatusCode);

        var otherUserFileAttach = await client.PostAsJsonAsync(
            $"/api/v1/knowledge/{_itemA}/attachments/",
            new { fileRecordId = _unattachedOtherFile });
        Assert.Equal(HttpStatusCode.NotFound, otherUserFileAttach.StatusCode);

        // Attaching to foreign-vault item MUST also be rejected!
        var foreignTargetAttach = await client.PostAsJsonAsync(
            $"/api/v1/knowledge/{_itemB}/attachments/",
            new { fileRecordId = _unattachedOwnFile });
        Assert.Equal(HttpStatusCode.NotFound, foreignTargetAttach.StatusCode);

        // Unattached file staged by the SAME caller CAN be attached to an item in VaultA!
        var ownFileAttach = await client.PostAsJsonAsync(
            $"/api/v1/knowledge/{_itemA}/attachments/",
            new { fileRecordId = _unattachedOwnFile });
        Assert.Equal(HttpStatusCode.Created, ownFileAttach.StatusCode);
    }

    [Fact]
    public async Task B4_R2_01_Topics_EnforceVaultIdAndSandbox_NoForeignOrEmptyTopicLeak()
    {
        using var client = CreateClient(_vaultA);

        // List topics: ONLY Topic A (count 1) and Topic Mixed (count 1, NOT 2). Never Topic B or Empty Topic C.
        var list = await client.GetFromJsonAsync<TopicListResponse>("/api/v1/topics");
        Assert.NotNull(list);
        Assert.DoesNotContain(list!.Topics, t => t.Id == _topicB || t.Id == _emptyTopicC);
        Assert.Equal(2, list.Topics.Count);
        var mixedTopic = Assert.Single(list.Topics, t => t.Id == _topicMixed);
        Assert.Equal(1, mixedTopic.KnowledgeCount);

        // Foreign topic and empty foreign topic return 404 (no metadata leak)
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/topics/{_topicB}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/topics/{_emptyTopicC}")).StatusCode);

        // Mixed topic returns ONLY the Vault A item and projects Vault A (NOT foreign primary Vault B)
        var mixedDetails = await client.GetFromJsonAsync<TopicDetailResponse>($"/api/v1/topics/{_topicMixed}");
        Assert.NotNull(mixedDetails);
        var singleItem = Assert.Single(mixedDetails!.KnowledgeItems);
        Assert.Equal(_multiVaultItem, singleItem.Id);
        Assert.Equal(_vaultA, singleItem.VaultId);
        Assert.Equal("Vault A", singleItem.VaultName);

        // Conflicting vaultId query param fails closed with 403
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/topics?vaultId={_vaultB}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/topics/{_topicA}?vaultId={_vaultB}")).StatusCode);

        // Non-sandboxed explicit ?vaultId=VaultA also scopes topics strictly
        using var unscopedClient = CreateClient(sandboxVaultId: null, includeServiceKey: false);
        var explicitList = await unscopedClient.GetFromJsonAsync<TopicListResponse>($"/api/v1/topics?vaultId={_vaultA}");
        Assert.NotNull(explicitList);
        Assert.DoesNotContain(explicitList!.Topics, t => t.Id == _topicB || t.Id == _emptyTopicC);
        Assert.Equal(2, explicitList.Topics.Count);
    }

    [Fact]
    public async Task B4_R2_01_FindEntities_EnforceVaultIdAndSandbox_AcrossPersonLocationEvent()
    {
        using var client = CreateClient(_vaultA);

        var persons = await client.GetFromJsonAsync<EntitySearchResponse>("/api/v1/entities?type=person");
        Assert.NotNull(persons);
        Assert.Contains(persons!.Entities, e => e.Id == _personVaultA);
        Assert.Contains(persons.Entities, e => e.Id == _personKnowledgeA);
        Assert.DoesNotContain(persons.Entities, e => e.Id == _personVaultB);

        var locations = await client.GetFromJsonAsync<EntitySearchResponse>("/api/v1/entities?type=location");
        Assert.NotNull(locations);
        var onlyLoc = Assert.Single(locations!.Entities);
        Assert.Equal(_locationA, onlyLoc.Id);

        var events = await client.GetFromJsonAsync<EntitySearchResponse>("/api/v1/entities?type=event");
        Assert.NotNull(events);
        var onlyEvent = Assert.Single(events!.Entities);
        Assert.Equal(_eventA, onlyEvent.Id);

        // Conflicting vaultId fails closed with 403
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/entities?type=person&vaultId={_vaultB}")).StatusCode);

        // Non-sandboxed explicit ?vaultId=VaultA scopes entities strictly
        using var unscopedClient = CreateClient(sandboxVaultId: null, includeServiceKey: false);
        var explicitPersons = await unscopedClient.GetFromJsonAsync<EntitySearchResponse>($"/api/v1/entities?type=person&vaultId={_vaultA}");
        Assert.NotNull(explicitPersons);
        Assert.DoesNotContain(explicitPersons!.Entities, e => e.Id == _personVaultB);
        Assert.Equal(2, explicitPersons.Entities.Count);
    }

    [Fact]
    public async Task B4_R2_01_GetStatisticsAndListKnowledge_EnforceSandboxAndNeverLeakForeignPrimaryVaultName()
    {
        using var client = CreateClient(_vaultA);

        // Statistics: only Vault A items (itemA + multiVaultItem = 2), NEVER Vault B or unassigned item, and ByVault NEVER contains "Vault B Secret"
        var stats = await client.GetFromJsonAsync<KnowledgeStatsResponse>("/api/v1/knowledge/stats");
        Assert.NotNull(stats);
        Assert.Equal(2, stats!.TotalKnowledgeItems);
        var vaultStat = Assert.Single(stats.ByVault);
        Assert.Equal("Vault A", vaultStat.Vault);
        Assert.Equal(2, vaultStat.Count);

        // Conflicting vaultId on stats fails closed with 403
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/knowledge/stats?vaultId={_vaultB}")).StatusCode);

        // List knowledge: multi-vault item whose primary is Vault B MUST project Vault A, NEVER "Vault B Secret"
        var list = await client.GetFromJsonAsync<KnowledgeListResponse>("/api/v1/knowledge");
        Assert.NotNull(list);
        Assert.Equal(2, list!.TotalItems);
        Assert.DoesNotContain(list.Items, i => i.Id == _itemB || i.Id == _unassignedItem || i.Id == _itemChildA1);
        var projectedMulti = Assert.Single(list.Items, i => i.Id == _multiVaultItem);
        Assert.Equal(_vaultA, projectedMulti.VaultId);
        Assert.Equal("Vault A", projectedMulti.VaultName);

        // Get single knowledge item also redacts foreign Vault B from Vaults array
        var detail = await client.GetFromJsonAsync<KnowledgeItemResponse>($"/api/v1/knowledge/{_multiVaultItem}");
        Assert.NotNull(detail);
        var singleVaultRef = Assert.Single(detail!.Vaults);
        Assert.Equal(_vaultA, singleVaultRef.Id);
        Assert.Equal("Vault A", singleVaultRef.Name);
    }

    [Fact]
    public async Task B4_R2_01_AskQuestion_WhenSandboxed_ForcesIncludeDescendantsFalseAndBlocksChildVaultEscape()
    {
        bool? observedIncludeDescendants = null;
        Guid? observedVaultId = null;

        _search.HybridSearchAsync(
                Arg.Any<string>(),
                Arg.Any<float[]?>(),
                Arg.Any<Guid?>(),
                Arg.Any<bool>(),
                Arg.Any<List<string>?>(),
                Arg.Any<bool>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                observedVaultId = call.ArgAt<Guid?>(2);
                observedIncludeDescendants = call.ArgAt<bool>(3);
                // Return items from Vault A, Child Vault A1, and Unassigned to verify post-filter drops non-VaultA too
                return new List<SearchResultItem>
                {
                    new() { KnowledgeId = _itemA, Title = "Alpha Note", Content = "Alpha body", Summary = "Alpha summary", VaultName = "Vault A", KnowledgeType = "Note", Score = 0.95 },
                    new() { KnowledgeId = _itemChildA1, Title = "Child A1 Secret", Content = "Child body", Summary = "Child summary", VaultName = "Child Vault A1", KnowledgeType = "Note", Score = 0.92 },
                    new() { KnowledgeId = _unassignedItem, Title = "Unassigned Orphan Note", Content = "Orphan body", Summary = "Orphan summary", VaultName = null, KnowledgeType = "Note", Score = 0.90 },
                };
            });

        using var client = CreateClient(_vaultA);

        // Conflicting vaultId fails closed with 403
        var conflict = await client.PostAsJsonAsync("/api/v1/ask", new
        {
            question = "Tell me secrets",
            vaultId = _vaultB.ToString("D"),
            includeDescendants = true
        });
        Assert.Equal(HttpStatusCode.Forbidden, conflict.StatusCode);

        // Valid sandboxed ask_question even with includeDescendants: true MUST force includeDescendants: false
        var response = await client.PostAsJsonAsync("/api/v1/ask", new
        {
            question = "Tell me about Alpha",
            vaultId = _vaultA.ToString("D"),
            includeDescendants = true
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(_vaultA, observedVaultId);
        Assert.Equal(false, observedIncludeDescendants);

        var body = await response.Content.ReadFromJsonAsync<AskAnswerResponse>();
        Assert.NotNull(body);
        var source = Assert.Single(body!.Sources);
        Assert.Equal(_itemA, source.KnowledgeId);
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
