using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

/// <summary>
/// End-to-end HTTP integration tests for Self-Hosted "Share via Knowz Cloud" endpoints
/// (<c>/api/v1/cloud-shares*</c>), covering authentication (zero anonymous routes), live
/// vault ACLs, encrypted/sealed item rejection, SSRF URL validation, Mothership relay wire
/// contract, revoke, and contribution pull-back via <see cref="ICommentService"/>.
/// </summary>
public class CloudShareEndpointsTests : IAsyncLifetime
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const string JwtSecret = "test-jwt-secret-must-be-at-least-32-characters-long!";
    private const string JwtIssuer = "knowz-selfhosted";
    private const string LegacyApiKey = "legacy-test-api-key-value";
    private const string CloudBaseUrl = "https://api.knowz.io";
    private const string CloudApiKey = "ukz_live_cloud_relay_secret_1234";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _dbName = $"CloudShareEndpointsTests-{Guid.NewGuid():N}";
    private readonly RecordingRelayHandler _relayHandler = new();
    private readonly string _storageRoot = Path.Combine(Path.GetTempPath(), $"CloudShareEndpointsTests-{Guid.NewGuid():N}");

    public CloudShareEndpointsTests()
    {
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:McpDb", "Server=(localdb);Database=fake;");
                builder.UseSetting("SelfHosted:ApiKey", LegacyApiKey);
                builder.UseSetting("SelfHosted:JwtSecret", JwtSecret);
                builder.UseSetting("SelfHosted:JwtIssuer", JwtIssuer);
                builder.UseSetting("SelfHosted:EnableSwagger", "false");
                builder.UseSetting("SelfHosted:RateLimiting:Enabled", "false");
                builder.UseSetting("Database:AutoMigrate", "false");
                builder.UseSetting("AzureKeyVault:Enabled", "false");
                builder.UseSetting("Knowz:StrictDIValidation", "false");
                builder.UseSetting("Storage:Local:RootPath", _storageRoot);

                builder.ConfigureServices(services =>
                {
                    var descriptorsToRemove = services
                        .Where(d =>
                            d.ServiceType == typeof(DbContextOptions<SelfHostedDbContext>) ||
                            d.ServiceType == typeof(DbContextOptions) ||
                            d.ServiceType == typeof(SelfHostedDbContext) ||
                            d.ServiceType == typeof(IDbContextFactory<SelfHostedDbContext>) ||
                            (d.ServiceType.IsGenericType &&
                             d.ServiceType.GetGenericTypeDefinition() == typeof(DbContextOptions<>) &&
                             d.ServiceType.GenericTypeArguments[0] == typeof(SelfHostedDbContext)))
                        .ToList();
                    foreach (var d in descriptorsToRemove)
                        services.Remove(d);

                    var tenantProvider = Substitute.For<ITenantProvider>();
                    tenantProvider.TenantId.Returns(TestTenantId);

                    services.AddSingleton(_ =>
                    {
                        var optionsBuilder = new DbContextOptionsBuilder<SelfHostedDbContext>();
                        optionsBuilder.UseInMemoryDatabase(_dbName);
                        return optionsBuilder.Options;
                    });

                    services.AddScoped(sp =>
                    {
                        var options = sp.GetRequiredService<DbContextOptions<SelfHostedDbContext>>();
                        return new SelfHostedDbContext(options, tenantProvider);
                    });

                    services.AddSingleton<IDbContextFactory<SelfHostedDbContext>>(sp =>
                    {
                        var options = sp.GetRequiredService<DbContextOptions<SelfHostedDbContext>>();
                        return new TestDbContextFactory(options, tenantProvider);
                    });

                    // Route all outbound KnowzPlatformSync calls through our recording test handler.
                    services.Configure<HttpClientFactoryOptions>("KnowzPlatformSync", options =>
                    {
                        options.HttpMessageHandlerBuilderActions.Clear();
                        options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _relayHandler);
                    });
                });
            });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        if (Directory.Exists(_storageRoot)) Directory.Delete(_storageRoot, recursive: true);
    }

    private sealed class TestDbContextFactory(DbContextOptions<SelfHostedDbContext> options, ITenantProvider tenantProvider)
        : IDbContextFactory<SelfHostedDbContext>
    {
        public SelfHostedDbContext CreateDbContext() => new(options, tenantProvider);
    }

    private sealed class RecordingRelayHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = new();
        public Func<HttpRequestMessage, string?, HttpResponseMessage>? Responder { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = null;
            if (request.Content is not null)
                body = await request.Content.ReadAsStringAsync(cancellationToken);

            request.Headers.TryGetValues("X-Api-Key", out var apiKeyValues);
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri?.ToString() ?? string.Empty,
                apiKeyValues?.FirstOrDefault(),
                body));

            if (Responder is not null)
                return Responder(request, body);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"success":true,"data":[]}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed record CapturedRequest(HttpMethod Method, string Uri, string? ApiKey, string? Body);

    private HttpClient AnonymousClient() => _factory.CreateClient();

    private HttpClient LegacyKeyClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", LegacyApiKey);
        return client;
    }

    private HttpClient UserClient(Guid userId, string role = "User", string displayName = "Alex Tester")
    {
        EnsureSeededUser(userId, role, displayName);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", BuildJwt(userId, TestTenantId, role, displayName));
        return client;
    }

    private void EnsureSeededUser(Guid userId, string role, string displayName)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();
        if (!db.Tenants.Any(t => t.Id == TestTenantId))
        {
            db.Tenants.Add(new Tenant { Id = TestTenantId, Name = "Cloud Share Test", Slug = "cloud-share-test", IsActive = true });
        }

        var parsedRole = Enum.TryParse<UserRole>(role, ignoreCase: true, out var r) ? r : UserRole.User;
        if (!db.Users.Any(u => u.Id == userId))
        {
            db.Users.Add(new User
            {
                Id = userId,
                TenantId = TestTenantId,
                Username = $"u-{userId:N}",
                DisplayName = displayName,
                PasswordHash = "unused",
                Role = parsedRole,
                IsActive = true
            });
        }

        if (!db.UserTenantMemberships.Any(m => m.UserId == userId && m.TenantId == TestTenantId))
        {
            db.UserTenantMemberships.Add(new UserTenantMembership
            {
                UserId = userId,
                TenantId = TestTenantId,
                Role = parsedRole,
                IsActive = true
            });
        }

        db.SaveChanges();
    }

    private static string BuildJwt(Guid userId, Guid tenantId, string role, string displayName)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new Claim("tenantId", tenantId.ToString()),
            new Claim("name", displayName),
            new Claim(ClaimTypes.Role, role),
            new Claim("role", role),
        };
        var token = new JwtSecurityToken(
            issuer: JwtIssuer,
            audience: JwtIssuer,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private async Task<Guid> SeedPlatformConnectionAsync(
        string url = CloudBaseUrl,
        string apiKey = CloudApiKey,
        string? displayName = "Knowz Cloud")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();
        var dp = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
        var protector = dp
            .CreateProtector("Knowz.SelfHosted.PlatformSync")
            .CreateProtector($"Knowz.SelfHosted.PlatformSync.{TestTenantId}");

        var conn = new PlatformConnection
        {
            TenantId = TestTenantId,
            PlatformApiUrl = url,
            ApiKeyProtected = protector.Protect(apiKey),
            ApiKeyLast4 = "ukz_1234",
            DisplayName = displayName,
            CreatedByUserId = Guid.NewGuid(),
            LastTestStatus = PlatformConnectionTestStatus.Ok
        };
        db.PlatformConnections.Add(conn);
        await db.SaveChangesAsync();
        return conn.Id;
    }

    private async Task<(Guid VaultId, Guid KnowledgeId)> SeedKnowledgeInVaultAsync(
        string title = "Family Recipe",
        string content = "Mix flour, water, and yeast.",
        string? summary = "Simple bread recipe",
        string vaultName = "Recipes",
        bool sealedItem = false,
        string? encryptedFieldsJson = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();

        var vault = new Vault
        {
            TenantId = TestTenantId,
            Name = vaultName
        };
        db.Vaults.Add(vault);

        var knowledge = new Knowledge
        {
            TenantId = TestTenantId,
            Title = title,
            Content = content,
            Summary = summary,
            EncryptedFieldsJson = encryptedFieldsJson
        };
        db.KnowledgeItems.Add(knowledge);

        db.KnowledgeVaults.Add(new KnowledgeVault
        {
            TenantId = TestTenantId,
            KnowledgeId = knowledge.Id,
            VaultId = vault.Id,
            IsPrimary = true
        });

        if (sealedItem)
        {
            db.ShSealedKnowledge.Add(new ShSealedKnowledge
            {
                Id = Guid.NewGuid(),
                TenantId = TestTenantId,
                KnowledgeId = knowledge.Id,
                OriginalItemId = knowledge.Id,
                Ciphertext = """{"typ":"knowz-encrypted-message-v2","ciphertext":"abc"}"""
            });
        }

        await db.SaveChangesAsync();
        return (vault.Id, knowledge.Id);
    }

    private async Task RestrictUserToVaultAsync(Guid userId, Guid? vaultId, bool canRead, bool canWrite)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();

        db.UserPermissions.Add(new UserPermissions
        {
            TenantId = TestTenantId,
            UserId = userId,
            HasAllVaultsAccess = false,
            CanCreateVaults = false
        });

        if (vaultId.HasValue)
        {
            db.UserVaultAccess.Add(new UserVaultAccess
            {
                TenantId = TestTenantId,
                UserId = userId,
                VaultId = vaultId.Value,
                CanRead = canRead,
                CanWrite = canWrite,
                CanDelete = false,
                CanManage = false
            });
        }

        await db.SaveChangesAsync();
    }

    // =========================================================================
    // 1. Authentication invariants — ZERO anonymous routes; LegacyApiKey denied
    // =========================================================================

    [Theory]
    [InlineData("GET", "/api/v1/cloud-shares/status")]
    [InlineData("GET", "/api/v1/cloud-shares")]
    [InlineData("POST", "/api/v1/cloud-shares")]
    [InlineData("DELETE", "/api/v1/cloud-shares/abc12345")]
    [InlineData("POST", "/api/v1/cloud-shares/abc12345/pull-contributions")]
    public async Task AllCloudShareEndpoints_Unauthenticated_Return401(string method, string path)
    {
        using var client = AnonymousClient();
        using var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
            req.Content = JsonContent.Create(new { knowledgeId = Guid.NewGuid() });

        var response = await client.SendAsync(req);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_relayHandler.Requests);
    }

    [Fact]
    public async Task CloudShareStatus_LegacyApiKey_Returns403()
    {
        using var client = LegacyKeyClient();
        var response = await client.GetAsync("/api/v1/cloud-shares/status");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // =========================================================================
    // 2. Connection status & unconnected / SSRF destination handling
    // =========================================================================

    [Fact]
    public async Task GetStatus_WhenNotConnected_ReturnsConnectedFalse()
    {
        using var client = UserClient(Guid.NewGuid());
        var response = await client.GetAsync("/api/v1/cloud-shares/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<CloudShareStatusDto>();
        Assert.NotNull(dto);
        Assert.False(dto!.Connected);
        Assert.Null(dto.PlatformUrl);
    }

    [Fact]
    public async Task GetStatus_WhenConnected_ReturnsDestinationMetadata()
    {
        await SeedPlatformConnectionAsync(CloudBaseUrl, CloudApiKey, "My Knowz Cloud");

        using var client = UserClient(Guid.NewGuid());
        var response = await client.GetAsync("/api/v1/cloud-shares/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<CloudShareStatusDto>();
        Assert.NotNull(dto);
        Assert.True(dto!.Connected);
        Assert.Equal("My Knowz Cloud", dto.DestinationName);
        Assert.Equal(CloudBaseUrl, dto.PlatformUrl);
    }

    [Fact]
    public async Task PublishShare_WhenNotConnected_Returns412WithoutOutboundCall()
    {
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync();
        using var client = UserClient(Guid.NewGuid());

        var response = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        Assert.Empty(_relayHandler.Requests);
    }

    [Theory]
    [InlineData("http://169.254.169.254")]
    [InlineData("https://evil.attacker.invalid")]
    [InlineData("http://api.knowz.io")]
    [InlineData("http://127.0.0.1:5050")]
    public async Task PublishShare_DisallowedOrSsrfDestinationUrl_RejectedBeforeOutboundCall(string badUrl)
    {
        await SeedPlatformConnectionAsync(badUrl, CloudApiKey, "Bad Destination");
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync();
        using var client = UserClient(Guid.NewGuid());

        var response = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_relayHandler.Requests);
    }

    // =========================================================================
    // 3. Vault ACL enforcement (read & write)
    // =========================================================================

    [Fact]
    public async Task VaultAcl_NoAccessUser_Gets403OnListPublishRevokeAndPull()
    {
        await SeedPlatformConnectionAsync();
        var (vaultId, knowledgeId) = await SeedKnowledgeInVaultAsync();
        var outsiderUserId = Guid.NewGuid();
        await RestrictUserToVaultAsync(outsiderUserId, vaultId: null, canRead: false, canWrite: false);

        using var client = UserClient(outsiderUserId);

        var listResp = await client.GetAsync($"/api/v1/cloud-shares?knowledgeId={knowledgeId}");
        Assert.Equal(HttpStatusCode.Forbidden, listResp.StatusCode);

        var postResp = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));
        Assert.Equal(HttpStatusCode.Forbidden, postResp.StatusCode);

        var delResp = await client.DeleteAsync($"/api/v1/cloud-shares/abc12345?knowledgeId={knowledgeId}");
        Assert.Equal(HttpStatusCode.Forbidden, delResp.StatusCode);

        var pullResp = await client.PostAsJsonAsync("/api/v1/cloud-shares/abc12345/pull-contributions",
            new PullCloudShareContributionsRequest(knowledgeId));
        Assert.Equal(HttpStatusCode.Forbidden, pullResp.StatusCode);

        Assert.NotEqual(Guid.Empty, vaultId);
        Assert.Empty(_relayHandler.Requests);
    }

    [Fact]
    public async Task VaultAcl_ReadOnlyUser_CanListButGets403OnPublishRevokeAndPull()
    {
        await SeedPlatformConnectionAsync();
        var (vaultId, knowledgeId) = await SeedKnowledgeInVaultAsync();
        var readerUserId = Guid.NewGuid();
        await RestrictUserToVaultAsync(readerUserId, vaultId, canRead: true, canWrite: false);

        _relayHandler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new[]
                    {
                        new
                        {
                            shortCode = "read1234",
                            shareUrl = "https://knowz.io/s/read1234",
                            title = "Family Recipe",
                            accessLevel = "Public",
                            pageLayout = "auto",
                            pagePalette = "auto",
                            isActive = true,
                            createdAt = DateTime.UtcNow,
                            pendingContributionCount = 0,
                            sourceItemId = knowledgeId
                        }
                    }
                }),
                Encoding.UTF8,
                "application/json")
        };

        using var client = UserClient(readerUserId);

        var listResp = await client.GetAsync($"/api/v1/cloud-shares?knowledgeId={knowledgeId}");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var shares = await listResp.Content.ReadFromJsonAsync<List<CloudRelayShareDto>>();
        Assert.NotNull(shares);
        Assert.Single(shares!);
        Assert.Equal("read1234", shares![0].ShortCode);

        _relayHandler.Requests.Clear();

        var postResp = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));
        Assert.Equal(HttpStatusCode.Forbidden, postResp.StatusCode);

        var delResp = await client.DeleteAsync($"/api/v1/cloud-shares/read1234?knowledgeId={knowledgeId}");
        Assert.Equal(HttpStatusCode.Forbidden, delResp.StatusCode);

        var pullResp = await client.PostAsJsonAsync("/api/v1/cloud-shares/read1234/pull-contributions",
            new PullCloudShareContributionsRequest(knowledgeId));
        Assert.Equal(HttpStatusCode.Forbidden, pullResp.StatusCode);

        Assert.Empty(_relayHandler.Requests);
    }

    // =========================================================================
    // 4. Encrypted / Sealed / Private Key rejection (400)
    // =========================================================================

    [Fact]
    public async Task PublishShare_SealedEncryptedItem_Returns400AndNeverCallsRelay()
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync(sealedItem: true);

        using var client = UserClient(Guid.NewGuid());
        var response = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_relayHandler.Requests);
    }

    [Fact]
    public async Task PublishShare_ItemWithEncryptedFields_Returns400AndNeverCallsRelay()
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync(
            encryptedFieldsJson: """{"title":{"ciphertext":"xyz"}}""");

        using var client = UserClient(Guid.NewGuid());
        var response = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_relayHandler.Requests);
    }

    [Theory]
    [InlineData("knowz-encrypted-message-v2:ciphertext-body")]
    [InlineData("AGE-SECRET-KEY-1QQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQQ")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASCBKcw\n-----END PRIVATE KEY-----")]
    public async Task PublishShare_ContentWithCiphertextEnvelopeOrPrivateKey_Returns400(string sensitiveContent)
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync(content: sensitiveContent);

        using var client = UserClient(Guid.NewGuid());
        var response = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_relayHandler.Requests);
    }

    // =========================================================================
    // 5. Publish payload shape, local link tracking, list filtering & revoke
    // =========================================================================

    [Fact]
    public async Task PublishListAndRevokeShare_FullRoundTrip_MatchesMothershipWireContract()
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync(
            title: "Grandma's Sourdough",
            content: "Feed starter 12h before baking.",
            summary: "Sourdough guide",
            vaultName: "Kitchen Vault");
        var (_, otherKnowledgeId) = await SeedKnowledgeInVaultAsync(
            title: "Other Item",
            content: "Unrelated content",
            vaultName: "Kitchen Vault");

        var createdAt = new DateTime(2026, 12, 3, 18, 0, 0, DateTimeKind.Utc);
        _relayHandler.Responder = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/v1/cloud-relay/shares")
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            success = true,
                            data = new
                            {
                                shortCode = "sourdough99",
                                shareUrl = "https://knowz.io/s/sourdough99",
                                title = "Grandma's Sourdough",
                                accessLevel = "Public",
                                pageLayout = "article",
                                pagePalette = "paper",
                                isActive = true,
                                createdAt,
                                pendingContributionCount = 2
                            }
                        }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/v1/cloud-relay/shares")
            {
                // Intentionally omit sourceItemId on sourdough99 to verify local PlatformData tracking works!
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            success = true,
                            data = new object[]
                            {
                                new
                                {
                                    shortCode = "sourdough99",
                                    shareUrl = "https://knowz.io/s/sourdough99",
                                    title = "Grandma's Sourdough",
                                    accessLevel = "Public",
                                    pageLayout = "article",
                                    pagePalette = "paper",
                                    isActive = true,
                                    createdAt,
                                    pendingContributionCount = 2
                                },
                                new
                                {
                                    shortCode = "other777",
                                    shareUrl = "https://knowz.io/s/other777",
                                    title = "Other Item",
                                    accessLevel = "Public",
                                    pageLayout = "auto",
                                    pagePalette = "auto",
                                    isActive = true,
                                    createdAt,
                                    pendingContributionCount = 0,
                                    sourceItemId = otherKnowledgeId
                                }
                            }
                        }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == "/api/v1/cloud-relay/shares/sourdough99")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (req.Method == HttpMethod.Patch || req.RequestUri!.AbsolutePath.EndsWith("/sourdough99/contributions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"success":true,"data":[]}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        using var client = UserClient(Guid.NewGuid(), displayName: "Chef Alex");

        // 1. Publish
        var publishResp = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(
            KnowledgeId: knowledgeId,
            AccessLevel: "Public",
            PageLayout: "article",
            PagePalette: "paper",
            AllowComments: true,
            AllowUploads: true,
            HostPrompt: "Share your favorite crust tips!",
            RequireApproval: true,
            AllowReactions: true,
            AllowNameOnlyContribution: true,
            Passcode: "bake2026"));

        Assert.Equal(HttpStatusCode.Created, publishResp.StatusCode);
        var shareDto = await publishResp.Content.ReadFromJsonAsync<CloudRelayShareDto>();
        Assert.NotNull(shareDto);
        Assert.Equal("sourdough99", shareDto!.ShortCode);
        Assert.Equal("https://knowz.io/s/sourdough99", shareDto.ShareUrl);

        // Verify exact Mothership wire contract on outbound POST
        var postCall = Assert.Single(_relayHandler.Requests);
        Assert.Equal(HttpMethod.Post, postCall.Method);
        Assert.Equal($"{CloudBaseUrl}/api/v1/cloud-relay/shares", postCall.Uri);
        Assert.Equal(CloudApiKey, postCall.ApiKey);
        using (var doc = JsonDocument.Parse(postCall.Body!))
        {
            var root = doc.RootElement;
            Assert.Equal("Grandma's Sourdough", root.GetProperty("title").GetString());
            Assert.Equal("Sourdough guide", root.GetProperty("summary").GetString());
            Assert.Equal("Feed starter 12h before baking.", root.GetProperty("content").GetString());
            Assert.Equal("Chef Alex", root.GetProperty("sharedByName").GetString());
            Assert.Equal("Kitchen Vault", root.GetProperty("vaultName").GetString());
            Assert.Equal("Knowledge", root.GetProperty("targetKind").GetString());
            Assert.Equal("article", root.GetProperty("pageLayout").GetString());
            Assert.Equal("paper", root.GetProperty("pagePalette").GetString());
            Assert.Equal("Public", root.GetProperty("accessLevel").GetString());
            Assert.True(root.GetProperty("allowComments").GetBoolean());
            Assert.True(root.GetProperty("allowUploads").GetBoolean());
            Assert.Equal(knowledgeId, root.GetProperty("sourceItemId").GetGuid());

            var exp = root.GetProperty("experience");
            Assert.Equal("Share your favorite crust tips!", exp.GetProperty("hostPrompt").GetString());
            Assert.True(exp.GetProperty("requireApproval").GetBoolean());
            Assert.True(exp.GetProperty("allowReactions").GetBoolean());
            Assert.True(exp.GetProperty("allowNameOnlyContribution").GetBoolean());
            Assert.Equal("bake2026", exp.GetProperty("passcode").GetString());
        }

        // 2. List filtered by knowledgeId — returns ONLY sourdough99 even when Mothership omitted sourceItemId
        var listResp = await client.GetAsync($"/api/v1/cloud-shares?knowledgeId={knowledgeId}");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var list = await listResp.Content.ReadFromJsonAsync<List<CloudRelayShareDto>>();
        Assert.NotNull(list);
        Assert.Single(list!);
        Assert.Equal("sourdough99", list![0].ShortCode);

        // 3. Revoke
        var delResp = await client.DeleteAsync($"/api/v1/cloud-shares/sourdough99?knowledgeId={knowledgeId}");
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
        Assert.Contains(_relayHandler.Requests,
            r => r.Method == HttpMethod.Delete && r.Uri == $"{CloudBaseUrl}/api/v1/cloud-relay/shares/sourdough99");
    }

    // =========================================================================
    // 6. Contribution pull-back, ICommentService import, deduplication & ack
    // =========================================================================

    [Fact]
    public async Task PullContributions_ImportsCommentsDeduplicatesAndAcksMothership()
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync(title: "Trip Plan", content: "Kyoto itinerary");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();
            var entity = await db.KnowledgeItems.SingleAsync(k => k.Id == knowledgeId);
            entity.PlatformData = Knowz.SelfHosted.Application.Services.CloudShareMetadata.AddShortCode(entity.PlatformData, "trip2026");
            await db.SaveChangesAsync();
        }

        var ackPayloads = new List<string>();
        _relayHandler.Responder = (req, body) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/v1/cloud-relay/shares/trip2026/contributions")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            success = true,
                            data = new object[]
                            {
                                new
                                {
                                    id = "contrib-1",
                                    shortCode = "trip2026",
                                    kind = "comment",
                                    authorName = "Maya Lin",
                                    authorContact = "maya@example.com",
                                    content = "Definitely visit Fushimi Inari at sunrise!",
                                    createdAt = new DateTime(2026, 12, 3, 19, 0, 0, DateTimeKind.Utc),
                                    status = "Approved"
                                },
                                new
                                {
                                    id = "contrib-2",
                                    shortCode = "trip2026",
                                    kind = "reaction",
                                    authorName = "Sam",
                                    authorContact = (string?)null,
                                    content = "heart",
                                    createdAt = new DateTime(2026, 12, 3, 19, 1, 0, DateTimeKind.Utc),
                                    status = "Approved"
                                }
                            }
                        }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/v1/cloud-relay/shares/trip2026/contributions/ack")
            {
                ackPayloads.Add(body ?? string.Empty);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"success":true,"data":{"acked":1}}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        using var client = UserClient(Guid.NewGuid());

        // First pull: imports contrib-1 and acks both. Knowz Cloud counts reactions itself; left waiting, they fill the inbox.
        var pull1 = await client.PostAsJsonAsync(
            "/api/v1/cloud-shares/trip2026/pull-contributions",
            new PullCloudShareContributionsRequest(knowledgeId));

        Assert.Equal(HttpStatusCode.OK, pull1.StatusCode);
        var result1 = await pull1.Content.ReadFromJsonAsync<PullCloudShareContributionsResponse>();
        Assert.NotNull(result1);
        Assert.Equal(1, result1!.ImportedCount);
        Assert.Equal(1, result1.SkippedCount);

        Assert.Single(ackPayloads);
        using (var ackDoc = JsonDocument.Parse(ackPayloads[0]))
        {
            var ids = ackDoc.RootElement.GetProperty("contributionIds").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(new[] { "contrib-1", "contrib-2" }, ids);
        }

        // Verify imported comment is visible via GET /api/v1/knowledge/{id}/comments with clear source attribution
        var commentsResp = await client.GetAsync($"/api/v1/knowledge/{knowledgeId}/comments");
        Assert.Equal(HttpStatusCode.OK, commentsResp.StatusCode);
        var comments = await commentsResp.Content.ReadFromJsonAsync<List<CommentResponse>>();
        Assert.NotNull(comments);
        var imported = Assert.Single(comments!);
        Assert.Contains("Maya Lin", imported.AuthorName);
        Assert.Contains("Knowz Cloud", imported.AuthorName);
        Assert.Equal("Definitely visit Fushimi Inari at sunrise!", imported.Body);

        // Second pull with same contributions: deduplicates contrib-1 (0 imported, 2 skipped), still acks contrib-1
        var pull2 = await client.PostAsJsonAsync(
            "/api/v1/cloud-shares/trip2026/pull-contributions",
            new PullCloudShareContributionsRequest(knowledgeId));

        Assert.Equal(HttpStatusCode.OK, pull2.StatusCode);
        var result2 = await pull2.Content.ReadFromJsonAsync<PullCloudShareContributionsResponse>();
        Assert.NotNull(result2);
        Assert.Equal(0, result2!.ImportedCount);
        Assert.Equal(2, result2.SkippedCount);

        // Local comment count must remain 1 (no duplicate created)
        var commentsAfter = await (await client.GetAsync($"/api/v1/knowledge/{knowledgeId}/comments"))
            .Content.ReadFromJsonAsync<List<CommentResponse>>();
        Assert.Single(commentsAfter!);
    }

    [Fact]
    public async Task PullContributions_StoresAVisitorFileOnce_AndConfirmsItOnlyThen()
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedSharedItemAsync("files2026");
        var fileId = Guid.NewGuid();
        byte[] bytes = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        var downloadStatus = HttpStatusCode.NotFound;
        var ackAnswer = HttpStatusCode.OK;
        var acks = new List<(string[] All, string[] Files)>();
        _relayHandler.Responder = (req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/contributions/ack", StringComparison.Ordinal))
            {
                using var ack = JsonDocument.Parse(body!);
                string[] Ids(string name) => ack.RootElement.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToArray();
                acks.Add((Ids("contributionIds"), Ids("storedFileIds")));
                return new HttpResponseMessage(ackAnswer) { Content = new StringContent("""{"success":true}""", Encoding.UTF8, "application/json") };
            }
            if (path == $"/api/v1/cloud-relay/shares/files2026/contributions/{fileId}/file")
            {
                var partial = downloadStatus == HttpStatusCode.PartialContent;
                var answer = new HttpResponseMessage(downloadStatus)
                {
                    Content = new ByteArrayContent(partial ? bytes[..3] : bytes)
                };
                if (partial)
                    answer.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 2, bytes.Length);
                answer.Headers.Add("X-Knowz-Contribution-File", fileId.ToString("N"));
                return answer;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    success = true,
                    data = new object[]
                    {
                        new
                        {
                            id = fileId, shortCode = "files2026", kind = "file", authorName = "Maya Lin", content = "Our garden",
                            fileName = "../garden.png", contentType = "image/png", status = "Pending", createdAt = DateTime.UtcNow
                        }
                    }
                })
            };
        };
        using var client = UserClient(Guid.NewGuid());
        async Task<PullCloudShareContributionsResponse> PullAsync(HttpStatusCode expected = HttpStatusCode.OK)
        {
            var response = await client.PostAsJsonAsync("/api/v1/cloud-shares/files2026/pull-contributions", new PullCloudShareContributionsRequest(knowledgeId));
            Assert.Equal(expected, response.StatusCode);
            return expected == HttpStatusCode.OK ? (await response.Content.ReadFromJsonAsync<PullCloudShareContributionsResponse>())! : new(0, 0);
        }

        // The relay cannot hand the file over yet, so nothing is stored and nothing confirmed.
        Assert.Equal(new PullCloudShareContributionsResponse(0, 0, 1), await PullAsync());
        Assert.Empty(acks);

        // Content-Length describes the range, not the whole visitor file.
        downloadStatus = HttpStatusCode.PartialContent;
        Assert.Equal(new PullCloudShareContributionsResponse(0, 0, 1), await PullAsync());
        Assert.Empty(acks);

        // Stored, but the confirmation is lost. The next pull confirms again and stores nothing more.
        downloadStatus = HttpStatusCode.OK;
        ackAnswer = HttpStatusCode.ServiceUnavailable;
        await PullAsync(HttpStatusCode.BadGateway);
        ackAnswer = HttpStatusCode.OK;
        Assert.Equal(new PullCloudShareContributionsResponse(0, 1, 0), await PullAsync());
        Assert.All(acks, ack => { Assert.Equal([fileId.ToString()], ack.All); Assert.Equal([fileId.ToString()], ack.Files); });
        Assert.Equal(2, acks.Count);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();
        var comment = await db.Comments.SingleAsync(c => c.KnowledgeId == knowledgeId);
        Assert.Equal("Our garden", comment.Body);
        Assert.Contains("Maya Lin", comment.AuthorName);
        Assert.Contains("\"cloudShareStatus\":\"Pending\"", comment.PlatformData);
        var attachment = await db.FileAttachments.Include(a => a.FileRecord).SingleAsync(a => a.CommentId == comment.Id);
        Assert.Equal("garden.png", attachment.FileRecord.FileName);
        Assert.Equal("image/png", attachment.FileRecord.ContentType);
        Assert.Equal(bytes.Length, attachment.FileRecord.SizeBytes);
        var stored = await scope.ServiceProvider.GetRequiredService<IFileStorageProvider>().DownloadAsync(TestTenantId, attachment.FileRecordId);
        await using var content = stored.stream;
        var copy = new MemoryStream();
        await content.CopyToAsync(copy);
        Assert.Equal(bytes, copy.ToArray());

        // Deleting the comment here does not bring the file back.
        comment.IsDeleted = true;
        await db.SaveChangesAsync();
        Assert.Equal(0, (await PullAsync()).ImportedCount);
    }

    [Fact]
    public async Task DeleteShare_CollectsWhatWaits_AndKeepsTheShareWhileSomethingCannotBeStored()
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedSharedItemAsync("last2026");
        var (fileId, commentId) = (Guid.NewGuid(), Guid.NewGuid());
        _relayHandler.Responder = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/file", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (req.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
            object data = path.EndsWith("/contributions", StringComparison.Ordinal)
                ? new object[]
                {
                    new { id = fileId, kind = "file", authorName = "Maya", fileName = "garden.png", contentType = "image/png", status = "Approved", createdAt = DateTime.UtcNow },
                    new { id = commentId, kind = "comment", authorName = "Maya", content = "Lovely", status = "Approved", createdAt = DateTime.UtcNow }
                }
                : new { };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { success = true, data }) };
        };
        using var client = UserClient(Guid.NewGuid());

        var refused = await client.DeleteAsync($"/api/v1/cloud-shares/last2026?knowledgeId={knowledgeId}");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("waiting").GetInt32());
        Assert.DoesNotContain(_relayHandler.Requests, r => r.Method == HttpMethod.Delete);
        var off = _relayHandler.Requests[0];
        Assert.Equal(HttpMethod.Patch, off.Method);
        Assert.Contains("\"isActive\":false", off.Body);
        using (var scope = _factory.Services.CreateScope())
            Assert.Equal("Lovely", (await scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>().Comments.SingleAsync()).Body);

        // The owner may still decide to lose the rest.
        var deleted = await client.DeleteAsync($"/api/v1/cloud-shares/last2026?knowledgeId={knowledgeId}&discardWaiting=true");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Contains(_relayHandler.Requests, r => r.Method == HttpMethod.Delete);
        using var after = _factory.Services.CreateScope();
        var item = await after.ServiceProvider.GetRequiredService<SelfHostedDbContext>().KnowledgeItems.SingleAsync(k => k.Id == knowledgeId);
        Assert.DoesNotContain("last2026", item.PlatformData ?? string.Empty);
    }

    private async Task<(Guid VaultId, Guid KnowledgeId)> SeedSharedItemAsync(string shortCode)
    {
        var seeded = await SeedKnowledgeInVaultAsync(title: "Garden", content: "Plan");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SelfHostedDbContext>();
        var entity = await db.KnowledgeItems.SingleAsync(k => k.Id == seeded.KnowledgeId);
        entity.PlatformData = Knowz.SelfHosted.Application.Services.CloudShareMetadata.AddShortCode(entity.PlatformData, shortCode);
        await db.SaveChangesAsync();
        return seeded;
    }

    // =========================================================================
    // 7. Invalid shortCode path-injection guard & upstream error sanitization
    // =========================================================================

    [Fact]
    public async Task RevokeShare_InvalidShortCode_Returns400WithoutOutboundCall()
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync();

        using var client = UserClient(Guid.NewGuid());
        var response = await client.DeleteAsync($"/api/v1/cloud-shares/bad..code?knowledgeId={knowledgeId}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_relayHandler.Requests);
    }

    [Fact]
    public async Task PublishShare_UpstreamUnauthorized_Returns502WithoutLeakingApiKey()
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync();
        _relayHandler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"error":"invalid key ukz_secret"}""", Encoding.UTF8, "application/json")
        };

        using var client = UserClient(Guid.NewGuid());
        var response = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(CloudApiKey, body);
        Assert.DoesNotContain("ukz_secret", body);
    }

    [Fact]
    public async Task ListShares_Unfiltered_EnforcesVaultReadAclForRestrictedUser()
    {
        await SeedPlatformConnectionAsync();
        var (allowedVaultId, allowedKnowledgeId) = await SeedKnowledgeInVaultAsync(title: "Allowed", vaultName: "Public Vault");
        var (_, secretKnowledgeId) = await SeedKnowledgeInVaultAsync(title: "Secret", vaultName: "Private Vault");

        var restrictedUserId = Guid.NewGuid();
        await RestrictUserToVaultAsync(restrictedUserId, allowedVaultId, canRead: true, canWrite: false);

        _relayHandler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new object[]
                    {
                        new
                        {
                            shortCode = "allow01",
                            shareUrl = "https://knowz.io/s/allow01",
                            title = "Allowed",
                            accessLevel = "Public",
                            pageLayout = "auto",
                            pagePalette = "auto",
                            isActive = true,
                            createdAt = DateTime.UtcNow,
                            pendingContributionCount = 0,
                            sourceItemId = allowedKnowledgeId
                        },
                        new
                        {
                            shortCode = "secret02",
                            shareUrl = "https://knowz.io/s/secret02",
                            title = "Secret",
                            accessLevel = "Public",
                            pageLayout = "auto",
                            pagePalette = "auto",
                            isActive = true,
                            createdAt = DateTime.UtcNow,
                            pendingContributionCount = 0,
                            sourceItemId = secretKnowledgeId
                        }
                    }
                }),
                Encoding.UTF8,
                "application/json")
        };

        using var client = UserClient(restrictedUserId);
        var response = await client.GetAsync("/api/v1/cloud-shares");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var shares = await response.Content.ReadFromJsonAsync<List<CloudRelayShareDto>>();
        Assert.NotNull(shares);
        var only = Assert.Single(shares!);
        Assert.Equal("allow01", only.ShortCode);
    }

    [Fact]
    public async Task DirectRelayClient_DisallowedSsrfUrl_ThrowsInvalidUrlWithoutHttpCall()
    {
        using var scope = _factory.Services.CreateScope();
        var relayClient = scope.ServiceProvider.GetRequiredService<ICloudShareRelayClient>();

        var ex = await Assert.ThrowsAsync<CloudShareRelayException>(() =>
            relayClient.ListSharesAsync("http://169.254.169.254", CloudApiKey));

        Assert.Equal(CloudShareRelayErrorKind.InvalidUrl, ex.Kind);
        Assert.Empty(_relayHandler.Requests);
    }

    [Fact]
    public async Task RevokeShare_WithoutKnowledgeIdQuery_ResolvesLocalLinkAndEnforcesVaultWriteAcl()
    {
        await SeedPlatformConnectionAsync();
        var (vaultId, knowledgeId) = await SeedKnowledgeInVaultAsync(title: "Shared Item");

        // Publish first so local PlatformData tracks shortCode -> knowledgeId
        _relayHandler.Responder = (req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            success = true,
                            data = new
                            {
                                shortCode = "track777",
                                shareUrl = "https://knowz.io/s/track777",
                                title = "Shared Item",
                                accessLevel = "Public",
                                pageLayout = "auto",
                                pagePalette = "auto",
                                isActive = true,
                                createdAt = DateTime.UtcNow,
                                pendingContributionCount = 0
                            }
                        }),
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (req.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"success":true,"data":[]}""", Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        };

        using var ownerClient = UserClient(Guid.NewGuid());
        var pubResp = await ownerClient.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(knowledgeId));
        Assert.Equal(HttpStatusCode.Created, pubResp.StatusCode);

        // Read-only user tries DELETE without ?knowledgeId — must still get 403!
        var readerId = Guid.NewGuid();
        await RestrictUserToVaultAsync(readerId, vaultId, canRead: true, canWrite: false);
        _relayHandler.Requests.Clear();

        using var readerClient = UserClient(readerId);
        var forbiddenResp = await readerClient.DeleteAsync("/api/v1/cloud-shares/track777");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);
        Assert.Empty(_relayHandler.Requests);

        // Writer succeeds without ?knowledgeId
        var okResp = await ownerClient.DeleteAsync("/api/v1/cloud-shares/track777");
        Assert.Equal(HttpStatusCode.NoContent, okResp.StatusCode);
    }

    // =========================================================================
    // 8. Layout parity validation (all 10 Mothership/Portable layouts accepted)
    // =========================================================================

    [Theory]
    [InlineData("reference")]
    [InlineData("showcase")]
    [InlineData("classic")]
    public async Task PublishShare_ReferenceAndShowcaseLayouts_AcceptedAndForwarded(string layout)
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync(title: $"Layout {layout}");

        _relayHandler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new
                    {
                        shortCode = $"lay{layout[..3]}1",
                        shareUrl = $"https://knowz.io/s/lay{layout[..3]}1",
                        title = $"Layout {layout}",
                        accessLevel = "Public",
                        pageLayout = layout,
                        pagePalette = "auto",
                        isActive = true,
                        createdAt = DateTime.UtcNow,
                        pendingContributionCount = 0
                    }
                }),
                Encoding.UTF8,
                "application/json")
        };

        using var client = UserClient(Guid.NewGuid());
        var response = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(
            KnowledgeId: knowledgeId,
            PageLayout: layout));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var call = Assert.Single(_relayHandler.Requests);
        using var doc = JsonDocument.Parse(call.Body!);
        Assert.Equal(layout, doc.RootElement.GetProperty("pageLayout").GetString());
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("cinematic")]
    [InlineData("invalid-layout")]
    public async Task PublishShare_UnknownLayout_Returns400WithoutCallingRelay(string badLayout)
    {
        await SeedPlatformConnectionAsync();
        var (_, knowledgeId) = await SeedKnowledgeInVaultAsync();

        using var client = UserClient(Guid.NewGuid());
        var response = await client.PostAsJsonAsync("/api/v1/cloud-shares", new CreateCloudShareRequest(
            KnowledgeId: knowledgeId,
            PageLayout: badLayout));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_relayHandler.Requests);
    }
}
