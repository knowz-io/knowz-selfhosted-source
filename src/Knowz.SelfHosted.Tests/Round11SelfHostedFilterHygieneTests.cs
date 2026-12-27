using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.API.Endpoints;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// Round 11 Boundary 1 regression tests (B1-R11-H1):
/// Eliminates EF Core 10 nested IgnoreQueryFilters() propagation across Self-Hosted
/// OrdinaryKnowledge, EntityService, TopicService, TagEndpoints, KnowledgeEndpoints,
/// and OrdinaryFileScope, and enforces explicit TenantId pinning on KnowledgeVaults queries.
/// </summary>
public sealed class Round11SelfHostedFilterHygieneTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"knowz_sh_r11_b1_{Guid.NewGuid():N}");
    private readonly string _restrictedUserKey = $"ksh_r11_rusr_{Guid.NewGuid():N}";
    private readonly string _adminKey = $"ksh_r11_adm_{Guid.NewGuid():N}";

    private readonly Guid _tenantA = Guid.NewGuid();
    private readonly Guid _tenantB = Guid.NewGuid();
    private readonly Guid _adminUserId = Guid.NewGuid();
    private readonly Guid _restrictedUserId = Guid.NewGuid();
    private readonly Guid _vaultA = Guid.NewGuid();
    private readonly Guid _vaultB = Guid.NewGuid();
    private readonly Guid _protectedVault = Guid.NewGuid();

    private readonly DbContextOptions<SelfHostedDbContext> _inMemoryOptions;
    private readonly WebApplicationFactory<Program> _factory;

    public Round11SelfHostedFilterHygieneTests()
    {
        Directory.CreateDirectory(_directory);
        var dbName = $"sh_r11_b1_{Guid.NewGuid():N}";
        _inMemoryOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var legacyKey = $"legacy_r11_{Guid.NewGuid():N}";
        var jwtMarker = $"synthetic-r11-jwt-{Guid.NewGuid():N}";

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fixture;");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("SelfHosted:ApiKey", legacyKey);
            builder.UseSetting("SelfHosted:JwtSecret", jwtMarker);
            builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
            builder.UseSetting("Storage:Local:RootPath", _directory);

            builder.ConfigureServices(services =>
            {
                foreach (var bgType in new[]
                         {
                             typeof(EnrichmentBackgroundService),
                             typeof(GitSyncBackgroundService),
                             typeof(PlatformConnectionMigrationService)
                         })
                {
                    var d = services.SingleOrDefault(x => x.ImplementationType == bgType);
                    if (d != null) services.Remove(d);
                }

                services.RemoveAll<DbContextOptions<SelfHostedDbContext>>();
                services.RemoveAll<DbContextOptions>();
                services.RemoveAll<SelfHostedDbContext>();
                services.RemoveAll<IDbContextFactory<SelfHostedDbContext>>();
                services.AddSingleton(_inMemoryOptions);
                services.AddScoped(sp => new SelfHostedDbContext(
                    sp.GetRequiredService<DbContextOptions<SelfHostedDbContext>>(),
                    sp.GetRequiredService<ITenantProvider>(),
                    sp.GetService<IPortableActorProvider>()));
                services.AddScoped<IDbContextFactory<SelfHostedDbContext>, TestDbContextFactory>();
            });
        });

        SeedTenantsAndUsers();
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_directory))
        {
            try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void B1_R11_H1_SelfHosted_OrdinaryKnowledge_ToQueryString_PreservesGlobalFiltersOnIncludedNavigations()
    {
        var npgsqlOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=knowz_selfhosted_sql_check;Username=knowz")
            .Options;

        using var db = new SelfHostedDbContext(npgsqlOptions, new StaticTenantProvider(_tenantA));

        // Compose OrdinaryKnowledge with .Include(k => k.Tags) and .Include(k => k.Topic)
        // and verify EF Core 10 retains global TenantId + !IsDeleted query filters on the
        // included Tags and Topic navigations (no nested IgnoreQueryFilters propagation).
        var query = BuildOrdinaryKnowledgeForSqlCheck(db)
            .Include(k => k.Tags)
            .Include(k => k.Topic);

        Assert.False(
            ContainsIgnoreQueryFiltersCall(query.Expression),
            "B1-R11-H1: OrdinaryKnowledge must never embed nested IgnoreQueryFilters() inside a composed query tree");

        var sql = query.ToQueryString();
        Assert.DoesNotContain("ShVaultCryptoContextLinks", sql, StringComparison.Ordinal);
        // Global filters on Topic and Tags must remain intact in the generated SQL
        Assert.Matches(@"(?is)LEFT JOIN ""Topics"".*""IsDeleted""", sql);
        Assert.Matches(@"(?is)""Tags"".*""IsDeleted""", sql);
    }

    [Fact]
    public async Task B1_R11_H1_SelfHosted_OrdinaryFileScope_FileIdsAsync_HasNoNestedIgnoreQueryFilters()
    {
        var itemOrdinaryId = Guid.NewGuid();
        var itemProtectedId = Guid.NewGuid();
        var ordinaryFileId = Guid.NewGuid();
        var sealedFileId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using (var seedDb = CreateDb(_tenantA))
        {
            seedDb.KnowledgeItems.AddRange(
                new Knowledge
                {
                    Id = itemOrdinaryId,
                    TenantId = _tenantA,
                    Title = "Ordinary File Owner",
                    Content = "Plaintext",
                    CreatedAt = now,
                    UpdatedAt = now
                },
                new Knowledge
                {
                    Id = itemProtectedId,
                    TenantId = _tenantA,
                    Title = "Protected File Owner",
                    Content = "Protected",
                    CreatedAt = now,
                    UpdatedAt = now
                });
            seedDb.KnowledgeVaults.AddRange(
                new KnowledgeVault
                {
                    TenantId = _tenantA,
                    KnowledgeId = itemOrdinaryId,
                    VaultId = _vaultA,
                    IsPrimary = true
                },
                new KnowledgeVault
                {
                    TenantId = _tenantA,
                    KnowledgeId = itemProtectedId,
                    VaultId = _protectedVault,
                    IsPrimary = true
                });
            seedDb.FileRecords.AddRange(
                new FileRecord
                {
                    Id = ordinaryFileId,
                    TenantId = _tenantA,
                    FileName = "plain.txt",
                    ContentType = "text/plain",
                    SizeBytes = 10,
                    CreatedAt = now,
                    UpdatedAt = now
                },
                new FileRecord
                {
                    Id = sealedFileId,
                    TenantId = _tenantA,
                    FileName = "sealed.bin",
                    ContentType = "application/octet-stream",
                    SizeBytes = 10,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            seedDb.FileAttachments.AddRange(
                new FileAttachment
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantA,
                    FileRecordId = ordinaryFileId,
                    KnowledgeId = itemOrdinaryId,
                    CreatedAt = now
                },
                new FileAttachment
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantA,
                    FileRecordId = sealedFileId,
                    KnowledgeId = itemProtectedId,
                    CreatedAt = now
                });
            seedDb.ShSealedFiles.Add(new ShSealedFile
            {
                Id = sealedFileId,
                TenantId = _tenantA,
                VaultId = _protectedVault,
                KnowledgeId = itemProtectedId,
                OriginalFileId = sealedFileId,
                BlobStorageId = sealedFileId,
                IsDeleted = true,
                CreatedAt = now,
                UpdatedAt = now
            });
            await seedDb.SaveChangesAsync();
        }

        await using var db = CreateDb(_tenantA);
        var scopeType = typeof(TagEndpoints).Assembly.GetType("Knowz.SelfHosted.API.Endpoints.OrdinaryFileScope")!;
        var fileGrantType = typeof(TagEndpoints).Assembly.GetType("Knowz.SelfHosted.API.Endpoints.FileGrant")!;
        var readGrant = Enum.Parse(fileGrantType, "Read");

        var scope = Activator.CreateInstance(
            scopeType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            [db, _adminUserId, _tenantA, true, null],
            null)!;

        var fileIdsMethod = scopeType.GetMethod("FileIdsAsync", BindingFlags.Instance | BindingFlags.Public)!;
        var fileIdsTask = (Task<IQueryable<Guid>>)fileIdsMethod.Invoke(scope, [readGrant, CancellationToken.None, null])!;
        var fileIdsQuery = await fileIdsTask;

        Assert.False(
            ContainsIgnoreQueryFiltersCall(fileIdsQuery.Expression),
            "B1-R11-H1: OrdinaryFileScope.FileIdsAsync must not embed nested IgnoreQueryFilters() in its returned IQueryable");

        var resolvedIds = await fileIdsQuery.ToListAsync();
        Assert.Contains(ordinaryFileId, resolvedIds);
        Assert.DoesNotContain(sealedFileId, resolvedIds);
    }

    [Fact]
    public async Task B1_R11_H1_SelfHosted_TagEndpoints_PinsTenantIdOnKnowledgeVaults_AndExcludesProtectedItems()
    {
        var itemInVaultBId = Guid.NewGuid();
        var itemInProtectedVaultId = Guid.NewGuid();
        var itemInVaultAId = Guid.NewGuid();
        var secretVaultBTagId = Guid.NewGuid();
        var protectedVaultTagId = Guid.NewGuid();
        var visibleVaultATagId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using (var db = CreateDb(_tenantA))
        {
            var tagVaultB = new Tag { Id = secretVaultBTagId, TenantId = _tenantA, Name = "secret-vault-b-tag", CreatedAt = now, UpdatedAt = now };
            var tagProtected = new Tag { Id = protectedVaultTagId, TenantId = _tenantA, Name = "protected-vault-tag", CreatedAt = now, UpdatedAt = now };
            var tagVaultA = new Tag { Id = visibleVaultATagId, TenantId = _tenantA, Name = "visible-vault-a-tag", CreatedAt = now, UpdatedAt = now };

            var itemA = new Knowledge { Id = itemInVaultAId, TenantId = _tenantA, Title = "Item A", Content = "A", CreatedAt = now, UpdatedAt = now };
            itemA.Tags.Add(tagVaultA);

            var itemB = new Knowledge { Id = itemInVaultBId, TenantId = _tenantA, Title = "Item B", Content = "B", CreatedAt = now, UpdatedAt = now };
            itemB.Tags.Add(tagVaultB);

            var itemProtected = new Knowledge { Id = itemInProtectedVaultId, TenantId = _tenantA, Title = "Protected Item", Content = "P", CreatedAt = now, UpdatedAt = now };
            itemProtected.Tags.Add(tagProtected);

            db.Tags.AddRange(tagVaultA, tagVaultB, tagProtected);
            db.KnowledgeItems.AddRange(itemA, itemB, itemProtected);
            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantA, KnowledgeId = itemInVaultAId, VaultId = _vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantA, KnowledgeId = itemInVaultBId, VaultId = _vaultB, IsPrimary = true },
                // Cross-tenant KnowledgeVault row (Tenant B!) referencing Tenant A's inaccessible itemB and VaultA!
                // Without explicit `kv.TenantId == tenantId` in TagEndpoints, this smuggles itemB's tag to VaultA-only callers.
                new KnowledgeVault { TenantId = _tenantB, KnowledgeId = itemInVaultBId, VaultId = _vaultA, IsPrimary = false },
                new KnowledgeVault { TenantId = _tenantA, KnowledgeId = itemInProtectedVaultId, VaultId = _protectedVault, IsPrimary = true });
            await db.SaveChangesAsync();
        }

        using var restrictedClient = _factory.CreateClient();
        restrictedClient.DefaultRequestHeaders.Add("X-Api-Key", _restrictedUserKey);

        var resp = await restrictedClient.GetAsync("/api/v1/tags");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var tags = await resp.Content.ReadFromJsonAsync<List<TagListItem>>();
        Assert.NotNull(tags);

        Assert.Contains(tags!, t => t.Name == "visible-vault-a-tag");
        Assert.DoesNotContain(tags!, t => t.Name == "secret-vault-b-tag");
        Assert.DoesNotContain(tags!, t => t.Name == "protected-vault-tag");
    }

    [Fact]
    public async Task B1_R11_H1_SelfHosted_KnowledgeRelationships_PinsTenantIdOnKnowledgeVaults_AndExcludesProtected()
    {
        var itemAId = Guid.NewGuid();
        var itemBId = Guid.NewGuid();
        var itemProtectedId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using (var db = CreateDb(_tenantA))
        {
            db.KnowledgeItems.AddRange(
                new Knowledge { Id = itemAId, TenantId = _tenantA, Title = "Item A Rel", Content = "A", CreatedAt = now, UpdatedAt = now },
                new Knowledge { Id = itemBId, TenantId = _tenantA, Title = "SECRET_VAULT_B_TITLE", Content = "B", CreatedAt = now, UpdatedAt = now },
                new Knowledge { Id = itemProtectedId, TenantId = _tenantA, Title = "SECRET_PROTECTED_TITLE", Content = "P", CreatedAt = now, UpdatedAt = now });

            db.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantA, KnowledgeId = itemAId, VaultId = _vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantA, KnowledgeId = itemBId, VaultId = _vaultB, IsPrimary = true },
                // Cross-tenant KnowledgeVault row (Tenant B!) trying to smuggle itemB into VaultA scope
                new KnowledgeVault { TenantId = _tenantB, KnowledgeId = itemBId, VaultId = _vaultA, IsPrimary = false },
                new KnowledgeVault { TenantId = _tenantA, KnowledgeId = itemProtectedId, VaultId = _protectedVault, IsPrimary = true });

            db.KnowledgeRelationships.AddRange(
                new KnowledgeRelationship
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantA,
                    SourceKnowledgeId = itemAId,
                    TargetKnowledgeId = itemBId,
                    RelationshipType = KnowledgeRelationshipType.RelatedTo,
                    CreatedAt = now,
                    UpdatedAt = now
                },
                new KnowledgeRelationship
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantA,
                    SourceKnowledgeId = itemAId,
                    TargetKnowledgeId = itemProtectedId,
                    RelationshipType = KnowledgeRelationshipType.RelatedTo,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            await db.SaveChangesAsync();
        }

        using var restrictedClient = _factory.CreateClient();
        restrictedClient.DefaultRequestHeaders.Add("X-Api-Key", _restrictedUserKey);

        var resp = await restrictedClient.GetAsync($"/api/v1/knowledge/{itemAId}/relationships");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();

        Assert.DoesNotContain("SECRET_VAULT_B_TITLE", body, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_PROTECTED_TITLE", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task B1_R11_H1_SelfHosted_EntityService_And_TopicService_ExcludeProtectedVaults_AndPreserveGlobalFilters()
    {
        var ordinaryTopicId = Guid.NewGuid();
        var protectedTopicId = Guid.NewGuid();
        var ordinaryItemId = Guid.NewGuid();
        var protectedItemId = Guid.NewGuid();
        var ordinaryPersonId = Guid.NewGuid();
        var protectedPersonId = Guid.NewGuid();
        var ordinaryLocationId = Guid.NewGuid();
        var protectedLocationId = Guid.NewGuid();
        var ordinaryEventId = Guid.NewGuid();
        var protectedEventId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using (var seedDb = CreateDb(_tenantA))
        {
            seedDb.Topics.AddRange(
                new Topic { Id = ordinaryTopicId, TenantId = _tenantA, Name = "Ordinary Topic", CreatedAt = now, UpdatedAt = now },
                new Topic { Id = protectedTopicId, TenantId = _tenantA, Name = "Protected Only Topic", CreatedAt = now, UpdatedAt = now });

            seedDb.KnowledgeItems.AddRange(
                new Knowledge { Id = ordinaryItemId, TenantId = _tenantA, Title = "Ord", Content = "c", TopicId = ordinaryTopicId, CreatedAt = now, UpdatedAt = now },
                new Knowledge { Id = protectedItemId, TenantId = _tenantA, Title = "Prot", Content = "c", TopicId = protectedTopicId, CreatedAt = now, UpdatedAt = now });

            seedDb.KnowledgeVaults.AddRange(
                new KnowledgeVault { TenantId = _tenantA, KnowledgeId = ordinaryItemId, VaultId = _vaultA, IsPrimary = true },
                new KnowledgeVault { TenantId = _tenantA, KnowledgeId = protectedItemId, VaultId = _protectedVault, IsPrimary = true });

            seedDb.Persons.AddRange(
                new Person { Id = ordinaryPersonId, TenantId = _tenantA, Name = "Alice Ordinary", CreatedAt = now, UpdatedAt = now },
                new Person { Id = protectedPersonId, TenantId = _tenantA, Name = "Bob Protected", CreatedAt = now, UpdatedAt = now });
            seedDb.KnowledgePersons.AddRange(
                new KnowledgePerson { KnowledgeId = ordinaryItemId, PersonId = ordinaryPersonId },
                new KnowledgePerson { KnowledgeId = protectedItemId, PersonId = protectedPersonId });

            seedDb.Locations.AddRange(
                new Location { Id = ordinaryLocationId, TenantId = _tenantA, Name = "Denver Ordinary", CreatedAt = now, UpdatedAt = now },
                new Location { Id = protectedLocationId, TenantId = _tenantA, Name = "Secret Bunker", CreatedAt = now, UpdatedAt = now });
            seedDb.KnowledgeLocations.AddRange(
                new KnowledgeLocation { KnowledgeId = ordinaryItemId, LocationId = ordinaryLocationId },
                new KnowledgeLocation { KnowledgeId = protectedItemId, LocationId = protectedLocationId });

            seedDb.Events.AddRange(
                new Event { Id = ordinaryEventId, TenantId = _tenantA, Name = "Launch Ordinary", CreatedAt = now, UpdatedAt = now },
                new Event { Id = protectedEventId, TenantId = _tenantA, Name = "Classified Summit", CreatedAt = now, UpdatedAt = now });
            seedDb.KnowledgeEvents.AddRange(
                new KnowledgeEvent { KnowledgeId = ordinaryItemId, EventId = ordinaryEventId },
                new KnowledgeEvent { KnowledgeId = protectedItemId, EventId = protectedEventId });

            await seedDb.SaveChangesAsync();
        }

        await using var db = CreateDb(_tenantA);
        var tenantProvider = new StaticTenantProvider(_tenantA);

        var topicService = new TopicService(
            Substitute.For<ISelfHostedRepository<Topic>>(),
            db,
            NullLogger<TopicService>.Instance);
        var topics = await topicService.ListTopicsAsync(50, CancellationToken.None);
        Assert.Contains(topics.Topics, t => t.Id == ordinaryTopicId);
        Assert.DoesNotContain(topics.Topics, t => t.Id == protectedTopicId);

        var entityService = new EntityService(
            Substitute.For<ISelfHostedRepository<Person>>(),
            Substitute.For<ISelfHostedRepository<Location>>(),
            Substitute.For<ISelfHostedRepository<Event>>(),
            tenantProvider,
            NullLogger<EntityService>.Instance,
            db);

        var persons = await entityService.FindEntitiesAsync("person", null, 50, CancellationToken.None);
        Assert.Contains(persons.Entities, p => p.Id == ordinaryPersonId);
        Assert.DoesNotContain(persons.Entities, p => p.Id == protectedPersonId);

        var locations = await entityService.FindEntitiesAsync("location", null, 50, CancellationToken.None);
        Assert.Contains(locations.Entities, l => l.Id == ordinaryLocationId);
        Assert.DoesNotContain(locations.Entities, l => l.Id == protectedLocationId);

        var events = await entityService.FindEntitiesAsync("event", null, 50, CancellationToken.None);
        Assert.Contains(events.Entities, e => e.Id == ordinaryEventId);
        Assert.DoesNotContain(events.Entities, e => e.Id == protectedEventId);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static IQueryable<Knowledge> BuildOrdinaryKnowledgeForSqlCheck(SelfHostedDbContext db)
    {
        // Invoke either the post-fix OrdinaryKnowledge(db, IReadOnlyCollection<Guid>) overload
        // or the legacy 1-arg OrdinaryKnowledge(db) overload so this test runs cleanly in both RED and GREEN.
        var twoArg = typeof(KnowledgeService).GetMethod(
            "OrdinaryKnowledge",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(SelfHostedDbContext), typeof(IReadOnlyCollection<Guid>)]);
        if (twoArg is not null)
        {
            return (IQueryable<Knowledge>)twoArg.Invoke(null, [db, new HashSet<Guid> { Guid.NewGuid() }])!;
        }

        var oneArg = typeof(KnowledgeService).GetMethod(
            "OrdinaryKnowledge",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(SelfHostedDbContext)])!;
        return (IQueryable<Knowledge>)oneArg.Invoke(null, [db])!;
    }

    private static bool ContainsIgnoreQueryFiltersCall(Expression expression)
    {
        var finder = new IgnoreQueryFiltersFinder();
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class IgnoreQueryFiltersFinder : ExpressionVisitor
    {
        private readonly HashSet<object> _visited = new(ReferenceEqualityComparer.Instance);
        public bool Found { get; private set; }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters))
            {
                Found = true;
            }
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression is ConstantExpression constant && constant.Value != null)
            {
                object? value = node.Member switch
                {
                    FieldInfo field => field.GetValue(constant.Value),
                    PropertyInfo prop when prop.GetIndexParameters().Length == 0 => prop.GetValue(constant.Value),
                    _ => null
                };
                if (value is IQueryable queryable && _visited.Add(queryable))
                {
                    Visit(queryable.Expression);
                }
            }
            return base.VisitMember(node);
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is IQueryable queryable && _visited.Add(queryable))
            {
                Visit(queryable.Expression);
            }
            return base.VisitConstant(node);
        }
    }

    private SelfHostedDbContext CreateDb(Guid tenantId)
        => new(_inMemoryOptions, new StaticTenantProvider(tenantId));

    private void SeedTenantsAndUsers()
    {
        var now = DateTime.UtcNow;
        using var db = CreateDb(_tenantA);

        db.Tenants.AddRange(
            new Tenant { Id = _tenantA, Name = "Tenant A", Slug = "tenant-a", IsActive = true, CreatedAt = now, UpdatedAt = now },
            new Tenant { Id = _tenantB, Name = "Tenant B", Slug = "tenant-b", IsActive = true, CreatedAt = now, UpdatedAt = now });

        db.Users.AddRange(
            new User
            {
                Id = _adminUserId,
                TenantId = _tenantA,
                Username = "r11-admin",
                Email = "r11-admin@example.com",
                DisplayName = "R11 Admin",
                PasswordHash = "unused",
                Role = UserRole.Admin,
                IsActive = true,
                ApiKey = _adminKey,
                CreatedAt = now,
                UpdatedAt = now
            },
            new User
            {
                Id = _restrictedUserId,
                TenantId = _tenantA,
                Username = "r11-restricted",
                Email = "r11-restricted@example.com",
                DisplayName = "R11 Restricted",
                PasswordHash = "unused",
                Role = UserRole.User,
                IsActive = true,
                ApiKey = _restrictedUserKey,
                CreatedAt = now,
                UpdatedAt = now
            });

        db.UserTenantMemberships.AddRange(
            new UserTenantMembership { Id = Guid.NewGuid(), UserId = _adminUserId, TenantId = _tenantA, Role = UserRole.Admin, IsActive = true },
            new UserTenantMembership { Id = Guid.NewGuid(), UserId = _restrictedUserId, TenantId = _tenantA, Role = UserRole.User, IsActive = true });

        db.Vaults.AddRange(
            new Vault { Id = _vaultA, TenantId = _tenantA, Name = "Vault A", IsDefault = true, CreatedAt = now, UpdatedAt = now },
            new Vault { Id = _vaultB, TenantId = _tenantA, Name = "Vault B", CreatedAt = now, UpdatedAt = now },
            new Vault { Id = _protectedVault, TenantId = _tenantA, Name = "Protected Vault", CreatedAt = now, UpdatedAt = now });

        // Mark _protectedVault as protected via ShVaultCryptoContextLinks
        db.ShVaultCryptoContextLinks.Add(new ShVaultCryptoContextLink
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantA,
            DestinationVaultId = _protectedVault,
            PortableCryptoContextId = Guid.NewGuid(),
            IsPrimaryWriteContext = true
        });

        db.UserPermissions.AddRange(
            new UserPermissions { Id = Guid.NewGuid(), TenantId = _tenantA, UserId = _adminUserId, HasAllVaultsAccess = true, CanCreateVaults = true, CreatedAt = now, UpdatedAt = now },
            new UserPermissions { Id = Guid.NewGuid(), TenantId = _tenantA, UserId = _restrictedUserId, HasAllVaultsAccess = false, CanCreateVaults = false, CreatedAt = now, UpdatedAt = now });

        db.UserVaultAccess.Add(new UserVaultAccess
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantA,
            UserId = _restrictedUserId,
            VaultId = _vaultA,
            CanRead = true,
            CanWrite = true,
            CanDelete = false,
            CanManage = false
        });

        db.SaveChanges();
    }

    private sealed class StaticTenantProvider(Guid tenantId) : ITenantProvider
    {
        public Guid TenantId => tenantId;
        public string TenantSlug => "test";
    }

    private sealed class TestDbContextFactory(DbContextOptions<SelfHostedDbContext> options, ITenantProvider tenant)
        : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenant);
    }
}
